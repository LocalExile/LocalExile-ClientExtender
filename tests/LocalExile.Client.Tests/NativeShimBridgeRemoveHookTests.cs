using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed unsafe class NativeShimBridgeRemoveHookTests
{
    private static delegate* unmanaged[Cdecl]<NmHookContext*, void*, void> s_capturedCallback;
    private static void* s_capturedUserData;
    private static NmStatus s_nextRemoveStatus;
    private static int s_removeHookCalls;
    private static ulong s_lastRemovedHandle;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockGetHostInfo(NmHostInfo* outInfo)
    {
        if (outInfo is null)
        {
            return NmStatus.ErrInvalidArg;
        }

        *outInfo = default;
        outInfo->StructSize = (uint)sizeof(NmHostInfo);
        outInfo->AbiVersion = NativeShimConstants.AbiVersion;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockInstallInlineChainHook(
        ulong address,
        byte* expectedBytesHex,
        int phase,
        int priority,
        delegate* unmanaged[Cdecl]<NmHookContext*, void*, void> callback,
        void* userData,
        ulong* outHandle)
    {
        s_capturedCallback = callback;
        s_capturedUserData = userData;
        *outHandle = 42;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockRemoveHook(ulong hookHandle)
    {
        s_removeHookCalls++;
        s_lastRemovedHandle = hookHandle;
        return s_nextRemoveStatus;
    }

    [Fact]
    public void RemoveHook_WhenNativeFails_RetainsPinnedDelegateHandleUntilRemoved()
    {
        s_capturedCallback = null;
        s_capturedUserData = null;
        s_nextRemoveStatus = NmStatus.ErrAllocFailed;
        s_removeHookCalls = 0;
        s_lastRemovedHandle = 0;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        table.InstallInlineChainHook = &MockInstallInlineChainHook;
        table.RemoveHook = &MockRemoveHook;

        using var bridge = new NativeShimBridge((nint)(&table));
        int invocations = 0;
        ulong handle = bridge.InstallInlineHookChainAt(
            address: (nint)0x12345678,
            expectedBytesHex: null,
            phase: HookPhase.Pre,
            priority: 0,
            callback: _ => invocations++);

        Assert.Equal(42UL, handle);
        Assert.True(s_capturedCallback is not null);
        Assert.True(s_capturedUserData is not null);

        // Native removal fails => RemoveHook returns false, GCHandle MUST stay allocated and callable.
        Assert.False(bridge.RemoveHook(handle));
        GCHandle pinned = GCHandle.FromIntPtr((nint)s_capturedUserData);
        Assert.True(pinned.IsAllocated);

        NmHookContext ctx = default;
        ctx.TargetAddress = 0x12345678;
        s_capturedCallback(&ctx, s_capturedUserData);
        Assert.Equal(1, invocations);

        // Now native removal succeeds => RemoveHook returns true and frees the GCHandle.
        s_nextRemoveStatus = NmStatus.Ok;
        Assert.True(bridge.RemoveHook(handle));
    }

    [Fact]
    public void Dispose_WhenNativeRemoveHookFails_RetainsPinnedDelegateHandle()
    {
        s_capturedCallback = null;
        s_capturedUserData = null;
        s_nextRemoveStatus = NmStatus.ErrAllocFailed;
        s_removeHookCalls = 0;
        s_lastRemovedHandle = 0;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        table.InstallInlineChainHook = &MockInstallInlineChainHook;
        table.RemoveHook = &MockRemoveHook;

        var bridge = new NativeShimBridge((nint)(&table));
        int invocations = 0;
        ulong handle = bridge.InstallInlineHookChainAt(
            address: (nint)0x12345678,
            expectedBytesHex: null,
            phase: HookPhase.Pre,
            priority: 0,
            callback: _ => invocations++);

        try
        {
            Assert.Equal(42UL, handle);
            Assert.True(s_capturedCallback is not null);
            Assert.True(s_capturedUserData is not null);

            // Dispose attempts native RemoveHook; when it fails, the pinned GCHandle MUST stay allocated and callable.
            bridge.Dispose();
            Assert.Equal(1, s_removeHookCalls);
            Assert.Equal(handle, s_lastRemovedHandle);

            GCHandle pinned = GCHandle.FromIntPtr((nint)s_capturedUserData);
            Assert.True(pinned.IsAllocated);

            NmHookContext ctx = default;
            ctx.TargetAddress = 0x12345678;
            s_capturedCallback(&ctx, s_capturedUserData);
            Assert.Equal(1, invocations);
        }
        finally
        {
            // Clean up the retained handle so the test does not leak a GC root.
            s_nextRemoveStatus = NmStatus.Ok;
            bridge.RemoveHook(handle);
        }
    }

    [Fact]
    public void Dispose_WhenNativeRemoveHookSucceeds_RemovesHookAndFreesPinnedDelegateHandle()
    {
        s_capturedCallback = null;
        s_capturedUserData = null;
        s_nextRemoveStatus = NmStatus.Ok;
        s_removeHookCalls = 0;
        s_lastRemovedHandle = 0;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        table.InstallInlineChainHook = &MockInstallInlineChainHook;
        table.RemoveHook = &MockRemoveHook;

        var bridge = new NativeShimBridge((nint)(&table));
        (ulong handle, WeakReference weakCallback) = InstallTrackedHook(bridge);

        Assert.Equal(42UL, handle);
        Assert.True(s_capturedUserData is not null);

        bridge.Dispose();
        Assert.Equal(1, s_removeHookCalls);
        Assert.Equal(handle, s_lastRemovedHandle);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weakCallback.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ulong Handle, WeakReference WeakCallback) InstallTrackedHook(NativeShimBridge bridge)
    {
        object marker = new();
        ulong handle = bridge.InstallInlineHookChainAt(
            address: (nint)0x12345678,
            expectedBytesHex: null,
            phase: HookPhase.Pre,
            priority: 0,
            callback: _ => GC.KeepAlive(marker));
        return (handle, new WeakReference(marker));
    }
}
