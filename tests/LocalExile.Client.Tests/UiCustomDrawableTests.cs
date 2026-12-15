using System.Buffers.Binary;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class UiCustomDrawableTests
{
    [Fact]
    public void OverlayDrawContext_MapsLocalVirtualUnitsToSwapchainPixels_AndPassesAbgrColors()
    {
        var target = new FakeUiDrawTarget();
        CameraState camera = CreateCamera(1280f, 720f);
        var context = new UiOverlayDrawContext(target, camera, 1920u, 1080u, new UiRect(100f, 200f, 400f, 300f));

        Assert.True(context.IsActive);
        Assert.Equal(400f, context.Width);
        Assert.Equal(300f, context.Height);
        Assert.Equal(0.45f, context.UiScale, 4);

        const float swapchainScale = 0.675f; // (720 / 1600) * (1920 / 1280)

        context.DrawRect(10f, 20f, 110f, 120f, OverlayColors.Gold, filled: true, thickness: 2f, rounding: 4f);
        RectCall rect = Assert.Single(target.Rects);
        Assert.Equal((100f + 10f) * swapchainScale, rect.X0, 3);
        Assert.Equal((200f + 20f) * swapchainScale, rect.Y0, 3);
        Assert.Equal((100f + 110f) * swapchainScale, rect.X1, 3);
        Assert.Equal((200f + 120f) * swapchainScale, rect.Y1, 3);
        Assert.Equal(OverlayColors.Gold, rect.Abgr);
        Assert.True(rect.Filled);
        Assert.Equal(2f * swapchainScale, rect.Thickness, 4);
        Assert.Equal(4f * swapchainScale, rect.Rounding, 4);

        context.DrawLine(0f, 0f, 100f, 50f, OverlayColors.Ok, 2f);
        LineCall line = Assert.Single(target.Lines);
        Assert.Equal(100f * swapchainScale, line.X0, 3);
        Assert.Equal(200f * swapchainScale, line.Y0, 3);
        Assert.Equal(200f * swapchainScale, line.X1, 3);
        Assert.Equal(250f * swapchainScale, line.Y1, 3);
        Assert.Equal(OverlayColors.Ok, line.Abgr);
        Assert.Equal(2f * swapchainScale, line.Thickness, 4);

        context.DrawCircle(50f, 60f, 12f, OverlayColors.Warn, filled: false, thickness: 1.5f, segments: 24);
        CircleCall circle = Assert.Single(target.Circles);
        Assert.Equal(150f * swapchainScale, circle.Cx, 3);
        Assert.Equal(260f * swapchainScale, circle.Cy, 3);
        Assert.Equal(12f * swapchainScale, circle.Radius, 4);
        Assert.Equal(OverlayColors.Warn, circle.Abgr);
        Assert.False(circle.Filled);
        Assert.Equal(1.5f * swapchainScale, circle.Thickness, 4);
        Assert.Equal(24, circle.Segments);

        context.DrawTriangle(0f, 0f, 10f, 0f, 5f, 10f, OverlayColors.Accent, filled: false, thickness: 2f);
        TriangleCall triangle = Assert.Single(target.Triangles);
        Assert.Equal(100f * swapchainScale, triangle.X0, 3);
        Assert.Equal(200f * swapchainScale, triangle.Y0, 3);
        Assert.Equal(110f * swapchainScale, triangle.X1, 3);
        Assert.Equal(105f * swapchainScale, triangle.X2, 3);
        Assert.Equal(210f * swapchainScale, triangle.Y2, 3);
        Assert.Equal(OverlayColors.Accent, triangle.Abgr);
        Assert.False(triangle.Filled);
        Assert.Equal(2f * swapchainScale, triangle.Thickness, 4);

        context.DrawPolyline([0f, 10f, 20f], [0f, 5f, 0f], OverlayColors.Bad, thickness: 1.5f, closed: true);
        PolylineCall polyline = Assert.Single(target.Polylines);
        Assert.Equal([0f, 10f * swapchainScale, 20f * swapchainScale], polyline.Xs.Select(v => v - (100f * swapchainScale)).ToArray(), new FloatArrayComparer(3));
        Assert.Equal([0f, 205f * swapchainScale - 200f * swapchainScale, 0f], polyline.Ys.Select(v => v - (200f * swapchainScale)).ToArray(), new FloatArrayComparer(3));
        Assert.Equal(OverlayColors.Bad, polyline.Abgr);
        Assert.True(polyline.Closed);
        Assert.Equal(1.5f * swapchainScale, polyline.Thickness, 4);

        context.DrawConvexPolyFilled([0f, 10f, 10f, 0f], [0f, 0f, 10f, 10f], OverlayColors.ChipBg);
        FilledPolygonCall polygon = Assert.Single(target.FilledPolygons);
        Assert.Equal(4, polygon.Xs.Length);
        Assert.Equal((100f + 10f) * swapchainScale, polygon.Xs[1], 3);
        Assert.Equal((200f + 10f) * swapchainScale, polygon.Ys[2], 3);
        Assert.Equal(OverlayColors.ChipBg, polygon.Abgr);

        context.DrawBezierCubic(0f, 0f, 10f, 20f, 30f, 20f, 40f, 0f, OverlayColors.Accent, 2f, 16);
        BezierCall bezier = Assert.Single(target.Beziers);
        Assert.Equal(100f * swapchainScale, bezier.X0, 3);
        Assert.Equal(220f * swapchainScale, bezier.Y1, 3);
        Assert.Equal(140f * swapchainScale, bezier.X3, 3);
        Assert.Equal(OverlayColors.Accent, bezier.Abgr);
        Assert.Equal(2f * swapchainScale, bezier.Thickness, 4);
        Assert.Equal(16, bezier.NumSegments);

        context.DrawText(12f, 14f, OverlayColors.Text, "Boss", fontSizeVirtual: 33f);
        TextCall text = Assert.Single(target.Texts);
        Assert.Equal((100f + 12f) * swapchainScale, text.X, 3);
        Assert.Equal((200f + 14f) * swapchainScale, text.Y, 3);
        Assert.Equal(OverlayColors.Text, text.Abgr);
        Assert.Equal("Boss", text.Text);
        Assert.Equal(33f * swapchainScale / 13f, text.FontScale, 4);

        context.DrawText(0f, 0f, OverlayColors.Text, "Large", fontSizeVirtual: 66f);
        Assert.Equal(66f * swapchainScale / 13f, target.Texts[1].FontScale, 4);

        context.DrawImage(new OverlayTextureHandle(7), 20f, 20f, 52f, 52f, OverlayColors.Gold, 0.1f, 0.2f, 0.9f, 0.8f);
        ImageCall image = Assert.Single(target.Images);
        Assert.Equal(new OverlayTextureHandle(7), image.Texture);
        Assert.Equal((100f + 20f) * swapchainScale, image.X0, 3);
        Assert.Equal((200f + 20f) * swapchainScale, image.Y0, 3);
        Assert.Equal((100f + 52f) * swapchainScale, image.X1, 3);
        Assert.Equal((200f + 52f) * swapchainScale, image.Y1, 3);
        Assert.Equal(OverlayColors.Gold, image.TintAbgr);
        Assert.Equal(0.1f, image.Uv0X);
        Assert.Equal(0.2f, image.Uv0Y);
        Assert.Equal(0.9f, image.Uv1X);
        Assert.Equal(0.8f, image.Uv1Y);

        // Invalid handles and non-finite coordinates are ignored gracefully.
        context.DrawImage(default, 0f, 0f, 10f, 10f);
        context.DrawLine(float.NaN, 0f, 10f, 10f, OverlayColors.Text);
        Assert.Single(target.Images);
        Assert.Single(target.Lines);
    }

    [Fact]
    public void OverlayDrawContext_ZeroDisplayNoOps_AndInvalidCameraFallsBackToVirtualUiScale()
    {
        var target = new FakeUiDrawTarget();
        var inactive = new UiOverlayDrawContext(target, CreateCamera(1280f, 720f), 0u, 0u, new UiRect(0f, 0f, 100f, 100f));
        Assert.False(inactive.IsActive);
        inactive.DrawRect(0f, 0f, 10f, 10f, OverlayColors.Text, filled: true);
        inactive.DrawLine(0f, 0f, 10f, 10f, OverlayColors.Text);
        inactive.DrawCircle(5f, 5f, 2f, OverlayColors.Text);
        inactive.DrawText(0f, 0f, OverlayColors.Text, "hidden");
        Assert.Empty(target.Rects);
        Assert.Empty(target.Lines);
        Assert.Empty(target.Circles);
        Assert.Empty(target.Texts);

        var fallback = new UiOverlayDrawContext(target, CameraState.Invalid, 1280u, 720u, new UiRect(10f, 20f, 100f, 50f));
        Assert.True(fallback.IsActive);
        Assert.Equal(0.45f, fallback.UiScale, 4);
        fallback.DrawRect(0f, 0f, 100f, 50f, OverlayColors.Text, filled: true, thickness: 2f);
        RectCall rect = Assert.Single(target.Rects);
        Assert.Equal(10f * 0.45f, rect.X0, 3);
        Assert.Equal(20f * 0.45f, rect.Y0, 3);
        Assert.Equal(110f * 0.45f, rect.X1, 3);
        Assert.Equal(70f * 0.45f, rect.Y1, 3);
        Assert.Equal(2f * 0.45f, rect.Thickness, 4);
    }

    [Fact]
    public void NativeDrawableControl_RendersThroughHostOverlayRenderer_WithMappedPrimitivesAndColors()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        bridge.SimulatedCameraState = CreateCamera(1280f, 720f);
        bridge.SetSimulatedOverlayState(bridge.OverlayGetState() with { DisplayWidth = 1920u, DisplayHeight = 1080u });

        RecordingDrawableControl? instance = null;
        using IDisposable registration = runtime.Ui.RegisterControl("GaugeDrawable", () => instance = new RecordingDrawableControl());
        nint handle = bridge.SimulateNativeCustomControlCreated("GaugeDrawable", "gauge_1");
        Assert.NotEqual(nint.Zero, handle);
        bridge.SetNativeUiPosition(handle, 100f, 200f);
        bridge.SetNativeUiSize(handle, 400f, 300f);

        Assert.NotNull(instance);
        instance!.OnDrawAction = context =>
        {
            context.DrawRect(0f, 0f, 400f, 300f, OverlayColors.Gold, filled: true);
            context.DrawText(10f, 20f, OverlayColors.Text, "75", 33f);
        };

        runtime.TickFrame();

        Assert.Equal(1, instance.DrawCount);
        Assert.Equal(400f, instance.LastWidth);
        Assert.Equal(300f, instance.LastHeight);
        Assert.Equal(0.45f, instance.LastUiScale, 4);

        byte[] frame = bridge.LastSubmittedOverlayFrame;
        Assert.NotEmpty(frame);
        Assert.Equal(OverlayService.CmdMagic, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4)));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4)));
        Assert.Equal(0x37, frame[8]); // PushId
        Assert.Equal(0x69, frame[16]); // BeginScreenDraw
        Assert.Equal((byte)OverlayDrawLayer.Foreground, frame[24]);
        Assert.Equal(0x6B, frame[25]); // DrawRectEx
        const float scale = 0.675f;
        Assert.Equal(100f * scale, ReadF32(frame, 29), 3);
        Assert.Equal(200f * scale, ReadF32(frame, 33), 3);
        Assert.Equal(500f * scale, ReadF32(frame, 37), 3);
        Assert.Equal(500f * scale, ReadF32(frame, 41), 3);
        Assert.Equal(OverlayColors.Gold, ReadU32(frame, 45));
        Assert.Equal(1, frame[49]);
        Assert.Equal(1f * scale, ReadF32(frame, 50), 4);
        Assert.Equal(0f, ReadF32(frame, 54), 4);
        Assert.Equal(0x88, frame[58]); // DrawTextScaled
        Assert.Equal(110f * scale, ReadF32(frame, 62), 3);
        Assert.Equal(220f * scale, ReadF32(frame, 66), 3);
        Assert.Equal(OverlayColors.Text, ReadU32(frame, 70));
        Assert.Equal(33f * scale / 13f, ReadF32(frame, 74), 4);
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(78, 2)));
        Assert.Equal((byte)'7', frame[80]);
        Assert.Equal((byte)'5', frame[81]);
        Assert.Equal(0x6A, frame[82]); // EndScreenDraw
        Assert.Equal(0x38, frame[86]); // PopId
        Assert.Equal(90, frame.Length);

        // Native visibility hides the drawable and clears the previous frame.
        bridge.SetNativeUiVisible(handle, false);
        runtime.TickFrame();
        Assert.Equal(1, instance.DrawCount);
        Assert.Empty(bridge.LastSubmittedOverlayFrame);

        // Zero rect also skips OnDraw.
        bridge.SetNativeUiVisible(handle, true);
        bridge.SetNativeUiSize(handle, 0f, 0f);
        runtime.TickFrame();
        Assert.Equal(1, instance.DrawCount);

        // Restoring size resumes drawing; destroying removes the live instance.
        bridge.SetNativeUiSize(handle, 400f, 300f);
        runtime.TickFrame();
        Assert.Equal(2, instance.DrawCount);

        Assert.True(bridge.SimulateNativeCustomControlDestroyed(handle));
        Assert.True(instance.Destroyed);
        runtime.TickFrame();
        Assert.Equal(2, instance.DrawCount);
    }

    [Fact]
    public void ManagedParserDrawableControl_GenericRegistration_DrawsOnlyWhileVisibleOpenAndNonZero()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        bridge.SimulatedCameraState = CreateCamera(1280f, 720f);
        bridge.SetSimulatedOverlayState(bridge.OverlayGetState() with { DisplayWidth = 1280u, DisplayHeight = 720u });

        GenericDrawableControl.Reset();
        using IDisposable registration = runtime.Ui.RegisterControl<GenericDrawableControl>("PipeGauge");
        bridge.AddStockTextFile("Metadata/UI/Mods/Test/Pipe.ui", """
            begin Frame
                id = pipe_win;
                begin PipeGauge
                    id = pipe_gauge;
                    value = 0.5;
                end
            end
            """);

        IUiWindow window = runtime.Ui.Load("Metadata/UI/Mods/Test/Pipe.ui");
        GenericDrawableControl? instance = GenericDrawableControl.LastInstance;
        Assert.NotNull(instance);
        IUiControl gauge = window.Require<IUiControl>("pipe_gauge");
        gauge.SetPosition(80f, 120f);
        gauge.SetSize(200f, 100f);

        runtime.TickFrame();

        Assert.Equal(1, instance!.DrawCount);
        Assert.Equal(200f, instance.LastWidth);
        Assert.Equal(100f, instance.LastHeight);
        Assert.Equal(0.45f, instance.LastUiScale, 4);
        Assert.Equal("0.5", instance.LastValue);

        byte[] frame = bridge.LastSubmittedOverlayFrame;
        Assert.NotEmpty(frame);
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4)));
        Assert.Equal(0x69, frame[16]);
        Assert.Equal((byte)OverlayDrawLayer.Foreground, frame[24]);
        Assert.Equal(0x6B, frame[25]);
        Assert.Equal(80f * 0.45f, ReadF32(frame, 29), 3);
        Assert.Equal(120f * 0.45f, ReadF32(frame, 33), 3);
        Assert.Equal(280f * 0.45f, ReadF32(frame, 37), 3);
        Assert.Equal(220f * 0.45f, ReadF32(frame, 41), 3);
        Assert.Equal(OverlayColors.Accent, ReadU32(frame, 45));
        Assert.Equal(0, frame[49]);
        Assert.Equal(1f * 0.45f, ReadF32(frame, 50), 4);
        Assert.Equal(0f, ReadF32(frame, 54), 4);
        Assert.Equal(0x6A, frame[58]);
        Assert.Equal(0x38, frame[62]);
        Assert.Equal(66, frame.Length);

        gauge.Visible = false;
        runtime.TickFrame();
        Assert.Equal(1, instance.DrawCount);
        Assert.Empty(bridge.LastSubmittedOverlayFrame);

        gauge.Visible = true;
        gauge.SetSize(0f, 0f);
        runtime.TickFrame();
        Assert.Equal(1, instance.DrawCount);

        gauge.SetSize(200f, 100f);
        runtime.TickFrame();
        Assert.Equal(2, instance.DrawCount);

        window.Close();
        Assert.True(instance.Destroyed);
        runtime.TickFrame();
        Assert.Equal(2, instance.DrawCount);
        Assert.Empty(bridge.LastSubmittedOverlayFrame);
    }

    [Fact]
    public void Renderer_NoDrawablesSubmitsNoFrame_OverlayUnavailableSkipsOnDraw_AndFaultingControlIsIsolated()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        bridge.SimulatedCameraState = CreateCamera(1280f, 720f);

        // No drawables registered: the host renderer must not submit an empty/extra frame.
        runtime.TickFrame();
        Assert.Empty(bridge.LastSubmittedOverlayFrame);

        RecordingDrawableControl bad = new();
        RecordingDrawableControl good = new();
        using IDisposable badReg = runtime.Ui.RegisterControl("BadGauge", () => bad);
        using IDisposable goodReg = runtime.Ui.RegisterControl("GoodGauge", () => good);
        nint badHandle = bridge.SimulateNativeCustomControlCreated("BadGauge", "bad_gauge");
        nint goodHandle = bridge.SimulateNativeCustomControlCreated("GoodGauge", "good_gauge");
        bridge.SetNativeUiPosition(badHandle, 0f, 0f);
        bridge.SetNativeUiSize(badHandle, 100f, 100f);
        bridge.SetNativeUiPosition(goodHandle, 10f, 10f);
        bridge.SetNativeUiSize(goodHandle, 50f, 50f);

        bad.OnDrawAction = _ => throw new InvalidOperationException("boom");
        good.OnDrawAction = context => context.DrawRect(0f, 0f, 50f, 50f, OverlayColors.Ok, filled: true);

        runtime.TickFrame();

        Assert.Equal(1, bad.DrawCount);
        Assert.Equal(1, good.DrawCount);
        byte[] frame = bridge.LastSubmittedOverlayFrame;
        Assert.NotEmpty(frame);
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4)));
        Assert.Equal(0x6B, frame[25]);
        Assert.Equal(10f * 0.5625f, ReadF32(frame, 29), 3);
        Assert.Equal(10f * 0.5625f, ReadF32(frame, 33), 3);
        Assert.Equal(OverlayColors.Ok, ReadU32(frame, 45));

        // Overlay unavailable (IsInitialized=false): renderer is a no-op and OnDraw is skipped.
        bridge.SetSimulatedOverlayState(bridge.OverlayGetState() with { IsInitialized = false });
        runtime.TickFrame();
        Assert.Equal(1, bad.DrawCount);
        Assert.Equal(1, good.DrawCount);
        Assert.Empty(bridge.LastSubmittedOverlayFrame);
    }

    [Fact]
    public void ModRegistryProxy_PreservesCustomUiDrawableInterface_ForOnDraw()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        bridge.SimulatedCameraState = CreateCamera(1280f, 720f);
        bridge.SetSimulatedOverlayState(bridge.OverlayGetState() with { DisplayWidth = 1280u, DisplayHeight = 720u });

        var mod = new DrawableRegistrationMod();
        runtime.Loader.LoadInProcessMod(new ClientModManifest("draw-proxy", "Draw Proxy", "1.0.0"), mod);
        Assert.Null(mod.Instance);

        nint handle = bridge.SimulateNativeCustomControlCreated("ProxyGauge", "proxy_gauge");
        Assert.NotEqual(nint.Zero, handle);
        bridge.SetNativeUiPosition(handle, 40f, 60f);
        bridge.SetNativeUiSize(handle, 100f, 80f);
        Assert.NotNull(mod.Instance);

        runtime.TickFrame();

        Assert.Equal(1, mod.Instance!.DrawCount);
        Assert.Equal(100f, mod.Instance.LastWidth);
        Assert.Equal(80f, mod.Instance.LastHeight);
        Assert.Equal(0.45f, mod.Instance.LastUiScale, 4);
        Assert.NotEmpty(bridge.LastSubmittedOverlayFrame);
    }

    private static float ReadF32(byte[] data, int offset) => BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset, 4));

    private static uint ReadU32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    private static CameraState CreateCamera(float viewportW, float viewportH) => new(
        IsValid: true,
        Position: default,
        Target: default,
        Zoom: 1f,
        ZoomOverride: -1f,
        ZoomTarget: 1f,
        Fov: MathF.PI / 4f,
        ViewportWidth: viewportW,
        ViewportHeight: viewportH,
        ViewProjectionMatrix:
        [
            1f, 0f, 0f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, 0f, 0f, 1f,
        ]);

    private sealed class RecordingDrawableControl : ICustomUiDrawable
    {
        public string ControlTypeName => "RecordingDrawable";
        public int DrawCount { get; private set; }
        public int FrameCount { get; private set; }
        public int InitializeCount { get; private set; }
        public bool Destroyed { get; private set; }
        public float LastWidth { get; private set; }
        public float LastHeight { get; private set; }
        public float LastUiScale { get; private set; }
        public Action<IUiDrawContext>? OnDrawAction { get; set; }

        public void OnInitialize(IUiControl hostControl) => InitializeCount++;
        public void OnPropertyChanged(string propertyName, string value) { }
        public void OnFrame(float deltaSeconds) => FrameCount++;
        public void OnDraw(IUiDrawContext context)
        {
            DrawCount++;
            LastWidth = context.Width;
            LastHeight = context.Height;
            LastUiScale = context.UiScale;
            OnDrawAction?.Invoke(context);
        }

        public void OnDestroy() => Destroyed = true;
    }

    private sealed class GenericDrawableControl : ICustomUiDrawable
    {
        private static GenericDrawableControl? s_lastInstance;

        public GenericDrawableControl()
        {
            s_lastInstance = this;
        }

        public static GenericDrawableControl? LastInstance => s_lastInstance;

        public static void Reset() => s_lastInstance = null;

        public string ControlTypeName => "PipeGauge";
        public int DrawCount { get; private set; }
        public float LastWidth { get; private set; }
        public float LastHeight { get; private set; }
        public float LastUiScale { get; private set; }
        public string? LastValue { get; private set; }
        public bool Destroyed { get; private set; }

        public void OnInitialize(IUiControl hostControl) { }
        public void OnPropertyChanged(string propertyName, string value)
        {
            if (propertyName == "value")
            {
                LastValue = value;
            }
        }

        public void OnFrame(float deltaSeconds) { }

        public void OnDraw(IUiDrawContext context)
        {
            DrawCount++;
            LastWidth = context.Width;
            LastHeight = context.Height;
            LastUiScale = context.UiScale;
            context.DrawRect(0f, 0f, context.Width, context.Height, OverlayColors.Accent, filled: false, thickness: 1f);
        }

        public void OnDestroy() => Destroyed = true;
    }

    private sealed class ProxyDrawable : ICustomUiDrawable
    {
        public string ControlTypeName => "ProxyGauge";
        public int DrawCount { get; private set; }
        public float LastWidth { get; private set; }
        public float LastHeight { get; private set; }
        public float LastUiScale { get; private set; }

        public void OnInitialize(IUiControl hostControl) { }
        public void OnPropertyChanged(string propertyName, string value) { }
        public void OnFrame(float deltaSeconds) { }
        public void OnDraw(IUiDrawContext context)
        {
            DrawCount++;
            LastWidth = context.Width;
            LastHeight = context.Height;
            LastUiScale = context.UiScale;
            context.DrawRect(0f, 0f, context.Width, context.Height, OverlayColors.Gold, filled: true);
        }

        public void OnDestroy() { }
    }

    private sealed class DrawableRegistrationMod : IClientMod
    {
        public ProxyDrawable? Instance { get; private set; }

        public void Load(IClientContext context)
        {
            context.Game.UiControls.Register("ProxyGauge", () =>
            {
                Instance = new ProxyDrawable();
                return Instance;
            });
        }
    }

    private sealed class FloatArrayComparer(int precision) : IEqualityComparer<float[]>
    {
        public bool Equals(float[]? x, float[]? y)
        {
            if (x is null || y is null || x.Length != y.Length)
            {
                return false;
            }

            for (int i = 0; i < x.Length; i++)
            {
                if (MathF.Abs(x[i] - y[i]) > MathF.Pow(10f, -precision))
                {
                    return false;
                }
            }

            return true;
        }

        public int GetHashCode(float[] obj) => 0;
    }

    private sealed class FakeUiDrawTarget : IUiDrawTarget
    {
        public List<LineCall> Lines { get; } = [];
        public List<RectCall> Rects { get; } = [];
        public List<CircleCall> Circles { get; } = [];
        public List<TriangleCall> Triangles { get; } = [];
        public List<PolylineCall> Polylines { get; } = [];
        public List<FilledPolygonCall> FilledPolygons { get; } = [];
        public List<BezierCall> Beziers { get; } = [];
        public List<TextCall> Texts { get; } = [];
        public List<ImageCall> Images { get; } = [];

        public void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness) =>
            Lines.Add(new LineCall(x0, y0, x1, y1, abgr, thickness));

        public void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled, float thickness, float rounding) =>
            Rects.Add(new RectCall(x0, y0, x1, y1, abgr, filled, thickness, rounding));

        public void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled, float thickness, int segments) =>
            Circles.Add(new CircleCall(cx, cy, radius, abgr, filled, thickness, segments));

        public void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled, float thickness) =>
            Triangles.Add(new TriangleCall(x0, y0, x1, y1, x2, y2, abgr, filled, thickness));

        public void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness, bool closed) =>
            Polylines.Add(new PolylineCall(xs.ToArray(), ys.ToArray(), abgr, thickness, closed));

        public void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr) =>
            FilledPolygons.Add(new FilledPolygonCall(xs.ToArray(), ys.ToArray(), abgr));

        public void DrawBezierCubic(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3, uint abgr, float thickness, int numSegments) =>
            Beziers.Add(new BezierCall(x0, y0, x1, y1, x2, y2, x3, y3, abgr, thickness, numSegments));

        public void DrawText(float x, float y, uint abgr, string text, float fontScale) =>
            Texts.Add(new TextCall(x, y, abgr, text, fontScale));

        public void DrawImage(OverlayTextureHandle texture, float x0, float y0, float x1, float y1, uint tintAbgr, float uv0X, float uv0Y, float uv1X, float uv1Y) =>
            Images.Add(new ImageCall(texture, x0, y0, x1, y1, tintAbgr, uv0X, uv0Y, uv1X, uv1Y));
    }

    private sealed record LineCall(float X0, float Y0, float X1, float Y1, uint Abgr, float Thickness);
    private sealed record RectCall(float X0, float Y0, float X1, float Y1, uint Abgr, bool Filled, float Thickness, float Rounding);
    private sealed record CircleCall(float Cx, float Cy, float Radius, uint Abgr, bool Filled, float Thickness, int Segments);
    private sealed record TriangleCall(float X0, float Y0, float X1, float Y1, float X2, float Y2, uint Abgr, bool Filled, float Thickness);
    private sealed record PolylineCall(float[] Xs, float[] Ys, uint Abgr, float Thickness, bool Closed);
    private sealed record FilledPolygonCall(float[] Xs, float[] Ys, uint Abgr);
    private sealed record BezierCall(float X0, float Y0, float X1, float Y1, float X2, float Y2, float X3, float Y3, uint Abgr, float Thickness, int NumSegments);
    private sealed record TextCall(float X, float Y, uint Abgr, string Text, float FontScale);
    private sealed record ImageCall(OverlayTextureHandle Texture, float X0, float Y0, float X1, float Y1, uint TintAbgr, float Uv0X, float Uv0Y, float Uv1X, float Uv1Y);
}
