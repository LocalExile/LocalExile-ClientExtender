using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class LoadingScreenServiceTests
{
    private static LoadingScreenContext MakeContext(
        string areaId = "1_1_town",
        string areaName = "Lioneye's Watch",
        int act = 1,
        ushort hash16 = 0x1234,
        ushort overrideFlags = 0,
        string? stockImage = "Art/Textures/Interface/LoadingImages/LioneyesWatch.dds") =>
        new(areaId, areaName, act, hash16, overrideFlags, stockImage);

    [Fact]
    public void PriorityOrdering_HigherPriorityRunsFirst_AndFallsThroughOnNull()
    {
        using var bridge = new SimulatedNativeBridge();
        using var svc = new LoadingScreenService(bridge);

        using var low = svc.RegisterResolver(_ => "Art/Loading/low.dds", priority: 1);
        using var high = svc.RegisterResolver(ctx => ctx.Act == 2 ? "Art/Loading/high_act2.dds" : null, priority: 10);

        Assert.Equal("Art/Loading/high_act2.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 2)));
        Assert.Equal("Art/Loading/low.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 1)));
    }

    [Fact]
    public void SequentialAndRandomPoolRotation_WorkAsExpected()
    {
        using var bridge = new SimulatedNativeBridge();
        int randCounter = 0;
        using var svc = new LoadingScreenService(bridge, randomNext: max => (randCounter++ * 2) % max);

        using var seq = svc.RegisterPool(
            ["Art\\Loading\\a.dds", "/Art/Loading/b.dds", "Art/Loading/c.dds"],
            LoadingScreenSelectionMode.Sequential,
            predicate: ctx => ctx.Act == 1,
            priority: 10);

        Assert.Equal("Art/Loading/a.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 1)));
        Assert.Equal("Art/Loading/b.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 1)));
        Assert.Equal("Art/Loading/c.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 1)));
        Assert.Equal("Art/Loading/a.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 1)));

        using var rnd = svc.RegisterPool(
            ["Art/Loading/r0.dds", "Art/Loading/r1.dds", "Art/Loading/r2.dds"],
            LoadingScreenSelectionMode.Random,
            predicate: ctx => ctx.Act == 2,
            priority: 10);

        Assert.Equal("Art/Loading/r0.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 2)));
        Assert.Equal("Art/Loading/r2.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 2)));
        Assert.Equal("Art/Loading/r1.dds", bridge.SimulateLoadingScreenPick(MakeContext(act: 2)));
    }

    [Fact]
    public void OverrideStockFalse_SkipsWhenStockImageExists_RunsWhenAbsent()
    {
        using var bridge = new SimulatedNativeBridge();
        using var svc = new LoadingScreenService(bridge);

        using var handle = svc.RegisterPool(
            ["Art/Loading/fallback.dds"],
            new LoadingScreenPoolOptions(OverrideStock: false));

        Assert.Null(bridge.SimulateLoadingScreenPick(MakeContext(stockImage: "Art/Stock.dds")));
        Assert.Equal("Art/Loading/fallback.dds", bridge.SimulateLoadingScreenPick(MakeContext(stockImage: null)));
        Assert.Equal("Art/Loading/fallback.dds", bridge.SimulateLoadingScreenPick(MakeContext(stockImage: "   ")));
    }

    [Fact]
    public void InvalidOrEmptyPaths_AreRejectedAndFallBackCleanly()
    {
        using var bridge = new SimulatedNativeBridge();
        using var svc = new LoadingScreenService(bridge);

        using var bad1 = svc.RegisterResolver(_ => "   ", priority: 30);
        using var bad2 = svc.RegisterResolver(_ => "../evil/escape.dds", priority: 20);
        using var bad3 = svc.RegisterResolver(_ => "C:/abs/path.dds", priority: 15);
        using var throwing = svc.RegisterResolver(_ => throw new InvalidOperationException("boom"), priority: 12);
        using var good = svc.RegisterResolver(_ => "  \\Art\\Textures//Loading\\ok.dds  ", priority: 5);

        Assert.Equal("Art/Textures/Loading/ok.dds", bridge.SimulateLoadingScreenPick(MakeContext()));
    }

    [Fact]
    public void LoadingScreenShowingEvent_FiresAndIsolatesExceptions()
    {
        using var bridge = new SimulatedNativeBridge();
        using var svc = new LoadingScreenService(bridge);

        var seen = new List<string>();
        svc.LoadingScreenShowing += _ => throw new InvalidOperationException("listener failure");
        svc.LoadingScreenShowing += ctx => seen.Add($"{ctx.AreaId}:{ctx.Act}");

        using var pool = svc.RegisterPool(["Art/Loading/x.dds"]);
        string? picked = bridge.SimulateLoadingScreenPick(MakeContext(areaId: "2_6_town", act: 6));

        Assert.Equal("Art/Loading/x.dds", picked);
        Assert.Single(seen);
        Assert.Equal("2_6_town:6", seen[0]);
    }

    [Fact]
    public void DeclarativeManifest_PrecedenceIsByAreaId_ThenByAct_ThenGlobalPool()
    {
        string json = """
        {
          "id": "mhfz-screens",
          "name": "MHFZ Loading Screens",
          "version": "1.0.0",
          "loadingScreens": {
            "mode": "sequential",
            "overrideStock": true,
            "priority": 5,
            "byAreaId": {
              "1_1_town": ["Art/Loading/town_a.dds", "Art/Loading/town_b.dds"]
            },
            "byAct": {
              "1": ["Art/Loading/act1.dds"]
            },
            "globalPool": ["Art/Loading/global1.dds", "Art/Loading/global2.dds"]
          }
        }
        """;

        ClientModManifest manifest = ClientModManifest.Parse(json);
        Assert.NotNull(manifest.LoadingScreens);
        Assert.Equal(LoadingScreenSelectionMode.Sequential, manifest.LoadingScreens!.Mode);
        Assert.Equal(5, manifest.LoadingScreens.Priority);
        Assert.True(manifest.LoadingScreens.OverrideStock);

        using var bridge = new SimulatedNativeBridge();
        using var svc = new LoadingScreenService(bridge);
        using IDisposable reg = svc.RegisterDeclarative(manifest.LoadingScreens, manifest.Id);

        // byAreaId wins over byAct & globalPool
        Assert.Equal(
            "Art/Loading/town_a.dds",
            bridge.SimulateLoadingScreenPick(MakeContext(areaId: "1_1_town", act: 1)));
        Assert.Equal(
            "Art/Loading/town_b.dds",
            bridge.SimulateLoadingScreenPick(MakeContext(areaId: "1_1_town", act: 1)));
        // byAct wins over globalPool
        Assert.Equal("Art/Loading/act1.dds", bridge.SimulateLoadingScreenPick(MakeContext(areaId: "1_1_2", act: 1)));
        // globalPool handles other acts
        Assert.Equal(
            "Art/Loading/global1.dds",
            bridge.SimulateLoadingScreenPick(MakeContext(areaId: "2_6_town", act: 6)));
        Assert.Equal(
            "Art/Loading/global2.dds",
            bridge.SimulateLoadingScreenPick(MakeContext(areaId: "2_6_town", act: 6)));
    }

    [Fact]
    public async Task ModUnload_DisposesBothDeclarativeAndImperativeLoadingScreens()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "lece-ls-test-" + Guid.NewGuid().ToString("N"));
        string dataModDir = Path.Combine(tempRoot, "data-only-screens");
        Directory.CreateDirectory(dataModDir);
        File.WriteAllText(Path.Combine(dataModDir, "mod.json"), """
        {
          "id": "data-only-screens",
          "name": "Data Only Screens",
          "version": "1.0.0",
          "loadingScreens": {
            "globalPool": ["Art/Loading/declarative.dds"],
            "priority": 1
          }
        }
        """);

        try
        {
            using var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                AutoMountMergedCache = false,
                EnableModConfigMenu = false,
                EnableBuiltInModSettingsTab = false,
            });

            // 1. Load data-only mod with declarative loadingScreens (zero C# code)
            var diags = runtime.Loader.LoadModsFromDirectory(tempRoot);
            Assert.Single(diags);
            Assert.Equal(ModLoadStatus.Loaded, diags[0].Status);
            Assert.Equal("Art/Loading/declarative.dds", bridge.SimulateLoadingScreenPick(MakeContext()));

            // 2. Load imperative in-process mod with higher priority + event listener
            var seenEvents = new List<string>();
            var imperativeMod = new TestLoadingScreenMod(seenEvents);
            runtime.Loader.LoadInProcessMod(
                new ClientModManifest("imp-screens", "Imp Screens", "1.0.0"),
                imperativeMod);

            Assert.Equal("Art/Loading/imperative.dds", bridge.SimulateLoadingScreenPick(MakeContext()));
            Assert.Single(seenEvents);

            // 3. Unload imperative mod -> falls back to declarative mod and event listener stops firing
            await runtime.Loader.UnloadModAsync("imp-screens");
            Assert.Equal("Art/Loading/declarative.dds", bridge.SimulateLoadingScreenPick(MakeContext()));
            Assert.Single(seenEvents);

            // 4. Unload declarative mod -> native resolver unregistered, returns null (stock fallback)
            await runtime.Loader.UnloadModAsync("data-only-screens");
            Assert.Equal(0, runtime.LoadingScreens.ActiveResolverCount);
            Assert.Null(bridge.SimulateLoadingScreenPick(MakeContext()));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void NormalizeVirtualPath_EnforcesDdsExtension_ControlChars_AndUtf8ByteLimit()
    {
        Assert.Null(LoadingScreenService.NormalizeVirtualPath("Art/foo.png"));
        Assert.Null(LoadingScreenService.NormalizeVirtualPath("Data/WorldAreas.datc64"));
        Assert.Null(LoadingScreenService.NormalizeVirtualPath(".dds"));
        Assert.Null(LoadingScreenService.NormalizeVirtualPath("Art/Loading/"));
        Assert.Null(LoadingScreenService.NormalizeVirtualPath("Art/Loading/bad\x7F.dds"));
        Assert.Null(LoadingScreenService.NormalizeVirtualPath("Art/Loading/bad\u0007.dds"));

        // 200 UTF-16 chars of 3-byte UTF-8 ('\u3042') = 600+ UTF-8 bytes (> 511) must be rejected.
        string tooLongUtf8 = "Art/" + new string('\u3042', 180) + ".dds";
        Assert.True(tooLongUtf8.Length <= 510);
        Assert.Null(LoadingScreenService.NormalizeVirtualPath(tooLongUtf8));

        // Valid case-insensitive .DDS and valid multi-byte UTF-8 within 511 bytes.
        Assert.Equal("Art/Loading/Screen.DDS", LoadingScreenService.NormalizeVirtualPath("\\Art\\Loading\\Screen.DDS"));
        string okUtf8 = "Art/" + new string('\u3042', 50) + ".dds";
        Assert.Equal(okUtf8, LoadingScreenService.NormalizeVirtualPath(okUtf8));
    }

    [Fact]
    public void ManifestParse_RejectsOutOfRangeOrNumericStringModes()
    {
        static string MakeManifestJson(string modeLiteral) => $$"""
        {
          "id": "mode-test",
          "name": "Mode Test",
          "version": "1.0.0",
          "loadingScreens": {
            "mode": {{modeLiteral}},
            "globalPool": ["Art/Loading/a.dds"]
          }
        }
        """;

        Assert.Throws<JsonException>(() => ClientModManifest.Parse(MakeManifestJson("\"999\"")));
        Assert.Throws<JsonException>(() => ClientModManifest.Parse(MakeManifestJson("\"-1\"")));
        Assert.Throws<JsonException>(() => ClientModManifest.Parse(MakeManifestJson("\"0\"")));
        Assert.Throws<JsonException>(() => ClientModManifest.Parse(MakeManifestJson("999")));
        Assert.Throws<JsonException>(() => ClientModManifest.Parse(MakeManifestJson("-1")));

        Assert.Equal(
            LoadingScreenSelectionMode.Random,
            ClientModManifest.Parse(MakeManifestJson("\"random\"")).LoadingScreens!.Mode);
        Assert.Equal(
            LoadingScreenSelectionMode.Sequential,
            ClientModManifest.Parse(MakeManifestJson("\"SEQUENTIAL\"")).LoadingScreens!.Mode);
        Assert.Equal(
            LoadingScreenSelectionMode.Sequential,
            ClientModManifest.Parse(MakeManifestJson("1")).LoadingScreens!.Mode);
    }

    [Fact]
    public async Task BridgeSync_RegisterVsDispose_AndRemoveVsRegister_ConvergeCorrectly()
    {
        // Race 1: RegisterResolver stalls inside SetLoadingScreenResolver(Resolve) while Dispose runs.
        using (var firstInstallEntered = new ManualResetEventSlim(false))
        using (var allowFirstInstallFinish = new ManualResetEventSlim(false))
        {
            int installCalls = 0;
            using var stub = new SimulatedNativeBridge
            {
                OnSetLoadingScreenResolverForTests = fn =>
                {
                    if (fn is not null && Interlocked.Increment(ref installCalls) == 1)
                    {
                        firstInstallEntered.Set();
                        allowFirstInstallFinish.Wait(TimeSpan.FromSeconds(5));
                    }
                },
            };

            var svc = new LoadingScreenService(stub);
            Task regTask = Task.Run(() => svc.RegisterResolver(_ => "Art/Loading/r.dds"));
            Assert.True(firstInstallEntered.Wait(TimeSpan.FromSeconds(5)));

            Task disposeTask = Task.Run(() => svc.Dispose());
            await Task.Delay(25);
            allowFirstInstallFinish.Set();

            await Task.WhenAll(regTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(stub.CurrentLoadingScreenResolver);
        }

        // Race 2: RemoveEntry stalls inside SetLoadingScreenResolver(null) while RegisterResolver runs.
        using (var uninstallEntered = new ManualResetEventSlim(false))
        using (var allowUninstallFinish = new ManualResetEventSlim(false))
        {
            int uninstallCalls = 0;
            using var stub = new SimulatedNativeBridge
            {
                OnSetLoadingScreenResolverForTests = fn =>
                {
                    if (fn is null && Interlocked.Increment(ref uninstallCalls) == 1)
                    {
                        uninstallEntered.Set();
                        allowUninstallFinish.Wait(TimeSpan.FromSeconds(5));
                    }
                },
            };

            using var svc = new LoadingScreenService(stub);
            IDisposable first = svc.RegisterResolver(_ => "Art/Loading/first.dds");
            Task removeTask = Task.Run(() => first.Dispose());
            Assert.True(uninstallEntered.Wait(TimeSpan.FromSeconds(5)));

            IDisposable? second = null;
            Task reRegTask = Task.Run(() => second = svc.RegisterResolver(_ => "Art/Loading/second.dds"));
            await Task.Delay(25);
            allowUninstallFinish.Set();

            await Task.WhenAll(removeTask, reRegTask).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(stub.CurrentLoadingScreenResolver);
            Assert.Equal("Art/Loading/second.dds", stub.CurrentLoadingScreenResolver!(MakeContext()));
            second?.Dispose();
            Assert.Null(stub.CurrentLoadingScreenResolver);
        }
    }

    [Fact]
    public async Task BridgeSync_ReentrantMutationDuringBlockingDrain_DoesNotDeadlockAndConverges()
    {
        // Case 1: Thread A blocks in SetLoadingScreenResolver(null) waiting for Resolve() on Thread B to finish,
        // while Thread B re-entrantly calls RegisterResolver and RemoveEntry inside Resolve().
        using (var resolveEntered = new ManualResetEventSlim(false))
        using (var drainEntered = new ManualResetEventSlim(false))
        using (var resolveExited = new ManualResetEventSlim(false))
        {
            int nullCalls = 0;
            using var stub = new SimulatedNativeBridge
            {
                OnSetLoadingScreenResolverForTests = fn =>
                {
                    if (fn is null && Interlocked.Increment(ref nullCalls) == 1)
                    {
                        drainEntered.Set();
                        // Simulate native drain waiting for active callback on Thread B to return.
                        Assert.True(resolveExited.Wait(TimeSpan.FromSeconds(5)));
                    }
                },
            };

            using var svc = new LoadingScreenService(stub);
            IDisposable? first = null;
            IDisposable? replacement = null;
            first = svc.RegisterResolver(_ =>
            {
                resolveEntered.Set();
                Assert.True(drainEntered.Wait(TimeSpan.FromSeconds(5)));
                // Re-entrant RegisterResolver + RemoveEntry while Thread A holds _bridgeSync in drain:
                IDisposable temp = svc.RegisterResolver(_ => "Art/Loading/temp.dds");
                temp.Dispose();
                replacement = svc.RegisterResolver(_ => "Art/Loading/reentrant_replacement.dds");
                return "Art/Loading/initial.dds";
            });

            Task<string?> threadB = Task.Run(() =>
            {
                try
                {
                    return stub.SimulateLoadingScreenPick(MakeContext());
                }
                finally
                {
                    resolveExited.Set();
                }
            });

            Assert.True(resolveEntered.Wait(TimeSpan.FromSeconds(5)));
            Task threadA = Task.Run(() => first.Dispose());

            await Task.WhenAll(threadA, threadB).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Art/Loading/initial.dds", await threadB);
            Assert.NotNull(stub.CurrentLoadingScreenResolver);
            Assert.Equal(
                "Art/Loading/reentrant_replacement.dds",
                stub.SimulateLoadingScreenPick(MakeContext()));

            replacement?.Dispose();
            Assert.Null(stub.CurrentLoadingScreenResolver);
        }

        // Case 2: Thread A calls Dispose() (blocking native drain) while Thread B listener mutates & disposes.
        using (var resolveEntered = new ManualResetEventSlim(false))
        using (var drainEntered = new ManualResetEventSlim(false))
        using (var resolveExited = new ManualResetEventSlim(false))
        {
            int nullCalls = 0;
            using var stub = new SimulatedNativeBridge
            {
                OnSetLoadingScreenResolverForTests = fn =>
                {
                    if (fn is null && Interlocked.Increment(ref nullCalls) == 1)
                    {
                        drainEntered.Set();
                        Assert.True(resolveExited.Wait(TimeSpan.FromSeconds(5)));
                    }
                },
            };

            var svc = new LoadingScreenService(stub);
            IDisposable handle = svc.RegisterResolver(_ => "Art/Loading/active.dds");
            svc.LoadingScreenShowing += _ =>
            {
                resolveEntered.Set();
                Assert.True(drainEntered.Wait(TimeSpan.FromSeconds(5)));
                handle.Dispose();
                svc.RegisterResolver(_ => "Art/Loading/ignored_after_dispose.dds");
                svc.Dispose();
            };

            Task<string?> threadB = Task.Run(() =>
            {
                try
                {
                    return stub.SimulateLoadingScreenPick(MakeContext());
                }
                finally
                {
                    resolveExited.Set();
                }
            });

            Assert.True(resolveEntered.Wait(TimeSpan.FromSeconds(5)));
            Task threadA = Task.Run(() => svc.Dispose());

            await Task.WhenAll(threadA, threadB).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(stub.CurrentLoadingScreenResolver);
            Assert.Equal(0, svc.ActiveResolverCount);
        }
    }

    [Fact]
    public async Task TrackedLoadingScreenService_ConcurrentRegisterAndSubscribeVsUnload_LeavesZeroLeaks()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
        {
            AutoMountMergedCache = false,
            EnableModConfigMenu = false,
            EnableBuiltInModSettingsTab = false,
        });

        ILoadingScreenService? captured = null;
        var mod = new CaptureLoadingScreenMod(svc => captured = svc);
        runtime.Loader.LoadInProcessMod(new ClientModManifest("race-mod", "Race Mod", "1.0.0"), mod);
        Assert.NotNull(captured);

        int postUnloadCallbacks = 0;
        int unloaded = 0;
        using var startGate = new ManualResetEventSlim(false);
        Task racer = Task.Run(() =>
        {
            startGate.Wait(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 200; i++)
            {
                captured!.RegisterResolver(_ => "Art/Loading/raced.dds");
                captured.LoadingScreenShowing += _ =>
                {
                    if (Volatile.Read(ref unloaded) != 0)
                    {
                        Interlocked.Increment(ref postUnloadCallbacks);
                    }
                };
            }
        });

        startGate.Set();
        await runtime.Loader.UnloadModAsync("race-mod");
        await racer;

        Volatile.Write(ref unloaded, 1);
        Assert.Equal(0, runtime.LoadingScreens.ActiveResolverCount);
        Assert.Null(bridge.SimulateLoadingScreenPick(MakeContext()));

        // Post-dispose registrations must also remain inert.
        captured!.RegisterPool(["Art/Loading/late.dds"]);
        captured.RegisterResolver(_ => "Art/Loading/late.dds");
        captured.LoadingScreenShowing += _ => Interlocked.Increment(ref postUnloadCallbacks);

        Assert.Equal(0, runtime.LoadingScreens.ActiveResolverCount);
        Assert.Null(bridge.SimulateLoadingScreenPick(MakeContext()));
        Assert.Equal(0, Volatile.Read(ref postUnloadCallbacks));
    }

    private sealed class CaptureLoadingScreenMod(Action<ILoadingScreenService> capture) : IClientMod
    {
        public void Load(IClientContext context) => capture(context.Game.LoadingScreens);
    }

    private sealed class TestLoadingScreenMod(List<string> seenEvents) : IClientMod
    {
        public void Load(IClientContext context)
        {
            context.Game.LoadingScreens.RegisterPool(
                ["Art/Loading/imperative.dds"],
                LoadingScreenSelectionMode.Sequential,
                priority: 10);
            context.Game.LoadingScreens.LoadingScreenShowing += ctx => seenEvents.Add(ctx.AreaId);
        }
    }
}
