using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Raw;
using Xunit;

// The HookOriginal members are interface defaults, so these tests must call through IRawMemory.
#pragma warning disable CA1859

namespace LocalExile.Client.Tests;

/// <summary>
/// <see cref="HookOriginal"/> must hold the original function before the detour goes live: a game thread can enter
/// the detour while the install call is still running.
/// </summary>
[Collection("NativeEntryPointSerial")]
public sealed class HookOriginalTests
{
    private const string Symbol = "frame.state_stack_pass_a_hook";

    [Fact]
    public void HookOriginal_StartsZeroed_IsPointerAligned_AndDisposeIsIdempotent()
    {
        var original = new HookOriginal();
        nint slot = original.SlotAddress;
        Assert.Equal(nint.Zero, original.Value);
        Assert.NotEqual(nint.Zero, slot);
        Assert.Equal(0, slot % IntPtr.Size);
        Assert.False(original.IsDisposed);

        original.Dispose();
        original.Dispose();
        Assert.True(original.IsDisposed);
        Assert.Equal(slot, original.SlotAddress);
    }

    [Fact]
    public void SimulatedInlineHook_PublishesOriginalBeforeDetourIsLive()
    {
        using var bridge = new SimulatedNativeBridge();
        IRawMemory raw = new RawMemoryService(null!, bridge);
        using var original = new HookOriginal();
        nint seenWhenLive = 0;
        bridge.OnRawHookLive = (_, _) => seenWhenLive = original.Value;

        using IDisposable hook = raw.InstallHook(Symbol, 0x9999, original);

        Assert.True(bridge.ResolveSymbol(Symbol, out _, out nint target));
        Assert.Equal(target, seenWhenLive);
        Assert.Equal(target, original.Value);
        Assert.Equal(1, bridge.ActiveHookCount);
    }

    [Fact]
    public void SimulatedAddressHooks_PublishOriginalBeforeDetourIsLive()
    {
        using var bridge = new SimulatedNativeBridge();
        nint codeBuf = bridge.AllocateSimulatedMemory(16);
        bridge.WriteMemory(codeBuf, new byte[] { 0x48, 0x89, 0x5C, 0x24, 0x08 });
        IRawMemory raw = new RawMemoryService(null!, bridge);

        using (var orig1 = new HookOriginal())
        {
            nint seenWhenLive = 0;
            bridge.OnRawHookLive = (_, _) => seenWhenLive = orig1.Value;
            using IDisposable hook = raw.InstallHook(codeBuf, "48 89 5C 24 ??", 0x9999, orig1);
            Assert.Equal(codeBuf, seenWhenLive);
            Assert.Equal(codeBuf, orig1.Value);
            Assert.Equal(1, bridge.ActiveHookCount);
        }

        using (var orig2 = new HookOriginal())
        {
            nint seenWhenLive = 0;
            bridge.OnRawHookLive = (_, _) => seenWhenLive = orig2.Value;
            using IDisposable hook = raw.InstallHookAt(codeBuf, "48 89 5C 24 ??", 0x8888, orig2);
            Assert.Equal(codeBuf, seenWhenLive);
            Assert.Equal(codeBuf, orig2.Value);
            Assert.Equal(1, bridge.ActiveHookCount);
        }
    }

    [Fact]
    public void SimulatedVtableHook_PublishesOriginalBeforeDetourIsLive()
    {
        using var bridge = new SimulatedNativeBridge();
        IRawMemory raw = new RawMemoryService(null!, bridge);
        using var original = new HookOriginal();
        nint seenWhenLive = 0;
        bridge.OnRawHookLive = (_, _) => seenWhenLive = original.Value;

        using IDisposable hook = raw.InstallVtableHook(0x10000, 3, 0x9999, original);

        Assert.Equal((nint)(0x10000 + (3 * 8)), seenWhenLive);
        Assert.Equal(seenWhenLive, original.Value);
    }

