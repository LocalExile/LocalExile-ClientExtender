using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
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

        var handles = new List<IAtlasExtensionHandle>(64);
        for (int i = 0; i < 64; i++)
        {
            IAtlasExtensionHandle h = service.RegisterEmptyNodeRewrite($"prefix_{i}_", $"target_{i}");
            Assert.True(h.IsRegistered);
            handles.Add(h);
        }

        // 65th distinct prefix hits native ErrQueueFull and returns inert handle cleanly.
        using IAtlasExtensionHandle overflow = service.RegisterEmptyNodeRewrite("overflow_", "target_overflow");
        Assert.False(overflow.IsRegistered);
        Assert.NotEmpty(warnings);

        // Freeing one slot allows a new registration.
        handles[0].Dispose();
        using IAtlasExtensionHandle replacement = service.RegisterEmptyNodeRewrite("replacement_", "target_rep");
        Assert.True(replacement.IsRegistered);
        Assert.Equal(64, bridge.GetSimulatedAtlasEmptyNodeRewrites().Count);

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
}
