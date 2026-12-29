using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class EarlyBootLocaleDiagnosticTests
{
    [Fact]
    public void LoadingMod_WarnsForNonStartupPayloadDirWithEarlyBootFilesAndStaysQuietForClientOrFiles()
    {
        string root = NewRoot();
        try
        {
            var warnings = new List<(string Source, string Message)>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, source, message) =>
            {
                if (level == "WARN") warnings.Add((source, message));
            });

            // Non-standard payloadDir ("custom_assets") with data/languages.dat -> MUST warn.
            string customDir = Path.Combine(root, "mod-custom");
            Directory.CreateDirectory(Path.Combine(customDir, "custom_assets", "data"));
            File.WriteAllBytes(Path.Combine(customDir, "custom_assets", "data", "languages.dat"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(customDir, "mod.json"), """
                {
                  "id": "mod-custom",
                  "version": "1.0.0",
                  "payloadDir": "custom_assets",
                  "nativeClient": { "replaces": ["data/languages.dat"] }
                }
                """, new UTF8Encoding(false));

            // Standard payloadDir ("client") with data/languages.dat -> NO early-boot warning.
            string clientDir = Path.Combine(root, "mod-client");
            Directory.CreateDirectory(Path.Combine(clientDir, "client", "data"));
            File.WriteAllBytes(Path.Combine(clientDir, "client", "data", "languages.dat"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(clientDir, "mod.json"), """
                {
                  "id": "mod-client",
                  "version": "1.0.0",
                  "payloadDir": "client",
                  "nativeClient": { "replaces": ["data/languages.dat"] }
                }
                """, new UTF8Encoding(false));

            // Standard deployed folder ("files") with data/languages.dat -> NO early-boot warning.
            string filesDir = Path.Combine(root, "mod-files");
            Directory.CreateDirectory(Path.Combine(filesDir, "files", "data"));
            File.WriteAllBytes(Path.Combine(filesDir, "files", "data", "languages.dat"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(filesDir, "mod.json"), """
                {
                  "id": "mod-files",
                  "version": "1.0.0",
                  "nativeClient": { "replaces": ["data/languages.dat"] }
                }
                """, new UTF8Encoding(false));

            host.Loader.LoadModsFromDirectory(root);

            (string src, string msg) = Assert.Single(
                warnings, w => w.Message.Contains("t=0", StringComparison.Ordinal));
            Assert.Equal("mod-custom", src);
            Assert.Contains("custom_assets", msg, StringComparison.Ordinal);
            Assert.DoesNotContain(warnings, w => w.Source is "mod-client" or "mod-files");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoadingMod_WarnsWhenUndeclaredLooseUiSettingsIsShadowedByMergedCache()
    {
        string root = NewRoot();
        try
        {
            var warnings = new List<(string Source, string Message)>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, source, message) =>
            {
                if (level == "WARN") warnings.Add((source, message));
            });

            string mergedUiDir = Path.Combine(root, ".merged-cache", "Metadata", "UI");
            Directory.CreateDirectory(mergedUiDir);
            File.WriteAllText(Path.Combine(mergedUiDir, "UISettings.xml"), "<Props id=\"PathOfExile\"/>");

            // Mod with loose UISettings.xml NOT declared in nativeClient.replaces -> MUST warn.
            string undeclaredDir = Path.Combine(root, "locale-undeclared");
            Directory.CreateDirectory(Path.Combine(undeclaredDir, "files", "Metadata", "UI"));
            File.WriteAllText(
                Path.Combine(undeclaredDir, "files", "Metadata", "UI", "UISettings.xml"),
                "<Props id=\"PathOfExile\"/>");
            File.WriteAllText(Path.Combine(undeclaredDir, "mod.json"), """
                { "id": "locale-undeclared", "version": "1.0.0" }
                """, new UTF8Encoding(false));

            // Mod with loose UISettings.xml declared in nativeClient.replaces -> NO shadowing warning.
            string declaredDir = Path.Combine(root, "locale-declared");
            Directory.CreateDirectory(Path.Combine(declaredDir, "files", "Metadata", "UI"));
            File.WriteAllText(
                Path.Combine(declaredDir, "files", "Metadata", "UI", "UISettings.xml"),
                "<Props id=\"PathOfExile\"/>");
            File.WriteAllText(Path.Combine(declaredDir, "mod.json"), """
                {
                  "id": "locale-declared",
                  "version": "1.0.0",
                  "nativeClient": { "replaces": ["Metadata/UI/UISettings.xml"] }
                }
                """, new UTF8Encoding(false));

            host.Loader.LoadModsFromDirectory(root);

            (string src, string msg) = Assert.Single(
                warnings, w => w.Message.Contains("shadows it", StringComparison.Ordinal));
            Assert.Equal("locale-undeclared", src);
            Assert.Contains("nativeClient.replaces", msg, StringComparison.Ordinal);
            Assert.DoesNotContain(warnings, w => w.Source == "locale-declared");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoadingMod_NormalizesDotAndDoubleSlashInDeclaredReplacesAndSkipsNonEarlyBootReplaces()
    {
        string root = NewRoot();
        try
        {
            var warnings = new List<(string Source, string Message)>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, source, message) =>
            {
                if (level == "WARN") warnings.Add((source, message));
            });

            string mergedUiDir = Path.Combine(root, ".merged-cache", "Metadata", "UI");
            Directory.CreateDirectory(mergedUiDir);
            File.WriteAllText(Path.Combine(mergedUiDir, "UISettings.xml"), "<Props id=\"PathOfExile\"/>");

            // 1. Declared replaces with './' and '//' segments must normalize to metadata/ui/uisettings.xml (no shadowing warning).
            string normDir = Path.Combine(root, "locale-norm");
            Directory.CreateDirectory(Path.Combine(normDir, "files", "Metadata", "UI"));
            File.WriteAllText(
                Path.Combine(normDir, "files", "Metadata", "UI", "UISettings.xml"),
                "<Props id=\"PathOfExile\"/>");
            File.WriteAllText(Path.Combine(normDir, "mod.json"), """
                {
                  "id": "locale-norm",
                  "version": "1.0.0",
                  "nativeClient": { "replaces": ["./Metadata//UI/./UISettings.xml"] }
                }
                """, new UTF8Encoding(false));

            // 2. Non-startup payloadDir with non-early-boot replaces (e.g. Art/Textures/*.dds) must NOT emit t=0 warning.
            string nonEarlyDir = Path.Combine(root, "art-custom-dir");
            Directory.CreateDirectory(Path.Combine(nonEarlyDir, "custom_assets", "Art", "Textures"));
            File.WriteAllBytes(Path.Combine(nonEarlyDir, "custom_assets", "Art", "Textures", "foo.dds"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(nonEarlyDir, "mod.json"), """
                {
                  "id": "art-custom-dir",
                  "version": "1.0.0",
                  "payloadDir": "custom_assets",
                  "nativeClient": { "replaces": ["Art/Textures/foo.dds"] }
                }
                """, new UTF8Encoding(false));

            host.Loader.LoadModsFromDirectory(root);

            Assert.DoesNotContain(warnings, w => w.Source == "locale-norm" && w.Message.Contains("shadows it", StringComparison.Ordinal));
            Assert.DoesNotContain(warnings, w => w.Source == "art-custom-dir" && w.Message.Contains("t=0", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeVirtualFileRegistration_WarnsForLateEarlyBootLocalePathsOnly()
    {
        string root = NewRoot();
        try
        {
            var warnings = new List<(string Source, string Message)>();
            using var bridge = new SimulatedNativeBridge();
            using var host = NewHost(bridge, root, (level, source, message) =>
            {
                if (level == "WARN") warnings.Add((source, message));
            });

            var mod = new LateLocaleOverrideTestMod();
            var manifest = new ClientModManifest(
                Id: "late-locale-mod",
                Name: "Late Locale Mod",
                Version: "1.0.0");
            host.Loader.LoadInProcessMod(manifest, mod, root);

            Assert.Equal(2, warnings.Count(w =>
                w.Source == "late-locale-mod" && w.Message.Contains("t=0", StringComparison.Ordinal)));
            Assert.Contains(warnings, w =>
                w.Message.Contains("data/languages.dat", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(warnings, w =>
                w.Message.Contains("Metadata/UI/UISettings.xml", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(warnings, w =>
                w.Message.Contains("icon.dds", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class LateLocaleOverrideTestMod : IClientMod
    {
        public void Load(IClientContext context)
        {
            context.Game.Files.RegisterVirtualFile("data/languages.dat", new byte[] { 1, 2, 3, 4 });
            context.Game.Files.RegisterVirtualTextFile("Metadata/UI/UISettings.xml", "<Props id=\"PathOfExile\"/>");
            context.Game.Files.RegisterVirtualFile(
                "Art/Textures/Mods/late-locale-mod/icon.dds", new byte[] { 1, 2, 3, 4 });
        }

        public void Unload() { }
    }

    private static ClientHostRuntime NewHost(
        SimulatedNativeBridge bridge,
        string modsRoot,
        Action<string, string, string> log) =>
        new(bridge, new ClientHostOptions
        {
            ModsRootDirectory = modsRoot,
            AutoMountMergedCache = false,
            EnableModConfigMenu = false,
            LogSink = log,
        });

    private static string NewRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lece-early-boot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
