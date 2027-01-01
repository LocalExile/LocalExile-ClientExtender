using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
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
        Assert.True(SdkVersion.IsCompatible(">=1.5.0 <2.0.0"));
        Assert.Equal(0x00000C00u, NativeShimConstants.AbiVersion);
        Assert.Equal(64, sizeof(NmOverlayState));
        Assert.Equal(32, sizeof(NmOverlayConfig));
        Assert.Equal(1936, sizeof(NmAbiTable));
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
        using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { EnableModConfigMenu = false });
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
                Assert.Equal(SdkVersion.Current, doc.RootElement.GetProperty("sdkVersion").GetString());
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

            using HttpResponseMessage vfOn = await http.PostAsync("/window", new StringContent("""{"mode":"virtual_focus"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, vfOn.StatusCode);
            Assert.Equal((OverlayWindowMode.VirtualFocus, 0, 0), bridge.LastSimulatedWindowMode);
            using HttpResponseMessage vfOff = await http.PostAsync("/window", new StringContent("""{"mode":"virtual_focus_off"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, vfOff.StatusCode);
            Assert.Equal((OverlayWindowMode.VirtualFocusOff, 0, 0), bridge.LastSimulatedWindowMode);
            bridge.SimulatedWindowModeResult = false;
            using HttpResponseMessage vfFail = await http.PostAsync("/window", new StringContent("""{"mode":"virtual_focus"}""", Encoding.UTF8, "application/json"));
            Assert.Contains("virtual_focus_unavailable", await vfFail.Content.ReadAsStringAsync());
            using HttpResponseMessage focusFail = await http.PostAsync("/window", new StringContent("""{"mode":"focus"}""", Encoding.UTF8, "application/json"));
            Assert.Contains("window_unavailable", await focusFail.Content.ReadAsStringAsync());
            bridge.SimulatedWindowModeResult = true;

            using HttpResponseMessage inResp = await http.PostAsync("/input", new StringContent("""{"kind":"key","code":45}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, inResp.StatusCode);
            Assert.Equal(OverlaySyntheticInputKind.KeyPress, bridge.LastSimulatedOverlayInput?.Kind);

            // Malformed JSON -> 400
            using HttpResponseMessage badJson = await http.PostAsync("/overlay", new StringContent("{not-json", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);

            // Non-object JSON body, disguised Content-Type parameter, and non-finite scale
            using HttpResponseMessage arrJson = await http.PostAsync("/overlay", new StringContent("[1,2,3]", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, arrJson.StatusCode);

            using (var badParamReq = new HttpRequestMessage(HttpMethod.Post, "/overlay"))
            {
                badParamReq.Content = new ByteArrayContent("{}"u8.ToArray());
                badParamReq.Content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=application/json");
                using HttpResponseMessage badParamResp = await http.SendAsync(badParamReq);
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, badParamResp.StatusCode);
            }

            using HttpResponseMessage infScale = await http.PostAsync("/overlay", new StringContent("""{"scale":1e309}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, infScale.StatusCode);

            // Raw HTTP framing checks: Transfer-Encoding and duplicate Content-Length must be rejected with 400
            static async Task<string> SendRawAsync(int port, string raw)
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                using NetworkStream ns = tcp.GetStream();
                byte[] reqBytes = Encoding.ASCII.GetBytes(raw);
                await ns.WriteAsync(reqBytes);
                await ns.FlushAsync();
                byte[] buf = new byte[512];
                int n = await ns.ReadAsync(buf);
                return Encoding.ASCII.GetString(buf, 0, n);
            }

            string teResp = await SendRawAsync(ctl.Port,
                $"POST /overlay HTTP/1.1\r\nHost: 127.0.0.1:{ctl.Port}\r\nAuthorization: Bearer {ctl.BearerToken}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\n2\r\n{{}}\r\n0\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 400 ", teResp, StringComparison.Ordinal);

            string dupClResp = await SendRawAsync(ctl.Port,
                $"POST /overlay HTTP/1.1\r\nHost: 127.0.0.1:{ctl.Port}\r\nAuthorization: Bearer {ctl.BearerToken}\r\nContent-Type: application/json\r\nContent-Length: 2\r\nContent-Length: 2\r\n\r\n{{}}");
            Assert.StartsWith("HTTP/1.1 400 ", dupClResp, StringComparison.Ordinal);

            string badHdrResp = await SendRawAsync(ctl.Port,
                $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{ctl.Port}\r\nAuthorization: Bearer {ctl.BearerToken}\r\nMalformedHeaderLine\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 400 ", badHdrResp, StringComparison.Ordinal);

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
        using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { EnableModConfigMenu = false });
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

        // 2. Oversized (> 16 MiB) renderer is rolled back cleanly instead of throwing out of TickFrame.
        string big = new('A', 60_000);
        using IDisposable huge = runtime.Overlay.RegisterRenderer("huge", ui =>
        {
            ui.BeginWindow("Huge");
            for (int i = 0; i < 300; i++) ui.Text(big);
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

        // 4. ### ID hashing matches ImGui (ignores prefix before last ###) and hashes UTF-8 bytes.
        Assert.Equal(
            OverlayService.ComputeWidgetIdForTest("Title A###shared"),
            OverlayService.ComputeWidgetIdForTest("Title B###shared"));
        Assert.Equal(
            OverlayService.ComputeWidgetIdForTest("A###x###\u00e9"),
            OverlayService.ComputeWidgetIdForTest("B###\u00e9"));
        Assert.NotEqual(
            OverlayService.ComputeWidgetIdForTest("A##one"),
            OverlayService.ComputeWidgetIdForTest("B##one"));

        // 4b. Unbalanced group/style and tab scope underflow roll back without corrupting outer window.
        using IDisposable badGroup = runtime.Overlay.RegisterRenderer("bad-group", ui =>
        {
            ui.BeginWindow("GrpWin");
            ui.BeginGroup();
            ui.EndWindow();
        }, priority: 10);
        using IDisposable badColor = runtime.Overlay.RegisterRenderer("bad-color", ui =>
        {
            ui.BeginWindow("ColWin");
            ui.PushStyleColor(0, OverlayColors.Ok);
            ui.EndWindow();
        }, priority: 11);
        using IDisposable underflowTab = runtime.Overlay.RegisterTab(new("bad-tab", "Bad", "MODS", Order: 1), ui =>
        {
            ui.Text("should rollback");
            ui.EndWindow();
            ui.EndChild();
            ui.PopId();
        });
        using IDisposable hostWin = runtime.Overlay.RegisterRenderer("host-win", ui =>
        {
            ui.BeginWindow("Host");
            runtime.Overlay.RegisteredTabs[0].OnDraw(ui);
            ui.Text("after");
            ui.EndWindow();
        }, priority: 12);
        runtime.TickFrame();
        byte[] hf = bridge.LastSubmittedOverlayFrame;
        // Host only: PushId + BeginWindow + Text("after") + EndWindow + PopId = 5 commands (badGroup, badColor, underflowTab all rolled back).
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(hf.AsSpan(4, 4)));
        uint winSkip = BinaryPrimitives.ReadUInt32LittleEndian(hf.AsSpan(8 + 8 + 4, 4));
        Assert.Equal((uint)(hf.Length - 4), winSkip); // Skip lands right after EndWindow (before 4-byte outer PopId)
        hostWin.Dispose();
        underflowTab.Dispose();
        badColor.Dispose();
        badGroup.Dispose();

        // 5. Multiple CanvasInput events for the same widget coalesce across Present() ticks,
        //    preserving click coordinates when a later non-click event moves the pointer.
        uint cvId = 0x12345678u;
        byte[] MakeCanvasEvt(float mx, float my, float dx, float dy, float wheel, byte lclick, byte rclick, byte dragging)
        {
            byte[] e = new byte[40];
            e[0] = 0x0B; // CanvasInput
            BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(2, 2), 32);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(4, 4), cvId);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(8, 4), mx);
            BinaryPrimitives.WriteSingleLittleEndian(e.AsSpan(12, 4), my);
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
        byte[] combined = [.. MakeCanvasEvt(12f, 34f, 2.5f, -1f, 1f, 1, 0, 1), .. MakeCanvasEvt(99f, 88f, 3.5f, 4f, -0.5f, 0, 0, 0)];
        bridge.EnqueueSimulatedOverlayEvents(combined);
        runtime.TickFrame();
        Assert.NotNull(merged);
        Assert.Equal(12f, merged!.Value.MouseX, 3);
        Assert.Equal(34f, merged.Value.MouseY, 3);
        Assert.Equal(6.0f, merged.Value.DragDeltaX, 3);
        Assert.Equal(3.0f, merged.Value.DragDeltaY, 3);
        Assert.Equal(0.5f, merged.Value.Wheel, 3);
        Assert.True(merged.Value.LeftClicked);
        Assert.False(merged.Value.RightClicked);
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

    [Fact]
    public async Task ControlServerWaitReturnsTimeoutJsonInsteadOfDroppingConnectionWhenStepCancels()
    {
        // Regression test for Issue #26: POST /wait for game-thread conditions (in_game/area/mod_loaded)
        // must return {"ok":false,"matched":false,"error":"timeout"} instead of dropping the connection
        // when the per-step CancellationToken expires before the game thread runs the final check.
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-wait-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            // Do NOT pump the game thread so stepCts is guaranteed to cancel before OnGameThreadAsync completes.
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('b', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);

            foreach (string payload in new[]
            {
                """{"condition":"area","value":"NoSuchArea","timeoutMs":60}""",
                """{"condition":"mod_loaded","value":"no-such-mod","timeoutMs":60}""",
                """{"condition":"in_game","timeoutMs":60}""",
            })
            {
                using HttpResponseMessage resp = await http.PostAsync(
                    "/wait",
                    new StringContent(payload, Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                string body = await resp.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(body);
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("matched").GetBoolean());
                Assert.Equal("timeout", doc.RootElement.GetProperty("error").GetString());
            }

            // Also verify normal active-pump polling returns timeout JSON cleanly when condition never matches.
            using var pumpCts = new CancellationTokenSource();
            Task pumpTask = Task.Run(async () =>
            {
                while (!pumpCts.IsCancellationRequested)
                {
                    runtime.TickFrame();
                    try { await Task.Delay(15, pumpCts.Token); } catch (OperationCanceledException) { break; }
                }
            });
            try
            {
                using HttpResponseMessage resp = await http.PostAsync(
                    "/wait",
                    new StringContent("""{"condition":"area","value":"NoSuchArea","timeoutMs":120}""", Encoding.UTF8, "application/json"));
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                string body = await resp.Content.ReadAsStringAsync();
                using JsonDocument doc = JsonDocument.Parse(body);
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("matched").GetBoolean());
                Assert.Equal("timeout", doc.RootElement.GetProperty("error").GetString());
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
}
