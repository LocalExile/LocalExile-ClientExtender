using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using Xunit;

namespace LocalExile.Client.Host.Tests;

public sealed class AtlasWidgetServiceTests
{
    [Fact]
    public void StartsWithZeroWidgetsRegistered()
    {
        var bridge = new SimulatedNativeBridge();
        using var service = new AtlasWidgetService(bridge);

        Assert.True(service.IsAvailable);
        Assert.Empty(bridge.GetSimulatedAtlasWidgets());
        Assert.False(bridge.SimulateAtlasWidgetClick(1));
    }

    [Fact]
    public void RegisterUpdateClickAndDisposeBeaconAndCounter()
    {
        var bridge = new SimulatedNativeBridge();
        using var service = new AtlasWidgetService(bridge);

        int beaconClicks = 0;
        int counterClicks = 0;

        using IAtlasWidgetHandle beacon = service.RegisterBeacon(new AtlasBeaconOptions(
            Title: "Shaper Beacon",
            Tooltip: "Witness Shaper Guardians",
            ActiveTooltip: "Active: Shaper witnessing maps",
            Progress: 2,
            MaxProgress: 4,
            IsActive: false,
            OffsetX: -120f,
            OffsetY: 10f,
            OnClick: () => beaconClicks++));

        using IAtlasWidgetHandle counter = service.RegisterCounter(new AtlasCounterOptions(
            Text: "7/15",
            Tooltip: "Custom Atlas Milestones",
            OffsetX: 0f,
            OffsetY: 85f,
            OnClick: () => counterClicks++));

        Assert.True(beacon.IsRegistered);
        Assert.Equal(AtlasWidgetKind.Beacon, beacon.Kind);
        Assert.True(counter.IsRegistered);
        Assert.Equal(AtlasWidgetKind.Counter, counter.Kind);
        Assert.Equal(2, bridge.GetSimulatedAtlasWidgets().Count);

        Assert.True(bridge.SimulateAtlasWidgetClick(beacon.WidgetId));
        Assert.True(bridge.SimulateAtlasWidgetClick(counter.WidgetId));
        Assert.Equal(1, beaconClicks);
        Assert.Equal(1, counterClicks);

        beacon.UpdateBeacon(new AtlasBeaconOptions(
            Title: "Shaper Beacon",
            Tooltip: "Witness Shaper Guardians",
            ActiveTooltip: "Active: Ready!",
            Progress: 4,
            MaxProgress: 4,
            IsActive: true,
            OffsetX: -120f,
            OffsetY: 10f,
            OnClick: () => beaconClicks += 10));

        counter.UpdateCounter(new AtlasCounterOptions(
            Text: "8/15",
            Tooltip: "Updated Milestones",
            OffsetX: 0f,
            OffsetY: 90f,
            OnClick: () => counterClicks += 10));

        IReadOnlyList<SimulatedNativeBridge.SimulatedAtlasWidget> snapshot = bridge.GetSimulatedAtlasWidgets();
        Assert.Equal(4, snapshot[0].Progress);
        Assert.True(snapshot[0].IsActive);
        Assert.Equal("8/15", snapshot[1].Text);
        Assert.Equal(90f, snapshot[1].OffsetY);

        Assert.True(bridge.SimulateAtlasWidgetClick(beacon.WidgetId));
        Assert.True(bridge.SimulateAtlasWidgetClick(counter.WidgetId));
        Assert.Equal(11, beaconClicks);
        Assert.Equal(11, counterClicks);

        // Wrong kind update throws.
        Assert.Throws<InvalidOperationException>(() => beacon.UpdateCounter(new AtlasCounterOptions("x")));
        Assert.Throws<InvalidOperationException>(() => counter.UpdateBeacon(new AtlasBeaconOptions("x", "y")));

        beacon.Unregister();
        Assert.False(beacon.IsRegistered);
        Assert.Equal(0u, beacon.WidgetId);
        Assert.Single(bridge.GetSimulatedAtlasWidgets());
    }

