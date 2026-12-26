using System.Reflection;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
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
}
