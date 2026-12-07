using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class OverlayAndControlPlane150Tests
{
    [Fact]
    public unsafe void Abi080StructSizesAndOffsetsMatchNativeContract()
    {
        Assert.Equal("1.5.0", SdkVersion.Current);
        Assert.Equal(0x00000800u, NativeShimConstants.AbiVersion);
        Assert.Equal(64, sizeof(NmOverlayState));
        Assert.Equal(32, sizeof(NmOverlayConfig));
        Assert.Equal(1304, sizeof(NmAbiTable));
    }

    [Fact]
    public void OverlayWriterEncodesLov1HeaderSkipOffsetsAndProcessesEvents()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        bool? observedVis = null;
        bool snapFired = false;
        OverlayShortcut? observedShortcut = null;
        ushort? observedPt = null;
        runtime.Overlay.VisibilityChanged += v => observedVis = v;
        runtime.Overlay.SnapshotRequested += () => snapFired = true;
        runtime.Overlay.ShortcutPressed += s => observedShortcut = s;
        runtime.Overlay.PassthroughHotkeyPressed += vk => observedPt = vk;

        runtime.Overlay.IsVisible = true;
        // Enqueue SnapshotRequested (0x0D), Shortcut Ctrl+P (0x0E -> 1), Passthrough F6 (0x0F -> 0x75)
        bridge.EnqueueSimulatedOverlayEvents([
            0x0D, 0, 0, 0, 0, 0, 0, 0,
            0x0E, 0, 2, 0, 0, 0, 0, 0, 1, 0,
            0x0F, 0, 2, 0, 0, 0, 0, 0, 0x75, 0,
        ]);

        bool winOpen = true;
        string cmd = "/pos";
        bool flag = false;
        using IDisposable sub = runtime.Overlay.RegisterRenderer("shell", ui =>
        {
            ui.SetPassthroughHotkeys([0x75, 0x76]);
            ui.BeginWindow("LECE Overlay##main", ref winOpen);
            ui.BadgeChip("DX12", OverlayColors.ChipOkBg, OverlayColors.Ok);
            ui.Text("Status: ok");
            ui.Checkbox("Auto-scroll", ref flag);
            ui.InputText("##cmd", ref cmd, hint: "Enter command...");
            ui.BeginPlot("FrameMs", -1f, 120f, "Sample", "ms");
            ui.PlotLine("dt", [8.3f, 10.1f, 9.4f], OverlayColors.Ok, shaded: true);
            ui.PlotHorizontalLine("60fps", 16.67, OverlayColors.Warn);
            ui.EndPlot();
            ui.EndWindow();
        });

        runtime.TickFrame();

        Assert.True(observedVis);
        Assert.True(snapFired);
        Assert.Equal(OverlayShortcut.CommandPalette, observedShortcut);
        Assert.Equal((ushort)0x75, observedPt);

        byte[] frame = bridge.LastSubmittedOverlayFrame;
        Assert.True(frame.Length > 32);
        Assert.Equal(OverlayService.CmdMagic, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4)));
        uint cmdCount = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4));
        Assert.True(cmdCount >= 10u);
    }

    [Fact]
    public void ModTabHubOrdersTabsAndCleansUpOnDispose()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        IDisposable t1 = runtime.Overlay.RegisterTab(new("z-mod", "Zeta", "MODS", Order: 20), _ => { });
        IDisposable t2 = runtime.Overlay.RegisterTab(new("a-mod", "Alpha", "MODS", Order: 10), _ => { });
        IDisposable t3 = runtime.Overlay.RegisterTab(new("dbg-extra", "Extra", "DEBUG", Order: 5), _ => { });

        Assert.Equal(["dbg-extra", "a-mod", "z-mod"], runtime.Overlay.RegisteredTabs.Select(t => t.Descriptor.Id).ToArray());

        t2.Dispose();
        Assert.Equal(["dbg-extra", "z-mod"], runtime.Overlay.RegisteredTabs.Select(t => t.Descriptor.Id).ToArray());

        t1.Dispose();
        t3.Dispose();
        Assert.Empty(runtime.Overlay.RegisteredTabs);
    }

    [Fact]
    public async Task ScreenshotEncodesValidPngHeaderAndLogRingMergesNativeAndManaged()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        byte[] rgba =
        [
            255, 0, 0, 255,   0, 255, 0, 255,
            0, 0, 255, 255,   255, 255, 255, 255,
        ];
        bridge.SetSimulatedOverlayScreenshot(2, 2, rgba);
        byte[]? png = await runtime.Overlay.CaptureScreenshotPngAsync(includeOverlay: true, timeoutMs: 1000);
        Assert.NotNull(png);
        Assert.True(png!.Length > 40);
        // Standard 8-byte PNG signature + IHDR chunk dimensions (2x2)
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png.Take(8).ToArray());
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));

        bridge.AppendSimulatedNativeLog("[+1.000ms] [INFO] native_marker_test");
        runtime.Overlay.RecordManagedLog("WARN", "overlay-test", "managed_marker_test");
        IReadOnlyList<OverlayLogEntry> logs = runtime.Overlay.GetRecentLogs(50);
        Assert.Contains(logs, l => l.Source == "native" && l.Message.Contains("native_marker_test", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Source == "overlay-test" && l.Level == "WARN" && l.Message == "managed_marker_test");
    }

    [Fact]
    public async Task ControlServerEnforcesAuthOriginHostAndServesRoutes()
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-ctl-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var pumpCts = new CancellationTokenSource();
            Task pumpTask = Task.Run(async () =>
            {
                while (!pumpCts.IsCancellationRequested)
                {
                    runtime.TickFrame();
                    await Task.Delay(5).ConfigureAwait(false);
                }
            });
            try
            {
            using var ctl = OverlayControlServer.Start(runtime, port: 0, tokenDirectory: tmpDir);

            string tokenPath = Path.Combine(tmpDir, $"lece-ctl-{ctl.Port}.token");
            Assert.True(File.Exists(tokenPath));
            Assert.Equal(ctl.BearerToken, File.ReadAllText(tokenPath));
            Assert.Equal(ctl.Port, runtime.Overlay.ControlPort);

            using IDisposable act = runtime.Overlay.RegisterControlAction("drift", _ => """{"available":true,"cells":0.42}""");
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };

            // Missing auth -> 401
            using HttpResponseMessage unauth = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // Origin header -> 403 even with valid token
            using var originReq = new HttpRequestMessage(HttpMethod.Get, "/health");
            originReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            originReq.Headers.Add("Origin", "https://evil.example");
            using HttpResponseMessage originResp = await http.SendAsync(originReq);
            Assert.Equal(HttpStatusCode.Forbidden, originResp.StatusCode);

            // Valid GET /health
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            string healthJson = await http.GetStringAsync("/health");
            using (JsonDocument doc = JsonDocument.Parse(healthJson))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("1.5.0", doc.RootElement.GetProperty("sdkVersion").GetString());
                Assert.Equal("Dx12", doc.RootElement.GetProperty("backend").GetString());
            }

            // Delegated GET /drift
            string driftJson = await http.GetStringAsync("/drift");
            Assert.Contains("0.42", driftJson, StringComparison.Ordinal);

            // POST /overlay without application/json -> 415
            using HttpResponseMessage badCt = await http.PostAsync("/overlay", new StringContent("{}", Encoding.UTF8, "text/plain"));
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, badCt.StatusCode);

            // Valid POST /overlay toggle
            using HttpResponseMessage togResp = await http.PostAsync("/overlay", new StringContent("""{"visible":true,"scale":1.25}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, togResp.StatusCode);
            Assert.True(runtime.Overlay.IsVisible);
            Assert.Equal(1.25f, bridge.SimulatedOverlayConfig.ScaleOverride);

            // POST /window & POST /input
            using HttpResponseMessage winResp = await http.PostAsync("/window", new StringContent("""{"mode":"windowed","width":1600,"height":900}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, winResp.StatusCode);
            Assert.Equal((OverlayWindowMode.Windowed, 1600, 900), bridge.LastSimulatedWindowMode);

            using HttpResponseMessage inResp = await http.PostAsync("/input", new StringContent("""{"kind":"key","code":45}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, inResp.StatusCode);
            Assert.Equal(OverlaySyntheticInputKind.KeyPress, bridge.LastSimulatedOverlayInput?.Kind);

            // Malformed JSON -> 400
            using HttpResponseMessage badJson = await http.PostAsync("/overlay", new StringContent("{not-json", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);

            // POST /screenshot rejects traversal / absolute paths and writes bare .png inside screenshots/
            bridge.SetSimulatedOverlayScreenshot(1, 1, [255, 0, 0, 255]);
            using HttpResponseMessage travResp = await http.PostAsync("/screenshot", new StringContent("""{"path":"../escape.png"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, travResp.StatusCode);
            using HttpResponseMessage absResp = await http.PostAsync("/screenshot", new StringContent("""{"path":"C:\\temp\\escape.png"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, absResp.StatusCode);
            using HttpResponseMessage extResp = await http.PostAsync("/screenshot", new StringContent("""{"path":"note.txt"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, extResp.StatusCode);
            using HttpResponseMessage okShot = await http.PostAsync("/screenshot", new StringContent("""{"path":"ok.png"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, okShot.StatusCode);
            Assert.True(File.Exists(Path.Combine(tmpDir, "screenshots", "ok.png")));

            // GET /state marshaled cleanly onto game thread
            string stateJson = await http.GetStringAsync("/state");
            Assert.Contains("frameCount", stateJson, StringComparison.Ordinal);

            // Token file removed on dispose
            ctl.Dispose();
            Assert.False(File.Exists(tokenPath));
            Assert.Equal(0, runtime.Overlay.ControlPort);
            }
            finally
            {
                pumpCts.Cancel();
                await pumpTask;
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void RendererRollbackGhostClearCanvasCoalesceHashIdAndOverflowGuard()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        runtime.Overlay.IsVisible = true;

        // 1. Throwing renderer and unbalanced-stack renderer both roll back without poisoning healthy sibling.
        using IDisposable good = runtime.Overlay.RegisterRenderer("good", ui =>
        {
            ui.BeginWindow("GoodWin");
            ui.Text("ok");
            ui.EndWindow();
        }, priority: 1);
        using IDisposable badThrow = runtime.Overlay.RegisterRenderer("bad-throw", ui =>
        {
            ui.BeginWindow("BadWin");
            throw new InvalidOperationException("boom");
        }, priority: 2);
        using IDisposable badUnbal = runtime.Overlay.RegisterRenderer("bad-unbal", ui =>
        {
            ui.BeginWindow("SwallowedFaultWin");
            // Intentionally omit EndWindow (simulates fault-isolated swallowed exception).
        }, priority: 3);

        runtime.TickFrame();
        byte[] frame = bridge.LastSubmittedOverlayFrame;
        Assert.Equal(OverlayService.CmdMagic, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4)));
        // Only good renderer's PushId + BeginWindow + Text + EndWindow + PopId = 5 commands survive.
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4)));

        // 2. Oversized (> 4 MiB) renderer is rolled back cleanly instead of throwing out of TickFrame.
        string big = new('A', 60_000);
        using IDisposable huge = runtime.Overlay.RegisterRenderer("huge", ui =>
        {
            ui.BeginWindow("Huge");
            for (int i = 0; i < 80; i++) ui.Text(big);
            ui.EndWindow();
        }, priority: 4);
        runtime.TickFrame();
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(bridge.LastSubmittedOverlayFrame.AsSpan(4, 4)));
        huge.Dispose();
        badThrow.Dispose();
        badUnbal.Dispose();

        // 3. Disposing last renderer submits an empty clearing frame once (no ghost UI).
        good.Dispose();
        runtime.TickFrame();
        Assert.Empty(bridge.LastSubmittedOverlayFrame);
        ulong countAfterClear = bridge.OverlayGetState().RenderedFrames;
        runtime.TickFrame();
        Assert.Equal(countAfterClear, bridge.OverlayGetState().RenderedFrames);

        // 4. ### ID hashing matches ImGui (ignores prefix before ###) and hashes UTF-8 bytes.
        Assert.Equal(
            OverlayService.ComputeWidgetIdForTest("Title A###shared"),
            OverlayService.ComputeWidgetIdForTest("Title B###shared"));
        Assert.NotEqual(
            OverlayService.ComputeWidgetIdForTest("A##one"),
            OverlayService.ComputeWidgetIdForTest("B##one"));

        // 5. Multiple CanvasInput events for the same widget coalesce across Present() ticks.
        uint cvId = 0x12345678u;
        byte[] MakeCanvasEvt(float dx, float dy, float wheel, byte lclick, byte rclick, byte dragging)
        {
            byte[] e = new byte[40];
            e[0] = 0x0B; // CanvasInput
            BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(2, 2), 32);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(4, 4), cvId);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(8, 4), 10f);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(12, 4), 20f);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(16, 4), dx);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(20, 4), dy);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(24, 4), wheel);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(28, 4), 400f);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(32, 4), 300f);
            e[36] = 1;
            e[37] = lclick;
            e[38] = rclick;
            e[39] = dragging;
            return e;
        }

        // Compute exact widget ID used inside renderer ("cv" PushId + "map" BeginCanvas)
        byte[] golden = OverlayService.BuildSingleWindowFrameForTest("G", "hi");
        Assert.Equal(40, golden.Length);
        Assert.Equal(0x10, golden[8]);  // BeginWindow
        Assert.Equal(40u, BinaryPrimitives.ReadUInt32LittleEndian(golden.AsSpan(12, 4)));
        Assert.Equal(0x40, golden[28]); // Text
        Assert.Equal(0x11, golden[36]); // EndWindow

        OverlayCanvasInput? merged = null;
        using IDisposable cvReg = runtime.Overlay.RegisterRenderer("cv", ui =>
        {
            ui.BeginWindow("W");
            merged = ui.BeginCanvas("map", 400f, 300f, 0xFF000000u);
            ui.EndCanvas();
            ui.EndWindow();
        });
        // Inspect widget id from submitted frame (PushId(4+4) + BeginWindow(4+4+4+4+1+2+1=20) + BeginCanvas(4+4+id@+8))
        runtime.TickFrame();
        byte[] cf = bridge.LastSubmittedOverlayFrame;
        cvId = BinaryPrimitives.ReadUInt32LittleEndian(cf.AsSpan(8 + 8 + 20 + 8, 4));
        byte[] combined = [.. MakeCanvasEvt(2.5f, -1f, 1f, 1, 0, 1), .. MakeCanvasEvt(3.5f, 4f, -0.5f, 0, 1, 0)];
        bridge.EnqueueSimulatedOverlayEvents(combined);
        runtime.TickFrame();
        Assert.NotNull(merged);
        Assert.Equal(6.0f, merged!.Value.DragDeltaX, 3);
        Assert.Equal(3.0f, merged.Value.DragDeltaY, 3);
        Assert.Equal(0.5f, merged.Value.Wheel, 3);
        Assert.True(merged.Value.LeftClicked);
        Assert.True(merged.Value.RightClicked);
        Assert.True(merged.Value.IsDragging);
    }

    [Fact]
    public void ControlServerExplicitTokenSkipsDiskAndRejectsShortToken()
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-tok-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();

            // Valid >= 32 char explicit token is honored and NOT written to disk.
            string explicitTok = new('a', 40);
            using (var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: explicitTok, tokenDirectory: tmpDir))
            {
                Assert.Equal(explicitTok, ctl.BearerToken);
                Assert.False(File.Exists(Path.Combine(tmpDir, $"lece-ctl-{ctl.Port}.token")));
            }

            // Short explicit token falls back to 64-hex CSPRNG and writes token file.
            using (var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: "too-short", tokenDirectory: tmpDir))
            {
                Assert.NotEqual("too-short", ctl.BearerToken);
                Assert.Equal(64, ctl.BearerToken.Length);
                Assert.True(File.Exists(Path.Combine(tmpDir, $"lece-ctl-{ctl.Port}.token")));
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