    [Fact]
    public void RejectsNonFiniteOffsetsAndSwallowsCallbackExceptions()
    {
        var bridge = new SimulatedNativeBridge();
        using var service = new AtlasWidgetService(bridge);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterBeacon(new AtlasBeaconOptions("T", "Tip", OffsetX: float.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterCounter(new AtlasCounterOptions("1/2", OffsetY: float.PositiveInfinity)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterBeacon(new AtlasBeaconOptions("T", "Tip", OffsetX: float.MaxValue)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterCounter(new AtlasCounterOptions("1/2", OffsetY: -float.MaxValue)));

        using IAtlasWidgetHandle handle = service.RegisterBeacon(new AtlasBeaconOptions(
            Title: "Boom",
            Tooltip: "Throws on click",
            OnClick: () => throw new InvalidOperationException("mod bug")));

        // Must not throw out of DispatchClick.
        Assert.True(bridge.SimulateAtlasWidgetClick(handle.WidgetId));
    }

    [Fact]
    public void DisposeClearsWidgetsAndNullFallbackWorks()
    {
        var bridge = new SimulatedNativeBridge();
        var service = new AtlasWidgetService(bridge);
        IAtlasWidgetHandle handle = service.RegisterCounter(new AtlasCounterOptions("1/1"));
        Assert.Single(bridge.GetSimulatedAtlasWidgets());

        service.Dispose();
        Assert.False(service.IsAvailable);
        Assert.False(handle.IsRegistered);
        Assert.Empty(bridge.GetSimulatedAtlasWidgets());

        // NullAtlasWidgetService safe no-op.
        Assert.False(NullAtlasWidgetService.Instance.IsAvailable);
        using IAtlasWidgetHandle nullHandle = NullAtlasWidgetService.Instance.RegisterBeacon(new AtlasBeaconOptions("A", "B"));
        Assert.Equal(0u, nullHandle.WidgetId);
        Assert.False(nullHandle.IsRegistered);
    }

    [Fact]
    public unsafe void NmAtlasWidgetDescMatchesNativeAbiOffsets()
    {
        Assert.Equal(672, sizeof(NmAtlasWidgetDesc));
        Assert.Equal(0x020, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NmAtlasWidgetDesc>(nameof(NmAtlasWidgetDesc.Title)));
        Assert.Equal(0x060, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NmAtlasWidgetDesc>(nameof(NmAtlasWidgetDesc.Tooltip)));
        Assert.Equal(0x160, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NmAtlasWidgetDesc>(nameof(NmAtlasWidgetDesc.ActiveTooltip)));
        Assert.Equal(0x260, (int)System.Runtime.InteropServices.Marshal.OffsetOf<NmAtlasWidgetDesc>(nameof(NmAtlasWidgetDesc.Text)));
    }

    [Fact]
    public void StaleAtlasWidgetClickTokenIsIgnoredAndNeverHitsNewCallback()
    {
        int oldCalls = 0;
        int newCalls = 0;

        nint oldToken = NativeShimBridge.RegisterAtlasWidgetClickTokenForTest(_ => oldCalls++);
        NativeShimBridge.UnregisterAtlasWidgetClickTokenForTest(oldToken);
        nint newToken = NativeShimBridge.RegisterAtlasWidgetClickTokenForTest(_ => newCalls++);
        try
        {
            Assert.NotEqual(oldToken, newToken);
            NativeShimBridge.DispatchAtlasWidgetClickTokenForTest(42u, oldToken);
            Assert.Equal(0, oldCalls);
            Assert.Equal(0, newCalls);

            NativeShimBridge.DispatchAtlasWidgetClickTokenForTest(42u, newToken);
            Assert.Equal(1, newCalls);
        }
        finally
        {
            NativeShimBridge.UnregisterAtlasWidgetClickTokenForTest(newToken);
        }
    }

    [Fact]
    public void NativeShimBridgeImplementsAllAtlasWidgetBridgeMethods()
    {
        var map = typeof(NativeShimBridge).GetInterfaceMap(typeof(INativeBridge));
        string[] requiredMethods =
        [
            "get_SupportsAtlasWidgets",
            nameof(INativeBridge.RegisterAtlasWidget),
            nameof(INativeBridge.UpdateAtlasWidget),
            nameof(INativeBridge.UnregisterAtlasWidget),
            nameof(INativeBridge.ClearAtlasWidgets),
            nameof(INativeBridge.RegisterAtlasWidgetClickCallback),
        ];

        foreach (string methodName in requiredMethods)
        {
            int idx = Array.FindIndex(map.InterfaceMethods, m => m.Name == methodName);
            Assert.True(idx >= 0, $"INativeBridge method {methodName} not found.");
            Assert.Equal(typeof(NativeShimBridge), map.TargetMethods[idx].DeclaringType);
        }
    }
}
