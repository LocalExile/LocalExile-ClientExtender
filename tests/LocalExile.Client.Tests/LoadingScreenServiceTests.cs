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
        Assert.Equal("Art/Loading/town_a.dds", bridge.SimulateLoadingScreenPick(MakeContext(areaId: "1_1_town", act: 1)));
        Assert.Equal("Art/Loading/town_b.dds", bridge.SimulateLoadingScreenPick(MakeContext(areaId: "1_1_town", act: 1)));
        // byAct wins over globalPool
        Assert.Equal("Art/Loading/act1.dds", bridge.SimulateLoadingScreenPick(MakeContext(areaId: "1_1_2", act: 1)));
        // globalPool handles other acts
        Assert.Equal("Art/Loading/global1.dds", bridge.SimulateLoadingScreenPick(MakeContext(areaId: "2_6_town", act: 6)));
        Assert.Equal("Art/Loading/global2.dds", bridge.SimulateLoadingScreenPick(MakeContext(areaId: "2_6_town", act: 6)));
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
            runtime.Loader.LoadInProcessMod(new ClientModManifest("imp-screens", "Imp Screens", "1.0.0"), imperativeMod);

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
