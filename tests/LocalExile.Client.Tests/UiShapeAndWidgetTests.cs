using System.Buffers.Binary;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class UiShapeAndWidgetTests
{
    private const string GeneratedPrefix = "Art/2DArt/UIImages/Mods/LECE/Generated/";

    private sealed record ParsedShapeTexture(
        byte[] Dds,
        byte[] Header,
        int Width,
        int Height,
        int MipCount,
        uint DxgiFormat,
        uint PoeHeaderFormat,
        int EmbeddedWidth,
        int EmbeddedHeight,
        int EmbeddedMipCount)
    {
        public (byte R, byte G, byte B, byte A) Pixel(int x, int y)
        {
            int offset = 148 + (((y * Width) + x) * 4);
            return (Dds[offset], Dds[offset + 1], Dds[offset + 2], Dds[offset + 3]);
        }
    }

    private static uint ReadU32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    private static ParsedShapeTexture ReadShapeTexture(ClientHostRuntime host, string path)
    {
        Assert.StartsWith(GeneratedPrefix, path, StringComparison.Ordinal);
        Assert.EndsWith(".dds", path, StringComparison.OrdinalIgnoreCase);
        Assert.True(host.FileOverlayService.Exists(path));
        Assert.True(host.FileOverlayService.Exists(path + ".header"));
        byte[] dds = host.FileOverlayService.ReadAllBytes(path)!;
        byte[] header = host.FileOverlayService.ReadAllBytes(path + ".header")!;
        Assert.NotNull(dds);
        Assert.NotNull(header);

        // DX10 DDS header (148 bytes) matching DdsTextureConverter.BuildDx10Dds output layout.
        Assert.True(dds.Length >= 148);
        Assert.Equal(0x20534444u, ReadU32(dds, 0));
        Assert.Equal(124u, ReadU32(dds, 4));
        Assert.Equal(0x00021007u, ReadU32(dds, 8));
        int height = (int)ReadU32(dds, 12);
        int width = (int)ReadU32(dds, 16);
        Assert.Equal(0u, ReadU32(dds, 20));
        Assert.Equal(1u, ReadU32(dds, 24));
        int mips = (int)ReadU32(dds, 28);
        Assert.Equal(32u, ReadU32(dds, 76));
        Assert.Equal(0x4u, ReadU32(dds, 80));
        Assert.Equal(0x30315844u, ReadU32(dds, 84));
        Assert.Equal(mips > 1 ? 0x00401008u : 0x00001000u, ReadU32(dds, 108));
        uint dxgi = ReadU32(dds, 128);
        Assert.Equal(28u, dxgi);
        Assert.Equal(3u, ReadU32(dds, 132));
        Assert.Equal(0u, ReadU32(dds, 136));
        Assert.Equal(1u, ReadU32(dds, 140));
        Assert.Equal(0u, ReadU32(dds, 144));

        int expectedPayload = 0;
        for (int i = 0; i < mips; i++)
        {
            expectedPayload += Math.Max(1, width >> i) * Math.Max(1, height >> i) * 4;
        }

        Assert.Equal(148 + expectedPayload, dds.Length);

        // 28-byte PoE prefix plus embedded legacy RGBA8 tail DDS.
        Assert.True(header.Length >= 28 + 128);
        Assert.Equal(3u, ReadU32(header, 0));
        Assert.Equal((uint)width, ReadU32(header, 4));
        Assert.Equal((uint)height, ReadU32(header, 8));
        Assert.Equal((uint)mips, ReadU32(header, 12));
        uint poeFormat = ReadU32(header, 16);
        Assert.Equal(21u, poeFormat);
        int embeddedLength = (int)ReadU32(header, 20);
        int fullLength = (int)ReadU32(header, 24);
        Assert.Equal(dds.Length, fullLength);
        Assert.Equal(28 + embeddedLength, header.Length);

        byte[] embedded = header[28..];
        Assert.Equal(0x20534444u, ReadU32(embedded, 0));
        Assert.Equal(124u, ReadU32(embedded, 4));
        Assert.Equal(0x0002100Fu, ReadU32(embedded, 8));
        int embeddedHeight = (int)ReadU32(embedded, 12);
        int embeddedWidth = (int)ReadU32(embedded, 16);
        Assert.Equal((uint)(embeddedWidth * 4), ReadU32(embedded, 20));
        Assert.Equal(1u, ReadU32(embedded, 24));
        int embeddedMips = (int)ReadU32(embedded, 28);
        Assert.Equal(32u, ReadU32(embedded, 76));
        Assert.Equal(0x41u, ReadU32(embedded, 80));
        Assert.Equal(32u, ReadU32(embedded, 88));
        Assert.Equal(0x000000FFu, ReadU32(embedded, 92));
        Assert.Equal(0x0000FF00u, ReadU32(embedded, 96));
        Assert.Equal(0x00FF0000u, ReadU32(embedded, 100));
        Assert.Equal(0xFF000000u, ReadU32(embedded, 104));
        Assert.Equal(embeddedMips > 1 ? 0x00401008u : 0x00001000u, ReadU32(embedded, 108));

        int expectedEmbeddedPayload = 0;
        for (int i = 0; i < embeddedMips; i++)
        {
            expectedEmbeddedPayload += Math.Max(1, embeddedWidth >> i) * Math.Max(1, embeddedHeight >> i) * 4;
        }

        Assert.Equal(128 + expectedEmbeddedPayload, embedded.Length);
        Assert.True(Math.Max(embeddedWidth, embeddedHeight) <= 20);
        Assert.True(embeddedMips <= mips);
        int startMip = mips - embeddedMips;
        Assert.Equal(Math.Max(1, width >> startMip), embeddedWidth);
        Assert.Equal(Math.Max(1, height >> startMip), embeddedHeight);

        return new ParsedShapeTexture(dds, header, width, height, mips, dxgi, poeFormat, embeddedWidth, embeddedHeight, embeddedMips);
    }

    [Fact]
    public void Shapes_GetOrCreateTexture_RasterizesAllKindsEncodesDdsAndCaches()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        // Solid 8x4 -> full mip chain 8x4, 4x2, 2x1, 1x1 (4 mips).
        var solid = new UiShape { Kind = UiShapeKind.Solid, Width = 8, Height = 4, FillRgba = 0x11223344u };
        string solidPath = host.Ui.Shapes.GetOrCreateTexture(solid);
        ParsedShapeTexture solidTex = ReadShapeTexture(host, solidPath);
        Assert.Equal(8, solidTex.Width);
        Assert.Equal(4, solidTex.Height);
        Assert.Equal(4, solidTex.MipCount);
        Assert.Equal(28u, solidTex.DxgiFormat);
        Assert.Equal(21u, solidTex.PoeHeaderFormat);
        Assert.Equal((0x11, 0x22, 0x33, 0x44), solidTex.Pixel(0, 0));
        Assert.Equal((0x11, 0x22, 0x33, 0x44), solidTex.Pixel(7, 3));

        // Equal shape records hit the cache: same path, no duplicate virtual registrations.
        int beforeCount = host.FileOverlayService.GetRegisteredOverlays().Count;
        string solidPathAgain = host.Ui.Shapes.GetOrCreateTexture(solid with { });
        Assert.Equal(solidPath, solidPathAgain);
        Assert.Equal(beforeCount, host.FileOverlayService.GetRegisteredOverlays().Count);
        string differentPath = host.Ui.Shapes.GetOrCreateTexture(solid with { FillRgba = 0x11223345u });
        Assert.NotEqual(solidPath, differentPath);
        Assert.Equal(beforeCount + 2, host.FileOverlayService.GetRegisteredOverlays().Count);

        // Rounded rect with inside border, smooth corner alpha, exact center fill and edge border.
        var rounded = new UiShape
        {
            Kind = UiShapeKind.RoundedRect,
            Width = 16,
            Height = 16,
            FillRgba = 0xFF0000FFu,
            BorderRgba = 0x0000FFFFu,
            BorderWidth = 2f,
            CornerRadius = 6f,
        };
        ParsedShapeTexture roundedTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(rounded));
        Assert.Equal((255, 0, 0, 255), roundedTex.Pixel(8, 8));
        Assert.Equal(0, roundedTex.Pixel(0, 0).A);
        Assert.Equal((0, 0, 255, 255), roundedTex.Pixel(8, 1));
        byte cornerAlpha = roundedTex.Pixel(1, 1).A;
        Assert.InRange(cornerAlpha, 1, 254);
        Assert.Equal(16, roundedTex.EmbeddedWidth);
        Assert.Equal(16, roundedTex.EmbeddedHeight);

        // Diamond: 4x4 supersampled rhombus with transparent corners, opaque center, antialiased edge.
        var diamond = new UiShape
        {
            Kind = UiShapeKind.Diamond,
            Width = 16,
            Height = 16,
            FillRgba = 0x00FF00FFu,
        };
        ParsedShapeTexture diamondTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(diamond));
        Assert.Equal((0, 255, 0, 255), diamondTex.Pixel(8, 8));
        Assert.Equal(0, diamondTex.Pixel(0, 0).A);
        byte tipAlpha = diamondTex.Pixel(8, 0).A;
        Assert.InRange(tipAlpha, 1, 254);

        // Horizontal line: solid and alpha-faded gradient along X.
        var solidLine = new UiShape
        {
            Kind = UiShapeKind.LineHorizontal,
            Width = 16,
            Height = 2,
            FillRgba = 0xFFFFFFFFu,
        };
        ParsedShapeTexture solidLineTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(solidLine));
        Assert.Equal((255, 255, 255, 255), solidLineTex.Pixel(0, 0));
        Assert.Equal((255, 255, 255, 255), solidLineTex.Pixel(15, 1));

        var fadedLine = new UiShape
        {
            Kind = UiShapeKind.LineHorizontal,
            Width = 16,
            Height = 2,
            GradientStartRgba = 0xFFFFFFFFu,
            GradientEndRgba = 0xFFFFFF00u,
        };
        ParsedShapeTexture fadedLineTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(fadedLine));
        var leftPixel = fadedLineTex.Pixel(0, 0);
        var rightPixel = fadedLineTex.Pixel(15, 1);
        Assert.Equal(255, leftPixel.R);
        Assert.Equal(255, rightPixel.R);
        Assert.True(leftPixel.A > rightPixel.A);
        Assert.InRange(leftPixel.A, 240, 252);
        Assert.InRange(rightPixel.A, 1, 16);

        // Vertical line alpha fade along Y.
        var verticalLine = new UiShape
        {
            Kind = UiShapeKind.LineVertical,
            Width = 2,
            Height = 16,
            GradientStartRgba = 0xFFFFFF00u,
            GradientEndRgba = 0xFFFFFFFFu,
        };
        ParsedShapeTexture verticalLineTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(verticalLine));
        Assert.True(verticalLineTex.Pixel(0, 0).A < verticalLineTex.Pixel(0, 15).A);

        // Linear gradient (horizontal red -> blue).
        var gradient = new UiShape
        {
            Kind = UiShapeKind.GradientLinear,
            Width = 8,
            Height = 1,
            GradientStartRgba = 0xFF0000FFu,
            GradientEndRgba = 0x0000FFFFu,
            GradientHorizontal = true,
        };
        ParsedShapeTexture gradientTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(gradient));
        var gradLeft = gradientTex.Pixel(0, 0);
        var gradRight = gradientTex.Pixel(7, 0);
        Assert.Equal(255, gradLeft.A);
        Assert.Equal(255, gradRight.A);
        Assert.True(gradLeft.R > 220);
        Assert.True(gradLeft.B < 35);
        Assert.True(gradRight.R < 35);
        Assert.True(gradRight.B > 220);
        Assert.Equal(0, gradLeft.G);
        Assert.Equal(0, gradRight.G);

        // Soft shadow: opaque core, smooth edge falloff, transparent corner.
        var shadow = new UiShape
        {
            Kind = UiShapeKind.Shadow,
            Width = 64,
            Height = 64,
            CornerRadius = 8f,
            ShadowBlur = 8f,
            ShadowRgba = 0x000000FFu,
        };
        ParsedShapeTexture shadowTex = ReadShapeTexture(host, host.Ui.Shapes.GetOrCreateTexture(shadow));
        Assert.Equal((0, 0, 0, 255), shadowTex.Pixel(32, 32));
        Assert.Equal(0, shadowTex.Pixel(0, 0).A);
        byte shadowEdge = shadowTex.Pixel(32, 3).A;
        Assert.InRange(shadowEdge, 20, 240);
        Assert.Equal(16, shadowTex.EmbeddedWidth);
        Assert.Equal(16, shadowTex.EmbeddedHeight);
        Assert.Equal(5, shadowTex.EmbeddedMipCount);

        // Invalid dimensions are rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => host.Ui.Shapes.GetOrCreateTexture(new UiShape { Width = 0, Height = 8 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.Ui.Shapes.GetOrCreateTexture(new UiShape { Width = 8, Height = 8, BorderWidth = -1f }));
    }

    [Fact]
    public void Shapes_CreatePicture_BindsTextureResizesAndNotifiesNativeBridge()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Picture.ui", """
            begin Frame
                id = shape_win;
                size = 400, 300;
            end
            """);
        using IUiWindow window = host.Ui.Load("Metadata/UI/Mods/Shapes/Picture.ui", "shape_win");
        Assert.NotEqual(nint.Zero, window.NativeHandle);

        var shape = new UiShape
        {
            Kind = UiShapeKind.RoundedRect,
            Width = 32,
            Height = 20,
            FillRgba = 0x336699FFu,
            CornerRadius = 4f,
        };
        IPicture picture = host.Ui.Shapes.CreatePicture(window, shape, "shape_pic");
        string path = host.Ui.Shapes.GetOrCreateTexture(shape);
        Assert.Equal("shape_pic", picture.Id);
        Assert.Equal(path, picture.TexturePath);
        Assert.Equal("32, 20", picture.GetProperty("size"));
        Assert.Equal(32f, picture.Rect.Width);
        Assert.Equal(20f, picture.Rect.Height);
        Assert.Equal(window, picture.Parent);
        Assert.NotNull(window.Find("shape_pic"));
        _ = ReadShapeTexture(host, path);

        var nativePicture = bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)picture).NativeControlHandle);
        Assert.NotNull(nativePicture);
        Assert.Equal(path, nativePicture!.TexturePath);

        // ApplyShape regenerates/changes texture and resizes when requested.
        var next = new UiShape { Kind = UiShapeKind.Diamond, Width = 40, Height = 24, FillRgba = 0xFF00FFFFu };
        host.Ui.Shapes.ApplyShape(picture, next);
        string nextPath = host.Ui.Shapes.GetOrCreateTexture(next);
        Assert.Equal(nextPath, picture.TexturePath);
        Assert.Equal("40, 24", picture.GetProperty("size"));
        Assert.Equal(40f, picture.Rect.Width);
        Assert.Equal(24f, picture.Rect.Height);
        Assert.Equal(nextPath, nativePicture.TexturePath);

        // resize: false swaps the texture while preserving the existing control size.
        host.Ui.Shapes.ApplyShape(picture, shape, resize: false);
        Assert.Equal(path, picture.TexturePath);
        Assert.Equal(path, nativePicture.TexturePath);
        Assert.Equal("40, 24", picture.GetProperty("size"));
        Assert.Equal(40f, picture.Rect.Width);
        Assert.Equal(24f, picture.Rect.Height);

        // TrackedUiService forwards Shapes and tracks pictures for unload; verified in the tracked unload test.
        Assert.Throws<ArgumentNullException>(() => host.Ui.Shapes.CreatePicture(null!, shape));
        Assert.Throws<ArgumentNullException>(() => host.Ui.Shapes.ApplyShape(null!, shape));
    }

    [Fact]
    public void PanelWidget_GeneratesBackgroundAndShadowAndSetStyleKeepsContent()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Panel.ui", """
            begin Frame
                id = panel_win;
                size = 500, 400;
            end
            """);
        using IUiWindow window = host.Ui.Load("Metadata/UI/Mods/Shapes/Panel.ui", "panel_win");

        var style = new UiPanelStyle
        {
            FillRgba = 0x112233FFu,
            BorderRgba = 0x445566FFu,
            BorderWidth = 2f,
            CornerRadius = 5f,
            Shadow = true,
            ShadowBlur = 8f,
            ShadowOffsetX = 2f,
            ShadowOffsetY = 3f,
            ShadowRgba = 0x000000AAu,
        };
        using IUiPanelWidget panel = host.Ui.CreatePanel(window, new UiPanelOptions
        {
            Width = 120f,
            Height = 80f,
            Padding = 6f,
            Style = style,
        }, "test_panel");

        Assert.Equal("test_panel", panel.Root.Id);
        Assert.Equal("test_panel_content", panel.Content.Id);
        Assert.Same(panel.Root, panel.Content.Parent);
        Assert.Equal(3, panel.Root.Children.Count);
        IPicture shadow = Assert.IsAssignableFrom<IPicture>(panel.Root.Children[0]);
        IPicture background = Assert.IsAssignableFrom<IPicture>(panel.Root.Children[1]);
        Assert.Equal("test_panel_shadow", shadow.Id);
        Assert.Equal("test_panel_background", background.Id);
        Assert.Same(panel.Content, panel.Root.Children[2]);
        Assert.True(shadow.Visible);
        Assert.True(background.Visible);

        // Shadow texture expands by padding ceil(blur/2)+1 = 5 on each side; picture shifted by offset minus padding.
        Assert.Equal("130, 90", shadow.GetProperty("size"));
        Assert.Equal("-3, -2", shadow.GetProperty("location"));
        Assert.Equal("120, 80", background.GetProperty("size"));
        Assert.Equal("0, 0", background.GetProperty("location"));
        Assert.Equal("6, 6", panel.Content.GetProperty("location"));
        Assert.Equal("108, 68", panel.Content.GetProperty("size"));
        Assert.Equal(120f, panel.Rect.Width);
        Assert.Equal(80f, panel.Rect.Height);

        string bgPath = background.TexturePath!;
        ParsedShapeTexture bgTexture = ReadShapeTexture(host, bgPath);
        Assert.Equal((0x11, 0x22, 0x33, 0xFF), bgTexture.Pixel(60, 40));
        Assert.Equal((0x44, 0x55, 0x66, 0xFF), bgTexture.Pixel(60, 0));
        _ = ReadShapeTexture(host, shadow.TexturePath!);

        // Content survives style changes; pictures are regenerated/resized/hidden in place.
        IUiControl contentRef = panel.Content;
        ILabel label = host.Ui.CreateLabel(panel.Content, "Hello", "panel_label");
        Assert.Same(contentRef, panel.Content);
        var newStyle = new UiPanelStyle
        {
            FillRgba = 0xAA0000FFu,
            BorderRgba = 0x00000000u,
            BorderWidth = 0f,
            CornerRadius = 2f,
            Shadow = false,
        };
        panel.SetStyle(newStyle);
        Assert.Same(contentRef, panel.Content);
        Assert.Same(label, panel.Content.Find("panel_label"));
        Assert.Equal(newStyle, panel.Style);
        Assert.False(shadow.Visible);
        Assert.True(background.Visible);
        string newBgPath = background.TexturePath!;
        Assert.NotEqual(bgPath, newBgPath);
        ParsedShapeTexture newBgTexture = ReadShapeTexture(host, newBgPath);
        Assert.Equal((0xAA, 0x00, 0x00, 0xFF), newBgTexture.Pixel(60, 40));

        panel.SetSize(200f, 100f);
        Assert.Equal("200, 100", background.GetProperty("size"));
        Assert.Equal("200, 100", panel.Root.GetProperty("size"));
        Assert.Equal("188, 88", panel.Content.GetProperty("size"));
        Assert.Equal("6, 6", panel.Content.GetProperty("location"));
        Assert.Equal(200f, panel.Rect.Width);

        panel.Visible = false;
        Assert.False(panel.Root.Visible);
        panel.Visible = true;
        Assert.True(panel.Root.Visible);

        Assert.Throws<ArgumentNullException>(() => host.Ui.CreatePanel(window, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.Ui.CreatePanel(window, new UiPanelOptions { Width = 0f }));
    }

    [Fact]
    public void ProgressBarWidget_ValueClampsResizesFillAndRaisesEvents()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Progress.ui", """
            begin Frame
                id = progress_win;
                size = 500, 300;
            end
            """);
        using IUiWindow window = host.Ui.Load("Metadata/UI/Mods/Shapes/Progress.ui", "progress_win");

        using IUiProgressBarWidget bar = host.Ui.CreateProgressBar(window, new UiProgressBarOptions
        {
            Width = 100f,
            Height = 10f,
            Value = 0.25,
            Padding = 0f,
            CornerRadius = 4f,
            TrackBorderWidth = 0f,
            TrackRgba = 0x222222FFu,
            FillStartRgba = 0xFF0000FFu,
            FillEndRgba = 0x0000FFFFu,
        }, "test_bar");

        Assert.Equal("test_bar", bar.Root.Id);
        Assert.Equal(2, bar.Root.Children.Count);
        IPicture track = Assert.IsAssignableFrom<IPicture>(bar.Root.Children[0]);
        IPicture fill = Assert.IsAssignableFrom<IPicture>(bar.Root.Children[1]);
        Assert.Equal("test_bar_track", track.Id);
        Assert.Equal("test_bar_fill", fill.Id);
        Assert.Equal("100, 10", bar.Root.GetProperty("size"));
        Assert.Equal("100, 10", track.GetProperty("size"));
        Assert.Equal("25, 10", fill.GetProperty("size"));
        Assert.True(fill.Visible);
        Assert.Equal(0.25, bar.Value);

        ParsedShapeTexture trackTexture = ReadShapeTexture(host, track.TexturePath!);
        Assert.Equal((0x22, 0x22, 0x22, 0xFF), trackTexture.Pixel(50, 5));
        ParsedShapeTexture fillTexture = ReadShapeTexture(host, fill.TexturePath!);
        Assert.Equal(25, fillTexture.Width);
        Assert.Equal(10, fillTexture.Height);
        var left = fillTexture.Pixel(0, 5);
        var right = fillTexture.Pixel(24, 5);
        Assert.True(left.R > right.R);
        Assert.True(right.B > left.B);

        string initialFillPath = fill.TexturePath!;
        List<double> events = [];
        bar.ValueChanged += events.Add;

        bar.Value = 0.75;
        Assert.Equal(0.75, bar.Value);
        Assert.Equal("75, 10", fill.GetProperty("size"));
        Assert.NotEqual(initialFillPath, fill.TexturePath);
        Assert.Single(events);
        Assert.Equal(0.75, events[0]);
        var nativeFill = bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)fill).NativeControlHandle);
        Assert.NotNull(nativeFill);
        Assert.Equal(fill.TexturePath, nativeFill!.TexturePath);
        Assert.Equal((0x22, 0x22, 0x22, 0xFF), trackTexture.Pixel(50, 5));

        // Same value raises no event.
        bar.Value = 0.75;
        Assert.Single(events);

        // Clamping to [0, 1].
        bar.SetValue(2.0);
        Assert.Equal(1.0, bar.Value);
        Assert.Equal("100, 10", fill.GetProperty("size"));
        Assert.Equal(2, events.Count);
        Assert.Equal(1.0, events[1]);

        bar.SetValue(-5.0);
        Assert.Equal(0.0, bar.Value);
        Assert.False(fill.Visible);
        Assert.Equal(3, events.Count);
        Assert.Equal(0.0, events[2]);

        bar.SetValue(double.NaN);
        Assert.Equal(0.0, bar.Value);
        Assert.Equal(3, events.Count);

        bar.Value = 0.5;
        Assert.True(fill.Visible);
        Assert.Equal("50, 10", fill.GetProperty("size"));
        Assert.Equal(0.5, events[^1]);

        bar.SetSize(200f, 20f);
        Assert.Equal("200, 20", bar.Root.GetProperty("size"));
        Assert.Equal("200, 20", track.GetProperty("size"));
        Assert.Equal("100, 20", fill.GetProperty("size"));
        ParsedShapeTexture resizedFill = ReadShapeTexture(host, fill.TexturePath!);
        Assert.Equal(100, resizedFill.Width);
        Assert.Equal(20, resizedFill.Height);

        Assert.Throws<ArgumentNullException>(() => host.Ui.CreateProgressBar(window, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.Ui.CreateProgressBar(window, new UiProgressBarOptions { Height = -1f }));
    }

    [Fact]
    public void SliderWidget_DragSnapsClampsAndMapsClientPixelsThroughCamera()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        bridge.SimulatedCameraState = CameraState.Invalid with { IsValid = true, ViewportWidth = 1600f, ViewportHeight = 1600f };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Slider.ui", """
            begin Frame
                id = slider_win;
                size = 800, 600;
            end
            """);
        using IUiWindow window = host.Ui.Load("Metadata/UI/Mods/Shapes/Slider.ui", "slider_win");

        using IUiSliderWidget slider = host.Ui.CreateSlider(window, new UiSliderOptions
        {
            Width = 200f,
            Height = 24f,
            Minimum = 0.0,
            Maximum = 100.0,
            Value = 50.0,
            Step = 10.0,
            TrackThickness = 6f,
            KnobSize = 18f,
        }, "test_slider");

        Assert.Equal("test_slider", slider.Root.Id);
        Assert.Equal(0.0, slider.Minimum);
        Assert.Equal(100.0, slider.Maximum);
        Assert.Equal(10.0, slider.Step);
        Assert.Equal(50.0, slider.Value);
        Assert.Equal(3, slider.Root.Children.Count);
        IPicture track = Assert.IsAssignableFrom<IPicture>(slider.Root.Children[0]);
        IPicture fill = Assert.IsAssignableFrom<IPicture>(slider.Root.Children[1]);
        IPicture knob = Assert.IsAssignableFrom<IPicture>(slider.Root.Children[2]);
        Assert.Equal("test_slider_track", track.Id);
        Assert.Equal("test_slider_fill", fill.Id);
        Assert.Equal("test_slider_knob", knob.Id);
        Assert.Equal("200, 24", slider.Root.GetProperty("size"));
        Assert.Equal("200, 6", track.GetProperty("size"));
        Assert.Equal("100, 6", fill.GetProperty("size"));
        Assert.Equal("18, 18", knob.GetProperty("size"));
        Assert.Equal("91, 3", knob.GetProperty("location"));

        List<double> events = [];
        slider.ValueChanged += events.Add;

        slider.Value = 37.0;
        Assert.Equal(40.0, slider.Value);
        Assert.Equal("82, 6", fill.GetProperty("size"));
        Assert.Single(events);
        Assert.Equal(40.0, events[0]);

        slider.SetValue(-50.0);
        Assert.Equal(0.0, slider.Value);
        Assert.Equal("9, 6", fill.GetProperty("size"));
        Assert.Equal("0, 3", knob.GetProperty("location"));
        Assert.Equal(2, events.Count);
        Assert.Equal(0.0, events[1]);

        slider.Value = 500.0;
        Assert.Equal(100.0, slider.Value);
        Assert.Equal("191, 6", fill.GetProperty("size"));
        Assert.Equal("182, 3", knob.GetProperty("location"));
        Assert.Equal(3, events.Count);
        Assert.Equal(100.0, events[2]);

        // Same value and NaN handling (NaN maps to Minimum).
        slider.Value = 100.0;
        Assert.Equal(3, events.Count);

        // Mouse drag in 1600-high virtual space: root is at (0,0), 200x24. Knob travel = 182 px.
        slider.Value = 50.0;
        events.Clear();
        bool downHandled = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 146, 12);
        Assert.True(downHandled);
        Assert.Equal(80.0, slider.Value);
        Assert.Single(events);
        Assert.Equal(80.0, events[0]);

        bool moveHandled = bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 400, 12);
        Assert.True(moveHandled);
        Assert.Equal(100.0, slider.Value);

        bool moveLeftHandled = bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 10, 12);
        Assert.True(moveLeftHandled);
        Assert.Equal(0.0, slider.Value);

        bool upHandled = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 10, 12);
        Assert.True(upHandled);
        Assert.Equal(3, events.Count);
        Assert.Equal(80.0, events[0]);
        Assert.Equal(100.0, events[1]);
        Assert.Equal(0.0, events[2]);

        // After release, moves and clicks outside are not suppressed.
        Assert.False(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 50, 12));
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 300, 12));
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Down, 100, 12));
        Assert.Equal(0.0, slider.Value);

        // Camera mapping at 800-high client pixels scales by 2x into virtual UI coordinates.
        bridge.SimulatedCameraState = CameraState.Invalid with { IsValid = true, ViewportWidth = 1422f, ViewportHeight = 800f };
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 73, 6));
        Assert.Equal(80.0, slider.Value);
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 73, 6));

        slider.SetSize(300f, 30f);
        Assert.Equal("300, 30", slider.Root.GetProperty("size"));
        Assert.Equal("300, 6", track.GetProperty("size"));
        Assert.Equal("18, 18", knob.GetProperty("size"));
        Assert.Equal("235, 6", fill.GetProperty("size"));
        Assert.Equal("226, 6", knob.GetProperty("location"));

        Assert.Throws<ArgumentNullException>(() => host.Ui.CreateSlider(window, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.Ui.CreateSlider(window, new UiSliderOptions { Minimum = 10.0, Maximum = 10.0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.Ui.CreateSlider(window, new UiSliderOptions { Step = -1.0 }));
    }

    [Fact]
    public async Task TrackedUiService_TracksWidgetsAndShapePicturesAndCleansUpOnModUnload()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Tracked.ui", """
            begin Frame
                id = tracked_win;
                size = 400, 300;
            end
            """);

        var mod = new WidgetTrackingMod();
        LoadedClientMod loaded = host.Loader.LoadInProcessMod(
            new ClientModManifest("shapes-widget-mod", "Shapes Widget Mod", "1.0.0"),
            mod);
        Assert.Equal("shapes-widget-mod", loaded.Manifest.Id);
        Assert.NotNull(mod.Window);
        Assert.NotNull(mod.Panel);
        Assert.NotNull(mod.Bar);
        Assert.NotNull(mod.Slider);
        Assert.NotNull(mod.Picture);
        Assert.NotEqual(nint.Zero, ((UiControlNode)mod.Panel!.Root).NativeHandle);
        Assert.NotEqual(nint.Zero, ((UiControlNode)mod.Slider!.Root).NativeHandle);
        Assert.Equal(25.0, mod.Slider.Value);

        // Mouse handler is live before unload.
        bool beforeUnloadHandled = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 50, 10);
        Assert.True(beforeUnloadHandled);
        bool beforeUnloadUp = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 50, 10);
        Assert.True(beforeUnloadUp);

        string shapePath = host.Ui.Shapes.GetOrCreateTexture(mod.Shape);
        Assert.Equal(shapePath, mod.Picture!.TexturePath);

        ModUnloadResult unload = await host.Loader.UnloadModAsync("shapes-widget-mod");
        Assert.True(unload.WasLoaded);

        Assert.True(((UiControlNode)mod.Panel.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Bar!.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Slider.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Picture).IsDestroyed);
        Assert.Equal(nint.Zero, ((UiControlNode)mod.Panel.Root).NativeHandle);
        Assert.Equal(nint.Zero, ((UiControlNode)mod.Slider.Root).NativeHandle);

        // Slider mouse subscription was disposed with the widget.
        double valueAfterUnload = mod.Slider.Value;
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 50, 10));
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 50, 10));
        Assert.Equal(valueAfterUnload, mod.Slider.Value);

        // Generated textures stay registered in the host-shared shape cache for other mods until host shutdown.
        Assert.True(host.FileOverlayService.Exists(shapePath));
        Assert.Equal(shapePath, host.Ui.Shapes.GetOrCreateTexture(mod.Shape));

        // Negative zero normalizes to positive zero in texture cache hashing, and huge shadow blur cannot overflow padding.
        string negZeroPath = host.Ui.Shapes.GetOrCreateTexture(mod.Shape with { BorderWidth = -0.0f });
        Assert.Equal(shapePath, negZeroPath);
        Assert.InRange(UiShapeRasterizer.ComputeShadowPadding(1e30f), 1, UiShapeRasterizer.MaxDimension);

        host.Dispose();
        Assert.False(host.FileOverlayService.Exists(shapePath));
    }

    [Fact]
    public void SliderThrashing_KeepsOnlyOneLiveFillAndNeverEvictsOtherLiveShapes()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Thrash.ui", """
            begin Frame
                id = thrash_win;
                size = 400, 120;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Shapes/Thrash.ui", "thrash_win");

        var protectedShape = new UiShape
        {
            Kind = UiShapeKind.RoundedRect,
            Width = 32,
            Height = 32,
            FillRgba = 0xFF112233u,
            CornerRadius = 4f,
        };
        IPicture protectedPic = host.Ui.Shapes.CreatePicture(win, protectedShape, "protected_pic");
        string protectedPath = protectedPic.TexturePath!;
        Assert.True(host.FileOverlayService.Exists(protectedPath));

        using IUiSliderWidget slider = host.Ui.CreateSlider(win, new UiSliderOptions
        {
            Width = 300f,
            Height = 20f,
            Minimum = 0,
            Maximum = 1000,
            Step = 1,
            Value = 0,
        }, "thrash_slider");

        int countBefore = ((UiShapeService)host.Ui.Shapes).CachedEntryCount;
        for (int v = 1; v <= 600; v++)
        {
            slider.SetValue(v);
        }

        int countAfter = ((UiShapeService)host.Ui.Shapes).CachedEntryCount;
        Assert.True(
            countAfter <= countBefore + 1,
            $"Expected ephemeral slider fill to reuse/evict previous fills, grew from {countBefore} to {countAfter}.");
        Assert.True(host.FileOverlayService.Exists(protectedPath));
    }

    [Fact]
    public void FileOverlay_TextPatcherFailureDoesNotBlockSubsequentPatchers()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        const string path = "Metadata/UI/Mods/Shapes/PatchTest.txt";
        using IDisposable baseReg = host.FileOverlayService.RegisterVirtualFile(
            path, ClientTextEncoding.EncodeTextForPath(path, "BASE"));
        using IDisposable badPatch = host.FileOverlayService.RegisterTextPatch(
            path, _ => throw new InvalidOperationException("boom"));
        using IDisposable goodPatch = host.FileOverlayService.RegisterTextPatch(
            path, txt => txt + "+GOOD");

        byte[]? result = host.FileOverlayService.ReadAllBytes(path);
        Assert.NotNull(result);
        string decoded = ClientTextEncoding.DecodeText(result!);
        Assert.Equal("BASE+GOOD", decoded);
    }

    [Fact]
    public void UiShape_MaxDimensionFitsInFileOverlayPerFileBudget()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        var huge = new UiShape
        {
            Kind = UiShapeKind.Solid,
            Width = UiShapeRasterizer.MaxDimension,
            Height = UiShapeRasterizer.MaxDimension,
            FillRgba = 0xFF445566u,
        };
        string hugePath = host.Ui.Shapes.GetOrCreateTexture(huge);
        byte[]? ddsBytes = host.FileOverlayService.ReadAllBytes(hugePath);
        Assert.NotNull(ddsBytes);
        Assert.True(ddsBytes!.Length <= FileOverlayService.MaxMemoryOverlayFileBytes);

        // Actually exercise SetMemoryOverlayFile budget enforcement.
        string memPath = host.FileOverlayService.SetMemoryOverlayFile("Art/2DArt/MaxShapeTest.dds", ddsBytes);
        Assert.True(host.FileOverlayService.Exists(memPath));
        byte[] tooBig = new byte[FileOverlayService.MaxMemoryOverlayFileBytes + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            host.FileOverlayService.SetMemoryOverlayFile("Art/2DArt/TooBigTest.dds", tooBig));
    }

    [Fact]
    public void UiPanelWidget_DisposeReleasesShapeRefcounts()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/PanelRef.ui", """
            begin Frame
                id = panel_ref_win;
                size = 200, 120;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Shapes/PanelRef.ui", "panel_ref_win");
        IUiPanelWidget panel = host.Ui.CreatePanel(win, new UiPanelOptions { Width = 100f, Height = 60f }, "p1");
        var cacheField = typeof(UiShapeService).GetField("_cache",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cache = (System.Collections.IDictionary)cacheField.GetValue(host.Ui.Shapes)!;
        int totalRefsBefore = 0;
        foreach (object entry in cache.Values)
        {
            totalRefsBefore += (int)entry.GetType().GetProperty("RefCount")!.GetValue(entry)!;
        }

        Assert.True(totalRefsBefore >= 2);
        panel.Dispose();

        int totalRefsAfter = 0;
        foreach (object entry in cache.Values)
        {
            totalRefsAfter += (int)entry.GetType().GetProperty("RefCount")!.GetValue(entry)!;
        }

        Assert.Equal(0, totalRefsAfter);
    }

    [Fact]
    public void UiShapeService_ClearCacheClearsBindingsEvenWhenCacheEmpty()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        var activeField = typeof(UiShapeService).GetField("_activeBindings",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cacheField = typeof(UiShapeService).GetField("_cache",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var shapes = (UiShapeService)host.Ui.Shapes;
        object active = activeField.GetValue(shapes)!;
        var countProp = active.GetType().GetProperty("Count")!;
        var cache = (System.Collections.IDictionary)cacheField.GetValue(shapes)!;

        RegisterUi(host, "Metadata/UI/Mods/Shapes/ClearEmpty.ui", """
            begin Frame
                id = clear_empty_win;
                size = 100, 100;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Shapes/ClearEmpty.ui", "clear_empty_win");
        IPicture pic = shapes.CreatePicture(win, new UiShape
        {
            Kind = UiShapeKind.Solid, Width = 8, Height = 8, FillRgba = 0xFFFFFFFFu,
        }, "ce_pic");
        Assert.NotNull(pic);
        Assert.True((int)countProp.GetValue(active)! > 0);
        cache.Clear(); // Simulate empty cache with lingering binding.
        shapes.ClearCache();
        Assert.Equal(0, (int)countProp.GetValue(active)!);
    }

    private sealed class WidgetTrackingMod : IClientMod
    {
        public IUiWindow? Window { get; private set; }
        public IUiPanelWidget? Panel { get; private set; }
        public IUiProgressBarWidget? Bar { get; private set; }
        public IUiSliderWidget? Slider { get; private set; }
        public IPicture? Picture { get; private set; }
        public UiShape Shape { get; } = new()
        {
            Kind = UiShapeKind.RoundedRect,
            Width = 24,
            Height = 24,
            FillRgba = 0xFF8000FFu,
            CornerRadius = 6f,
        };

        public void Load(IClientContext context)
        {
            Window = context.Game.Ui.Load("Metadata/UI/Mods/Shapes/Tracked.ui", "tracked_win");
            Panel = context.Game.Ui.CreatePanel(Window, new UiPanelOptions { Width = 140f, Height = 90f }, "mod_panel");
            Bar = context.Game.Ui.CreateProgressBar(Window, new UiProgressBarOptions { Width = 100f, Height = 10f, Value = 0.5 }, "mod_bar");
            Slider = context.Game.Ui.CreateSlider(Window, new UiSliderOptions
            {
                Width = 120f,
                Height = 20f,
                Minimum = 0.0,
                Maximum = 100.0,
                Value = 25.0,
                Step = 0.0,
            }, "mod_slider");
            Picture = context.Game.Ui.Shapes.CreatePicture(Window, Shape, "mod_picture");
        }
    }

    [Fact]
    public void UiShapeService_StandalonePictureDestroy_ReleasesBindingAndRefcount()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        RegisterUi(host, "Metadata/UI/Mods/Shapes/Standalone.ui", """
            begin Frame
                id = standalone_win;
                size = 300, 200;
            end
            """);
        using IUiWindow window = host.Ui.Load("Metadata/UI/Mods/Shapes/Standalone.ui", "standalone_win");
        var pic = (IPicture)host.Ui.CreateControl(window, UiControlKind.Picture, "pic_standalone");
        var shape = new UiShape { Kind = UiShapeKind.RoundedRect, Width = 24, Height = 24, FillRgba = 0x112233FFu };

        host.Ui.Shapes.ApplyShape(pic, shape);

        var shapesType = host.Ui.Shapes.GetType();
        var activeField = shapesType.GetField(
            "_activeBindings",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cacheField = shapesType.GetField(
            "_cache",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        object active = activeField.GetValue(host.Ui.Shapes)!;
        var cache = (System.Collections.IDictionary)cacheField.GetValue(host.Ui.Shapes)!;
        Assert.Equal(1, (int)active.GetType().GetProperty("Count")!.GetValue(active)!);

        object entry = cache[shape]!;
        var refCountProp = entry.GetType().GetProperty(
            "RefCount",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)!;
        Assert.Equal(1, (int)refCountProp.GetValue(entry)!);

        pic.Destroy();

        Assert.Equal(0, (int)active.GetType().GetProperty("Count")!.GetValue(active)!);
        Assert.Equal(0, (int)refCountProp.GetValue(entry)!);
    }

    private static void RegisterUi(ClientHostRuntime host, string path, string ui)
    {
        host.FileOverlayService.RegisterVirtualTextFile(path, ui);
    }
}
