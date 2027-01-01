using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using Xunit;

namespace LocalExile.Client.Host.Tests;

public sealed class AtlasWidgetServiceTests
{
    [Fact]
    public void HostDoesNotAdvertiseWidgetsInReleased181()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "NativeMods.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var source = File.ReadAllLines(Path.Combine(root.FullName, "src", "LocalExile.Client.Host", "ClientHostRuntime.cs"));
        int property = Array.FindIndex(source, line => line.Contains("public AtlasWidgetService AtlasWidgets", StringComparison.Ordinal));
        Assert.True(property > 0);
        Assert.DoesNotContain("1.7.2+", source[property - 1], StringComparison.Ordinal);
        Assert.DoesNotContain("1.8.1+", source[property - 1], StringComparison.Ordinal);
    }

    [Fact]
    public void WidgetGuideRangeExcludesReleased181()
    {
        Assert.Equal(SdkVersion.Parsed > new Version(1, 8, 1) && SdkVersion.Parsed < new Version(2, 0, 0),
            SdkVersion.IsCompatible(">1.8.1 <2.0.0"));
    }

    [Fact]
    public void SimulatedClickSubscriptionUsesMonotonicTokenAndGuardsDispose()
    {
        using var bridge = new SimulatedNativeBridge();
        uint id = bridge.RegisterAtlasWidget(
            AtlasWidgetKind.Beacon, "B", null, "tip", null, 0, 1, false, 0f, 0f);
        Assert.NotEqual(0u, id);

        int hits = 0;
        Action<uint> shared = _ => hits++;
        var first = bridge.RegisterAtlasWidgetClickCallback(shared);
        var second = bridge.RegisterAtlasWidgetClickCallback(shared);

        first.Dispose(); // stale subscription with same delegate must NOT clear newer subscription
        Assert.True(bridge.SimulateAtlasWidgetClick(id));
        Assert.Equal(1, hits);

        second.Dispose();
        Assert.False(bridge.SimulateAtlasWidgetClick(id));
        Assert.Equal(1, hits);

        bridge.Dispose();
        using var afterDispose = bridge.RegisterAtlasWidgetClickCallback(shared);
        Assert.False(bridge.SimulateAtlasWidgetClick(id));
    }

    private sealed class WidgetMod : IClientMod
    {
        public IAtlasWidgetService Widgets { get; private set; } = null!;
        public Action? OnUnload { get; set; }
        public void Load(IClientContext context) => Widgets = context.Game.AtlasWidgets;
        public void Unload() => OnUnload?.Invoke();
    }

    private sealed class DroppingService(IAtlasWidgetService inner, SimulatedNativeBridge bridge) : IAtlasWidgetService
    {
        public bool IsAvailable => inner.IsAvailable;
        public Action? CopiedClick { get; private set; }
        public IAtlasWidgetHandle RegisterBeacon(AtlasBeaconOptions options)
        {
            CopiedClick = options.OnClick;
            var handle = inner.RegisterBeacon(options);
            bridge.EnableSimulatedAtlasWidgets = false;
            return handle;
        }
        public IAtlasWidgetHandle RegisterCounter(AtlasCounterOptions options) => inner.RegisterCounter(options);
    }

    [Fact]
    public async Task ReadinessLossStillTracksBeaconAndRevokesCopiedClickOnUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        var mod = new WidgetMod();
        var manifest = new ClientModManifest("widgets", "Widgets", "1.0.0");
        var owner = host.Loader.LoadInProcessMod(manifest, mod);
        var service = new DroppingService(host.AtlasWidgets, bridge);
        var scoped = new ScopedGameServices.TrackedAtlasWidgetService(service, host.Loader, owner,
            handle => ClientModLoader.TrackModDisposable(owner, handle));
        int calls = 0;
        var beacon = scoped.RegisterBeacon(new AtlasBeaconOptions("A", "B", OnClick: () => calls++));
        Assert.False(beacon.IsRegistered);
        Assert.Contains(beacon, owner.TrackedDisposables);
        bridge.EnableSimulatedAtlasWidgets = true;
        beacon.UpdateBeacon(new AtlasBeaconOptions("C", "D", OnClick: () => calls++));
        mod.OnUnload = () => bridge.SimulateAtlasWidgetClick(beacon.WidgetId);
        await host.Loader.UnloadModAsync("widgets");
        Assert.Empty(bridge.GetSimulatedAtlasWidgets());
        host.Loader.LoadInProcessMod(manifest, new WidgetMod());
        service.CopiedClick!();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UnloadDrainsAdmittedBeaconBeforeCleanupAndFaultStaysWithOwner()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        var manifest = new ClientModManifest("widgets", "Widgets", "1.0.0");
        var mod = new WidgetMod();
        var owner = host.Loader.LoadInProcessMod(manifest, mod);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var unloaded = new ManualResetEventSlim();
        mod.OnUnload = unloaded.Set;
        var beacon = mod.Widgets.RegisterBeacon(new AtlasBeaconOptions("A", "B", OnClick: () =>
        {
            entered.Set();
            resume.Wait(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("old click");
        }));
        var click = Task.Run(() => bridge.SimulateAtlasWidgetClick(beacon.WidgetId));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var unload = Task.Run(() => host.Loader.UnloadModAsync("widgets"));
        LoadedClientMod replacement;
        try
        {
            Assert.True(SpinWait.SpinUntil(() => owner.IsUnloading, TimeSpan.FromSeconds(5)));
            replacement = host.Loader.LoadInProcessMod(manifest, new WidgetMod());
            Assert.False(unloaded.IsSet);
        }
        finally { resume.Set(); }
        await Task.WhenAll(click, unload);
        Assert.True(unloaded.IsSet);
        Assert.Equal(1, owner.FaultCount);
        Assert.Equal(0, replacement.FaultCount);
    }

    [Fact]
    public async Task ScopedWidgetsTrackOnlyLiveRegistrationsUntilUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        var mod = new WidgetMod();
        var loaded = host.Loader.LoadInProcessMod(new ClientModManifest("widgets", "Widgets", "1.0.0"), mod);
        int baseline = loaded.TrackedDisposables.Count;
        for (int i = 0; i < 5000; ++i)
        {
            using var counter = mod.Widgets.RegisterCounter(new AtlasCounterOptions("1"));
            Assert.True(counter.IsRegistered);
            mod.Widgets.RegisterBeacon(new AtlasBeaconOptions("A", "B")).Unregister();
        }
        Assert.Equal(baseline, loaded.TrackedDisposables.Count);
        for (int i = 0; i < 128; ++i)
            Assert.True(mod.Widgets.RegisterCounter(new AtlasCounterOptions("2")).IsRegistered);
        Assert.False(mod.Widgets.RegisterBeacon(new AtlasBeaconOptions("A", "B")).IsRegistered);
        Assert.Equal(baseline + 128, loaded.TrackedDisposables.Count);
        await host.Loader.UnloadModAsync("widgets");
        Assert.Empty(bridge.GetSimulatedAtlasWidgets());
    }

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
            OffsetY: 85f));

        Assert.True(beacon.IsRegistered);
        Assert.Equal(AtlasWidgetKind.Beacon, beacon.Kind);
        Assert.True(counter.IsRegistered);
        Assert.Equal(AtlasWidgetKind.Counter, counter.Kind);
        Assert.Equal(2, bridge.GetSimulatedAtlasWidgets().Count);

        Assert.True(bridge.SimulateAtlasWidgetClick(beacon.WidgetId));
        Assert.False(bridge.SimulateAtlasWidgetClick(counter.WidgetId));
        Assert.Equal(1, beaconClicks);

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
            OffsetY: 90f));

        IReadOnlyList<SimulatedNativeBridge.SimulatedAtlasWidget> snapshot = bridge.GetSimulatedAtlasWidgets();
        Assert.Equal(4, snapshot[0].Progress);
        Assert.True(snapshot[0].IsActive);
        Assert.Equal("8/15", snapshot[1].Text);
        Assert.Equal(90f, snapshot[1].OffsetY);

        Assert.True(bridge.SimulateAtlasWidgetClick(beacon.WidgetId));
        Assert.False(bridge.SimulateAtlasWidgetClick(counter.WidgetId));
        Assert.Equal(11, beaconClicks);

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
    public void DelayedDisposePreservesReplacementWidgetAndCallback()
    {
        var bridge = new SimulatedNativeBridge();
        var old = new AtlasWidgetService(bridge);
        using var stale = old.RegisterCounter(new AtlasCounterOptions("old"));
        bridge.ClearAtlasWidgets();
        using var replacement = new AtlasWidgetService(bridge);
        int clicks = 0;
        using var beacon = replacement.RegisterBeacon(new AtlasBeaconOptions("A", "B", OnClick: () => clicks++));

        old.Dispose();
        stale.Unregister();

        Assert.Equal(beacon.WidgetId, Assert.Single(bridge.GetSimulatedAtlasWidgets()).WidgetId);
        Assert.True(bridge.SimulateAtlasWidgetClick(beacon.WidgetId));
        Assert.Equal(1, clicks);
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
    public void NullAtlasWidgetHandleRejectsWrongKindUpdates()
    {
        using IAtlasWidgetHandle nullBeacon = NullAtlasWidgetService.Instance.RegisterBeacon(new AtlasBeaconOptions("A", "B"));
        using IAtlasWidgetHandle nullCounter = NullAtlasWidgetService.Instance.RegisterCounter(new AtlasCounterOptions("1/2"));

        // Matching-kind updates are safe no-ops; mismatched-kind updates throw InvalidOperationException.
        nullBeacon.UpdateBeacon(new AtlasBeaconOptions("A2", "B2"));
        nullCounter.UpdateCounter(new AtlasCounterOptions("2/2"));
        Assert.Throws<InvalidOperationException>(() => nullBeacon.UpdateCounter(new AtlasCounterOptions("x")));
        Assert.Throws<InvalidOperationException>(() => nullCounter.UpdateBeacon(new AtlasBeaconOptions("x", "y")));
    }

    [Fact]
    public void SimulatedBridgeTruncatesMultiByteUtf8OnCodePointBoundaries()
    {
        var bridge = new SimulatedNativeBridge();
        // 3-byte UTF-8 char ('\u6F22' = 0xE6 0xBC 0xA2): 21 chars = 63 bytes, 22 chars = 66 bytes.
        // Prepend 1 ASCII byte so the 63-byte cap lands inside the 21st 3-byte char (1 + 20*3 = 61 bytes).
        string longTitle = "A" + new string('\u6F22', 30);
        // 4-byte UTF-8 surrogate pair ("\U0001F525" = 0xF0 0x9F 0x94 0xA5): 1 + 15*4 = 61 bytes <= 63.
        string longText = "B" + string.Concat(Enumerable.Repeat("\U0001F525", 25));
        // 255-byte cap: 2 ASCII + 84 * 3-byte = 254 bytes <= 255; next char would reach 257.
        string longTooltip = "CD" + new string('\u6F22', 100);
        // 255-byte cap with 4-byte emoji: 1 ASCII + 63 * 4-byte = 253 bytes <= 255; next emoji would reach 257.
        string longActiveTooltip = "E" + string.Concat(Enumerable.Repeat("\U0001F525", 80));

        uint id = bridge.RegisterAtlasWidget(
            AtlasWidgetKind.Beacon,
            longTitle,
            longText,
            longTooltip,
            longActiveTooltip,
            1,
            4,
            true,
            0f,
            0f);
        Assert.NotEqual(0u, id);

        SimulatedNativeBridge.SimulatedAtlasWidget w = Assert.Single(bridge.GetSimulatedAtlasWidgets());
        Assert.Equal("A" + new string('\u6F22', 20), w.Title);
        Assert.Equal(61, System.Text.Encoding.UTF8.GetByteCount(w.Title));
        Assert.Equal("B" + string.Concat(Enumerable.Repeat("\U0001F525", 15)), w.Text);
        Assert.Equal(61, System.Text.Encoding.UTF8.GetByteCount(w.Text));
        Assert.Equal("CD" + new string('\u6F22', 84), w.Tooltip);
        Assert.Equal(254, System.Text.Encoding.UTF8.GetByteCount(w.Tooltip));
        Assert.Equal("E" + string.Concat(Enumerable.Repeat("\U0001F525", 63)), w.ActiveTooltip);
        Assert.Equal(253, System.Text.Encoding.UTF8.GetByteCount(w.ActiveTooltip));
        Assert.DoesNotContain('\uFFFD', w.Title);
        Assert.DoesNotContain('\uFFFD', w.Text);
        Assert.DoesNotContain('\uFFFD', w.Tooltip);
        Assert.DoesNotContain('\uFFFD', w.ActiveTooltip);

        // Update path enforces the same limits.
        Assert.True(bridge.UpdateAtlasWidget(
            id,
            AtlasWidgetKind.Beacon,
            longTitle,
            longText,
            longTooltip,
            longActiveTooltip,
            2,
            4,
            false,
            1f,
            2f));
        SimulatedNativeBridge.SimulatedAtlasWidget updated = Assert.Single(bridge.GetSimulatedAtlasWidgets());
        Assert.Equal(61, System.Text.Encoding.UTF8.GetByteCount(updated.Title));
        Assert.Equal(253, System.Text.Encoding.UTF8.GetByteCount(updated.ActiveTooltip));
    }

    [Fact]
    public void SimulatedBridgeEnforcesMaxWidgetCap()
    {
        var bridge = new SimulatedNativeBridge();
        var ids = new List<uint>(32);
        for (int i = 0; i < 128; i++)
        {
            uint id = bridge.RegisterAtlasWidget(
                AtlasWidgetKind.Counter,
                title: null,
                text: $"{i}/128",
                tooltip: null,
                activeTooltip: null,
                progress: 0,
                maxProgress: 0,
                isActive: false,
                offsetX: 0f,
                offsetY: 0f);
            Assert.NotEqual(0u, id);
            ids.Add(id);
        }

        // 129th registration must fail (mirrors native kMaxRegisteredAtlasWidgets = 128).
        uint overflow = bridge.RegisterAtlasWidget(
            AtlasWidgetKind.Counter,
            title: null,
            text: "129/128",
            tooltip: null,
            activeTooltip: null,
            progress: 0,
            maxProgress: 0,
            isActive: false,
            offsetX: 0f,
            offsetY: 0f);
        Assert.Equal(0u, overflow);
        Assert.Equal(128, bridge.GetSimulatedAtlasWidgets().Count);

        // Unregistering one frees a slot.
        Assert.True(bridge.UnregisterAtlasWidget(ids[0]));
        uint replacement = bridge.RegisterAtlasWidget(
            AtlasWidgetKind.Counter,
            title: null,
            text: "replacement",
            tooltip: null,
            activeTooltip: null,
            progress: 0,
            maxProgress: 0,
            isActive: false,
            offsetX: 0f,
            offsetY: 0f);
        Assert.NotEqual(0u, replacement);
        Assert.Equal(128, bridge.GetSimulatedAtlasWidgets().Count);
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