    [Fact]
    public unsafe void NativeShimBridge_HandsTheHookOriginalSlotItselfToTheShim()
    {
        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.InstallInlineHook = &MockInstallInlineHook;
        table.InstallInlineHookAt = &MockInstallInlineHookAt;
        table.InstallVtableHook = &MockInstallVtableHook;
        table.RemoveHook = &MockRemoveHook;
        var bridge = new NativeShimBridge((nint)(&table));
        IRawMemory raw = new RawMemoryService(null!, bridge);

        using (var inline = new HookOriginal())
        {
            s_probeSlot = inline.SlotAddress;
            s_seenWhenLive = 0;
            using (raw.InstallHook(Symbol, 0x9999, inline))
            {
                Assert.Equal(InlineTrampoline, s_seenWhenLive);
                Assert.Equal(InlineTrampoline, inline.Value);
            }
        }

        using (var addrHook = new HookOriginal())
        {
            s_probeSlot = addrHook.SlotAddress;
            s_seenWhenLive = 0;
            using (raw.InstallHook((nint)0x1000_1234, "48 89 5C 24", 0x9999, addrHook))
            {
                Assert.Equal(AddressTrampoline, s_seenWhenLive);
                Assert.Equal(AddressTrampoline, addrHook.Value);
            }
        }

        using (var addrHookAt = new HookOriginal())
        {
            s_probeSlot = addrHookAt.SlotAddress;
            s_seenWhenLive = 0;
            using (raw.InstallHookAt((nint)0x1000_1234, "48 89 5C 24", 0x9999, addrHookAt))
            {
                Assert.Equal(AddressTrampoline, s_seenWhenLive);
                Assert.Equal(AddressTrampoline, addrHookAt.Value);
            }
        }

        using (var vtable = new HookOriginal())
        {
            s_probeSlot = vtable.SlotAddress;
            s_seenWhenLive = 0;
            using (raw.InstallVtableHook(0x10000, 3, 0x9999, vtable))
            {
                Assert.Equal(VtableOriginal, s_seenWhenLive);
                Assert.Equal(VtableOriginal, vtable.Value);
            }
        }
    }

    [Fact]
    public async Task ModHook_SeesOriginalWhenLive_AndSlotIsRetiredOnUnloadAfterTheHook()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        var mod = new HookOriginalMod();
        bridge.OnRawHookLive = (_, _) => mod.SeenWhenLive = mod.Original.Value;
        var manifest = new ClientModManifest("hook-original", "Hook Original", "1.0.0", RawAccess: true, RawAccessJustification: "Unit test raw hook");
        host.Loader.LoadInProcessMod(manifest, mod);

        Assert.True(bridge.ResolveSymbol(Symbol, out _, out nint target));
        Assert.Equal(target, mod.SeenWhenLive);
        Assert.Equal(1, bridge.ActiveHookCount);
        Assert.False(mod.Original.IsDisposed);

        await host.Loader.UnloadModAsync("hook-original");

