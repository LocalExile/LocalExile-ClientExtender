using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class ComboBoxDropDownCloseAndHeightTests
{
    private const string PanelUi = """
        begin Frame
            id = combo_host;
            size = 400, 200;
        end
        """;

    private static (SimulatedNativeBridge Bridge, ClientHostRuntime Host, IUiWindow Window, IComboBox Combo) Create(bool nativeUi)
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = nativeUi };
        var host = new ClientHostRuntime(bridge);
        _ = host.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Combo/Panel.ui", PanelUi);
        IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Combo/Panel.ui", "combo_host");
        IComboBox combo = host.Ui.CreateComboBox(win, "combo");
        combo.AddItem("One");
        combo.AddItem("Two");
        return (bridge, host, win, combo);
    }

    [Fact]
    public void CloseDropDown_ClosesAnOpenList_AndReportsWhetherItDid()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, IUiWindow win, IComboBox combo) = Create(nativeUi: true);
        using (bridge)
        using (host)
        using (win)
        {
            SimulatedNativeBridge.SimulatedNativeUiControl native = bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)combo).NativeControlHandle)!;

            Assert.False(combo.CloseDropDown());
            native.ComboDropDownOpen = true;
            Assert.True(combo.CloseDropDown());
            Assert.False(native.ComboDropDownOpen);
            Assert.False(combo.IsDropDownOpen);
            Assert.False(combo.CloseDropDown());

            combo.Destroy();
            Assert.Throws<ObjectDisposedException>(() => combo.CloseDropDown());
        }
    }

    [Fact]
    public void DropDownHeight_ReadsAndWritesTheNativeHeight()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, IUiWindow win, IComboBox combo) = Create(nativeUi: true);
        using (bridge)
        using (host)
        using (win)
        {
            SimulatedNativeBridge.SimulatedNativeUiControl native = bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)combo).NativeControlHandle)!;

            Assert.Equal(100, combo.DropDownHeight);
            combo.DropDownHeight = 250;
            Assert.Equal(250, native.ComboDropHeight);
            Assert.Equal(250, combo.DropDownHeight);

            Assert.Throws<ArgumentOutOfRangeException>(() => combo.DropDownHeight = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => combo.DropDownHeight = -1);
            Assert.Equal(250, native.ComboDropHeight);

            combo.Destroy();
            Assert.Throws<ObjectDisposedException>(() => combo.DropDownHeight);
            Assert.Throws<ObjectDisposedException>(() => combo.DropDownHeight = 120);
        }
    }

    [Fact]
    public void WithoutANativeControl_CloseIsFalse_HeightIsZero_AndSetsAreIgnored()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, IUiWindow win, IComboBox combo) = Create(nativeUi: false);
        using (bridge)
        using (host)
        using (win)
        {
            Assert.Equal(nint.Zero, ((UiControlNode)combo).NativeControlHandle);
            Assert.False(combo.CloseDropDown());
            Assert.Equal(0, combo.DropDownHeight);
            combo.DropDownHeight = 180;
            Assert.Equal(0, combo.DropDownHeight);
            Assert.Throws<ArgumentOutOfRangeException>(() => combo.DropDownHeight = 0);
        }
    }

    private static nint s_control;
    private static int s_value;
    private static NmStatus s_status;
    private static int s_calls;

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
    private static unsafe NmStatus MockOut(void* ctrl, int* outValue)
    {
        s_calls++;
        s_control = (nint)ctrl;
        *outValue = s_value;
        return s_status;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSet(void* ctrl, int value)
    {
        s_calls++;
        s_control = (nint)ctrl;
        s_value = value;
        return s_status;
    }

    private static unsafe NativeShimBridge CreateShimBridge(NmAbiTable* table)
    {
        table->StructSize = (uint)sizeof(NmAbiTable);
        table->AbiVersion = NativeShimConstants.AbiVersion;
        table->GetHostInfo = &MockGetHostInfo;
        return new NativeShimBridge((nint)table);
    }

    [Fact]
    public unsafe void NativeShimBridge_Close_UsesTheExport_AndTreatsFailuresAsNotClosed()
    {
        NmAbiTable table = default;
        using NativeShimBridge bridge = CreateShimBridge(&table);

        // No shim DLL in the test process: like a shim without the export.
        Assert.False(bridge.TryCloseNativeUiComboBoxDropDown(0x1000));

        bridge.ComboBoxCloseDropDownOverride = &MockOut;
        s_status = NmStatus.Ok;
        s_value = 1;
        Assert.True(bridge.TryCloseNativeUiComboBoxDropDown(0x1000));
        Assert.Equal(0x1000, s_control);

        s_value = 0;
        Assert.False(bridge.TryCloseNativeUiComboBoxDropDown(0x2000));
        Assert.Equal(0x2000, s_control);

        s_value = 1;
        s_status = NmStatus.ErrGameException;
        Assert.False(bridge.TryCloseNativeUiComboBoxDropDown(0x1000));

        s_calls = 0;
        s_status = NmStatus.Ok;
        Assert.False(bridge.TryCloseNativeUiComboBoxDropDown(nint.Zero));
        Assert.Equal(0, s_calls);
    }

    [Fact]
    public unsafe void NativeShimBridge_DropHeight_UsesTheExports_AndTreatsFailuresAsUnknown()
    {
        NmAbiTable table = default;
        using NativeShimBridge bridge = CreateShimBridge(&table);

        Assert.False(bridge.TryGetNativeUiComboBoxDropHeight(0x1000, out int height));
        Assert.Equal(0, height);
        Assert.False(bridge.TrySetNativeUiComboBoxDropHeight(0x1000, 120));

        bridge.ComboBoxGetDropHeightOverride = &MockOut;
        bridge.ComboBoxSetDropHeightOverride = &MockSet;
        s_status = NmStatus.Ok;
        s_value = 140;
        Assert.True(bridge.TryGetNativeUiComboBoxDropHeight(0x1000, out height));
        Assert.Equal(140, height);
        Assert.Equal(0x1000, s_control);

        Assert.True(bridge.TrySetNativeUiComboBoxDropHeight(0x2000, 260));
        Assert.Equal(260, s_value);
        Assert.Equal(0x2000, s_control);

        s_status = NmStatus.ErrGameException;
        Assert.False(bridge.TryGetNativeUiComboBoxDropHeight(0x1000, out height));
        Assert.Equal(0, height);
        Assert.False(bridge.TrySetNativeUiComboBoxDropHeight(0x1000, 120));

        s_calls = 0;
        s_status = NmStatus.Ok;
        Assert.False(bridge.TryGetNativeUiComboBoxDropHeight(nint.Zero, out height));
        Assert.False(bridge.TrySetNativeUiComboBoxDropHeight(nint.Zero, 120));
        Assert.False(bridge.TrySetNativeUiComboBoxDropHeight(0x1000, 0));
        Assert.Equal(0, s_calls);
    }

    // What a mod sees on a host built before these members: the SDK defaults. Every other member throws.
    [Fact]
    public void SdkDefaultsWhenTheHostLacksTheMembers()
    {
        IComboBox old = OldHostComboBox.Create();
        Assert.False(old.CloseDropDown());
        Assert.Equal(0, old.DropDownHeight);
        old.DropDownHeight = 120;
        Assert.Equal(0, old.DropDownHeight);
        Assert.Throws<ArgumentOutOfRangeException>(() => old.DropDownHeight = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => old.DropDownHeight = -5);
    }

    // A type compiled before these members existed: it implements only the abstract interface members (each throws),
    // so the default interface members run their SDK bodies. DispatchProxy can't stand in: it also overrides defaults.
    private static class OldHostComboBox
    {
        public static IComboBox Create()
        {
            var module = System.Reflection.Emit.AssemblyBuilder
                .DefineDynamicAssembly(new AssemblyName("OldHostComboBox"), System.Reflection.Emit.AssemblyBuilderAccess.Run)
                .DefineDynamicModule("OldHostComboBox");
            var type = module.DefineType("OldHostComboBox", TypeAttributes.Public | TypeAttributes.Sealed);
            ConstructorInfo notSupported = typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!;
            foreach (Type iface in typeof(IComboBox).GetInterfaces().Append(typeof(IComboBox)))
            {
                type.AddInterfaceImplementation(iface);
                foreach (MethodInfo m in iface.GetMethods().Where(m => m.IsAbstract))
                {
                    var impl = type.DefineMethod(
                        iface.FullName + "." + m.Name,
                        MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                        m.ReturnType,
                        [.. m.GetParameters().Select(p => p.ParameterType)]);
                    if (m.IsGenericMethodDefinition)
                    {
                        _ = impl.DefineGenericParameters([.. m.GetGenericArguments().Select(a => a.Name)]);
                    }

                    var il = impl.GetILGenerator();
                    il.Emit(System.Reflection.Emit.OpCodes.Newobj, notSupported);
                    il.Emit(System.Reflection.Emit.OpCodes.Throw);
                    type.DefineMethodOverride(impl, m);
                }
            }

            return (IComboBox)Activator.CreateInstance(type.CreateType())!;
        }
    }
}
