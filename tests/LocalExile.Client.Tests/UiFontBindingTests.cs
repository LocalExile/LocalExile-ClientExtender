using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class UiFontBindingTests
{
    private const string PanelUi = """
        begin Frame
            id = font_host;
            size = 640, 480;
        end
        """;

    [Fact]
    public void RuntimeLabel_SetFont_AppliesNativeFontFaceAndSize()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Fonts/Panel.ui",
            PanelUi);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Fonts/Panel.ui", "font_host");
        ILabel label = host.Ui.CreateLabel(win, "Hello font", "font_label");

        SimulatedNativeBridge.SimulatedNativeUiControl? native =
            bridge.GetSimulatedNativeUiControlByHandle(label.NativeHandle);
        Assert.NotNull(native);

        Assert.True(label.SetFont(" Fonts.UiShowcaseTitle ", 28.4f));
        Assert.Equal("Fonts.UiShowcaseTitle", native!.FontId);
        Assert.Equal(28u, native.FontSize);
        Assert.Equal(1, native.SetFontCallCount);
        Assert.Equal("Fonts.UiShowcaseTitle", label.GetProperty("font"));
        Assert.Equal("28", label.GetProperty("font_size"));

        // Size-only update keeps the currently bound font face.
        Assert.True(label.SetFontSize(18f));
        Assert.Equal("Fonts.UiShowcaseTitle", native.FontId);
        Assert.Equal(18u, native.FontSize);
        Assert.Equal(2, native.SetFontCallCount);
        Assert.Equal("18", label.GetProperty("font_size"));

        // Size 0 means the font face's declared default size.
        Assert.True(label.SetFont("Fonts.Normal"));
        Assert.Equal("Fonts.Normal", native.FontId);
        Assert.Equal(0u, native.FontSize);
        Assert.Equal(3, native.SetFontCallCount);
        Assert.Null(label.GetProperty("font_size"));
    }

    [Fact]
    public void RuntimeLabel_SetFont_ValidatesArgumentsAndWorksManagedOnly()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Fonts/ManagedPanel.ui",
            PanelUi);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Fonts/ManagedPanel.ui", "font_host");
        ILabel label = host.Ui.CreateLabel(win, "Managed", "managed_font_label");

        Assert.True(label.SetFont("Fonts.Normal", 20f));
        Assert.Equal("Fonts.Normal", label.GetProperty("font"));
        Assert.Equal("20", label.GetProperty("font_size"));
        Assert.True(label.SetFontSize(32f));
        Assert.Equal("32", label.GetProperty("font_size"));

        Assert.Throws<ArgumentException>(() => label.SetFont("   ", 12f));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetFont("Fonts.Normal", -1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetFont("Fonts.Normal", float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetFont("Fonts.Normal", 513f));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetFontSize(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetFontSize(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => label.SetFontSize(600f));
    }

    private static nint s_fontControl;
    private static string? s_fontId;
    private static uint s_fontSize;
    private static NmStatus s_fontStatus;
    private static int s_fontCalls;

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
    private static unsafe NmStatus MockSetFont(void* control, byte* fontIdUtf8, uint fontSize)
    {
        s_fontCalls++;
        s_fontControl = (nint)control;
        s_fontId = fontIdUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)fontIdUtf8);
        s_fontSize = fontSize;
        return s_fontStatus;
    }

    [Fact]
    public unsafe void NativeShimBridge_SetNativeUiFont_ResolvesPlainExportAndMarshalsArguments()
    {
        s_fontCalls = 0;
        s_fontControl = nint.Zero;
        s_fontId = null;
        s_fontSize = 0;
        s_fontStatus = NmStatus.Ok;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        using var bridge = new NativeShimBridge((nint)(&table));

        Assert.False(bridge.SetNativeUiFont(0x1000, "Fonts.Normal", 24u));
        Assert.Equal(0, s_fontCalls);

        bridge.UiSetFontOverride = &MockSetFont;
        Assert.True(bridge.SetNativeUiFont(0x1000, " Fonts.UiShowcaseTitle ", 28u));
        Assert.Equal(1, s_fontCalls);
        Assert.Equal((nint)0x1000, s_fontControl);
        Assert.Equal("Fonts.UiShowcaseTitle", s_fontId);
        Assert.Equal(28u, s_fontSize);

        // Empty font id + non-zero size issues a size-only style update.
        Assert.True(bridge.SetNativeUiFont(0x2000, string.Empty, 18u));
        Assert.Equal(2, s_fontCalls);
        Assert.Equal((nint)0x2000, s_fontControl);
        Assert.Equal(string.Empty, s_fontId ?? string.Empty);
        Assert.Equal(18u, s_fontSize);

        s_fontStatus = NmStatus.ErrNotFound;
        Assert.False(bridge.SetNativeUiFont(0x2000, "Fonts.Missing", 18u));
        Assert.Equal(3, s_fontCalls);

        // Invalid arguments skip the native call.
        s_fontStatus = NmStatus.Ok;
        Assert.False(bridge.SetNativeUiFont(nint.Zero, "Fonts.Normal", 24u));
        Assert.False(bridge.SetNativeUiFont(0x2000, "   ", 0u));
        Assert.Equal(3, s_fontCalls);
    }
}
