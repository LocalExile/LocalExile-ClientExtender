using System.Buffers.Binary;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class OverlayWorldDrawAndLatchTests
{
    private sealed class StubCameraService(
        CameraState state,
        Func<float, float, float, (bool Ok, float X, float Y)> projector) : ICameraService
    {
        public CameraState GetState() => state;

        public bool TryWorldToScreen(float worldX, float worldY, float worldZ, out float screenX, out float screenY)
        {
            (bool ok, float sx, float sy) = projector(worldX, worldY, worldZ);
            screenX = sx;
            screenY = sy;
            return ok;
        }

        public void SetZoomOverride(float? zoomOverride) { }
    }

    private sealed class RecordingOverlayDraw(OverlayState state) : IOverlayDraw
    {
        public OverlayState State => state;
        public float Scale => 1f;
        public List<(float X0, float Y0, float X1, float Y1)> Lines { get; } = [];
        public List<(float Cx, float Cy, float Radius)> Circles { get; } = [];
        public List<int> Polylines { get; } = [];
        public List<(float X, float Y, string Text)> Texts { get; } = [];
        public List<(float X0, float Y0, float X1, float Y1)> Images { get; } = [];

        public void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f) =>
            Lines.Add((x0, y0, x1, y1));

        public void DrawCircle(
            float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f, int segments = 0) =>
            Circles.Add((cx, cy, radius));

        public void DrawPolyline(
            ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness = 1f, bool closed = false) =>
            Polylines.Add(xs.Length);

        public void DrawText(float x, float y, uint abgr, string text, float fontScale = 1f) =>
            Texts.Add((x, y, text));

        public void DrawImage(
            OverlayTextureHandle texture, float x0, float y0, float x1, float y1,
            uint tintAbgr = 0xFFFFFFFFu, float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f) =>
            Images.Add((x0, y0, x1, y1));

        // Unused interface members for this recording stub
        public void SetPassthroughHotkeys(ReadOnlySpan<ushort> virtualKeys) { }
        public void SetHotkeyCapture(bool capturing) { }
        public void SetNextWindowPos(
            float x, float y, OverlayCond cond = OverlayCond.FirstUseEver, float pivotX = 0f, float pivotY = 0f) { }
        public void SetNextWindowSize(float width, float height, OverlayCond cond = OverlayCond.FirstUseEver) { }
        public void SetNextWindowSizeConstraints(float minW, float minH, float maxW, float maxH) { }
        public void SetNextWindowBgAlpha(float alpha) { }
        public void SetNextItemWidth(float width) { }
        public void SetKeyboardFocusHere(int offset = 0) { }
        public void SetScrollHereY(float centerYRatio = 1.0f) { }
        public bool BeginWindow(string title, ref bool open, OverlayWindowFlags flags = OverlayWindowFlags.None) =>
            true;
        public void BeginWindow(string title, OverlayWindowFlags flags = OverlayWindowFlags.None) { }
        public void EndWindow() { }
        public void BeginChild(
            string id, float width = 0f, float height = 0f,
            OverlayChildFlags childFlags = OverlayChildFlags.None,
            OverlayWindowFlags windowFlags = OverlayWindowFlags.None) { }
        public void EndChild() { }
        public void BeginTabBar(string id, uint flags = 0) { }
        public void EndTabBar() { }
        public bool BeginTabItem(string label, OverlayTabItemFlags flags = OverlayTabItemFlags.None) => false;
        public void EndTabItem() { }
        public void BeginTable(
            string id, int columns, OverlayTableFlags flags = OverlayTableFlags.DataTable,
            float outerWidth = 0f, float outerHeight = 0f) { }
        public void TableSetupColumn(
            string label, OverlayTableColumnFlags flags = OverlayTableColumnFlags.None,
            float initWidthOrWeight = 0f) { }
        public void TableSetupScrollFreeze(int cols, int rows) { }
        public void TableHeadersRow() { }
        public void TableNextRow(uint flags = 0, float minRowHeight = 0f) { }
        public void TableNextColumn() { }
        public void TableSetColumnIndex(int column) { }
        public void EndTable() { }
        public bool BeginCollapsingHeader(
            string label, OverlayTreeNodeFlags flags = OverlayTreeNodeFlags.None, bool? forceOpen = null) => false;
        public void EndCollapsingHeader() { }
        public void BeginPopupModal(string title, OverlayWindowFlags flags = OverlayWindowFlags.AlwaysAutoResize)
        {
            _ = this;
        }
        public bool BeginPopupModal(
            string title, bool openNow = false, OverlayWindowFlags flags = OverlayWindowFlags.AlwaysAutoResize)
        {
            _ = this;
            return false;
        }
        public void CloseCurrentPopup() { }
        public void EndPopup() { }
        public void BeginItemTooltip() { }
        public void EndTooltip() { }
        public void BeginGroup() { }
        public void EndGroup() { }
        public void BeginDisabled(bool disabled = true) { }
        public void EndDisabled() { }
        public void PushId(string id) { }
        public void PushId(int id) { }
        public void PopId() { }
        public void PushStyleColor(int colorIndex, uint abgr) { }
        public void PopStyleColor(int count = 1) { }
        public void PushStyleVar(int varIndex, float val) { }
        public void PushStyleVar(int varIndex, float x, float y) { }
        public void PopStyleVar(int count = 1) { }
        public void SameLine(float offsetFromStartX = 0f, float spacing = -1f) { }
        public void Separator() { }
        public void SeparatorText(string label) { }
        public void Spacing() { }
        public void Dummy(float width, float height) { }
        public void Indent(float indentW = 0f) { }
        public void Unindent(float indentW = 0f) { }
        public void SetCursorPosX(float x) { }
        public void SetCursorPosY(float y) { }
        public void Text(string text) { }
        public void TextColored(uint abgr, string text) { }
        public void TextWrapped(string text, uint? abgr = null) { }
        public void TextDisabled(string text) { }
        public void BulletText(string text) { }
        public void ProgressBar(float fraction, float width = -1f, float height = 0f, string? overlay = null) { }
        public void BadgeChip(string label, uint backgroundAbgr, uint foregroundAbgr) { }
        public bool Button(string label, float width = 0f, float height = 0f) => false;
        public bool SmallButton(string label) => false;
        public bool CopyButton(string label, string textToCopy) => false;
        public bool Checkbox(string label, ref bool value) => false;
        public bool RadioButton(string label, bool active) => false;
        public bool SliderInt(string label, ref int value, int min, int max, string format = "%d") => false;
        public bool SliderFloat(string label, ref float value, float min, float max, string format = "%.2f") => false;
        public bool InputInt(string label, ref int value, int step = 1) => false;
        public bool InputFloat(
            string label, ref float value, float step = 0.1f, float stepFast = 1f, string format = "%.2f")
        {
            _ = this;
            return false;
        }
        public OverlayInputTextResult InputText(
            string label, ref string value, string? hint = null, int maxLength = 256,
            OverlayInputTextFlags flags = OverlayInputTextFlags.None, bool forceSetBuffer = false) => default;
        public bool Combo(string label, ref int selectedIndex, IReadOnlyList<string> items) => false;
        public bool Selectable(
            string label, bool selected = false, OverlaySelectableFlags flags = OverlaySelectableFlags.None,
            float width = 0f, float height = 0f) => false;
        public void Image(
            OverlayTextureHandle texture, float width, float height,
            float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f) { }
        public void Tooltip(string text) { _ = this; }
        public void HoverTooltip(string text) { _ = this; }
        public OverlayCanvasInput BeginCanvas(string id, float width, float height, uint backgroundAbgr = 0u) =>
            default;
        public void CanvasLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f) { }
        public void CanvasRect(
            float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f) { }
        public void CanvasCircle(
            float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f) { }
        public void CanvasTriangle(
            float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true) { }
        public void CanvasText(float x, float y, uint abgr, string text) { }
        public void CanvasImage(
            OverlayTextureHandle texture, float x0, float y0, float x1, float y1,
            uint tintAbgr = 0xFFFFFFFFu, float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f) { }
        public void EndCanvas() { }
        public void BeginPlot(
            string title, float width = -1f, float height = 180f, string? xLabel = null, string? yLabel = null,
            bool autoFit = true, double yMin = 0.0, double yMax = 0.0, uint flags = 0) { }
        public void PlotLine(
            string label, ReadOnlySpan<float> values, uint abgr,
            bool shaded = false, float xStart = 0f, float xStep = 1f) { }
        public void PlotLineXY(string label, ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr) { }
        public void PlotHorizontalLine(string label, double yValue, uint abgr) { }
        public void EndPlot() { }
    }

    [Fact]
    public void OverlayWorldDrawExtensions_ProjectsAndCullsBehindCameraAndOffscreen()
    {
        CameraState camState = CameraState.Invalid with
        {
            IsValid = true,
            ViewportWidth = 1000f,
            ViewportHeight = 500f,
        };
        OverlayState ovState = OverlayState.Empty with { DisplayWidth = 2000u, DisplayHeight = 1000u };
        var draw = new RecordingOverlayDraw(ovState);

        // Simple orthographic-like stub: Z < 0 means behind camera; X, Y map directly to client pixels.
        var cam = new StubCameraService(camState, (x, y, z) => z < 0f ? (false, 0f, 0f) : (true, x, y));

        // On-screen circle scaled 2x from client (1000x500) to swapchain (2000x1000)
        Assert.True(draw.DrawWorldCircle(cam, new WorldPosition3D(250f, 125f, 10f), 12f, 0xFF00FF00u));
        Assert.Single(draw.Circles);
        Assert.Equal((500f, 250f, 12f), draw.Circles[0]);

        // Behind camera rejected
        Assert.False(draw.DrawWorldCircle(cam, new WorldPosition3D(250f, 125f, -5f), 12f, 0xFF00FF00u));
        Assert.Single(draw.Circles);

        // Far offscreen culled
        Assert.False(draw.DrawWorldCircle(cam, new WorldPosition3D(5000f, 250f, 10f), 12f, 0xFF00FF00u));
        Assert.Single(draw.Circles);

        // World line, text, ring, box, image
        Assert.True(draw.DrawWorldLine(
            cam, new WorldPosition3D(10f, 10f, 1f), new WorldPosition3D(100f, 100f, 1f), 0xFFFFFFFFu));
        Assert.Single(draw.Lines);

        Assert.True(draw.DrawWorldText(cam, new WorldPosition3D(100f, 100f, 1f), 0xFFFFFFFFu, "Boss"));
        Assert.Single(draw.Texts);

        Assert.True(draw.DrawWorldRing3D(cam, new WorldPosition3D(200f, 200f, 1f), 50f, 0xFF00FFFFu, segments: 16));
        Assert.Single(draw.Polylines);
        Assert.Equal(16, draw.Polylines[0]);

        Assert.True(draw.DrawWorldBox(
            cam, new WorldPosition3D(50f, 50f, 1f), new WorldPosition3D(80f, 80f, 20f), 0xFF00FFFFu));
        Assert.Equal(1 + 12, draw.Lines.Count);

        Assert.True(draw.DrawWorldImage(
            cam, new WorldPosition3D(300f, 150f, 1f), new OverlayTextureHandle(1u), 40f, 20f));
        Assert.Single(draw.Images);
        Assert.Equal((580f, 290f, 620f, 310f), draw.Images[0]);
    }

    [Fact]
    public void OverlayWorldDrawExtensions_RejectsNonFiniteInputsAndDrawsViewportCrossingRing()
    {
        CameraState camState = CameraState.Invalid with
        {
            IsValid = true,
            ViewportWidth = 1000f,
            ViewportHeight = 500f,
        };
        OverlayState ovState = OverlayState.Empty with { DisplayWidth = 1000u, DisplayHeight = 500u };
        var draw = new RecordingOverlayDraw(ovState);
        var cam = new StubCameraService(camState, (x, y, z) => (true, x, y));
        var center = new WorldPosition3D(500f, 250f, 1f);

        Assert.False(OverlayWorldDrawExtensions.TryProjectToOverlayScreen(
            draw, cam, center, out _, out _, cullMarginPixels: float.NaN));
        Assert.False(draw.DrawWorldLine(cam, center, new WorldPosition3D(600f, 250f, 1f), 0xFFFFFFFFu, float.NaN));
        Assert.False(draw.DrawWorldLine(
            cam, center, new WorldPosition3D(600f, 250f, 1f), 0xFFFFFFFFu, float.PositiveInfinity));
        Assert.False(draw.DrawWorldCircle(cam, center, float.NaN, 0xFFFFFFFFu));
        Assert.False(draw.DrawWorldCircle(cam, center, 10f, 0xFFFFFFFFu, thickness: float.PositiveInfinity));
        Assert.False(draw.DrawWorldRing3D(cam, center, 100f, 0xFFFFFFFFu, thickness: float.NaN));
        Assert.False(draw.DrawWorldText(cam, center, 0xFFFFFFFFu, "Hi", offsetX: float.NaN));
        Assert.False(draw.DrawWorldText(cam, center, 0xFFFFFFFFu, "Hi", fontScale: float.PositiveInfinity));
        Assert.False(draw.DrawWorldBox(cam, center, new WorldPosition3D(510f, 260f, 5f), 0xFFFFFFFFu, float.NaN));
        Assert.False(draw.DrawWorldImage(cam, center, new OverlayTextureHandle(1u), float.NaN, 20f));
        Assert.False(draw.DrawWorldImage(
            cam, center, new OverlayTextureHandle(1u), 20f, float.PositiveInfinity));
        Assert.False(draw.DrawWorldImage(
            cam, center, new OverlayTextureHandle(1u), 20f, 20f, offsetY: float.NaN));

        // Overflow during client-to-swapchain scaling rejected
        var tinyCam = new StubCameraService(
            camState with { ViewportWidth = 1e-38f, ViewportHeight = 500f },
            (_, _, _) => (true, 1e38f, 250f));
        Assert.False(draw.DrawWorldCircle(tinyCam, center, 10f, 0xFFFFFFFFu));

        // Infinite viewport rejected rather than collapsing points to (0, 0)
        var infCam = new StubCameraService(
            camState with { ViewportWidth = float.PositiveInfinity, ViewportHeight = 500f },
            (x, y, _) => (true, x, y));
        Assert.False(OverlayWorldDrawExtensions.TryProjectToOverlayScreen(draw, infCam, new(5000f, 250f, 1f),
            out _, out _));

        // Extreme-finite float32 additions that overflow to Infinity rejected cleanly
        Assert.False(draw.DrawWorldText(
            cam, new WorldPosition3D(2e38f, 250f, 1f), 0xFFFFFFFFu, "Overflow", offsetX: 2e38f));
        Assert.False(draw.DrawWorldImage(
            cam, new WorldPosition3D(1e38f, 250f, 1f), new OverlayTextureHandle(1u),
            width: 2e38f, height: 20f, offsetX: 2e38f));

        Assert.Empty(draw.Lines);
        Assert.Empty(draw.Circles);
        Assert.Empty(draw.Polylines);
        Assert.Empty(draw.Texts);
        Assert.Empty(draw.Images);

        // Large ring centered on viewport: every vertex lies outside [0..1000]x[0..500],
        // yet its segments surround and cross the viewport and must still draw.
        Assert.True(draw.DrawWorldRing3D(cam, center, 2000f, 0xFF00FFFFu, segments: 16));
        Assert.Single(draw.Polylines);
        Assert.Equal(16, draw.Polylines[0]);
    }

    [Fact]
    public void OverlayService_LatchesOneShotCommandsUntilRenderedFramesAdvances()
    {
        var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedOverlayState(OverlayState.Empty with
        {
            IsInitialized = true,
            IsVisible = true,
            DisplayWidth = 1920,
            DisplayHeight = 1080,
            RenderedFrames = 10,
        });

        using var overlay = new OverlayService(bridge, (_, _, _) => { }, () => []);

        int tick = 0;
        string search = string.Empty;
        using IDisposable reg = overlay.RegisterRenderer("latch-test", draw =>
        {
            tick++;
            if (tick == 1)
            {
                draw.SetPassthroughHotkeys([0x70, 0x71]); // F1, F2
                draw.SetHotkeyCapture(true);
            }

            if (draw.BeginPopupModal("Confirm", openNow: tick == 1))
            {
                draw.EndPopup();
            }
            else
            {
                draw.EndPopup();
            }

            if (tick == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            _ = draw.InputText("Search", ref search);
        }, drawWhenHidden: true);

        // Tick 1 (RenderedFrames = 10): emits all 4 one-shot commands
        overlay.Tick();
        byte[] frame1 = bridge.LastSubmittedOverlayFrame;
        Assert.True(StreamContainsOpcode(frame1, 0x01)); // SetPassthroughHotkeys
        Assert.True(StreamContainsOpcode(frame1, 0x02)); // SetHotkeyCapture
        Assert.True(StreamContainsOpcode(frame1, 0x08)); // SetKeyboardFocusHere
        Assert.True(StreamContainsPopupOpenNow(frame1, expectedOpenNow: 1));

        // Tick 2 (RenderedFrames STILL 10 — Present hasn't consumed Tick 1 yet!):
        // Reset RenderedFrames back to 10 because SimulatedNativeBridge auto-increments it on submit.
        // Mod did NOT re-call SetKeyboardFocusHere / openNow / SetPassthroughHotkeys / SetHotkeyCapture,
        // but OverlayService latches them so Present still sees them.
        bridge.SetSimulatedOverlayState(OverlayState.Empty with
        {
            IsInitialized = true,
            IsVisible = true,
            DisplayWidth = 1920,
            DisplayHeight = 1080,
            RenderedFrames = 10,
        });
        overlay.Tick();
        byte[] frame2 = bridge.LastSubmittedOverlayFrame;
        Assert.True(StreamContainsOpcode(frame2, 0x01)); // SetPassthroughHotkeys latched
        Assert.True(StreamContainsOpcode(frame2, 0x02)); // SetHotkeyCapture latched
        Assert.True(StreamContainsOpcode(frame2, 0x08)); // SetKeyboardFocusHere latched
        Assert.True(StreamContainsPopupOpenNow(frame2, expectedOpenNow: 1));

        // Advance RenderedFrames -> Present consumed the frame; Tick 3 clears latches!
        bridge.SetSimulatedOverlayState(OverlayState.Empty with
        {
            IsInitialized = true,
            IsVisible = true,
            DisplayWidth = 1920,
            DisplayHeight = 1080,
            RenderedFrames = 11,
        });
        overlay.Tick();
        byte[] frame3 = bridge.LastSubmittedOverlayFrame;
        Assert.False(StreamContainsOpcode(frame3, 0x02)); // SetHotkeyCapture cleared
        Assert.False(StreamContainsOpcode(frame3, 0x08)); // SetKeyboardFocusHere cleared
        Assert.True(StreamContainsPopupOpenNow(frame3, expectedOpenNow: 0));
    }

    [Fact]
    public void OverlayService_RollsBackLatchesOnFault_IsolatesFocusAcrossRenderers_AndClearsOnUnregister()
    {
        var bridge = new SimulatedNativeBridge();
        OverlayState st = OverlayState.Empty with
        {
            IsInitialized = true,
            IsVisible = true,
            DisplayWidth = 1920,
            DisplayHeight = 1080,
            RenderedFrames = 20,
        };
        bridge.SetSimulatedOverlayState(st);

        using var overlay = new OverlayService(bridge, (_, _, _) => { }, () => []);

        // 1. Throwing renderer must not latch hotkey capture, modal openNow, or keyboard focus
        bool shouldThrow = true;
        string s1 = string.Empty;
        using (overlay.RegisterRenderer("faulty", draw =>
        {
            if (shouldThrow)
            {
                draw.SetHotkeyCapture(true);
                _ = draw.BeginPopupModal("FaultModal", openNow: true);
                draw.EndPopup();
                draw.SetKeyboardFocusHere(0);
                _ = draw.InputText("FaultInput", ref s1);
                throw new InvalidOperationException("boom");
            }

            _ = draw.BeginPopupModal("FaultModal", openNow: false);
            draw.EndPopup();
            _ = draw.InputText("FaultInput", ref s1);
        }, drawWhenHidden: true))
        {
            overlay.Tick();
            shouldThrow = false;
            bridge.SetSimulatedOverlayState(st);
            overlay.Tick();
            byte[] afterFault = bridge.LastSubmittedOverlayFrame;
            Assert.False(StreamContainsOpcode(afterFault, 0x02)); // SetHotkeyCapture not latched
            Assert.False(StreamContainsOpcode(afterFault, 0x08)); // SetKeyboardFocusHere not latched
            Assert.True(StreamContainsPopupOpenNow(afterFault, expectedOpenNow: 0));
        }

        // 2. Trailing SetKeyboardFocusHere in Renderer A must not leak into Renderer B
        bridge.SetSimulatedOverlayState(st with { RenderedFrames = 21 });
        int tick2 = 0;
        string sb = string.Empty;
        using (overlay.RegisterRenderer("a-trailing", draw =>
        {
            tick2++;
            if (tick2 == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }
        }, priority: 0, drawWhenHidden: true))
        using (overlay.RegisterRenderer("b-clean", draw =>
        {
            _ = draw.InputText("OtherInput", ref sb);
        }, priority: 1, drawWhenHidden: true))
        {
            overlay.Tick();
            bridge.SetSimulatedOverlayState(st with { RenderedFrames = 21 });
            overlay.Tick();
            byte[] frameB = bridge.LastSubmittedOverlayFrame;
            Assert.False(StreamContainsOpcode(frameB, 0x08));
        }

        // 3. CalcTextSize between SetKeyboardFocusHere and InputText must not hijack the latch
        bridge.SetSimulatedOverlayState(st with { RenderedFrames = 22 });
        int tick3 = 0;
        string sc = string.Empty;
        using (overlay.RegisterRenderer("calc-text", draw =>
        {
            tick3++;
            if (tick3 == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            _ = draw.CalcTextSize("measure-me");
            _ = draw.InputText("TargetInput", ref sc);
        }, drawWhenHidden: true))
        {
            overlay.Tick();
            bridge.SetSimulatedOverlayState(st with { RenderedFrames = 22 });
            overlay.Tick();
            byte[] frameCalc = bridge.LastSubmittedOverlayFrame;
            Assert.True(StreamContainsOpcode(frameCalc, 0x08));
        }

        // 4. Unregistering renderer clears stale latches even when RenderedFrames is unchanged
        bridge.SetSimulatedOverlayState(st with { RenderedFrames = 23 });
        IDisposable tempReg = overlay.RegisterRenderer("unreg-src", draw =>
        {
            draw.SetHotkeyCapture(true);
        }, drawWhenHidden: true);
        overlay.Tick();
        tempReg.Dispose();

        bridge.SetSimulatedOverlayState(st with { RenderedFrames = 23 });
        string sd = string.Empty;
        using (overlay.RegisterRenderer("unreg-next", draw =>
        {
            _ = draw.InputText("Fresh", ref sd);
        }, drawWhenHidden: true))
        {
            overlay.Tick();
            byte[] frameNext = bridge.LastSubmittedOverlayFrame;
            Assert.False(StreamContainsOpcode(frameNext, 0x02));
        }
    }

    [Fact]
    public void OverlayService_DoesNotSubmitControlOnlyFrameWhenNoRendererDraws()
    {
        var bridge = new SimulatedNativeBridge();
        OverlayState visibleState = OverlayState.Empty with
        {
            IsInitialized = true,
            IsVisible = true,
            DisplayWidth = 1920,
            DisplayHeight = 1080,
            RenderedFrames = 40,
        };
        bridge.SetSimulatedOverlayState(visibleState);

        using var overlay = new OverlayService(bridge, (_, _, _) => { }, () => []);

        bool shouldDraw = true;
        bool includePassthrough = false;
        using IDisposable reg = overlay.RegisterRenderer("idle-clear", draw =>
        {
            if (!shouldDraw)
            {
                return;
            }

            draw.SetHotkeyCapture(true);
            if (includePassthrough)
            {
                draw.SetPassthroughHotkeys([0x70]);
            }

            _ = draw.Button("Active");
        }, drawWhenHidden: true);

        // Tick 1: renderer draws with hotkey capture only.
        overlay.Tick();
        Assert.NotEmpty(bridge.LastSubmittedOverlayFrame);
        Assert.True(StreamContainsOpcode(bridge.LastSubmittedOverlayFrame, 0x02));

        // Tick 2 (RenderedFrames unchanged): renderer draws nothing; must clear to empty frame
        // rather than submitting a capture-only frame.
        shouldDraw = false;
        bridge.SetSimulatedOverlayState(visibleState);
        overlay.Tick();
        Assert.Empty(bridge.LastSubmittedOverlayFrame);

        // Tick 3: draw with both hotkey capture and passthrough hotkey, then stop drawing on Tick 4
        // while RenderedFrames is unchanged. Must NOT replay latched capture/passthrough hotkeys;
        // emits only the one-shot empty SetPassthroughHotkeys(count=0) clear frame, then empty on Tick 5.
        shouldDraw = true;
        includePassthrough = true;
        bridge.SetSimulatedOverlayState(visibleState with { RenderedFrames = 41 });
        overlay.Tick();
        Assert.True(StreamContainsOpcode(bridge.LastSubmittedOverlayFrame, 0x01));
        Assert.True(StreamContainsOpcode(bridge.LastSubmittedOverlayFrame, 0x02));

        shouldDraw = false;
        bridge.SetSimulatedOverlayState(visibleState with { RenderedFrames = 41 });
        overlay.Tick();
        byte[] clearFrame = bridge.LastSubmittedOverlayFrame;
        Assert.False(StreamContainsOpcode(clearFrame, 0x02));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(clearFrame.AsSpan(4, 4)));
        Assert.Equal(0x01, clearFrame[8]);
        Assert.Equal(0, clearFrame[12]);

        bridge.SetSimulatedOverlayState(visibleState with { RenderedFrames = 41 });
        overlay.Tick();
        Assert.Empty(bridge.LastSubmittedOverlayFrame);
    }

    [Fact]
    public void OverlayService_KeyboardFocusDoesNotLeakPastEmptyLabelsOrHashIdWidgets()
    {
        var bridge = new SimulatedNativeBridge();
        OverlayState st = OverlayState.Empty with
        {
            IsInitialized = true,
            IsVisible = true,
            DisplayWidth = 1920,
            DisplayHeight = 1080,
            RenderedFrames = 50,
        };
        bridge.SetSimulatedOverlayState(st);

        using var overlay = new OverlayService(bridge, (_, _, _) => { }, () => []);

        // 1. Empty-label widget clears pending keyboard focus instead of leaking it to a later widget.
        int tickEmpty = 0;
        string afterEmpty = string.Empty;
        using (overlay.RegisterRenderer("empty-label-focus", draw =>
        {
            tickEmpty++;
            if (tickEmpty == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            _ = draw.Button(string.Empty);
            _ = draw.InputText("LaterAfterEmpty", ref afterEmpty);
        }, drawWhenHidden: true))
        {
            overlay.Tick();
            bridge.SetSimulatedOverlayState(st);
            overlay.Tick();
            Assert.False(StreamContainsOpcode(bridge.LastSubmittedOverlayFrame, 0x08));
        }

        // 2. BeginTabItem, BeginCollapsingHeader, BeginTreeNode, BeginMenu consume pending focus
        // rather than leaking it onto a subsequent InputText.
        bridge.SetSimulatedOverlayState(st with { RenderedFrames = 51 });
        int tickWidgets = 0;
        string afterWidgets = string.Empty;
        using (overlay.RegisterRenderer("hash-widget-focus", draw =>
        {
            tickWidgets++;
            if (tickWidgets == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            draw.BeginTabBar("Tabs");
            if (draw.BeginTabItem("TabA"))
            {
                draw.EndTabItem();
            }
            else
            {
                draw.EndTabItem();
            }

            draw.EndTabBar();

            if (tickWidgets == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            _ = draw.BeginCollapsingHeader("SectionA");
            draw.EndCollapsingHeader();

            if (tickWidgets == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            _ = draw.BeginTreeNode("NodeA");
            draw.EndTreeNode();

            if (tickWidgets == 1)
            {
                draw.SetKeyboardFocusHere(0);
            }

            draw.BeginMenu("MenuA");
            draw.EndMenu();

            _ = draw.InputText("UnrelatedInput", ref afterWidgets);
        }, drawWhenHidden: true))
        {
            overlay.Tick();
            bridge.SetSimulatedOverlayState(st with { RenderedFrames = 51 });
            overlay.Tick();

            List<byte> ops = ReadOpcodes(bridge.LastSubmittedOverlayFrame);
            // Expect 4 latched SetKeyboardFocusHere commands, each immediately preceding its own widget,
            // and NONE immediately before InputText (0x54).
            int focusCount = 0;
            for (int i = 0; i < ops.Count; i++)
            {
                if (ops[i] == 0x08)
                {
                    focusCount++;
                    Assert.True(i + 1 < ops.Count);
                    Assert.NotEqual((byte)0x54, ops[i + 1]);
                }
            }

            Assert.Equal(4, focusCount);
        }
    }

    private static bool StreamContainsOpcode(ReadOnlySpan<byte> stream, byte targetOp)
    {
        if (stream.Length < 8) return false;
        // Scan command stream headers where op matches; since we only check presence in a small
        // controlled frame with known opcodes, parse exact command lengths or scan known patterns.
        // We parse the exact header sequence for the commands emitted in this test.
        return ScanStream(stream, targetOp, out _);
    }

    private static bool StreamContainsPopupOpenNow(ReadOnlySpan<byte> stream, byte expectedOpenNow)
    {
        if (!ScanStream(stream, 0x24, out byte openNow))
        {
            return false;
        }

        return openNow == expectedOpenNow;
    }

    private static List<byte> ReadOpcodes(ReadOnlySpan<byte> stream)
    {
        var ops = new List<byte>();
        if (stream.Length < 8) return ops;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(stream.Slice(4, 4));
        int pos = 8;
        for (uint i = 0; i < count && pos + 4 <= stream.Length; i++)
        {
            byte op = stream[pos];
            pos += 4;
            ops.Add(op);
            pos = AdvancePayload(stream, op, pos, out _);
            if (pos < 0)
            {
                break;
            }
        }

        return ops;
    }

    private static bool ScanStream(ReadOnlySpan<byte> stream, byte targetOp, out byte popupOpenNow)
    {
        popupOpenNow = 0;
        if (stream.Length < 8) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(stream.Slice(4, 4));
        int pos = 8;
        bool found = false;
        for (uint i = 0; i < count && pos + 4 <= stream.Length; i++)
        {
            byte op = stream[pos];
            pos += 4; // op + 3 pad bytes (WriteHdr)
            if (op == targetOp)
            {
                found = true;
            }

            pos = AdvancePayload(stream, op, pos, out byte parsedOpenNow);
            if (op == 0x24)
            {
                popupOpenNow = parsedOpenNow;
            }

            if (pos < 0)
            {
                return found;
            }
        }

        return found;
    }

    private static int AdvancePayload(ReadOnlySpan<byte> stream, byte op, int pos, out byte popupOpenNow)
    {
        popupOpenNow = 0;
        switch (op)
        {
            case 0x01: // SetPassthroughHotkeys: u8 count + u16[count]
            {
                int n = stream[pos++];
                return pos + n * 2;
            }
            case 0x02: // SetHotkeyCapture: u8
                return pos + 1;
            case 0x08: // SetKeyboardFocusHere: i32
                return pos + 4;
            case 0x14: // BeginTabBar: u32 skip + u32 flags + str id
                return SkipStr(stream, pos + 8);
            case 0x15: // EndTabBar
            case 0x17: // EndTabItem
            case 0x21: // EndCollapsingHeader
            case 0x25: // EndPopup
            case 0x38: // PopId
            case 0x8A: // EndMenu
            case 0x8D: // EndTreeNode
                return pos;
            case 0x16: // BeginTabItem: u32 skip + u32 hid + u32 flags + str label
                return SkipStr(stream, pos + 12);
            case 0x20: // BeginCollapsingHeader: u32 skip + u32 hid + u32 flags + i8 forceOpen + str label
            case 0x8C: // BeginTreeNode: u32 skip + u32 hid + u32 flags + i8 forceOpen + str label
                return SkipStr(stream, pos + 13);
            case 0x24: // BeginPopupModal: u32 skip + u32 hid + u32 flags + u8 openNow + str
                pos += 12;
                popupOpenNow = stream[pos++];
                return SkipStr(stream, pos);
            case 0x2F: // BeginMenu: u32 skip + u8 enabled + str label
                return SkipStr(stream, pos + 5);
            case 0x37: // PushId: u32 hash
                return pos + 4;
            case 0x50: // Button: u32 id + f32 w + f32 h + str label
                return SkipStr(stream, pos + 12);
            case 0x54: // InputText: u32 id + u32 flags + u16 maxLen + u8 force + str label + str hint + str value
                pos += 11;
                pos = SkipStr(stream, pos);
                pos = SkipStr(stream, pos);
                return SkipStr(stream, pos);
            case 0xAD: // QueryTextSize: u32 qid + f32 wrapWidth + str text
                return SkipStr(stream, pos + 8);
            default:
                return -1;
        }
    }

    private static int SkipStr(ReadOnlySpan<byte> stream, int pos)
    {
        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(stream.Slice(pos, 2));
        return pos + 2 + len;
    }
}
