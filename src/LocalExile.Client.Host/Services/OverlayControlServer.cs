using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;
using Microsoft.Win32.SafeHandles;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Opt-in <c>127.0.0.1</c> loopback HTTP/1.1 JSON playtest control server hosted inside LECE
/// (<c>LECE_CTL_PORT</c>, default disabled = <c>0</c>). Requires a 64-hex CSPRNG bearer token,
/// rejects browser <c>Origin</c> / cross-site <c>Sec-Fetch-Site</c> / non-loopback <c>Host</c> headers,
/// and enforces <c>application/json</c> on <c>POST</c> requests so client mods never open listening sockets.
/// </summary>
public sealed class OverlayControlServer : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;
    internal const int MaxMemoryFileBodyBytes = 33 * 1024 * 1024;
    private const int MaxConcurrentConnections = 8;
    private const int MaxSseConnections = 4;
    private const int MaxHotReloadPaths = 256;
    private const int IoTimeoutMs = 5000;
    private static readonly TimeSpan DefaultSseKeepaliveInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultSseWriteTimeout = TimeSpan.FromSeconds(10);
    private const int MinExplicitTokenLength = 32;
    private const int ChatLogCapacity = 500;
    private const int ChatLineMaxChars = 4096;
    private const int EntitiesDefaultLimit = 256;
    private const int EntitiesMaxLimit = 4096;

    // The native world query keeps at most 127 bytes of the prefix (NmWorldEntityQuery.MetadataPrefix is 128 with the NUL).
    private const int EntitiesPrefixMaxBytes = 127;

    private readonly ClientHostRuntime _runtime;
    private readonly Action<string, string, string> _log;
    private readonly TcpListener _listener;
    private readonly SemaphoreSlim _connGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly SemaphoreSlim _sseGate = new(MaxSseConnections, MaxSseConnections);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly byte[] _tokenUtf8;
    private readonly string? _tokenFilePath;
    private readonly string? _screenshotDir;
    private readonly IDisposable _chatSubscription = NoopDisposable.Instance;
    private readonly Queue<ChatLogEntry> _chatLog = new();
    private readonly ControlEventRecorder _events;
    private readonly OverlayEventStream _eventStream = new();
    private TimeSpan _sseKeepaliveInterval = DefaultSseKeepaliveInterval;
    private TimeSpan _sseWriteTimeout = DefaultSseWriteTimeout;

    internal ControlEventRecorder EventRecorder => _events;

    /// <summary>Bounded SSE event stream hub exposed on <c>GET /events/stream</c>.</summary>
    public OverlayEventStream EventStream => _eventStream;

    internal TimeSpan SseKeepaliveInterval
    {
        get => _sseKeepaliveInterval;
        set => _sseKeepaliveInterval = value > TimeSpan.Zero ? value : DefaultSseKeepaliveInterval;
    }

    internal TimeSpan SseWriteTimeout
    {
        get => _sseWriteTimeout;
        set => _sseWriteTimeout = value > TimeSpan.Zero ? value : DefaultSseWriteTimeout;
    }
    private long _chatSeq;
    private int _activeWorkers;
    private int _disposed;

    /// <summary>Bound loopback TCP port (useful when started with port <c>0</c> in tests).</summary>
    public int Port { get; }

    /// <summary>Active bearer token string required in <c>Authorization: Bearer &lt;token&gt;</c>.</summary>
    public string BearerToken { get; }

    private OverlayControlServer(
        ClientHostRuntime runtime,
        int port,
        string? explicitToken,
        string? tokenDirectory,
        Action<string, string, string> log)
    {
        _runtime = runtime;
        _log = log;
        _events = new ControlEventRecorder(runtime);
        bool usedExplicitToken = false;
        if (!string.IsNullOrWhiteSpace(explicitToken))
        {
            string trimmed = explicitToken.Trim();
            if (trimmed.Length >= MinExplicitTokenLength)
            {
                BearerToken = trimmed;
                usedExplicitToken = true;
            }
            else
            {
                _log("WARN", "ctl", $"Explicit control token shorter than {MinExplicitTokenLength} chars; generating CSPRNG token instead.");
                BearerToken = RandomNumberGenerator.GetHexString(64, lowercase: true);
            }
        }
        else
        {
            BearerToken = RandomNumberGenerator.GetHexString(64, lowercase: true);
        }

        _tokenUtf8 = Encoding.UTF8.GetBytes(BearerToken);

        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start(backlog: 16);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        if (!string.IsNullOrWhiteSpace(tokenDirectory) && Directory.Exists(tokenDirectory))
        {
            string fullDir = Path.GetFullPath(tokenDirectory);
            _screenshotDir = Path.Combine(fullDir, "screenshots");

            // Skip writing token file when caller already provided an explicit env/config token.
            if (!usedExplicitToken)
            {
                string path = Path.Combine(fullDir, $"lece-ctl-{Port}.token");
                try
                {
                    WriteOwnerOnlyTokenFile(path, BearerToken);
                    _tokenFilePath = path;
                }
                catch (Exception ex)
                {
                    _log("WARN", "ctl", $"Could not write token file '{path}': {ex.Message}");
                }
            }
        }

        _runtime.Overlay.SetControlPort(Port);
        _log("INFO", "ctl", $"Opt-in loopback control plane listening on http://127.0.0.1:{Port}/ (tokenFile='{_tokenFilePath ?? "<memory>"}').");
        _acceptTask = Task.Run(AcceptLoopAsync);

        // Last, so nothing after it can throw and strand the subscription; losing /chat must not stop the server.
        _runtime.ShaderDiagnosticReceived += OnShaderDiagnostic;
        try
        {
            _chatSubscription = _runtime.Bridge.RegisterChatInterceptor(OnIncomingChat);
        }
        catch (Exception ex)
        {
            _log("WARN", "ctl", $"Could not register the chat interceptor; GET /chat stays empty: {ex.Message}");
        }
    }

    private void OnShaderDiagnostic(uint categoryHash, uint level, string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _eventStream.PublishShaderDiagnostic(categoryHash, level, message, _runtime.FrameCount);
    }

    /// <summary>Starts the control server on <c>127.0.0.1:&lt;port&gt;</c> (use <c>port = 0</c> for ephemeral test ports).</summary>
    public static OverlayControlServer Start(
        ClientHostRuntime runtime,
        int port,
        string? explicitToken = null,
        string? tokenDirectory = null,
        Action<string, string, string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        return new OverlayControlServer(runtime, port, explicitToken, tokenDirectory, log ?? runtime.Log);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                if (!_connGate.Wait(0))
                {
                    client.Dispose();
                    continue;
                }

                TcpClient accepted = client;
                client = null;
                Interlocked.Increment(ref _activeWorkers);
                _ = Task.Run(async () =>
                {
                    bool connGateHeld = true;
                    try
                    {
                        await HandleClientAsync(accepted, () =>
                        {
                            if (connGateHeld)
                            {
                                connGateHeld = false;
                                try { _connGate.Release(); } catch (ObjectDisposedException) { }
                            }
                        }).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeWorkers);
                        if (connGateHeld)
                        {
                            try { _connGate.Release(); } catch (ObjectDisposedException) { }
                        }
                    }
                });
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                client?.Dispose();
                if (!_cts.IsCancellationRequested)
                {
                    _log("WARN", "ctl", $"Accept error: {ex.Message}");
                }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, Action releaseConnGate)
    {
        using (client)
        {
            client.ReceiveTimeout = IoTimeoutMs;
            client.SendTimeout = 10000;
            NetworkStream? stream = null;
            try
            {
                stream = client.GetStream();
                using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                ioCts.CancelAfter(IoTimeoutMs);

                ParsedHeaders? head = await ReadHeadersAsync(stream, ioCts.Token).ConfigureAwait(false);
                if (head is null)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", """{"error":"malformed_request"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                // Validate origin, host, auth, and content-type BEFORE allocating or reading any request body.
                if (head.Headers.ContainsKey("origin"))
                {
                    await WriteJsonAsync(stream, 403, "Forbidden", """{"error":"origin_rejected"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                if (head.Headers.TryGetValue("sec-fetch-site", out string? sfs) &&
                    !string.Equals(sfs, "none", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJsonAsync(stream, 403, "Forbidden", """{"error":"cross_site_rejected"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                if (head.Headers.TryGetValue("host", out string? host) && !IsLoopbackHost(host))
                {
                    await WriteJsonAsync(stream, 403, "Forbidden", """{"error":"host_rejected"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                if (!IsAuthorized(head.Headers))
                {
                    await WriteJsonAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                string routePath = StripQuery(head.Path, out string routeQuery);
                if (string.Equals(head.Method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(routePath, "/events/stream", StringComparison.Ordinal))
                {
                    if (!_sseGate.Wait(0))
                    {
                        await WriteJsonAsync(stream, 503, "Service Unavailable", """{"error":"sse_limit_reached"}""", ioCts.Token).ConfigureAwait(false);
                        return;
                    }

                    // Move this long-lived SSE connection off the regular HTTP worker gate.
                    releaseConnGate();
                    try
                    {
                        await HandleEventsStreamAsync(client, stream, routeQuery, head.Headers).ConfigureAwait(false);
                    }
                    finally
                    {
                        try { _sseGate.Release(); } catch (ObjectDisposedException) { }
                    }

                    return;
                }

                bool hasNonZeroContentLength = head.Headers.TryGetValue("content-length", out string? rawCl) &&
                    int.TryParse(rawCl, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCl) &&
                    parsedCl > 0;
                if ((string.Equals(head.Method, "POST", StringComparison.OrdinalIgnoreCase) ||
                     (string.Equals(head.Method, "DELETE", StringComparison.OrdinalIgnoreCase) && hasNonZeroContentLength)) &&
                    (!head.Headers.TryGetValue("content-type", out string? ct) || !IsJsonContentType(ct)))
                {
                    await WriteJsonAsync(stream, 415, "Unsupported Media Type", """{"error":"json_required"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                bool isMemoryFilePost = string.Equals(head.Method, "POST", StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(routePath, "/overlay/memory-file", StringComparison.Ordinal);
                int maxBodyBytes = isMemoryFilePost ? MaxMemoryFileBodyBytes : MaxBodyBytes;

                (string? bodyText, bool bodyTooLarge) = await ReadBodyAsync(stream, head, maxBodyBytes, ioCts.Token).ConfigureAwait(false);
                if (bodyTooLarge)
                {
                    string tooLargeJson = isMemoryFilePost
                        ? """{"ok":false,"error":"file_too_large"}"""
                        : """{"error":"body_too_large"}""";
                    await WriteJsonAsync(stream, 413, "Payload Too Large", tooLargeJson, ioCts.Token).ConfigureAwait(false);
                    return;
                }

                if (bodyText is null)
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", """{"error":"malformed_body"}""", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                var req = new HttpRequest(head.Method, head.Path, head.Headers, bodyText);
                (int status, string reason, string body) = await RouteAsync(req, _cts.Token).ConfigureAwait(false);
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                writeCts.CancelAfter(IoTimeoutMs);
                await WriteJsonAsync(stream, status, reason, body, writeCts.Token).ConfigureAwait(false);
            }
            catch (JsonException) when (stream is not null)
            {
                try
                {
                    using var errCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    errCts.CancelAfter(2000);
                    await WriteJsonAsync(stream, 400, "Bad Request", """{"error":"invalid_json"}""", errCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            catch (TimeoutException) when (stream is not null)
            {
                try
                {
                    using var errCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    errCts.CancelAfter(2000);
                    await WriteJsonAsync(stream, 503, "Service Unavailable", """{"error":"game_thread_timeout"}""", errCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log("WARN", "ctl", $"Request error: {ex.Message}");
            }
            finally
            {
                stream?.Dispose();
            }
        }
    }

    private bool IsAuthorized(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("authorization", out string? auth))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!auth.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] provided = Encoding.UTF8.GetBytes(auth[prefix.Length..].Trim());
        return provided.Length == _tokenUtf8.Length && CryptographicOperations.FixedTimeEquals(provided, _tokenUtf8);
    }

    private static bool IsLoopbackHost(string hostHeader)
    {
        string h = hostHeader.Trim();
        int colon = h.StartsWith('[') ? h.IndexOf(']') + 1 : h.IndexOf(':');
        string name = colon > 0 ? h[..colon] : h;
        return string.Equals(name, "127.0.0.1", StringComparison.Ordinal) ||
               string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "[::1]", StringComparison.Ordinal);
    }

    private async Task<(int Status, string Reason, string Json)> RouteAsync(HttpRequest req, CancellationToken ct)
    {
        string path = req.Path;
        int q = path.IndexOf('?');
        string query = q >= 0 ? path[(q + 1)..] : string.Empty;
        if (q >= 0) path = path[..q];

        if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return path switch
            {
                "/health" => (200, "OK", BuildHealthJson()),
                "/state" => (200, "OK", await OnGameThreadAsync(BuildStateJson, ct).ConfigureAwait(false)),
                "/item" => await HandleItemGetAsync(query, ct).ConfigureAwait(false),
                "/stats" => (200, "OK", await OnGameThreadAsync(BuildStatsJson, ct).ConfigureAwait(false)),
                "/entities" => await HandleEntitiesGetAsync(query, ct).ConfigureAwait(false),
                "/panels" => (200, "OK", await OnGameThreadAsync(BuildPanelsJson, ct).ConfigureAwait(false)),
                "/hover" => (200, "OK", await OnGameThreadAsync(BuildHoverJson, ct).ConfigureAwait(false)),
                "/inventory" => await HandleInventoryGetAsync(query, ct).ConfigureAwait(false),
                "/actor" => await HandleActorGetAsync(query, ct).ConfigureAwait(false),
                "/ui" => await HandleUiGetAsync(query, ct).ConfigureAwait(false),
                "/tabs" => (200, "OK", BuildTabsJson()),
                "/actions" => (200, "OK", BuildActionsJson()),
                "/logs" => (200, "OK", BuildLogsJson(ParseIntQuery(query, "limit", 200))),
                "/chat" => (200, "OK", BuildChatJson(ParseLongQuery(query, "after", 0), ParseIntQuery(query, "limit", 100))),
                "/events" => (200, "OK", WriteJson(w => _events.WriteJson(w, ParseLongQuery(query, "after", 0), ParseIntQuery(query, "limit", 1000)))),
                "/results" => await InvokeDelegatedAsync("results", null, ct).ConfigureAwait(false),
                "/packets" => await InvokeDelegatedAsync("packets", null, ct).ConfigureAwait(false),
                "/drift" => await InvokeDelegatedAsync("drift", null, ct).ConfigureAwait(false),
                _ => (404, "Not Found", """{"error":"not_found"}"""),
            };
        }

        if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
        {
            if (path.StartsWith("/action/", StringComparison.Ordinal) && path.Length > 8)
            {
                string actionName = path[8..];
                if (!IsValidActionRouteName(actionName))
                {
                    return (400, "Bad Request", """{"error":"invalid_action_name"}""");
                }

                return await InvokeDelegatedAsync(actionName, req.Body, ct).ConfigureAwait(false);
            }

            return path switch
            {
                "/overlay" => await HandleOverlayPostAsync(req.Body, ct).ConfigureAwait(false),
                "/overlay/memory-file" => await HandleMemoryFilePostAsync(req.Body, ct).ConfigureAwait(false),
                "/overlay/hot-reload" => await HandleHotReloadPostAsync(req.Body, ct).ConfigureAwait(false),
                "/cmd" => await HandleCmdPostAsync(req.Body, ct).ConfigureAwait(false),
                "/input" => HandleInputPost(req.Body),
                "/window" => HandleWindowPost(req.Body),
                "/screenshot" => await HandleScreenshotPostAsync(req.Body, ct).ConfigureAwait(false),
                "/wait" => await HandleWaitPostAsync(req.Body, ct).ConfigureAwait(false),
                "/events" => HandleEventsPost(req.Body),
                _ => (404, "Not Found", """{"error":"not_found"}"""),
            };
        }

        if (string.Equals(req.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return path switch
            {
                "/overlay/memory-file" => await HandleMemoryFileDeleteAsync(query, req.Body, ct).ConfigureAwait(false),
                _ => (404, "Not Found", """{"error":"not_found"}"""),
            };
        }

        return (405, "Method Not Allowed", """{"error":"method_not_allowed"}""");
    }

    private async Task<T> OnGameThreadAsync<T>(Func<T> func, CancellationToken ct)
    {
        if (_runtime.Scheduler.IsOnGameThread)
        {
            return func();
        }

        using var gtCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        gtCts.CancelAfter(IoTimeoutMs);
        try
        {
            return await _runtime.Scheduler.RunOnGameThreadAsync(func, gtCts.Token)
                .WaitAsync(gtCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for game thread.");
        }
    }

    private Task<(int, string, string)> InvokeDelegatedAsync(string name, string? body, CancellationToken ct) =>
        OnGameThreadAsync(() =>
        {
            if (_runtime.Overlay.TryInvokeControlAction(name, body, out string resp))
            {
                return (200, "OK", resp);
            }

            return (200, "OK", WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("available", false);
                w.WriteString("action", name);
                w.WriteString("reason", "mod_action_not_registered");
                w.WriteEndObject();
            }));
        }, ct);

    private async Task<(int, string, string)> HandleItemGetAsync(string query, CancellationToken ct)
    {
        uint inventoryId = ParseUIntQuery(query, "inventory");
        if (inventoryId == 0)
        {
            return (400, "Bad Request", """{"error":"invalid_inventory_id"}""");
        }

        uint itemId = ParseUIntQuery(query, "id");
        if (itemId == 0)
        {
            return (400, "Bad Request", """{"error":"invalid_item_id"}""");
        }

        ItemDetails? item = await OnGameThreadAsync(
            () => _runtime.Inventory.GetItemDetails(inventoryId, itemId), ct).ConfigureAwait(false);
        if (item is null)
        {
            return (404, "Not Found", """{"error":"item_not_found"}""");
        }

        return (200, "OK", WriteJson(w => WriteItemDetails(w, item)));
    }

    // 0 when the value is missing, malformed or outside the uint range the SDK ids use.
    private static uint ParseUIntQuery(string query, string key)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase))
            {
                return uint.TryParse(part[(eq + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed) ? parsed : 0;
            }
        }

        return 0;
    }

    private static void WriteItemDetails(Utf8JsonWriter w, ItemDetails item)
    {
        w.WriteStartObject();
        w.WriteNumber("itemId", item.ItemId);
        w.WriteNumber("inventoryId", item.InventoryId);
        w.WriteNumber("x", item.GridX);
        w.WriteNumber("y", item.GridY);
        w.WriteNumber("width", item.Width);
        w.WriteNumber("height", item.Height);
        w.WriteString("path", item.MetadataPath);
        w.WriteString("baseName", item.BaseName);
        w.WriteString("name", item.ItemName);
        w.WriteNumber("stackSize", item.StackSize);
        w.WriteNumber("maxStackSize", item.MaxStackSize);
        w.WriteString("rarity", item.Rarity.ToString());
        w.WriteNumber("itemLevel", item.ItemLevel);
        w.WriteNumber("requiredLevel", item.RequiredLevel);
        w.WriteNumber("quality", item.Quality);
        w.WriteBoolean("identified", item.IsIdentified);
        w.WriteBoolean("corrupted", item.IsCorrupted);
        w.WriteBoolean("mirrored", item.IsMirrored);
        w.WriteBoolean("fractured", item.IsFractured);
        w.WriteBoolean("split", item.IsSplit);
        w.WriteBoolean("synthesised", item.IsSynthesised);
        w.WriteBoolean("foil", item.IsFoil);
        w.WriteBoolean("accountBound", item.IsAccountBound);
        w.WritePropertyName("influences");
        w.WriteStartArray();
        foreach (string influence in item.InfluenceNames)
        {
            w.WriteStringValue(influence);
        }

        w.WriteEndArray();
        w.WriteNumber("mapTier", item.MapTier);
        w.WriteNumber("gemLevel", item.GemLevel);
        w.WritePropertyName("mods");
        w.WriteStartObject();
        WriteMods(w, "implicit", item.ImplicitMods);
        WriteMods(w, "explicit", item.ExplicitMods);
        WriteMods(w, "crafted", item.CraftedMods);
        WriteMods(w, "fractured", item.FracturedMods);
        WriteMods(w, "enchant", item.EnchantMods);
        WriteMods(w, "scourge", item.ScourgeMods);
        WriteMods(w, "hidden", item.HiddenMods);
        w.WriteEndObject();
        w.WritePropertyName("sockets");
        w.WriteStartArray();
        foreach (ItemSocketInfo socket in item.Sockets.Sockets)
        {
            w.WriteStartObject();
            w.WriteNumber("index", socket.Index);
            w.WriteNumber("group", socket.Group);
            w.WriteString("color", socket.ColorCode);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteMods(Utf8JsonWriter w, string name, IReadOnlyList<ItemModInfo> mods)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (ItemModInfo mod in mods)
        {
            w.WriteStartObject();
            w.WriteString("id", mod.Id);
            w.WriteString("name", mod.Name);
            w.WriteNumber("generationType", mod.GenerationType);
            w.WriteNumber("domain", mod.Domain);
            w.WritePropertyName("values");
            w.WriteStartArray();
            foreach (int value in mod.Values)
            {
                w.WriteNumberValue(value);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private string BuildHealthJson()
    {
        OverlayState st = _runtime.Overlay.GetState();
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("sdkVersion", SdkVersion.Current);
            w.WriteString("buildVersion", _runtime.Addresses.BuildVersion);
            w.WriteString("backend", st.Backend.ToString());
            w.WriteBoolean("overlayInitialized", st.IsInitialized);
            w.WriteBoolean("overlayVisible", st.IsVisible);
            w.WriteNumber("width", st.DisplayWidth);
            w.WriteNumber("height", st.DisplayHeight);
            w.WriteNumber("scale", st.EffectiveScale);
            w.WriteNumber("fps", st.Fps);
            w.WriteNumber("frameMs", st.FrameMs);
            w.WriteNumber("frameCount", _runtime.FrameCount);
            w.WriteNumber("loadedMods", _runtime.Loader.LoadedMods.Count);
            w.WriteBoolean("handshakeComplete", _runtime.LastServerHandshake is not null);
            w.WriteEndObject();
        });
    }

    private string BuildStateJson()
    {
        OverlayState st = _runtime.Overlay.GetState();
        AreaInfo? area = _runtime.Bridge.GetAreaInfo();
        WorldEntitySnapshot? player = _runtime.World.GetLocalPlayer();
        EntityLifePoolsSnapshot? pools = _runtime.World.GetEntityLifePools(0);

        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("buildVersion", _runtime.Addresses.BuildVersion);
            w.WriteNumber("frameCount", _runtime.FrameCount);
            w.WriteBoolean("handshakeComplete", _runtime.LastServerHandshake is not null);
            w.WritePropertyName("overlay");
            w.WriteStartObject();
            w.WriteString("backend", st.Backend.ToString());
            w.WriteBoolean("initialized", st.IsInitialized);
            w.WriteBoolean("visible", st.IsVisible);
            w.WriteNumber("width", st.DisplayWidth);
            w.WriteNumber("height", st.DisplayHeight);
            w.WriteNumber("scale", st.EffectiveScale);
            w.WriteNumber("fps", st.Fps);
            w.WriteNumber("frameMs", st.FrameMs);
            w.WriteNumber("renderedFrames", st.RenderedFrames);
            w.WriteNumber("textures", st.TextureCount);
            w.WriteEndObject();

            if (area is not null)
            {
                w.WritePropertyName("area");
                w.WriteStartObject();
                w.WriteString("id", area.AreaId);
                w.WriteString("name", area.AreaName);
                w.WriteNumber("hash16", area.Hash16);
                w.WriteNumber("seed", area.AreaSeed);
                w.WriteNumber("level", area.AreaLevel);
                w.WriteBoolean("isTown", area.IsTown);
                w.WriteBoolean("isHideout", area.IsHideout);
                w.WriteEndObject();
            }

            if (player is not null)
            {
                w.WritePropertyName("player");
                w.WriteStartObject();
                w.WriteNumber("entityId", player.EntityId);
                w.WriteNumber("gridX", player.GridX);
                w.WriteNumber("gridY", player.GridY);
                w.WriteNumber("worldX", player.Position.X);
                w.WriteNumber("worldY", player.Position.Y);
                w.WriteNumber("worldZ", player.Position.Z);
                w.WriteNumber("life", pools?.Life.Current ?? player.Hp);
                w.WriteNumber("maxLife", pools?.Life.Maximum ?? player.MaxHp);
                if (pools is not null)
                {
                    w.WriteNumber("lifeReserved", pools.Life.TotalReserved);
                    w.WriteNumber("mana", pools.Mana.Current);
                    w.WriteNumber("maxMana", pools.Mana.Maximum);
                    w.WriteNumber("manaReserved", pools.Mana.TotalReserved);
                    w.WriteNumber("energyShield", pools.EnergyShield.Current);
                    w.WriteNumber("maxEnergyShield", pools.EnergyShield.Maximum);
                    w.WriteNumber("esReserved", pools.EnergyShield.TotalReserved);
                }

                w.WriteEndObject();
            }

            w.WriteEndObject();
        });
    }

    private string BuildStatsJson()
    {
        IReadOnlyDictionary<int, int> stats = _runtime.Stats.GetLocalPlayerStats();
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", stats.Count);
            w.WritePropertyName("stats");
            w.WriteStartArray();
            foreach (KeyValuePair<int, int> kv in stats.OrderBy(static k => k.Key))
            {
                w.WriteStartObject();
                w.WriteNumber("id", kv.Key);
                w.WriteNumber("value", kv.Value);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private async Task<(int Status, string Reason, string Body)> HandleEntitiesGetAsync(string query, CancellationToken ct)
    {
        string? prefix = GetQueryString(query, "prefix");
        if (prefix is not null &&
            (prefix.Length == 0 || prefix.Contains('\0') || Encoding.UTF8.GetByteCount(prefix) > EntitiesPrefixMaxBytes))
        {
            return (400, "Bad Request", """{"error":"invalid_prefix"}""");
        }

        // Parsed as long so a huge limit still means "as many as allowed" instead of falling back to the default.
        int limit = (int)Math.Clamp(ParseLongQuery(query, "limit", EntitiesDefaultLimit), 1, EntitiesMaxLimit);
        var worldQuery = new WorldEntityQuery(MetadataPrefix: prefix, MaxResults: limit);
        // Only the world snapshot needs the game thread. Serializing up to 4096 rows can wait until afterwards.
        IReadOnlyList<WorldEntitySnapshot> entities =
            await OnGameThreadAsync(() => _runtime.World.GetEntities(worldQuery), ct).ConfigureAwait(false);
        return (200, "OK", BuildEntitiesJson(entities));
    }

    private static string BuildEntitiesJson(IReadOnlyList<WorldEntitySnapshot> entities)
    {
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", entities.Count);
            w.WritePropertyName("entities");
            w.WriteStartArray();
            foreach (WorldEntitySnapshot e in entities)
            {
                w.WriteStartObject();
                w.WriteNumber("id", e.EntityId);
                w.WriteString("path", e.MetadataPath);
                w.WriteString("kind", e.Kind.ToString());
                w.WriteNumber("gridX", e.GridX);
                w.WriteNumber("gridY", e.GridY);
                w.WriteNumber("hp", e.Hp);
                w.WriteNumber("maxHp", e.MaxHp);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private string BuildPanelsJson()
    {
        PreGameScreen scr = _runtime.Screens.CurrentPreGameScreen;
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("screen", scr.ToString());
            w.WriteBoolean("inGame", scr == PreGameScreen.InGame);
            w.WriteString("activePanels", _runtime.Screens.ActivePanels.ToString());
            w.WriteBoolean("overlayVisible", _runtime.Overlay.IsVisible);
            w.WriteEndObject();
        });
    }

    private string BuildHoverJson()
    {
        HoveredItemInfo? item = _runtime.Hover.HoveredItem;
        CursorItemInfo? cursor = _runtime.Hover.CursorItem;
        IUiControl? control = _runtime.Hover.HoveredControl;
        CameraState camera = _runtime.Bridge.GetCameraState();
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WritePropertyName("control");
            if (control is null)
            {
                w.WriteNullValue();
            }
            else
            {
                UiRect rc = control.Rect;
                w.WriteStartObject();
                w.WriteString("id", control.Id);
                w.WriteString("type", control.ControlType);
                w.WriteString("path", control.Path);
                w.WriteNumber("x", SafeFinite(rc.X));
                w.WriteNumber("y", SafeFinite(rc.Y));
                w.WriteNumber("width", SafeFinite(rc.Width));
                w.WriteNumber("height", SafeFinite(rc.Height));
                WriteScreenRect(w, rc, camera);
                w.WriteEndObject();
            }

            w.WritePropertyName("item");
            if (item is null) w.WriteNullValue(); else WriteItem(w, item);
            w.WritePropertyName("cursorItem");
            if (cursor is null)
            {
                w.WriteNullValue();
            }
            else
            {
                w.WriteStartObject();
                w.WriteString("mode", cursor.Mode.ToString());
                w.WriteNumber("itemId", cursor.ItemId);
                w.WriteNumber("sourceInventoryId", cursor.SourceInventoryId);
                w.WriteNumber("sourceX", cursor.SourceGridX);
                w.WriteNumber("sourceY", cursor.SourceGridY);
                w.WriteNumber("width", cursor.Width);
                w.WriteNumber("height", cursor.Height);
                w.WriteString("path", cursor.MetadataPath);
                w.WriteString("baseName", cursor.BaseName);
                w.WriteNumber("stackSize", cursor.StackSize);
                w.WriteNumber("maxStackSize", cursor.MaxStackSize);
                w.WriteString("rarity", cursor.Rarity.ToString());
                w.WriteBoolean("identified", cursor.IsIdentified);
                w.WriteBoolean("corrupted", cursor.IsCorrupted);
                w.WriteBoolean("shiftKeep", cursor.ShiftKeep);
                w.WriteEndObject();
            }

            w.WriteEndObject();
        });
    }

    private async Task<(int, string, string)> HandleActorGetAsync(string query, CancellationToken ct)
    {
        uint id = ParseUIntQuery(query, "id");
        if (id == 0)
        {
            return (400, "Bad Request", """{"error":"invalid_entity_id"}""");
        }

        (ActorStateInfo? state, IReadOnlyList<ActorSkillInfo> skills, IReadOnlyList<ActiveBuffInfo> buffs) =
            await OnGameThreadAsync(() => (_runtime.Player.GetActorState(id), _runtime.Player.GetSkills(id), _runtime.Buffs.GetBuffs(id)), ct)
                .ConfigureAwait(false);
        if (state is null)
        {
            return (404, "Not Found", """{"error":"actor_not_found"}""");
        }

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("id", state.EntityId);
            w.WriteNumber("animation", state.CurrentAnimationId);
            w.WriteNumber("previousAnimation", state.PreviousAnimationId);
            w.WriteBoolean("executingAction", state.IsExecutingAction);
            w.WriteBoolean("moving", state.IsMoving);
            w.WriteBoolean("dead", state.IsDead);
            // The native current action holds the skill's action type id (Einhar's "melee" skill 0x4000 acts as 0xB188),
            // so the skill list resolves it to the skill id the server sent and the skill's internal id.
            w.WriteNumber("actionId", state.CurrentSkillId);
            ActorSkillInfo? current = state.CurrentSkillId == 0 ? null : skills.FirstOrDefault(s => s.ActionTypeId == state.CurrentSkillId);
            if (current is null)
            {
                w.WriteNull("skillId");
            }
            else
            {
                w.WriteNumber("skillId", current.SkillId);
            }

            // Most granted skills (an NPC's basic actions) have an empty internal id: null as for no entry.
            w.WriteString("skill", string.IsNullOrEmpty(current?.InternalId) ? null : current.InternalId);
            w.WriteNumber("actionSeq", state.CurrentActionSeq);
            w.WriteNumber("targetId", state.TargetEntityId);
            w.WriteNumber("targetGridX", state.TargetGridX);
            w.WriteNumber("targetGridY", state.TargetGridY);
            w.WriteNumber("queuedSkillId", state.QueuedSkillId);
            w.WritePropertyName("skills");
            w.WriteStartArray();
            foreach (ActorSkillInfo s in skills)
            {
                w.WriteStartObject();
                w.WriteNumber("id", s.SkillId);
                w.WriteNumber("actionTypeId", s.ActionTypeId);
                w.WriteString("internalId", s.InternalId);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WritePropertyName("buffs");
            w.WriteStartArray();
            foreach (ActiveBuffInfo b in buffs)
            {
                w.WriteStartObject();
                w.WriteString("id", b.BuffId);
                w.WriteString("name", b.DisplayName);
                w.WriteNumber("sourceId", b.SourceEntityId);
                w.WriteNumber("skillId", b.SkillId);
                if (float.IsFinite(b.TimeLeft))
                {
                    w.WriteNumber("timeLeft", b.TimeLeft);
                }
                else
                {
                    w.WriteNull("timeLeft"); // a permanent buff (aura) has no finite time left; JSON has no Infinity
                }
                w.WriteBoolean("debuff", b.IsDebuff);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }));
    }

    private async Task<(int, string, string)> HandleInventoryGetAsync(string query, CancellationToken ct)
    {
        uint id = ParseUIntQuery(query, "id");
        if (id == 0)
        {
            return (400, "Bad Request", """{"error":"invalid_inventory_id"}""");
        }

        InventorySnapshot? inv = await OnGameThreadAsync(() => _runtime.Inventory.GetInventory(id), ct).ConfigureAwait(false);
        if (inv is null)
        {
            return (404, "Not Found", """{"error":"inventory_not_found"}""");
        }

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("id", inv.InventoryId);
            w.WriteNumber("type", inv.InventoryType);
            w.WriteNumber("width", inv.Width);
            w.WriteNumber("height", inv.Height);
            w.WriteNumber("count", inv.Items.Count);
            w.WritePropertyName("items");
            w.WriteStartArray();
            foreach (HoveredItemInfo item in inv.Items.OrderBy(static i => i.GridY).ThenBy(static i => i.GridX))
            {
                WriteItem(w, item);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }));
    }

    private Task<(int, string, string)> HandleUiGetAsync(string query, CancellationToken ct)
    {
        string? windowId = GetQueryString(query, "window");
        if (windowId is null)
        {
            return OnGameThreadAsync(() =>
            {
                _runtime.Screens.SyncInGameUiHandle();
                (IUiWindow Window, bool Unnamed)[] windows =
                [
                    .. _runtime.Ui.OpenWindows.Select(static x => (x, false))
                        .Concat(_runtime.Ui.GetUnnamedEmbeddedRootWindows().Select(static x => (x, true)))
                        .OrderBy(static x => x.Item1.Id, StringComparer.OrdinalIgnoreCase),
                ];
                return (200, "OK", WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteNumber("count", windows.Length);
                    w.WritePropertyName("windows");
                    w.WriteStartArray();
                    foreach ((IUiWindow win, bool unnamed) in windows)
                    {
                        w.WriteStartObject();
                        w.WriteString("id", win.Id);
                        w.WriteString("sourcePath", win.SourcePath);
                        w.WriteBoolean("open", win.IsOpen);
                        w.WriteBoolean("visible", IsShown(win));
                        w.WriteBoolean("unnamed", unnamed);
                        w.WriteEndObject();
                    }

                    w.WriteEndArray();
                    w.WriteEndObject();
                }));
            }, ct);
        }

        if (windowId.Length == 0)
        {
            return Task.FromResult((400, "Bad Request", """{"error":"invalid_window"}"""));
        }

        return OnGameThreadAsync(() =>
        {
            _runtime.Screens.SyncInGameUiHandle();
            // Named windows win; an unnamed embedded window answers to its .ui root id (first match if several share it).
            IUiWindow? win = _runtime.Ui.GetWindow(windowId)
                ?? _runtime.Ui.GetUnnamedEmbeddedRootWindows().FirstOrDefault(x => string.Equals(x.Id, windowId, StringComparison.OrdinalIgnoreCase));
            if (win is null)
            {
                return (404, "Not Found", """{"error":"window_not_found"}""");
            }

            CameraState camera = _runtime.Bridge.GetCameraState();
            bool parentShown;
            try
            {
                parentShown = win.Parent is not { } parent || IsShown(parent);
            }
            catch
            {
                parentShown = false;
            }

            int budget = MaxUiTreeNodes;
            bool truncated = false;
            return (200, "OK", WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("window", win.Id);
                w.WriteString("sourcePath", win.SourcePath);
                w.WriteBoolean("open", win.IsOpen);
                w.WritePropertyName("root");
                WriteUiNode(w, win, parentShown, 1, camera, ref budget, ref truncated);
                w.WriteBoolean("truncated", truncated);
                w.WriteEndObject();
            }));
        }, ct);
    }

    // Each node reads native text/visibility/rect, so a runaway tree (e.g. thousands of list rows) is cut off.
    private const int MaxUiTreeNodes = 5000;

    // Two JSON levels per node; Utf8JsonWriter's default MaxDepth is 1000.
    private const int MaxUiTreeDepth = 200;

    // The window and every control above it are visible (a control's own Visible ignores hidden ancestors).
    // Bounded and exception-guarded so a native parent cycle or disposed ancestor never hangs the game thread or drops HTTP.
    private static bool IsShown(IUiControl c)
    {
        try
        {
            IUiControl? cur = c;
            for (int steps = 0; cur is not null; steps++)
            {
                if (steps >= MaxUiTreeDepth)
                {
                    return false;
                }

                if (!cur.Visible)
                {
                    return false;
                }

                cur = cur.Parent;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static float SafeFinite(float value) => float.IsFinite(value) ? value : 0f;

    private static void WriteUiNode(Utf8JsonWriter w, IUiControl c, bool parentShown, int depth, CameraState camera, ref int budget, ref bool truncated)
    {
        budget--;
        string id = string.Empty;
        string type, path, text;
        bool visible, enabled;
        bool? isChecked;
        UiRect rc;
        IUiControl[] children;
        try
        {
            id = c.Id;
            type = c.ControlType;
            path = c.Path;
            text = c.Text;
            visible = parentShown && c.Visible;
            enabled = c.IsEnabled;
            isChecked = c is ICheckBox box ? box.IsChecked : null;
            rc = c.Rect;
            children = [.. c.Children];
        }
        catch (Exception ex)
        {
            // One control that can't be read (a custom control's getter, a node destroyed mid-walk) doesn't fail the tree.
            w.WriteStartObject();
            w.WriteString("id", id);
            w.WriteString("error", ex.GetType().Name + ": " + ex.Message);
            w.WritePropertyName("children");
            w.WriteStartArray();
            w.WriteEndArray();
            w.WriteEndObject();
            return;
        }

        w.WriteStartObject();
        w.WriteString("id", id);
        w.WriteString("type", type);
        w.WriteString("path", path);
        w.WriteString("text", text);
        w.WriteBoolean("visible", visible);
        w.WriteBoolean("enabled", enabled);
        if (isChecked is bool on)
        {
            w.WriteBoolean("checked", on);
        }

        w.WriteNumber("x", SafeFinite(rc.X));
        w.WriteNumber("y", SafeFinite(rc.Y));
        w.WriteNumber("width", SafeFinite(rc.Width));
        w.WriteNumber("height", SafeFinite(rc.Height));
        WriteScreenRect(w, rc, camera);
        w.WritePropertyName("children");
        w.WriteStartArray();
        if (children.Length > 0 && depth >= MaxUiTreeDepth)
        {
            truncated = true;
        }
        else
        {
            foreach (IUiControl child in children)
            {
                if (budget <= 0)
                {
                    truncated = true;
                    break;
                }

                WriteUiNode(w, child, visible, depth + 1, camera, ref budget, ref truncated);
            }
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    // Rect is in the 1600-high virtual UI space; scripts click in client pixels. An empty or non-finite rect means it could not be read.
    private static void WriteScreenRect(Utf8JsonWriter w, UiRect rc, CameraState camera)
    {
        w.WritePropertyName("screen");
        if (float.IsFinite(rc.X) && float.IsFinite(rc.Y) && float.IsFinite(rc.Width) && float.IsFinite(rc.Height)
            && rc.Width > 0f && rc.Height > 0f
            && camera.TryVirtualUiToClientPixels(rc.X, rc.Y, out float sx, out float sy)
            && camera.TryVirtualUiToClientPixels(rc.X + rc.Width, rc.Y + rc.Height, out float ex, out float ey)
            && float.IsFinite(sx) && float.IsFinite(sy) && float.IsFinite(ex) && float.IsFinite(ey)
            && float.IsFinite(ex - sx) && float.IsFinite(ey - sy))
        {
            w.WriteStartObject();
            w.WriteNumber("x", sx);
            w.WriteNumber("y", sy);
            w.WriteNumber("width", ex - sx);
            w.WriteNumber("height", ey - sy);
            w.WriteEndObject();
        }
        else
        {
            w.WriteNullValue();
        }
    }

    private static void WriteItem(Utf8JsonWriter w, HoveredItemInfo item)
    {
        w.WriteStartObject();
        w.WriteNumber("itemId", item.ItemId);
        w.WriteNumber("inventoryId", item.InventoryId);
        w.WriteNumber("x", item.GridX);
        w.WriteNumber("y", item.GridY);
        w.WriteNumber("width", item.Width);
        w.WriteNumber("height", item.Height);
        w.WriteString("path", item.MetadataPath);
        w.WriteString("baseName", item.BaseName);
        w.WriteNumber("stackSize", item.StackSize);
        w.WriteNumber("maxStackSize", item.MaxStackSize);
        w.WriteString("rarity", item.Rarity.ToString());
        w.WriteBoolean("identified", item.IsIdentified);
        w.WriteBoolean("corrupted", item.IsCorrupted);
        w.WriteNumber("itemLevel", item.ItemLevel);
        w.WriteNumber("itemClassId", item.ItemClassId);
        w.WriteEndObject();
    }

    private string BuildTabsJson()
    {
        IReadOnlyList<OverlayRegisteredTab> tabs = _runtime.Overlay.RegisteredTabs;
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", tabs.Count);
            w.WritePropertyName("tabs");
            w.WriteStartArray();
            foreach (OverlayRegisteredTab t in tabs)
            {
                w.WriteStartObject();
                w.WriteString("id", t.Descriptor.Id);
                w.WriteString("label", t.Descriptor.Label);
                w.WriteString("group", t.Descriptor.Group);
                w.WriteNumber("order", t.Descriptor.Order);
                w.WriteString("ownerModId", t.Descriptor.OwnerModId ?? string.Empty);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private static bool IsValidActionRouteName(string actionName)
    {
        if (string.IsNullOrWhiteSpace(actionName) ||
            actionName.Length > 128 ||
            actionName.Contains("..", StringComparison.Ordinal) ||
            actionName.Contains('\\', StringComparison.Ordinal) ||
            actionName.StartsWith('/') ||
            actionName.EndsWith('/'))
        {
            return false;
        }

        int slash = actionName.IndexOf('/');
        if (slash >= 0)
        {
            // At most one namespace separator (<modId>/<actionName>) with non-empty segments.
            if (slash == 0 || slash == actionName.Length - 1 || actionName.IndexOf('/', slash + 1) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    private string BuildActionsJson()
    {
        IReadOnlyList<string> actions = _runtime.Overlay.GetRegisteredControlActions();
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", actions.Count);
            w.WritePropertyName("actions");
            w.WriteStartArray();
            foreach (string action in actions)
            {
                w.WriteStringValue(action);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private string BuildLogsJson(int limit)
    {
        IReadOnlyList<OverlayLogEntry> logs = _runtime.Overlay.GetRecentLogs(limit);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("count", logs.Count);
            w.WritePropertyName("logs");
            w.WriteStartArray();
            foreach (OverlayLogEntry l in logs)
            {
                w.WriteStartObject();
                w.WriteNumber("seq", l.Sequence);
                w.WriteString("source", l.Source);
                w.WriteString("level", l.Level);
                w.WriteString("message", l.Message);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    // Game thread. Logs received lines and never hides one, except ##NM protocol lines: the shim hides those only while
    // no handler is registered, so returning true keeps ctl from revealing them (undecodable ones included).
    private bool OnIncomingChat(string sender, string text)
    {
        string safeText = text ?? string.Empty;
        string safeSender = sender ?? string.Empty;
        if (safeText.StartsWith(MessageCodec.ServerChatPrefix, StringComparison.Ordinal))
        {
            return true;
        }

        lock (_chatLog)
        {
            _chatLog.Enqueue(new ChatLogEntry(++_chatSeq, safeSender, CutLine(safeText)));
            if (_chatLog.Count > ChatLogCapacity)
            {
                _chatLog.Dequeue();
            }
        }

        return false;
    }

    private static string CutLine(string text)
    {
        if (text.Length <= ChatLineMaxChars)
        {
            return text;
        }

        // Never split a surrogate pair: a lone half breaks strict JSON readers.
        int n = char.IsHighSurrogate(text[ChatLineMaxChars - 1]) ? ChatLineMaxChars - 1 : ChatLineMaxChars;
        return text[..n];
    }

    private string BuildChatJson(long after, int limit)
    {
        limit = Math.Clamp(limit, 1, ChatLogCapacity);
        List<ChatLogEntry> lines = new(limit);
        long last;
        bool missed;
        lock (_chatLog)
        {
            last = _chatSeq;
            // A cursor beyond the newest line can only come from an earlier client session: start again from the oldest line.
            after = after < 0 || after > last ? 0 : after;
            missed = _chatLog.Count > 0 && after + 1 < _chatLog.Peek().Seq;
            foreach (ChatLogEntry e in _chatLog)
            {
                if (e.Seq > after)
                {
                    lines.Add(e);
                    if (lines.Count == limit)
                    {
                        break;
                    }
                }
            }
        }

        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteNumber("next", lines.Count > 0 ? lines[^1].Seq : after);
            w.WriteNumber("last", last);
            w.WriteBoolean("missed", missed);
            w.WritePropertyName("lines");
            w.WriteStartArray();
            foreach (ChatLogEntry e in lines)
            {
                w.WriteStartObject();
                w.WriteNumber("seq", e.Seq);
                w.WriteString("sender", e.Sender);
                w.WriteString("text", e.Text);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private static long ParseLongQuery(string query, string key, long defaultValue)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(part[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                return parsed;
            }
        }

        return defaultValue;
    }

    private sealed record ChatLogEntry(long Seq, string Sender, string Text);

    private async Task<(int, string, string)> HandleOverlayPostAsync(string body, CancellationToken ct)
    {
        using JsonDocument doc = ParseJsonBody(body);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("toggle", out JsonElement tog) && tog.ValueKind == JsonValueKind.True)
        {
            _runtime.Overlay.IsVisible = !_runtime.Overlay.IsVisible;
        }
        else if (root.TryGetProperty("visible", out JsonElement vis) && (vis.ValueKind == JsonValueKind.True || vis.ValueKind == JsonValueKind.False))
        {
            _runtime.Overlay.IsVisible = vis.GetBoolean();
        }

        if (root.TryGetProperty("scale", out JsonElement sc) && sc.ValueKind == JsonValueKind.Number)
        {
            if (!sc.TryGetSingle(out float scaleVal) || !float.IsFinite(scaleVal))
            {
                return (400, "Bad Request", """{"error":"invalid_scale"}""");
            }

            _runtime.Overlay.SetConfig(_runtime.Overlay.Config with { ScaleOverride = scaleVal });
        }

        if (root.TryGetProperty("page", out JsonElement pg) && pg.ValueKind == JsonValueKind.String)
        {
            await OnGameThreadAsync(() => _runtime.Overlay.TryInvokeControlAction("navigate", body, out _), ct).ConfigureAwait(false);
        }

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteBoolean("visible", _runtime.Overlay.IsVisible);
            w.WriteEndObject();
        }));
    }

    private static string StripQuery(string rawPath, out string query)
    {
        int q = rawPath.IndexOf('?');
        if (q < 0)
        {
            query = string.Empty;
            return rawPath;
        }

        query = rawPath[(q + 1)..];
        return rawPath[..q];
    }

    private async Task HandleEventsStreamAsync(
        TcpClient client,
        NetworkStream stream,
        string query,
        Dictionary<string, string> headers)
    {
        client.ReceiveTimeout = 0;
        client.SendTimeout = 10000;

        HashSet<string>? topics = null;
        string? rawTopics = GetQueryString(query, "topics");
        if (!string.IsNullOrWhiteSpace(rawTopics))
        {
            topics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in rawTopics.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length > 0 && trimmed != "*")
                {
                    topics.Add(trimmed);
                }
            }

            if (topics.Count == 0)
            {
                topics = null;
            }
        }

        long afterSeq = ParseLongQuery(query, "after", 0);
        if (afterSeq <= 0 &&
            headers.TryGetValue("last-event-id", out string? lastIdRaw) &&
            long.TryParse(lastIdRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLastId) &&
            parsedLastId > 0)
        {
            afterSeq = parsedLastId;
        }

        using OverlayEventStream.Subscription sub = _eventStream.Subscribe(topics, afterSeq);
        using var disconnectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        CancellationToken sseToken = disconnectCts.Token;

        byte[] headerBytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/event-stream; charset=utf-8\r\n" +
            "Cache-Control: no-cache, no-store\r\n" +
            "Connection: keep-alive\r\n" +
            "X-Accel-Buffering: no\r\n" +
            "\r\n" +
            ": connected\n\n");

        async Task WriteSseChunkAsync(ReadOnlyMemory<byte> chunk)
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(sseToken);
            writeCts.CancelAfter(_sseWriteTimeout);
            await stream.WriteAsync(chunk, writeCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
        }

        Task? disconnectProbe = null;
        byte[] pingBytes = Encoding.ASCII.GetBytes(": ping\n\n");
        try
        {
            await WriteSseChunkAsync(headerBytes).ConfigureAwait(false);

            // Background read probe detects peer disconnect promptly without waiting for the 15s keepalive.
            disconnectProbe = Task.Run(async () =>
            {
                byte[] probe = new byte[1];
                try
                {
                    while (!sseToken.IsCancellationRequested)
                    {
                        int n = await stream.ReadAsync(probe, sseToken).ConfigureAwait(false);
                        if (n <= 0)
                        {
                            break;
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    try { disconnectCts.Cancel(); } catch (ObjectDisposedException) { }
                }
            });

            while (!sseToken.IsCancellationRequested)
            {
                bool hasData;
                using (var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(sseToken))
                {
                    keepaliveCts.CancelAfter(_sseKeepaliveInterval);
                    try
                    {
                        hasData = await sub.Reader.WaitToReadAsync(keepaliveCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!sseToken.IsCancellationRequested)
                    {
                        await WriteSseChunkAsync(pingBytes).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!hasData)
                {
                    break;
                }

                while (sub.Reader.TryRead(out OverlayStreamEvent? ev))
                {
                    byte[] frameBytes = Encoding.UTF8.GetBytes(OverlayEventStream.FormatSseFrame(ev));
                    await WriteSseChunkAsync(frameBytes).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            try { disconnectCts.Cancel(); } catch (ObjectDisposedException) { }
            try { client.Client.Shutdown(SocketShutdown.Both); } catch { }
            if (disconnectProbe is not null)
            {
                try { await disconnectProbe.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task<(int, string, string)> HandleMemoryFilePostAsync(string body, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string? rawPath;
        bool invalidate;
        bool clear;
        bool hasContentBase64;
        string b64 = string.Empty;
        try
        {
            using JsonDocument doc = ParseJsonBody(body);
            JsonElement r = doc.RootElement;

            rawPath = r.TryGetProperty("virtualPath", out JsonElement pe) && pe.ValueKind == JsonValueKind.String
                ? pe.GetString()
                : null;
            invalidate = !r.TryGetProperty("invalidate", out JsonElement ie) || ie.ValueKind != JsonValueKind.False;
            clear = r.TryGetProperty("clear", out JsonElement ce) && ce.ValueKind == JsonValueKind.True;
            hasContentBase64 = r.TryGetProperty("contentBase64", out JsonElement be) && be.ValueKind == JsonValueKind.String;
            if (hasContentBase64)
            {
                b64 = be.GetString() ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            return (400, "Bad Request", """{"ok":false,"error":"malformed_body"}""");
        }

        if (!FileOverlayService.TryValidateMemoryOverlayPath(rawPath, out string normalizedPath, out string pathErr))
        {
            return (400, "Bad Request", WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", false);
                w.WriteString("error", pathErr);
                w.WriteEndObject();
            }));
        }

        if (clear)
        {
            return await ClearMemoryFileCoreAsync(normalizedPath, invalidate, sw, ct).ConfigureAwait(false);
        }

        if (!hasContentBase64)
        {
            return (400, "Bad Request", """{"ok":false,"error":"missing_content_base64"}""");
        }

        byte[] decoded;
        try
        {
            decoded = b64.Length == 0 ? [] : Convert.FromBase64String(b64);
        }
        catch (FormatException)
        {
            return (400, "Bad Request", """{"ok":false,"error":"invalid_base64"}""");
        }

        if (decoded.Length > FileOverlayService.MaxMemoryOverlayFileBytes)
        {
            return (413, "Payload Too Large", """{"ok":false,"error":"file_too_large"}""");
        }

        try
        {
            normalizedPath = _runtime.FileOverlayService.SetMemoryOverlayFile(normalizedPath, decoded);
        }
        catch (InvalidOperationException)
        {
            return (413, "Payload Too Large", """{"ok":false,"error":"memory_overlay_budget_exceeded"}""");
        }

        NmStatus invalidateStatus = NmStatus.Ok;
        bool invalidated = false;
        if (invalidate)
        {
            invalidateStatus = await OnGameThreadAsync(
                () => _runtime.FileOverlayService.InvalidateOverlayPath(normalizedPath),
                ct).ConfigureAwait(false);
            invalidated = invalidateStatus == NmStatus.Ok;
        }

        string? invalidateStatusStr = invalidate ? invalidateStatus.ToString() : null;
        sw.Stop();
        _eventStream.PublishMemoryFile(normalizedPath, decoded.Length, cleared: false, invalidated, sw.ElapsedMilliseconds, invalidateStatusStr);

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("virtualPath", normalizedPath);
            w.WriteNumber("bytes", decoded.Length);
            w.WriteBoolean("invalidated", invalidated);
            if (!string.IsNullOrEmpty(invalidateStatusStr))
            {
                w.WriteString("invalidateStatus", invalidateStatusStr);
            }

            w.WriteNumber("elapsedMs", sw.ElapsedMilliseconds);
            w.WriteEndObject();
        }));
    }

    private async Task<(int, string, string)> HandleMemoryFileDeleteAsync(string query, string body, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string? rawPath = GetQueryString(query, "virtualPath") ?? GetQueryString(query, "path");
        bool invalidate = !string.Equals(GetQueryString(query, "invalidate"), "false", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = ParseJsonBody(body);
                JsonElement r = doc.RootElement;
                if (string.IsNullOrWhiteSpace(rawPath) &&
                    r.TryGetProperty("virtualPath", out JsonElement pe) &&
                    pe.ValueKind == JsonValueKind.String)
                {
                    rawPath = pe.GetString();
                }

                if (r.TryGetProperty("invalidate", out JsonElement ie) && ie.ValueKind == JsonValueKind.False)
                {
                    invalidate = false;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or EncoderFallbackException)
            {
                return (400, "Bad Request", """{"ok":false,"error":"malformed_body"}""");
            }
        }

        if (!FileOverlayService.TryValidateMemoryOverlayPath(rawPath, out string normalizedPath, out string pathErr))
        {
            return (400, "Bad Request", WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", false);
                w.WriteString("error", pathErr);
                w.WriteEndObject();
            }));
        }

        return await ClearMemoryFileCoreAsync(normalizedPath, invalidate, sw, ct).ConfigureAwait(false);
    }

    private async Task<(int, string, string)> ClearMemoryFileCoreAsync(
        string normalizedPath,
        bool invalidate,
        Stopwatch sw,
        CancellationToken ct)
    {
        bool existed = _runtime.FileOverlayService.RemoveMemoryOverlayFile(normalizedPath, out string canonicalPath);
        NmStatus invalidateStatus = NmStatus.Ok;
        bool invalidated = false;
        if (invalidate)
        {
            invalidateStatus = await OnGameThreadAsync(
                () => _runtime.FileOverlayService.InvalidateOverlayPath(canonicalPath),
                ct).ConfigureAwait(false);
            invalidated = invalidateStatus == NmStatus.Ok;
        }

        string? invalidateStatusStr = invalidate ? invalidateStatus.ToString() : null;
        sw.Stop();
        _eventStream.PublishMemoryFile(canonicalPath, 0, cleared: true, invalidated, sw.ElapsedMilliseconds, invalidateStatusStr);

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("virtualPath", canonicalPath);
            w.WriteNumber("bytes", 0);
            w.WriteBoolean("cleared", true);
            w.WriteBoolean("existed", existed);
            w.WriteBoolean("invalidated", invalidated);
            if (!string.IsNullOrEmpty(invalidateStatusStr))
            {
                w.WriteString("invalidateStatus", invalidateStatusStr);
            }

            w.WriteNumber("elapsedMs", sw.ElapsedMilliseconds);
            w.WriteEndObject();
        }));
    }

    private async Task<(int, string, string)> HandleHotReloadPostAsync(string body, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string scope;
        List<string> validatedPaths = [];
        try
        {
            using JsonDocument doc = ParseJsonBody(body);
            JsonElement r = doc.RootElement;

            bool hasPathsProp = r.TryGetProperty("paths", out JsonElement pathsEl);
            if (r.TryGetProperty("scope", out JsonElement se))
            {
                if (se.ValueKind != JsonValueKind.String)
                {
                    return (400, "Bad Request", """{"ok":false,"error":"invalid_scope"}""");
                }

                scope = (se.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            }
            else
            {
                scope = hasPathsProp && pathsEl.ValueKind == JsonValueKind.Array && pathsEl.GetArrayLength() > 0
                    ? "paths"
                    : "all";
            }

            if (scope is not ("all" or "paths"))
            {
                return (400, "Bad Request", """{"ok":false,"error":"invalid_scope"}""");
            }

            if (scope == "paths")
            {
                if (!hasPathsProp || pathsEl.ValueKind != JsonValueKind.Array)
                {
                    return (400, "Bad Request", """{"ok":false,"error":"missing_paths"}""");
                }

                int count = pathsEl.GetArrayLength();
                if (count == 0 || count > MaxHotReloadPaths)
                {
                    return (400, "Bad Request", """{"ok":false,"error":"invalid_paths_count"}""");
                }

                foreach (JsonElement item in pathsEl.EnumerateArray())
                {
                    string? raw = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    if (!FileOverlayService.TryValidateMemoryOverlayPath(raw, out string norm, out string err))
                    {
                        return (400, "Bad Request", WriteJson(w =>
                        {
                            w.WriteStartObject();
                            w.WriteBoolean("ok", false);
                            w.WriteString("error", err);
                            w.WriteEndObject();
                        }));
                    }

                    validatedPaths.Add(norm);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or EncoderFallbackException)
        {
            return (400, "Bad Request", """{"ok":false,"error":"malformed_body"}""");
        }

        long diagSeqBefore = _eventStream.CurrentSequence;
        FileOverlayService.OverlayInvalidationBatchResult batch;

        if (scope == "all")
        {
            // files.hot_reload_all (0x1011270) spins on JobSystem::in_flight_jobs (+0x5f8) == 0, which
            // self-deadlocks when invoked inside the frame.state_stack_pass_a JobSystem job. Invalidate
            // every registered + in-memory overlay path via the proven nm_files_invalidate (0x1010560) path.
            batch = await OnGameThreadAsync(() => _runtime.FileOverlayService.InvalidateAllOverlays(), ct).ConfigureAwait(false);
        }
        else
        {
            batch = await OnGameThreadAsync(() => _runtime.FileOverlayService.InvalidateOverlayPaths(validatedPaths), ct).ConfigureAwait(false);
        }

        bool ok = batch.AllSucceeded;
        int reloadedCount = batch.ReloadedCount;
        string statusStr = batch.AggregateStatus.ToString();

        sw.Stop();
        IReadOnlyList<ShaderDiagnosticSnapshot> shaderErrors = _eventStream.GetShaderErrorsAfter(diagSeqBefore);
        _eventStream.PublishReloadDone(scope, reloadedCount, ok, sw.ElapsedMilliseconds, statusStr, validatedPaths, batch.RefusedPaths);

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", ok);
            w.WriteString("scope", scope);
            w.WriteNumber("reloadedCount", reloadedCount);
            w.WriteNumber("elapsedMs", sw.ElapsedMilliseconds);
            w.WriteString("status", statusStr);
            if (batch.RefusedPaths.Count > 0)
            {
                w.WritePropertyName("refusedPaths");
                w.WriteStartArray();
                foreach (FileOverlayService.OverlayPathInvalidationResult refused in batch.RefusedPaths)
                {
                    w.WriteStartObject();
                    w.WriteString("virtualPath", refused.VirtualPath);
                    w.WriteString("status", refused.Status.ToString());
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            w.WritePropertyName("shaderErrors");
            w.WriteStartArray();
            foreach (ShaderDiagnosticSnapshot err in shaderErrors)
            {
                w.WriteStartObject();
                w.WriteNumber("seq", err.Sequence);
                w.WriteString("categoryHash", string.Create(CultureInfo.InvariantCulture, $"0x{err.CategoryHash:X8}"));
                w.WriteNumber("level", err.Level);
                w.WriteString("severity", err.Severity);
                w.WriteString("message", err.Message);
                w.WriteNumber("frame", err.Frame);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }));
    }

    private async Task<(int, string, string)> HandleCmdPostAsync(string body, CancellationToken ct)
    {
        using JsonDocument doc = ParseJsonBody(body);
        if (!doc.RootElement.TryGetProperty("command", out JsonElement c) || c.ValueKind != JsonValueKind.String)
        {
            return (400, "Bad Request", """{"error":"missing_command"}""");
        }

        string command = c.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(command))
        {
            return (400, "Bad Request", """{"error":"empty_command"}""");
        }

        (bool handled, string resp) = await OnGameThreadAsync(() =>
        {
            bool ok = _runtime.Overlay.TryInvokeControlAction("cmd", body, out string r);
            return (ok, r);
        }, ct).ConfigureAwait(false);
        if (handled)
        {
            return (200, "OK", resp);
        }

        string line = command.StartsWith('/') ? command : "/" + command;
        _runtime.Scheduler.RunOnGameThread(() => _runtime.Bridge.SendChatLine(line));
        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("sent", line);
            w.WriteString("via", "chat");
            w.WriteEndObject();
        }));
    }

    private (int, string, string) HandleInputPost(string body)
    {
        using JsonDocument doc = ParseJsonBody(body);
        JsonElement r = doc.RootElement;
        string kindStr = r.TryGetProperty("kind", out JsonElement ke) && ke.ValueKind == JsonValueKind.String
            ? ke.GetString() ?? string.Empty
            : string.Empty;
        OverlaySyntheticInputKind? kind = kindStr.ToLowerInvariant() switch
        {
            "keydown" or "key_down" => OverlaySyntheticInputKind.KeyDown,
            "keyup" or "key_up" => OverlaySyntheticInputKind.KeyUp,
            "keypress" or "key_press" or "key" => OverlaySyntheticInputKind.KeyPress,
            "char" => OverlaySyntheticInputKind.Char,
            "mousemove" or "mouse_move" or "move" => OverlaySyntheticInputKind.MouseMove,
            "mousedown" or "mouse_down" => OverlaySyntheticInputKind.MouseDown,
            "mouseup" or "mouse_up" => OverlaySyntheticInputKind.MouseUp,
            "mouseclick" or "mouse_click" or "click" => OverlaySyntheticInputKind.MouseClick,
            "wheel" or "mouse_wheel" => OverlaySyntheticInputKind.MouseWheel,
            _ => null,
        };
        if (kind is null)
        {
            return (400, "Bad Request", """{"error":"invalid_input_kind"}""");
        }

        uint code = r.TryGetProperty("code", out JsonElement ce) && ce.TryGetUInt32(out uint cv) ? cv : 0u;
        int x = r.TryGetProperty("x", out JsonElement xe) && xe.TryGetInt32(out int xv) ? xv : 0;
        int y = r.TryGetProperty("y", out JsonElement ye) && ye.TryGetInt32(out int yv) ? yv : 0;
        int delta = r.TryGetProperty("delta", out JsonElement de) && de.TryGetInt32(out int dv) ? dv : 0;

        bool ok = _runtime.Overlay.SendSyntheticInput(kind.Value, code, x, y, delta);
        return (200, "OK", ok ? """{"ok":true}""" : """{"ok":false,"error":"window_unavailable"}""");
    }

    private (int, string, string) HandleWindowPost(string body)
    {
        using JsonDocument doc = ParseJsonBody(body);
        JsonElement r = doc.RootElement;
        string modeStr = r.TryGetProperty("mode", out JsonElement me) && me.ValueKind == JsonValueKind.String
            ? me.GetString() ?? string.Empty
            : string.Empty;
        OverlayWindowMode? mode = modeStr.ToLowerInvariant() switch
        {
            "restore" => OverlayWindowMode.Restore,
            "windowed" => OverlayWindowMode.Windowed,
            "fullscreen" => OverlayWindowMode.Fullscreen,
            "focus" => OverlayWindowMode.Focus,
            "virtual_focus" => OverlayWindowMode.VirtualFocus,
            "virtual_focus_off" => OverlayWindowMode.VirtualFocusOff,
            _ => null,
        };
        if (mode is null)
        {
            return (400, "Bad Request", """{"error":"invalid_window_mode"}""");
        }

        int w = r.TryGetProperty("width", out JsonElement we) && we.TryGetInt32(out int wv) ? wv : 0;
        int h = r.TryGetProperty("height", out JsonElement he) && he.TryGetInt32(out int hv) ? hv : 0;
        bool ok = _runtime.Overlay.SetWindowMode(mode.Value, w, h);
        if (!ok && mode.Value is OverlayWindowMode.VirtualFocus or OverlayWindowMode.VirtualFocusOff)
        {
            return (200, "OK", """{"ok":false,"error":"virtual_focus_unavailable"}""");
        }
        return (200, "OK", ok ? """{"ok":true}""" : """{"ok":false,"error":"window_unavailable"}""");
    }

    private (int, string, string) HandleEventsPost(string body)
    {
        using JsonDocument doc = ParseJsonBody(body);
        JsonElement r = doc.RootElement;
        bool hasOff;
        JsonElement oe;
        try
        {
            hasOff = r.TryGetProperty("off", out oe);
        }
        catch (InvalidOperationException)
        {
            // Valid JSON whose property name cannot be read as UTF-16 (a lone surrogate escape) is still a bad body.
            return (400, "Bad Request", """{"error":"invalid_json"}""");
        }

        if (hasOff)
        {
            // Only `true` is meaningful; anything else would otherwise fall through and re-arm (clearing the log).
            if (oe.ValueKind != JsonValueKind.True)
            {
                return (400, "Bad Request", """{"error":"invalid_off"}""");
            }

            _events.Disarm();
            return (200, "OK", """{"ok":true,"armed":false}""");
        }

        string? error;
        ControlEventRecorder.Settings? settings;
        try
        {
            error = ControlEventRecorder.TryParse(r, out settings);
        }
        catch (InvalidOperationException)
        {
            // Valid JSON whose string cannot be read as UTF-16 (a lone surrogate escape) is still a bad body.
            error = "invalid_json";
            settings = null;
        }

        if (error is not null)
        {
            return (400, "Bad Request", WriteJson(w => { w.WriteStartObject(); w.WriteString("error", error); w.WriteEndObject(); }));
        }

        if (_events.Arm(settings!) is not { } generation)
        {
            return (503, "Service Unavailable", """{"ok":false,"error":"shutting_down"}""");
        }

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteBoolean("armed", true);
            w.WriteNumber("generation", generation);
            w.WriteNumber("frame", _runtime.FrameCount);
            w.WriteEndObject();
        }));
    }

    private async Task<(int, string, string)> HandleScreenshotPostAsync(string body, CancellationToken ct)
    {
        using JsonDocument doc = ParseJsonBody(body);
        JsonElement r = doc.RootElement;
        bool includeOverlay = !r.TryGetProperty("includeOverlay", out JsonElement ie) || ie.ValueKind != JsonValueKind.False;
        int timeoutMs = r.TryGetProperty("timeoutMs", out JsonElement te) && te.TryGetInt32(out int tv) ? tv : 3000;
        string? outPath = r.TryGetProperty("path", out JsonElement pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() : null;

        string? resolvedPath = null;
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            if (string.IsNullOrEmpty(_screenshotDir))
            {
                return (403, "Forbidden", """{"ok":false,"error":"screenshot_dir_unavailable"}""");
            }

            string name = outPath.Trim();
            if (name.Length <= 4 ||
                !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal) ||
                name.Contains(':', StringComparison.Ordinal) ||
                name.Contains('/', StringComparison.Ordinal) ||
                name.Contains('\\', StringComparison.Ordinal) ||
                name.Contains("..", StringComparison.Ordinal) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return (400, "Bad Request", """{"ok":false,"error":"invalid_screenshot_filename"}""");
            }

            string full = Path.GetFullPath(Path.Combine(_screenshotDir, name));
            string prefix = _screenshotDir.EndsWith(Path.DirectorySeparatorChar)
                ? _screenshotDir
                : _screenshotDir + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return (400, "Bad Request", """{"ok":false,"error":"invalid_screenshot_filename"}""");
            }

            resolvedPath = full;
        }

        byte[]? png = await _runtime.Overlay.CaptureScreenshotPngAsync(includeOverlay, timeoutMs, ct).ConfigureAwait(false);
        if (png is null)
        {
            return (503, "Service Unavailable", """{"ok":false,"error":"capture_unavailable_or_timeout"}""");
        }

        if (resolvedPath is not null)
        {
            Directory.CreateDirectory(_screenshotDir!);
            if (IsReparsePoint(_screenshotDir!) || IsReparsePoint(resolvedPath))
            {
                return (403, "Forbidden", """{"ok":false,"error":"reparse_point_rejected"}""");
            }

            await File.WriteAllBytesAsync(resolvedPath, png, ct).ConfigureAwait(false);
            return (200, "OK", WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", true);
                w.WriteString("path", resolvedPath);
                w.WriteNumber("bytes", png.Length);
                w.WriteEndObject();
            }));
        }

        return (200, "OK", WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteNumber("bytes", png.Length);
            w.WriteString("pngBase64", Convert.ToBase64String(png));
            w.WriteEndObject();
        }));
    }

    private async Task<(int, string, string)> HandleWaitPostAsync(string body, CancellationToken ct)
    {
        using JsonDocument doc = ParseJsonBody(body);
        JsonElement r = doc.RootElement;
        string want = r.TryGetProperty("condition", out JsonElement ce) && ce.ValueKind == JsonValueKind.String
            ? ce.GetString() ?? string.Empty
            : string.Empty;
        string? arg = r.TryGetProperty("value", out JsonElement ve) && ve.ValueKind == JsonValueKind.String
            ? ve.GetString()
            : null;
        int timeoutMs = r.TryGetProperty("timeoutMs", out JsonElement te) && te.TryGetInt32(out int tv)
            ? Math.Clamp(tv, 50, 60_000)
            : 10_000;

        string wantLower = want.ToLowerInvariant();
        GamePanel panel = GamePanel.None;
        PreGameScreen screen = PreGameScreen.Unknown;
        if (wantLower is "panel_open" or "panel_closed")
        {
            if (!TryParseEnumName(arg, out panel)
                || panel == GamePanel.None
                || arg!.Split(',').Any(p => string.Equals(p.Trim(), nameof(GamePanel.None), StringComparison.OrdinalIgnoreCase)))
            {
                return (400, "Bad Request", """{"error":"invalid_panel"}""");
            }
        }
        else if (wantLower == "screen" && !TryParseEnumName(arg, out screen))
        {
            return (400, "Bad Request", """{"error":"invalid_screen"}""");
        }

        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            long remaining = deadline - Environment.TickCount64;
            if (remaining < 0) break;
            ct.ThrowIfCancellationRequested();

            bool matched;
            if (wantLower is "in_game" or "area" or "mod_loaded" or "panel_open" or "panel_closed" or "screen")
            {
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stepCts.CancelAfter((int)Math.Clamp(remaining, 1, IoTimeoutMs));
                try
                {
                    matched = await OnGameThreadAsync(() => wantLower switch
                    {
                        "in_game" => _runtime.Screens.CurrentPreGameScreen == PreGameScreen.InGame,
                        "area" => !string.IsNullOrEmpty(arg) && string.Equals(_runtime.Bridge.GetAreaInfo()?.AreaId, arg, StringComparison.OrdinalIgnoreCase),
                        "mod_loaded" => !string.IsNullOrEmpty(arg) && _runtime.Loader.LoadedMods.Any(m => string.Equals(m.Manifest.Id, arg, StringComparison.OrdinalIgnoreCase)),
                        "panel_open" => _runtime.Screens.IsPanelOpen(panel),
                        "panel_closed" => (_runtime.Screens.ActivePanels & panel) == GamePanel.None,
                        "screen" => _runtime.Screens.CurrentPreGameScreen == screen,
                        _ => false,
                    }, stepCts.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    matched = false;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    matched = false;
                }
            }
            else
            {
                matched = wantLower switch
                {
                    "overlay_ready" => _runtime.Overlay.IsAvailable,
                    "overlay_visible" => _runtime.Overlay.IsVisible,
                    "overlay_hidden" => !_runtime.Overlay.IsVisible,
                    "handshake" => _runtime.LastServerHandshake is not null,
                    _ => false,
                };
            }

            if (matched)
            {
                return (200, "OK", """{"ok":true,"matched":true}""");
            }

            long afterPollRemaining = deadline - Environment.TickCount64;
            if (afterPollRemaining <= 0) break;
            await Task.Delay((int)Math.Min(50, afterPollRemaining), ct).ConfigureAwait(false);
        }

        return (200, "OK", """{"ok":false,"matched":false,"error":"timeout"}""");
    }

    // Names only ("Inventory", "Inventory,Stash"): Enum.TryParse also takes numbers, which would hide typos as a timeout.
    private static bool TryParseEnumName<T>(string? value, out T result)
        where T : struct, Enum
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.Contains(',') && !typeof(T).IsDefined(typeof(FlagsAttribute), false)) return false;
        foreach (string part in value.Split(','))
        {
            if (!Enum.GetNames<T>().Any(n => string.Equals(n, part.Trim(), StringComparison.OrdinalIgnoreCase))) return false;
        }

        return Enum.TryParse(value, ignoreCase: true, out result);
    }

    private static bool IsJsonContentType(string contentType)
    {
        int semi = contentType.IndexOf(';');
        string media = (semi >= 0 ? contentType[..semi] : contentType).Trim();
        return string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private static JsonDocument ParseJsonBody(string body)
    {
        JsonDocument doc = string.IsNullOrWhiteSpace(body)
            ? JsonDocument.Parse("{}")
            : JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc.Dispose();
            throw new JsonException("Expected a JSON object body.");
        }

        return doc;
    }

    private static int ParseIntQuery(string query, string key, int defaultValue)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(part[(eq + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
        }

        return defaultValue;
    }

    /// <summary>Returns the URL-decoded value of <paramref name="key"/>, or <c>null</c> when the key is absent.</summary>
    private static string? GetQueryString(string query, string key)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string name = eq >= 0 ? part[..eq] : part;
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return eq >= 0 ? Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' ')) : string.Empty;
            }
        }

        return null;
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

    private sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers, string Body);
    private sealed record ParsedHeaders(string Method, string Path, Dictionary<string, string> Headers, byte[] Buffer, int TotalRead, int HeaderEnd);

    private static async Task<ParsedHeaders?> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buf = new byte[MaxHeaderBytes];
        int total = 0;
        int headerEnd = -1;
        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            total += n;
            headerEnd = FindHeaderEnd(buf.AsSpan(0, total));
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        string headText = Encoding.ASCII.GetString(buf, 0, headerEnd);
        string[] lines = headText.Split("\r\n");
        if (lines.Length == 0) return null;

        string[] parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) return null;
            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            // Reject ambiguous HTTP framing (Transfer-Encoding or duplicate Content-Length).
            if (string.Equals(name, "transfer-encoding", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (string.Equals(name, "content-length", StringComparison.OrdinalIgnoreCase) && headers.ContainsKey(name))
            {
                return null;
            }

            headers[name] = value;
        }

        return new ParsedHeaders(parts[0], parts[1], headers, buf, total, headerEnd);
    }

    private static async Task<(string? Body, bool TooLarge)> ReadBodyAsync(NetworkStream stream, ParsedHeaders head, int maxBodyBytes, CancellationToken ct)
    {
        int contentLen = 0;
        if (head.Headers.TryGetValue("content-length", out string? clRaw))
        {
            if (!int.TryParse(clRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLen) || contentLen < 0)
            {
                return (null, false);
            }

            if (contentLen > maxBodyBytes)
            {
                return (null, true);
            }
        }

        if (contentLen == 0)
        {
            return (string.Empty, false);
        }

        int bodyStart = head.HeaderEnd + 4;
        byte[] bodyBuf = new byte[contentLen];
        int copied = Math.Min(head.TotalRead - bodyStart, contentLen);
        if (copied > 0)
        {
            Buffer.BlockCopy(head.Buffer, bodyStart, bodyBuf, 0, copied);
        }

        while (copied < contentLen)
        {
            int n = await stream.ReadAsync(bodyBuf.AsMemory(copied, contentLen - copied), ct).ConfigureAwait(false);
            if (n <= 0) return (null, false);
            copied += n;
        }

        return (Encoding.UTF8.GetString(bodyBuf), false);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, string reason, string json, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        string head = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        byte[] headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    internal static void WriteOwnerOnlyTokenFile(string path, string token)
    {
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(token);
        if (OperatingSystem.IsWindows())
        {
            WriteOwnerOnlyTokenFileWindows(path, bytes);
            return;
        }

        WriteOwnerOnlyTokenFileUnix(path, bytes);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void WriteOwnerOnlyTokenFileUnix(string path, byte[] bytes)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string tmpPath = Path.Combine(dir, $".lece-ctl-token-{Guid.NewGuid():N}.tmp");
        try
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var fs = new FileStream(tmpPath, opts))
            {
                fs.Write(bytes);
                fs.Flush();
            }

            // Atomic rename replaces any pre-existing symlink or permissive file without following it.
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Best-effort cleanup of temp token file.
            }

            throw;
        }
    }

    private static void WriteOwnerOnlyTokenFileWindows(string path, byte[] bytes)
    {
        const uint TokenQuery = 0x0008;
        const int TokenUserClass = 1;
        const uint SddlRevision1 = 1;
        const uint GenericWrite = 0x40000000;
        const uint CreateNew = 1;
        const uint FileAttributeNormal = 0x00000080;

        if (File.Exists(path))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Refusing to overwrite reparse point token file '{path}'.");
            }

            File.Delete(path);
        }

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out nint tok))
        {
            throw new IOException($"OpenProcessToken failed (win32={Marshal.GetLastWin32Error()}).");
        }

        nint infoBuf = 0;
        nint sidStrPtr = 0;
        nint sdPtr = 0;
        bool created = false;
        try
        {
            _ = GetTokenInformation(tok, TokenUserClass, 0, 0, out uint needed);
            if (needed == 0 || needed > 4096)
            {
                throw new IOException("GetTokenInformation returned invalid buffer size.");
            }

            infoBuf = Marshal.AllocHGlobal((int)needed);
            if (!GetTokenInformation(tok, TokenUserClass, infoBuf, needed, out _))
            {
                throw new IOException($"GetTokenInformation failed (win32={Marshal.GetLastWin32Error()}).");
            }

            nint pSid = Marshal.ReadIntPtr(infoBuf);
            if (!ConvertSidToStringSidW(pSid, out sidStrPtr) || sidStrPtr == 0)
            {
                throw new IOException($"ConvertSidToStringSidW failed (win32={Marshal.GetLastWin32Error()}).");
            }

            string? sid = Marshal.PtrToStringUni(sidStrPtr);
            if (string.IsNullOrEmpty(sid))
            {
                throw new IOException("Current user SID string was empty.");
            }

            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"D:P(A;;FA;;;{sid})", SddlRevision1, out sdPtr, out _))
            {
                throw new IOException($"ConvertStringSecurityDescriptorToSecurityDescriptorW failed (win32={Marshal.GetLastWin32Error()}).");
            }

            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false,
            };

            nint hFile = CreateFileW(path, GenericWrite, 0, ref sa, CreateNew, FileAttributeNormal, 0);
            if (hFile == 0 || hFile == -1)
            {
                throw new IOException($"CreateFileW with owner-only DACL failed (win32={Marshal.GetLastWin32Error()}).");
            }

            created = true;
            using var sfh = new SafeFileHandle(hFile, ownsHandle: true);
            using var fs = new FileStream(sfh, FileAccess.Write);
            fs.Write(bytes);
            fs.Flush();
        }
        catch
        {
            if (created)
            {
                try { File.Delete(path); } catch { }
            }

            throw;
        }
        finally
        {
            if (sdPtr != 0) LocalFree(sdPtr);
            if (sidStrPtr != 0) LocalFree(sidStrPtr);
            if (infoBuf != 0) Marshal.FreeHGlobal(infoBuf);
            CloseHandle(tok);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint nLength;
        public nint lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, nint tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(nint sid, out nint stringSid);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor, uint stringSDRevision, out nint securityDescriptor, out uint securityDescriptorSize);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _runtime.Overlay.SetControlPort(0);
        _runtime.ShaderDiagnosticReceived -= OnShaderDiagnostic;
        try { _chatSubscription.Dispose(); } catch { }
        try { _events.Dispose(); } catch { }
        try { _eventStream.Dispose(); } catch { }
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _acceptTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        long waitEnd = Environment.TickCount64 + 1500;
        while (Volatile.Read(ref _activeWorkers) > 0 && Environment.TickCount64 < waitEnd)
        {
            Thread.Sleep(10);
        }

        if (Volatile.Read(ref _activeWorkers) == 0)
        {
            _cts.Dispose();
            _connGate.Dispose();
            _sseGate.Dispose();
        }
        if (!string.IsNullOrEmpty(_tokenFilePath))
        {
            try { File.Delete(_tokenFilePath); } catch { }
        }
    }
}
