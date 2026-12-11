using System.Diagnostics;
using System.Text.Json;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Event log behind <c>POST /events</c> and <c>GET /events</c>: while armed it records entity spawns and removals
/// (optionally only metadata paths with given prefixes) and stock packets with given opcodes, each stamped with the
/// client's own time since arming and frame count, so a test can check what the client received and when.
/// </summary>
internal sealed class ControlEventRecorder : IDisposable
{
    internal const int DefaultCapacity = 4096;
    internal const int MaxCapacity = 50_000;
    internal const int MaxPayloadBytes = 256;
    internal const int MaxPrefixes = 32;
    internal const int MaxOpcodes = 64;

    private readonly ClientHostRuntime _runtime;
    private readonly Lock _gate = new();
    private readonly Lock _armGate = new();
    private readonly Queue<Entry> _events = new();
    private IDisposable? _packetSub;
    private Action<EntityLifecycleEventArgs>? _spawnHandler;
    private Action<EntityLifecycleEventArgs>? _removeHandler;
    private Settings? _settings;
    private long _armTimestamp;
    private long _seq;
    private long _dropped;
    private long _generation;
    private bool _disposed;

    public ControlEventRecorder(ClientHostRuntime runtime) => _runtime = runtime;

    internal sealed record Settings(
        bool Spawns,
        bool Removals,
        string[] Prefixes,
        HashSet<ushort> Opcodes,
        PacketObserverFlags PacketFlags,
        int PayloadBytes,
        int Capacity);

    private sealed record Entry(
        long Seq,
        double TimeMs,
        long Frame,
        string Kind,
        uint EntityId,
        string? Path,
        int GridX,
        int GridY,
        string? Direction,
        ushort Opcode,
        int Length,
        byte[]? Payload);

    /// <summary>Parses a <c>POST /events</c> body; returns an error code for the caller to report, or null.</summary>
    internal static string? TryParse(JsonElement r, out Settings? settings)
    {
        settings = null;
        string[] kinds = ["spawn", "remove"];
        if (r.TryGetProperty("entities", out JsonElement ke))
        {
            if (ke.ValueKind != JsonValueKind.Array) return "invalid_entities";
            List<string> list = [];
            foreach (JsonElement k in ke.EnumerateArray())
            {
                string? s = k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                if (s is not ("spawn" or "remove")) return "invalid_entities";
                list.Add(s);
            }

            kinds = [.. list];
        }

        List<string> prefixes = [];
        if (r.TryGetProperty("prefixes", out JsonElement pe))
        {
            if (pe.ValueKind != JsonValueKind.Array || pe.GetArrayLength() > MaxPrefixes) return "invalid_prefixes";
            foreach (JsonElement p in pe.EnumerateArray())
            {
                string? s = p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                if (string.IsNullOrEmpty(s)) return "invalid_prefixes";
                prefixes.Add(s);
            }
        }

        HashSet<ushort> opcodes = [];
        if (r.TryGetProperty("opcodes", out JsonElement oe))
        {
            if (oe.ValueKind != JsonValueKind.Array || oe.GetArrayLength() > MaxOpcodes) return "invalid_opcodes";
            foreach (JsonElement o in oe.EnumerateArray())
            {
                if (o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out int op) || op is < 0 or > ushort.MaxValue) return "invalid_opcodes";
                opcodes.Add((ushort)op);
            }
        }

        PacketObserverFlags flags = PacketObserverFlags.ServerToClientRaw | PacketObserverFlags.ClientToServerRaw;
        if (r.TryGetProperty("directions", out JsonElement de))
        {
            flags = (de.ValueKind == JsonValueKind.String ? de.GetString() : null) switch
            {
                "both" => flags,
                "s2c" => PacketObserverFlags.ServerToClientRaw,
                "c2s" => PacketObserverFlags.ClientToServerRaw,
                _ => PacketObserverFlags.None,
            };
            if (flags == PacketObserverFlags.None) return "invalid_directions";
        }

        int payloadBytes = 0;
        if (r.TryGetProperty("payloadBytes", out JsonElement be) &&
            (be.ValueKind != JsonValueKind.Number || !be.TryGetInt32(out payloadBytes) || payloadBytes is < 0 or > MaxPayloadBytes))
        {
            return "invalid_payload_bytes";
        }

        int capacity = DefaultCapacity;
        if (r.TryGetProperty("capacity", out JsonElement ce) &&
            (ce.ValueKind != JsonValueKind.Number || !ce.TryGetInt32(out capacity) || capacity is < 1 or > MaxCapacity))
        {
            return "invalid_capacity";
        }

