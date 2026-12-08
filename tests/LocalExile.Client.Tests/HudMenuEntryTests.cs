using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class HudMenuEntryTests
{
    // Shape of PoE 3.29 HUD.ui around the menu (trimmed; the real file has 16 rows).
    private const string HudUi =
        "<DEFINITIONS>\r\n" +
        "\r\n" +
        "template IconLabelButton\r\n" +
        "\tid = MenuButton;\r\n" +
        "\tsize = $hudButtonSizeX, $hudButtonSizeY;\r\n" +
        "\tmargin = 0, 0, 0, 7;\r\n" +
        "end\r\n" +
        "\r\n" +
        "begin Frame\r\n" +
        "\tid = HUDLeft;\r\n" +
        "\tbegin StackLayout\r\n" +
        "\t\tid = menu;\r\n" +
        "\t\tauto_size = true;\r\n" +
        "\t\tvisible = false;\r\n" +
        "\t\tbegin IconLabelButton based on MenuButton\r\n" +
        "\t\t\tid = passiveButton;\r\n" +
        "\t\t\tbegin Label\r\n" +
        "\t\t\t\tid = num_points;\r\n" +
        "\t\t\tend\r\n" +
        "\t\tend\r\n" +
        "\t\tbegin IconLabelButton based on MenuButton\r\n" +
        "\t\t\tid = optionsButton;\r\n" +
        "\t\t\tnormal_image = \"Art/2DArt/UIImages/InGame/HUDOptionsPanelNormal\";\r\n" +
        "\t\tend\r\n" +
        "\tend\r\n" +
        "\tbegin StackLayout\r\n" +
        "\t\tid = other;\r\n" +
        "\tend\r\n" +
        "end\r\n";

    private static readonly HudMenuRow RowA = new(HudMenuPatcher.BuildRowId("moda", "open"), "Mod A", "ModA/Icon", "ModA/IconHover", "ModA/IconDown");
    private static readonly HudMenuRow RowB = new(HudMenuPatcher.BuildRowId("modb", "open"), "Say \"hi\"", "ModB/Icon", "ModB/Icon", "ModB/Icon");

    [Fact]
    public void Patcher_AppendsRowsAtEndOfMenuWithTemplateAndCaption()
    {
        string patched = HudMenuPatcher.PatchHudUi(HudUi, [RowA, RowB]);

        int menuEnd = patched.IndexOf("\tend\r\n\tbegin StackLayout\r\n\t\tid = other;", StringComparison.Ordinal);
        int options = patched.IndexOf("id = optionsButton;", StringComparison.Ordinal);
        int rowA = patched.IndexOf("id = lece_menu_moda__open;", StringComparison.Ordinal);
        int rowB = patched.IndexOf("id = lece_menu_modb__open;", StringComparison.Ordinal);
        Assert.True(options < rowA && rowA < rowB && rowB < menuEnd, patched);

        Assert.Contains(
            "\t\tbegin IconLabelButton based on MenuButton\r\n" +
            "\t\t\tid = lece_menu_moda__open;\r\n" +
            "\t\t\tnormal_image = \"ModA/Icon\";\r\n" +
            "\t\t\tpressed_image = \"ModA/IconDown\";\r\n" +
            "\t\t\thover_image = \"ModA/IconHover\";\r\n" +
            "\t\t\tbegin Label\r\n" +
            "\t\t\t\tid = lece_menucap_moda__open;\r\n" +
            "\t\t\t\ttext = \"Mod A\";\r\n",
            patched);
        Assert.Contains("text = \"Say 'hi'\";", patched);
        Assert.DoesNotContain("size = 47, 45;", patched);
        Assert.DoesNotContain("\n", patched.Replace("\r\n", string.Empty, StringComparison.Ordinal));

        // Idempotent: patching twice adds nothing.
        Assert.Equal(patched, HudMenuPatcher.PatchHudUi(patched, [RowA, RowB]));
    }

    [Fact]
    public void Patcher_WritesSizeWithoutTemplateAndLeavesTextWithoutMenuAlone()
    {
        string noTemplate = HudUi.Replace("\tid = MenuButton;\r\n", string.Empty, StringComparison.Ordinal);
        string patched = HudMenuPatcher.PatchHudUi(noTemplate, [RowA]);
        Assert.Contains("\t\tbegin IconLabelButton\r\n\t\t\tid = lece_menu_moda__open;\r\n\t\t\tsize = 47, 45;\r\n\t\t\tmargin = 0, 0, 0, 7;\r\n", patched);

        string noMenu = HudUi.Replace("id = menu;", "id = notmenu;", StringComparison.Ordinal);
        Assert.Equal(noMenu, HudMenuPatcher.PatchHudUi(noMenu, [RowA]));
        Assert.Equal(HudUi, HudMenuPatcher.PatchHudUi(HudUi, []));
    }

    [Fact]
    public void Patcher_KeepsLfAndSpaceIndentAndFindsMenuAfterOtherBlocks()
    {
        string ui =
            "begin Frame\n" +
            "    id = HUDLeft;\n" +
            "    begin StackLayout\n" +
            "        id = first;\n" +
            "    end\n" +
            "    begin StackLayout\n" +
            "        id = menu;\n" +
            "    end\n" +
            "end\n";
        string patched = HudMenuPatcher.PatchHudUi(ui, [RowA]);
        Assert.DoesNotContain("\r", patched);
        Assert.Contains(
            "        id = first;\n    end\n    begin StackLayout\n        id = menu;\n" +
            "        begin IconLabelButton\n            id = lece_menu_moda__open;\n            size = 47, 45;\n",
            patched);
        Assert.Contains("                id = lece_menucap_moda__open;\n", patched);
        Assert.EndsWith("            end\n        end\n    end\nend\n", patched);
    }

    [Fact]
    public void BuildRowId_IsInjectiveAndLabelIdsNeverEqualRowIds()
    {
        Assert.Equal("lece_menu_spectremanager__open", HudMenuPatcher.BuildRowId("spectremanager", " open "));
        Assert.Equal("lece_menu_my_x002dmod__open_0panel_cx", HudMenuPatcher.BuildRowId("my-mod", "open_panelX"));
        Assert.Equal("lece_menucap_spectremanager__open", HudMenuPatcher.BuildLabelId("lece_menu_spectremanager__open"));

        // Pairs that a plain "non-alphanumeric to _" mapping would merge.
        string[] ids =
        [
            HudMenuPatcher.BuildRowId("my-mod", "open"),
            HudMenuPatcher.BuildRowId("my_mod", "open"),
            HudMenuPatcher.BuildRowId("a", "b_open"),
            HudMenuPatcher.BuildRowId("a_b", "open"),
            HudMenuPatcher.BuildRowId("a", "Open"),
            HudMenuPatcher.BuildRowId("a", "open"),
            HudMenuPatcher.BuildRowId("a", "open_label"),
        ];
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(ids, id => Assert.Matches("^[a-z0-9_]+$", id));
        Assert.DoesNotContain(HudMenuPatcher.BuildLabelId(HudMenuPatcher.BuildRowId("a", "open")), ids, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Registry_UsesOptionsIconForSpritesTheGameDidNotLoadAtStartup()
    {
        var log = new List<string>();
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false, LogSink = (_, _, m) => log.Add(m) });
        bridge.AddStockTextFile("Art/UIImages1.txt", "\"Art/2DArt/UIImages/InGame/HUDWorldPanelNormal\" \"Art/a.dds\" 0 0 46 44\r\n\"Art/2DArt/UIImages/InGame/HUDWorldPanelHover\" \"Art/a.dds\" 0 0 46 44\r\n");
        // Registered at mod load: the game has already read the list, so this name never resolves in game UI.
        using IDisposable late = host.FileOverlayService.RegisterSprite("Mod/Late", "Art/b.dds", 0, 0, 46, 44);

        using IHudMenuEntry known = host.Screens.RegisterHudMenuEntryForMod("moda", "open", "A", "Art/2DArt/UIImages/InGame/HUDWorldPanelNormal", () => { }, "Art/2DArt/UIImages/InGame/HUDWorldPanelHover", "Mod/Late");
        using IHudMenuEntry unknown = host.Screens.RegisterHudMenuEntryForMod("modb", "open", "B", "Mod/Late", () => { }, "Art/2DArt/UIImages/InGame/HUDWorldPanelHover");

        HudMenuRow a = host.Screens.HudMenuRows[0];
        Assert.Equal(("Art/2DArt/UIImages/InGame/HUDWorldPanelNormal", "Art/2DArt/UIImages/InGame/HUDWorldPanelHover", "Art/2DArt/UIImages/InGame/HUDWorldPanelNormal"), (a.Sprite, a.HoverSprite, a.PressedSprite));
        HudMenuRow b = host.Screens.HudMenuRows[1];
        Assert.Equal(("Art/2DArt/UIImages/InGame/HUDOptionsPanelNormal", "Art/2DArt/UIImages/InGame/HUDOptionsPanelHover", "Art/2DArt/UIImages/InGame/HUDOptionsPanelDown"), (b.Sprite, b.HoverSprite, b.PressedSprite));
        Assert.Contains(log, m => m.Contains("'Mod/Late'", StringComparison.Ordinal) && m.Contains("spritePatches", StringComparison.Ordinal));

        // An overlay list (as .merged-cache mounts it) is the base: a name declared there is kept even when a mod also
        // registers it, while a RegisterSprite-only name on top still falls back.
        using IDisposable overlay = host.FileOverlayService.RegisterVirtualTextFile("Art/UIImages1.txt", "\"Mod/Declared\" \"Art/c.dds\" 0 0 46 44\r\n");
        using IDisposable again = host.FileOverlayService.RegisterSprite("Mod/Declared", "Art/c.dds", 0, 0, 46, 44);
        using IHudMenuEntry declared = host.Screens.RegisterHudMenuEntryForMod("modc", "open", "C", "Mod/Declared", () => { }, "Mod/Late");
        // A name the host never saw (e.g. from a native-only startup overlay such as Mods/<id>/client) is trusted.
        using IHudMenuEntry nativeOnly = host.Screens.RegisterHudMenuEntryForMod("modd", "open", "D", "Native/Only", () => { });
        HudMenuRow c = host.Screens.HudMenuRows[2];
        Assert.Equal(("Mod/Declared", "Mod/Declared", "Mod/Declared"), (c.Sprite, c.HoverSprite, c.PressedSprite));
        Assert.Equal("Native/Only", host.Screens.HudMenuRows[3].Sprite);

        // A refused duplicate does not log a fallback warning.
        int warnings = log.Count;
        Assert.Throws<InvalidOperationException>(() => host.Screens.RegisterHudMenuEntryForMod("modb", "open", "B", "Mod/Late", () => { }));
        Assert.Equal(warnings, log.Count);
    }

    [Fact]
    public void Registry_PatchesHudUi_RoutesClicks_UpdatesCaptions_AndRemovesRows()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });
        bridge.AddStockTextFile(HudMenuPatcher.HudVirtualPath, HudUi);

        int clicksA = 0;
        int clicksB = 0;
        IHudMenuEntry a = host.Screens.RegisterHudMenuEntryForMod("moda", "open", "Mod A", "ModA/Icon", () => clicksA++);
        IHudMenuEntry b = host.Screens.RegisterHudMenuEntryForMod("modb", "open", "Mod B", "ModB/Icon", () => clicksB++);

        // Same entry id from two mods gives two rows; the same id twice from one mod is refused.
        Assert.Throws<InvalidOperationException>(() => host.Screens.RegisterHudMenuEntryForMod("moda", " open ", "Again", "X", () => { }));
        Assert.Equal(["lece_menu_moda__open", "lece_menu_modb__open"], host.Screens.HudMenuRows.Select(r => r.ControlId));
        Assert.Equal("ModA/Icon", host.Screens.HudMenuRows[0].HoverSprite);

        string hudText = host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!;
        Assert.Contains("id = lece_menu_moda__open;", hudText);
        Assert.Contains("id = lece_menu_modb__open;", hudText);

        // Live HUD as the game builds it from the patched text: in-game UI root > HUD > HUDLeft > menu, plus another
        // panel with a "menu" of its own that must not be taken for the HUD menu.
        var root = bridge.RegisterSimulatedStockControl("root");
        var otherPanel = bridge.RegisterSimulatedStockControl("other_panel", root.Handle);
        var otherMenu = bridge.RegisterSimulatedStockControl("menu", otherPanel.Handle);
        var hudFrame = bridge.RegisterSimulatedStockControl("HUD", root.Handle);
        var left = bridge.RegisterSimulatedStockControl("HUDLeft", hudFrame.Handle);
        var menu = bridge.RegisterSimulatedStockControl("menu", left.Handle);
        var options = bridge.RegisterSimulatedStockControl("optionsButton", menu.Handle);
        var rowA = bridge.RegisterSimulatedStockControl("lece_menu_moda__open", menu.Handle);
        var labelA = bridge.RegisterSimulatedStockControl("lece_menucap_moda__open", rowA.Handle);
        var rowB = bridge.RegisterSimulatedStockControl("lece_menu_modb__open", menu.Handle);
        otherMenu.Visible = true;
        menu.Visible = true;
        bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
        bridge.SimulatedInGameUiHandle = root.Handle;
        bridge.SimulatedActivePanels = GamePanel.Hud;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, root.Handle);
        host.TickFrame();

        // A click on a stock row goes to the game.
        bridge.SimulatedHoveredControlHandle = options.Handle;
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 10, 10));

        // A click on a row's caption is swallowed, closes the menu and runs that row's callback on the next tick.
        bridge.SimulatedHoveredControlHandle = labelA.Handle;
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 10, 10));
        Assert.Equal(0, clicksA);
        host.TickFrame();
        Assert.Equal((1, 0), (clicksA, clicksB));
        Assert.False(menu.Visible);
        Assert.True(otherMenu.Visible);

        bridge.SimulatedHoveredControlHandle = rowB.Handle;
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Down, 10, 10));
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 10, 10));
        host.TickFrame();
        Assert.Equal((1, 1), (clicksA, clicksB));

        // Caption changes reach the live label and the patch.
        a.Label = "Mod A (Alt+K)";
        host.TickFrame();
        Assert.Equal("Mod A (Alt+K)", labelA.Text);
        Assert.Contains("text = \"Mod A (Alt+K)\";", host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!);

        // Disposing hides the live row, relayouts the menu, drops it from the patch and stops its clicks.
        int layouts = menu.LayoutUpdateCount;
        b.Dispose();
        host.TickFrame();
        Assert.False(rowB.Visible);
        Assert.True(rowA.Visible);
        Assert.True(menu.LayoutUpdateCount > layouts);
        Assert.DoesNotContain("lece_menu_modb__open", host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!);
        bridge.SimulatedHoveredControlHandle = rowB.Handle;
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 10, 10));

        // Registering the id again re-shows the row still in the live menu.
        using IHudMenuEntry b2 = host.Screens.RegisterHudMenuEntryForMod("modb", "open", "Mod B", "ModB/Icon", () => clicksB++);
        host.TickFrame();
        Assert.True(rowB.Visible);

        // A click queued before its row is disposed does not run.
        bridge.SimulatedHoveredControlHandle = rowA.Handle;
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 10, 10));
        a.Dispose();
        a.Dispose();
        host.TickFrame();
        Assert.Equal(1, clicksA);
        Assert.Equal(["lece_menu_modb__open"], host.Screens.HudMenuRows.Select(r => r.ControlId));

        Assert.Throws<ArgumentOutOfRangeException>(() => host.Screens.RegisterHudMenuEntryForMod("modb", new string('x', 65), "Long", "X", () => { }));
        host.Screens.RegisterHudMenuEntryForMod("modb", " " + new string('x', 64) + " ", "Long", "X", () => { }).Dispose();
    }

    [Fact]
    public async Task ModEntries_AreFaultIsolatedAndRemovedOnUnload()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nm-hudmenu-{Guid.NewGuid():N}");
        try
        {
            using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                KeybindsPath = Path.Combine(tempDir, "keybinds.json"),
                AutoMountMergedCache = false,
            });
            bridge.AddStockTextFile(HudMenuPatcher.HudVirtualPath, HudUi);

            string rowId = HudMenuPatcher.BuildRowId("hud-menu-bad", "open");
            var root = bridge.RegisterSimulatedStockControl("root");
            var hudFrame = bridge.RegisterSimulatedStockControl("HUD", root.Handle);
            var left = bridge.RegisterSimulatedStockControl("HUDLeft", hudFrame.Handle);
            var menu = bridge.RegisterSimulatedStockControl("menu", left.Handle);
            var row = bridge.RegisterSimulatedStockControl(rowId, menu.Handle);
            bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
            bridge.SetSimulatedPanelHandle(GamePanel.Hud, root.Handle);

            var faults = new List<(string ModId, Exception Error)>();
            host.Loader.ModFaulted += (modId, ex, _) => faults.Add((modId, ex));
            host.Loader.LoadInProcessMod(new ClientModManifest("hud-menu-bad", "Bad", "1.0.0"), new ThrowingMenuMod());
            Assert.Contains($"id = {rowId};", host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!);

            bridge.SimulatedHoveredControlHandle = row.Handle;
            Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 1, 1));
            host.TickFrame();

            // The loader, not the registry's own catch, saw the mod's exception.
            (string faultedMod, Exception error) = Assert.Single(faults);
            Assert.Equal("hud-menu-bad", faultedMod);
            Assert.Equal("intentional", error.Message);

            ModUnloadResult unload = await host.Loader.UnloadModAsync("hud-menu-bad");
            Assert.True(unload.WasLoaded);
            Assert.Empty(host.Screens.HudMenuRows);
            Assert.DoesNotContain("lece_menu_", host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class ThrowingMenuMod : IClientMod
    {
        public void Load(IClientContext context) =>
            _ = context.Game.Screens.RegisterHudMenuEntry("open", "Bad", "Bad/Icon", () => throw new InvalidOperationException("intentional"));
    }
}
