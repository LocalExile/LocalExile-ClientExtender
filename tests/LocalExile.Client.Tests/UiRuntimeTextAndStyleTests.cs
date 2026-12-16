using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class UiRuntimeTextAndStyleTests
{
    private const string PanelUi = """
        begin Frame
            id = style_host;
            size = 640, 480;
        end
        """;

    [Fact]
    public void RuntimeLabel_RichTextRuns_PreserveMarkupAndSetRunsViaInterface()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Style/Panel.ui",
            PanelUi);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Style/Panel.ui", "style_host");
        ILabel label = host.Ui.CreateLabel(win, "initial", "rich_label");

        label.SetRuns(
            new UiTextRun("LV ", ColorRgba: 0xA8A69EFFu),
            new UiTextRun("86", ColorRgba: 0xF0D08CFFu, Bold: true, Italic: true, FontSize: 24f),
            new UiTextRun(" ok"));
        Assert.Equal(
            "<rgb(168, 166, 158)>{LV }<rgb(240, 208, 140)>{<size:24>{<bold>{<italic>{86}}}} ok",
            label.Text);
        Assert.Equal(label.Text, label.RichText);

        label.RichText = "<white>{plain}";
        Assert.Equal("<white>{plain}", label.Text);

        // Managed-only controls use the same default interface methods.
        using var plainBridge = new SimulatedNativeBridge();
        using var plainHost = new ClientHostRuntime(plainBridge);
        using IDisposable plainFile = plainHost.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Style/Plain.ui",
            PanelUi);
        using IUiWindow plainWin = plainHost.Ui.Load("Metadata/UI/Mods/Style/Plain.ui", "style_host");
        ILabel managed = plainHost.Ui.CreateLabel(plainWin, string.Empty, "managed_rich");
        managed.SetRuns(new UiTextRun("a", ColorRgba: 0xFF0000FFu), new UiTextRun("b"));
        Assert.Equal("<rgb(255, 0, 0)>{a}b", managed.Text);
        managed.SetRichText(new UiTextRun("{x}", ColorRgba: 0x00FF00FFu));
        Assert.Equal("<rgb(0, 255, 0)>{(x)}", managed.Text);
    }

    [Fact]
    public void UiRichText_FormatsBackgroundOutlineAndValidatesSizes()
    {
        var run = new UiTextRun("Tail", ColorRgba: 0x11223344u, BackgroundRgba: 0xABCDEF80u,
            OutlineRgba: 0x010203FFu, Italic: true);
        string markup = UiRichText.Format([run]);
        Assert.Equal("<bg:argb(128, 171, 205, 239)>{<outlinecolour:argb(255, 1, 2, 3)>{<rgb(17, 34, 51)>{<italic>{Tail}}}}", markup);
        Assert.Equal("<rgb(255, 0, 0)>{red}", UiRichText.Color("red", 0xFF0000FFu));
        Assert.Throws<ArgumentOutOfRangeException>(() => UiRichText.Format([new UiTextRun("x", FontSize: 0f)]));
        Assert.Throws<ArgumentNullException>(() => UiRichText.Format(null!));
    }

    [Fact]
    public void RuntimeControl_StyleColorsButtonImagesAndTextMeasurement_UpdateSimulatedNativeState()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Style/Panel.ui",
            PanelUi);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Style/Panel.ui", "style_host");
        ILabel label = host.Ui.CreateLabel(win, "Measure", "measure_label");
        Assert.True(label.SetFontSize(26f));
        SimulatedNativeBridge.SimulatedNativeUiControl? nativeLabel =
            bridge.GetSimulatedNativeUiControlByHandle(label.NativeHandle);
        Assert.NotNull(nativeLabel);

        Assert.True(label.SetBackgroundColorRgba(0x11223344u));
        Assert.Equal(0x11223344u, nativeLabel!.BackgroundColorRgba);
        Assert.Equal("argb( 68, 17, 34, 51 )", label.GetProperty("background_colour"));
        Assert.True(label.SetBorderColorRgba(0xAA112233u));
        Assert.Equal(0xAA112233u, nativeLabel.BorderColorRgba);
        Assert.Equal("argb( 51, 170, 17, 34 )", label.GetProperty("pixel_border_colour"));

        UiSize measured = label.MeasureText("abcd");
        Assert.Equal(32f, measured.Width);
        Assert.Equal(26f, measured.Height);

        Assert.True(label.SetTextAlign(UiTextAlign.MiddleRight));
        Assert.Equal(UiTextAlign.MiddleRight, nativeLabel.TextAlign);
        Assert.Equal(1, nativeLabel.SetTextAlignCallCount);
        Assert.Equal("MiddleRight", label.GetProperty("text_align"));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetTextAlign((UiTextAlign)99));

        IImageButton button = host.Ui.CreateImageButton(win, "state_button");
        SimulatedNativeBridge.SimulatedNativeUiControl? nativeButton =
            bridge.GetSimulatedNativeUiControlByHandle(button.NativeHandle);
        Assert.NotNull(nativeButton);
        Assert.True(button.SetButtonImage(UiButtonImageState.Normal, "Art/2DArt/UIImages/Mods/x/Normal"));
        Assert.True(button.SetButtonImage(UiButtonImageState.Hover, "Art/2DArt/UIImages/Mods/x/Hover"));
        Assert.True(button.SetButtonImage(UiButtonImageState.Pressed, "Art/2DArt/UIImages/Mods/x/Pressed"));
        Assert.Equal("Art/2DArt/UIImages/Mods/x/Normal", nativeButton!.NormalImage);
        Assert.Equal("Art/2DArt/UIImages/Mods/x/Hover", nativeButton.HoverImage);
        Assert.Equal("Art/2DArt/UIImages/Mods/x/Pressed", nativeButton.PressedImage);
        Assert.Equal(3, nativeButton.SetButtonImageCallCount);
        Assert.Equal("Art/2DArt/UIImages/Mods/x/Hover", button.GetProperty("hover_image"));

        Assert.True(button.SetButtonImage(UiButtonImageState.Hover, "   "));
        Assert.Null(nativeButton.HoverImage);
        Assert.Null(button.GetProperty("hover_image"));
    }

    private static nint s_colorControl;
    private static int s_colorSlot;
    private static uint s_colorRgba;
    private static nint s_imageControl;
    private static int s_imageState;
    private static string? s_imagePath;
    private static nint s_measureControl;
    private static string? s_measureText;
    private static nint s_alignControl;
    private static UiTextAlign s_alignValue;
    private static NmStatus s_status;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockGetHostInfo(NmHostInfo* outInfo)
    {
        outInfo->StructSize = (uint)sizeof(NmHostInfo);
        outInfo->AbiVersion = NativeShimConstants.AbiVersion;
        outInfo->BuildId = NmBuildId.Build3293d328228;
        outInfo->ImageBase = NativeShimConstants.NominalImageBase;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetControlColor(void* control, int colorSlot, uint rgba)
    {
        s_colorControl = (nint)control;
        s_colorSlot = colorSlot;
        s_colorRgba = rgba;
        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetButtonImage(void* control, int state, byte* pathUtf8)
    {
        s_imageControl = (nint)control;
        s_imageState = state;
        s_imagePath = pathUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)pathUtf8);
        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetTextAlign(void* control, int align)
    {
        s_alignControl = (nint)control;
        s_alignValue = (UiTextAlign)align;
        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockMeasureText(void* control, byte* textUtf8, float* width, float* height)
    {
        s_measureControl = (nint)control;
        s_measureText = textUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)textUtf8);
        *width = 123.5f;
        *height = 24.25f;
        return s_status;
    }

    private static nint s_bgControl;
    private static string? s_bgPath;
    private static nint s_borderControl;
    private static string[] s_borderPaths = [];
    private static readonly string[] s_expectedBorderPaths = ["Art/a", "Art/b", "", "Art/d", "Art/e", "Art/f", "Art/g", "Art/h"];
    private static uint s_borderCount;
    private static nint s_autoControl;
    private static int s_autoWidth;
    private static int s_autoHeight;
    private static nint s_emptyControl;
    private static string? s_emptyText;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetBackgroundTexture(void* control, byte* pathUtf8)
    {
        s_bgControl = (nint)control;
        s_bgPath = pathUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)pathUtf8);
        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetBorderSprites(void* control, byte** pathsUtf8, uint count)
    {
        s_borderControl = (nint)control;
        s_borderCount = count;
        s_borderPaths = new string[count];
        for (uint i = 0; i < count; i++)
        {
            s_borderPaths[i] = pathsUtf8[i] is null ? string.Empty : Marshal.PtrToStringUTF8((nint)pathsUtf8[i]) ?? string.Empty;
        }

        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetAutoSize(void* control, int autoWidth, int autoHeight)
    {
        s_autoControl = (nint)control;
        s_autoWidth = autoWidth;
        s_autoHeight = autoHeight;
        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetTextBoxEmptyText(void* control, byte* textUtf8)
    {
        s_emptyControl = (nint)control;
        s_emptyText = textUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)textUtf8);
        return s_status;
    }

    [Fact]
    public unsafe void NativeShimBridge_ResolvesPlainExportsAndMarshalsNewUiCalls()
    {
        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        using var bridge = new NativeShimBridge((nint)(&table));

        // Missing plain exports return false before any native call.
        Assert.False(bridge.SetNativeUiBackgroundColor(0x1000, 0x11223344u));
        Assert.False(bridge.SetNativeUiBorderColor(0x1000, 0x55667788u));
        Assert.False(bridge.SetNativeUiTextAlign(0x1000, UiTextAlign.MiddleRight));
        Assert.False(bridge.SetNativeUiButtonImage(0x2000, UiButtonImageState.Hover, "img"));
        Assert.False(bridge.TryMeasureNativeUiText(0x3000, "text", out _, out _));
        Assert.False(bridge.SetNativeUiForegroundColor(0x1000, 0x11223344u));
        Assert.False(bridge.SetNativeUiOutlineColor(0x1000, 0x11223344u));
        Assert.False(bridge.SetNativeUiGlowColor(0x1000, 0x11223344u));
        Assert.False(bridge.SetNativeUiBackgroundTexture(0x1000, "Art/bg"));
        Assert.False(bridge.SetNativeUiBorderSprites(0x1000, ["Art/b"]));
        Assert.False(bridge.SetNativeUiAutoSize(0x1000, true, true));
        Assert.False(bridge.SetNativeUiTextBoxEmptyText(0x1000, "placeholder"));

        s_status = NmStatus.Ok;
        bridge.UiSetControlColorOverride = &MockSetControlColor;
        Assert.True(bridge.SetNativeUiBackgroundColor(0x1000, 0x11223344u));
        Assert.Equal((nint)0x1000, s_colorControl);
        Assert.Equal(0, s_colorSlot);
        Assert.Equal(0x11223344u, s_colorRgba);
        Assert.True(bridge.SetNativeUiBorderColor(0x1000, 0x55667788u));
        Assert.Equal(1, s_colorSlot);
        Assert.Equal(0x55667788u, s_colorRgba);
        Assert.True(bridge.SetNativeUiForegroundColor(0x1000, 0xAABBCCDDu));
        Assert.Equal(2, s_colorSlot);
        Assert.Equal(0xAABBCCDDu, s_colorRgba);
        Assert.True(bridge.SetNativeUiOutlineColor(0x1000, 0x01020304u));
        Assert.Equal(3, s_colorSlot);
        Assert.Equal(0x01020304u, s_colorRgba);
        Assert.True(bridge.SetNativeUiGlowColor(0x1000, 0x05060708u));
        Assert.Equal(4, s_colorSlot);
        Assert.Equal(0x05060708u, s_colorRgba);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiBorderColor(0x1000, 0x55667788u));

        s_status = NmStatus.Ok;
        bridge.UiSetBackgroundTextureOverride = &MockSetBackgroundTexture;
        Assert.True(bridge.SetNativeUiBackgroundTexture(0x1000, " Art/bg.dds "));
        Assert.Equal((nint)0x1000, s_bgControl);
        Assert.Equal("Art/bg.dds", s_bgPath);
        Assert.True(bridge.SetNativeUiBackgroundTexture(0x1000, "   "));
        Assert.Equal("", s_bgPath);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiBackgroundTexture(0x1000, "Art/bg"));
        Assert.False(bridge.SetNativeUiBackgroundTexture(nint.Zero, "Art/bg"));

        s_status = NmStatus.Ok;
        bridge.UiSetBorderSpritesOverride = &MockSetBorderSprites;
        Assert.True(bridge.SetNativeUiBorderSprites(0x1000, [" Art/a ", "Art/b", "", "Art/d", "Art/e", "Art/f", "Art/g", "Art/h"]));
        Assert.Equal((nint)0x1000, s_borderControl);
        Assert.Equal(8u, s_borderCount);
        Assert.Equal(s_expectedBorderPaths, s_borderPaths);
        Assert.True(bridge.SetNativeUiBorderSprites(0x1000, []));
        Assert.Equal(0u, s_borderCount);
        Assert.False(bridge.SetNativeUiBorderSprites(0x1000, ["a", "b", "c"]));
        Assert.False(bridge.SetNativeUiBorderSprites(nint.Zero, ["a"]));
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiBorderSprites(0x1000, ["a"]));

        s_status = NmStatus.Ok;
        bridge.UiSetAutoSizeOverride = &MockSetAutoSize;
        Assert.True(bridge.SetNativeUiAutoSize(0x1000, true, false));
        Assert.Equal((nint)0x1000, s_autoControl);
        Assert.Equal(1, s_autoWidth);
        Assert.Equal(0, s_autoHeight);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiAutoSize(0x1000, false, true));
        Assert.False(bridge.SetNativeUiAutoSize(nint.Zero, true, true));

        s_status = NmStatus.Ok;
        bridge.UiSetTextBoxEmptyTextOverride = &MockSetTextBoxEmptyText;
        Assert.True(bridge.SetNativeUiTextBoxEmptyText(0x1000, " Search... "));
        Assert.Equal((nint)0x1000, s_emptyControl);
        Assert.Equal(" Search... ", s_emptyText);
        Assert.True(bridge.SetNativeUiTextBoxEmptyText(0x1000, ""));
        Assert.Equal("", s_emptyText);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiTextBoxEmptyText(0x1000, "x"));
        Assert.False(bridge.SetNativeUiTextBoxEmptyText(nint.Zero, "x"));

        s_status = NmStatus.Ok;
        bridge.UiSetTextAlignOverride = &MockSetTextAlign;
        Assert.True(bridge.SetNativeUiTextAlign(0x1000, UiTextAlign.MiddleRight));
        Assert.Equal((nint)0x1000, s_alignControl);
        Assert.Equal(UiTextAlign.MiddleRight, s_alignValue);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiTextAlign(0x1000, UiTextAlign.TopLeft));
        Assert.False(bridge.SetNativeUiTextAlign(nint.Zero, UiTextAlign.TopLeft));

        s_status = NmStatus.Ok;
        bridge.UiSetButtonStateImageOverride = &MockSetButtonImage;
        Assert.True(bridge.SetNativeUiButtonImage(0x2000, UiButtonImageState.Hover, " Art/2DArt/UIImages/Mods/x/Hover "));
        Assert.Equal((nint)0x2000, s_imageControl);
        Assert.Equal(1, s_imageState);
        Assert.Equal("Art/2DArt/UIImages/Mods/x/Hover", s_imagePath);
        Assert.True(bridge.SetNativeUiButtonImage(0x2000, UiButtonImageState.Pressed, "   "));
        Assert.Equal(2, s_imageState);
        Assert.Equal("", s_imagePath);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.SetNativeUiButtonImage(0x2000, UiButtonImageState.Normal, "x"));
        Assert.False(bridge.SetNativeUiButtonImage(nint.Zero, UiButtonImageState.Normal, "x"));

        s_status = NmStatus.Ok;
        bridge.UiMeasureTextOverride = &MockMeasureText;
        Assert.True(bridge.TryMeasureNativeUiText(0x3000, "Hello", out float w, out float h));
        Assert.Equal((nint)0x3000, s_measureControl);
        Assert.Equal("Hello", s_measureText);
        Assert.Equal(123.5f, w);
        Assert.Equal(24.25f, h);
        Assert.True(bridge.TryMeasureNativeUiText(0x3000, "", out _, out _));
        Assert.Equal("", s_measureText);
        s_status = NmStatus.ErrInvalidArg;
        Assert.False(bridge.TryMeasureNativeUiText(0x3000, "Hello", out float badW, out float badH));
        Assert.Equal(0f, badW);
        Assert.Equal(0f, badH);
        Assert.False(bridge.TryMeasureNativeUiText(nint.Zero, "Hello", out _, out _));
    }
}