        if (kinds.Length == 0 && opcodes.Count == 0) return "nothing_to_record";
        settings = new Settings(
            kinds.Contains("spawn"), kinds.Contains("remove"), [.. prefixes], opcodes, flags, payloadBytes, capacity);
        return null;
    }

    /// <summary>
    /// Clears the log and starts recording with <paramref name="settings"/>; returns the new generation, or null once
    /// the recorder is disposed (a request still in flight while the control server stops must not subscribe again).
    /// </summary>
    public long? Arm(Settings settings)
    {
        // Subscriptions happen outside _gate: the callbacks take _gate, and the services take their own locks.
        lock (_armGate)
        {
            if (_disposed) return null;
            long generation;
            lock (_gate)
            {
                _events.Clear();
                _seq = 0;
                _dropped = 0;
                _settings = settings;
                _armTimestamp = Stopwatch.GetTimestamp();
                generation = ++_generation;
            }

            UnsubscribeLocked();
            if (settings.Spawns)
            {
                _spawnHandler = e => OnEntity("spawn", e, generation);
                _runtime.World.EntitySpawned += _spawnHandler;
            }

            if (settings.Removals)
            {
                _removeHandler = e => OnEntity("remove", e, generation);
                _runtime.World.EntityRemoved += _removeHandler;
            }

            if (settings.Opcodes.Count > 0)
            {
                _packetSub = _runtime.PacketObserver.ObservePackets(settings.PacketFlags, p =>
                {
                    // Every packet in the direction comes here on the game thread; skip the lock for unlisted opcodes.
                    long now = Stopwatch.GetTimestamp();
                    if (settings.Opcodes.Contains(p.Opcode)) OnPacket(p, generation, now);
                });
            }

            return generation;
        }
    }

    /// <summary>Stops recording; the log stays readable until the next arm.</summary>
    public void Disarm()
    {
        lock (_armGate)
        {
            lock (_gate)
            {
                _settings = null;
            }

            UnsubscribeLocked();
        }
    }

    /// <summary>Which subscriptions are live (for tests: nothing may stay subscribed while disarmed).</summary>
    internal (bool Spawns, bool Removals, bool Packets) Subscriptions
    {
        get
        {
            lock (_armGate)
            {
                return (_spawnHandler is not null, _removeHandler is not null, _packetSub is not null);
            }
        }
    }

    private void UnsubscribeLocked()
    {
        if (_spawnHandler is not null) _runtime.World.EntitySpawned -= _spawnHandler;
        if (_removeHandler is not null) _runtime.World.EntityRemoved -= _removeHandler;
        _spawnHandler = null;
        _removeHandler = null;
        _packetSub?.Dispose();
        _packetSub = null;
    }

    private void OnEntity(string kind, EntityLifecycleEventArgs e, long generation)
    {
        long now = Stopwatch.GetTimestamp();
        string path = e.Snapshot?.MetadataPath ?? string.Empty;
        lock (_gate)
        {
            if (_settings is not { } s || generation != _generation) return;
            if (s.Prefixes.Length > 0 && !s.Prefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return;
            AddLocked(now, kind, e.EntityId, path, e.Snapshot?.GridX ?? int.MinValue, e.Snapshot?.GridY ?? int.MinValue, null, 0, 0, null);
        }
    }

    private void OnPacket(ObservedPacketEventArgs p, long generation, long now)
    {
        lock (_gate)
        {
            if (_settings is not { } s || generation != _generation) return;
            byte[]? payload = s.PayloadBytes > 0 ? p.Payload.Span[..Math.Min(s.PayloadBytes, p.Payload.Length)].ToArray() : null;
            string dir = p.Direction == PacketDirection.ClientToServer ? "c2s" : "s2c";
            AddLocked(now, "packet", 0, null, 0, 0, dir, p.Opcode, p.Payload.Length, payload);
        }
    }

    private void AddLocked(long now, string kind, uint id, string? path, int x, int y, string? dir, ushort opcode, int length, byte[]? payload)
    {
        double ms = Stopwatch.GetElapsedTime(_armTimestamp, now).TotalMilliseconds;
        _events.Enqueue(new Entry(++_seq, ms, _runtime.FrameCount, kind, id, path, x, y, dir, opcode, length, payload));
        while (_events.Count > _settings!.Capacity)
        {
            _events.Dequeue();
            _dropped++;
        }
    }

    /// <summary>Writes the <c>GET /events</c> answer: events with <c>seq</c> greater than <paramref name="after"/>.</summary>
    public void WriteJson(Utf8JsonWriter w, long after, int limit)
    {
        limit = Math.Clamp(limit, 1, MaxCapacity);
        List<Entry> page = new(Math.Min(limit, 256));
        lock (_gate)
        {
            after = after < 0 || after > _seq ? 0 : after;
            bool missed = _events.Count > 0 ? after + 1 < _events.Peek().Seq : after < _seq;
            foreach (Entry e in _events)
            {
                if (e.Seq <= after) continue;
                page.Add(e);
                if (page.Count == limit) break;
            }

            w.WriteStartObject();
            w.WriteBoolean("armed", _settings is not null);
            w.WriteNumber("generation", _generation);
            w.WriteNumber("next", page.Count > 0 ? page[^1].Seq : after);
            w.WriteNumber("last", _seq);
            w.WriteNumber("dropped", _dropped);
            w.WriteBoolean("missed", missed);
            w.WriteNumber("nowMs", _generation == 0 ? 0 : Math.Round(Stopwatch.GetElapsedTime(_armTimestamp).TotalMilliseconds, 3));
            w.WriteNumber("frame", _runtime.FrameCount);
        }

        w.WritePropertyName("events");
        w.WriteStartArray();
        foreach (Entry e in page)
        {
            w.WriteStartObject();
            w.WriteNumber("seq", e.Seq);
            w.WriteNumber("tMs", Math.Round(e.TimeMs, 3));
            w.WriteNumber("frame", e.Frame);
            w.WriteString("kind", e.Kind);
            if (e.Kind == "packet")
            {
                w.WriteString("dir", e.Direction);
                w.WriteNumber("opcode", e.Opcode);
                w.WriteNumber("length", e.Length);
                if (e.Payload is not null) w.WriteString("payload", Convert.ToHexStringLower(e.Payload));
            }
            else
            {
                w.WriteNumber("id", e.EntityId);
                w.WriteString("path", e.Path);
                // Many client-only entities have no grid position at spawn (INT_MIN on 3.29.3d).
                bool positioned = e.GridX != int.MinValue && e.GridY != int.MinValue;
                w.WriteBoolean("hasPosition", positioned);
                w.WriteNumber("x", positioned ? e.GridX : 0);
                w.WriteNumber("y", positioned ? e.GridY : 0);
            }

            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    public void Dispose()
    {
        lock (_armGate)
        {
            _disposed = true;
        }

        Disarm();
    }
}
