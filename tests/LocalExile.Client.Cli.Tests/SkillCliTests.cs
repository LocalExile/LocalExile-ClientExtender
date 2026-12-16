using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class SkillCliTests
{
    [Fact]
    public void InspectIncludesCapsHashesCompositeKeysAndEnumBounds()
    {
        using var output = new StringWriter();
        Assert.Equal(0, NativeModsCliApp.Run(["inspect-skill-tables"], output, TextWriter.Null));
        string text = output.ToString();
        Assert.Contains("GrantedEffectsPerLevel append stride=120 rows=2147483647 U32", text);
        Assert.Contains("Murmur2Utf8SeedC58F1A7B", text);
        Assert.Contains("key=(Id, Variant)", text);
        Assert.Contains("SkillTotemsKey 1..21 excluding 14", text);
        Assert.Contains("ActionTypes reference-only", text);
    }

    [Fact]
    public void ValidateSkillsExpandsAndChecksAssetsAndWireFields()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string patch = Path.Combine(dir, "skill.datpatch.json");
            File.WriteAllText(patch, """
                {"modId":"demo","skillGems":[{"id":"New","name":"New Gem","activeSkill":
                 {"id":"new_gem","displayedName":"New","actionType":"Fireball","icon_DDSFile":"Art/Mods/demo/new.dds"}}]}
                """);
            using var error = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", patch], TextWriter.Null, error));
            Assert.Contains("missing package asset", error.ToString());
            Directory.CreateDirectory(Path.Combine(dir, "Art/Mods/demo"));
            File.WriteAllBytes(Path.Combine(dir, "Art/Mods/demo/new.dds"), [1]);
            Assert.Equal(0, NativeModsCliApp.Run(["validate-skills", dir], TextWriter.Null, error));
            File.WriteAllText(patch, """
                {"modId":"demo","tables":{"BuffDefinitions":{"append":[{"key":"bad","fields":{"IsRecovery":true}}]},
                "SkillMineVariations":{"append":[{"key":"bad","fields":{"SkillMinesKey":8}}]}}}
                """);
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", dir], TextWriter.Null, error));
            Assert.Contains("0x01c1", error.ToString());
            Assert.Contains("SkillMinesKey", error.ToString());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void RebuildCacheAndBridgeBuildCheckExportAndClean()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string clientDir = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
            string dataDir = Directory.CreateDirectory(Path.Combine(clientDir, "Data")).FullName;
            string modDir = Directory.CreateDirectory(Path.Combine(clientDir, "Mods", "demo-skill")).FullName;
            string exportDir = Path.Combine(root, "server-export");

            // Minimal stock ClientStrings.datc64 (1 empty row, stride from default schema).
            int stride = AssetPipeline.Dat64.Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("ClientStrings").RowStride;
            byte[] dat = new byte[4 + stride + 8 + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dat, 1);
            dat.AsSpan(4 + stride, 8).Fill(0xBB);
            File.WriteAllBytes(Path.Combine(dataDir, "clientstrings.datc64"), dat);

            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                {"schemaVersion":1,"id":"demo-skill","name":"Demo Skill","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/demo.datpatch.json"]}}
                """);
            Directory.CreateDirectory(Path.Combine(modDir, "patches"));
            File.WriteAllText(Path.Combine(modDir, "patches", "demo.datpatch.json"), """
                {"modId":"demo-skill","tables":{"ClientStrings":{"append":[{"key":"k1","fields":{"Id":"DemoKey","Text":"Hello"}}]}}}
                """);

            // Check reports stale before first build.
            using var checkOut = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["rebuild-cache", "--root", root, "--check", "--json"], checkOut, TextWriter.Null));
            using (var doc = JsonDocument.Parse(checkOut.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("isCurrent").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("hasMergedContent").GetBoolean());
            }

            // Rebuild succeeds and exports server projection bundle.
            using var buildOut = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["rebuild-cache", "--root", root, "--server-export-dir", exportDir, "--json"], buildOut, TextWriter.Null));
            using (var doc = JsonDocument.Parse(buildOut.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("rebuilt").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("isCurrent").GetBoolean());
            }
            Assert.True(File.Exists(Path.Combine(clientDir, "Mods", ".merged-cache", "content-row-map.json")));
            Assert.True(File.Exists(Path.Combine(exportDir, "content-row-map.json")));

            // Subsequent check via InvokeJson reports current.
            string bridgeReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "check-cache",
                rootDirectory = root,
            }));
            using (var doc = JsonDocument.Parse(bridgeReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("isCurrent").GetBoolean());
            }

            // Clean removes .merged-cache/.
            using var cleanOut = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["rebuild-cache", "--root", root, "--clean", "--json"], cleanOut, TextWriter.Null));
            Assert.False(Directory.Exists(Path.Combine(clientDir, "Mods", ".merged-cache")));

            // Waypoint deployed layout: Client/Mods/<id>/files/... + flat .client-mod-state.json toggle.
            string wpModDir = Path.Combine(clientDir, "Mods", "wp-mod");
            Directory.CreateDirectory(Path.Combine(wpModDir, "files", "patches"));
            File.WriteAllText(Path.Combine(wpModDir, "mod.json"), """
                {"schemaVersion":1,"id":"wp-mod","name":"WP Mod","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/wp.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(wpModDir, "files", "patches", "wp.datpatch.json"), """
                {"modId":"wp-mod","tables":{"ClientStrings":{"append":[{"key":"wp1","fields":{"Id":"WpKey","Text":"Hi"}}]}}}
                """);
            File.WriteAllText(Path.Combine(clientDir, "Mods", ".client-mod-state.json"), """{"demo-skill":false,"wp-mod":true}""");
            string wpReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "rebuild-cache",
                rootDirectory = root,
            }));
            using (var doc = JsonDocument.Parse(wpReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("rebuilt").GetBoolean());
                var mods = doc.RootElement.GetProperty("includedMods").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(["wp-mod"], mods);
            }

            // Trailing directory separators on serverExportDirectory and modsDirectory must not break swaps or parent resolution.
            string trailingExport = exportDir + Path.DirectorySeparatorChar;
            string trailingMods = Path.Combine(clientDir, "Mods") + Path.DirectorySeparatorChar;
            string trailingReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "rebuild-cache",
                modsDirectory = trailingMods,
                serverExportDirectory = trailingExport,
            }));
            using (var doc = JsonDocument.Parse(trailingReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("rebuilt").GetBoolean());
            }
            Assert.True(File.Exists(Path.Combine(exportDir, "content-row-map.json")));

            // Deleting a declared merged .datc64 must mark the cache stale on check-cache.
            File.Delete(Path.Combine(clientDir, "Mods", ".merged-cache", "Data", "ClientStrings.datc64"));
            string staleReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "check-cache",
                modsDirectory = trailingMods,
            }));
            using (var doc = JsonDocument.Parse(staleReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("isCurrent").GetBoolean());
            }

            // Missing declared datPatches file in an enabled mod must fail closed instead of silently skipping.
            File.Delete(Path.Combine(wpModDir, "files", "patches", "wp.datpatch.json"));
            string missingPatchReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "rebuild-cache",
                rootDirectory = root,
            }));
            using (var doc = JsonDocument.Parse(missingPatchReply))
            {
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Contains("missing datPatch", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
