using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace LocalExile.Client.Host.Services;

/// <summary>Single structured event emitted on <c>GET /events/stream</c>.</summary>
public sealed record OverlayStreamEvent(
    long Sequence,
    long TimestampMs,
    string Topic,
    string EventType,
    string DataJson);

/// <summary>Structured shader/effect-graph diagnostic captured from <c>Log::WriteMessage</c> (ABI slot 238).</summary>
public sealed record ShaderDiagnosticSnapshot(
    long Sequence,
    long TimestampMs,
    uint CategoryHash,
    uint Level,
    string Severity,
    string Message,
    long Frame);

/// <summary>
/// Bounded per-subscriber fan-out hub for <see cref="OverlayControlServer"/> Server-Sent Events
/// (<c>GET /events/stream</c>). Uses <see cref="BoundedChannelFullMode.DropOldest"/> per subscriber
/// and a fixed-size recent ring buffer so producers (game thread / <c>Log::WriteMessage</c>) never block
/// and memory stays strictly bounded.
/// </summary>
public sealed class OverlayEventStream : IDisposable
{
    public const int DefaultSubscriberCapacity = 256;
    public const int RecentRingCapacity = 256;

    private readonly Lock _gate = new();
    private readonly Queue<OverlayStreamEvent> _recentRing = new(RecentRingCapacity);
    private readonly Queue<ShaderDiagnosticSnapshot> _recentShaderErrors = new(RecentRingCapacity);
    private readonly Dictionary<long, SubscriberEntry> _subscribers = new();
    private readonly int _subscriberCapacity;
    private long _nextSeq;
    private long _nextSubId;
    private bool _disposed;

    public OverlayEventStream(int subscriberCapacity = DefaultSubscriberCapacity)
    {
        _subscriberCapacity = Math.Clamp(subscriberCapacity, 1, 4096);
    }

    /// <summary>Latest published monotonic sequence number.</summary>
    public long CurrentSequence => Volatile.Read(ref _nextSeq);

    /// <summary>Number of currently active SSE subscribers (for diagnostics and tests).</summary>
    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    /// <summary>Active SSE subscription handle. Disposing unsubscribes and completes the channel.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly OverlayEventStream _owner;
        private readonly long _id;
        private int _disposed;

        internal Subscription(OverlayEventStream owner, long id, ChannelReader<OverlayStreamEvent> reader)
        {
            _owner = owner;
            _id = id;
            Reader = reader;
        }

