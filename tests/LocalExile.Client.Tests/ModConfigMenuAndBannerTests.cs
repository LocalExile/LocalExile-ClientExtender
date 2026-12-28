using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("HostLocalizationSerial")]
public sealed class ModConfigMenuAndBannerTests
{
    private const string StockPoe329EscapeMenuUi =
        "\r\n" +
        "<DEFINITIONS>\r\n" +
        "\r\n" +
        "template Button\r\n" +
        "\tid = TEMPLATE_ESCAPE_BUTTON;\r\n" +
        "\theight = Sizes[ \"Button\" ].Size.Height;\r\n" +
        "\tfloat = centre;\r\n" +
        "\tmargin = 0, 1, 0, 1;\r\n" +
        "end\r\n" +
        "\r\n" +
        "// Main visible frame\r\n" +
        "begin Frame\r\n" +
        "\tid = escape_menu_inner;\r\n" +
        "\tpropagate_properties = false;\r\n" +
        "\tbackground = \"Art/2DArt/UIImages/Common/Background1\", tile;\r\n" +
        "\tauto_size = false, true;\r\n" +
        "\twidth = 500;\r\n" +
        "\tpadding = 0, 30, 0, 30;\r\n" +
        "\thorizontal_float = center;\r\n" +
        "\tbegin StackLayout\r\n" +
        "\t\tid = buttons_layout;\r\n" +
        "\t\twidth = 500;\r\n" +
        "\t\tauto_size = false, true;\r\n" +
        "\t\tfloat = center;\r\n" +
        "\t\tvertical_float = middle;\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = leave_ancestral_match;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { AncestralTrialForfeitMatch };\r\n" +
        "\t\tend\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = resume_game;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { EscapeMenuResume };\r\n" +
        "\t\tend\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = options;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { EscapeMenuOptions };\r\n" +
        "\t\tend\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = option_shop_panel;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { EscapeMenuShop };\r\n" +
        "\t\tend\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = exit_to_login;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { EscapeMenuExitToLogin };\r\n" +
        "\t\tend\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = exit_to_character_selection;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { EscapeMenuExitToCharacterSelect };\r\n" +
        "\t\tend\r\n" +
        "\r\n" +
        "\t\tbegin Button based on TEMPLATE_ESCAPE_BUTTON\r\n" +
        "\t\t\tid = exit_game;\r\n" +
        "\t\t\twidth = 90%;\r\n" +
        "\t\t\ttext = { EscapeMenuExitToDesktop };\r\n" +
        "\t\tend\r\n" +
        "\tend\r\n" +
        "end\r\n";

    // Managed UiService parser fixture (no template blocks) matching PoE's EscapeMenu hierarchy
    // (escape_menu root -> escape_menu_inner -> buttons_layout -> buttons).
    private const string ManagedEscapeMenuUiFixture =
        "// Simulated EscapeMenu\r\n" +
        "<DEFINITIONS>\r\n" +
        "\r\n" +
        "begin Frame\r\n" +
        "\tid = escape_menu;\r\n" +
        "\tsize = 2560, 1600;\r\n" +
        "\tbegin Frame\r\n" +
        "\t\tid = escape_menu_inner;\r\n" +
        "\t\twidth = 500;\r\n" +
        "\t\tbegin StackLayout\r\n" +
        "\t\t\tid = buttons_layout;\r\n" +
        "\t\t\twidth = 500;\r\n" +
        "\t\t\tbegin Button\r\n" +
        "\t\t\t\tid = resume_game;\r\n" +
        "\t\t\t\twidth = 90%;\r\n" +
        "\t\t\t\ttext = \"Resume Game\";\r\n" +
        "\t\t\tend\r\n" +
        "\t\t\tbegin Button\r\n" +
        "\t\t\t\tid = options;\r\n" +
        "\t\t\t\twidth = 90%;\r\n" +
        "\t\t\t\ttext = \"Options\";\r\n" +
        "\t\t\tend\r\n" +
        "\t\t\tbegin Button\r\n" +
        "\t\t\t\tid = exit_to_login;\r\n" +
        "\t\t\t\twidth = 90%;\r\n" +
        "\t\t\t\ttext = \"Exit to Log In\";\r\n" +
        "\t\t\tend\r\n" +
        "\t\tend\r\n" +
        "\tend\r\n" +
        "end\r\n";

    private const string ComprehensiveSettingsJson = """
        {
          "version": 1,
          "renamed": {
            "legacyRadius": "magnetRadius"
          },
          "settings": {
            "enableNaturalDrops": {
              "type": "bool",
              "default": true,
              "label": "Enable Natural Drops",
              "description": "Allow custom drops in endgame maps.",
              "applies": "nextArea"
            },
            "magnetRadius": {
              "type": "integer",
              "default": 60,
              "min": 5,
              "max": 80,
              "label": "Magnet Radius",
              "unit": "cells",
              "description": "Grid radius around the player.",
              "when": { "enableNaturalDrops": true }
            },
            "dropMultiplier": {
              "type": "number",
              "default": 1.5,
              "min": 0.25,
              "max": 10.0,
              "step": 0.25,
              "format": "multiplier",
              "label": "Drop Multiplier"
            },
            "mode": {
              "type": "choice",
              "default": "thematic",
              "label": "Roll Mode",
              "options": [
                { "value": "wild", "label": "Wild (Any Mod)" },
                { "value": "sanity", "label": "Sanity (Same Class)" },
                { "value": "thematic", "label": "Thematic (Slot Fit)" }
              ]
            },
            "rarities": {
              "type": "choices",
              "default": ["rare", "unique"],
              "label": "Eligible Rarities",
              "options": ["normal", "magic", "rare", "unique"]
            },
            "customPrefix": {
              "type": "text",
              "default": "Exile",
              "minLength": 2,
              "maxLength": 24,
              "label": "Custom Prefix"
            },
            "empowered": {
              "type": "group",
              "label": "Empowered Modifiers",
              "settings": {
                "percent": {
                  "type": "range",
                  "of": "integer",
                  "default": [10, 50],
                  "min": 1,
                  "max": 200,
                  "unit": "%",
                  "label": "Power Bonus Range"
                }
              }
            }
          }
        }
        """;

    // ── Feature 1: Startup Chat Banner Tests ───────────────────────────────────────────────────

