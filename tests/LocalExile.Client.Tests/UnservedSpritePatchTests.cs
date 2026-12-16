using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>A mod's nativeClient.spritePatches only reach the game through Waypoint's .merged-cache; the host says so.</summary>
[Collection("NativeEntryPointSerial")]
public sealed class UnservedSpritePatchTests
{
    private const string StockList = "\"Art/Stock\" \"Art/a.dds\" 0 0 4 4\r\n";

    [Fact]
    public void LoadingAMod_WarnsAboutDeclaredSpritesNoStartupListHas()
    {
        string root = NewRoot();
        try
        {
            var warnings = new List<(string Source, string Message)>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, source, message) => { if (level == "WARN") warnings.Add((source, message)); });
            bridge.AddStockTextFile("Art/UIImages1.txt", StockList);
            // What Waypoint's .merged-cache serves: stock plus the sprites of the mods it installed.
            WriteList(Path.Combine(root, ".merged-cache"), StockList + Line("Mod/A1") + Line("Mod/B1"));
            // A name that exists only through RegisterSprite is still one the game never got at startup.
            using IDisposable late = host.FileOverlayService.RegisterSprite("Mod/A3", "Art/m.dds", 0, 0, 4, 4);

            WriteMod(root, "moda", ["Mod/A1", "Mod/A2", "Art/stock", "Mod/A3", "mod/a2"]);
            WriteMod(root, "modb", ["Mod/B1"]);
            WriteMod(root, "mode", [.. Enumerable.Range(1, 7).Select(i => $"Mod/E{i}")]);
            WriteMod(root, "modf", []);
            // Lists the game never reads: a mod folder's root, and a stale Waypoint staging folder.
            WriteMod(root, "modh", ["Mod/H1", "Mod/H2", "Mod/H3"]);
            WriteList(Path.Combine(root, "modh"), StockList + Line("Mod/H1"));
            WriteList(Path.Combine(root, ".staging-merged-cache-0123"), StockList + Line("Mod/H2"));
            WriteList(Path.Combine(root, ".staging-merged-cache-0123", "files"), StockList + Line("Mod/H3"));

            host.Loader.LoadModsFromDirectory(root);

            (string source, string message) = Assert.Single(warnings, w => w.Source == "moda");
            Assert.StartsWith("2 of the 4 sprite(s) in mod.json nativeClient.spritePatches", message, StringComparison.Ordinal);
            Assert.Contains("('Mod/A2', 'Mod/A3')", message, StringComparison.Ordinal);
            Assert.Contains("nativemods rebuild-cache", message, StringComparison.Ordinal);
            Assert.Contains("rebuild the merged cache and restart the game.", message, StringComparison.Ordinal);
            Assert.Contains(warnings, w => w.Source == "mode" && w.Message.Contains("('Mod/E1', 'Mod/E2', 'Mod/E3', 'Mod/E4', 'Mod/E5' and 2 more)", StringComparison.Ordinal));
            Assert.Contains(warnings, w => w.Source == "modh" && w.Message.StartsWith("3 of the 3 sprite(s)", StringComparison.Ordinal));
            Assert.DoesNotContain(warnings, w => w.Source is "modb" or "modf");
            Assert.Equal(5, host.Loader.LoadedMods.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NoWarning_ForSpritesAnyStartupFolderServes()
    {
        string root = NewRoot();
        string envDir = NewRoot();
        string? oldEnv = Environment.GetEnvironmentVariable("LECE_OVERLAY_DIR");
        try
        {
            var warnings = new List<string>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, _, message) => { if (level == "WARN") warnings.Add(message); });
            bridge.AddStockTextFile("Art/UIImages1.txt", StockList);
            WriteMod(root, "modc", ["Mod/C1"], payloadList: StockList + Line("Mod/C1"));
            WriteList(Path.Combine(root, "other", "client"), Line("Mod/O1"));
            WriteList(envDir, Line("Mod/V1"));
            Environment.SetEnvironmentVariable("LECE_OVERLAY_DIR", " ; " + envDir + " ;");
            WriteMod(root, "modd", ["Mod/D1", "Mod/O1", "Mod/V1"]);
            // A payloadDir other than files/: the shim does not mount it at startup, but stay quiet (no false warnings).
            WriteMod(root, "modg", ["Mod/G1"]);
            string manifest = Path.Combine(root, "modg", "mod.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"version\"", "\"payloadDir\": \"assets\", \"version\"", StringComparison.Ordinal));
            WriteList(Path.Combine(root, "modg", "assets"), Line("Mod/G1"));

            host.Loader.LoadModsFromDirectory(root);

