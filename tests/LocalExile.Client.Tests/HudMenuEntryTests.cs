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

    private static readonly HudMenuRow RowA = new("lece_menu_moda_open", "Mod A", "ModA/Icon", "ModA/IconHover", "ModA/IconDown");
    private static readonly HudMenuRow RowB = new("lece_menu_modb_open", "Say \"hi\"", "ModB/Icon", "ModB/Icon", "ModB/Icon");

    [Fact]
    public void Patcher_AppendsRowsAtEndOfMenuWithTemplateAndCaption()
    {
        string patched = HudMenuPatcher.PatchHudUi(HudUi, [RowA, RowB]);

        int menuEnd = patched.IndexOf("\tend\r\n\tbegin StackLayout\r\n\t\tid = other;", StringComparison.Ordinal);
        int options = patched.IndexOf("id = optionsButton;", StringComparison.Ordinal);
        int rowA = patched.IndexOf("id = lece_menu_moda_open;", StringComparison.Ordinal);
        int rowB = patched.IndexOf("id = lece_menu_modb_open;", StringComparison.Ordinal);
        Assert.True(options < rowA && rowA < rowB && rowB < menuEnd, patched);

        Assert.Contains(
            "\t\tbegin IconLabelButton based on MenuButton\r\n" +
            "\t\t\tid = lece_menu_moda_open;\r\n" +
            "\t\t\tnormal_image = \"ModA/Icon\";\r\n" +
            "\t\t\tpressed_image = \"ModA/IconDown\";\r\n" +
            "\t\t\thover_image = \"ModA/IconHover\";\r\n" +
            "\t\t\tbegin Label\r\n" +
            "\t\t\t\tid = lece_menu_moda_open_label;\r\n" +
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
        Assert.Contains("\t\tbegin IconLabelButton\r\n\t\t\tid = lece_menu_moda_open;\r\n\t\t\tsize = 47, 45;\r\n\t\t\tmargin = 0, 0, 0, 7;\r\n", patched);

        string noMenu = HudUi.Replace("id = menu;", "id = notmenu;", StringComparison.Ordinal);
        Assert.Equal(noMenu, HudMenuPatcher.PatchHudUi(noMenu, [RowA]));
        Assert.Equal(HudUi, HudMenuPatcher.PatchHudUi(HudUi, []));
    }

    [Fact]
    public void BuildRowId_SanitizesOwnerAndEntry()
    {
        Assert.Equal("lece_menu_spectre_manager_open_ui", HudMenuPatcher.BuildRowId("Spectre-Manager", " open.ui "));
        Assert.Equal("lece_menu_host_item", HudMenuPatcher.BuildRowId("host", " "));
    }

    [Fact]
    public void Registry_PatchesHudUi_RoutesClicks_UpdatesCaptions_AndRemovesRows()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });
        bridge.AddStockTextFile(HudMenuPatcher.HudVirtualPath, HudUi);

        int clicksA = 0;
        int clicksB = 0;
        IHudMenuEntry a = host.Screens.RegisterHudMenuEntryForMod("modA", "open", "Mod A", "ModA/Icon", () => clicksA++);
        IHudMenuEntry b = host.Screens.RegisterHudMenuEntryForMod("modB", "open", "Mod B", "ModB/Icon", () => clicksB++);

        // Same entry id from two mods gives two rows; the same id twice from one mod is refused.
        Assert.Throws<InvalidOperationException>(() => host.Screens.RegisterHudMenuEntryForMod("modA", "OPEN", "Again", "X", () => { }));
        Assert.Equal(["lece_menu_moda_open", "lece_menu_modb_open"], host.Screens.HudMenuRows.Select(r => r.ControlId));
        Assert.Equal("ModA/Icon", host.Screens.HudMenuRows[0].HoverSprite);

        string hudText = host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!;
        Assert.Contains("id = lece_menu_moda_open;", hudText);
        Assert.Contains("id = lece_menu_modb_open;", hudText);

        // Live HUD as the game builds it from the patched text.
        var hud = bridge.RegisterSimulatedStockControl("root");
        var left = bridge.RegisterSimulatedStockControl("HUDLeft", hud.Handle);
        var menu = bridge.RegisterSimulatedStockControl("menu", left.Handle);
        var options = bridge.RegisterSimulatedStockControl("optionsButton", menu.Handle);
        var rowA = bridge.RegisterSimulatedStockControl("lece_menu_moda_open", menu.Handle);
        var labelA = bridge.RegisterSimulatedStockControl("lece_menu_moda_open_label", rowA.Handle);
        var rowB = bridge.RegisterSimulatedStockControl("lece_menu_modb_open", menu.Handle);
        bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SimulatedActivePanels = GamePanel.Hud;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud.Handle);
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
        Assert.DoesNotContain("lece_menu_modb_open", host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!);
        bridge.SimulatedHoveredControlHandle = rowB.Handle;
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 10, 10));

        // Registering the id again re-shows the row still in the live menu.
        using IHudMenuEntry b2 = host.Screens.RegisterHudMenuEntryForMod("modB", "open", "Mod B", "ModB/Icon", () => clicksB++);
        host.TickFrame();
        Assert.True(rowB.Visible);

        a.Dispose();
        a.Dispose();
        Assert.Equal(["lece_menu_modb_open"], host.Screens.HudMenuRows.Select(r => r.ControlId));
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

            var hud = bridge.RegisterSimulatedStockControl("root");
            var menu = bridge.RegisterSimulatedStockControl("menu", hud.Handle);
            var row = bridge.RegisterSimulatedStockControl("lece_menu_hud_menu_bad_open", menu.Handle);
            bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
            bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud.Handle);

            host.Loader.LoadInProcessMod(new ClientModManifest("hud-menu-bad", "Bad", "1.0.0"), new ThrowingMenuMod());
            Assert.Contains("id = lece_menu_hud_menu_bad_open;", host.FileOverlayService.ReadAllText(HudMenuPatcher.HudVirtualPath)!);

            bridge.SimulatedHoveredControlHandle = row.Handle;
            Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 1, 1));
            host.TickFrame(); // The mod's exception is contained by the loader.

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
