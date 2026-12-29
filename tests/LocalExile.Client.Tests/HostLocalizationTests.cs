using System.Reflection;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using Xunit;

namespace LocalExile.Client.Tests;

[CollectionDefinition("HostLocalizationSerial", DisableParallelization = true)]
public sealed class HostLocalizationSerialCollectionDefinition;

/// <summary>English remains the default host language; only explicit Simplified Chinese tags opt into the optional translation.</summary>
[Collection("HostLocalizationSerial")]
public sealed class HostLocalizationTests
{
    private static void WithLanguage(string? language, Action test)
    {
        string? previous = Environment.GetEnvironmentVariable("LECE_LANGUAGE");
        try
        {
            Environment.SetEnvironmentVariable("LECE_LANGUAGE", language);
            LeceText.ResetLanguageForTests();
            test();
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_LANGUAGE", previous);
            LeceText.ResetLanguageForTests();
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("zh-Hans", true)]
    [InlineData("zh-Hans-CN", true)]
    [InlineData("zh-Hans-", false)]
    [InlineData("zh-CN", true)]
    [InlineData("zh-SG", true)]
    [InlineData("zh-Hant", false)]
    [InlineData("zh-TW", false)]
    [InlineData("zh-HK", false)]
    [InlineData("zh-MO", false)]
    [InlineData("Traditional Chinese", false)]
    [InlineData("Chinese", false)]
    [InlineData("zh_CN", false)]
    [InlineData("zh_SG", false)]
    [InlineData("zh_Hans", false)]
    [InlineData("zh-CN-x-private", false)]
    [InlineData("en", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LeceText_OnlyAcceptsExplicitSimplifiedChineseTags(string? language, bool expected)
    {
        Assert.Equal(expected, LeceText.IsSimplifiedChinese(language));
    }

    [Fact]
    public void LeceText_EnglishIsDefault_AndSimplifiedChineseIsOptIn()
    {
        WithLanguage(null, () =>
        {
            Assert.False(LeceText.IsZh);
            Assert.Null(LeceText.CapturedLanguage);
            Assert.Equal("Mods", LeceText.T("Mods", "模组"));
            Assert.Equal("Mods", EscapeMenuPatcher.LocalizedModsButtonLabel);
        });

        WithLanguage("zh-Hans", () =>
        {
            Assert.True(LeceText.IsZh);
            Assert.Equal("zh-Hans", LeceText.CapturedLanguage);
            Assert.Equal("模组", LeceText.T("Mods", "模组"));
            Assert.Equal("模组", EscapeMenuPatcher.LocalizedModsButtonLabel);

            // The first-use snapshot stays Chinese even if the process environment is changed later.
            Environment.SetEnvironmentVariable("LECE_LANGUAGE", "en");
            Assert.True(LeceText.IsZh);
            Assert.Equal("zh-Hans", LeceText.CapturedLanguage);
            Assert.Equal("模组", LeceText.T("Mods", "模组"));
        });

        WithLanguage("zh-TW", () =>
        {
            Assert.False(LeceText.IsZh);
            Assert.Equal("Mods", LeceText.T("Mods", "模组"));
            Assert.Equal("Mods", EscapeMenuPatcher.LocalizedModsButtonLabel);
        });
    }

    [Fact]
    public void LocalizedFallbackUi_UsesSimplifiedChineseAndScFontsOnlyWhenOptedIn()
    {
        WithLanguage(null, () =>
        {
            Assert.Contains("text = \"Mods\";", ModConfigMenuService.BuildFallbackModsButtonUi(), StringComparison.Ordinal);
            string ui = ModConfigMenuService.BuildNativeFallbackUi();
            Assert.Contains("text = \"LECE Mod Configuration Menu\";", ui, StringComparison.Ordinal);
            Assert.Contains("font = Fonts.Normal;", ui, StringComparison.Ordinal);
            Assert.Contains("font = Fonts.SmallNormal;", ui, StringComparison.Ordinal);
            Assert.DoesNotContain("Fonts.SmallNormalSC", ui, StringComparison.Ordinal);
        });

        WithLanguage("zh-Hans", () =>
        {
            string button = ModConfigMenuService.BuildFallbackModsButtonUi();
            Assert.Contains("text = \"模组\";", button, StringComparison.Ordinal);
            Assert.DoesNotContain("模組", button, StringComparison.Ordinal);

            string ui = ModConfigMenuService.BuildNativeFallbackUi();
            Assert.Contains("text = \"LECE 模组配置菜单\";", ui, StringComparison.Ordinal);
            Assert.Contains("text = \"应用/保存\";", ui, StringComparison.Ordinal);
            Assert.DoesNotContain("模組", ui, StringComparison.Ordinal);
            Assert.DoesNotContain("font = Fonts.Normal;", ui, StringComparison.Ordinal);
            Assert.DoesNotContain("font = Fonts.SmallNormal;", ui, StringComparison.Ordinal);
            Assert.Contains("font = Fonts.NormalSC;", ui, StringComparison.Ordinal);
            Assert.Contains("font = Fonts.SmallNormalSC;", ui, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void HostSchema_KeepsCanonicalGeneralCategoryAndApplies_WhenChineseIsActive()
    {
        WithLanguage("zh-Hans", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "lece-host-i18n-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var bridge = new SimulatedNativeBridge();
                using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                {
                    ModsRootDirectory = tempRoot,
                    AutoMountMergedCache = false,
                    StartupChatBannerEnabled = true,
                });
                runtime.Start();

                McmSettingsSchema? schema = runtime.ModConfigMenu!.GetModSchema(LoaderMcmHostAdapter.HostModId);
                Assert.NotNull(schema);
                McmSettingField field = Assert.Single(schema!.Fields);
                Assert.Equal("General", field.Category);
                Assert.Equal("now", field.Applies);
                Assert.Equal("启动时世界进入聊天问候", field.Label);
                Assert.Equal("LECE 宿主", schema.Title);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    public void LeceCjkFont_EnglishNeverLoads_AndMissingFontBacksOffBetweenAttempts()
    {
        WithLanguage(null, () =>
        {
            int loads = 0;
            var english = new LeceCjkFont((_, _, _) => { loads++; return new OverlayFontHandle(1); }, _ => { });
            Assert.False(english.EnsureFont());
            Assert.Equal(0, english.LoadAttempts);
            Assert.Equal(0, loads);
            english.Dispose();
        });

        WithLanguage("zh-Hans", () =>
        {
            long now = 1_000;
            int loads = 0;
            var missing = new LeceCjkFont(
                (path, size, range) =>
                {
                    loads++;
                    Assert.Equal(LeceCjkFont.FontVirtualPath, path);
                    Assert.Equal(LeceCjkFont.FontSizePixels, size);
                    Assert.Equal(OverlayFontGlyphRange.ChineseSimplified, range);
                    return default;
                },
                _ => { },
                tickProvider: () => now);

            Assert.False(missing.EnsureFont());
            Assert.Equal(1, loads);
            Assert.Equal(1, missing.LoadAttempts);

            // Repeated frames inside the backoff window must not touch the loader again.
            for (int i = 0; i < 20; i++)
            {
                Assert.False(missing.EnsureFont());
            }

            Assert.Equal(1, loads);
            now += LeceCjkFont.RetryIntervalMs - 1;
            Assert.False(missing.EnsureFont());
            Assert.Equal(1, loads);
            now += 1;
            Assert.False(missing.EnsureFont());
            Assert.Equal(2, loads);
            missing.Dispose();
        });
    }

    [Fact]
    public void LeceCjkFont_LoadsOnce_ReusesValidHandle_AndReleasesItOnDispose()
    {
        WithLanguage("zh-Hans", () =>
        {
            long now = 1_000;
            int destroys = 0;
            OverlayFontHandle destroyed = default;
            var helper = new LeceCjkFont(
                (_, _, _) => new OverlayFontHandle(42),
                handle =>
                {
                    destroys++;
                    destroyed = handle;
                },
                tickProvider: () => now);

            Assert.True(helper.EnsureFont());
            Assert.True(helper.HasFont);
            Assert.True(helper.EnsureFont());
            Assert.Equal(1, helper.LoadAttempts);

            helper.Dispose();
            Assert.Equal(1, destroys);
            Assert.Equal(new OverlayFontHandle(42), destroyed);
            Assert.False(helper.HasFont);

            // A late render after Dispose must not reload or push.
            Assert.False(helper.EnsureFont());
            Assert.Equal(1, helper.LoadAttempts);
            helper.Dispose();
            Assert.Equal(1, destroys);
        });
    }

    [Fact]
    public void Mcm_DoesNotLoadCjkFontWhileClosed_AndDoesNotRetryEveryFrameWhenFontIsMissing()
    {
        WithLanguage("zh-Hans", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "lece-mcm-i18n-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var bridge = new SimulatedNativeBridge();
                using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                {
                    ModsRootDirectory = tempRoot,
                    AutoMountMergedCache = false,
                    StartupChatBannerEnabled = true,
                });
                runtime.Start();
                runtime.Overlay.IsVisible = true;

                // Overlay is visible, but MCM is closed: the Chinese font must not be requested.
                runtime.TickFrame();
                Assert.Equal(0, runtime.ModConfigMenu!.CjkFontLoadAttempts);
                Assert.False(runtime.ModConfigMenu.HasCjkFont);

                // Opening with hkyt.ttf absent makes one attempt, then backs off instead of retrying every frame.
                runtime.ModConfigMenu.Open();
                runtime.TickFrame();
                Assert.Equal(1, runtime.ModConfigMenu.CjkFontLoadAttempts);
                Assert.False(runtime.ModConfigMenu.HasCjkFont);
                runtime.TickFrame();
                runtime.TickFrame();
                Assert.Equal(1, runtime.ModConfigMenu.CjkFontLoadAttempts);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    public void Mcm_LoadsChineseFontOnce_WhenVirtualFontIsAvailable_AndEmitsBalancedFrame()
    {
        WithLanguage("zh-Hans", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "lece-mcm-i18n-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            var logs = new List<(string Level, string Source, string Message)>();
            try
            {
                var bridge = new SimulatedNativeBridge();
                using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                {
                    ModsRootDirectory = tempRoot,
                    AutoMountMergedCache = false,
                    StartupChatBannerEnabled = true,
                    LogSink = (level, source, message) => logs.Add((level, source, message)),
                });
                runtime.Start();

                byte[] fakeTtf = new byte[256];
                fakeTtf[0] = 0x00; fakeTtf[1] = 0x01; fakeTtf[2] = 0x00; fakeTtf[3] = 0x00;
                using IDisposable fontReg = runtime.FileOverlayService.RegisterVirtualFile(LeceCjkFont.FontVirtualPath, fakeTtf);

                runtime.ModConfigMenu!.Open();
                runtime.TickFrame();

                Assert.True(runtime.ModConfigMenu.HasCjkFont);
                Assert.Equal(1, runtime.ModConfigMenu.CjkFontLoadAttempts);
                byte[] frame = bridge.LastSubmittedOverlayFrame;
                Assert.True(frame.Length > 128);
                Assert.Contains(logs, l => l.Message.Contains("MCM Chinese font loaded", StringComparison.Ordinal));
                Assert.DoesNotContain(logs, l => l.Source == "overlay" && l.Level is "WARN" or "ERROR");

                runtime.TickFrame();
                Assert.Equal(1, runtime.ModConfigMenu.CjkFontLoadAttempts);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    public void ChineseFallbackLayouts_LoadInUiService_WithScFonts()
    {
        WithLanguage("zh-Hans", () =>
        {
            var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });
            runtime.Start();

            string fallbackUi = ModConfigMenuService.BuildNativeFallbackUi();
            string fallbackBtnUi = ModConfigMenuService.BuildFallbackModsButtonUi();
            using IDisposable regFallback = runtime.FileOverlayService.RegisterVirtualTextFile(ModConfigMenuService.NativeFallbackUiPath, fallbackUi);
            using IDisposable regBtn = runtime.FileOverlayService.RegisterVirtualTextFile(ModConfigMenuService.FallbackModsButtonUiPath, fallbackBtnUi);

            IUiWindow fallbackWin = runtime.Ui.Load(ModConfigMenuService.NativeFallbackUiPath, "zh_fallback");
            Assert.Equal("LECE 模组配置菜单", fallbackWin.Find<ILabel>("mcm_title")!.Text);
            Assert.Equal("应用/保存", fallbackWin.Find<IButton>("mcm_apply_btn")!.Text);
            Assert.Equal("关闭", fallbackWin.Find<IButton>("mcm_close_btn")!.Text);
            Assert.Equal("Fonts.NormalSC", ((UiControlNode)fallbackWin.Find<IButton>("mcm_apply_btn")!).GetProperty("font"));
            Assert.Equal("Fonts.SmallNormalSC", ((UiControlNode)fallbackWin.Find<ILabel>("mcm_keybinds_summary")!).GetProperty("font"));
            fallbackWin.Close();

            IUiWindow btnWin = runtime.Ui.Load(ModConfigMenuService.FallbackModsButtonUiPath, "zh_btn");
            Assert.Equal("模组", btnWin.Find<IButton>(EscapeMenuPatcher.ModsButtonId)!.Text);
            btnWin.Close();
        });
    }

    [Fact]
    public void BuiltInModSettingsTab_DescriptorIsChinese_WhenChineseIsActive()
    {
        WithLanguage("zh-Hans", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "lece-builtin-i18n-" + Guid.NewGuid().ToString("N"));
            string modDir = Path.Combine(tempRoot, "alpha-mod");
            Directory.CreateDirectory(modDir);
            try
            {
                File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                    {
                      "id": "alpha-mod",
                      "name": "Alpha Mod",
                      "version": "1.0.0",
                      "author": "Tester",
                      "description": "Localization test mod",
                      "sdkVersionRange": ">=1.0.0 <2.0.0",
                      "enabled": true
                    }
                    """);
                File.WriteAllText(Path.Combine(modDir, "settings.json"), """
                    {
                      "version": 1,
                      "settings": {
                        "enabled": { "type": "bool", "label": "Enabled", "default": true }
                      }
                    }
                    """);

                var bridge = new SimulatedNativeBridge();
                using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                {
                    ModsRootDirectory = tempRoot,
                    AutoMountMergedCache = false,
                    EnableModConfigMenu = false,
                    EnableBuiltInModSettingsTab = true,
                });
                runtime.Start();
                runtime.Loader.LoadModsFromDirectory(tempRoot);

                OverlayRegisteredTab tab = Assert.Single(runtime.Overlay.RegisteredTabs, t => t.Descriptor.Id == "lece.mod_settings");
                Assert.Equal("模组设置", tab.Descriptor.Label);
                Assert.Equal("为已加载的 LECE 模组自动生成的设置编辑器", tab.Descriptor.Summary);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    [Fact]
    public void ClientModManifest_ParsesLocalizedMetadata_AndKeepsEnglishDefault()
    {
        const string json = """
            {
              "id": "mirage",
              "name": "Mirage",
              "description": "The Mirage league (3.28): Faridun's captive djinn, Wishes and mirage areas in maps.",
              "author": "ShadowGhost31",
              "version": "0.3.0",
              "localizedNames": { "zh-Hans": "沙海幻境" },
              "localizedDescriptions": { "zh-Hans": "沙海幻境联盟（3.28）：法里顿人囚禁的巨灵、愿景，以及地图中的沙海幻境区域。" }
            }
            """;

        ClientModManifest manifest = ClientModManifest.Parse(json);
        Assert.Equal("Mirage", manifest.Name);
        Assert.Equal("The Mirage league (3.28): Faridun's captive djinn, Wishes and mirage areas in maps.", manifest.Description);
        Assert.Equal("Mirage", manifest.DisplayNameFor(null));
        Assert.Equal("Mirage", manifest.DisplayNameFor("en"));
        Assert.Equal("Mirage", manifest.DisplayNameFor("zh-Hant"));
        Assert.Equal("沙海幻境", manifest.DisplayNameFor("zh-Hans"));
        Assert.Equal("沙海幻境", manifest.DisplayNameFor("zh-Hans-CN"));
        Assert.Equal("沙海幻境", manifest.DisplayNameFor("zh-CN"));
        Assert.Equal("The Mirage league (3.28): Faridun's captive djinn, Wishes and mirage areas in maps.", manifest.DescriptionFor("en"));
        Assert.Equal("沙海幻境联盟（3.28）：法里顿人囚禁的巨灵、愿景，以及地图中的沙海幻境区域。", manifest.DescriptionFor("zh-Hans"));
        Assert.Equal("沙海幻境联盟（3.28）：法里顿人囚禁的巨灵、愿景，以及地图中的沙海幻境区域。", manifest.DescriptionFor("zh-CN"));
    }

    [Fact]
    public void ClientModManifest_LocalizedLookup_DoesNotUseBareZhForTraditionalChinese_AndTrimsKeys()
    {
        const string json = """
            {
              "id": "mirage",
              "name": "Mirage",
              "description": "English description",
              "author": "ShadowGhost31",
              "version": "0.3.0",
              "localizedNames": { "zh": "泛用中文", " zh-Hans ": "沙海幻境" },
              "localizedDescriptions": { "zh": "泛用描述", " zh-Hans ": "沙海幻境描述" }
            }
            """;

        ClientModManifest manifest = ClientModManifest.Parse(json);
        Assert.Equal("Mirage", manifest.DisplayNameFor("zh-Hant"));
        Assert.Equal("Mirage", manifest.DisplayNameFor("zh-TW"));
        Assert.Equal("Mirage", manifest.DisplayNameFor("zh-Hans-"));
        Assert.Equal("泛用中文", manifest.DisplayNameFor("zh"));
        Assert.Equal("沙海幻境", manifest.DisplayNameFor("zh-Hans"));
        Assert.Equal("沙海幻境", manifest.DisplayNameFor("zh-Hans-CN"));
        Assert.Equal("English description", manifest.DescriptionFor("zh-Hant"));
        Assert.Equal("English description", manifest.DescriptionFor("zh-Hans-"));
        Assert.Equal("泛用描述", manifest.DescriptionFor("zh"));
        Assert.Equal("沙海幻境描述", manifest.DescriptionFor("zh-Hans"));
    }

    [Fact]
    public void ClientModManifest_KeepsPrimaryConstructorSignature_ForLocalizedMetadata()
    {
        // Localized metadata is additive: the upstream 16-parameter primary constructor must stay
        // exactly as it is so already-compiled mods keep binding to it (no ABI break).
        ConstructorInfo primary = Assert.Single(typeof(ClientModManifest).GetConstructors());
        ParameterInfo[] parameters = primary.GetParameters();
        Assert.Equal(16, parameters.Length);
        string[] names = [.. parameters.Select(static p => p.Name ?? string.Empty)];
        Assert.Equal(["Id", "Name", "Version", "Author", "Description", "SdkVersionRange", "Assembly", "PayloadDir", "Depends", "Replaces", "RawAccess", "RawAccessJustification", "PayloadHash", "Enabled", "BundleSha256", "DatPatches"], names);

        // The localized members are init-only properties, never constructor parameters.
        foreach (string name in (string[])["LocalizedNames", "LocalizedDescriptions"])
        {
            PropertyInfo property = typeof(ClientModManifest).GetProperty(name, BindingFlags.Public | BindingFlags.Instance)!;
            Assert.NotNull(property);
            Assert.True(property.CanWrite);
            MethodInfo? setter = property.SetMethod;
            Assert.NotNull(setter);
            Assert.Contains("IsExternalInit", setter.ReturnParameter.GetRequiredCustomModifiers().Select(static m => m.Name));
            Assert.DoesNotContain(name, parameters.Select(static p => p.Name));
        }
    }

    [Fact]
    public void ModRegistry_ModInfo_UsesLocalizedMetadataOnlyInSimplifiedChineseMode()
    {
        void Verify(string? language, string expectedName, string expectedDescription)
        {
            WithLanguage(language, () =>
            {
                string tempRoot = Path.Combine(Path.GetTempPath(), "lece-modinfo-i18n-" + Guid.NewGuid().ToString("N"));
                string modDir = Path.Combine(tempRoot, "mirage");
                Directory.CreateDirectory(modDir);
                try
                {
                    File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                        {
                          "id": "mirage",
                          "name": "Mirage",
                          "description": "The Mirage league (3.28).",
                          "author": "ShadowGhost31",
                          "version": "0.3.0",
                          "localizedNames": { "zh-Hans": "沙海幻境" },
                          "localizedDescriptions": { "zh-Hans": "沙海幻境联盟（3.28）。" },
                          "sdkVersionRange": ">=1.0.0 <2.0.0",
                          "enabled": true
                        }
                        """);

                    var bridge = new SimulatedNativeBridge();
                    using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                    {
                        ModsRootDirectory = tempRoot,
                        AutoMountMergedCache = false,
                        EnableModConfigMenu = true,
                    });
                    runtime.Start();
                    runtime.Loader.LoadModsFromDirectory(tempRoot);

                    // ModInfo is the single metadata source every host surface reads (MCM, the built-in
                    // Mod Settings tab, mod events), so it must already carry the localized text.
                    ModInfo info = Assert.Single(runtime.Mods.GetLoadedMods(), m => m.Id == "mirage");
                    // The canonical name/description stay the upstream English ones (logs, diagnostics, matching).
                    Assert.Equal("Mirage", info.Name);
                    Assert.Equal("The Mirage league (3.28).", info.Description);
                    // Every host surface renders the display fields, which carry the localized text.
                    Assert.Equal(expectedName, info.DisplayNameOrName);
                    Assert.Equal(expectedDescription, info.DisplayDescriptionOrDescription);
                }
                finally
                {
                    TryDeleteDirectory(tempRoot);
                }
            });
        }

        Verify(null, "Mirage", "The Mirage league (3.28).");
        Verify("en", "Mirage", "The Mirage league (3.28).");
        Verify("zh-Hant", "Mirage", "The Mirage league (3.28).");
        Verify("zh-Hans", "沙海幻境", "沙海幻境联盟（3.28）。");
    }

    [Fact]
    public void McmEntries_LiveRegistryAdapter_UsesLocalizedMetadataOnlyInSimplifiedChineseMode()
    {
        void Verify(string? language, string expectedName, string expectedDescription)
        {
            WithLanguage(language, () =>
            {
                string tempRoot = Path.Combine(Path.GetTempPath(), "lece-registry-i18n-" + Guid.NewGuid().ToString("N"));
                string modDir = Path.Combine(tempRoot, "mirage");
                Directory.CreateDirectory(modDir);
                try
                {
                    File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                        {
                          "id": "mirage",
                          "name": "Mirage",
                          "description": "The Mirage league (3.28).",
                          "author": "ShadowGhost31",
                          "version": "0.3.0",
                          "localizedNames": { "zh-Hans": "沙海幻境" },
                          "localizedDescriptions": { "zh-Hans": "沙海幻境联盟（3.28）。" },
                          "sdkVersionRange": ">=1.0.0 <2.0.0",
                          "enabled": true
                        }
                        """);

                    var bridge = new SimulatedNativeBridge();
                    using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                    {
                        ModsRootDirectory = tempRoot,
                        AutoMountMergedCache = false,
                        EnableModConfigMenu = true,
                    });
                    runtime.Start();
                    runtime.Loader.LoadModsFromDirectory(tempRoot);

                    // The live host path uses the registry-backed adapter, not LoaderMcmHostAdapter.
                    McmModEntry entry = Assert.Single(runtime.McmEntriesForTests, m => m.Id == "mirage");
                    Assert.Equal(expectedName, entry.Name);
                    Assert.Equal(expectedDescription, entry.Description);
                }
                finally
                {
                    TryDeleteDirectory(tempRoot);
                }
            });
        }

        Verify(null, "Mirage", "The Mirage league (3.28).");
        Verify("en", "Mirage", "The Mirage league (3.28).");
        Verify("zh-Hant", "Mirage", "The Mirage league (3.28).");
        Verify("zh-Hans", "沙海幻境", "沙海幻境联盟（3.28）。");
    }

    [Fact]
    public void McmModEntries_UseLocalizedMetadataOnlyInSimplifiedChineseMode()
    {
        void Verify(string? language, string expectedName, string expectedDescription)
        {
            WithLanguage(language, () =>
            {
                string tempRoot = Path.Combine(Path.GetTempPath(), "lece-metadata-i18n-" + Guid.NewGuid().ToString("N"));
                string modDir = Path.Combine(tempRoot, "mirage");
                Directory.CreateDirectory(modDir);
                try
                {
                    File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                        {
                          "id": "mirage",
                          "name": "Mirage",
                          "description": "The Mirage league (3.28).",
                          "author": "ShadowGhost31",
                          "version": "0.3.0",
                          "localizedNames": { "zh-Hans": "沙海幻境" },
                          "localizedDescriptions": { "zh-Hans": "沙海幻境联盟（3.28）。" },
                          "sdkVersionRange": ">=1.0.0 <2.0.0",
                          "enabled": true
                        }
                        """);

                    var bridge = new SimulatedNativeBridge();
                    using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                    {
                        ModsRootDirectory = tempRoot,
                        AutoMountMergedCache = false,
                        EnableModConfigMenu = false,
                        EnableBuiltInModSettingsTab = true,
                    });
                    runtime.Start();
                    runtime.Loader.LoadModsFromDirectory(tempRoot);

                    var adapter = new LoaderMcmHostAdapter(runtime.Loader, tempRoot, includeHostEntry: false);
                    McmModEntry entry = Assert.Single(adapter.GetMods(), m => m.Id == "mirage");
                    Assert.Equal(expectedName, entry.Name);
                    Assert.Equal(expectedDescription, entry.Description);
                }
                finally
                {
                    TryDeleteDirectory(tempRoot);
                }
            });
        }

        Verify(null, "Mirage", "The Mirage league (3.28).");
        Verify("en", "Mirage", "The Mirage league (3.28).");
        Verify("zh-Hant", "Mirage", "The Mirage league (3.28).");
        Verify("zh-Hans", "沙海幻境", "沙海幻境联盟（3.28）。");
    }

    [Fact]
    public void LeceCjkFont_MissingFontFile_LogsOnceAndBacksOffUntilRetry()
    {
        WithLanguage("zh-Hans", () =>
        {
            long now = 1_000;
            int loads = 0;
            var logs = new List<string>();
            var missing = new LeceCjkFont(
                (path, size, range) =>
                {
                    loads++;
                    Assert.Equal(LeceCjkFont.FontVirtualPath, path);
                    throw new FileNotFoundException("hkyt.ttf is absent from this client", path);
                },
                _ => { },
                (level, category, message) => logs.Add($"{level}:{category}:{message}"),
                () => now);

            Assert.False(missing.EnsureFont());
            Assert.Equal(1, loads);
            Assert.Equal(1, missing.LoadAttempts);
            Assert.False(missing.HasFont);
            Assert.Single(logs);
            Assert.Contains("WARN:mcm:", logs[0]);
            Assert.Contains("hkyt.ttf is absent", logs[0]);

            // The missing font backs off: repeated frames inside the retry window do not call the loader again.
            for (int i = 0; i < 20; i++)
            {
                Assert.False(missing.EnsureFont());
            }

            Assert.Equal(1, loads);
            Assert.Single(logs);

            now += LeceCjkFont.RetryIntervalMs - 1;
            Assert.False(missing.EnsureFont());
            Assert.Equal(1, loads);

            now += 1;
            Assert.False(missing.EnsureFont());
            Assert.Equal(2, loads);
            Assert.Equal(2, missing.LoadAttempts);
            missing.Dispose();
        });
    }

    [Fact]
    public void DrawModSettingsImGuiTab_DrawsChineseBody_WhenChineseIsActive()
    {
        WithLanguage("zh-Hans", () =>
        {
            IOverlayDraw ui = RecordingOverlayDraw.Create();
            ModSettingsService.DrawModSettingsImGuiTab(ui, CreateRegistry());
            var texts = ((RecordingOverlayDraw)ui).Texts;
            Assert.Contains("LECE 模组设置（已加载 1 个模组）", texts);
            Assert.Contains("启用", texts);
            Assert.Contains("说明文字", texts);
            Assert.Contains("恢复默认", texts);
            Assert.DoesNotContain("LECE Mod Settings (1 loaded mod(s))", texts);
            Assert.DoesNotContain("Reset to Defaults", texts);
        });
    }

    [Fact]
    public void DrawModSettingsImGuiTab_DrawsEnglishBody_ByDefault()
    {
        WithLanguage(null, () =>
        {
            IOverlayDraw ui = RecordingOverlayDraw.Create();
            ModSettingsService.DrawModSettingsImGuiTab(ui, CreateRegistry());
            var texts = ((RecordingOverlayDraw)ui).Texts;
            Assert.Contains("LECE Mod Settings (1 loaded mod(s))", texts);
            Assert.Contains("Reset to Defaults", texts);
            Assert.DoesNotContain("LECE 模组设置（已加载 1 个模组）", texts);
        });
    }

    private static IModRegistryService CreateRegistry()
    {
        IModSettingsService settings = DispatchProxy.Create<IModSettingsService, FakeModSettings>();
        var fakeSettings = (FakeModSettings)settings;
        fakeSettings.SchemaValue = new ModSettingsSchema("alpha", "Alpha", [new ModSettingField("enabled", "启用", ModSettingKind.Bool, true, "说明文字")]);
        fakeSettings.Values = new Dictionary<string, object?> { ["enabled"] = true };
        IModRegistryService registry = DispatchProxy.Create<IModRegistryService, FakeModRegistry>();
        var fakeRegistry = (FakeModRegistry)registry;
        fakeRegistry.Mods = [new ModInfo("alpha", "Alpha Mod", "1.0.0", "author", "desc", "dir", "data", 1, false, null, 0, null, true, new PerModProfilerStats(), [], [], [])];
        fakeRegistry.Settings = settings;
        return registry;
    }

    [Fact]
    public void EscapeMenuPatcher_PreservesOriginalPublicConstAndPatchSignature()
    {
        FieldInfo field = typeof(EscapeMenuPatcher).GetField(nameof(EscapeMenuPatcher.ModsButtonLabel), BindingFlags.Public | BindingFlags.Static)!;
        Assert.True(field.IsLiteral);
        Assert.True(field.IsStatic);
        Assert.Equal("Mods", field.GetRawConstantValue());

        MethodInfo method = typeof(EscapeMenuPatcher).GetMethod(nameof(EscapeMenuPatcher.PatchEscapeMenuUi), BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(string)])!;
        Assert.NotNull(method);
        ParameterInfo[] parameters = method.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.True(parameters[1].HasDefaultValue);
        Assert.Equal("Mods", parameters[1].DefaultValue);
    }

    [Fact]
    public void ModConfigMenuService_MatchesCanonicalEnglishSearchAndRendersLocalizedNativeBadgesInZhHans()
    {
        WithLanguage("zh-Hans", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "lece-mcm-zh-search-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                string mirageDir = Path.Combine(tempRoot, "mirage");
                Directory.CreateDirectory(mirageDir);
                File.WriteAllText(Path.Combine(mirageDir, "mod.json"), """
                    {
                      "id": "mirage",
                      "name": "Mirage",
                      "description": "The Mirage league (3.28).",
                      "author": "ShadowGhost31",
                      "version": "0.3.0",
                      "localizedNames": { "zh-Hans": "沙海幻境" },
                      "localizedDescriptions": { "zh-Hans": "沙海幻境联盟（3.28）。" },
                      "sdkVersionRange": ">=1.0.0 <2.0.0",
                      "enabled": true
                    }
                    """);

                string disabledDir = Path.Combine(tempRoot, "disabled-mod");
                Directory.CreateDirectory(disabledDir);
                File.WriteAllText(Path.Combine(disabledDir, "mod.json"), """
                    {
                      "id": "disabled-mod",
                      "name": "Disabled Helper",
                      "description": "Disabled test mod.",
                      "author": "Tester",
                      "version": "1.0.0",
                      "sdkVersionRange": ">=1.0.0 <2.0.0",
                      "enabled": true
                    }
                    """);

                var sim = new SimulatedNativeBridge();
                var bridge = new ModConfigMenuAndBannerTests.OverlayUnavailableBridge(sim);
                using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
                {
                    ModsRootDirectory = tempRoot,
                    AutoMountMergedCache = false,
                    EnableModConfigMenu = false,
                    EnableBuiltInModSettingsTab = false,
                });
                runtime.Start();
                runtime.Loader.LoadModsFromDirectory(tempRoot);

                LoadedClientMod mirageMod = Assert.IsType<LoadedClientMod>(runtime.Loader.GetMod("mirage"));
                mirageMod.FaultCount = 1;
                LoadedClientMod disabledMod = Assert.IsType<LoadedClientMod>(runtime.Loader.GetMod("disabled-mod"));
                disabledMod.IsDisabled = true;

                using var mcm = new ModConfigMenuService(runtime, new McmServiceOptions
                {
                    ModsRootDirectory = tempRoot,
                    IncludeHostSettingsEntry = false,
                });

                // Canonical English name and description both match in zh-Hans mode.
                McmModEntry byName = Assert.Single(mcm.GetFilteredMods("Mirage"));
                Assert.Equal("mirage", byName.Id);
                Assert.Equal("沙海幻境", byName.Name);

                McmModEntry byDesc = Assert.Single(mcm.GetFilteredMods("league (3.28)"));
                Assert.Equal("mirage", byDesc.Id);

                // Native fallback UI renders localized [已禁用] and [故障] badges.
                mcm.Open();
                Assert.Equal(McmRenderMode.NativeUiFallback, mcm.ActiveRenderMode);
                IUiWindow fallback = Assert.IsAssignableFrom<IUiWindow>(mcm.NativeFallbackWindow);

                var buttonTexts = new List<string>();
                for (int i = 0; i < 10; i++)
                {
                    if (fallback.Find<IButton>($"mcm_mod_btn_{i}") is { Visible: true } btn)
                    {
                        buttonTexts.Add(btn.Text);
                    }
                }

                Assert.Contains(buttonTexts, t => t.Contains("沙海幻境", StringComparison.Ordinal) && t.Contains("[故障]", StringComparison.Ordinal));
                Assert.Contains(buttonTexts, t => t.Contains("Disabled Helper", StringComparison.Ordinal) && t.Contains("[已禁用]", StringComparison.Ordinal));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }
}

/// <summary>Records every string the tab draws while answering the few calls the tab branches on.</summary>
public class RecordingOverlayDraw : DispatchProxy
{
    public List<string> Texts { get; } = new();