            string warning = Assert.Single(warnings, m => m.Contains("spritePatches", StringComparison.Ordinal));
            Assert.StartsWith("1 of the 3 sprite(s)", warning, StringComparison.Ordinal);
            Assert.Contains("('Mod/D1')", warning, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_OVERLAY_DIR", oldEnv);
            Directory.Delete(root, recursive: true);
            Directory.Delete(envDir, recursive: true);
        }
    }

    [Fact]
    public void NoWarning_WhenTheStockListCannotBeRead()
    {
        string root = NewRoot();
        try
        {
            var warnings = new List<string>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, _, message) => { if (level == "WARN") warnings.Add(message); });
            WriteMod(root, "moda", ["Mod/A1"]);

            host.Loader.LoadModsFromDirectory(root);

            Assert.DoesNotContain(warnings, m => m.Contains("spritePatches", StringComparison.Ordinal));
            Assert.Single(host.Loader.LoadedMods);

            // A failed stock read is not remembered: once the list can be read, the next mod is checked.
            bridge.AddStockTextFile("Art/UIImages1.txt", StockList);
            WriteMod(root, "modb", ["Mod/B1"]);
            host.Loader.LoadModFromDirectory(Path.Combine(root, "modb"));

            Assert.Single(warnings, m => m.StartsWith("1 of the 1 sprite(s)", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AFailingCheck_NeverStopsTheModFromLoading()
    {
        string root = NewRoot();
        try
        {
            var logs = new List<(string Level, string Message)>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, _, message) => logs.Add((level, message)));
            bridge.AddStockTextFile("Art/UIImages1.txt", StockList);
            string merged = WriteList(Path.Combine(root, ".merged-cache"), StockList);
            WriteMod(root, "moda", ["Mod/A1"]);

            using (new FileStream(merged, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                host.Loader.LoadModsFromDirectory(root);
            }

            Assert.Single(host.Loader.LoadedMods);
            Assert.Contains(logs, l => l.Level == "DEBUG" && l.Message.StartsWith("Skipped the spritePatches check: IOException", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, l => l.Level == "WARN" && l.Message.Contains("spritePatches", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadSpritePatchNames_SkipsEntriesWithoutAName_AndDuplicates()
    {
        string path = Path.Combine(Path.GetTempPath(), "lece-g4-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {
                  // comments and trailing commas, as the SDK manifest parser allows; keys in any case, as Waypoint reads them
                  "id": "x",
                  "NativeClient": { "SpritePatches": [ { "Name": " Mod/X " }, { "name": "" }, { "texture": "a.dds" }, "Mod/Y", 3, { "name": "mod/x" }, ], },
                }
                """);
            Assert.Equal(["Mod/X"], ClientModLoader.ReadSpritePatchNames(path));

            File.WriteAllText(path, """{ "id": "x", "spritePatches": [ { "name": "Root/Only" } ] }""");
            Assert.Empty(ClientModLoader.ReadSpritePatchNames(path));
            Assert.Empty(ClientModLoader.ReadSpritePatchNames(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NoWarning_ForMixedCaseUiImagesListAndCustomMergedCacheDirectory()
    {
        string root = NewRoot();
        string customCache = NewRoot();
        try
        {
            // Canonical mixed-case Art/UIImages1.txt inside a custom MergedCacheDirectory and inside a mod's files/.
            WriteList(customCache, StockList + Line("Mod/CacheMixed"), artDirName: "Art", fileName: "UIImages1.txt");
            WriteMod(root, "mod_mixed", ["Mod/CacheMixed", "Mod/OwnMixed"]);
            WriteList(Path.Combine(root, "mod_mixed", "files"), Line("Mod/OwnMixed"), artDirName: "Art", fileName: "UIImages1.txt");

            var warnings = new List<string>();
            using var bridge = new SimulatedNativeBridge();
            bridge.AddStockTextFile("Art/UIImages1.txt", StockList);
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = root,
                MergedCacheDirectory = customCache,
                LogSink = (level, _, message) => { if (level == "WARN") warnings.Add(message); },
            });

            host.Loader.LoadModsFromDirectory(root);

            Assert.DoesNotContain(warnings, m => m.Contains("spritePatches", StringComparison.Ordinal));
            Assert.Single(host.Loader.LoadedMods);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(customCache, recursive: true);
        }
    }

    [Fact]
    public void HostStartup_ExcludesMergeFingerprintAndSkipsStaleBridgeCacheOnFailedRebuild()
    {
        string root = NewRoot();
        try
        {
            string clientDir = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
            string dataDir = Directory.CreateDirectory(Path.Combine(clientDir, "Data")).FullName;
            string modsDir = Directory.CreateDirectory(Path.Combine(clientDir, "Mods")).FullName;
            string modDir = Directory.CreateDirectory(Path.Combine(modsDir, "demo-host", "patches")).FullName;

            int stride = LocalExile.Client.AssetPipeline.Dat64.Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("ClientStrings").RowStride;
            byte[] dat = new byte[4 + stride + 8 + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dat, 1);
            dat.AsSpan(4 + stride, 8).Fill(0xBB);
            File.WriteAllBytes(Path.Combine(dataDir, "clientstrings.datc64"), dat);

            File.WriteAllText(Path.Combine(modsDir, "demo-host", "mod.json"), """
                {"schemaVersion":1,"id":"demo-host","name":"Demo Host","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/demo.datpatch.json"]}}
                """);
            string patchPath = Path.Combine(modDir, "demo.datpatch.json");
            File.WriteAllText(patchPath, """
                {"modId":"demo-host","tables":{"ClientStrings":{"append":[{"key":"k1","fields":{"Id":"HostKey","Text":"Hi"}}]}}}
                """);

            // First startup auto-rebuilds and mounts .merged-cache without exposing .merge-fingerprint.json as an overlay.
            using (var bridge = new SimulatedNativeBridge())
            using (var host = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = modsDir }))
            {
                Assert.NotNull(host.MergedCacheMount);
                Assert.True(host.MergedCacheMount!.Mounted);
                Assert.DoesNotContain(host.MergedCacheMount.MountedVirtualPaths,
                    p => p.Contains("merge-fingerprint", StringComparison.OrdinalIgnoreCase));
            }

            // A stray corrupt mod.json in another folder must NOT prevent healthy mods' cache from mounting at startup.
            string strayBroken = Directory.CreateDirectory(Path.Combine(modsDir, "stray-broken")).FullName;
            File.WriteAllText(Path.Combine(strayBroken, "mod.json"), "{ invalid json");
            using (var bridge = new SimulatedNativeBridge())
            using (var host = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = modsDir }))
            {
                Assert.NotNull(host.MergedCacheMount);
                Assert.True(host.MergedCacheMount!.Mounted);
            }
            Directory.Delete(strayBroken, recursive: true);

            // Corrupting the sole merged mod's manifest must preserve .merged-cache on disk while refusing to mount it.
            string demoManifestPath = Path.Combine(modsDir, "demo-host", "mod.json");
            string validManifest = File.ReadAllText(demoManifestPath);
            File.WriteAllText(demoManifestPath, "{ invalid json");
            using (var bridge = new SimulatedNativeBridge())
            using (var host = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = modsDir }))
            {
                Assert.Null(host.MergedCacheMount);
                Assert.True(Directory.Exists(Path.Combine(modsDir, ".merged-cache")));
            }
            File.WriteAllText(demoManifestPath, validManifest);

            // Now break the enabled mod's declared patch: startup rebuild fails on the bridge-owned cache,
            // so the host must refuse to mount the known-stale cache.
            File.Delete(patchPath);
            using (var bridge = new SimulatedNativeBridge())
            using (var host = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = modsDir }))
            {
                Assert.Null(host.MergedCacheMount);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string NewRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "lece-g4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static ClientHostRuntime NewHost(SimulatedNativeBridge bridge, string root, Action<string, string, string> log) =>
        new(bridge, new ClientHostOptions { ModsRootDirectory = root, LogSink = log });

    private static string Line(string name) => $"\"{name}\" \"Art/m.dds\" 0 0 4 4\r\n";

    private static string WriteList(string dir, string list, string artDirName = "art", string fileName = "uiimages1.txt")
    {
        string art = Path.Combine(dir, artDirName);
        Directory.CreateDirectory(art);
        string path = Path.Combine(art, fileName);
        File.WriteAllBytes(path, LocalExile.Client.Sdk.Engine.ClientTextEncoding.EncodeUtf16LeNoBomCrlf(list));
        return path;
    }

    private static void WriteMod(string root, string id, string[] spriteNames, string? payloadList = null)
    {
        string dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        string patches = string.Join(", ", spriteNames.Select(n => $$"""{ "name": "{{n}}", "texture": "Art/m.dds", "x1": 0, "y1": 0, "x2": 4, "y2": 4 }"""));
        File.WriteAllText(Path.Combine(dir, "mod.json"), $$"""{ "id": "{{id}}", "name": "{{id}}", "version": "1.0.0", "nativeClient": { "spritePatches": [ {{patches}} ] } }""");
        if (payloadList is not null)
        {
            WriteList(Path.Combine(dir, "files"), payloadList);
        }
    }
}
