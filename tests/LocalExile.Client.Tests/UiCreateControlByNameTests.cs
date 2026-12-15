using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class UiCreateControlByNameTests
{
    private const string PanelUi = """
        begin Frame
            id = named_host;
            size = 640, 480;
        end
        """;

    [Fact]
    public void NamedUiControlCreation_InvokesBridgeReturnsTypedWrappersAndWiresClicks()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Named/Panel.ui",
            PanelUi);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Named/Panel.ui", "named_host");
        IUiControl frame = host.Ui.CreateFrame(win, "named_root");

        IUiControl imageControl = host.Ui.CreateControl(frame, "ImageButton", "named_img_btn");
        Assert.IsType<UiClickableControlNode>(imageControl);
        Assert.Equal("ImageButton", imageControl.ControlType);
        IImageButton imageButton = Assert.IsAssignableFrom<IImageButton>(imageControl);
        IClickableControl clickable = Assert.IsAssignableFrom<IClickableControl>(imageButton);

        SimulatedNativeBridge.SimulatedNativeUiControl? nativeImage =
            bridge.GetSimulatedNativeUiControlByHandle(imageControl.NativeHandle);
        Assert.NotNull(nativeImage);
        Assert.Equal("ImageButton", nativeImage!.ControlTypeName);
        Assert.Equal(UiControlKind.Button, nativeImage.ControlKind);
        Assert.Equal(frame.NativeHandle, nativeImage.ParentHandle);

        int nativeClicks = 0;
        clickable.Clicked += () => nativeClicks++;
        Assert.True(bridge.SimulateNativeUiClick(imageControl.NativeHandle));
        Assert.Equal(1, nativeClicks);
        clickable.Click();
        Assert.Equal(2, nativeClicks);

        // Namespace-qualified stock names normalize to the short control type for wrappers.
        IUiControl qualified = host.Ui.CreateControl(frame, "Standard::ImageButton", "qualified_img_btn");
        Assert.Equal("ImageButton", qualified.ControlType);
        Assert.IsAssignableFrom<IImageButton>(qualified);
        SimulatedNativeBridge.SimulatedNativeUiControl? nativeQualified =
            bridge.GetSimulatedNativeUiControlByHandle(qualified.NativeHandle);
        Assert.NotNull(nativeQualified);
        Assert.Equal("ImageButton", nativeQualified!.ControlTypeName);

        // All button-like stock controls return clickable wrappers wired to +0x2A0 native clicks.
        string[] clickableTypes = ["BasicButton", "GreenButton", "IconLabelButton"];
        foreach (string typeName in clickableTypes)
        {
            string id = $"named_{typeName.ToLowerInvariant()}";
            IUiControl ctrl = host.Ui.CreateControl(frame, typeName, id);
            Assert.Equal(typeName, ctrl.ControlType);
            IClickableControl namedClickable = Assert.IsAssignableFrom<IClickableControl>(ctrl);
            SimulatedNativeBridge.SimulatedNativeUiControl? native =
                bridge.GetSimulatedNativeUiControlByHandle(ctrl.NativeHandle);
            Assert.NotNull(native);
            Assert.Equal(typeName, native!.ControlTypeName);
            Assert.Equal(UiControlKind.Button, native.ControlKind);

            int clicks = 0;
            namedClickable.Clicked += () => clicks++;
            Assert.True(bridge.SimulateNativeUiClick(ctrl.NativeHandle));
            Assert.Equal(1, clicks);
            namedClickable.Click();
            Assert.Equal(2, clicks);
        }

        // Convenience helpers create the matching stock named controls.
        (string TypeName, IUiControl Control)[] namedHelpers =
        [
            ("FlowLayout", host.Ui.CreateFlowLayout(frame, "named_flow")),
            ("StackLayout", host.Ui.CreateStackLayout(frame, "named_stack")),
            ("CollapsableFrame", host.Ui.CreateCollapsableFrame(frame, "named_collapsable")),
            ("Table", host.Ui.CreateTable(frame, "named_table")),
            ("ScrollBar", host.Ui.CreateScrollBar(frame, "named_scrollbar")),
        ];
        foreach ((string typeName, IUiControl control) in namedHelpers)
        {
            Assert.Equal(typeName, control.ControlType);
            SimulatedNativeBridge.SimulatedNativeUiControl? native =
                bridge.GetSimulatedNativeUiControlByHandle(control.NativeHandle);
            Assert.NotNull(native);
            Assert.Equal(typeName, native!.ControlTypeName);
        }

        IImageButton helperButton = host.Ui.CreateImageButton(frame, "helper_img_btn");
        Assert.Equal("ImageButton", helperButton.ControlType);
        Assert.NotEqual(nint.Zero, helperButton.NativeHandle);

        // Picture.SetTexture works on a dynamically created named Picture.
        IUiControl pictureControl = host.Ui.CreateControl(frame, "Picture", "named_picture");
        IPicture picture = Assert.IsAssignableFrom<IPicture>(pictureControl);
        picture.SetTexture("Art/2DArt/UIImages/InGame/NamedPicture.dds");
        Assert.Equal("Art/2DArt/UIImages/InGame/NamedPicture.dds", picture.TexturePath);
        SimulatedNativeBridge.SimulatedNativeUiControl? nativePicture =
            bridge.GetSimulatedNativeUiControlByHandle(pictureControl.NativeHandle);
        Assert.NotNull(nativePicture);
        Assert.Equal("Art/2DArt/UIImages/InGame/NamedPicture.dds", nativePicture!.TexturePath);
    }

    [Fact]
    public void NamedUiControlCreation_WithoutNativeControlStillReturnsManagedWrapper()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Named/ManagedPanel.ui",
            PanelUi);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Named/ManagedPanel.ui", "named_managed_host");

        IUiControl control = host.Ui.CreateControl(win, "ImageButton", "managed_img_btn");
        Assert.Equal("ImageButton", control.ControlType);
        Assert.Equal(nint.Zero, control.NativeHandle);
        IClickableControl clickable = Assert.IsAssignableFrom<IClickableControl>(control);
        int clicks = 0;
        clickable.Clicked += () => clicks++;
        clickable.Click();
        Assert.Equal(1, clicks);
    }

    private static nint s_namedParent;
    private static string? s_namedType;
    private static string? s_namedId;
    private static nint s_namedResult;
    private static NmStatus s_namedStatus;
    private static int s_namedCalls;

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
    private static unsafe NmStatus MockCreateControlByName(void* parent, byte* typeUtf8, byte* idUtf8, void** outCtrl)
    {
        s_namedCalls++;
        s_namedParent = (nint)parent;
        s_namedType = typeUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)typeUtf8);
        s_namedId = idUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)idUtf8);
        if (outCtrl is not null)
        {
            *outCtrl = (void*)s_namedResult;
        }

        return s_namedStatus;
    }

    [Fact]
    public unsafe void NativeShimBridge_CreateNativeUiControlByName_ResolvesPlainExportAndMarshalsArguments()
    {
        s_namedCalls = 0;
        s_namedParent = nint.Zero;
        s_namedType = null;
        s_namedId = null;
        s_namedResult = nint.Zero;
        s_namedStatus = NmStatus.Ok;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        using var bridge = new NativeShimBridge((nint)(&table));

        // No shim DLL/export in the test process, and no override: missing export returns zero.
        Assert.Equal(nint.Zero, bridge.CreateNativeUiControlByName(0x1000, "ImageButton", "img0"));
        Assert.Equal(0, s_namedCalls);

        bridge.UiCreateControlByNameOverride = &MockCreateControlByName;
        s_namedStatus = NmStatus.Ok;
        s_namedResult = 0x4242;
        Assert.Equal((nint)0x4242, bridge.CreateNativeUiControlByName(0x1000, "ImageButton", "img1"));
        Assert.Equal(1, s_namedCalls);
        Assert.Equal((nint)0x1000, s_namedParent);
        Assert.Equal("ImageButton", s_namedType);
        Assert.Equal("img1", s_namedId);

        // Whitespace is trimmed and a null/blank id passes a null pointer.
        s_namedResult = 0x5151;
        Assert.Equal((nint)0x5151, bridge.CreateNativeUiControlByName(0x2000, " FlowLayout ", null));
        Assert.Equal(2, s_namedCalls);
        Assert.Equal((nint)0x2000, s_namedParent);
        Assert.Equal("FlowLayout", s_namedType);
        Assert.Null(s_namedId);

        // Native failure returns zero.
        s_namedStatus = NmStatus.ErrNotFound;
        s_namedResult = 0x9999;
        Assert.Equal(nint.Zero, bridge.CreateNativeUiControlByName(0x2000, "MissingControl", "x"));
        Assert.Equal(3, s_namedCalls);

        // Invalid arguments skip the native call entirely.
        s_namedStatus = NmStatus.Ok;
        Assert.Equal(nint.Zero, bridge.CreateNativeUiControlByName(nint.Zero, "ImageButton", "x"));
        Assert.Equal(nint.Zero, bridge.CreateNativeUiControlByName(0x2000, "  ", "x"));
        Assert.Equal(3, s_namedCalls);
    }

    [Fact]
    public async Task TrackedUiService_ForwardsNamedCreationAndTracksDestroyOnUnload()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        var mod = new NamedUiCreationMod();
        host.Loader.LoadInProcessMod(
            new ClientModManifest("named-ui", "Named UI", "1.0.0", SdkVersionRange: ">=0.1.0-poc <2.0.0"),
            mod);

        Assert.NotNull(mod.ImageButton);
        Assert.NotEqual(nint.Zero, mod.ImageHandle);
        Assert.NotEqual(nint.Zero, mod.FlowHandle);
        Assert.NotEqual(nint.Zero, mod.StackHandle);
        Assert.DoesNotContain(mod.ImageHandle, bridge.DestroyedNativeUiHandles);
        Assert.DoesNotContain(mod.FlowHandle, bridge.DestroyedNativeUiHandles);
        Assert.DoesNotContain(mod.StackHandle, bridge.DestroyedNativeUiHandles);

        ModUnloadResult unload = await host.Loader.UnloadModAsync("named-ui");
        Assert.True(unload.WasLoaded);
        Assert.True(unload.UnloadedCleanly);
        Assert.Contains(mod.ImageHandle, bridge.DestroyedNativeUiHandles);
        Assert.Contains(mod.FlowHandle, bridge.DestroyedNativeUiHandles);
        Assert.Contains(mod.StackHandle, bridge.DestroyedNativeUiHandles);
    }

    private sealed class NamedUiCreationMod : IClientMod
    {
        public IImageButton? ImageButton { get; private set; }
        public nint ImageHandle { get; private set; }
        public nint FlowHandle { get; private set; }
        public nint StackHandle { get; private set; }

        public void Load(IClientContext context)
        {
            IUiControl root = context.Game.Ui.GetRootControl()!;
            IImageButton imageButton = context.Game.Ui.CreateImageButton(root, "tracked_img");
            ImageButton = imageButton;
            ImageHandle = imageButton.NativeHandle;

            IUiControl flow = context.Game.Ui.CreateFlowLayout(root, "tracked_flow");
            FlowHandle = flow.NativeHandle;

            IUiControl stack = context.Game.Ui.CreateControl(root, "StackLayout", "tracked_stack");
            StackHandle = stack.NativeHandle;
        }
    }
}
