using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using Xunit;

namespace LocalExile.Client.Host.Tests;

public sealed class AtlasExtensionServiceTests
{
    private sealed class AtlasTestMod : IClientMod
    {
        public IAtlasExtensionService Extensions { get; private set; } = null!;
        public IAtlasExtensionService GameExtensions { get; private set; } = null!;

        public void Load(IClientContext context)
        {
            Extensions = context.AtlasExtensions;
            GameExtensions = context.Game.AtlasExtensions;
        }
    }

    [Fact]
    public void RegistersAndUnregistersAlsoGrantsRewritesAndMarkerStat()
    {
        using var bridge = new SimulatedNativeBridge();
        using var service = new AtlasExtensionService(bridge);

        Assert.True(service.IsSupported);
        Assert.Equal(0u, service.GetMarkerStatId());

        IAtlasExtensionHandle grant = service.RegisterAlsoGrant(new AtlasAlsoGrantRegistration(101u, 202u));
        IAtlasExtensionHandle rewrite = service.RegisterEmptyNodeRewrite(
            new AtlasEmptyNodeRewriteRegistration("mod_empty_", "mod_target"));
        IAtlasExtensionHandle marker = service.SetMarkerStatId(9001u);

        Assert.True(grant.IsRegistered);
        Assert.True(rewrite.IsRegistered);
        Assert.True(marker.IsRegistered);
        Assert.Equal([(101u, 202u)], bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Equal([("mod_empty_", "mod_target")], bridge.GetSimulatedAtlasEmptyNodeRewrites());
        Assert.Equal(9001u, service.GetMarkerStatId());

        // Dispose is idempotent.
        grant.Dispose();
        grant.Dispose();
        Assert.False(grant.IsRegistered);
        Assert.Empty(bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Equal([("mod_empty_", "mod_target")], bridge.GetSimulatedAtlasEmptyNodeRewrites());

        rewrite.Unregister();
        rewrite.Unregister();
        Assert.False(rewrite.IsRegistered);
        Assert.Empty(bridge.GetSimulatedAtlasEmptyNodeRewrites());

        marker.Dispose();
        marker.Dispose();
        Assert.False(marker.IsRegistered);
    }

    [Fact]
    public void ConvenienceInterfaceOverloadsDelegateToDescriptorMethods()
    {
        using var bridge = new SimulatedNativeBridge();
        using var service = new AtlasExtensionService(bridge);

        using IAtlasExtensionHandle grant = ((IAtlasExtensionService)service).RegisterAlsoGrant(10u, 20u);
        using IAtlasExtensionHandle rewrite = ((IAtlasExtensionService)service).RegisterEmptyNodeRewrite("p_", "t_");

        Assert.True(grant.IsRegistered);
        Assert.True(rewrite.IsRegistered);
        Assert.Equal([(10u, 20u)], bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Equal([("p_", "t_")], bridge.GetSimulatedAtlasEmptyNodeRewrites());
    }

    [Fact]
    public void ValidatesInvalidArgumentsEvenWhenUnsupported()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedAtlasClusterRegistration = false };
        using var service = new AtlasExtensionService(bridge);

        Assert.False(service.IsSupported);
        Assert.Equal(0u, service.GetMarkerStatId());

        IAtlasExtensionService[] targets = [service, NullAtlasExtensionService.Instance];
        foreach (IAtlasExtensionService target in targets)
        {
            Assert.Throws<ArgumentNullException>(() => target.RegisterAlsoGrant(null!));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => target.RegisterAlsoGrant(new AtlasAlsoGrantRegistration(0u, 200u)));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => target.RegisterAlsoGrant(new AtlasAlsoGrantRegistration(100u, 0u)));
            Assert.Throws<ArgumentException>(
                () => target.RegisterAlsoGrant(new AtlasAlsoGrantRegistration(100u, 100u)));

            Assert.Throws<ArgumentNullException>(() => target.RegisterEmptyNodeRewrite(null!));
            Assert.Throws<ArgumentException>(
                () => target.RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration("", "dst")));
            Assert.Throws<ArgumentException>(
                () => target.RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration("src", "")));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => target.RegisterEmptyNodeRewrite(
                    new AtlasEmptyNodeRewriteRegistration(new string('a', 129), "dst")));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => target.RegisterEmptyNodeRewrite(
                    new AtlasEmptyNodeRewriteRegistration("src", new string('b', 129))));
            Assert.Throws<ArgumentException>(
                () => target.RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration("src\0", "dst")));
            Assert.Throws<ArgumentException>(
                () => target.RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration("src", "dst\0")));
            Assert.Throws<ArgumentException>(
                () => target.RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration("\uD800", "dst")));
            Assert.Throws<ArgumentException>(
                () => target.RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration("src", "\uDC00")));

            Assert.Throws<ArgumentOutOfRangeException>(() => target.SetMarkerStatId(0u));

            // Valid inputs return inert handles when unsupported.
            using IAtlasExtensionHandle g = target.RegisterAlsoGrant(1u, 2u);
            using IAtlasExtensionHandle r = target.RegisterEmptyNodeRewrite("a_", "b_");
            using IAtlasExtensionHandle m = target.SetMarkerStatId(55u);
            Assert.False(g.IsRegistered);
            Assert.False(r.IsRegistered);
            Assert.False(m.IsRegistered);
            Assert.Equal(0u, target.GetMarkerStatId());
        }
    }

    [Fact]
    public void DuplicateKeyOverrideRestoresEarlierRegistrationOnDispose()
    {
        using var bridge = new SimulatedNativeBridge();
        using var service = new AtlasExtensionService(bridge);

        using IAtlasExtensionHandle firstGrant = service.RegisterAlsoGrant(100u, 200u);
        IAtlasExtensionHandle secondGrant = service.RegisterAlsoGrant(100u, 300u);
        Assert.Equal([(100u, 300u)], bridge.GetSimulatedAtlasAlsoGrants());

        secondGrant.Dispose();
        Assert.Equal([(100u, 200u)], bridge.GetSimulatedAtlasAlsoGrants());

        using IAtlasExtensionHandle firstRewrite = service.RegisterEmptyNodeRewrite("shared_", "target_a");
        IAtlasExtensionHandle secondRewrite = service.RegisterEmptyNodeRewrite("shared_", "target_b");
        Assert.Equal([("shared_", "target_b")], bridge.GetSimulatedAtlasEmptyNodeRewrites());

        secondRewrite.Dispose();
        Assert.Equal([("shared_", "target_a")], bridge.GetSimulatedAtlasEmptyNodeRewrites());

        using IAtlasExtensionHandle firstMarker = service.SetMarkerStatId(5001u);
        IAtlasExtensionHandle secondMarker = service.SetMarkerStatId(5002u);
        Assert.Equal(5002u, service.GetMarkerStatId());

        secondMarker.Dispose();
        Assert.Equal(5001u, service.GetMarkerStatId());
    }

    [Fact]
    public void EmptyNodeRewriteCapacityLimitReturnsInertHandleAndRecoversAfterDispose()
    {
        using var bridge = new SimulatedNativeBridge();
        var warnings = new List<string>();
        using var service = new AtlasExtensionService(
            bridge,
            (level, _, msg) =>
            {
                if (level == "WARN")
                {
                    warnings.Add(msg);
                }
            });

        var handles = new List<IAtlasExtensionHandle>(256);
        for (int i = 0; i < 256; i++)
        {
            IAtlasExtensionHandle h = service.RegisterEmptyNodeRewrite($"prefix_{i}_", $"target_{i}");
            Assert.True(h.IsRegistered);
            handles.Add(h);
        }

        // 257th distinct prefix hits native ErrQueueFull and returns inert handle cleanly.
        using IAtlasExtensionHandle overflow = service.RegisterEmptyNodeRewrite("overflow_", "target_overflow");
        Assert.False(overflow.IsRegistered);
        Assert.NotEmpty(warnings);

        // Freeing one slot allows a new registration.
        handles[0].Dispose();
        using IAtlasExtensionHandle replacement = service.RegisterEmptyNodeRewrite("replacement_", "target_rep");
        Assert.True(replacement.IsRegistered);
        Assert.Equal(256, bridge.GetSimulatedAtlasEmptyNodeRewrites().Count);

        foreach (IAtlasExtensionHandle h in handles)
        {
            h.Dispose();
        }
    }

    [Fact]
    public async Task MultiModUnloadReplaysOnlyRemainingActiveModsRegistrations()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        var modA = new AtlasTestMod();
        var modB = new AtlasTestMod();
        host.Loader.LoadInProcessMod(new ClientModManifest("mod.a", "Mod A", "1.0.0"), modA);
        host.Loader.LoadInProcessMod(new ClientModManifest("mod.b", "Mod B", "1.0.0"), modB);

        Assert.Same(modA.Extensions, modA.GameExtensions);
        Assert.True(modA.Extensions.IsSupported);
        Assert.True(modB.Extensions.IsSupported);

        // Mod A registers its cluster rules + marker.
        IAtlasExtensionHandle aGrant1 = modA.Extensions.RegisterAlsoGrant(10u, 100u);
        IAtlasExtensionHandle aGrantShared = modA.Extensions.RegisterAlsoGrant(50u, 500u);
        IAtlasExtensionHandle aRewrite1 = modA.Extensions.RegisterEmptyNodeRewrite("moda_", "node_a");
        IAtlasExtensionHandle aMarker = modA.Extensions.SetMarkerStatId(7001u);

        // Mod B registers its own rules, overrides shared stat 50, and sets a newer marker.
        IAtlasExtensionHandle bGrant1 = modB.Extensions.RegisterAlsoGrant(20u, 200u);
        IAtlasExtensionHandle bGrantShared = modB.Extensions.RegisterAlsoGrant(50u, 599u);
        IAtlasExtensionHandle bRewrite1 = modB.Extensions.RegisterEmptyNodeRewrite("modb_", "node_b");
        IAtlasExtensionHandle bMarker = modB.Extensions.SetMarkerStatId(7002u);

        Assert.Equal(7002u, host.AtlasExtensions.GetMarkerStatId());
        Assert.Equal(3, bridge.GetSimulatedAtlasAlsoGrants().Count);
        Assert.Equal(2, bridge.GetSimulatedAtlasEmptyNodeRewrites().Count);

        // Unload Mod B: Mod B's entries vanish and Mod A's entries (including stat 50 & marker 7001) replay intact.
        await host.Loader.UnloadModAsync("mod.b");

        Assert.False(bGrant1.IsRegistered);
        Assert.False(bGrantShared.IsRegistered);
        Assert.False(bRewrite1.IsRegistered);
        Assert.False(bMarker.IsRegistered);
        Assert.False(modB.Extensions.IsSupported);

        Assert.True(aGrant1.IsRegistered);
        Assert.True(aGrantShared.IsRegistered);
        Assert.True(aRewrite1.IsRegistered);
        Assert.True(aMarker.IsRegistered);

        Assert.Equal([(10u, 100u), (50u, 500u)], bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Equal([("moda_", "node_a")], bridge.GetSimulatedAtlasEmptyNodeRewrites());
        Assert.Equal(7001u, host.AtlasExtensions.GetMarkerStatId());

        // Unloaded mod cannot register new entries.
        using IAtlasExtensionHandle late = modB.Extensions.RegisterAlsoGrant(99u, 199u);
        Assert.False(late.IsRegistered);
        Assert.Equal([(10u, 100u), (50u, 500u)], bridge.GetSimulatedAtlasAlsoGrants());

        // Unload Mod A: all remaining entries clear cleanly.
        await host.Loader.UnloadModAsync("mod.a");

        Assert.False(aGrant1.IsRegistered);
        Assert.False(aGrantShared.IsRegistered);
        Assert.False(aRewrite1.IsRegistered);
        Assert.False(aMarker.IsRegistered);
        Assert.Empty(bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Empty(bridge.GetSimulatedAtlasEmptyNodeRewrites());
    }

    [Fact]
    public void ServiceDisposeClearsNativeTablesInvalidatesHandlesAndGuardsSubsequentCalls()
    {
        using var bridge = new SimulatedNativeBridge();
        var service = new AtlasExtensionService(bridge);

        IAtlasExtensionHandle grant = service.RegisterAlsoGrant(11u, 22u);
        IAtlasExtensionHandle rewrite = service.RegisterEmptyNodeRewrite("x_", "y_");
        IAtlasExtensionHandle marker = service.SetMarkerStatId(8080u);

        service.Dispose();
        service.Dispose(); // idempotent

        Assert.False(service.IsSupported);
        Assert.Equal(0u, service.GetMarkerStatId());
        Assert.False(grant.IsRegistered);
        Assert.False(rewrite.IsRegistered);
        Assert.False(marker.IsRegistered);
        Assert.Empty(bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Empty(bridge.GetSimulatedAtlasEmptyNodeRewrites());

        // Disposing handles after service disposal is a safe no-op.
        grant.Dispose();
        rewrite.Dispose();
        marker.Dispose();

        // Subsequent registrations return inert handles.
        using IAtlasExtensionHandle afterGrant = service.RegisterAlsoGrant(33u, 44u);
        using IAtlasExtensionHandle afterRewrite = service.RegisterEmptyNodeRewrite("z_", "w_");
        using IAtlasExtensionHandle afterMarker = service.SetMarkerStatId(9090u);
        Assert.False(afterGrant.IsRegistered);
        Assert.False(afterRewrite.IsRegistered);
        Assert.False(afterMarker.IsRegistered);
    }

    [Fact]
    public async Task ConcurrentRegistrationsAndDisposalsLeaveBridgeConsistent()
    {
        using var bridge = new SimulatedNativeBridge();
        using var service = new AtlasExtensionService(bridge);

        Task[] workers = Enumerable.Range(1, 8).Select(workerId => Task.Run(() =>
        {
            for (int iter = 0; iter < 40; iter++)
            {
                uint reused = (uint)(workerId * 1000 + iter + 1);
                uint target = reused + 50_000u;
                using IAtlasExtensionHandle g = service.RegisterAlsoGrant(reused, target);
                using IAtlasExtensionHandle r = service.RegisterEmptyNodeRewrite(
                    $"w{workerId}_", $"t{workerId}_{iter}");
                using IAtlasExtensionHandle m = service.SetMarkerStatId((uint)(10_000 + workerId));
                Assert.True(g.IsRegistered);
                Assert.True(m.IsRegistered);
            }
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.Empty(bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Empty(bridge.GetSimulatedAtlasEmptyNodeRewrites());
    }

    [Fact]
    public void SimulatedBridgeDisabledFlagGatesAllSixAtlasClusterMethods()
    {
        using var bridge = new SimulatedNativeBridge();
        Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterAlsoGrant(10u, 20u));
        Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterEmptyNodeRewrite("p_", "t_"));
        Assert.Equal(NmStatus.Ok, bridge.SetAtlasClusterMarkerStatId(7777u));

        bridge.EnableSimulatedAtlasClusterRegistration = false;

        Assert.False(bridge.SupportsAtlasClusterRegistration);
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterAlsoGrant(0u, 0u));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterAlsoGrant(30u, 40u));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.ClearAtlasClusterAlsoGrants());
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("", ""));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("a_", "b_"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.ClearAtlasClusterEmptyNodeRewrites());
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.SetAtlasClusterMarkerStatId(0u));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.SetAtlasClusterMarkerStatId(8888u));
        Assert.Equal(0u, bridge.GetAtlasClusterMarkerStatId());

        // Existing simulated state was not mutated while disabled.
        Assert.Equal([(10u, 20u)], bridge.GetSimulatedAtlasAlsoGrants());
        Assert.Equal([("p_", "t_")], bridge.GetSimulatedAtlasEmptyNodeRewrites());
        bridge.EnableSimulatedAtlasClusterRegistration = true;
        Assert.Equal(7777u, bridge.GetAtlasClusterMarkerStatId());
    }

    [Fact]
    public void LastMarkerStatHandleDisposeAndUnloadIsSessionStickyInNative()
    {
        using var bridge = new SimulatedNativeBridge();
        using var service = new AtlasExtensionService(bridge);

        IAtlasExtensionHandle m1 = service.SetMarkerStatId(7001u);
        IAtlasExtensionHandle m2 = service.SetMarkerStatId(7002u);
        Assert.Equal(7002u, service.GetMarkerStatId());

        // Disposing newer marker restores previous active marker.
        m2.Dispose();
        Assert.False(m2.IsRegistered);
        Assert.True(m1.IsRegistered);
        Assert.Equal(7001u, service.GetMarkerStatId());
        Assert.Equal(7001u, bridge.GetAtlasClusterMarkerStatId());

        // Disposing the very last marker handle leaves native session-sticky (no C ABI clear-marker export).
        m1.Dispose();
        Assert.False(m1.IsRegistered);
        Assert.Equal(7001u, service.GetMarkerStatId());
        Assert.Equal(7001u, bridge.GetAtlasClusterMarkerStatId());

        // A subsequent active registration overwrites the sticky native marker.
        using IAtlasExtensionHandle m3 = service.SetMarkerStatId(7003u);
        Assert.True(m3.IsRegistered);
        Assert.Equal(7003u, service.GetMarkerStatId());
    }

    [Fact]
    public void ReplaySkipsRegisterLoopWhenClearFails()
    {
        using var sim = new SimulatedNativeBridge();
        using var bridge = new FaultInjectingAtlasBridge(sim);
        var warnings = new List<string>();
        using var service = new AtlasExtensionService(
            bridge,
            (level, _, msg) =>
            {
                if (level == "WARN")
                {
                    warnings.Add(msg);
                }
            });

        using IAtlasExtensionHandle g1 = service.RegisterAlsoGrant(1u, 10u);
        IAtlasExtensionHandle g2 = service.RegisterAlsoGrant(2u, 20u);
        using IAtlasExtensionHandle r1 = service.RegisterEmptyNodeRewrite("p1_", "t1");
        IAtlasExtensionHandle r2 = service.RegisterEmptyNodeRewrite("p2_", "t2");

        int replayAlsoRegisterCalls = 0;
        int replayRewriteRegisterCalls = 0;
        bridge.ClearAlsoGrantsHook = () => NmStatus.ErrNotInitialized;
        bridge.ClearEmptyNodeRewritesHook = () => NmStatus.ErrNotInitialized;
        bridge.RegisterAlsoGrantHook = (_, _) =>
        {
            replayAlsoRegisterCalls++;
            return NmStatus.Ok;
        };
        bridge.RegisterEmptyNodeRewriteHook = (_, _) =>
        {
            replayRewriteRegisterCalls++;
            return NmStatus.Ok;
        };

        g2.Dispose();
        r2.Dispose();

        Assert.False(g2.IsRegistered);
        Assert.False(r2.IsRegistered);
        Assert.Equal(0, replayAlsoRegisterCalls);
        Assert.Equal(0, replayRewriteRegisterCalls);
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("ClearAtlasClusterAlsoGrants", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("ClearAtlasClusterEmptyNodeRewrites", StringComparison.Ordinal));
    }

    [Fact]
    public void MidReplayRegisterFailureMarksFailedHandleUnregisteredAndPreservesOthers()
    {
        using var sim = new SimulatedNativeBridge();
        using var bridge = new FaultInjectingAtlasBridge(sim);
        var warnings = new List<string>();
        using var service = new AtlasExtensionService(
            bridge,
            (level, _, msg) =>
            {
                if (level == "WARN")
                {
                    warnings.Add(msg);
                }
            });

        using IAtlasExtensionHandle g1 = service.RegisterAlsoGrant(1u, 10u);
        IAtlasExtensionHandle g2 = service.RegisterAlsoGrant(2u, 20u);
        IAtlasExtensionHandle g3 = service.RegisterAlsoGrant(3u, 30u);

        using IAtlasExtensionHandle r1 = service.RegisterEmptyNodeRewrite("p1_", "t1");
        IAtlasExtensionHandle r2 = service.RegisterEmptyNodeRewrite("p2_", "t2");
        IAtlasExtensionHandle r3 = service.RegisterEmptyNodeRewrite("p3_", "t3");

        using IAtlasExtensionHandle m1 = service.SetMarkerStatId(6001u);
        IAtlasExtensionHandle m2 = service.SetMarkerStatId(6002u);
        IAtlasExtensionHandle m3 = service.SetMarkerStatId(6003u);

        bridge.RegisterAlsoGrantHook = (reused, target) =>
            reused == 2u ? NmStatus.ErrAllocFailed : sim.RegisterAtlasClusterAlsoGrant(reused, target);
        bridge.RegisterEmptyNodeRewriteHook = (prefix, target) =>
            prefix == "p2_" ? NmStatus.ErrAllocFailed : sim.RegisterAtlasClusterEmptyNodeRewrite(prefix, target);
        bridge.SetMarkerStatIdHook = statId =>
            statId == 6002u ? NmStatus.ErrNotInitialized : sim.SetAtlasClusterMarkerStatId(statId);

        g3.Dispose();
        r3.Dispose();
        m3.Dispose();

        Assert.True(g1.IsRegistered);
        Assert.False(g2.IsRegistered);
        Assert.False(g3.IsRegistered);
        Assert.Equal([(1u, 10u)], sim.GetSimulatedAtlasAlsoGrants());

        Assert.True(r1.IsRegistered);
        Assert.False(r2.IsRegistered);
        Assert.False(r3.IsRegistered);
        Assert.Equal([("p1_", "t1")], sim.GetSimulatedAtlasEmptyNodeRewrites());

        Assert.True(m1.IsRegistered);
        Assert.False(m2.IsRegistered);
        Assert.False(m3.IsRegistered);
        Assert.Equal(6001u, service.GetMarkerStatId());
        Assert.Equal(3, warnings.Count);
    }

    [Fact]
    public void DisposeLogsNonOkClearStatus()
    {
        using var sim = new SimulatedNativeBridge();
        using var bridge = new FaultInjectingAtlasBridge(sim);
        var warnings = new List<string>();
        var service = new AtlasExtensionService(
            bridge,
            (level, _, msg) =>
            {
                if (level == "WARN")
                {
                    warnings.Add(msg);
                }
            });

        _ = service.RegisterAlsoGrant(1u, 2u);
        _ = service.RegisterEmptyNodeRewrite("p_", "t_");

        bridge.ClearAlsoGrantsHook = () => NmStatus.ErrNotInitialized;
        bridge.ClearEmptyNodeRewritesHook = () => NmStatus.ErrNotInitialized;

        service.Dispose();

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("ClearAtlasClusterAlsoGrants", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("ClearAtlasClusterEmptyNodeRewrites", StringComparison.Ordinal));
    }

    [Fact]
    public void LogCallbackInvokedOutsideLockSurvivesReentrancyAndExceptions()
    {
        using var sim = new SimulatedNativeBridge();
        using var bridge = new FaultInjectingAtlasBridge(sim);
        IAtlasExtensionHandle? reentrantTarget = null;
        int logCalls = 0;

        using var service = new AtlasExtensionService(
            bridge,
            (_, _, _) =>
            {
                logCalls++;
                if (logCalls == 1)
                {
                    reentrantTarget?.Dispose();
                    throw new InvalidOperationException("Simulated sink failure");
                }
            });

        using IAtlasExtensionHandle g1 = service.RegisterAlsoGrant(1u, 10u);
        IAtlasExtensionHandle g2 = service.RegisterAlsoGrant(2u, 20u);
        IAtlasExtensionHandle g3 = service.RegisterAlsoGrant(3u, 30u);
        IAtlasExtensionHandle gDrop = service.RegisterAlsoGrant(4u, 40u);
        using IAtlasExtensionHandle r1 = service.RegisterEmptyNodeRewrite("p1_", "t1");
        IAtlasExtensionHandle rDrop = service.RegisterEmptyNodeRewrite("p2_", "t2");
        reentrantTarget = g3;

        bridge.RegisterAlsoGrantHook = (reused, target) =>
            reused == 2u ? NmStatus.ErrAllocFailed : sim.RegisterAtlasClusterAlsoGrant(reused, target);

        // Batch unregister removes gDrop + rDrop; g2 fails replay and triggers re-entrant g3.Dispose() + throw.
        service.UnregisterBatch([gDrop, rDrop]);

        Assert.True(logCalls >= 1);
        Assert.True(g1.IsRegistered);
        Assert.False(g2.IsRegistered);
        Assert.False(g3.IsRegistered);
        Assert.Equal([(1u, 10u)], sim.GetSimulatedAtlasAlsoGrants());
        Assert.True(r1.IsRegistered);
        Assert.Equal([("p1_", "t1")], sim.GetSimulatedAtlasEmptyNodeRewrites());
    }

    [Fact]
    public void TrackedAtlasExtensionServiceDisposeRaceUnregistersLateHandleWithoutDeadlock()
    {
        using var sim = new SimulatedNativeBridge();
        using var bridge = new FaultInjectingAtlasBridge(sim);
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        var mod = new AtlasTestMod();
        host.Loader.LoadInProcessMod(new ClientModManifest("mod.race", "Race Mod", "1.0.0"), mod);

        bool unloadTriggered = false;
        bridge.RegisterAlsoGrantHook = (reused, target) =>
        {
            NmStatus status = sim.RegisterAtlasClusterAlsoGrant(reused, target);
            if (!unloadTriggered)
            {
                unloadTriggered = true;
                // Simulate mod unload racing right after inner.RegisterAlsoGrant succeeds and before Track() locks.
                host.Loader.UnloadModAsync("mod.race").GetAwaiter().GetResult();
            }

            return status;
        };

        IAtlasExtensionHandle lateHandle = mod.Extensions.RegisterAlsoGrant(77u, 88u);

        Assert.True(unloadTriggered);
        Assert.False(lateHandle.IsRegistered);
        Assert.Empty(sim.GetSimulatedAtlasAlsoGrants());
    }

    [Fact]
    public async Task TransientUnsupportedFlipBetweenInnerRegisterAndTrackStillTracksHandleForUnload()
    {
        using var sim = new SimulatedNativeBridge();
        using var bridge = new FaultInjectingAtlasBridge(sim);
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        var mod = new AtlasTestMod();
        host.Loader.LoadInProcessMod(new ClientModManifest("mod.transient", "Transient Mod", "1.0.0"), mod);

        bool flipped = false;
        bridge.RegisterAlsoGrantHook = (reused, target) =>
        {
            NmStatus status = sim.RegisterAtlasClusterAlsoGrant(reused, target);
            if (!flipped)
            {
                flipped = true;
                // Flip support false right after native registration succeeds so innerHandle.IsRegistered is false
                // when TrackedAtlasExtensionService.Track() runs.
                sim.EnableSimulatedAtlasClusterRegistration = false;
            }

            return status;
        };

        IAtlasExtensionHandle handle = mod.Extensions.RegisterAlsoGrant(111u, 222u);
        Assert.True(flipped);
        Assert.False(handle.IsRegistered);

        // Support recovers; the handle is active and must still be tracked for mod unload cleanup.
        sim.EnableSimulatedAtlasClusterRegistration = true;
        Assert.True(handle.IsRegistered);
        Assert.Equal([(111u, 222u)], sim.GetSimulatedAtlasAlsoGrants());

        await host.Loader.UnloadModAsync("mod.transient");

        Assert.False(handle.IsRegistered);
        Assert.Empty(sim.GetSimulatedAtlasAlsoGrants());
    }

    [Fact]
    public async Task SimulatedBridgeEnableFlagToggleIsThreadSafeAcrossConcurrentCalls()
    {
        using var bridge = new SimulatedNativeBridge();
        using var readerStarted = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        int observedTrue = 0;
        int observedFalse = 0;

        Task reader = Task.Run(() =>
        {
            readerStarted.Set();
            while (!cts.IsCancellationRequested)
            {
                if (bridge.SupportsAtlasClusterRegistration)
                {
                    Interlocked.Increment(ref observedTrue);
                }
                else
                {
                    Interlocked.Increment(ref observedFalse);
                }

                NmStatus regStatus = bridge.RegisterAtlasClusterAlsoGrant(10u, 20u);
                Assert.True(regStatus is NmStatus.Ok or NmStatus.ErrNotInitialized);
                NmStatus clearStatus = bridge.ClearAtlasClusterAlsoGrants();
                Assert.True(clearStatus is NmStatus.Ok or NmStatus.ErrNotInitialized);
                _ = bridge.GetAtlasClusterMarkerStatId();
            }
        });

        Task toggler = Task.Run(() =>
        {
            readerStarted.Wait();
            for (int i = 0; i < 4_000 || (Volatile.Read(ref observedTrue) == 0 && Volatile.Read(ref observedFalse) == 0); i++)
            {
                bridge.EnableSimulatedAtlasClusterRegistration = (i & 1) == 0;
                if ((i & 0x3F) == 0)
                {
                    Thread.Yield();
                }
            }

            cts.Cancel();
        });

        await Task.WhenAll(toggler, reader);

        bridge.EnableSimulatedAtlasClusterRegistration = true;
        Assert.True(bridge.SupportsAtlasClusterRegistration);
        Assert.True(observedTrue > 0 || observedFalse > 0);
    }

    private sealed class FaultInjectingAtlasBridge(SimulatedNativeBridge inner) : INativeBridge
    {
        public Func<uint, uint, NmStatus>? RegisterAlsoGrantHook { get; set; }
        public Func<NmStatus>? ClearAlsoGrantsHook { get; set; }
        public Func<string, string, NmStatus>? RegisterEmptyNodeRewriteHook { get; set; }
        public Func<NmStatus>? ClearEmptyNodeRewritesHook { get; set; }
        public Func<uint, NmStatus>? SetMarkerStatIdHook { get; set; }

        public bool SupportsAtlasClusterRegistration => inner.SupportsAtlasClusterRegistration;

        public NmStatus RegisterAtlasClusterAlsoGrant(uint reusedStatId, uint targetStatId) =>
            RegisterAlsoGrantHook is not null
                ? RegisterAlsoGrantHook(reusedStatId, targetStatId)
                : inner.RegisterAtlasClusterAlsoGrant(reusedStatId, targetStatId);

        public NmStatus ClearAtlasClusterAlsoGrants() =>
            ClearAlsoGrantsHook is not null
                ? ClearAlsoGrantsHook()
                : inner.ClearAtlasClusterAlsoGrants();

        public NmStatus RegisterAtlasClusterEmptyNodeRewrite(string sourcePrefix, string targetNodeId) =>
            RegisterEmptyNodeRewriteHook is not null
                ? RegisterEmptyNodeRewriteHook(sourcePrefix, targetNodeId)
                : inner.RegisterAtlasClusterEmptyNodeRewrite(sourcePrefix, targetNodeId);

        public NmStatus ClearAtlasClusterEmptyNodeRewrites() =>
            ClearEmptyNodeRewritesHook is not null
                ? ClearEmptyNodeRewritesHook()
                : inner.ClearAtlasClusterEmptyNodeRewrites();

        public NmStatus SetAtlasClusterMarkerStatId(uint statId) =>
            SetMarkerStatIdHook is not null
                ? SetMarkerStatIdHook(statId)
                : inner.SetAtlasClusterMarkerStatId(statId);

        public uint GetAtlasClusterMarkerStatId() => inner.GetAtlasClusterMarkerStatId();

        public ClientBuildId DetectedBuild => inner.DetectedBuild;
        public string BuildVersion => inner.BuildVersion;
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public nint ImageBase => inner.ImageBase;
        public bool IsOnGameThread => inner.IsOnGameThread;
        public IReadOnlyCollection<AddressEntry> EnumerateSymbols() => inner.EnumerateSymbols();

        public bool ResolveSymbol(string name, out ulong rva, out nint address) =>
            inner.ResolveSymbol(name, out rva, out address);

        public bool VerifyExpectedBytes(nint address, string expectedBytesHex) =>
            inner.VerifyExpectedBytes(address, expectedBytesHex);

        public ulong InstallInlineHook(string symbolName, nint detourTarget, out nint trampoline) =>
            inner.InstallInlineHook(symbolName, detourTarget, out trampoline);

        public ulong InstallVtableHook(
            nint vtableAddress,
            uint slotIndex,
            nint detourTarget,
            out nint originalSlot) =>
            inner.InstallVtableHook(vtableAddress, slotIndex, detourTarget, out originalSlot);

        public bool RemoveHook(ulong hookHandle) => inner.RemoveHook(hookHandle);
        public void ReadMemory(nint address, Span<byte> destination) => inner.ReadMemory(address, destination);
        public void WriteMemory(nint address, ReadOnlySpan<byte> data) => inner.WriteMemory(address, data);

        public nint InvokeNative(string symbolName, ReadOnlySpan<nint> args) =>
            inner.InvokeNative(symbolName, args);

        public IDisposable RegisterFrameCallback(Action<float> onFrame) => inner.RegisterFrameCallback(onFrame);
        public bool EnqueueGameThread(Action action) => inner.EnqueueGameThread(action);

        public int DrainGameThreadQueue(float deltaSeconds = 0f, int maxItems = 256) =>
            inner.DrainGameThreadQueue(deltaSeconds, maxItems);

        public IDisposable RegisterFileOverlayResolver(Func<string, byte[]?> resolver) =>
            inner.RegisterFileOverlayResolver(resolver);

        public byte[]? ReadStockGameFile(string virtualPath) => inner.ReadStockGameFile(virtualPath);
        public void InvalidateCachedAsset(string virtualPath) => inner.InvalidateCachedAsset(virtualPath);

        public IDisposable RegisterRulesetReceiver(byte rulesetId, Action<ReadOnlyMemory<byte>> onPayload) =>
            inner.RegisterRulesetReceiver(rulesetId, onPayload);

        public void SendRulesetPacket(byte rulesetId, ReadOnlySpan<byte> payload) =>
            inner.SendRulesetPacket(rulesetId, payload);

        public IDisposable RegisterChatInterceptor(Func<string, string, bool> onIncomingChat) =>
            inner.RegisterChatInterceptor(onIncomingChat);

        public void SendChatLine(string text) => inner.SendChatLine(text);

        public IDisposable RegisterRawOpcodeReceiver(ushort opcode, Action<ReadOnlyMemory<byte>> onPayload) =>
            inner.RegisterRawOpcodeReceiver(opcode, onPayload);

        public void SendRawPacket(ushort opcode, ReadOnlySpan<byte> payload) =>
            inner.SendRawPacket(opcode, payload);

        public GealInvocationResult InvokeGeal(
            uint objectId,
            string entryName,
            bool isEvent,
            ReadOnlySpan<GealValue> args) =>
            inner.InvokeGeal(objectId, entryName, isEvent, args);

        public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume) =>
            inner.PlayAudio(pathOrEvent, isFmodEvent, volume);

        public void StopAudio(int channelHandle) => inner.StopAudio(channelHandle);
        public int ReadStat(string statKey, int defaultValue) => inner.ReadStat(statKey, defaultValue);
        public void WriteLocalStat(string statKey, int value) => inner.WriteLocalStat(statKey, value);
        public IReadOnlyCollection<WorldObjectInfo> GetWorldObjects() => inner.GetWorldObjects();

        public uint SpawnClientObject(string metadataPath, float x, float y, float z) =>
            inner.SpawnClientObject(metadataPath, x, y, z);

        public bool RemoveClientObject(uint objectId) => inner.RemoveClientObject(objectId);
        public void PlayEffect(uint targetObjectId, string effectPath) => inner.PlayEffect(targetObjectId, effectPath);
        public IDisposable RegisterKeyCallback(Func<KeyEventArgs, bool> onKey) => inner.RegisterKeyCallback(onKey);

        public IDisposable RegisterMouseCallback(Func<MouseEventArgs, bool> onMouse) =>
            inner.RegisterMouseCallback(onMouse);

        public void Dispose() => inner.Dispose();
    }
}
