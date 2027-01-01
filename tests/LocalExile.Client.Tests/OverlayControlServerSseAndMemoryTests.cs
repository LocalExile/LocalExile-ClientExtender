using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class OverlayControlServerSseAndMemoryTests
{
    private static int _hotReloadStubCalls;
    private static int _invalidateStubCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static NmStatus StubHotReloadAllOk()
    {
        Interlocked.Increment(ref _hotReloadStubCalls);
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe NmStatus StubFilesInvalidateRefuseFfx(byte* virtualPathUtf8)
    {
        Interlocked.Increment(ref _invalidateStubCalls);
        string path = Marshal.PtrToStringUTF8((nint)virtualPathUtf8) ?? string.Empty;
        return path.EndsWith(".ffx", StringComparison.OrdinalIgnoreCase)
            ? NmStatus.ErrNotSupportedOnPlatform
            : NmStatus.Ok;
    }

    [Fact]
    public unsafe void Abi0120Slot240AndHotReloadBridgeContract()
    {
        Assert.Equal(0x00000C00u, NativeShimConstants.AbiVersion);
        Assert.Equal(1936, sizeof(NmAbiTable));
        Assert.Equal((nint)(8 + 240 * 8), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.FilesHotReloadAll)));

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;

        // Null slots return ErrNotSupportedOnPlatform cleanly.
        using (var bridgeNull = new NativeShimBridge((nint)(&table)))
        {
            Assert.Equal(NmStatus.ErrNotSupportedOnPlatform, bridgeNull.HotReloadAllAssets());
            Assert.Equal(NmStatus.ErrNotSupportedOnPlatform, bridgeNull.InvalidateCachedAssetWithStatus("Art/Materials/a.mat"));
        }

        // Wired slot 240 and FilesInvalidate propagate native NmStatus, and return ErrNotInitialized after Dispose().
        Volatile.Write(ref _hotReloadStubCalls, 0);
        Volatile.Write(ref _invalidateStubCalls, 0);
        table.FilesHotReloadAll = &StubHotReloadAllOk;
        table.FilesInvalidate = &StubFilesInvalidateRefuseFfx;
        var bridgeWired = new NativeShimBridge((nint)(&table));
        using (bridgeWired)
        {
            Assert.Equal(NmStatus.Ok, bridgeWired.HotReloadAllAssets());
            Assert.Equal(1, Volatile.Read(ref _hotReloadStubCalls));
            Assert.Equal(NmStatus.Ok, bridgeWired.InvalidateCachedAssetWithStatus("Art/Materials/a.mat"));
            Assert.Equal(NmStatus.ErrNotSupportedOnPlatform, bridgeWired.InvalidateCachedAssetWithStatus("Shaders/Foo.ffx"));
            Assert.Equal(2, Volatile.Read(ref _invalidateStubCalls));
        }

        Assert.Equal(NmStatus.ErrNotInitialized, bridgeWired.HotReloadAllAssets());
        Assert.Equal(NmStatus.ErrNotInitialized, bridgeWired.InvalidateCachedAssetWithStatus("Art/Materials/a.mat"));
        Assert.Equal(1, Volatile.Read(ref _hotReloadStubCalls));
        Assert.Equal(2, Volatile.Read(ref _invalidateStubCalls));
    }

    [Fact]
    public void OverlayEventStreamBoundedBackpressureTopicFilterAndReplay()
    {
        using var stream = new OverlayEventStream(subscriberCapacity: 4);

        using OverlayEventStream.Subscription shaderSub = stream.Subscribe(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "shader" });
        using OverlayEventStream.Subscription allSub = stream.Subscribe();
        Assert.Equal(2, stream.SubscriberCount);

        for (int i = 1; i <= 10; i++)
        {
            stream.Publish("shader", "shader_error", $"{{\"i\":{i}}}");
        }

        stream.Publish("reload", "reload_done", "{\"ok\":true}");

        // Shader subscriber has capacity 4 + DropOldest -> keeps newest 4 shader events (7..10) and never saw reload.
        List<OverlayStreamEvent> shaderEvents = [];
        while (shaderSub.Reader.TryRead(out OverlayStreamEvent? ev))
        {
            shaderEvents.Add(ev);
        }

        Assert.Equal(4, shaderEvents.Count);
        Assert.Equal("{\"i\":7}", shaderEvents[0].DataJson);
        Assert.Equal("{\"i\":10}", shaderEvents[^1].DataJson);
        Assert.All(shaderEvents, e => Assert.Equal("shader", e.Topic));

        // Replay via afterSequence delivers buffered events after seq 9.
        using OverlayEventStream.Subscription replaySub = stream.Subscribe(topics: null, afterSequence: 9);
        List<OverlayStreamEvent> replayed = [];
        while (replaySub.Reader.TryRead(out OverlayStreamEvent? ev))
        {
            replayed.Add(ev);
        }

        Assert.Equal(2, replayed.Count);
        Assert.Equal(10, replayed[0].Sequence);
        Assert.Equal(11, replayed[1].Sequence);
        Assert.Equal("reload_done", replayed[1].EventType);

        shaderSub.Dispose();
        allSub.Dispose();
        replaySub.Dispose();
        Assert.Equal(0, stream.SubscriberCount);
    }

    [Fact]
    public async Task SseEventsStreamDeliversShaderDiagnosticsMultiSubscriberAndDisconnectCleanup()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var pump = StartFramePump(runtime);
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        using var http = CreateAuthClient(ctl);

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        using HttpResponseMessage respAll = await http.GetAsync(
            $"http://127.0.0.1:{ctl.Port}/events/stream",
            HttpCompletionOption.ResponseHeadersRead,
            cts1.Token);
        Assert.Equal(HttpStatusCode.OK, respAll.StatusCode);
        Assert.Equal("text/event-stream", respAll.Content.Headers.ContentType?.MediaType);

        using HttpResponseMessage respShader = await http.GetAsync(
            $"http://127.0.0.1:{ctl.Port}/events/stream?topics=shader",
            HttpCompletionOption.ResponseHeadersRead,
            cts2.Token);
        Assert.Equal(HttpStatusCode.OK, respShader.StatusCode);

        using var readerAll = new StreamReader(await respAll.Content.ReadAsStreamAsync(cts1.Token), Encoding.UTF8);
        using var readerShader = new StreamReader(await respShader.Content.ReadAsStreamAsync(cts2.Token), Encoding.UTF8);

        // Initial ": connected" comment confirms both streams are active.
        Assert.Equal(": connected", await readerAll.ReadLineAsync(cts1.Token));
        Assert.Equal(string.Empty, await readerAll.ReadLineAsync(cts1.Token));
        Assert.Equal(": connected", await readerShader.ReadLineAsync(cts2.Token));
        Assert.Equal(string.Empty, await readerShader.ReadLineAsync(cts2.Token));
        Assert.Equal(2, ctl.EventStream.SubscriberCount);

        // Trigger a reload event (only respAll should receive it) and a shader diagnostic (both receive it).
        using HttpResponseMessage reloadResp = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"all"}""");
        Assert.Equal(HttpStatusCode.OK, reloadResp.StatusCode);

        bridge.SimulateShaderDiagnostic(0x13CB2F72u, 2u, "[DXC] Shader compiled with errors: undeclared identifier 'foo'");

        // All-topics stream receives reload_done then shader_error.
        (string ev1, string data1) = await ReadSseEventAsync(readerAll, cts1.Token);
        Assert.Equal("reload_done", ev1);
        Assert.Contains("\"scope\":\"all\"", data1, StringComparison.Ordinal);

        (string ev2, string data2) = await ReadSseEventAsync(readerAll, cts1.Token);
        Assert.Equal("shader_error", ev2);
        using (JsonDocument diagDoc = JsonDocument.Parse(data2))
        {
            Assert.Contains("undeclared identifier 'foo'", diagDoc.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        // Shader-only stream skips reload_done and receives shader_error directly.
        (string sev1, string sdata1) = await ReadSseEventAsync(readerShader, cts2.Token);
        Assert.Equal("shader_error", sev1);
        Assert.Contains("0x13CB2F72", sdata1, StringComparison.Ordinal);

        // Close both clients and verify server cleans up subscriber registrations promptly.
        respAll.Dispose();
        respShader.Dispose();

        await WaitUntilAsync(() => ctl.EventStream.SubscriberCount == 0, TimeSpan.FromSeconds(3));
        Assert.Equal(0, ctl.EventStream.SubscriberCount);
    }

    [Fact]
    public async Task SseEventsStreamEnforcesAuthOriginCapAndKeepalive()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var pump = StartFramePump(runtime);
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        ctl.SseKeepaliveInterval = TimeSpan.FromMilliseconds(80);

        // Unauthenticated SSE request -> 401
        using (var unauth = new HttpClient())
        {
            using HttpResponseMessage r401 = await unauth.GetAsync($"http://127.0.0.1:{ctl.Port}/events/stream");
            Assert.Equal(HttpStatusCode.Unauthorized, r401.StatusCode);
        }

        // Browser Origin header -> 403
        using (var httpOrigin = CreateAuthClient(ctl))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{ctl.Port}/events/stream");
            req.Headers.Add("Origin", "https://evil.example");
            using HttpResponseMessage r403 = await httpOrigin.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, r403.StatusCode);
        }

        using var http = CreateAuthClient(ctl);
        List<HttpResponseMessage> activeStreams = [];
        try
        {
            for (int i = 0; i < 4; i++)
            {
                HttpResponseMessage resp = await http.GetAsync(
                    $"http://127.0.0.1:{ctl.Port}/events/stream",
                    HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                activeStreams.Add(resp);
            }

            // First stream emits a ": ping" keepalive comment within ~200ms.
            using var pingCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var reader = new StreamReader(await activeStreams[0].Content.ReadAsStreamAsync(pingCts.Token), Encoding.UTF8);
            bool sawPing = false;
            for (int i = 0; i < 6; i++)
            {
                string? line = await reader.ReadLineAsync(pingCts.Token);
                if (line == ": ping")
                {
                    sawPing = true;
                    break;
                }
            }

            Assert.True(sawPing, "Expected ': ping' SSE keepalive comment.");

            // 5th concurrent SSE client is rejected with 503 sse_limit_reached.
            using HttpResponseMessage r503 = await http.GetAsync($"http://127.0.0.1:{ctl.Port}/events/stream");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, r503.StatusCode);
            Assert.Contains("sse_limit_reached", await r503.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            // Regular HTTP control endpoints are NOT starved by 4 active SSE connections.
            using HttpResponseMessage health = await http.GetAsync($"http://127.0.0.1:{ctl.Port}/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally
        {
            foreach (HttpResponseMessage r in activeStreams)
            {
                r.Dispose();
            }
        }

        await WaitUntilAsync(() => ctl.EventStream.SubscriberCount == 0, TimeSpan.FromSeconds(3));
        Assert.Equal(0, ctl.EventStream.SubscriberCount);
    }

    [Fact]
    public async Task MemoryFilePostAndDeletePrecedenceInvalidationAndValidation()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var pump = StartFramePump(runtime);
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        using var http = CreateAuthClient(ctl);

        // Register a lower-precedence virtual file first.
        byte[] baseBytes = Encoding.UTF8.GetBytes("base-material");
        using IDisposable baseReg = runtime.FileOverlayService.RegisterVirtualFile("Art/Materials/test.mat", baseBytes, priority: 500);
        Assert.Equal(baseBytes, runtime.FileOverlayService.ReadAllBytes("Art/Materials/test.mat"));

        // Push in-memory override with invalidate: true -> takes highest precedence and invokes nm_files_invalidate.
        byte[] overrideBytes = Encoding.UTF8.GetBytes("live-override-material");
        string payload = JsonSerializer.Serialize(new
        {
            virtualPath = "Art\\Materials\\test.mat",
            contentBase64 = Convert.ToBase64String(overrideBytes),
            invalidate = true,
        });
        using (HttpResponseMessage resp = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", payload))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("art/materials/test.mat", doc.RootElement.GetProperty("virtualPath").GetString());
            Assert.Equal(overrideBytes.Length, doc.RootElement.GetProperty("bytes").GetInt32());
            Assert.True(doc.RootElement.GetProperty("invalidated").GetBoolean());
        }

        Assert.Equal(overrideBytes, runtime.FileOverlayService.ReadAllBytes("Art/Materials/test.mat"));
        Assert.Contains("art/materials/test.mat", bridge.InvalidatedPaths);

        // DELETE /overlay/memory-file removes override and falls back to base virtual file.
        using (HttpResponseMessage delResp = await http.DeleteAsync($"http://127.0.0.1:{ctl.Port}/overlay/memory-file?virtualPath=Art/Materials/test.mat"))
        {
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await delResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("cleared").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("existed").GetBoolean());
        }

        Assert.Equal(baseBytes, runtime.FileOverlayService.ReadAllBytes("Art/Materials/test.mat"));

        // Push again, then clear via POST { clear: true }.
        using (HttpResponseMessage resp2 = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", payload))
        {
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        }

        Assert.Equal(overrideBytes, runtime.FileOverlayService.ReadAllBytes("Art/Materials/test.mat"));

        using (HttpResponseMessage clearResp = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", """{"virtualPath":"Art/Materials/test.mat","clear":true,"invalidate":false}"""))
        {
            Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await clearResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("cleared").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("invalidated").GetBoolean());
        }

        Assert.Equal(baseBytes, runtime.FileOverlayService.ReadAllBytes("Art/Materials/test.mat"));

        // Path traversal, whitespace-padded traversal, leading slash, drive letter, NUL/control bytes -> 400.
        string[] badPaths =
        [
            "../evil.mat",
            " ../evil.mat",
            "Art/.. ",
            "\u00A0../evil.mat",
            " /Art/test.mat",
            "Art/ /test.mat",
            "Art/../../evil.mat",
            "/Art/Materials/test.mat",
            "\\Art\\Materials\\test.mat",
            "C:\\Windows\\win.ini",
            "C:/Art/test.mat",
            "Art/bad\0name.mat",
            "Art/bad\x7Fname.mat",
            "",
        ];
        foreach (string badPath in badPaths)
        {
            Assert.False(FileOverlayService.TryValidateMemoryOverlayPath(badPath, out _, out _), $"Expected invalid path: '{badPath}'");
            string badJson = JsonSerializer.Serialize(new { virtualPath = badPath, contentBase64 = "AA==" });
            using HttpResponseMessage badResp = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", badJson);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // Invalid base64 -> 400.
        using (HttpResponseMessage b64Resp = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", """{"virtualPath":"Art/Materials/test.mat","contentBase64":"!!!not-base64!!!"}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, b64Resp.StatusCode);
            Assert.Contains("invalid_base64", await b64Resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // 7 MiB raw upload (~9.33 MiB Base64) succeeds on /overlay/memory-file (12 MiB HTTP body cap, 8 MiB decoded cap).
        byte[] sevenMibBytes = new byte[7 * 1024 * 1024];
        sevenMibBytes[0] = 0x5A;
        sevenMibBytes[^1] = 0xA5;
        string sevenMibPayload = JsonSerializer.Serialize(new
        {
            virtualPath = "Art/Textures/large7m.dds",
            contentBase64 = Convert.ToBase64String(sevenMibBytes),
            invalidate = false,
        });
        using (HttpResponseMessage largeResp = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", sevenMibPayload))
        {
            Assert.Equal(HttpStatusCode.OK, largeResp.StatusCode);
        }

        Assert.Equal(sevenMibBytes.Length, runtime.FileOverlayService.ReadAllBytes("Art/Textures/large7m.dds")?.Length);

        // 8 MiB + 1 byte raw upload returns 413 file_too_large.
        byte[] overCapBytes = new byte[FileOverlayService.MaxMemoryOverlayFileBytes + 1];
        string overCapPayload = JsonSerializer.Serialize(new
        {
            virtualPath = "Art/Textures/overcap.dds",
            contentBase64 = Convert.ToBase64String(overCapBytes),
            invalidate = false,
        });
        using (HttpResponseMessage overResp = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", overCapPayload))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overResp.StatusCode);
            Assert.Contains("file_too_large", await overResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Body > 12 MiB HTTP cap on /overlay/memory-file returns 413 file_too_large, and > 1 MiB on /overlay returns 413.
        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, ctl.Port);
            using System.Net.Sockets.NetworkStream ns = tcp.GetStream();
            string rawReq =
                $"POST /overlay/memory-file HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{ctl.Port}\r\n" +
                $"Authorization: Bearer {ctl.BearerToken}\r\n" +
                $"Content-Type: application/json\r\n" +
                $"Content-Length: {OverlayControlServer.MaxMemoryFileBodyBytes + 1024 * 1024}\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(rawReq));
            using var sr = new StreamReader(ns, Encoding.ASCII);
            string? statusLine = await sr.ReadLineAsync();
            Assert.NotNull(statusLine);
            Assert.Contains("413", statusLine, StringComparison.Ordinal);
        }

        using (var tcp = new System.Net.Sockets.TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, ctl.Port);
            using System.Net.Sockets.NetworkStream ns = tcp.GetStream();
            string rawReq =
                $"POST /overlay HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{ctl.Port}\r\n" +
                $"Authorization: Bearer {ctl.BearerToken}\r\n" +
                $"Content-Type: application/json\r\n" +
                $"Content-Length: {1100 * 1024}\r\n\r\n";
            byte[] reqBytes = Encoding.ASCII.GetBytes(rawReq);
            await ns.WriteAsync(reqBytes);
            using var sr = new StreamReader(ns, Encoding.ASCII);
            string? statusLine = await sr.ReadLineAsync();
            Assert.NotNull(statusLine);
            Assert.Contains("413", statusLine, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HotReloadPostDispatchesAllAndPathsAndCapturesShaderErrors()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var pump = StartFramePump(runtime);
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        using var http = CreateAuthClient(ctl);

        // 1. scope: "all" with baseline overlays returns 200 OK and never calls deadlocking HotReloadAllAssets.
        int baselineCount;
        using (HttpResponseMessage respBase = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"all"}"""))
        {
            Assert.Equal(HttpStatusCode.OK, respBase.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await respBase.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("all", doc.RootElement.GetProperty("scope").GetString());
            baselineCount = doc.RootElement.GetProperty("reloadedCount").GetInt32();
            Assert.True(baselineCount >= 0);
            Assert.Equal("Ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("shaderErrors").GetArrayLength());
        }

        Assert.Equal(0, bridge.HotReloadAllCallCount);

        // 2. scope: "all" with additional virtual + memory overlays invalidates every active overlay path via nm_files_invalidate.
        using IDisposable vfReg = runtime.FileOverlayService.RegisterVirtualFile(
            "Art/Materials/virtual_all.mat",
            System.Text.Encoding.UTF8.GetBytes("v"),
            priority: 10);
        runtime.FileOverlayService.SetMemoryOverlayFile(
            "Art/Textures/mem_all.dds",
            new byte[] { 1, 2, 3, 4 });

        using (HttpResponseMessage respAll = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"all"}"""))
        {
            Assert.Equal(HttpStatusCode.OK, respAll.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await respAll.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("all", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(baselineCount + 2, doc.RootElement.GetProperty("reloadedCount").GetInt32());
            Assert.Equal("Ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("shaderErrors").GetArrayLength());
        }

        Assert.Equal(0, bridge.HotReloadAllCallCount);
        Assert.Contains("art/materials/virtual_all.mat", bridge.InvalidatedPaths);
        Assert.Contains("art/textures/mem_all.dds", bridge.InvalidatedPaths);

        // 3. scope: "paths" invalidates each listed path on game thread and captures shader diagnostics emitted during reload.
        bridge.InvalidateAssetStatusResolver = path =>
        {
            if (path == "art/materials/a.mat")
            {
                bridge.SimulateShaderDiagnostic(0xABCD1234u, 2u, "error X3004: undeclared identifier 'foo'");
            }

            return NmStatus.Ok;
        };

        using (HttpResponseMessage respPaths = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"paths","paths":["Art/Materials/a.mat","Art/Textures/b.dds"]}"""))
        {
            Assert.Equal(HttpStatusCode.OK, respPaths.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await respPaths.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("paths", doc.RootElement.GetProperty("scope").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("reloadedCount").GetInt32());
            Assert.Equal("Ok", doc.RootElement.GetProperty("status").GetString());
            JsonElement errs = doc.RootElement.GetProperty("shaderErrors");
            Assert.Equal(1, errs.GetArrayLength());
            Assert.Equal("0xABCD1234", errs[0].GetProperty("categoryHash").GetString());
            Assert.Equal(2, errs[0].GetProperty("level").GetInt32());
            Assert.Equal("error", errs[0].GetProperty("severity").GetString());
            Assert.Equal("error X3004: undeclared identifier 'foo'", errs[0].GetProperty("message").GetString());
        }

        bridge.InvalidateAssetStatusResolver = null;
        Assert.Contains("art/materials/a.mat", bridge.InvalidatedPaths);
        Assert.Contains("art/textures/b.dds", bridge.InvalidatedPaths);

        // 4. Invalid scope, missing paths, and traversal paths return 400.
        using (HttpResponseMessage rBadScope = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"bogus"}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rBadScope.StatusCode);
        }

        using (HttpResponseMessage rEmptyPaths = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"paths","paths":[]}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rEmptyPaths.StatusCode);
        }

        using (HttpResponseMessage rTraversal = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"paths","paths":["../secret.mat"]}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rTraversal.StatusCode);
        }
    }

    [Fact]
    public async Task InvalidationRefusalPropagatesToHttpResponsesAndSseEvents()
    {
        var bridge = new SimulatedNativeBridge
        {
            InvalidateAssetStatusResolver = path =>
                path.EndsWith(".ffx", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".inc", StringComparison.OrdinalIgnoreCase) ||
                (path.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase) &&
                 path.StartsWith("shaders/include/", StringComparison.OrdinalIgnoreCase))
                    ? NmStatus.ErrNotSupportedOnPlatform
                    : NmStatus.Ok,
        };
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var pump = StartFramePump(runtime);
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        using var http = CreateAuthClient(ctl);

        using OverlayEventStream.Subscription reloadSub = ctl.EventStream.Subscribe(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "reload" });

        // 1. POST /overlay/memory-file on a refused .ffx path reports invalidated=false + invalidateStatus.
        string payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("fragment test {}"));
        using (HttpResponseMessage postResp = await PostJsonAsync(
            http,
            ctl.Port,
            "/overlay/memory-file",
            $$"""{"virtualPath":"Shaders/Foo.ffx","contentBase64":"{{payloadB64}}","invalidate":true}"""))
        {
            Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("invalidated").GetBoolean());
            Assert.Equal("ErrNotSupportedOnPlatform", doc.RootElement.GetProperty("invalidateStatus").GetString());
        }

        Assert.DoesNotContain("shaders/foo.ffx", bridge.InvalidatedPaths);
        Assert.True(reloadSub.Reader.TryRead(out OverlayStreamEvent? postEv));
        Assert.Equal("memory_file", postEv.EventType);
        using (JsonDocument evDoc = JsonDocument.Parse(postEv.DataJson))
        {
            Assert.False(evDoc.RootElement.GetProperty("invalidated").GetBoolean());
            Assert.Equal("ErrNotSupportedOnPlatform", evDoc.RootElement.GetProperty("invalidateStatus").GetString());
        }

        // 2. DELETE /overlay/memory-file on a refused .ffx path reports invalidated=false + invalidateStatus.
        using (HttpResponseMessage delResp = await http.DeleteAsync(
            $"http://127.0.0.1:{ctl.Port}/overlay/memory-file?virtualPath=Shaders/Foo.ffx"))
        {
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await delResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("existed").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("invalidated").GetBoolean());
            Assert.Equal("ErrNotSupportedOnPlatform", doc.RootElement.GetProperty("invalidateStatus").GetString());
        }

        Assert.True(reloadSub.Reader.TryRead(out OverlayStreamEvent? delEv));
        Assert.Equal("memory_file", delEv.EventType);
        using (JsonDocument evDoc = JsonDocument.Parse(delEv.DataJson))
        {
            Assert.True(evDoc.RootElement.GetProperty("cleared").GetBoolean());
            Assert.False(evDoc.RootElement.GetProperty("invalidated").GetBoolean());
            Assert.Equal("ErrNotSupportedOnPlatform", evDoc.RootElement.GetProperty("invalidateStatus").GetString());
        }

        // 3. POST /overlay/hot-reload (scope: "paths") excludes refused paths from reloadedCount and reports ok=false + refusedPaths.
        using (HttpResponseMessage pathsResp = await PostJsonAsync(
            http,
            ctl.Port,
            "/overlay/hot-reload",
            """{"scope":"paths","paths":["Art/Materials/ok.mat","Shaders/Include/Lighting.hlsl"]}"""))
        {
            Assert.Equal(HttpStatusCode.OK, pathsResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await pathsResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("reloadedCount").GetInt32());
            Assert.Equal("ErrNotSupportedOnPlatform", doc.RootElement.GetProperty("status").GetString());
            JsonElement refused = doc.RootElement.GetProperty("refusedPaths");
            Assert.Equal(1, refused.GetArrayLength());
            Assert.Equal("shaders/include/lighting.hlsl", refused[0].GetProperty("virtualPath").GetString());
            Assert.Equal("ErrNotSupportedOnPlatform", refused[0].GetProperty("status").GetString());
        }

        Assert.Contains("art/materials/ok.mat", bridge.InvalidatedPaths);
        Assert.DoesNotContain("shaders/include/lighting.hlsl", bridge.InvalidatedPaths);
        Assert.True(reloadSub.Reader.TryRead(out OverlayStreamEvent? pathsEv));
        Assert.Equal("reload_done", pathsEv.EventType);
        using (JsonDocument evDoc = JsonDocument.Parse(pathsEv.DataJson))
        {
            Assert.False(evDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, evDoc.RootElement.GetProperty("reloadedCount").GetInt32());
            Assert.Equal("ErrNotSupportedOnPlatform", evDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, evDoc.RootElement.GetProperty("refusedPaths").GetArrayLength());
        }

        // 4. POST /overlay/hot-reload (scope: "all") excludes refused overlays from reloadedCount and reports ok=false.
        using IDisposable okReg = runtime.FileOverlayService.RegisterVirtualFile(
            "Art/Materials/all_ok.mat",
            Encoding.UTF8.GetBytes("ok"),
            priority: 10);
        runtime.FileOverlayService.SetMemoryOverlayFile(
            "Shaders/Common.inc",
            Encoding.UTF8.GetBytes("// inc"));

        using (HttpResponseMessage allResp = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", """{"scope":"all"}"""))
        {
            Assert.Equal(HttpStatusCode.OK, allResp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await allResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ErrNotSupportedOnPlatform", doc.RootElement.GetProperty("status").GetString());
            JsonElement refused = doc.RootElement.GetProperty("refusedPaths");
            Assert.Equal(1, refused.GetArrayLength());
            Assert.Equal("shaders/common.inc", refused[0].GetProperty("virtualPath").GetString());
            Assert.Equal("ErrNotSupportedOnPlatform", refused[0].GetProperty("status").GetString());
        }

        Assert.Contains("art/materials/all_ok.mat", bridge.InvalidatedPaths);
        Assert.DoesNotContain("shaders/common.inc", bridge.InvalidatedPaths);
    }

    [Fact]
    public async Task HotReloadPathsRefreshesLooseDirectoriesOnce()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var pump = StartFramePump(runtime);
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        using var http = CreateAuthClient(ctl);

        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-hotreload-batch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "Art", "Materials"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Art", "Materials", "p0.mat"), "m0");
            using IDisposable dirReg = runtime.FileOverlayService.RegisterDirectory(tempDir, priority: 50);

            int publishBefore = bridge.KnownOverlayPathsPublishCount;
            string[] paths = Enumerable.Range(0, 8).Select(i => $"Art/Materials/p{i}.mat").ToArray();
            string body = JsonSerializer.Serialize(new { scope = "paths", paths });

            using HttpResponseMessage resp = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", body);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(8, doc.RootElement.GetProperty("reloadedCount").GetInt32());

            Assert.Equal(publishBefore + 1, bridge.KnownOverlayPathsPublishCount);
            for (int i = 0; i < 8; i++)
            {
                Assert.Contains($"art/materials/p{i}.mat", bridge.InvalidatedPaths);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StalledSsePeerTimesOutAndReleasesSseGateSlot()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        ctl.SseWriteTimeout = TimeSpan.FromMilliseconds(150);
        ctl.SseKeepaliveInterval = TimeSpan.FromMilliseconds(40);

        using var stalledTcp = new System.Net.Sockets.TcpClient { ReceiveBufferSize = 4096 };
        await stalledTcp.ConnectAsync(IPAddress.Loopback, ctl.Port);
        using System.Net.Sockets.NetworkStream stalledStream = stalledTcp.GetStream();
        string rawReq =
            $"GET /events/stream HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{ctl.Port}\r\n" +
            $"Authorization: Bearer {ctl.BearerToken}\r\n\r\n";
        await stalledStream.WriteAsync(Encoding.ASCII.GetBytes(rawReq));
        await stalledStream.FlushAsync();

        await WaitUntilAsync(() => ctl.EventStream.SubscriberCount == 1, TimeSpan.FromSeconds(3));
        Assert.Equal(1, ctl.EventStream.SubscriberCount);

        // Flood large events without reading from stalledTcp so the OS send buffer fills and WriteAsync hits SseWriteTimeout.
        string bigPayload = "{\"pad\":\"" + new string('x', 32 * 1024) + "\"}";
        long deadline = Environment.TickCount64 + 6000;
        while (ctl.EventStream.SubscriberCount > 0 && Environment.TickCount64 < deadline)
        {
            for (int i = 0; i < 8; i++)
            {
                ctl.EventStream.Publish("test", "fill", bigPayload);
            }

            await Task.Delay(25);
        }

        Assert.Equal(0, ctl.EventStream.SubscriberCount);

        // All 4 SSE slots must now be free.
        using var http = CreateAuthClient(ctl);
        List<HttpResponseMessage> active = [];
        try
        {
            for (int i = 0; i < 4; i++)
            {
                HttpResponseMessage resp = await http.GetAsync(
                    $"http://127.0.0.1:{ctl.Port}/events/stream",
                    HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                active.Add(resp);
            }
        }
        finally
        {
            foreach (HttpResponseMessage r in active)
            {
                r.Dispose();
            }
        }
    }

    [Fact]
    public void OverlayEventStreamSanitizesEventTypeAndMaintainsMonotonicConcurrentOrdering()
    {
        using var stream = new OverlayEventStream();

        OverlayStreamEvent sanitized = stream.Publish("reload\r\n", "a\r\nb\x01c", "{\"ok\":true}");
        string frame = OverlayEventStream.FormatSseFrame(sanitized);
        Assert.Equal("reload", sanitized.Topic);
        Assert.DoesNotContain('\n', sanitized.EventType);
        Assert.DoesNotContain('\r', sanitized.EventType);
        Assert.DoesNotContain('\x01', sanitized.EventType);
        string[] frameLines = frame.Split('\n');
        Assert.Equal($"id: {sanitized.Sequence}", frameLines[0]);
        Assert.Equal($"event: {sanitized.EventType}", frameLines[1]);
        Assert.StartsWith("data: ", frameLines[2], StringComparison.Ordinal);

        // Concurrent publishers must produce strictly monotonic sequences in _recentRing and shader error snapshots.
        Parallel.For(0, 64, i =>
        {
            if ((i & 1) == 0)
            {
                stream.Publish("reload", "reload_done", $"{{\"i\":{i}}}");
            }
            else
            {
                stream.PublishShaderDiagnostic(0x13CB2F72u, 2u, $"err-{i}", i);
            }
        });

        using OverlayEventStream.Subscription replay = stream.Subscribe(topics: null, afterSequence: sanitized.Sequence);
        long prev = sanitized.Sequence;
        int count = 0;
        while (replay.Reader.TryRead(out OverlayStreamEvent? ev))
        {
            Assert.True(ev.Sequence > prev, $"Out-of-order replay sequence: {ev.Sequence} after {prev}");
            prev = ev.Sequence;
            count++;
        }

        Assert.Equal(64, count);
        IReadOnlyList<ShaderDiagnosticSnapshot> shaderErrors = stream.GetShaderErrorsAfter(sanitized.Sequence);
        Assert.Equal(32, shaderErrors.Count);
        for (int i = 1; i < shaderErrors.Count; i++)
        {
            Assert.True(shaderErrors[i].Sequence > shaderErrors[i - 1].Sequence);
        }
    }

    [Fact]
    public async Task LoneSurrogateJsonBodiesReturn400MalformedBody()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var ctl = OverlayControlServer.Start(runtime, port: 0);
        using var http = CreateAuthClient(ctl);

        using (HttpResponseMessage r1 = await PostJsonAsync(http, ctl.Port, "/overlay/memory-file", "{\"virtualPath\":\"\\uD800\",\"contentBase64\":\"AA==\"}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r1.StatusCode);
            Assert.Contains("malformed_body", await r1.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using (HttpResponseMessage r2 = await PostJsonAsync(http, ctl.Port, "/overlay/hot-reload", "{\"scope\":\"\\uD800\"}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r2.StatusCode);
            Assert.Contains("malformed_body", await r2.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"http://127.0.0.1:{ctl.Port}/overlay/memory-file")
        {
            Content = new StringContent("{\"virtualPath\":\"\\uD800\"}", Encoding.UTF8, "application/json"),
        };
        using (HttpResponseMessage r3 = await http.SendAsync(delReq))
        {
            Assert.Equal(HttpStatusCode.BadRequest, r3.StatusCode);
            Assert.Contains("malformed_body", await r3.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    private static HttpClient CreateAuthClient(OverlayControlServer ctl)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
        return http;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient http, int port, string path, string json)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        return http.PostAsync($"http://127.0.0.1:{port}{path}", content);
    }

    private static async Task<(string EventType, string Data)> ReadSseEventAsync(StreamReader reader, CancellationToken ct)
    {
        string eventType = string.Empty;
        string data = string.Empty;
        while (true)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                throw new EndOfStreamException("SSE stream ended before completing an event frame.");
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    return (eventType, data);
                }

                continue;
            }

            if (line.StartsWith(':'))
            {
                continue;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventType = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line[6..];
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
        }
    }

    private static PumpHandle StartFramePump(ClientHostRuntime runtime)
    {
        var cts = new CancellationTokenSource();
        Task task = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                runtime.TickFrame();
                await Task.Delay(5);
            }
        });
        return new PumpHandle(cts, task);
    }

    private sealed class PumpHandle(CancellationTokenSource cts, Task task) : IDisposable
    {
        public void Dispose()
        {
            cts.Cancel();
            try { task.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
            cts.Dispose();
        }
    }
}