    public static IOverlayDraw Create() => DispatchProxy.Create<IOverlayDraw, RecordingOverlayDraw>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null) return null;
        if (args is not null)
        {
            foreach (object? arg in args)
            {
                if (arg is string text) Texts.Add(text);
            }
        }
        if (targetMethod.ReturnType == typeof(void)) return null;
        if (targetMethod.ReturnType == typeof(bool))
            return targetMethod.Name is "BeginCollapsingHeader" or "BeginWindow" or "BeginTabItem" or "BeginChild";
        return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}

public class FakeModRegistry : DispatchProxy
{
    public IReadOnlyList<ModInfo> Mods { get; set; } = [];

    public IModSettingsService? Settings { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null) return null;
        return targetMethod.Name switch
        {
            "GetLoadedMods" => Mods,
            "GetModSettings" => Settings,
            "GetMod" => Mods.FirstOrDefault(m => m.Id == (args?[0] as string)),
            "IsModLoaded" => true,
            _ => targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null,
        };
    }
}

public class FakeModSettings : DispatchProxy
{
    public ModSettingsSchema? SchemaValue { get; set; }

    public IReadOnlyDictionary<string, object?> Values { get; set; } = new Dictionary<string, object?>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null) return null;
        return targetMethod.Name switch
        {
            "get_Schema" => SchemaValue,
            "get_ModId" => "alpha",
            "get_UserSettingsPath" => string.Empty,
            "GetRawValues" => Values,
            _ => targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null,
        };
    }
}