    [Fact]
    public void StartupBanner_EmitsOncePerSession_NeverSendsServerChat_AndResetsOnDisconnect()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            var serverSentChatLines = new List<string>();
            bridge.OnOutgoingChatLine = line => serverSentChatLines.Add(line);

            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = tempRoot });
            runtime.Start();

            // Load 2 active mods + 1 disabled mod (disabled mod must not inflate active count).
            string modA = CreateDataModFolder(tempRoot, "mod-alpha", "Alpha Mod", "1.0.0", "Alice", "First mod", enabled: true);
            string modB = CreateDataModFolder(tempRoot, "mod-beta", "Beta Mod", "2.1.0", "Bob", "Second mod", enabled: true);
            CreateDataModFolder(tempRoot, "mod-disabled", "Disabled Mod", "0.5.0", "Carol", "Disabled mod", enabled: false);
            runtime.Loader.LoadModsFromDirectory(tempRoot);
            Assert.Equal(2, runtime.Loader.LoadedMods.Count);
            Assert.True(Directory.Exists(modA) && Directory.Exists(modB));

            var localChatLines = new List<(string Text, string? Sender, uint Color)>();
            var events = new List<StartupChatBannerEventArgs>();

            using var banner = new StartupChatBannerService(
                runtime,
                localChatEmitter: (text, sender, color) =>
                {
                    localChatLines.Add((text, sender, color));
                    return true;
                },
                enabled: true,
                versionOverride: "1.6.0");
            banner.BannerEmitted += e => events.Add(e);

            // First world entry in Session 1 -> emits greeting locally.
            runtime.NotifyAreaEntered("1_1_town");
            Assert.True(banner.HasEmittedThisSession);
            Assert.Equal(1, banner.EmitCount);
            Assert.Single(localChatLines);
            Assert.Equal("LECE v1.6.0 Initialized. 2 mod(s) loaded.", localChatLines[0].Text);
            Assert.Equal(StartupChatBannerService.DefaultBannerColorArgb, localChatLines[0].Color);
            Assert.Empty(serverSentChatLines); // Strictly ZERO C->S 0x15 traffic!
            Assert.Single(events);
            Assert.Equal(2, events[0].LoadedModCount);
            Assert.Equal("1_1_town", events[0].AreaId);

            // Subsequent area transitions in the same session MUST NOT duplicate the banner.
            runtime.NotifyAreaLeft("1_1_town");
            runtime.NotifyAreaEntered("1_1_2");
            runtime.NotifyAreaLeft("1_1_2");
            runtime.NotifyAreaEntered("1_1_3");
            Assert.Equal(1, banner.EmitCount);
            Assert.Single(localChatLines);

            // Disconnect resets session state -> next AreaEntered emits again cleanly!
            runtime.NotifyDisconnected("logout");
            Assert.False(banner.HasEmittedThisSession);

            runtime.NotifyAreaEntered("2_11_endgame_town");
            Assert.True(banner.HasEmittedThisSession);
            Assert.Equal(2, banner.EmitCount);
            Assert.Equal(2, localChatLines.Count);
            Assert.Equal(2, banner.EmittedHistory.Count);
            Assert.Equal("2_11_endgame_town", banner.EmittedHistory[1].AreaId);
            Assert.Empty(serverSentChatLines);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void StartupBanner_DefersUntilChatBoxReady_CancelsPendingOnAreaLeft_AndHonorsDisable()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        int chatAttempts = 0;
        bool chatReady = false;
        var delivered = new List<string>();

        using var banner = new StartupChatBannerService(
            runtime.Lifecycle,
            activeModCountProvider: () => 4,
            localChatEmitter: (text, _, _) =>
            {
                chatAttempts++;
                if (!chatReady)
                {
                    return false;
                }

                delivered.Add(text);
                return true;
            },
            log: runtime.Log,
            enabled: true,
            maxRetryFrames: 10);

        // ChatBox not ready on AreaEntered -> queues retry.
        runtime.NotifyAreaEntered("1_1_town");
        Assert.False(banner.HasEmittedThisSession);
        Assert.True(banner.HasPendingEmit);
        Assert.Equal(1, chatAttempts);

        // Two frames still not ready.
        banner.Tick();
        banner.Tick();
        Assert.True(banner.HasPendingEmit);
        Assert.Empty(delivered);

        // AreaLeft cancels pending retry while preserving un-emitted session state.
        runtime.NotifyAreaLeft("1_1_town");
        Assert.False(banner.HasPendingEmit);
        Assert.False(banner.HasEmittedThisSession);

        // Re-enter area; become ready on 2nd tick.
        runtime.NotifyAreaEntered("1_1_2");
        Assert.True(banner.HasPendingEmit);
        banner.Tick();
        chatReady = true;
        banner.Tick();

        Assert.True(banner.HasEmittedThisSession);
        Assert.False(banner.HasPendingEmit);
        Assert.Single(delivered);
        Assert.Equal($"LECE v{SdkVersion.Current} Initialized. 4 mod(s) loaded.", delivered[0]);

        // Disabled mode emits nothing after disconnect.
        runtime.NotifyDisconnected("switch-account");
        banner.Enabled = false;
        runtime.NotifyAreaEntered("1_1_town");
        Assert.False(banner.HasEmittedThisSession);
        Assert.False(banner.HasPendingEmit);
        Assert.Single(delivered);

        // Formatting edge cases.
        Assert.Equal("LECE v1.6.0 Initialized. 0 mod(s) loaded.", StartupChatBannerService.FormatBannerMessage("v1.6.0", -5));
        Assert.Equal("LECE v1.6.0 Initialized. 1 mod(s) loaded.", StartupChatBannerService.FormatBannerMessage("1.6.0", 1));
    }

    // ── Feature 2A: EscapeMenu.ui Injection & Click Handling Tests ─────────────────────────────

    [Fact]
    public void EscapeMenuPatcher_InjectsStockStyledModsButtonIdempotentlyAndPreservesCrlf()
    {
        string patched = EscapeMenuPatcher.PatchEscapeMenuUi(StockPoe329EscapeMenuUi);

        Assert.True(EscapeMenuPatcher.HasModsButton(patched));
        Assert.Contains("id = lece_mods_button;", patched, StringComparison.Ordinal);
        Assert.Contains("begin Button based on TEMPLATE_ESCAPE_BUTTON", patched, StringComparison.Ordinal);
        Assert.Contains("text = \"Mods\";", patched, StringComparison.Ordinal);

        // Positioned cleanly right after 'options' and before 'option_shop_panel' / 'exit_to_login'.
        int optionsIdx = patched.IndexOf("id = options;", StringComparison.Ordinal);
        int modsIdx = patched.IndexOf("id = lece_mods_button;", StringComparison.Ordinal);
        int shopIdx = patched.IndexOf("id = option_shop_panel;", StringComparison.Ordinal);
        Assert.True(optionsIdx > 0 && modsIdx > optionsIdx && shopIdx > modsIdx);

        // Strict CRLF preservation: zero bare LF inside CRLF file.
        Assert.DoesNotContain("\n", patched.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        // Strict PoE 3.29 .ui hygiene: never starts with <DEFINITIONS> at char 0, no quoted ids.
        Assert.False(patched.StartsWith("<DEFINITIONS>", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotMatch(new Regex(@"\bid\s*=\s*""", RegexOptions.IgnoreCase), patched);

        // Idempotent: re-patching returns exact same document.
        Assert.Equal(patched, EscapeMenuPatcher.PatchEscapeMenuUi(patched));

        // Fallback anchor when 'options' is absent -> inserts before 'exit_to_login'.
        string minimal = "// custom\n<DEFINITIONS>\nbegin Frame\n\tid = escape_menu_inner;\n\tbegin StackLayout\n\t\tid = buttons_layout;\n\t\tbegin Button\n\t\t\tid = exit_to_login;\n\t\t\ttext = \"Exit\";\n\t\tend\n\tend\nend\n";
        string patchedMinimal = EscapeMenuPatcher.PatchEscapeMenuUi(minimal);
        Assert.True(EscapeMenuPatcher.HasModsButton(patchedMinimal));
        Assert.True(patchedMinimal.IndexOf("id = lece_mods_button;", StringComparison.Ordinal) <
                    patchedMinimal.IndexOf("id = exit_to_login;", StringComparison.Ordinal));
    }

    [Fact]
    public void EscapeMenuAndFallbackLayouts_PassStrictUiRulesAndLoadInUiService()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        string fallbackUi = ModConfigMenuService.BuildNativeFallbackUi();
        string fallbackBtnUi = ModConfigMenuService.BuildFallbackModsButtonUi();
        string patchedEscape = EscapeMenuPatcher.PatchEscapeMenuUi(StockPoe329EscapeMenuUi);

        foreach (string uiText in new[] { fallbackUi, fallbackBtnUi, patchedEscape })
        {
            Assert.False(uiText.StartsWith("<DEFINITIONS>", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("<DEFINITIONS>", uiText, StringComparison.Ordinal);
            Assert.DoesNotMatch(new Regex(@"\bid\s*=\s*""", RegexOptions.IgnoreCase), uiText);

            // Encode as PoE 3.29 UTF-16LE BOM + CRLF and verify BOM bytes.
            byte[] encoded = ClientTextEncoding.EncodeTextForPath("Metadata/UI/Test.ui", uiText);
            Assert.Equal(0xFF, encoded[0]);
            Assert.Equal(0xFE, encoded[1]);
        }

        // Verify unique control IDs across the entire native fallback panel.
        MatchCollection idMatches = Regex.Matches(fallbackUi, @"\bid\s*=\s*([A-Za-z0-9_]+)\s*;");
        string[] ids = [.. idMatches.Select(static m => m.Groups[1].Value)];
        Assert.True(ids.Length >= 30);
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Verify UiService parses and instantiates our fallback layouts and patched managed EscapeMenu cleanly.
        string patchedManagedEscape = EscapeMenuPatcher.PatchEscapeMenuUi(ManagedEscapeMenuUiFixture);
        using IDisposable reg = runtime.FileOverlayService.RegisterVirtualTextFile(EscapeMenuPatcher.EscapeMenuVirtualPath, patchedManagedEscape);
        using IDisposable regFallback = runtime.FileOverlayService.RegisterVirtualTextFile(ModConfigMenuService.NativeFallbackUiPath, fallbackUi);
        using IDisposable regBtn = runtime.FileOverlayService.RegisterVirtualTextFile(ModConfigMenuService.FallbackModsButtonUiPath, fallbackBtnUi);

        IUiWindow escapeWin = runtime.Ui.Load(EscapeMenuPatcher.EscapeMenuVirtualPath, "test_escape");
        IButton? modsBtn = escapeWin.Find<IButton>(EscapeMenuPatcher.ModsButtonControlPath);
        Assert.NotNull(modsBtn);
        Assert.Equal("Mods", modsBtn!.Text);
        escapeWin.Close();

        IUiWindow fallbackWin = runtime.Ui.Load(ModConfigMenuService.NativeFallbackUiPath, "test_fallback");
        Assert.NotNull(fallbackWin.Find<ITextBox>("mcm_search_box"));
        Assert.NotNull(fallbackWin.Find<IButton>("mcm_apply_btn"));
        Assert.NotNull(fallbackWin.Find<IButton>("mcm_reset_btn"));
        fallbackWin.Close();

        IUiWindow btnWin = runtime.Ui.Load(ModConfigMenuService.FallbackModsButtonUiPath, "test_btn");
        Assert.NotNull(btnWin.Find<IButton>(EscapeMenuPatcher.ModsButtonId));
        btnWin.Close();
    }

    [Fact]
    public void EscapeMenuButtonClick_OpensImGuiMcm_RestoresOverlayVisibility_AndRebindsAcrossZones()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            bridge.AddStockFile(
                EscapeMenuPatcher.EscapeMenuVirtualPath,
                ClientTextEncoding.EncodeTextForPath(EscapeMenuPatcher.EscapeMenuVirtualPath, ManagedEscapeMenuUiFixture));

            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = tempRoot });
            runtime.Start();

            IUiControl? activeEscapeMenu = null;
            var textPatchLog = new List<string>();
            using var mcm = new ModConfigMenuService(
                runtime,
                new McmServiceOptions
                {
                    ModsRootDirectory = tempRoot,
                    EscapeMenuControlProvider = () => activeEscapeMenu,
                    TextPatchRegistrar = (path, patcher, priority) =>
                    {
                        textPatchLog.Add(path);
                        byte[]? stock = runtime.FileOverlayService.ReadStockGameFile(path);
                        if (stock is null)
                        {
                            return new DisposableNoop();
                        }

                        string patched = patcher(ClientTextEncoding.DecodeText(stock));
                        return runtime.FileOverlayService.RegisterVirtualTextFile(path, patched, priority);
                    },
                });

            Assert.True(mcm.IsEscapeMenuPatched);
            Assert.Contains(EscapeMenuPatcher.EscapeMenuVirtualPath, textPatchLog);

            // EscapeMenu #1 opens in Area 1.
            IUiWindow escapeWin1 = runtime.Ui.Load(EscapeMenuPatcher.EscapeMenuVirtualPath, "escape_1");
            activeEscapeMenu = escapeWin1;
            mcm.Tick();
            Assert.True(mcm.IsEscapeMenuButtonBound);
            Assert.False(runtime.Overlay.IsVisible);

            // Clicking 'Mods' opens ImGui MCM and makes overlay visible!
            IButton modsBtn1 = Assert.IsAssignableFrom<IButton>(escapeWin1.Find(EscapeMenuPatcher.ModsButtonControlPath));
            modsBtn1.Click();
            Assert.True(mcm.IsOpen);
            Assert.Equal(McmRenderMode.ImGui, mcm.ActiveRenderMode);
            Assert.True(runtime.Overlay.IsVisible);

            // Closing MCM hides overlay again since MCM turned it visible.
            mcm.Close();
            Assert.False(mcm.IsOpen);
            Assert.Equal(McmRenderMode.Closed, mcm.ActiveRenderMode);
            Assert.False(runtime.Overlay.IsVisible);

            // Close EscapeMenu #1 and simulate zone transition.
            activeEscapeMenu = null;
            escapeWin1.Close();
            mcm.Tick();
            Assert.False(mcm.IsEscapeMenuButtonBound);

            runtime.NotifyAreaLeft("1_1_town");
            runtime.NotifyAreaEntered("1_1_2");

            // EscapeMenu #2 opens in Area 2 -> automatically rebinds click handler!
            IUiWindow escapeWin2 = runtime.Ui.Load(EscapeMenuPatcher.EscapeMenuVirtualPath, "escape_2");
            activeEscapeMenu = escapeWin2;
            mcm.Tick();
            Assert.True(mcm.IsEscapeMenuButtonBound);

            IButton modsBtn2 = Assert.IsAssignableFrom<IButton>(escapeWin2.Find(EscapeMenuPatcher.ModsButtonControlPath));
            modsBtn2.Click();
            Assert.True(mcm.IsOpen);
            mcm.Close();
            escapeWin2.Close();

            // Third-party replacement fallback: EscapeMenu without lece_mods_button gets dynamic fallback button!
            using IDisposable thirdParty = runtime.FileOverlayService.RegisterVirtualTextFile(
                "Metadata/UI/Mods/Other/CustomEscape.ui",
                "// custom\n<DEFINITIONS>\nbegin Frame\n  id = escape_menu_inner;\n  begin StackLayout\n    id = buttons_layout;\n    begin Button\n      id = resume_game;\n      text = \"Resume\";\n    end\n  end\nend\n");
            IUiWindow customEscape = runtime.Ui.Load("Metadata/UI/Mods/Other/CustomEscape.ui", "escape_custom");
            activeEscapeMenu = customEscape;
            mcm.Tick();
            Assert.True(mcm.IsEscapeMenuButtonBound);

            IButton fallbackInjectedBtn = Assert.IsAssignableFrom<IButton>(customEscape.Find(EscapeMenuPatcher.ModsButtonId));
            fallbackInjectedBtn.Click();
            Assert.True(mcm.IsOpen);
            mcm.Close();
            customEscape.Close();
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // ── Feature 2B: ImGui Mod List, Search, Keybinds & Live LOV1 Rendering Tests ───────────────

    [Fact]
    public void Mcm_ImGuiMode_RendersModListSettingsAndKeybinds_AndHandlesSearchRebindAndControlPlane()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            var logs = new List<(string Level, string Source, string Message)>();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = tempRoot,
                KeybindsPath = Path.Combine(tempRoot, "keybinds.json"),
                LogSink = (lvl, src, msg) => logs.Add((lvl, src, msg)),
            });
            runtime.Start();

            CreateDataModFolder(tempRoot, "siphon-orb", "Empty Orb of Siphoning", "1.6.0", "ExileDev", "Siphons prefixes/suffixes.", settingsJson: ComprehensiveSettingsJson);
            CreateDataModFolder(tempRoot, "loot-tools", "Loot Tools", "1.4.2", "LootAuthor", "Filter-aware loot helpers.");
            runtime.Loader.LoadModsFromDirectory(tempRoot);

            // Simulate a mod fault on loot-tools to verify fault badge rendering path.
            LoadedClientMod lootMod = Assert.IsType<LoadedClientMod>(runtime.Loader.GetMod("loot-tools"));
            lootMod.FaultCount = 1;
            lootMod.LastFault = new InvalidOperationException("Simulated tick fault");

            // Register keybinds for siphon-orb and loot-tools.
            int triggerCount = 0;
            using IDisposable kb1 = runtime.Keybinds.RegisterForMod("siphon-orb", "siphon.toggle", "Toggle Siphon Panel", KeyChord.FromKey(0x75, KeyModifiers.Control), () => triggerCount++);
            using IDisposable kb2 = runtime.Keybinds.RegisterForMod("loot-tools", "loot.magnet", "Trigger Loot Magnet", KeyChord.FromKey(0x76), () => triggerCount++);

            using var banner = new StartupChatBannerService(runtime, (_, _, _) => true, enabled: true);
            using var mcm = new ModConfigMenuService(runtime, new McmServiceOptions
            {
                ModsRootDirectory = tempRoot,
                StartupBanner = banner,
            });

            // Mod-Tab Hub registration replaces "lece.mod_settings".
            Assert.Contains(runtime.Overlay.RegisteredTabs, t => t.Descriptor.Id == ModConfigMenuService.OverlayTabId);

            // Open via loopback control action selecting "siphon-orb".
            Assert.True(runtime.Overlay.TryInvokeControlAction("mcm.open", """{"modId":"siphon-orb"}""", out string openJson));
            using (JsonDocument doc = JsonDocument.Parse(openJson))
            {
                Assert.True(doc.RootElement.GetProperty("isOpen").GetBoolean());
                Assert.Equal("ImGui", doc.RootElement.GetProperty("renderMode").GetString());
                Assert.Equal("siphon-orb", doc.RootElement.GetProperty("selectedModId").GetString());
                Assert.Equal(3, doc.RootElement.GetProperty("modCount").GetInt32()); // LECE Host + 2 mods
            }

            // Render ImGui frame via ClientHostRuntime.TickFrame() -> verify valid LOV1 stream & zero scope rollbacks!
            runtime.TickFrame();
            byte[] frame = bridge.LastSubmittedOverlayFrame;
            Assert.True(frame.Length > 128);
            Assert.Equal(OverlayService.CmdMagic, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4)));
            uint cmdCount = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4));
            Assert.True(cmdCount >= 25u, $"Expected rich MCM LOV1 command stream, got {cmdCount} commands.");
            Assert.DoesNotContain(logs, l => l.Source == "overlay" && l.Level is "WARN" or "ERROR");

            // Search filtering by name, author, and description.
            mcm.SearchQuery = "LootAuthor";
            Assert.Single(mcm.GetFilteredMods());
            Assert.Equal("loot-tools", mcm.GetFilteredMods()[0].Id);

            mcm.SearchQuery = "Siphons prefixes";
            Assert.Single(mcm.GetFilteredMods());
            Assert.Equal("siphon-orb", mcm.GetFilteredMods()[0].Id);

            mcm.SearchQuery = string.Empty;
            Assert.Equal(3, mcm.GetFilteredMods().Count);

            // Live keybind rebind via ImGui HotkeyCaptured event (Escape cancels, bare modifier ignored, F8 binds).
            Assert.True(mcm.StartKeybindCapture("siphon.toggle"));
            Assert.Equal("siphon.toggle", mcm.CapturingKeybindId);

            // Send bare VK_CONTROL (0x11) -> ignored, still capturing.
            bridge.EnqueueSimulatedOverlayEvents([0x10, 0, 2, 0, 0, 0, 0, 0, 0x11, 0]);
            runtime.TickFrame();
            Assert.Equal("siphon.toggle", mcm.CapturingKeybindId);

            // Send VK_F8 (0x77) -> rebinds and persists to keybinds.json!
            bridge.EnqueueSimulatedOverlayEvents([0x10, 0, 2, 0, 0, 0, 0, 0, 0x77, 0]);
            runtime.TickFrame();
            Assert.Null(mcm.CapturingKeybindId);
            Assert.Equal(KeyChord.FromKey(0x77), runtime.Keybinds.GetBinding("siphon.toggle"));
            Assert.True(File.Exists(Path.Combine(tempRoot, "keybinds.json")));

            // Reset keybind returns to Ctrl+F6.
            Assert.True(mcm.ResetKeybind("siphon.toggle"));
            Assert.Equal(KeyChord.FromKey(0x75, KeyModifiers.Control), runtime.Keybinds.GetBinding("siphon.toggle"));

            // Live toggle of StartupChatBannerService via built-in LECE Host MCM entry!
            Assert.True(mcm.SelectMod(LoaderMcmHostAdapter.HostModId));
            Assert.True(banner.Enabled);
            Assert.True(mcm.SetDraftValue(LoaderMcmHostAdapter.HostModId, LoaderMcmHostAdapter.StartupBannerSettingKey, JsonValue.Create(false)));
            Assert.True(mcm.ApplyAndSave(LoaderMcmHostAdapter.HostModId));
            Assert.False(banner.Enabled);

            // Close via loopback control action.
            Assert.True(runtime.Overlay.TryInvokeControlAction("mcm.close", null, out string closeJson));
            using (JsonDocument doc = JsonDocument.Parse(closeJson))
            {
                Assert.False(doc.RootElement.GetProperty("isOpen").GetBoolean());
            }

            // Verify OverlayShortcut.Escape cancels keybind capture first, then closes MCM on second Escape.
            mcm.Open("siphon-orb");
            Assert.True(mcm.StartKeybindCapture("siphon.toggle"));
            // Emit Shortcut Escape (0x0E, len 2, widget 0, value 5 = OverlayShortcut.Escape)
            bridge.EnqueueSimulatedOverlayEvents([0x0E, 0, 2, 0, 0, 0, 0, 0, 5, 0]);
            runtime.TickFrame();
            Assert.Null(mcm.CapturingKeybindId);
            Assert.True(mcm.IsOpen);

            // Second Escape closes MCM cleanly!
            bridge.EnqueueSimulatedOverlayEvents([0x0E, 0, 2, 0, 0, 0, 0, 0, 5, 0]);
            runtime.TickFrame();
            Assert.False(mcm.IsOpen);

            // Verify Mod-Tab Hub tab renders cleanly inside an external hub shell with zero scope warnings!
            runtime.Overlay.IsVisible = true;
            using IDisposable hubShell = runtime.Overlay.RegisterRenderer("test_hub_shell", ui =>
            {
                ui.BeginWindow("Mod Hub");
                OverlayRegisteredTab mcmTab = runtime.Overlay.RegisteredTabs.Single(static t => t.Descriptor.Id == ModConfigMenuService.OverlayTabId);
                mcmTab.OnDraw(ui);
                ui.EndWindow();
            });
            runtime.TickFrame();
            Assert.True(bridge.LastSubmittedOverlayFrame.Length > 128);
            Assert.DoesNotContain(logs, l => l.Source == "overlay" && l.Level is "WARN" or "ERROR");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // ── Feature 2C: Live Settings Editing, Validation, Persistence & Reset Tests ───────────────

    [Fact]
    public void Mcm_SettingsEditing_ValidatesPersistsMigratesRenamedAndResetsToDefaults()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = tempRoot });
            runtime.Start();

            CreateDataModFolder(tempRoot, "siphon-orb", "Empty Orb of Siphoning", "1.6.0", "ExileDev", "Siphon mod", settingsJson: ComprehensiveSettingsJson);
            runtime.Loader.LoadModsFromDirectory(tempRoot);

            // Seed a legacy renamed key ("legacyRadius": 42) in user-settings.json before MCM opens!
            string userSettingsPath = Path.Combine(tempRoot, ".data", "siphon-orb", "user-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(userSettingsPath)!);
            File.WriteAllText(userSettingsPath, """{ "legacyRadius": 42 }""");

            using var mcm1 = new ModConfigMenuService(runtime, new McmServiceOptions { ModsRootDirectory = tempRoot });

            McmSettingsSchema? schema = mcm1.GetModSchema("siphon-orb");
            Assert.NotNull(schema);
            Assert.Equal(7, schema!.Fields.Count);
            Assert.Contains(schema.Fields, f => f.Key == "empowered.percent" && f.Kind == McmSettingKind.Range && f.Category == "Empowered Modifiers");

            // Verify renamed key migrated onto magnetRadius!
            IReadOnlyDictionary<string, JsonNode?> initial = mcm1.GetDraftValues("siphon-orb");
            Assert.Equal(42L, initial["magnetRadius"]!.GetValue<long>());
            Assert.True(initial["enableNaturalDrops"]!.GetValue<bool>());

            // Validation guards: out-of-range int, invalid choice, reversed range, short text.
            Assert.False(mcm1.SetDraftValue("siphon-orb", "magnetRadius", JsonValue.Create(999)));
            Assert.False(mcm1.SetDraftValue("siphon-orb", "mode", JsonValue.Create("invalid_mode")));
            Assert.False(mcm1.SetDraftValue("siphon-orb", "empowered.percent", new JsonArray(JsonValue.Create(90), JsonValue.Create(10))));
            Assert.False(mcm1.SetDraftValue("siphon-orb", "customPrefix", JsonValue.Create("A")));
            Assert.Equal(4, mcm1.GetValidationErrors("siphon-orb").Count);
            Assert.False(mcm1.ApplyAndSave("siphon-orb")); // Blocked by validation errors!

            // Apply valid edits across every widget type!
            Assert.True(mcm1.SetDraftValue("siphon-orb", "enableNaturalDrops", JsonValue.Create(false)));
            Assert.True(mcm1.SetDraftValue("siphon-orb", "magnetRadius", JsonValue.Create(72)));
            Assert.True(mcm1.SetDraftValue("siphon-orb", "dropMultiplier", JsonValue.Create(2.75)));
            Assert.True(mcm1.SetDraftValue("siphon-orb", "mode", JsonValue.Create("wild")));
            Assert.True(mcm1.SetDraftValue("siphon-orb", "rarities", new JsonArray(JsonValue.Create("magic"), JsonValue.Create("unique"))));
            Assert.True(mcm1.SetDraftValue("siphon-orb", "customPrefix", JsonValue.Create("Vaal")));
            Assert.True(mcm1.SetDraftValue("siphon-orb", "empowered.percent", new JsonArray(JsonValue.Create(25), JsonValue.Create(150))));

            Assert.True(mcm1.HasUnsavedChanges("siphon-orb"));
            Assert.Empty(mcm1.GetValidationErrors("siphon-orb"));

            // Check 'when' condition evaluates false when enableNaturalDrops == false!
            McmSettingField radiusField = schema.Fields.Single(static f => f.Key == "magnetRadius");
            Assert.False(McmSettingsSchemaParser.IsConditionSatisfied(radiusField, mcm1.GetDraftValues("siphon-orb")));

            string? savedModId = null;
            mcm1.SettingsSaved += (mid, _) => savedModId = mid;
            Assert.True(mcm1.ApplyAndSave("siphon-orb"));
            Assert.Equal("siphon-orb", savedModId);
            Assert.False(mcm1.HasUnsavedChanges("siphon-orb"));
            Assert.True(File.Exists(userSettingsPath));

            // DiscardDraft test after making an uncommitted tweak.
            Assert.True(mcm1.SetDraftValue("siphon-orb", "customPrefix", JsonValue.Create("Temp")));
            Assert.True(mcm1.HasUnsavedChanges("siphon-orb"));
            mcm1.DiscardDraft("siphon-orb");
            Assert.False(mcm1.HasUnsavedChanges("siphon-orb"));
            Assert.Equal("Vaal", mcm1.GetDraftValues("siphon-orb")["customPrefix"]!.GetValue<string>());

            // Brand-new MCM instance reads persisted overrides identically from disk!
            using var mcm2 = new ModConfigMenuService(runtime, new McmServiceOptions { ModsRootDirectory = tempRoot });
            IReadOnlyDictionary<string, JsonNode?> reloaded = mcm2.GetCommittedValues("siphon-orb");
            Assert.False(reloaded["enableNaturalDrops"]!.GetValue<bool>());
            Assert.Equal(72L, reloaded["magnetRadius"]!.GetValue<long>());
            Assert.Equal(2.75, reloaded["dropMultiplier"]!.GetValue<double>(), precision: 4);
            Assert.Equal("wild", reloaded["mode"]!.GetValue<string>());
            Assert.Equal("Vaal", reloaded["customPrefix"]!.GetValue<string>());
            JsonArray reloadedRange = Assert.IsType<JsonArray>(reloaded["empowered.percent"]);
            Assert.Equal(25L, reloadedRange[0]!.GetValue<long>());
            Assert.Equal(150L, reloadedRange[1]!.GetValue<long>());

            // Reset to Defaults restores schema defaults and persists!
            string? resetModId = null;
            mcm2.SettingsReset += mid => resetModId = mid;
            Assert.True(mcm2.ResetToDefaults("siphon-orb"));
            Assert.Equal("siphon-orb", resetModId);

            IReadOnlyDictionary<string, JsonNode?> afterReset = mcm2.GetCommittedValues("siphon-orb");
            Assert.True(afterReset["enableNaturalDrops"]!.GetValue<bool>());
            Assert.Equal(60L, afterReset["magnetRadius"]!.GetValue<long>());
            Assert.Equal("thematic", afterReset["mode"]!.GetValue<string>());
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // ── Feature 2D: Native .ui Fallback Panel (DX11 / IOverlayService.IsAvailable == false) ────

    [Fact]
    public void Mcm_NativeUiFallback_OpensFromEscapeMenu_EditsSavesResets_AndRestoresEscapeInner()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var sim = new SimulatedNativeBridge();
            sim.AddStockFile(
                EscapeMenuPatcher.EscapeMenuVirtualPath,
                ClientTextEncoding.EncodeTextForPath(EscapeMenuPatcher.EscapeMenuVirtualPath, ManagedEscapeMenuUiFixture));

            var dx11Bridge = new OverlayUnavailableBridge(sim);
            using var runtime = new ClientHostRuntime(dx11Bridge, new ClientHostOptions { ModsRootDirectory = tempRoot });
            runtime.Start();

            Assert.False(runtime.Overlay.IsAvailable);

            CreateDataModFolder(tempRoot, "siphon-orb", "Empty Orb of Siphoning", "1.6.0", "ExileDev", "Siphon orb mod", settingsJson: ComprehensiveSettingsJson);
            CreateDataModFolder(tempRoot, "loot-tools", "Loot Tools", "1.4.0", "LootDev", "Loot magnet mod");
            runtime.Loader.LoadModsFromDirectory(tempRoot);

            using IDisposable kb = runtime.Keybinds.RegisterForMod("siphon-orb", "siphon.open", "Open Siphon", KeyChord.FromKey(0x74), static () => { });

            IUiWindow escapeWin = runtime.Ui.Load(EscapeMenuPatcher.EscapeMenuVirtualPath, "escape_dx11");
            IUiControl escapeInner = Assert.IsAssignableFrom<IUiControl>(escapeWin.Find("escape_menu_inner"));
            Assert.True(escapeInner.Visible);

            using var mcm = new ModConfigMenuService(runtime, new McmServiceOptions
            {
                ModsRootDirectory = tempRoot,
                EscapeMenuControlProvider = () => escapeWin,
            });
            // Reload EscapeMenu now that EscapeMenu.ui is patched.
            escapeWin.Close();
            escapeWin = runtime.Ui.Load(EscapeMenuPatcher.EscapeMenuVirtualPath, "escape_dx11_patched");
            escapeInner = Assert.IsAssignableFrom<IUiControl>(escapeWin.Find("escape_menu_inner"));

            mcm.Tick();
            Assert.True(mcm.IsEscapeMenuButtonBound);

            // Click 'Mods' in Pause Menu -> opens native .ui fallback & hides escape_menu_inner!
            IButton modsBtn = Assert.IsAssignableFrom<IButton>(escapeWin.Find(EscapeMenuPatcher.ModsButtonControlPath));
            modsBtn.Click();

            Assert.True(mcm.IsOpen);
            Assert.Equal(McmRenderMode.NativeUiFallback, mcm.ActiveRenderMode);
            Assert.False(escapeInner.Visible);
            IUiWindow fallback = Assert.IsAssignableFrom<IUiWindow>(mcm.NativeFallbackWindow);
            Assert.True(fallback.IsOpen);

            // Search box filters mod sidebar live.
            ITextBox searchBox = Assert.IsAssignableFrom<ITextBox>(fallback.Find("mcm_search_box"));
            searchBox.Text = "Siphoning";
            IButton modBtn0 = Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_mod_btn_0"));
            IButton modBtn1 = Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_mod_btn_1"));
            Assert.True(modBtn0.Visible);
            Assert.Contains("Empty Orb of Siphoning", modBtn0.Text, StringComparison.Ordinal);
            Assert.False(modBtn1.Visible);

            // Click mod button -> populates detail & setting rows.
            modBtn0.Click();
            Assert.Equal("siphon-orb", mcm.SelectedModId);
            Assert.Contains("Empty Orb of Siphoning", Assert.IsAssignableFrom<ILabel>(fallback.Find("mcm_detail_name")).Text, StringComparison.Ordinal);
            Assert.Contains("Open Siphon: F5", Assert.IsAssignableFrom<ILabel>(fallback.Find("mcm_keybinds_summary")).Text, StringComparison.Ordinal);

            // Row 0 = enableNaturalDrops (bool CheckBox), Row 1 = magnetRadius (int TextBox), Row 3 = mode (choice cycle Button).
            ICheckBox row0Chk = Assert.IsAssignableFrom<ICheckBox>(fallback.Find("mcm_set_chk_0"));
            ITextBox row1Txt = Assert.IsAssignableFrom<ITextBox>(fallback.Find("mcm_set_txt_1"));
            IButton row3Cycle = Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_set_cycle_3"));

            Assert.True(row0Chk.Visible && row0Chk.IsChecked);
            Assert.True(row1Txt.Visible && row1Txt.Text == "60");
            Assert.True(row3Cycle.Visible);

            row0Chk.IsChecked = false;
            row1Txt.Text = "75";
            row3Cycle.Click(); // cycles thematic -> wild!

            // Click Apply / Save button -> persists to disk!
            Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_apply_btn")).Click();
            IReadOnlyDictionary<string, JsonNode?> saved = mcm.GetCommittedValues("siphon-orb");
            Assert.False(saved["enableNaturalDrops"]!.GetValue<bool>());
            Assert.Equal(75L, saved["magnetRadius"]!.GetValue<long>());
            Assert.Equal("wild", saved["mode"]!.GetValue<string>());

            // Native keybind capture via InputService.OnKey in fallback mode!
            Assert.True(mcm.StartKeybindCapture("siphon.open"));
            bool suppressed = sim.SimulateKeyEvent(0x78, KeyModifiers.Shift, isDown: true); // Shift+F9
            Assert.True(suppressed);
            Assert.Null(mcm.CapturingKeybindId);
            Assert.Equal(KeyChord.FromKey(0x78, KeyModifiers.Shift), runtime.Keybinds.GetBinding("siphon.open"));

            // Click Reset Defaults button -> resets committed settings!
            Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_reset_btn")).Click();
            Assert.Equal(60L, mcm.GetCommittedValues("siphon-orb")["magnetRadius"]!.GetValue<long>());

            // Click Close button -> closes fallback panel & restores escape_menu_inner.Visible == true!
            Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_close_btn")).Click();
            Assert.False(mcm.IsOpen);
            Assert.Equal(McmRenderMode.Closed, mcm.ActiveRenderMode);
            Assert.True(escapeInner.Visible);
            escapeWin.Close();
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void EscapeMenu_LiveNativeStockControlHandle_SubscribesClickAndRebindsAcrossZoneTransitions()
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        bridge.AddStockFile(
            EscapeMenuPatcher.EscapeMenuVirtualPath,
            ClientTextEncoding.EncodeTextForPath(EscapeMenuPatcher.EscapeMenuVirtualPath, StockPoe329EscapeMenuUi));

        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        // Build stock native EscapeMenu tree #1 matching EscapeState + 0x7b0 (- 0x298).
        SimulatedNativeBridge.SimulatedNativeUiControl escRoot1 = bridge.RegisterSimulatedStockControl("escape_menu");
        SimulatedNativeBridge.SimulatedNativeUiControl escInner1 = bridge.RegisterSimulatedStockControl("escape_menu_inner", escRoot1.Handle);
        SimulatedNativeBridge.SimulatedNativeUiControl escLayout1 = bridge.RegisterSimulatedStockControl("buttons_layout", escInner1.Handle);
        SimulatedNativeBridge.SimulatedNativeUiControl escModsBtn1 = bridge.RegisterSimulatedStockControl(EscapeMenuPatcher.ModsButtonId, escLayout1.Handle);

        nint currentEscapeHandle = escRoot1.Handle;
        using var mcm = new ModConfigMenuService(runtime, new McmServiceOptions
        {
            EscapeMenuControlProvider = () => currentEscapeHandle != nint.Zero ? runtime.Ui.WrapControl(currentEscapeHandle) : null,
        });

        // Stock EscapeMenu.ui overlay must contain our patched button!
        string? servedUi = runtime.FileOverlayService.ReadAllText(EscapeMenuPatcher.EscapeMenuVirtualPath);
        Assert.NotNull(servedUi);
        Assert.True(EscapeMenuPatcher.HasModsButton(servedUi));

        mcm.Tick();
        Assert.True(mcm.IsEscapeMenuButtonBound);
        Assert.False(mcm.IsOpen);

        // Simulate real native PoE click on lece_mods_button -> opens ImGui MCM!
        Assert.True(bridge.SimulateNativeUiClick(escModsBtn1.Handle));
        Assert.True(mcm.IsOpen);
        Assert.Equal(McmRenderMode.ImGui, mcm.ActiveRenderMode);
        Assert.True(runtime.Overlay.IsVisible);
        mcm.Close();

        // Simulate EscapeMenu closing, zone transition, and new EscapeMenu handle #2 opening!
        currentEscapeHandle = nint.Zero;
        mcm.Tick();
        Assert.False(mcm.IsEscapeMenuButtonBound);

        SimulatedNativeBridge.SimulatedNativeUiControl escRoot2 = bridge.RegisterSimulatedStockControl("escape_menu");
        SimulatedNativeBridge.SimulatedNativeUiControl escInner2 = bridge.RegisterSimulatedStockControl("escape_menu_inner", escRoot2.Handle);
        SimulatedNativeBridge.SimulatedNativeUiControl escLayout2 = bridge.RegisterSimulatedStockControl("buttons_layout", escInner2.Handle);
        SimulatedNativeBridge.SimulatedNativeUiControl escModsBtn2 = bridge.RegisterSimulatedStockControl(EscapeMenuPatcher.ModsButtonId, escLayout2.Handle);

        currentEscapeHandle = escRoot2.Handle;
        mcm.Tick();
        Assert.True(mcm.IsEscapeMenuButtonBound);
        Assert.True(bridge.SimulateNativeUiClick(escModsBtn2.Handle));
        Assert.True(mcm.IsOpen);
    }

    [Fact]
    public void Mcm_CustomHostAdapter_DelegatesLiveRegistrySaveAndResetWithoutDuplicatingState()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        var adapter = new StubMcmHostAdapter();
        using var mcm = new ModConfigMenuService(runtime, new McmServiceOptions
        {
            HostAdapter = adapter,
            InjectEscapeMenuButton = false,
        });

        Assert.Single(mcm.GetFilteredMods());
        Assert.Equal("custom-mod", mcm.GetFilteredMods()[0].Id);

        Assert.True(mcm.SetDraftValue("custom-mod", "enabledFlag", JsonValue.Create(false)));
        Assert.True(mcm.SetDraftValue("custom-mod", "threshold", JsonValue.Create(88)));
        Assert.True(mcm.ApplyAndSave("custom-mod"));
        Assert.Equal(1, adapter.SaveCount);
        Assert.False(adapter.Values["enabledFlag"]!.GetValue<bool>());
        Assert.Equal(88L, adapter.Values["threshold"]!.GetValue<long>());

        // Dirty draft must survive ModsChanged reload notifications!
        Assert.True(mcm.SetDraftValue("custom-mod", "threshold", JsonValue.Create(99)));
        adapter.RaiseModsChanged();
        Assert.True(mcm.HasUnsavedChanges("custom-mod"));
        Assert.Equal(99L, mcm.GetDraftValues("custom-mod")["threshold"]!.GetValue<long>());

        // Reset delegates cleanly to adapter.ResetSettings!
        Assert.True(mcm.ResetToDefaults("custom-mod"));
        Assert.Equal(1, adapter.ResetCount);
        Assert.True(adapter.Values["enabledFlag"]!.GetValue<bool>());
        Assert.Equal(50L, adapter.Values["threshold"]!.GetValue<long>());
    }

    [Fact]
    public void Mcm_HostStartupBannerSetting_PersistsAcrossRestart_WhileExplicitOverrideWins()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { ModsRootDirectory = tempRoot });
            runtime.Start();

            // Session 1: disable startup banner via MCM "LECE Host" settings and save.
            var emitted1 = new List<string>();
            using (var banner1 = new StartupChatBannerService(runtime, (text, _, _) => { emitted1.Add(text); return true; }, enabled: null))
            using (var mcm1 = new ModConfigMenuService(runtime, new McmServiceOptions
            {
                ModsRootDirectory = tempRoot,
                StartupBanner = banner1,
                InjectEscapeMenuButton = false,
            }))
            {
                Assert.True(banner1.Enabled);
                Assert.True(mcm1.SetDraftValue(LoaderMcmHostAdapter.HostModId, LoaderMcmHostAdapter.StartupBannerSettingKey, JsonValue.Create(false)));
                Assert.True(mcm1.ApplyAndSave(LoaderMcmHostAdapter.HostModId));
                Assert.False(banner1.Enabled);
            }

            // Session 2 (restart): persisted user-settings.json hydrates banner2.Enabled = false automatically!
            var emitted2 = new List<string>();
            using (var banner2 = new StartupChatBannerService(runtime, (text, _, _) => { emitted2.Add(text); return true; }, enabled: null))
            using (var mcm2 = new ModConfigMenuService(runtime, new McmServiceOptions
            {
                ModsRootDirectory = tempRoot,
                StartupBanner = banner2,
                InjectEscapeMenuButton = false,
            }))
            {
                Assert.False(banner2.Enabled);
                runtime.NotifyAreaEntered("1_1_town");
                Assert.Empty(emitted2);
                Assert.False(mcm2.GetCommittedValues(LoaderMcmHostAdapter.HostModId)[LoaderMcmHostAdapter.StartupBannerSettingKey]!.GetValue<bool>());
            }

            // Session 3: explicit constructor override (enabled: true) wins over persisted false!
            using (var banner3 = new StartupChatBannerService(runtime, (_, _, _) => true, enabled: true))
            using (var mcm3 = new ModConfigMenuService(runtime, new McmServiceOptions
            {
                ModsRootDirectory = tempRoot,
                StartupBanner = banner3,
                InjectEscapeMenuButton = false,
            }))
            {
                Assert.True(banner3.HasExplicitEnableOverride);
                Assert.True(banner3.Enabled);
                Assert.True(mcm3.GetCommittedValues(LoaderMcmHostAdapter.HostModId)[LoaderMcmHostAdapter.StartupBannerSettingKey]!.GetValue<bool>());
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void Mcm_NegativeRangeParsing_FloatBounds_DisposeCaptureGuard_AndHotCoolInvalidation()
    {
        // 1. Negative range parsing preserves minus signs across all supported delimiters.
        Assert.True(ModConfigMenuService.TryParseRangeText("-50, 50", out double lo1, out double hi1));
        Assert.Equal(-50.0, lo1);
        Assert.Equal(50.0, hi1);

        Assert.True(ModConfigMenuService.TryParseRangeText("-50, -10", out double lo2, out double hi2));
        Assert.Equal(-50.0, lo2);
        Assert.Equal(-10.0, hi2);

        Assert.True(ModConfigMenuService.TryParseRangeText("-12.5 .. -2.5", out double lo3, out double hi3));
        Assert.Equal(-12.5, lo3);
        Assert.Equal(-2.5, hi3);

        Assert.True(ModConfigMenuService.TryParseRangeText("-20 - 15", out double lo4, out double hi4));
        Assert.Equal(-20.0, lo4);
        Assert.Equal(15.0, hi4);

        Assert.False(ModConfigMenuService.TryParseRangeText("-50", out _, out _));

        // 2. Float range slider bounds never clamp negative values or invert when Min > 100 and Max == null.
        var negField = new McmSettingField("negRange", "Neg Range", McmSettingKind.Range, Min: null, Max: null);
        (float negMin, float negMax) = ModConfigMenuService.ComputeFloatRangeSliderBounds(negField, -25.5, 10.5);
        Assert.True(negMin <= -25.5f && negMax >= 10.5f && negMin < negMax);

        var highMinField = new McmSettingField("highRange", "High Range", McmSettingKind.Range, Min: 500.0, Max: null);
        (float highMin, float highMax) = ModConfigMenuService.ComputeFloatRangeSliderBounds(highMinField, 550.0, 650.0);
        Assert.Equal(500.0f, highMin);
        Assert.True(highMax >= 650.0f && highMin < highMax);

        // 3. End-to-end negative range edit through native .ui fallback TextBox + HotCool invalidation + Dispose capture guard.
        string tempRoot = CreateTempDirectory();
        try
        {
            var sim = new SimulatedNativeBridge();
            sim.AddStockFile(
                EscapeMenuPatcher.EscapeMenuVirtualPath,
                ClientTextEncoding.EncodeTextForPath(EscapeMenuPatcher.EscapeMenuVirtualPath, StockPoe329EscapeMenuUi));
            sim.AddStockFile(
                EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath,
                ClientTextEncoding.EncodeTextForPath(EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath, StockPoe329EscapeMenuUi));

            var dx11Bridge = new OverlayUnavailableBridge(sim);
            using var runtime = new ClientHostRuntime(dx11Bridge, new ClientHostOptions { ModsRootDirectory = tempRoot });
            runtime.Start();

            const string negRangeSettings = """
                {
                  "version": 1,
                  "settings": {
                    "offsetRange": {
                      "type": "range",
                      "of": "integer",
                      "default": [-10, 10],
                      "min": -100,
                      "max": 100,
                      "label": "Offset Range"
                    }
                  }
                }
                """;
            CreateDataModFolder(tempRoot, "range-mod", "Range Mod", "1.0.0", "Dev", "Negative range test", settingsJson: negRangeSettings);
            runtime.Loader.LoadModsFromDirectory(tempRoot);
            using IDisposable kb = runtime.Keybinds.RegisterForMod("range-mod", "range.test", "Range Key", KeyChord.FromKey(0x74), static () => { });

            var mcm = new ModConfigMenuService(runtime, new McmServiceOptions { ModsRootDirectory = tempRoot });

            // Verify both EscapeMenu.ui and HotCoolEscapeMenu.ui were invalidated on patch!
            Assert.Contains(
                sim.InvalidatedPaths,
                p => string.Equals(p, ClientTextEncoding.NormalizeVirtualPath(EscapeMenuPatcher.EscapeMenuVirtualPath), StringComparison.OrdinalIgnoreCase));
            Assert.Contains(
                sim.InvalidatedPaths,
                p => string.Equals(p, ClientTextEncoding.NormalizeVirtualPath(EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath), StringComparison.OrdinalIgnoreCase));

            mcm.Open("range-mod");
            IUiWindow fallback = Assert.IsAssignableFrom<IUiWindow>(mcm.NativeFallbackWindow);
            ITextBox rangeTxt = Assert.IsAssignableFrom<ITextBox>(fallback.Find("mcm_set_txt_0"));
            rangeTxt.Text = "-50, 50";
            Assert.IsAssignableFrom<IButton>(fallback.Find("mcm_apply_btn")).Click();

            JsonArray savedRange = Assert.IsType<JsonArray>(mcm.GetCommittedValues("range-mod")["offsetRange"]);
            Assert.Equal(-50L, savedRange[0]!.GetValue<long>());
            Assert.Equal(50L, savedRange[1]!.GetValue<long>());

            // Dispose prevents StartKeybindCapture from registering or leaking any OnKey handler.
            mcm.Dispose();
            Assert.False(mcm.StartKeybindCapture("range.test"));
            Assert.False(sim.SimulateKeyEvent(0x78, KeyModifiers.None, isDown: true));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private sealed class StubMcmHostAdapter : IMcmHostAdapter
    {
        private readonly McmSettingsSchema _schema = new(
            "custom-mod",
            "Custom Adapter Mod",
            [
                new McmSettingField("enabledFlag", "Enabled Flag", McmSettingKind.Bool, JsonValue.Create(true)),
                new McmSettingField("threshold", "Threshold", McmSettingKind.Integer, JsonValue.Create(50), Min: 0, Max: 100),
            ]);

        public Dictionary<string, JsonNode?> Values { get; } = new(StringComparer.Ordinal)
        {
            ["enabledFlag"] = JsonValue.Create(true),
            ["threshold"] = JsonValue.Create(50L),
        };

        public int SaveCount { get; private set; }
        public int ResetCount { get; private set; }

        public event Action? ModsChanged;

        public void RaiseModsChanged() => ModsChanged?.Invoke();

        public IReadOnlyList<McmModEntry> GetMods() =>
        [
            new McmModEntry(
                Id: "custom-mod",
                Name: "Custom Adapter Mod",
                Version: "1.6.0",
                Author: "SdkHost",
                Description: "Provided via IMcmHostAdapter.",
                ModDirectory: "/virtual/custom-mod",
                ModDataDirectory: "/virtual/.data/custom-mod",
                Generation: 2,
                Enabled: true,
                IsDisabled: false,
                DisabledReason: null,
                FaultCount: 0,
                LastFaultMessage: null,
                Depends: [],
                OptionalDepends: [],
                Conflicts: [],
                HasSettings: true,
                AvgFrameMicroseconds: 12.5,
                PeakFrameMicroseconds: 48.0),
        ];

        public McmSettingsSchema? GetSettingsSchema(string modId) =>
            string.Equals(modId, "custom-mod", StringComparison.OrdinalIgnoreCase) ? _schema : null;

        public IReadOnlyDictionary<string, JsonNode?> GetCommittedSettings(string modId) =>
            new Dictionary<string, JsonNode?>(Values.ToDictionary(static kv => kv.Key, static kv => kv.Value?.DeepClone()), StringComparer.Ordinal);

        public void SaveSettings(string modId, IReadOnlyDictionary<string, JsonNode?> values)
        {
            SaveCount++;
            foreach (KeyValuePair<string, JsonNode?> kv in values)
            {
                Values[kv.Key] = kv.Value?.DeepClone();
            }
        }

        public void ResetSettings(string modId)
        {
            ResetCount++;
            Values["enabledFlag"] = JsonValue.Create(true);
            Values["threshold"] = JsonValue.Create(50L);
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private sealed class DisposableNoop : IDisposable
    {
        public void Dispose() { }
    }

    private static string CreateTempDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lece-mcm-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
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
        catch (IOException)
        {
        }
    }

    private static string CreateDataModFolder(
        string modsRoot,
        string id,
        string name,
        string version,
        string author,
        string description,
        bool enabled = true,
        string? settingsJson = null)
    {
        string modDir = Path.Combine(modsRoot, id);
        Directory.CreateDirectory(modDir);

        using (var ms = new MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("id", id);
                w.WriteString("name", name);
                w.WriteString("version", version);
                w.WriteString("author", author);
                w.WriteString("description", description);
                w.WriteString("sdkVersionRange", ">=0.2.0 <2.0.0");
                w.WriteBoolean("enabled", enabled);
                w.WriteEndObject();
            }

            File.WriteAllBytes(Path.Combine(modDir, "mod.json"), ms.ToArray());
        }

        if (!string.IsNullOrWhiteSpace(settingsJson))
        {
            File.WriteAllText(Path.Combine(modDir, "settings.json"), settingsJson, new UTF8Encoding(false));
        }

        return modDir;
    }

    private sealed class IntegratedCallbackMod(Action<IClientContext> onLoad) : IClientMod
    {
        public void Load(IClientContext context) => onLoad(context);
        public void Unload() { }
    }

    private sealed class InferredMcmSettings
    {
        public bool EnableGlow { get; set; } = true;
        public int MaxItems { get; set; } = 25;
    }

    private static byte[] BuildMinimalRgba8Dds(uint width, uint height)
    {
        byte[] dds = new byte[128 + (int)(width * height * 4)];
        dds[0] = (byte)'D'; dds[1] = (byte)'D'; dds[2] = (byte)'S'; dds[3] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x1007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x41u); // DDPF_RGB | DDPF_ALPHAPIXELS
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(92, 4), 0x000000FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(96, 4), 0x0000FF00u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(100, 4), 0x00FF0000u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(104, 4), 0xFF000000u);
        dds.AsSpan(128).Fill(0xFF);
        return dds;
    }

    [Fact]
    public async Task ClientHostRuntime_DefaultPhaseBWiring_IntegratesBannerMcmLiveSettingsAndTrackedOverlay160()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            bridge.AddStockFile(
                EscapeMenuPatcher.EscapeMenuVirtualPath,
                ClientTextEncoding.EncodeTextForPath(EscapeMenuPatcher.EscapeMenuVirtualPath, StockPoe329EscapeMenuUi));

            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = tempRoot,
                AutoMountMergedCache = false,
                StartupChatBannerEnabled = true,
            });
            runtime.Start();

            // 1. Default wiring: StartupChatBanner & ModConfigMenu active, single lece.mod_settings tab, overlay.ini set.
            Assert.NotNull(runtime.StartupChatBanner);
            Assert.NotNull(runtime.ModConfigMenu);
            OverlayRegisteredTab mcmTab = Assert.Single(runtime.Overlay.RegisteredTabs, static t => t.Descriptor.Id == ModConfigMenuService.OverlayTabId);
            Assert.Equal("Mods (MCM)", mcmTab.Descriptor.Label);
            Assert.Equal(Path.Combine(tempRoot, "overlay.ini"), runtime.Overlay.Config.IniPath);
            Assert.True(runtime.ModConfigMenu!.IsEscapeMenuPatched);

            // Composable text patch on EscapeMenu.ui preserves the injected Mods button alongside another patch.
            using IDisposable extraPatch = runtime.FileOverlayService.RegisterTextPatch(
                EscapeMenuPatcher.EscapeMenuVirtualPath,
                static text => text + "\r\n// extra-mod-comment\r\n",
                priority: 500);
            string? patchedEscape = runtime.FileOverlayService.ReadAllText(EscapeMenuPatcher.EscapeMenuVirtualPath);
            Assert.NotNull(patchedEscape);
            Assert.True(EscapeMenuPatcher.HasModsButton(patchedEscape));
            Assert.Contains("extra-mod-comment", patchedEscape, StringComparison.Ordinal);

            // 2. Load a schema-backed mod and verify live IModSettingsService.Changed via runtime.ModConfigMenu + zero duplicate tab.
            string alphaDir = CreateDataModFolder(tempRoot, "alpha-mcm", "Alpha MCM", "1.6.0", "Dev", "Live settings test", settingsJson: """
                {
                  "version": 1,
                  "settings": {
                    "enabled": { "type": "bool", "label": "Enabled", "default": true },
                    "radius": { "type": "integer", "label": "Radius", "default": 40, "min": 10, "max": 200 }
                  }
                }
                """);
            int alphaChanged = 0;
            IModSettingsService? alphaSettings = null;
            OverlayTextureHandle modDdsHandle = default;
            OverlayFontHandle modFontHandle = default;
            byte[] sampleDds = BuildMinimalRgba8Dds(4, 4);
            byte[] fakeTtf = new byte[256];
            fakeTtf[0] = 0x00; fakeTtf[1] = 0x01; fakeTtf[2] = 0x00; fakeTtf[3] = 0x00; // TrueType sfnt magic

            using IDisposable stockDds = runtime.FileOverlayService.RegisterVirtualFile("Art/Icons/test_icon.dds", sampleDds);
            OverlayTextureHandle hostGameTex = runtime.Overlay.LoadGameTexture("Art/Icons/test_icon.dds");
            Assert.True(hostGameTex.IsValid);
            Assert.True(runtime.Overlay.TryGetTextureSize(hostGameTex, out uint gw, out uint gh));
            Assert.Equal(4u, gw);
            Assert.Equal(4u, gh);

            runtime.Loader.LoadInProcessMod(
                new ClientModManifest("alpha-mcm", "Alpha MCM", "1.6.0", "Dev", "Live settings test", SdkVersionRange: ">=1.0.0 <2.0.0"),
                new IntegratedCallbackMod(ctx =>
                {
                    alphaSettings = ctx.Settings;
                    ctx.Settings.Changed += () => alphaChanged++;
                    modDdsHandle = ctx.Game.Overlay.CreateTextureFromDds(sampleDds);
                    modFontHandle = ctx.Game.Overlay.LoadFontFromBytes(fakeTtf, 18f);
                    ctx.Game.Overlay.RegisterControlAction("alpha-mcm", "ping", _ => """{"pong":true}""");
                    Assert.True(ctx.Game.Overlay.TryGetTextureSize(modDdsHandle, out uint tw, out uint th) && tw == 4u && th == 4u);
                    Assert.Equal(hostGameTex, ctx.Game.Overlay.LoadGameTexture("Art/Icons/test_icon.dds"));
                    Assert.Contains("alpha-mcm/ping", ctx.Game.Overlay.GetRegisteredControlActions());
                }),
                alphaDir);

            Assert.True(modDdsHandle.IsValid);
            Assert.True(modFontHandle.IsValid);
            // Still strictly one lece.mod_settings tab (built-in fallback suppressed).
            Assert.Single(runtime.Overlay.RegisteredTabs, static t => t.Descriptor.Id == ModConfigMenuService.OverlayTabId);

            // Editing via runtime.ModConfigMenu fires IModSettingsService.Changed LIVE!
            Assert.True(runtime.ModConfigMenu.SetDraftValue("alpha-mcm", "radius", JsonValue.Create(125)));
            Assert.True(runtime.ModConfigMenu.ApplyAndSave("alpha-mcm"));
            Assert.Equal(1, alphaChanged);
            Assert.Equal(125L, Convert.ToInt64(alphaSettings!.GetRawValues()["radius"], System.Globalization.CultureInfo.InvariantCulture));

            // Reset via runtime.ModConfigMenu fires IModSettingsService.Changed LIVE and restores default!
            Assert.True(runtime.ModConfigMenu.ResetToDefaults("alpha-mcm"));
            Assert.Equal(2, alphaChanged);
            Assert.Equal(40L, Convert.ToInt64(alphaSettings.GetRawValues()["radius"], System.Globalization.CultureInfo.InvariantCulture));

            // 3. Load a code-inferred Load<T>() mod (no settings.json) and verify MCM exposes & edits it live.
            string betaDir = CreateDataModFolder(tempRoot, "beta-inferred", "Beta Inferred", "1.6.0", "Dev", "Code-inferred settings");
            int betaChanged = 0;
            IModSettingsService? betaSettings = null;
            runtime.Loader.LoadInProcessMod(
                new ClientModManifest("beta-inferred", "Beta Inferred", "1.6.0", "Dev", "Code-inferred settings", SdkVersionRange: ">=1.0.0 <2.0.0"),
                new IntegratedCallbackMod(ctx =>
                {
                    betaSettings = ctx.Settings;
                    ctx.Settings.Changed += () => betaChanged++;
                    _ = ctx.Settings.Load<InferredMcmSettings>();
                }),
                betaDir);

            IReadOnlyDictionary<string, JsonNode?> betaCommitted = runtime.ModConfigMenu.GetCommittedValues("beta-inferred");
            Assert.True(betaCommitted.ContainsKey("maxItems"));
            Assert.True(runtime.ModConfigMenu.SetDraftValue("beta-inferred", "maxItems", JsonValue.Create(77)));
            Assert.True(runtime.ModConfigMenu.ApplyAndSave("beta-inferred"));
            Assert.Equal(1, betaChanged);
            Assert.Equal(77, betaSettings!.Load<InferredMcmSettings>().MaxItems);

            // 4. StartupChatBanner emits strictly local chat greeting once per session (zero C->S 0x15 traffic).
            runtime.NotifyAreaEntered("1_1_town");
            runtime.TickFrame();
            Assert.Empty(bridge.SentChatLines);
            var greeting = Assert.Single(bridge.LocalChatMessages);
            Assert.Contains($"LECE v{SdkVersion.Current} Initialized. 2 mod(s) loaded.", greeting.Text, StringComparison.Ordinal);

            runtime.NotifyAreaEntered("1_1_1");
            runtime.TickFrame();
            Assert.Single(bridge.LocalChatMessages);

            runtime.NotifyDisconnected("logout");
            runtime.NotifyAreaEntered("1_1_town");
            runtime.TickFrame();
            Assert.Equal(2, bridge.LocalChatMessages.Count);

            // 5. Unloading alpha-mcm cleans up owned DDS texture, owned font, and namespaced control action!
            ModUnloadResult unload = await runtime.Loader.UnloadModAsync("alpha-mcm");
            Assert.True(unload.WasLoaded);
            Assert.False(runtime.Overlay.TryGetTextureSize(modDdsHandle, out _, out _));
            Assert.False(runtime.Overlay.TryInvokeControlAction("alpha-mcm/ping", null, out _));
            // Tick so OverlayService flushes the DestroyFont command into the LOV1 stream cleanly without errors.
            runtime.Overlay.IsVisible = true;
            runtime.TickFrame();
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void McmSettingsSchemaParser_AndModSettingsService_ParseRootLevelFieldDescriptorsLikeHarvestGarden()
    {
        const string harvestGardenSchema = """
            {
              "maxPlots": {
                "type": "int",
                "default": 6,
                "min": 1,
                "max": 24,
                "label": "Maximum Garden Plots"
              },
              "lifeforcePerSeed": {
                "type": "int",
                "default": 25,
                "min": 1,
                "max": 1000,
                "label": "Lifeforce Per Harvested Seed"
              },
              "autoRipenOnPlant": {
                "type": "bool",
                "default": true,
                "label": "Ripen Plots Automatically Over Time"
              }
            }
            """;

        McmSettingsSchema? mcmSchema = McmSettingsSchemaParser.Parse("harvest-garden", "Harvest Garden", harvestGardenSchema);
        Assert.NotNull(mcmSchema);
        Assert.Equal(3, mcmSchema!.Fields.Count);

        McmSettingField maxPlots = Assert.Single(mcmSchema.Fields, static f => f.Key == "maxPlots");
        Assert.Equal(McmSettingKind.Integer, maxPlots.Kind);
        Assert.Equal("Maximum Garden Plots", maxPlots.Label);
        Assert.Equal(6L, maxPlots.DefaultValue!.GetValue<long>());
        Assert.Equal(1.0, maxPlots.Min);
        Assert.Equal(24.0, maxPlots.Max);

        McmSettingField lifeforce = Assert.Single(mcmSchema.Fields, static f => f.Key == "lifeforcePerSeed");
        Assert.Equal(McmSettingKind.Integer, lifeforce.Kind);
        Assert.Equal(25L, lifeforce.DefaultValue!.GetValue<long>());

        McmSettingField autoRipen = Assert.Single(mcmSchema.Fields, static f => f.Key == "autoRipenOnPlant");
        Assert.Equal(McmSettingKind.Bool, autoRipen.Kind);
        Assert.True(autoRipen.DefaultValue!.GetValue<bool>());

        // Plain flat key-value objects without descriptor keys ("type"/"default") still infer primitive + Json fields cleanly.
        const string flatPlain = """{"retries": 3, "customMap": {"a": 1, "b": 2}}""";
        McmSettingsSchema? plainSchema = McmSettingsSchemaParser.Parse("plain-mod", "Plain", flatPlain);
        Assert.NotNull(plainSchema);
        Assert.Equal(McmSettingKind.Integer, plainSchema!.Fields.Single(static f => f.Key == "retries").Kind);
        Assert.Equal(McmSettingKind.Json, plainSchema.Fields.Single(static f => f.Key == "customMap").Kind);

        // Verify ModSettingsService also parses root-level descriptor maps and skips optional root metadata keys.
        string tempRoot = CreateTempDirectory();
        try
        {
            string modDir = CreateDataModFolder(tempRoot, "harvest-garden", "Harvest Garden", "1.6.0", "Dev", "Garden", settingsJson: """
                {
                  "version": 1,
                  "title": "Harvest Garden",
                  "maxPlots": { "type": "int", "default": 6, "min": 1, "max": 24, "label": "Maximum Garden Plots" },
                  "autoRipenOnPlant": { "type": "bool", "default": true, "label": "Auto Ripen" }
                }
                """);
            var svc = new ModSettingsService("harvest-garden", "Harvest Garden", modDir, Path.Combine(tempRoot, ".data", "harvest-garden"));
            Assert.NotNull(svc.Schema);
            Assert.Equal(2, svc.Schema!.Fields.Count);
            Assert.Equal(ModSettingKind.Int, svc.Schema.Fields.Single(static f => f.Key == "maxPlots").Kind);
            Assert.Equal(ModSettingKind.Bool, svc.Schema.Fields.Single(static f => f.Key == "autoRipenOnPlant").Kind);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public void HostRulesetAndChatTransports_ReflectLiveConnectionTokenDynamically()
    {
        using var sim = new SimulatedNativeBridge();
        using var rulesetDefault = new LocalExile.Client.Host.Transport.HostRulesetTransport(sim);
        using var chatDefault = new LocalExile.Client.Host.Transport.ChatFallbackTransport(sim);
        Assert.True(rulesetDefault.Info.IsConnected);
        Assert.True(chatDefault.Info.IsConnected);

        sim.SimulateConnectionLifecycle = true;
        sim.ActiveConnectionToken = 0;
        Assert.False(rulesetDefault.Info.IsConnected);
        Assert.False(chatDefault.Info.IsConnected);

        sim.ActiveConnectionToken = 0xCAFE_BEEFul;
        Assert.True(rulesetDefault.Info.IsConnected);
        Assert.True(chatDefault.Info.IsConnected);

        sim.ActiveConnectionToken = 0;
        Assert.False(rulesetDefault.Info.IsConnected);
        Assert.False(chatDefault.Info.IsConnected);
    }

    /// <summary>Thin forwarding wrapper simulating DX11 where <see cref="IOverlayService.IsAvailable"/> is <c>false</c>.</summary>
    internal sealed class OverlayUnavailableBridge(SimulatedNativeBridge inner) : INativeBridge
    {
        public ClientBuildId DetectedBuild => inner.DetectedBuild;
        public string BuildVersion => inner.BuildVersion;
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public nint ImageBase => inner.ImageBase;
        public bool IsOnGameThread => inner.IsOnGameThread;
        public IReadOnlyCollection<AddressEntry> EnumerateSymbols() => inner.EnumerateSymbols();
        public bool ResolveSymbol(string name, out ulong rva, out nint address) => inner.ResolveSymbol(name, out rva, out address);
        public bool VerifyExpectedBytes(nint address, string expectedBytesHex) => inner.VerifyExpectedBytes(address, expectedBytesHex);
        public ulong InstallInlineHook(string symbolName, nint detourTarget, out nint trampoline) => inner.InstallInlineHook(symbolName, detourTarget, out trampoline);
        public ulong InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot) => inner.InstallVtableHook(vtableAddress, slotIndex, detourTarget, out originalSlot);
        public bool RemoveHook(ulong hookHandle) => inner.RemoveHook(hookHandle);
        public void ReadMemory(nint address, Span<byte> destination) => inner.ReadMemory(address, destination);
        public void WriteMemory(nint address, ReadOnlySpan<byte> data) => inner.WriteMemory(address, data);
        public nint InvokeNative(string symbolName, ReadOnlySpan<nint> args) => inner.InvokeNative(symbolName, args);
        public IDisposable RegisterFrameCallback(Action<float> onFrame) => inner.RegisterFrameCallback(onFrame);
        public bool EnqueueGameThread(Action action) => inner.EnqueueGameThread(action);
        public int DrainGameThreadQueue(float deltaSeconds = 0f, int maxItems = 256) => inner.DrainGameThreadQueue(deltaSeconds, maxItems);
        public IDisposable RegisterFileOverlayResolver(Func<string, byte[]?> resolver) => inner.RegisterFileOverlayResolver(resolver);
        public byte[]? ReadStockGameFile(string virtualPath) => inner.ReadStockGameFile(virtualPath);
        public void InvalidateCachedAsset(string virtualPath) => inner.InvalidateCachedAsset(virtualPath);
        public IDisposable RegisterRulesetReceiver(byte rulesetId, Action<ReadOnlyMemory<byte>> onPayload) => inner.RegisterRulesetReceiver(rulesetId, onPayload);
        public void SendRulesetPacket(byte rulesetId, ReadOnlySpan<byte> payload) => inner.SendRulesetPacket(rulesetId, payload);
        public IDisposable RegisterChatInterceptor(Func<string, string, bool> onIncomingChat) => inner.RegisterChatInterceptor(onIncomingChat);
        public void SendChatLine(string text) => inner.SendChatLine(text);
        public IDisposable RegisterRawOpcodeReceiver(ushort opcode, Action<ReadOnlyMemory<byte>> onPayload) => inner.RegisterRawOpcodeReceiver(opcode, onPayload);
        public void SendRawPacket(ushort opcode, ReadOnlySpan<byte> payload) => inner.SendRawPacket(opcode, payload);
        public GealInvocationResult InvokeGeal(uint objectId, string entryName, bool isEvent, ReadOnlySpan<GealValue> args) => inner.InvokeGeal(objectId, entryName, isEvent, args);
        public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume) => inner.PlayAudio(pathOrEvent, isFmodEvent, volume);
        public void StopAudio(int channelHandle) => inner.StopAudio(channelHandle);
        public int ReadStat(string statKey, int defaultValue) => inner.ReadStat(statKey, defaultValue);
        public void WriteLocalStat(string statKey, int value) => inner.WriteLocalStat(statKey, value);
        public IReadOnlyCollection<WorldObjectInfo> GetWorldObjects() => inner.GetWorldObjects();
        public uint SpawnClientObject(string metadataPath, float x, float y, float z) => inner.SpawnClientObject(metadataPath, x, y, z);
        public bool RemoveClientObject(uint objectId) => inner.RemoveClientObject(objectId);
        public void PlayEffect(uint targetObjectId, string effectPath) => inner.PlayEffect(targetObjectId, effectPath);
        public IDisposable RegisterKeyCallback(Func<KeyEventArgs, bool> onKey) => inner.RegisterKeyCallback(onKey);
        public IDisposable RegisterMouseCallback(Func<MouseEventArgs, bool> onMouse) => inner.RegisterMouseCallback(onMouse);
        public OverlayState OverlayGetState() => OverlayState.Empty;
        public void Dispose() => inner.Dispose();
    }
}
