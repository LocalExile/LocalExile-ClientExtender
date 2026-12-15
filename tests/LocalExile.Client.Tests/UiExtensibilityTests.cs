using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class UiExtensibilityTests
{
    private const string PanelUi = """
        begin Frame
            id = ext_host;
            size = 640, 480;
        end
        """;

    private static (SimulatedNativeBridge Bridge, ClientHostRuntime Host, IUiWindow Window) CreateHost(string uiPath = "Metadata/UI/Mods/Ext/Panel.ui")
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var host = new ClientHostRuntime(bridge);
        IDisposable file = host.FileOverlayService.RegisterVirtualTextFile(uiPath, PanelUi);
        _ = file; // kept alive by overlay until host disposal? register returns disposable; leak intentionally bounded by host
        IUiWindow window = host.Ui.Load(uiPath, "ext_host");
        window.SetSize(640f, 480f);
        return (bridge, host, window);
    }

    private static SimulatedNativeBridge.SimulatedNativeUiControl Native(SimulatedNativeBridge bridge, IUiControl control) =>
        bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)control).NativeHandle)
        ?? throw new InvalidOperationException($"No simulated native control for '{control.Id}'.");

    private static void Click(SimulatedNativeBridge bridge, ClientHostRuntime host, int x, int y)
    {
        bool down = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, x, y);
        Assert.True(down);
        // InputService suppresses the paired Up after a consumed Down; poll the release through a frame callback.
        _ = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, x, y);
        host.TickFrame();
    }

    [Fact]
    public void RuntimeStyleAndPlaceholderSetters_ApplyNativeFieldsAndProperties()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            IUiControl frame = host.Ui.CreateFrame(window, "style_frame");
            Assert.True(frame.SetForegroundColorRgba(0x11223344u));
            Assert.True(frame.SetOutlineColorRgba(0xA1B2C3D4u));
            Assert.True(frame.SetGlowColorRgba(0x55667788u));
            var native = Native(bridge, frame);
            Assert.Equal(0x11223344u, native.ForegroundColorRgba);
            Assert.Equal(0xA1B2C3D4u, native.OutlineColorRgba);
            Assert.Equal(0x55667788u, native.GlowColorRgba);
            Assert.Equal("argb( 68, 17, 34, 51 )", frame.GetProperty("foreground_colour"));
            Assert.Equal("argb( 212, 161, 178, 195 )", frame.GetProperty("outline_colour"));
            Assert.Equal("argb( 136, 85, 102, 119 )", frame.GetProperty("glow_colour"));

            Assert.True(frame.SetBackgroundTexture(" Art/2DArt/UIImages/Mods/Header.dds "));
            Assert.Equal("Art/2DArt/UIImages/Mods/Header.dds", native.BackgroundTexture);
            Assert.Equal("Art/2DArt/UIImages/Mods/Header.dds", frame.GetProperty("background"));
            Assert.True(frame.ClearBackgroundTexture());
            Assert.Null(native.BackgroundTexture);
            Assert.Null(frame.GetProperty("background"));

            Assert.True(frame.SetBorderSprites(["Art/border.dds"]));
            Assert.Equal(Enumerable.Repeat("Art/border.dds", 8), native.BorderSprites);
            Assert.Equal(string.Join(", ", Enumerable.Repeat("Art/border.dds", 8)), frame.GetProperty("border"));

            string[] eight = Enumerable.Range(0, 8).Select(i => $"Art/b{i}.dds").ToArray();
            Assert.True(frame.SetBorderSprites(eight));
            Assert.Equal(eight, native.BorderSprites);
            Assert.Equal(string.Join(", ", eight), frame.GetProperty("border"));
            Assert.True(frame.ClearBorderSprites());
            Assert.Null(native.BorderSprites);
            Assert.Null(frame.GetProperty("border"));
            Assert.Throws<ArgumentException>(() => frame.SetBorderSprites(["a", "b", "c"]));

            Assert.True(frame.SetAutoSize(true, false));
            Assert.True(native.AutoWidth);
            Assert.False(native.AutoHeight);
            Assert.Equal(1, native.SetAutoSizeCallCount);
            Assert.Equal("true, false", frame.GetProperty("auto_size"));
            Assert.True(frame.SetAutoSize(false, true));
            Assert.False(native.AutoWidth);
            Assert.True(native.AutoHeight);
            Assert.Equal("false, true", frame.GetProperty("auto_size"));

            ILabel label = host.Ui.CreateLabel(window, "Header", "style_label");
            label.SetForegroundColorRgba(0xCCDDEEFFu);
            Assert.Equal(0xCCDDEEFFu, Native(bridge, label).ForegroundColorRgba);
            Assert.Equal(0xCCDDEEFFu, Native(bridge, label).LabelColorRgba);
            Assert.True(((IUiControl)label).SetForegroundColorRgba(0xCCDDEEFFu));
            Assert.Equal("argb( 255, 204, 221, 238 )", label.GetProperty("foreground_colour"));
            Assert.True(label.SetOutlineColorRgba(0x01020304u));
            Assert.True(label.SetGlowColorRgba(0x0A0B0C0Du));

            var textBox = Assert.IsAssignableFrom<ITextBox>(host.Ui.CreateControl(window, UiControlKind.TextBox, "placeholder_box"));
            var nativeBox = Native(bridge, textBox);
            Assert.Equal(string.Empty, textBox.Placeholder);
            textBox.Placeholder = " Search items... ";
            Assert.Equal(" Search items... ", textBox.Placeholder);
            Assert.Equal(" Search items... ", textBox.EmptyText);
            Assert.Equal(" Search items... ", nativeBox.EmptyText);
            Assert.Equal(1, nativeBox.SetEmptyTextCallCount);
            Assert.Equal(" Search items... ", textBox.GetProperty("empty_text"));
            textBox.EmptyText = string.Empty;
            Assert.Equal(string.Empty, textBox.Placeholder);
            Assert.Null(nativeBox.EmptyText);
            Assert.Equal(2, nativeBox.SetEmptyTextCallCount);
            Assert.Null(textBox.GetProperty("empty_text"));
        }
    }

    [Fact]
    public void PointerRouter_HandlesHoverClicksRightClickDoubleClickWheelAndNonConsumingRows()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            IUiControl row = host.Ui.CreateFrame(window, "row");
            row.SetPosition(0f, 0f);
            row.SetSize(120f, 30f);
            using IUiControlInteractions interactions = host.Ui.AttachInteractions(row);
            List<string> events = [];
            UiPointerEventArgs? lastClick = null;
            UiPointerEventArgs? lastRight = null;
            UiPointerEventArgs? lastWheel = null;
            interactions.MouseEnter += e => events.Add($"enter:{e.LocalX:0},{e.LocalY:0}");
            interactions.MouseLeave += _ => events.Add("leave");
            interactions.PointerDown += _ => events.Add("down");
            interactions.PointerUp += _ => events.Add("up");
            interactions.Clicked += e => { events.Add("click"); lastClick = e; };
            interactions.RightClicked += e => { events.Add("right"); lastRight = e; };
            interactions.DoubleClicked += _ => events.Add("double");
            interactions.Wheel += e => { events.Add($"wheel:{e.WheelDelta}"); lastWheel = e; e.Handled = true; };

            Assert.False(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 60, 15));
            Assert.True(interactions.IsHovered);
            Assert.Equal("enter:60,15", events[0]);
            events.Clear();

            bool downHandled = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 60, 15, KeyModifiers.Shift);
            Assert.True(downHandled);
            Assert.True(interactions.IsPressed);
            Assert.Contains("down", events);
            Assert.False(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 200, 100));
            Assert.False(interactions.IsHovered);
            Assert.Contains("leave", events);

            events.Clear();
            bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 60, 15);
            Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 60, 15, KeyModifiers.Shift));
            Assert.True(interactions.IsPressed);
            Assert.DoesNotContain("click", events);
            host.TickFrame();
            Assert.False(interactions.IsPressed);
            Assert.Contains("click", events);
            Assert.NotNull(lastClick);
            Assert.Equal(60f, lastClick!.X);
            Assert.Equal(15f, lastClick.Y);
            Assert.Equal(KeyModifiers.Shift, lastClick.Modifiers);
            Assert.Equal(MouseButton.Left, lastClick.Button);

            events.Clear();
            Assert.True(bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Down, 60, 15, KeyModifiers.Alt));
            Assert.True(bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Up, 60, 15, KeyModifiers.Alt));
            host.TickFrame();
            Assert.Contains("right", events);
            Assert.Equal(MouseButton.Right, lastRight!.Button);
            Assert.Equal(KeyModifiers.Alt, lastRight.Modifiers);

            events.Clear();
            Click(bridge, host, 60, 15);
            Click(bridge, host, 60, 15);
            Assert.Equal(2, events.Count(e => e == "click"));
            Assert.Single(events, e => e == "double");

            events.Clear();
            Assert.True(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Wheel, 60, 15, KeyModifiers.Control, wheelDelta: -120));
            Assert.Contains("wheel:-120", events);
            Assert.Equal(-120, lastWheel!.WheelDelta);
            Assert.True(lastWheel.Handled);

            // Non-consuming target: Down/Up reach the game, and clicks fire synchronously on Up.
            IUiControl plain = host.Ui.CreateFrame(window, "plain_row");
            plain.SetPosition(200f, 0f);
            plain.SetSize(100f, 25f);
            using IUiControlInteractions passive = host.Ui.AttachInteractions(plain, consumePointerEvents: false);
            passive.Clicked += _ => events.Add("passive_click");
            events.Clear();
            Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 220, 10));
            Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 220, 10));
            Assert.Contains("passive_click", events);
            Assert.Equal(1, events.Count(e => e == "passive_click"));

            interactions.Dispose();
            Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 60, 15));
            Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 60, 15));
        }
    }

    [Fact]
    public void DragHandle_MovesTargetWithThresholdClampsAndEvents()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            IUiControl target = host.Ui.CreateFrame(window, "drag_target");
            target.SetPosition(10f, 20f);
            target.SetSize(100f, 40f);
            IUiControl handle = host.Ui.CreateFrame(window, "drag_handle");
            handle.SetPosition(0f, 0f);
            handle.SetSize(100f, 20f);

            using IUiWindowDragHandle drag = host.Ui.EnableWindowDrag(target, handle, new UiDragMoveOptions
            {
                DragThreshold = 5f,
                ClampToViewport = false,
                MinX = -50f,
                MinY = -50f,
                MaxX = 300f,
                MaxY = 300f,
            });
            List<string> events = [];
            UiRect? lastMoved = null;
            drag.Moved += r => { events.Add("move"); lastMoved = r; };

            Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 20, 10));
            Assert.False(drag.IsDragging);
            // Below threshold: no drag yet.
            Assert.False(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 23, 12));
            Assert.False(drag.IsDragging);
            Assert.Equal(10f, target.Rect.X);
            // Cross threshold, move +40/+30 clamped to MaxX=300/MaxY=300 (target ends at 50,50).
            Assert.False(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 60, 40));
            Assert.True(drag.IsDragging);
            Assert.Equal(50f, target.Rect.X);
            Assert.Equal(50f, target.Rect.Y);
            Assert.Contains("move", events);
            Assert.Equal(target.Rect, lastMoved);
            // Clamp to bounds.
            bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 1000, 1000);
            Assert.Equal(300f, target.Rect.X);
            Assert.Equal(300f, target.Rect.Y);
            _ = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 1000, 1000);
            host.TickFrame();
            Assert.False(drag.IsDragging);

            drag.Enabled = false;
            Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 20, 10));
            Assert.False(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 120, 90));
            Assert.Equal(300f, target.Rect.X);
            bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 120, 90);
            host.TickFrame();
        }
    }

    [Fact]
    public void RichTextWidget_MeasuresWrapsSpacingStylesAndRoutesInteractiveRuns()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            using IUiRichTextWidget rich = host.Ui.CreateRichText(window, new UiRichTextOptions
            {
                FontId = "Fonts.Test",
                FontSize = 18f,
                Width = 400f,
                Wrap = true,
                LineSpacing = 6f,
                RunGap = 4f,
                HoverBackgroundRgba = 0x33445566u,
            }, "rich");
            Assert.Equal("rich", rich.Root.Id);
            int clicks = 0;
            int rightClicks = 0;
            List<UiRichTextPointerEventArgs> clicked = [];
            List<UiRichTextPointerEventArgs> hovered = [];
            List<UiRichTextPointerEventArgs> left = [];
            rich.RunClicked += clicked.Add;
            rich.RunRightClicked += clicked.Add;
            rich.RunHovered += hovered.Add;
            rich.RunHoverLeft += left.Add;

            rich.SetRuns(
                new UiTextRun("Alpha", ColorRgba: 0xFFAA00FFu)
                {
                    Id = "alpha",
                    Tag = 42,
                    OnClick = () => clicks++,
                    OnRightClick = () => rightClicks++,
                },
                new UiTextRun("Beta") { Id = "beta", OnClick = () => { } },
                new UiTextRun("Gamma") { Id = "gamma" });
            Assert.Equal(3, rich.Runs.Count);
            Assert.Equal(3, rich.Root.Children.Count);
            ILabel first = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[0]);
            ILabel second = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[1]);
            ILabel third = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[2]);
            Assert.Equal("Fonts.Test", first.GetProperty("font"));
            Assert.Equal("18", first.GetProperty("font_size"));
            Assert.Contains("<rgb(255, 170, 0)>", first.Text);
            Assert.Equal("Beta", second.Text);
            Assert.Equal("Gamma", third.Text);
            Assert.Equal(0f, first.Rect.X);
            Assert.Equal(0f, first.Rect.Y);
            Assert.Equal(first.Rect.Width + 4f, second.Rect.X);
            Assert.Equal(first.Rect.Y, second.Rect.Y);
            Assert.Equal(second.Rect.X + second.Rect.Width + 4f, third.Rect.X);
            Assert.Equal(first.Rect.Y, third.Rect.Y);
            Assert.Equal(19f, rich.Height);
            Assert.Equal(400f, rich.Root.Rect.Width);

            // Only interactive runs are hit targets: hovering Gamma routes to the surrounding row instead of a run.
            IUiControl row = host.Ui.CreateFrame(window, "rich_row");
            row.SetPosition(0f, 0f);
            row.SetSize(640f, 200f);
            using IUiControlInteractions rowInteractions = host.Ui.AttachInteractions(row);
            int rowHover = 0;
            rowInteractions.MouseEnter += _ => rowHover++;
            bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, (int)(third.Rect.X + 4f), (int)(third.Rect.Y + 4f));
            Assert.Equal(1, rowHover);
            Assert.Empty(hovered);

            // Hovering Alpha raises RunHovered with id/tag and applies the fallback hover background.
            var alphaCenterX = (int)(first.Rect.X + (first.Rect.Width / 2f));
            var alphaCenterY = (int)(first.Rect.Y + (first.Rect.Height / 2f));
            bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, alphaCenterX, alphaCenterY);
            UiRichTextPointerEventArgs hoverEv = Assert.Single(hovered);
            Assert.Equal(0, hoverEv.RunIndex);
            Assert.Equal("alpha", hoverEv.Run.Id);
            Assert.Equal(42, hoverEv.Run.Tag);
            Assert.Equal(0x33445566u, Native(bridge, first).BackgroundColorRgba);

            Click(bridge, host, alphaCenterX, alphaCenterY);
            Assert.Equal(1, clicks);
            UiRichTextPointerEventArgs clickEv = Assert.Single(clicked);
            Assert.Equal(MouseButton.Left, clickEv.Button);
            Assert.Equal("alpha", clickEv.Run.Id);
            clicked.Clear();
            _ = bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Down, alphaCenterX, alphaCenterY);
            _ = bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Up, alphaCenterX, alphaCenterY);
            host.TickFrame();
            Assert.Equal(1, rightClicks);
            UiRichTextPointerEventArgs rightEv = Assert.Single(clicked);
            Assert.Equal(MouseButton.Right, rightEv.Button);

            // Leaving the run restores background and raises RunHoverLeft.
            bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 600, 150);
            Assert.Single(left);
            Assert.Equal(0u, Native(bridge, first).BackgroundColorRgba);

            // Wrapping: 41 + 4 + 33 > 70 puts Beta and Gam on the second line; spacing increases total height.
            rich.Width = 70f;
            rich.SetRuns(
                new UiTextRun("Alpha") { Id = "a", OnClick = () => { } },
                new UiTextRun("Beta") { Id = "b", OnClick = () => { } },
                new UiTextRun("Gam"));
            first = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[0]);
            second = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[1]);
            third = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[2]);
            Assert.Equal(0f, first.Rect.Y);
            Assert.Equal(0f, second.Rect.X);
            Assert.Equal(first.Rect.Height + 6f, second.Rect.Y);
            Assert.Equal(second.Rect.X + second.Rect.Width + 4f, third.Rect.X);
            Assert.Equal(second.Rect.Y, third.Rect.Y);
            Assert.Equal(first.Rect.Height + 6f + second.Rect.Height, rich.Height);
            float beforeSpacing = rich.Height;
            rich.LineSpacing = 10f;
            Assert.Equal(beforeSpacing + 4f, rich.Height);
            rich.Wrap = false;
            Assert.False(rich.Wrap);
            second = Assert.IsAssignableFrom<ILabel>(rich.Root.Children[1]);
            Assert.Equal(0f, second.Rect.Y);
            rich.Width = 500f;
            rich.Clear();
            Assert.Empty(rich.Runs);
            Assert.Empty(rich.Root.Children);
            rich.SetFont("Fonts.Other", 22f);
            rich.SetRuns(new UiTextRun("One"), new UiTextRun("Two") { OnClick = () => { } });
            Assert.Equal("Fonts.Other", rich.Root.Children[0].GetProperty("font"));
            Assert.Equal("22", rich.Root.Children[0].GetProperty("font_size"));
            rich.Root.SetPosition(20f, 30f);
            rich.SetPosition(50f, 60f);
            Assert.Equal(50f, rich.Root.Rect.X);
            Assert.Equal(60f, rich.Root.Rect.Y);
        }
    }

    [Fact]
    public void ItemArtResolverAndPreview_ResolveBaseUniqueAndDirectPaths()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            byte[] bit = BuildMinimalDat(host, "BaseItemTypes",
            [
                new Dictionary<string, object>
                {
                    ["Id"] = "Metadata/Items/Currency/CurrencyRerollRare",
                    ["Width"] = 1,
                    ["Height"] = 1,
                    ["Name"] = "Chaos Orb",
                    ["DropLevel"] = 35,
                    ["ItemVisualIdentity"] = 0UL,
                },
            ]);
            byte[] ivi = BuildMinimalDat(host, "ItemVisualIdentity",
            [
                new Dictionary<string, object>
                {
                    ["Id"] = "CurrencyRerollRareVisual",
                    ["DDSFile"] = "2DItems/Currency/CurrencyRerollRare",
                },
                new Dictionary<string, object>
                {
                    ["Id"] = "UniqueStarVisual",
                    ["DDSFile"] = "Art/2DItems/Weapons/UniqueStar.dds",
                },
            ]);
            byte[] words = BuildMinimalDat(host, "Words",
            [
                new Dictionary<string, object> { ["Text"] = "Star of Wraeclast" },
            ]);
            byte[] unique = BuildMinimalDat(host, "UniqueStashLayout",
            [
                new Dictionary<string, object>
                {
                    ["WordsKey"] = 0UL,
                    ["ItemVisualIdentityKey"] = 1UL,
                    ["OverrideWidth"] = 2,
                    ["OverrideHeight"] = 3,
                },
            ]);
            using IDisposable f1 = host.FileOverlayService.RegisterVirtualFile("Data/BaseItemTypes.datc64", bit);
            using IDisposable f2 = host.FileOverlayService.RegisterVirtualFile("Data/ItemVisualIdentity.datc64", ivi);
            using IDisposable f3 = host.FileOverlayService.RegisterVirtualFile("Data/Words.datc64", words);
            using IDisposable f4 = host.FileOverlayService.RegisterVirtualFile("Data/UniqueStashLayout.datc64", unique);
            host.DatTables.InvalidateCache();

            Assert.True(host.Ui.TryResolveItemArt("Metadata/Items/Currency/CurrencyRerollRare", out UiItemArt? baseArt));
            Assert.NotNull(baseArt);
            Assert.Equal("Metadata/Items/Currency/CurrencyRerollRare", baseArt!.BaseItemTypeId);
            Assert.Equal("Chaos Orb", baseArt.Name);
            Assert.Equal(1, baseArt.Width);
            Assert.Equal(1, baseArt.Height);
            Assert.Equal(35, baseArt.DropLevel);
            Assert.Equal("CurrencyRerollRareVisual", baseArt.VisualIdentityId);
            Assert.Equal("Art/2DItems/Currency/CurrencyRerollRare.dds", baseArt.IconPath);
            Assert.False(baseArt.IsUnique);

            Assert.True(host.Ui.TryResolveItemArt("Chaos Orb", out UiItemArt? byName));
            Assert.Equal(baseArt.IconPath, byName!.IconPath);

            Assert.True(host.Ui.TryResolveItemArt("Star of Wraeclast", out UiItemArt? uniqueArt));
            Assert.NotNull(uniqueArt);
            Assert.True(uniqueArt!.IsUnique);
            Assert.Equal(string.Empty, uniqueArt.BaseItemTypeId);
            Assert.Equal("Star of Wraeclast", uniqueArt.Name);
            Assert.Equal(2, uniqueArt.Width);
            Assert.Equal(3, uniqueArt.Height);
            Assert.Equal("UniqueStarVisual", uniqueArt.VisualIdentityId);
            Assert.Equal("Art/2DItems/Weapons/UniqueStar.dds", uniqueArt.IconPath);

            Assert.True(host.Ui.TryResolveItemArt("Art/2DItems/Test/Thing.dds", out UiItemArt? direct));
            Assert.Equal("Art/2DItems/Test/Thing.dds", direct!.IconPath);
            Assert.Equal("Thing", direct.Name);
            Assert.False(host.Ui.TryResolveItemArt("Does Not Exist Anywhere", out UiItemArt? missing));
            Assert.Null(missing);
            Assert.False(host.Ui.TryResolveItemArt(" ", out _));

            using IUiItemPreview preview = host.Ui.CreateItemPreview(window, "Metadata/Items/Currency/CurrencyRerollRare", new UiItemPreviewOptions
            {
                Size = 64f,
                BackgroundRgba = 0x102030FFu,
                BorderRgba = 0x405060FFu,
            }, "chaos_preview");
            Assert.Equal("chaos_preview", preview.Root.Id);
            Assert.NotNull(preview.Art);
            Assert.Equal("Chaos Orb", preview.Art!.Name);
            Assert.True(preview.Icon.Visible);
            Assert.Equal("Art/2DItems/Currency/CurrencyRerollRare.dds", preview.Icon.TexturePath);
            Assert.Equal(64f, preview.Root.Rect.Width);
            Assert.Equal(64f, preview.Icon.Rect.Width);
            var nativeRoot = Native(bridge, preview.Root);
            Assert.Equal(0x102030FFu, nativeRoot.BackgroundColorRgba);
            Assert.Equal(0x405060FFu, nativeRoot.BorderColorRgba);

            preview.SetSize(80f);
            Assert.Equal(80f, preview.Root.Rect.Width);
            Assert.Equal(80f, preview.Icon.Rect.Width);
            preview.SetIconOverride("Art/2DItems/Custom/Override.dds");
            Assert.Equal("Art/2DItems/Custom/Override.dds", preview.Icon.TexturePath);
            preview.SetIconOverride(null);
            Assert.Equal(baseArt.IconPath, preview.Icon.TexturePath);
            Assert.False(preview.TrySetItem("missing item"));
            Assert.False(preview.Icon.Visible);
            Assert.Null(preview.Art);
            preview.SetIconOverride("Art/2DItems/Custom/Only.dds");
            Assert.True(preview.Icon.Visible);
            Assert.Equal("Art/2DItems/Currency/CurrencyRerollRare.dds", host.Ui.CreateItemPreview(window, "Chaos Orb", new UiItemPreviewOptions { Size = 32f }, "by_name_preview").Icon.TexturePath);
            Assert.Equal("Art/2DItems/Custom/Direct.dds", host.Ui.CreateItemPreview(window, "Art/2DItems/Custom/Direct.dds", null, "direct_preview").Icon.TexturePath);
        }
    }

    [Fact]
    public void WindowChrome_DragsWindowAndCloses()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            using IUiWindowChrome chrome = host.Ui.CreateWindowChrome(window, new UiWindowChromeOptions
            {
                Height = 30f,
                Title = "Tools",
                BackgroundRgba = 0x111213FFu,
                BorderRgba = 0x212223FFu,
                TextRgba = 0x313233FFu,
                BackgroundTexture = "Art/ChromeBg.dds",
                BorderTexture = "Art/ChromeBorder.dds",
                CloseButtonNormalImage = "Art/CloseNormal.dds",
                CloseButtonHoverImage = "Art/CloseHover.dds",
                CloseButtonPressedImage = "Art/ClosePressed.dds",
            }, "chrome");
            Assert.Equal("chrome", chrome.Root.Id);
            Assert.Same(chrome.Root, chrome.TitleBar);
            Assert.Equal("Tools", chrome.Title);
            Assert.Equal("Tools", chrome.TitleLabel.Text);
            Assert.NotNull(chrome.CloseButton);
            Assert.Equal(640f, chrome.Root.Rect.Width);
            Assert.Equal(30f, chrome.Root.Rect.Height);
            var nativeRoot = Native(bridge, chrome.Root);
            Assert.Equal("Art/ChromeBg.dds", nativeRoot.BackgroundTexture);
            Assert.Equal(Enumerable.Repeat("Art/ChromeBorder.dds", 8), nativeRoot.BorderSprites);
            Assert.Equal(0x111213FFu, nativeRoot.BackgroundColorRgba);
            Assert.Equal(0x212223FFu, nativeRoot.BorderColorRgba);
            Assert.Equal(0x313233FFu, Native(bridge, chrome.TitleLabel).ForegroundColorRgba);
            var nativeClose = Native(bridge, chrome.CloseButton!);
            Assert.Equal("Art/CloseNormal.dds", nativeClose.NormalImage);
            Assert.Equal("Art/CloseHover.dds", nativeClose.HoverImage);
            Assert.Equal("Art/ClosePressed.dds", nativeClose.PressedImage);

            chrome.Title = "Updated";
            Assert.Equal("Updated", chrome.TitleLabel.Text);
            chrome.SetSize(400f);
            Assert.Equal(400f, chrome.Root.Rect.Width);
            Assert.Equal(372f, chrome.CloseButton!.Rect.X);
            window.SetSize(500f, 300f);
            chrome.SyncLayout();
            Assert.Equal(500f, chrome.Root.Rect.Width);

            bool dragStartSeen = false;
            chrome.Root.SetPosition(0f, 0f);
            chrome.Root.SetSize(500f, 30f);
            bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 100, 15);
            bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 140, 45);
            dragStartSeen = window.Rect.X == 40f && window.Rect.Y == 30f;
            Assert.True(dragStartSeen);
            _ = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 140, 45);
            host.TickFrame();

            bool closeRequested = false;
            chrome.CloseRequested += () => closeRequested = true;
            // Layout uses the updated 500 width: close button at 500 - 26 - 2 = 472, y 2..28.
            Assert.Equal(472f, chrome.CloseButton!.Rect.X);
            Click(bridge, host, 480, 10);
            Assert.True(closeRequested);
            Assert.False(window.IsOpen);
        }
    }

    [Fact]
    public void StyledWidgets_TabStripSelectAndCheckBox_ThemeAndInteract()
    {
        var (bridge, host, window) = CreateHost();
        using (host)
        {
            var theme = new UiControlTheme
            {
                BackgroundRgba = 0x101010FFu,
                HoverBackgroundRgba = 0x202020FFu,
                PressedBackgroundRgba = 0x303030FFu,
                ActiveBackgroundRgba = 0x404040FFu,
                BorderRgba = 0x505050FFu,
                TextRgba = 0x606060FFu,
                MutedTextRgba = 0x707070FFu,
                NormalImage = "Art/Normal.dds",
                HoverImage = "Art/Hover.dds",
                PressedImage = "Art/Pressed.dds",
                FontId = "Fonts.Theme",
                FontSize = 16f,
                PaddingX = 6f,
                Gap = 4f,
            };

            // --- Tab strip ---
            using (IUiTabStrip tabs = host.Ui.CreateTabStrip(window, new UiTabStripOptions
            {
                Width = 304f,
                Height = 160f,
                TabHeight = 30f,
                Theme = theme,
            }, "tabs"))
            {
                IUiControl one = tabs.AddTab("One");
                IUiControl two = tabs.AddTab("Two", "Art/TabIcon.dds");
                IUiControl hidden = tabs.AddTab("Hidden", hidden: true);
                Assert.Equal(3, tabs.TabCount);
                Assert.Equal(0, tabs.ActiveTabIndex);
                Assert.Equal("tabs_tabpage_0", one.Id);
                Assert.True(one.Visible);
                Assert.False(two.Visible);
                Assert.False(hidden.Visible);
                Assert.False(tabs.Root.Children[4].Visible); // hidden tab header
                Assert.True(tabs.Root.Children[2].Rect.X > 150f);
                Assert.True(tabs.Root.Children[2].Rect.Width > 140f);
                var activeEntryRoot = tabs.Root.Children[0];
                var activeBg = activeEntryRoot.Children[0];
                var activeLabel = Assert.IsAssignableFrom<ILabel>(activeEntryRoot.Children[1]);
                Assert.Equal("One", activeLabel.Text);
                Assert.Equal("Fonts.Theme", activeLabel.GetProperty("font"));
                Assert.Equal(0x606060FFu, Native(bridge, activeLabel).ForegroundColorRgba);
                var activeNativeBg = Native(bridge, activeBg);
                Assert.Equal(0x404040FFu, activeNativeBg.BackgroundColorRgba);
                Assert.Equal(0x505050FFu, activeNativeBg.BorderColorRgba);
                Assert.Equal("Art/Normal.dds", activeNativeBg.NormalImage);
                Assert.Equal("Art/Hover.dds", activeNativeBg.HoverImage);
                Assert.Equal("Art/Pressed.dds", activeNativeBg.PressedImage);
                var secondEntryRoot = tabs.Root.Children[2];
                var secondLabel = Assert.IsAssignableFrom<ILabel>(secondEntryRoot.Children[1]);
                Assert.Equal(0x707070FFu, Native(bridge, secondLabel).ForegroundColorRgba);
                Assert.Equal("Art/TabIcon.dds", secondEntryRoot.Children[2].GetProperty("texture"));

                List<int> tabChanges = [];
                tabs.ActiveTabChanged += tabChanges.Add;
                Click(bridge, host, 200, 15);
                Assert.Equal(1, tabs.ActiveTabIndex);
                Assert.Equal([1], tabChanges);
                Assert.False(one.Visible);
                Assert.True(two.Visible);
                Assert.Equal(0x606060FFu, Native(bridge, secondLabel).ForegroundColorRgba);
                Assert.Equal(0x707070FFu, Native(bridge, activeLabel).ForegroundColorRgba);

                // Out-of-range selection throws; selecting the already-active tab is a no-op.
                Assert.Throws<ArgumentOutOfRangeException>(() => tabs.SelectTab(9));
                tabs.SelectTab(1);
                Assert.Single(tabChanges);
                tabs.Theme = theme with { ActiveBackgroundRgba = 0x909090FFu, TextRgba = 0xA0A0A0FFu };
                Assert.Equal(0xA0A0A0FFu, Native(bridge, secondLabel).ForegroundColorRgba);
                tabs.SetSize(360f, 120f);
                Assert.Equal(360f, tabs.Root.Rect.Width);
                tabs.ClearTabs();
                Assert.Equal(0, tabs.TabCount);
                Assert.Equal(-1, tabs.ActiveTabIndex);
            }

            // --- Select ---
            using (IUiSelect select = host.Ui.CreateSelect(window, new UiSelectOptions
            {
                Width = 160f,
                Height = 24f,
                DropDownHeight = 72f,
                Placeholder = "Choose",
                ArrowGlyph = "v",
                Theme = theme,
            }, "select"))
            {
                Assert.Equal(0, select.AddItem("Alpha", enabled: true, tag: 1));
                Assert.Equal(1, select.AddItem("Beta", enabled: false, tag: 2));
                Assert.Equal(2, select.AddItem("Gamma", enabled: true, tag: 3));
                Assert.Equal(3, select.AddItem("Delta", enabled: true, tag: 4));
                Assert.Equal(4, select.ItemCount);
                Assert.Equal(["Alpha", "Beta", "Gamma", "Delta"], select.Items);
                Assert.Equal(-1, select.SelectedIndex);
                Assert.Null(select.SelectedText);
                Assert.Equal("Choose", Assert.IsAssignableFrom<ILabel>(select.Root.Children[0].Children[1]).Text);
                var headerBg = select.Root.Children[0].Children[0];
                Assert.Equal(0x101010FFu, Native(bridge, headerBg).BackgroundColorRgba);
                Assert.Equal("Art/Normal.dds", Native(bridge, headerBg).NormalImage);
                List<int> selections = [];
                List<bool> opens = [];
                select.SelectionChanged += selections.Add;
                select.DropDownChanged += opens.Add;

                // Open by clicking the header.
                Click(bridge, host, 50, 12);
                Assert.True(select.IsOpen);
                Assert.Equal([true], opens);
                Assert.Equal(24f + 72f + 2f, select.Root.Rect.Height);
                var panel = select.Root.Children[1];
                Assert.True(panel.Visible);
                Assert.Equal(4, panel.Children.Count);
                // Simulated child rects are parent-local; shift row rects to their absolute dropdown positions like the game layout.
                for (int i = 0; i < panel.Children.Count; i++)
                {
                    nativeRow(i).Rect = new UiRect(0f, 24f + (i * 24f), 160f, 24f);
                }

                // Disabled row click does nothing.
                Click(bridge, host, 50, 24 + 24 + 12);
                Assert.True(select.IsOpen);
                Assert.Empty(selections);
                // Wheel scrolls the visible window (3 rows visible, 4 items).
                Assert.True(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Wheel, 50, 36, KeyModifiers.None, wheelDelta: -120));
                Assert.False(panel.Children[0].Visible);
                Assert.True(panel.Children[3].Visible);
                // Scroll back up then pick Gamma.
                bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Wheel, 50, 36, KeyModifiers.None, wheelDelta: 120);
                Assert.True(panel.Children[0].Visible);
                for (int i = 0; i < panel.Children.Count; i++)
                {
                    nativeRow(i).Rect = new UiRect(0f, 24f + (i * 24f), 160f, 24f);
                }
                Click(bridge, host, 50, 24 + (2 * 24) + 12);
                Assert.False(select.IsOpen);
                Assert.Equal(2, select.SelectedIndex);
                Assert.Equal("Gamma", select.SelectedText);
                Assert.Equal([2], selections);
                Assert.Equal([true, false], opens);
                Assert.Equal("Gamma", Assert.IsAssignableFrom<ILabel>(select.Root.Children[0].Children[1]).Text);
                Assert.False(panel.Visible);

                // Header click toggles open, outside click closes, programmatic selection and clear reset state.
                Click(bridge, host, 50, 12);
                Assert.True(select.IsOpen);
                Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 400, 200));
                Assert.False(select.IsOpen);
                select.SelectedIndex = 3;
                Assert.Equal("Delta", select.SelectedText);
                select.SelectedIndex = -1;
                Assert.Null(select.SelectedText);
                Assert.Equal("Choose", Assert.IsAssignableFrom<ILabel>(select.Root.Children[0].Children[1]).Text);
                select.DropDownHeight = 48f;
                Assert.Equal(48f, select.DropDownHeight);
                select.OpenDropDown();
                Assert.True(select.IsOpen);
                Assert.True(select.CloseDropDown());
                Assert.False(select.CloseDropDown());
                select.Visible = false;
                Assert.False(select.Root.Visible);
                select.Visible = true;
                select.Enabled = false;
                Assert.False(Native(bridge, select.Root).Enabled);
                select.Enabled = true;
                select.ClearItems();
                Assert.Equal(0, select.ItemCount);
                Assert.Equal(-1, select.SelectedIndex);
                Assert.Throws<ArgumentOutOfRangeException>(() => select.SelectedIndex = 1);

                SimulatedNativeBridge.SimulatedNativeUiControl nativeRow(int i) =>
                    Native(bridge, panel.Children[i]);
            }

            // --- Styled check box ---
            using (IUiStyledCheckBox check = host.Ui.CreateStyledCheckBox(window, new UiStyledCheckBoxOptions
            {
                Text = "Enable feature",
                Width = 220f,
                Height = 24f,
                IsChecked = false,
                CheckedGlyph = "X",
                Theme = theme,
            }, "check"))
            {
                Assert.Equal("check", check.Root.Id);
                Assert.False(check.IsChecked);
                Assert.Equal("Enable feature", check.Text);
                Assert.Equal(3, check.Root.Children.Count);
                var box = check.Root.Children[0];
                var glyph = Assert.IsAssignableFrom<ILabel>(check.Root.Children[1]);
                var caption = Assert.IsAssignableFrom<ILabel>(check.Root.Children[2]);
                Assert.Equal(string.Empty, glyph.Text);
                Assert.Equal("Fonts.Theme", caption.GetProperty("font"));
                Assert.Equal(0x101010FFu, Native(bridge, box).BackgroundColorRgba);
                Assert.Equal("Art/Normal.dds", Native(bridge, box).NormalImage);
                List<bool> changes = [];
                check.CheckedChanged += changes.Add;
                Click(bridge, host, 100, 12);
                Assert.True(check.IsChecked);
                Assert.Equal([true], changes);
                Assert.Equal("X", glyph.Text);
                Assert.Equal("Enable feature", check.Text);
                Assert.Equal(0x404040FFu, Native(bridge, box).BackgroundColorRgba);
                check.Text = "Renamed";
                Assert.Equal("Renamed", caption.Text);
                check.IsChecked = false;
                Assert.Equal("", glyph.Text);
                Assert.Equal([true, false], changes);
                check.Enabled = false;
                Assert.False(Native(bridge, check.Root).Enabled);
                Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 100, 12));
                bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 100, 12);
                host.TickFrame();
                Assert.False(check.IsChecked);
                check.Enabled = true;
                check.SetSize(260f, 28f);
                Assert.Equal(260f, check.Root.Rect.Width);
                Assert.Equal(28f, check.Root.Rect.Height);
                check.Visible = false;
                Assert.False(check.Root.Visible);
                check.Visible = true;
                check.Theme = theme with { ActiveBackgroundRgba = 0xBBBBBBFFu };
                Assert.True(check.IsChecked == false);
            }
        }
    }

    [Fact]
    public async Task TrackedUiService_ForwardsNewFactoriesAndCleansUpOnUnload()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Ext/Tracked.ui",
            PanelUi);
        host.Start();
        var mod = new ExtensibilityTrackingMod();
        LoadedClientMod loaded = host.Loader.LoadInProcessMod(
            new ClientModManifest("ext-tracked", "Ext Tracked", "1.0.0"),
            mod);
        Assert.Equal("ext-tracked", loaded.Manifest.Id);
        Assert.NotNull(mod.Chrome);
        Assert.NotNull(mod.Rich);
        Assert.NotNull(mod.Tabs);
        Assert.NotNull(mod.Select);
        Assert.NotNull(mod.Check);
        Assert.NotNull(mod.Preview);
        Assert.NotNull(mod.Interactions);
        Assert.NotNull(mod.Drag);
        Assert.Equal("tracked_chrome", mod.Chrome!.Root.Id);
        Assert.Equal("tracked_tabs", mod.Tabs!.Root.Id);
        Assert.Equal("tracked_select", mod.Select!.Root.Id);
        Assert.Equal("tracked_check", mod.Check!.Root.Id);
        Assert.Equal("tracked_rich", mod.Rich!.Root.Id);
        Assert.Equal("tracked_preview", mod.Preview!.Root.Id);
        Assert.Equal("Art/2DItems/Test/Mod.dds", mod.Preview.Icon.TexturePath);
        Assert.True(mod.Interactions!.IsHovered == false);

        // Pointer interaction is live before unload.
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 5, 5));
        _ = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 5, 5);
        host.TickFrame();

        ModUnloadResult unload = await host.Loader.UnloadModAsync("ext-tracked");
        Assert.True(unload.WasLoaded);
        Assert.True(((UiControlNode)mod.Chrome.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Rich.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Tabs.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Select.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Check.Root).IsDestroyed);
        Assert.True(((UiControlNode)mod.Preview.Root).IsDestroyed);
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 5, 5));
        Assert.False(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 5, 5));
    }

    private sealed class ExtensibilityTrackingMod : IClientMod
    {
        public IUiWindow? Window { get; private set; }
        public IUiControl? Row { get; private set; }
        public IUiControlInteractions? Interactions { get; private set; }
        public IUiWindowChrome? Chrome { get; private set; }
        public IUiWindowDragHandle? Drag { get; private set; }
        public IUiRichTextWidget? Rich { get; private set; }
        public IUiTabStrip? Tabs { get; private set; }
        public IUiSelect? Select { get; private set; }
        public IUiStyledCheckBox? Check { get; private set; }
        public IUiItemPreview? Preview { get; private set; }

        public void Load(IClientContext context)
        {
            IUiService ui = context.Game.Ui;
            Window = ui.Load("Metadata/UI/Mods/Ext/Tracked.ui", "ext_host");
            Window.SetSize(500f, 400f);
            Row = ui.CreateFrame(Window, "tracked_row");
            Row.SetSize(80f, 30f);
            Interactions = ui.AttachInteractions(Row);
            Chrome = ui.CreateWindowChrome(Window, new UiWindowChromeOptions { Title = "Tracked" }, "tracked_chrome");
            IUiControl handle = ui.CreateFrame(Window, "tracked_handle");
            handle.SetSize(80f, 20f);
            Drag = ui.EnableWindowDrag(Window, handle);
            Rich = ui.CreateRichText(Window, new UiRichTextOptions { Width = 200f }, "tracked_rich");
            Rich.SetRuns(new UiTextRun("Hello") { OnClick = () => { } });
            Tabs = ui.CreateTabStrip(Window, null, "tracked_tabs");
            Tabs.AddTab("One");
            Select = ui.CreateSelect(Window, null, "tracked_select");
            Select.AddItem("A");
            Check = ui.CreateStyledCheckBox(Window, new UiStyledCheckBoxOptions { Text = "On" }, "tracked_check");
            Preview = ui.CreateItemPreview(Window, "Art/2DItems/Test/Mod.dds", new UiItemPreviewOptions { Size = 32f }, "tracked_preview");
            Assert.True(ui.TryResolveItemArt("Art/2DItems/Test/Mod.dds", out UiItemArt? direct));
            Assert.Equal("Art/2DItems/Test/Mod.dds", direct!.IconPath);
        }

        public void Unload()
        {
        }
    }

    private static byte[] BuildMinimalDat(ClientHostRuntime host, string tableName, IReadOnlyList<Dictionary<string, object>> rows)
    {
        DatTableSchemaInfo schema = host.DatTables.GetSchema(tableName)
            ?? throw new InvalidOperationException($"Missing schema '{tableName}'.");
        var varStream = new MemoryStream();
        varStream.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
        byte[] fixedRows = new byte[rows.Count * schema.RowStride];
        for (int r = 0; r < rows.Count; r++)
        {
            Span<byte> row = fixedRows.AsSpan(r * schema.RowStride, schema.RowStride);
            foreach ((string columnName, object value) in rows[r])
            {
                DatColumnInfo col = schema.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"Column '{columnName}' not found in '{tableName}'.");
                switch (col.Type)
                {
                    case DatColumnType.String:
                    {
                        ulong offset = (ulong)varStream.Length;
                        varStream.Write(Encoding.Unicode.GetBytes((string)value));
                        varStream.Write([0, 0, 0, 0]);
                        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(col.Offset, 8), offset);
                        break;
                    }
                    case DatColumnType.ForeignRow:
                    case DatColumnType.Row:
                        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(col.Offset, 8), Convert.ToUInt64(value, CultureInfo.InvariantCulture));
                        break;
                    case DatColumnType.EnumRow:
                    case DatColumnType.U32:
                        BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(col.Offset, 4), Convert.ToUInt32(value, CultureInfo.InvariantCulture));
                        break;
                    case DatColumnType.I32:
                        BinaryPrimitives.WriteInt32LittleEndian(row.Slice(col.Offset, 4), Convert.ToInt32(value, CultureInfo.InvariantCulture));
                        break;
                    case DatColumnType.U16:
                        BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(col.Offset, 2), Convert.ToUInt16(value, CultureInfo.InvariantCulture));
                        break;
                    case DatColumnType.Bool:
                        row[col.Offset] = Convert.ToBoolean(value, CultureInfo.InvariantCulture) ? (byte)1 : (byte)0;
                        break;
                    default:
                        throw new NotSupportedException($"Column type {col.Type} is not supported by the minimal dat builder.");
                }
            }
        }

        byte[] varBytes = varStream.ToArray();
        byte[] output = new byte[4 + fixedRows.Length + varBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(0, 4), rows.Count);
        fixedRows.CopyTo(output, 4);
        varBytes.CopyTo(output, 4 + fixedRows.Length);
        return output;
    }
}
