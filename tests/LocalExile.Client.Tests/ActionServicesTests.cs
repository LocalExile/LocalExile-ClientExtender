using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class ActionServicesTests
{
    [Fact]
    public unsafe void Abi0100IsAppendOnly()
    {
        Assert.Equal(1872, sizeof(NmAbiTable));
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
            Assert.False(host.Loader.ExecuteFaultIsolated(manifest.Id, () => mod.Events.Add("late callback")));
            Assert.False(unload.IsCompleted);
        }
        finally { release.Set(); }
        await Task.WhenAll(dispatch, unload).WaitAsync(TimeSpan.FromSeconds(10));
        bridge.DispatchActionLifecycle("Fireball", ActionLifecyclePhase.Create);
        Assert.Equal(["entered", "finished", "unload", "dispose"], mod.Events);
        Assert.Equal(0u, bridge.GetDiagnostics().AdaptersRegistered);
        Assert.Equal(0u, bridge.GetDiagnostics().ProjectilePolicies);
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
    }

    [Fact]
    public unsafe void NativeLinuxShimRoundTrip()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "NativeMods.slnx"))) root = root.Parent;
        string path = Path.Combine(root!.FullName, "build/native-shim-linux/libLocalExile.ClientHost.so");
        if (!File.Exists(path)) return; // Standalone managed CI can run without CMake.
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
