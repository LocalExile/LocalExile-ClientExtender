using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class ActionServicesTests
{
    [Fact]
    public unsafe void Abi0100IsAppendOnly()
    {
        Assert.Equal(1936, sizeof(NmAbiTable));
        Assert.Equal(16, sizeof(NmProjectilePolicy));
        Assert.Equal(80, sizeof(NmAnimationOverride));
        Assert.Equal(56, sizeof(NmActionDiagnostics));
        Assert.Equal(24, (int)Marshal.OffsetOf<NmActionDiagnostics>(nameof(NmActionDiagnostics.LifecycleInvocations)));
        string[] names = [nameof(NmAbiTable.ActionRegisterAlias), nameof(NmAbiTable.ActionUnregister),
            nameof(NmAbiTable.ActionQueryHash), nameof(NmAbiTable.ActionListRegistered), nameof(NmAbiTable.ActionSubscribeAdapter),
            nameof(NmAbiTable.ActionSetProjectilePolicy), nameof(NmAbiTable.ActionSetAnimationOverride),
            nameof(NmAbiTable.ActionClearOverride), nameof(NmAbiTable.ActionGetDiagnostics)];
        for (int i = 0; i < names.Length; i++) Assert.Equal(1800 + 8 * i, (int)Marshal.OffsetOf<NmAbiTable>(names[i]));
    }

    private sealed class ActionMod : IClientMod
    {
        public List<ActionLifecyclePhase> Phases { get; } = [];
        public void Load(IClientContext context)
        {
            Assert.Same(context.Game.Actions, context.Actions);
            Assert.False(context.Manifest.RawAccess);
            Assert.True(context.Actions.QueryAction("Pr3Arrow").IsRegistered);
            context.Actions.RegisterAlias("ModArrow", "Pr3Arrow", ActionRegistrationMode.Ranged1);
            context.Actions.RegisterAdapter("ModArrow", e => Phases.Add(e.Phase));
            context.ActionPresentation.OverrideProjectileRow("ModArrow", 8, 3);
            context.ActionPresentation.SuppressClientPredictedProjectile("ice_shot");
            context.ActionPresentation.SetAnimationOverride("ModArrow", new("Run", SpeedMultiplier: 1.5f));
        }
    }

    [Fact]
    public async Task ScopedServicesDisposeEveryLeaseOnUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        var mod = new ActionMod();
        var manifest = ClientModManifest.Parse("""
            {"id":"arrow-test","name":"Arrows","version":"1.0.0","nativeClient":{
             "actionAliases":[{"newActionId":"Pr3Arrow","baseActionId":"BurningArrow","mode":"Both"}]}}
            """);
        host.Loader.LoadInProcessMod(manifest, mod);
        foreach (var phase in Enum.GetValues<ActionLifecyclePhase>()) bridge.DispatchActionLifecycle("ModArrow", phase);
        Assert.Equal(Enum.GetValues<ActionLifecyclePhase>(), mod.Phases);
        Assert.Equal(new ActionQueryResult(45350, true), bridge.QueryAction("ModArrow"));
        Assert.Contains((ushort)45350, bridge.ListRegisteredActionHashes());
        Assert.Equal(ProjectilePolicyMode.Stock, bridge.EvalProjectilePolicy("ModArrow", 8).Mode);
        Assert.Equal(new ProjectilePresentationPolicy(ProjectilePolicyMode.OverrideRow, 8, 3), bridge.EvalProjectilePolicy("ModArrow", 9));
        Assert.Equal(ProjectilePolicyMode.SuppressClientPredicted, bridge.EvalProjectilePolicy("ice_shot", 0).Mode);
        Assert.Equal(4, bridge.EvalAnimationOverride("ModArrow")?.AnimationId);
        Assert.Equal(new ActionDiagnostics(0, 2, 1, 2, 1, 5, 1, 1, 1), bridge.GetDiagnostics());
        Assert.True((await host.Loader.UnloadModAsync(manifest.Id)).UnloadedCleanly);
        bridge.DispatchActionLifecycle("ModArrow", ActionLifecyclePhase.Create);
        Assert.Equal(5, mod.Phases.Count);
        Assert.False(bridge.QueryAction("ModArrow").IsRegistered);
        Assert.Equal(new ActionDiagnostics(0, 0, 0, 0, 0, 6, 1, 1, 1), bridge.GetDiagnostics());
    }

    private sealed class BlockingMod(ManualResetEventSlim entered, ManualResetEventSlim release) : IClientMod, IDisposable
    {
        public List<string> Events { get; } = [];
        public void Load(IClientContext context)
        {
            context.Actions.RegisterAdapter("Fireball", _ =>
            {
                Events.Add("entered");
                entered.Set();
                if (release.Wait(TimeSpan.FromSeconds(10))) Events.Add("finished");
            });
            context.ActionPresentation.SuppressClientPredictedProjectile("Fireball");
        }

        public void Unload() => Events.Add("unload");
        public void Dispose() => Events.Add("dispose");
    }

    [Fact]
    public async Task UnloadDrainsInFlightAdapterBeforeTearingDownInstance()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var mod = new BlockingMod(entered, release);
        var manifest = new ClientModManifest("blocking", "Blocking", "1.0.0");
        host.Loader.LoadInProcessMod(manifest, mod);
        var dispatch = Task.Run(() => bridge.DispatchActionLifecycle("Fireball", ActionLifecyclePhase.Create));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var unload = Task.Run(() => host.Loader.UnloadModAsync(manifest.Id));
        try
        {
            Assert.True(SpinWait.SpinUntil(() => host.Loader.GetMod(manifest.Id) is null, TimeSpan.FromSeconds(5)));
            Assert.False(unload.IsCompleted);
        }
        finally { release.Set(); }
        await Task.WhenAll(dispatch, unload).WaitAsync(TimeSpan.FromSeconds(10));
        bridge.DispatchActionLifecycle("Fireball", ActionLifecyclePhase.Create);
        Assert.Equal(["entered", "finished", "unload", "dispose"], mod.Events);
        Assert.Equal(0u, bridge.GetDiagnostics().AdaptersRegistered);
        Assert.Equal(0u, bridge.GetDiagnostics().ProjectilePolicies);
    }

    private sealed class ActionEventMod : IClientMod
    {
        public List<PlayerActionEvent> Events { get; } = [];
        public void Load(IClientContext context)
        {
            Assert.True(context.Game.Player.ActionEventsAvailable);
            context.Game.Player.ActionChanged += Events.Add;
        }
    }

    [Fact]
    public async Task ActionEventsRecordOnlyWhileAModListens()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        var started = new PlayerActionEvent(1, DateTime.UtcNow, 7, PlayerActionEventKind.Started, PlayerActionSlot.Main,
            PlayerActionOutcome.None, 100, 0x2A01, 0x1234, 0x8001);
        var ended = started with
            { Order = 2, Kind = PlayerActionEventKind.Ended, Outcome = PlayerActionOutcome.Finished };
        Assert.True(started.IsServerSequence);
        Assert.False((started with { Sequence = 0x7FFF }).IsServerSequence);

        host.TickFrame();
        bridge.SimulateActionEvent(started);
        Assert.False(bridge.RecordingActionEvents);

        // One failing listener must not hide the event from the others.
        host.Player.ActionChanged += Throw;
        var mod = new ActionEventMod();
        var manifest = new ClientModManifest("action-events", "Action events", "1.0.0");
        host.Loader.LoadInProcessMod(manifest, mod);
        host.TickFrame();
        Assert.True(bridge.RecordingActionEvents);
        Assert.Empty(mod.Events);
        bridge.SimulateActionEvent(started);
        bridge.SimulateActionEvent(ended);
        host.TickFrame();
        Assert.Equal([started, ended], mod.Events);

        host.Player.ActionChanged -= Throw;
        Assert.True((await host.Loader.UnloadModAsync(manifest.Id)).UnloadedCleanly);
        bridge.SimulateActionEvent(started);
        host.TickFrame();
        Assert.False(bridge.RecordingActionEvents);
        Assert.Equal(2, mod.Events.Count);

        static void Throw(PlayerActionEvent _) => throw new InvalidOperationException("listener");
    }

    [Fact]
    public void ActionEventsStopAtOnceForAModUnloadedPartWayThroughABatch()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        var started = new PlayerActionEvent(1, DateTime.UtcNow, 7, PlayerActionEventKind.Started, PlayerActionSlot.Main,
            PlayerActionOutcome.None, 100, 0x2A01, 0x1234, 0x8001);
        var ended = started with { Order = 2, Kind = PlayerActionEventKind.Ended };
        var manifest = new ClientModManifest("action-events", "Action events", "1.0.0");
        ActionEventMod old = new(), replacement = new();

        host.Player.ActionChanged += Replace;
        host.Loader.LoadInProcessMod(manifest, old);
        host.TickFrame();
        bridge.SimulateActionEvent(started);
        bridge.SimulateActionEvent(ended);
        host.TickFrame();
        Assert.Empty(old.Events);
        Assert.Equal([ended], replacement.Events);

        void Replace(PlayerActionEvent e)
        {
            if (e.Order != 1) return;
            Assert.True(host.Loader.UnloadModAsync(manifest.Id).IsCompletedSuccessfully);
            host.Loader.LoadInProcessMod(manifest, replacement);
        }
    }

    [Fact]
    public void DisposingPlayerOrBridgeStopsActionEvents()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Player.ActionChanged += _ => { };
        host.TickFrame();
        Assert.True(bridge.RecordingActionEvents);
        host.Player.Dispose();
        host.TickFrame();
        Assert.False(bridge.RecordingActionEvents);
        host.Dispose();

        bridge.PollActionEvents();
        bridge.SimulateActionEvent(new PlayerActionEvent(1, DateTime.UtcNow, 1, PlayerActionEventKind.Started,
            PlayerActionSlot.Main, PlayerActionOutcome.None, 1, 1, 1, 1));
        bridge.Dispose();
        Assert.False(bridge.RecordingActionEvents);
        Assert.Empty(bridge.PollActionEvents());
        Assert.False(bridge.RecordingActionEvents);
    }

    private static uint s_mockEventsLeft;
    private static ulong s_mockEventOrder;
    private static int s_mockStops;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockPollActionEvents(
        NmActionEvent* events, uint capacity, uint* count, ulong* dropped)
    {
        *count = 0;
        *dropped = 0;
        if (capacity == 0) { s_mockStops++; return NmStatus.Ok; }
        if (s_mockEventsLeft == uint.MaxValue) { *count = capacity + 1; return NmStatus.Ok; }
        for (; *count < capacity && s_mockEventsLeft > 0; s_mockEventsLeft--)
            events[(*count)++] = new NmActionEvent
            {
                Order = ++s_mockEventOrder, AgeUs = 2_000_000, EntityId = 100, Instance = 9,
                Kind = 2, Slot = 1, Outcome = 4, Stage = 3, SkillId = 0x2909, Sequence = 0x8003,
                Flags = 5, ActionTypeId = 0x4321, NextSkillId = 0x2A01,
                TargetEntityId = 55, TargetGridX = -4, TargetGridY = 6,
            };
        return NmStatus.Ok;
    }

    [Fact]
    public unsafe void NativeShimBridgeDrainsEveryPageOfActionEvents()
    {
        Assert.Equal(48, sizeof(NmActionEvent));
        lock (MockActionGate)
        {
            NmAbiTable table = new()
            {
                AbiVersion = NativeShimConstants.AbiVersion,
                StructSize = (uint)sizeof(NmAbiTable),
                ActionGetDiagnostics = &MockActionGetDiagnostics,
            };
            using var bridge = new NativeShimBridge((nint)(&table));
            Assert.False(bridge.ActionEventsAvailable);
            Assert.Empty(bridge.PollActionEvents());
            bridge.StopActionEvents();

            bridge.PollActionEventsOverride = &MockPollActionEvents;
            Assert.False(bridge.ActionEventsAvailable); // the mock hook mask has no lifecycle hooks
            (s_mockEventsLeft, s_mockEventOrder, s_mockStops) = (150, 0, 0);
            var before = DateTime.UtcNow;
            var events = bridge.PollActionEvents();
            Assert.Equal(Enumerable.Range(1, 150).Select(i => (long)i), events.Select(e => e.Order));
            Assert.InRange(events[0].TimestampUtc, before.AddSeconds(-2.1), DateTime.UtcNow.AddSeconds(-1.9));
            Assert.Equal(new PlayerActionEvent(
                1, events[0].TimestampUtc, 9, PlayerActionEventKind.Ended, PlayerActionSlot.Movement,
                PlayerActionOutcome.HandedOver, 100, 0x2909, 0x4321, 0x8003, 5, 3, 0x2A01, 55, -4, 6), events[0]);
            bridge.StopActionEvents();
            Assert.Equal(1, s_mockStops);

            s_mockEventsLeft = 1025;
            Assert.Equal(1024, bridge.PollActionEvents().Count);
            Assert.Single(bridge.PollActionEvents());
            s_mockEventsLeft = uint.MaxValue;
            Assert.Empty(bridge.PollActionEvents());
            s_mockEventsLeft = 0;
            bridge.Dispose();
            Assert.Equal(2, s_mockStops);
            Assert.Empty(bridge.PollActionEvents());
        }
    }

    [Fact]
    public async Task PayloadOnlyModLoadsBothDeclarationSourcesAndRollsBackFailures()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "files"));
            File.WriteAllText(Path.Combine(dir, "files", "rows.datpatch.json"), """
                {"modId":"arrow-test","actionAliases":[{"newActionId":"Pr3Second","baseActionId":"Pr3Arrow"}]}
                """);
            var manifest = new ClientModManifest("arrow-test", "Arrows", "1.0.0", DatPatches: ["Rows.datpatch.json"])
                { ActionAliases = [new("Pr3Arrow", "BurningArrow")] };
            host.Loader.LoadMod(manifest, dir);
            Assert.True(bridge.QueryAction("Pr3Second").IsRegistered);
            await host.Loader.UnloadModAsync(manifest.Id);
            Assert.Equal(0u, bridge.GetDiagnostics().AliasesRegistered);
            Assert.Throws<InvalidOperationException>(() => host.Loader.LoadMod(manifest with
                { ActionAliases = [new("Pr3Arrow", "Fireball"), new("IceShot", "Pr3Arrow")] }, dir));
            Assert.False(bridge.QueryAction("Pr3Arrow").IsRegistered);

            // Mods without a files/ payload directory still register aliases from datPatches under mod root.
            Directory.Delete(Path.Combine(dir, "files"), true);
            Directory.CreateDirectory(Path.Combine(dir, "patches"));
            File.WriteAllText(Path.Combine(dir, "patches", "root.datpatch.json"), """
                {"modId":"root-patch","actionAliases":[{"newActionId":"Pr3RootAlias","baseActionId":"BurningArrow"}]}
                """);
            var rootManifest = new ClientModManifest("root-patch", "Root", "1.0.0", DatPatches: ["patches/root.datpatch.json"]);
            host.Loader.LoadMod(rootManifest, dir);
            Assert.True(bridge.QueryAction("Pr3RootAlias").IsRegistered);
            await host.Loader.UnloadModAsync(rootManifest.Id);
            Assert.False(bridge.QueryAction("Pr3RootAlias").IsRegistered);

            Assert.Throws<System.Text.Json.JsonException>(() => ClientModManifest.Parse("""
                {"id":"bad","name":"Bad","version":"1.0.0","nativeClient":{"actionAliases":[null]}}
                """));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CollisionAndPolicyValidationAndStacking()
    {
        using var bridge = new SimulatedNativeBridge();
        using var alias = bridge.RegisterAlias("Alias535", "Fireball");
        Assert.Throws<InvalidOperationException>(() => bridge.RegisterAlias("Alias540", "CausticArrow"));
        Assert.Throws<InvalidOperationException>(() => bridge.RegisterAlias("IceShot", "CausticArrow"));
        Assert.Throws<InvalidOperationException>(() => bridge.RegisterAlias("Pr3Arrow", "Unknown"));
        Assert.Throws<ArgumentOutOfRangeException>(() => bridge.ActionPresentation.OverrideProjectileRow("Fireball", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => bridge.SetAnimationOverride("Fireball", new(SpeedMultiplier: float.NaN)));
        using var art = bridge.SetProjectilePolicy("IceShot", new(ProjectilePolicyMode.OverrideArtVariation, ArtVariationIndex: 1));
        using (bridge.ActionPresentation.SuppressClientPredictedProjectile("IceShot"))
            Assert.Equal(ProjectilePolicyMode.SuppressClientPredicted, bridge.EvalProjectilePolicy("IceShot", 1).Mode);
        Assert.Equal(1, bridge.EvalProjectilePolicy("IceShot", 1).ArtVariationIndex);
        Assert.Throws<InvalidOperationException>(() => bridge.RegisterAdapter("Custom59906", _ => { }));
    }

    private sealed class TestCustomControl(Action onDestroy) : ICustomUiControl
    {
        public string ControlTypeName => "ActionLifecycleTestControl";
        public void OnInitialize(IUiControl hostControl) { }
        public void OnPropertyChanged(string propertyName, string value) { }
        public void OnFrame(float deltaSeconds) { }
        public void OnDestroy() => onDestroy();
    }

    private sealed class LoadAndUnloadCallbackMod : IClientMod
    {
        public bool LoadSchedulerRan { get; private set; }
        public bool ControlDestroyed { get; private set; }
        public IActionPresentationService? Presentation { get; private set; }

        public void Load(IClientContext context)
        {
            Presentation = context.ActionPresentation;
            context.Scheduler.RunOnGameThread(() => LoadSchedulerRan = true);
            context.Game.UiControls.Register("ActionLifecycleTestControl", () => new TestCustomControl(() => ControlDestroyed = true));
        }
    }

    [Fact]
    public async Task ExecuteFaultIsolatedRunsDuringLoadAndCustomUiControlOnDestroyDuringUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        var mod = new LoadAndUnloadCallbackMod();
        var manifest = ClientModManifest.Parse("""
            {"id":"lifecycle-callbacks","name":"Lifecycle","version":"1.0.0","nativeClient":{
             "ActionAliases":[{"NewActionId":"Pr3CaseAlias","BaseActionId":"BurningArrow","Mode":"Ranged1"}]}}
            """);
        Assert.Single(manifest.ActionAliases);
        Assert.Equal("Pr3CaseAlias", manifest.ActionAliases[0].NewActionId);
        Assert.Equal(ActionRegistrationMode.Ranged1, manifest.ActionAliases[0].Mode);

        // Run Load() on the game thread so RunOnGameThread executes inline before the mod enters _mods.
        host.TickFrame(0.016f);
        host.Loader.LoadInProcessMod(manifest, mod);
        Assert.True(mod.LoadSchedulerRan);
        bridge.SimulateNativeCustomControlCreated("ActionLifecycleTestControl", "ctrl_1");

        // Repeatedly creating and disposing individual policies must prune ScopedActions._leases.
        for (int i = 0; i < 64; i++)
        {
            using var transient = mod.Presentation!.SuppressClientPredictedProjectile("Fireball");
        }
        var loaded = host.Loader.GetMod(manifest.Id)!;
        var leasesField = loaded.Actions.GetType().GetField("_leases", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var leases = (List<IDisposable>)leasesField.GetValue(loaded.Actions)!;
        Assert.Single(leases); // Only the declared manifest alias remains tracked.

        Assert.True((await host.Loader.UnloadModAsync(manifest.Id)).UnloadedCleanly);
        Assert.True(mod.ControlDestroyed);
    }

    private static readonly Lock MockActionGate = new();
    private static string? s_mockAliasName;
    private static string? s_mockAliasBase;
    private static uint s_mockAliasMode;
    private static ulong s_mockNextHandle;
    private static readonly List<ulong> s_mockUnregistered = [];
    private static readonly List<ulong> s_mockCleared = [];
    private static int s_mockListCalls;
    private static bool s_mockFailSubscribe;
    private static unsafe delegate* unmanaged[Cdecl]<ushort, uint, nint, void> s_mockAdapterCb;
    private static nint s_mockAdapterCtx;
    private static NmProjectilePolicy s_mockLastProjectile;
    private static NmAnimationOverride s_mockLastAnimation;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionRegisterAlias(byte* name, byte* baseName, uint mode, ulong* outHandle)
    {
        s_mockAliasName = Marshal.PtrToStringUTF8((nint)name);
        s_mockAliasBase = Marshal.PtrToStringUTF8((nint)baseName);
        s_mockAliasMode = mode;
        *outHandle = ++s_mockNextHandle;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockActionUnregister(ulong handle)
    {
        s_mockUnregistered.Add(handle);
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionQueryHash(byte* id, ushort* outHash, byte* outFound)
    {
        *outHash = 42851;
        *outFound = Marshal.PtrToStringUTF8((nint)id) == "Pr3Arrow" ? (byte)1 : (byte)0;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionListRegistered(ushort* outBuf, uint cap, uint* outCount)
    {
        s_mockListCalls++;
        if (outBuf is null)
        {
            *outCount = 2;
            return NmStatus.Ok;
        }
        // First buffer attempt simulates a concurrent alias growth (ErrBufferTooSmall retry path).
        if (s_mockListCalls == 2)
        {
            *outCount = 3;
            return NmStatus.ErrBufferTooSmall;
        }
        outBuf[0] = 1045;
        outBuf[1] = 42851;
        *outCount = 2; // Simulate shrinking between count and copy to exercise slice path.
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionSubscribeAdapter(byte* id, delegate* unmanaged[Cdecl]<ushort, uint, nint, void> cb, nint ctx, ulong* outHandle)
    {
        if (s_mockFailSubscribe) return NmStatus.ErrSymbolUnverified;
        s_mockAdapterCb = cb;
        s_mockAdapterCtx = ctx;
        *outHandle = ++s_mockNextHandle;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionSetProjectilePolicy(byte* id, NmProjectilePolicy* policy, ulong* outHandle)
    {
        s_mockLastProjectile = *policy;
        *outHandle = ++s_mockNextHandle;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionSetAnimationOverride(byte* id, NmAnimationOverride* cfg, ulong* outHandle)
    {
        s_mockLastAnimation = *cfg;
        *outHandle = ++s_mockNextHandle;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockActionClearOverride(ulong handle)
    {
        s_mockCleared.Add(handle);
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockActionGetDiagnostics(NmActionDiagnostics* outDiag)
    {
        *outDiag = new NmActionDiagnostics
        {
            HookedMask = 0xFFFu,
            AliasesRegistered = 1,
            AdaptersRegistered = 2,
            ProjectilePolicies = 3,
            AnimationOverrides = 4,
            LifecycleInvocations = 10,
            SuppressedPrimaryEmissions = 11,
            OverriddenProjectileSelects = 12,
            OverriddenAnimationSelects = 13,
        };
        return NmStatus.Ok;
    }

    [Fact]
    public unsafe void NativeShimBridgeActionSlotsRoundTripAcrossAllPlatforms()
    {
        lock (MockActionGate)
        {
            s_mockAliasName = null;
            s_mockAliasBase = null;
            s_mockAliasMode = 0;
            s_mockNextHandle = 0;
            s_mockUnregistered.Clear();
            s_mockCleared.Clear();
            s_mockListCalls = 0;
            s_mockFailSubscribe = false;
            s_mockAdapterCb = null;
            s_mockAdapterCtx = 0;

            NmAbiTable table = new()
            {
                AbiVersion = NativeShimConstants.AbiVersion,
                StructSize = (uint)sizeof(NmAbiTable),
                ActionRegisterAlias = &MockActionRegisterAlias,
                ActionUnregister = &MockActionUnregister,
                ActionQueryHash = &MockActionQueryHash,
                ActionListRegistered = &MockActionListRegistered,
                ActionSubscribeAdapter = &MockActionSubscribeAdapter,
                ActionSetProjectilePolicy = &MockActionSetProjectilePolicy,
                ActionSetAnimationOverride = &MockActionSetAnimationOverride,
                ActionClearOverride = &MockActionClearOverride,
                ActionGetDiagnostics = &MockActionGetDiagnostics,
            };

            using (var bridge = new NativeShimBridge((nint)(&table)))
            {
                var alias = bridge.RegisterAlias("Pr3Arrow", "BurningArrow", ActionRegistrationMode.Ranged1);
                Assert.Equal("Pr3Arrow", s_mockAliasName);
                Assert.Equal("BurningArrow", s_mockAliasBase);
                Assert.Equal(2u, s_mockAliasMode);

                Assert.Equal(new ActionQueryResult(42851, true), bridge.QueryAction("Pr3Arrow"));
                Assert.Equal(new ushort[] { 1045, 42851 }, bridge.ListRegisteredActionHashes());
                Assert.Equal(3, s_mockListCalls);

                // Failed subscribe must roll back s_adapters cleanly (no leaked rooted callback token).
                var adaptersField = typeof(NativeShimBridge).GetField("s_adapters", BindingFlags.Static | BindingFlags.NonPublic)!;
                var adaptersDict = (System.Collections.IDictionary)adaptersField.GetValue(null)!;
                int beforeFailedSubscribe = adaptersDict.Count;
                s_mockFailSubscribe = true;
                Assert.Throws<InvalidOperationException>(() => bridge.RegisterAdapter("Pr3Arrow", _ => { }));
                Assert.Equal(beforeFailedSubscribe, adaptersDict.Count);
                s_mockFailSubscribe = false;

                var received = new List<ActionLifecycleEvent>();
                using var adapter = bridge.RegisterAdapter("Pr3Arrow", received.Add);
                s_mockAdapterCb(42851, (uint)ActionLifecyclePhase.EmitPrimary, s_mockAdapterCtx);
                Assert.Single(received);
                Assert.Equal(new ActionLifecycleEvent("Pr3Arrow", 42851, ActionLifecyclePhase.EmitPrimary), received[0]);

                var proj = bridge.ActionPresentation.OverrideProjectileRow("Pr3Arrow", 12, 3);
                Assert.Equal((uint)ProjectilePolicyMode.OverrideRow, s_mockLastProjectile.Mode);
                Assert.Equal(12, s_mockLastProjectile.ProjectileRowIndex);
                Assert.Equal(3, s_mockLastProjectile.ArtVariationIndex);

                var anim = bridge.SetAnimationOverride("Pr3Arrow", new("Run", SpeedMultiplier: 1.75f, WeaponClassFallback: 9, SuppressStockOverride: true));
                Assert.Equal(4, s_mockLastAnimation.AnimationId);
                Assert.Equal(1.75f, s_mockLastAnimation.SpeedMultiplier);
                Assert.Equal(9, s_mockLastAnimation.WeaponClassFallback);
                Assert.Equal(1u, s_mockLastAnimation.Flags);
                fixed (byte* namePtr = s_mockLastAnimation.AnimationName)
                    Assert.Equal("Run", Marshal.PtrToStringUTF8((nint)namePtr));

                var diag = bridge.GetDiagnostics();
                Assert.Equal(new ActionDiagnostics(0xFFFu, 1, 2, 3, 4, 10, 11, 12, 13), diag);

                // Leave alias, proj, anim undisposed so bridge.Dispose() must release all tracked handles.
                GC.KeepAlive(alias);
                GC.KeepAlive(proj);
                GC.KeepAlive(anim);
            }

            Assert.Contains(1ul, s_mockUnregistered);
            Assert.Contains(2ul, s_mockUnregistered);
            Assert.Contains(3ul, s_mockCleared);
            Assert.Contains(4ul, s_mockCleared);

            // Null slot guard throws NotSupportedException.
            table.ActionGetDiagnostics = null;
            using var incomplete = new NativeShimBridge((nint)(&table));
            Assert.Throws<NotSupportedException>(() => incomplete.GetDiagnostics());
        }
    }

    [Fact]
    public unsafe void NativeLinuxShimRoundTrip()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "NativeMods.slnx"))) root = root.Parent;
        string? path = new[]
        {
            Path.Combine(root!.FullName, "build/native-shim/libLocalExile.ClientHost.so"),
            Path.Combine(root!.FullName, "build/native-shim-linux/libLocalExile.ClientHost.so"),
        }.FirstOrDefault(File.Exists);
        if (path is null) return; // Standalone managed CI can run without CMake.
        nint lib = NativeLibrary.Load(path);
        try
        {
            var get = (delegate* unmanaged[Cdecl]<nint*, NmStatus>)NativeLibrary.GetExport(lib, "nm_get_abi_table");
            var dispatch = (delegate* unmanaged[Cdecl]<byte*, uint, NmStatus>)NativeLibrary.GetExport(lib, "nm_test_dispatch_action_lifecycle");
            var projectile = (delegate* unmanaged[Cdecl]<byte*, uint, NmProjectilePolicy*, NmStatus>)NativeLibrary.GetExport(lib, "nm_test_eval_projectile_policy");
            var animation = (delegate* unmanaged[Cdecl]<byte*, NmAnimationOverride*, NmStatus>)NativeLibrary.GetExport(lib, "nm_test_eval_animation_override");
            nint table;
            Assert.Equal(NmStatus.Ok, get(&table));
            using var bridge = new NativeShimBridge(table);
            using var alias = bridge.RegisterAlias("Pr3Arrow", "BurningArrow");
            Assert.Contains(bridge.QueryAction("Pr3Arrow").Hash16, bridge.ListRegisteredActionHashes());
            var phases = new List<ActionLifecyclePhase>();
            using var sub = bridge.RegisterAdapter("Pr3Arrow", e => phases.Add(e.Phase));
            using var row = bridge.ActionPresentation.OverrideProjectileRow("Pr3Arrow", 5, 1);
            using var run = bridge.SetAnimationOverride("Pr3Arrow", new("Run", SpeedMultiplier: 1.25f));
            fixed (byte* id = "Pr3Arrow\0"u8)
            {
                foreach (var phase in Enum.GetValues<ActionLifecyclePhase>()) Assert.Equal(NmStatus.Ok, dispatch(id, (uint)phase));
                Assert.Equal(Enum.GetValues<ActionLifecyclePhase>(), phases);
                sub.Dispose();
                Assert.Equal(NmStatus.Ok, dispatch(id, 0));
                Assert.Equal(5, phases.Count);
                NmProjectilePolicy p;
                Assert.Equal(NmStatus.Ok, projectile(id, 0, &p));
                Assert.Equal(0u, p.Mode);
                Assert.Equal(NmStatus.Ok, projectile(id, 6, &p));
                Assert.Equal(5, p.ProjectileRowIndex);
                using var skip = bridge.ActionPresentation.SuppressClientPredictedProjectile("Pr3Arrow");
                Assert.Equal(NmStatus.Ok, projectile(id, 6, &p));
                Assert.Equal(2u, p.Mode);
                NmAnimationOverride cfg;
                Assert.Equal(NmStatus.Ok, animation(id, &cfg));
                Assert.Equal(4, cfg.AnimationId);
                Assert.Equal(1.25f, cfg.SpeedMultiplier);
                Assert.Equal(1ul, bridge.GetDiagnostics().SuppressedPrimaryEmissions);
            }
        }
        finally { NativeLibrary.Free(lib); }
    }
}