        public ChannelReader<OverlayStreamEvent> Reader { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.Unsubscribe(_id);
        }
    }

    private sealed record SubscriberEntry(
        long Id,
        HashSet<string>? Topics,
        Channel<OverlayStreamEvent> Channel);

    /// <summary>
    /// Subscribes to the event stream. When <paramref name="topics"/> is null or empty, all topics are delivered.
    /// When <paramref name="afterSequence"/> is positive, matching buffered events with <c>Sequence &gt; afterSequence</c>
    /// are replayed immediately.
    /// </summary>
    public Subscription Subscribe(IReadOnlySet<string>? topics = null, long afterSequence = 0)
    {
        HashSet<string>? filter = null;
        if (topics is { Count: > 0 })
        {
            filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in topics)
            {
                string trimmed = t.Trim();
                if (trimmed.Length > 0 && trimmed != "*")
                {
                    filter.Add(trimmed);
                }
            }

            if (filter.Count == 0)
            {
                filter = null;
            }
        }

        var ch = Channel.CreateBounded<OverlayStreamEvent>(new BoundedChannelOptions(_subscriberCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        long id = Interlocked.Increment(ref _nextSubId);
        lock (_gate)
        {
            if (_disposed)
            {
                ch.Writer.TryComplete();
                return new Subscription(this, id, ch.Reader);
            }

            if (afterSequence > 0)
            {
                foreach (OverlayStreamEvent ev in _recentRing)
                {
                    if (ev.Sequence > afterSequence && MatchesFilter(filter, ev.Topic))
                    {
                        ch.Writer.TryWrite(ev);
                    }
                }
            }

            _subscribers[id] = new SubscriberEntry(id, filter, ch);
        }

        return new Subscription(this, id, ch.Reader);
    }

    /// <summary>Publishes a structured event to the bounded ring and all matching subscribers without blocking.</summary>
    public OverlayStreamEvent Publish(string topic, string eventType, string dataJson) =>
        PublishCore(topic, eventType, dataJson, buildShaderDiag: null);

    private OverlayStreamEvent PublishCore(
        string topic,
        string eventType,
        string dataJson,
        Func<long, long, ShaderDiagnosticSnapshot>? buildShaderDiag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        string cleanTopic = SanitizeControlChars(topic).ToLowerInvariant();
        string cleanEventType = SanitizeControlChars(eventType);
        if (cleanTopic.Length == 0)
        {
            throw new ArgumentException("Topic must contain non-control characters.", nameof(topic));
        }

        if (cleanEventType.Length == 0)
        {
            throw new ArgumentException("Event type must contain non-control characters.", nameof(eventType));
        }

        string singleLineJson = SanitizeSingleLine(dataJson ?? "{}");
        long tsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            long seq = _nextSeq + 1;
            Volatile.Write(ref _nextSeq, seq);
            var ev = new OverlayStreamEvent(seq, tsMs, cleanTopic, cleanEventType, singleLineJson);
            if (_disposed)
            {
                return ev;
            }

            _recentRing.Enqueue(ev);
            while (_recentRing.Count > RecentRingCapacity)
            {
                _recentRing.Dequeue();
            }

            if (buildShaderDiag is not null)
            {
                _recentShaderErrors.Enqueue(buildShaderDiag(seq, tsMs));
                while (_recentShaderErrors.Count > RecentRingCapacity)
                {
                    _recentShaderErrors.Dequeue();
                }
            }

            foreach (SubscriberEntry sub in _subscribers.Values)
            {
                if (MatchesFilter(sub.Topics, ev.Topic))
                {
                    sub.Channel.Writer.TryWrite(ev);
                }
            }

            return ev;
        }
    }

    /// <summary>Publishes a <c>Log::WriteMessage</c> shader/effect-graph diagnostic onto topic <c>shader</c>.</summary>
    public OverlayStreamEvent PublishShaderDiagnostic(uint categoryHash, uint level, string message, long frameCount)
    {
        string severity = level >= 2u ? "error" : "warn";
        string json = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("categoryHash", string.Create(CultureInfo.InvariantCulture, $"0x{categoryHash:X8}"));
            w.WriteNumber("level", level);
            w.WriteString("severity", severity);
            w.WriteString("message", message);
            w.WriteNumber("frame", frameCount);
            w.WriteEndObject();
        });

        return PublishCore(
            "shader",
            "shader_error",
            json,
            (seq, tsMs) => new ShaderDiagnosticSnapshot(seq, tsMs, categoryHash, level, severity, message, frameCount));
    }

    /// <summary>Publishes a hot-reload completion event onto topic <c>reload</c>.</summary>
    public OverlayStreamEvent PublishReloadDone(
        string scope,
        int reloadedCount,
        bool ok,
        long elapsedMs,
        string? nativeStatus = null,
        IReadOnlyList<string>? paths = null,
        IReadOnlyList<FileOverlayService.OverlayPathInvalidationResult>? refusedPaths = null)
    {
        string json = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", ok);
            w.WriteString("scope", scope);
            w.WriteNumber("reloadedCount", reloadedCount);
            w.WriteNumber("elapsedMs", elapsedMs);
            if (!string.IsNullOrEmpty(nativeStatus))
            {
                w.WriteString("status", nativeStatus);
            }

            if (paths is { Count: > 0 })
            {
                w.WritePropertyName("paths");
                w.WriteStartArray();
                foreach (string p in paths)
                {
                    w.WriteStringValue(p);
                }

                w.WriteEndArray();
            }

            if (refusedPaths is { Count: > 0 })
            {
                w.WritePropertyName("refusedPaths");
                w.WriteStartArray();
                foreach (FileOverlayService.OverlayPathInvalidationResult refused in refusedPaths)
                {
                    w.WriteStartObject();
                    w.WriteString("virtualPath", refused.VirtualPath);
                    w.WriteString("status", refused.Status.ToString());
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
        });

        return Publish("reload", "reload_done", json);
    }

    /// <summary>Publishes an in-memory overlay file update/clear event onto topic <c>reload</c>.</summary>
    public OverlayStreamEvent PublishMemoryFile(
        string virtualPath,
        int bytes,
        bool cleared,
        bool invalidated,
        long elapsedMs,
        string? invalidateStatus = null)
    {
        string json = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("virtualPath", virtualPath);
            w.WriteNumber("bytes", bytes);
            w.WriteBoolean("cleared", cleared);
            w.WriteBoolean("invalidated", invalidated);
            if (!string.IsNullOrEmpty(invalidateStatus))
            {
                w.WriteString("invalidateStatus", invalidateStatus);
            }

            w.WriteNumber("elapsedMs", elapsedMs);
            w.WriteEndObject();
        });

        return Publish("reload", "memory_file", json);
    }

    /// <summary>Returns buffered shader diagnostics recorded after <paramref name="afterSequence"/>.</summary>
    public IReadOnlyList<ShaderDiagnosticSnapshot> GetShaderErrorsAfter(long afterSequence)
    {
        lock (_gate)
        {
            if (_recentShaderErrors.Count == 0)
            {
                return [];
            }

            var result = new List<ShaderDiagnosticSnapshot>();
            foreach (ShaderDiagnosticSnapshot snap in _recentShaderErrors)
            {
                if (snap.Sequence > afterSequence)
                {
                    result.Add(snap);
                }
            }

            return result;
        }
    }

    /// <summary>Formats an event as an SSE frame (<c>id:</c>, <c>event:</c>, <c>data:</c>, blank line).</summary>
    public static string FormatSseFrame(OverlayStreamEvent ev) =>
        string.Create(CultureInfo.InvariantCulture, $"id: {ev.Sequence}\nevent: {ev.EventType}\ndata: {ev.DataJson}\n\n");

    private void Unsubscribe(long id)
    {
        SubscriberEntry? removed;
        lock (_gate)
        {
            _subscribers.Remove(id, out removed);
        }

        removed?.Channel.Writer.TryComplete();
    }

    private static bool MatchesFilter(HashSet<string>? filter, string topic) =>
        filter is null || filter.Contains(topic);

    private static string SanitizeSingleLine(string value)
    {
        if (!value.Contains('\n') && !value.Contains('\r'))
        {
            return value;
        }

        return value.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string SanitizeControlChars(string value)
    {
        string trimmed = value.Trim();
        bool needsClean = false;
        foreach (char c in trimmed)
        {
            if (c == '\r' || c == '\n' || c < 0x20 || c == 0x7F || char.IsControl(c))
            {
                needsClean = true;
                break;
            }
        }

        if (!needsClean)
        {
            return trimmed;
        }

        char[] buf = new char[trimmed.Length];
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            buf[i] = (c == '\r' || c == '\n' || c < 0x20 || c == 0x7F || char.IsControl(c)) ? ' ' : c;
        }

        return new string(buf).Trim();
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream(256);
        using (var w = new Utf8JsonWriter(ms))
        {
            write(w);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public void Dispose()
    {
        SubscriberEntry[] subs;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            subs = [.. _subscribers.Values];
            _subscribers.Clear();
            _recentRing.Clear();
            _recentShaderErrors.Clear();
        }

        foreach (SubscriberEntry sub in subs)
        {
            sub.Channel.Writer.TryComplete();
        }
    }
}