        Assert.Equal(0, bridge.ActiveHookCount);
        Assert.True(mod.Original.IsDisposed);
        Assert.Equal(target, mod.Original.Value);
    }

    [Fact]
    public void ScopedRawMemory_TracksSlotBeforeHook_SoLifoUnloadRemovesTheHookFirst()
    {
        using var bridge = new SimulatedNativeBridge();
        nint codeBuf = bridge.AllocateSimulatedMemory(16);
        bridge.WriteMemory(codeBuf, new byte[] { 0x48, 0x89, 0x5C, 0x24, 0x08 });
        var tracked = new List<IDisposable>();
        IRawMemory raw = new ScopedRawMemory(new RawMemoryService(null!, bridge), tracked.Add);
        using var inline = new HookOriginal();
        using var vtable = new HookOriginal();
        using var addr = new HookOriginal();
        using var addrAt = new HookOriginal();

        IDisposable inlineHook = raw.InstallHook(Symbol, 0x9999, inline);
        IDisposable vtableHook = raw.InstallVtableHook(0x10000, 3, 0x9999, vtable);
        IDisposable addrHook = raw.InstallHook(codeBuf, "48 89 5C 24", 0x9999, addr);
        IDisposable addrAtHook = raw.InstallHookAt(codeBuf, "48 89 5C 24", 0x9999, addrAt);

        Assert.Equal([inline, inlineHook, vtable, vtableHook, addr, addrHook, addrAt, addrAtHook], tracked);
    }

    [Fact]
    public unsafe void Dispose_WhileHookInstalled_KeepsSlotReadable_AlsoAfterTheHookIsRemoved()
    {
        using var bridge = new SimulatedNativeBridge();
        IRawMemory raw = new RawMemoryService(null!, bridge);
        var original = new HookOriginal();
        IDisposable hook = raw.InstallHook(Symbol, 0x9999, original);
        nint slot = original.SlotAddress;
        nint value = original.Value;
        Assert.NotEqual(nint.Zero, value);

        original.Dispose();

        // The detour is still live: its slot must keep the original.
        Assert.Equal(1, bridge.ActiveHookCount);
        Assert.True(original.IsDisposed);
        Assert.Equal(slot, original.SlotAddress);
        Assert.Equal(value, original.Value);
        Assert.Throws<ObjectDisposedException>(() => raw.InstallVtableHook(0x10000, 3, 0x9999, original));

        hook.Dispose();
        hook.Dispose();

        // A game thread that entered the detour just before the unlink reads the slot after RemoveHook returned.
        Assert.Equal(0, bridge.ActiveHookCount);
        Assert.Equal(slot, original.SlotAddress);
        Assert.Equal(value, original.Value);
        Assert.Equal(value, *(nint*)slot);
    }

    [Fact]
    public unsafe void NativeShimBridge_ReusedSlot_IsNeverZeroedUnderTheOldDetour_InlineAddressOrVtable_AndFailedInstallLeavesIt()
    {
        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.InstallInlineHook = &MockInstallInlineHookReadingFirst;
        table.InstallInlineHookAt = &MockInstallInlineHookAtReadingFirst;
        table.InstallVtableHook = &MockInstallVtableHookReadingFirst;
        table.RemoveHook = &MockRemoveHook;
        var bridge = new NativeShimBridge((nint)(&table));
        IRawMemory raw = new RawMemoryService(null!, bridge);
        using var original = new HookOriginal();
        s_probeSlot = original.SlotAddress;

        s_failInstall = false;
        raw.InstallHook(Symbol, 0x9999, original).Dispose();
        Assert.Equal(InlineTrampoline, original.Value);

        // The previous hook's detour may still be running: neither a failed nor a successful re-install may clear it.
        s_failInstall = true;
        Assert.Throws<InvalidOperationException>(() => raw.InstallHook(Symbol, 0x9999, original));
        Assert.Equal(InlineTrampoline, s_seenBeforeWrite);
        Assert.Equal(InlineTrampoline, original.Value);

        s_failInstall = false;
        using (raw.InstallHook(Symbol, 0x9999, original))
        {
            Assert.Equal(InlineTrampoline, s_seenBeforeWrite);
        }

        // Same for an address-based inline hook (InstallHookAt / InstallHook(nint, ...)) reusing the slot.
        s_failInstall = true;
        Assert.Throws<InvalidOperationException>(() => raw.InstallHookAt((nint)0x1000_1234, "48 89 5C 24", 0x9999, original));
        Assert.Equal(InlineTrampoline, s_seenBeforeWrite);
        Assert.Equal(InlineTrampoline, original.Value);
        s_failInstall = false;
        using (raw.InstallHook((nint)0x1000_1234, "48 89 5C 24", 0x9999, original))
        {
            Assert.Equal(InlineTrampoline, s_seenBeforeWrite);
        }

        Assert.Equal(AddressTrampoline, original.Value);

        // Same for a vtable hook reusing the slot.
        s_failInstall = true;
        Assert.Throws<InvalidOperationException>(() => raw.InstallVtableHook(0x10000, 3, 0x9999, original));
        Assert.Equal(AddressTrampoline, s_seenBeforeWrite);
        Assert.Equal(AddressTrampoline, original.Value);
        s_failInstall = false;
        using (raw.InstallVtableHook(0x10000, 3, 0x9999, original))
        {
            Assert.Equal(AddressTrampoline, s_seenBeforeWrite);
        }

        Assert.Equal(VtableOriginal, original.Value);
    }

    [Fact]
    public void Slot_ServesOneLiveHookAtATime_AndIsReusableAfterRemovalOrFailedInstall()
    {
        using var bridge = new SimulatedNativeBridge();
        IRawMemory raw = new RawMemoryService(null!, bridge);
        using var original = new HookOriginal();

        IDisposable first = raw.InstallHook(Symbol, 0x9999, original);
        nint firstValue = original.Value;

        // A second live hook would overwrite the original the first detour still reads.
        Assert.Throws<InvalidOperationException>(() => raw.InstallVtableHook(0x10000, 3, 0x9999, original));
        Assert.Equal(1, bridge.ActiveHookCount);
        Assert.Equal(firstValue, original.Value);

        first.Dispose();
        Assert.ThrowsAny<Exception>(() => raw.InstallHook("missing.symbol_for_test", 0x9999, original));

        using IDisposable second = raw.InstallVtableHook(0x10000, 3, 0x9999, original);
        Assert.Equal((nint)(0x10000 + (3 * 8)), original.Value);
        Assert.Equal(1, bridge.ActiveHookCount);
    }

    [Fact]
    public async Task ModDisposingItsSlotInUnload_KeepsItReadableWhileAndAfterTheLoaderRemovesTheHook()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        var mod = new HookOriginalMod { DisposeOnUnload = true };
        var manifest = new ClientModManifest("hook-original-unload", "Hook Original Unload", "1.0.0", RawAccess: true, RawAccessJustification: "Unit test raw hook");
        host.Loader.LoadInProcessMod(manifest, mod);
        Assert.Equal(1, bridge.ActiveHookCount);

        await host.Loader.UnloadModAsync("hook-original-unload");

        // Unload() runs before the loader removes tracked hooks; the slot must still hold the original then and after.
        Assert.True(mod.DisposedInUnload);
        Assert.NotEqual(nint.Zero, mod.ValueAfterDisposeInUnload);
        Assert.Equal(0, bridge.ActiveHookCount);
        Assert.True(mod.Original.IsDisposed);
        Assert.Equal(mod.ValueAfterDisposeInUnload, mod.Original.Value);
    }

    [Fact]
    public void ScopedRawMemory_ReinstallingWithTheSameSlot_TracksTheSlotOnce()
    {
        using var bridge = new SimulatedNativeBridge();
        var tracked = new List<IDisposable>();
        IRawMemory raw = new ScopedRawMemory(new RawMemoryService(null!, bridge), tracked.Add);
        using var original = new HookOriginal();

        for (int i = 0; i < 5; i++)
        {
            raw.InstallHook(Symbol, 0x9999, original).Dispose();
            raw.InstallVtableHook(0x10000, 3, 0x9999, original).Dispose();
        }

        Assert.Single(tracked, d => ReferenceEquals(d, original));
        Assert.Same(original, tracked[0]);
    }

    private const nint InlineTrampoline = 0x7000_1000;
    private const nint VtableOriginal = 0x7000_2000;
    private const nint AddressTrampoline = 0x7000_3000;
    private static nint s_probeSlot;
    private static nint s_seenWhenLive;

    // Models the shim: write the out slot, then make the detour live and let a "game thread" read the mod's slot.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockInstallInlineHook(byte* symbolName, void* detourFn, void** outTrampoline, ulong* outHandle)
    {
        *outTrampoline = (void*)InlineTrampoline;
        s_seenWhenLive = *(nint*)s_probeSlot;
        *outHandle = 7;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockInstallInlineHookAt(ulong address, byte* expectedHex, void* detourFn, void** outTrampoline, ulong* outHandle)
    {
        *outTrampoline = (void*)AddressTrampoline;
        s_seenWhenLive = *(nint*)s_probeSlot;
        *outHandle = 11;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockInstallVtableHook(void* vtable, uint slotIndex, void* detourFn, void** outOriginal, ulong* outHandle)
    {
        *outOriginal = (void*)VtableOriginal;
        s_seenWhenLive = *(nint*)s_probeSlot;
        *outHandle = 8;
        return NmStatus.Ok;
    }

    private static bool s_failInstall;
    private static nint s_seenBeforeWrite;

    // Models a detour of the slot's previous hook reading it during the next install; the shim writes only on success.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockInstallInlineHookReadingFirst(byte* symbolName, void* detourFn, void** outTrampoline, ulong* outHandle)
    {
        s_seenBeforeWrite = *(nint*)s_probeSlot;
        if (s_failInstall)
        {
            return NmStatus.ErrInvalidArg;
        }

        *outTrampoline = (void*)InlineTrampoline;
        *outHandle = 9;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockInstallInlineHookAtReadingFirst(ulong address, byte* expectedHex, void* detourFn, void** outTrampoline, ulong* outHandle)
    {
        s_seenBeforeWrite = *(nint*)s_probeSlot;
        if (s_failInstall)
        {
            return NmStatus.ErrInvalidArg;
        }

        *outTrampoline = (void*)AddressTrampoline;
        *outHandle = 12;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockInstallVtableHookReadingFirst(void* vtable, uint slotIndex, void* detourFn, void** outOriginal, ulong* outHandle)
    {
        s_seenBeforeWrite = *(nint*)s_probeSlot;
        if (s_failInstall)
        {
            return NmStatus.ErrInvalidArg;
        }

        *outOriginal = (void*)VtableOriginal;
        *outHandle = 10;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockRemoveHook(ulong handle) => NmStatus.Ok;

    private sealed class HookOriginalMod : IClientMod
    {
        public HookOriginal Original { get; } = new();
        public nint SeenWhenLive { get; set; }
        public bool DisposeOnUnload { get; init; }
        public bool DisposedInUnload { get; private set; }
        public nint ValueAfterDisposeInUnload { get; private set; }

        public void Load(IClientContext context) =>
            context.Raw.InstallHook(Symbol, 0x9999, Original);

        public void Unload()
        {
            if (DisposeOnUnload)
            {
                Original.Dispose();
                DisposedInUnload = Original.IsDisposed;
                ValueAfterDisposeInUnload = Original.Value;
            }
        }
    }
}
