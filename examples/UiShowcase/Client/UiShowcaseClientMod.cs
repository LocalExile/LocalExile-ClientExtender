using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

namespace UiShowcase.Client;

/// <summary>
/// Hybrid vector leaf control drawn by LECE's optional <see cref="ICustomUiDrawable"/> pass while the native
/// <c>ShowcaseGauge</c> Frame stays in the regular <c>.ui</c> control tree.
/// </summary>
public sealed class ShowcaseGauge : ICustomUiDrawable
{
    private float _phase;

    public string ControlTypeName => "ShowcaseGauge";

    public void OnInitialize(IUiControl hostControl) { }

    public void OnPropertyChanged(string propertyName, string value) { }

    public void OnFrame(float deltaSeconds) => _phase += deltaSeconds;

    public void OnDraw(IUiDrawContext context)
    {
        float w = context.Width;
        float h = context.Height;
        if (w <= 8f || h <= 8f)
        {
            return;
        }

        context.DrawRect(0f, 0f, w, h, OverlayColors.Rgba(11, 13, 18, 225), filled: true, rounding: 8f);
        context.DrawRect(0.5f, 0.5f, w - 0.5f, h - 0.5f, OverlayColors.Rgba(146, 108, 58, 220), filled: false, thickness: 1.5f, rounding: 8f);
        context.DrawText(16f, 10f, OverlayColors.Gold, "Hybrid ICustomUiDrawable.OnDraw", fontSizeVirtual: 28f);
        context.DrawText(16f, 46f, OverlayColors.Rgba(180, 184, 196, 255), "Live sine + vector bars rendered over the native Frame", fontSizeVirtual: 20f);

        float plotLeft = 18f;
        float plotRight = w - 18f;
        float plotTop = 80f;
        float plotBottom = h - 12f;
        float plotHeight = MathF.Max(1f, plotBottom - plotTop);
        uint grid = OverlayColors.Rgba(58, 54, 48, 150);
        for (int i = 0; i <= 4; i++)
        {
            float y = plotTop + (plotHeight * i / 4f);
            context.DrawLine(plotLeft, y, plotRight, y, grid, thickness: 1f);
        }

        int bars = 16;
        float span = plotRight - plotLeft;
        float barWidth = span / (bars * 1.6f);
        for (int i = 0; i < bars; i++)
        {
            float t = (float)i / bars;
            float v = 0.35f + (0.30f * MathF.Sin((t * 5.0f) + (_phase * 1.3f))) + (0.12f * MathF.Sin((t * 13.0f) - (_phase * 0.6f)));
            v = Math.Clamp(v, 0.08f, 0.95f);
            float x = plotLeft + (t * span);
            float top = plotBottom - (v * plotHeight);
            uint col = OverlayColors.Rgba((byte)(105 + (int)(t * 95)), (byte)(168 + (int)(v * 50)), (byte)(214 - (int)(t * 95)), 210);
            context.DrawRect(x, top, x + barWidth, plotBottom, col, filled: true, rounding: 2f);
        }

        const int points = 40;
        Span<float> xs = stackalloc float[points];
        Span<float> ys = stackalloc float[points];
        for (int i = 0; i < points; i++)
        {
            float t = (float)i / (points - 1);
            xs[i] = plotLeft + (t * span);
            float v = 0.55f + (0.28f * MathF.Sin((t * 6.28318f * 1.5f) + (_phase * 2.1f)));
            ys[i] = plotBottom - (v * plotHeight);
        }

        context.DrawPolyline(xs, ys, OverlayColors.Rgba(246, 214, 150, 255), thickness: 2.5f);
        context.DrawCircle(xs[points - 1], ys[points - 1], 4.5f, OverlayColors.Rgba(255, 234, 180, 255), filled: true);

        // Vector diamond icon in the header, mirroring the sprite diamond in the static card.
        ReadOnlySpan<float> dx = [w - 40f, w - 26f, w - 40f, w - 54f];
        ReadOnlySpan<float> dy = [12f, 26f, 40f, 26f];
        context.DrawConvexPolyFilled(dx, dy, OverlayColors.Gold);
    }

    public void OnDestroy() { }
}

/// <summary>
/// Client-only showcase mod: demonstrates stock .ui styling (sprite backgrounds, 9-slice border, state-art button,
/// glow/outline text), a merged <c>nativeClient.uiFonts</c> Open Sans title, runtime DDS shape + panel/progress/slider
/// widgets, and a hybrid vector <see cref="ICustomUiDrawable"/> gauge.
/// </summary>
public sealed class UiShowcaseClientMod : IClientMod
{
    private IClientContext? _context;
    private IUiWindow? _window;
    private IUiProgressBarWidget? _progress;
    private IUiSliderWidget? _slider;
    private ILabel? _progressLabel;
    private ILabel? _sliderLabel;
    private ILabel? _extrasStatus;
    private float _elapsed;
    private bool _opening;
    private bool _opened;
    private int _inGameFrames;

    public void Load(IClientContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        context.TrackDisposable(context.Game.Ui.RegisterControl<ShowcaseGauge>("ShowcaseGauge"));
        context.Game.Lifecycle.AreaEntered += OnAreaEntered;
        context.Game.Frame += OnFrame;
        context.Logger.Info("UiShowcase loaded.");
    }

    public void Unload()
    {
        if (_context is not null)
        {
            _context.Game.Lifecycle.AreaEntered -= OnAreaEntered;
            _context.Game.Frame -= OnFrame;
        }

        if (_window is not null)
        {
            _window.Closed -= OnWindowClosed;
            _window.Close();
        }

        _window = null;
        _progress = null;
        _slider = null;
        _progressLabel = null;
        _sliderLabel = null;
        _extrasStatus = null;
        _context = null;
    }

    private void OnAreaEntered(AreaEventArgs area) => OpenWindow();

    private void OnFrame(float deltaSeconds)
    {
        _elapsed += deltaSeconds;
        if (_context is null)
        {
            return;
        }

        if (_progress is not null)
        {
            double value = 0.5 + (0.5 * Math.Sin(_elapsed * 1.15));
            _progress.Value = value;
            if (_progressLabel is not null)
            {
                _progressLabel.Text = $"Runtime progress: {value * 100.0:0}%";
            }
        }

        if (_opened || _opening)
        {
            return;
        }

        if (_context.Game.Screens.IsInGame)
        {
            _inGameFrames++;
            if (_inGameFrames >= 45)
            {
                OpenWindow();
            }
        }
        else
        {
            _inGameFrames = 0;
        }
    }

    private void OpenWindow()
    {
        if (_opening || _opened || _context is null || !_context.Game.Screens.IsInGame)
        {
            return;
        }

        _opening = true;
        try
        {
            IUiService ui = _context.Game.Ui;
            IUiWindow window = ui.Load("Metadata/UI/Mods/showcase/Showcase.ui", "ui_showcase");
            window.Closed += OnWindowClosed;
            _context.TrackDisposable(window);
            _window = window;

            BuildRuntimeContent(window);

            _opened = true;
            _context.Logger.Info("UiShowcase window opened.");
        }
        catch (Exception ex)
        {
            _context.Logger.Warn($"UiShowcase window failed to open: {ex.Message}");
        }
        finally
        {
            _opening = false;
        }
    }

    private void OnWindowClosed()
    {
        _opened = false;
        _window = null;
        _progress = null;
        _slider = null;
        _progressLabel = null;
        _sliderLabel = null;
        _extrasStatus = null;
        _inGameFrames = 0;
    }

    private void BuildRuntimeContent(IUiWindow window)
    {
        if (_context is null)
        {
            return;
        }

        IUiService ui = _context.Game.Ui;
        IUiControl? host = window.Find("dynamic_host");
        if (host is null)
        {
            _context.Logger.Warn("UiShowcase: dynamic_host control was not found.");
            return;
        }

        // Custom window chrome replaces the static header title/diamond while keeping the .ui subtitle.
        IUiControl? staticTitle = window.Find("showcase_title");
        if (staticTitle is not null)
        {
            staticTitle.Visible = false;
        }

        IUiControl? staticDiamond = window.Find("title_diamond");
        if (staticDiamond is not null)
        {
            staticDiamond.Visible = false;
        }

        IUiWindowChrome chrome = ui.CreateWindowChrome(
            window,
            new UiWindowChromeOptions
            {
                Height = 48f,
                Title = "Native UI Showcase",
                FontId = "Fonts.UiShowcaseTitle",
                FontSize = 30f,
                BackgroundRgba = 0x141923F0u,
                BorderRgba = 0x8A7A5AFFu,
                TextRgba = 0xF0D08CFFu,
                BackgroundTexture = "Art/2DArt/UIImages/Mods/ui-showcase/PanelTile",
                CloseGlyph = "X",
            },
            "runtime_chrome");
        _context.TrackDisposable(chrome);

        ITextBox? search = window.Find<ITextBox>("showcase_search");
        if (search is not null)
        {
            search.Placeholder = "Search showcase...";
            search.TextChanged += text =>
            {
                if (_extrasStatus is not null)
                {
                    _extrasStatus.Text = string.IsNullOrEmpty(text) ? "Search: (all)" : $"Search: {text}";
                }

                _context?.Logger.Info($"UiShowcase search: {text}");
            };
        }

        IUiPanelWidget panel = ui.CreatePanel(
            host,
            new UiPanelOptions
            {
                Width = 432f,
                Height = 388f,
                Padding = 16f,
                Style = new UiPanelStyle
                {
                    FillRgba = UiShape.PackRgba(24, 22, 29, 238),
                    BorderRgba = UiShape.PackRgba(132, 98, 56, 255),
                    BorderWidth = 2f,
                    CornerRadius = 10f,
                    Shadow = true,
                    ShadowBlur = 12f,
                    ShadowOffsetY = 4f,
                    ShadowRgba = UiShape.PackRgba(0, 0, 0, 150),
                },
            },
            "runtime_panel");
        _context.TrackDisposable(panel);
        PlaceRelative(panel.Root, host, 0f, 0f);

        ILabel title = ui.CreateLabel(panel.Content, "Runtime shapes & widgets", "runtime_title");
        title.SetFont("Fonts.UiShowcaseTitle", 28f);
        title.SetForegroundColorRgba(0xF0D08CFFu);
        title.SetSize(350f, 30f);
        PlaceRelative(title, panel.Content, 0f, 0f);

        IPicture diamond = ui.Shapes.CreatePicture(
            panel.Content,
            new UiShape
            {
                Kind = UiShapeKind.Diamond,
                Width = 26,
                Height = 26,
                FillRgba = UiShape.PackRgba(240, 202, 124, 255),
                BorderRgba = UiShape.PackRgba(92, 62, 30, 255),
                BorderWidth = 2f,
            },
            "runtime_diamond");
        PlaceRelative(diamond, panel.Content, 0f, 40f);

        IUiItemPreview itemPreview = ui.CreateItemPreview(
            panel.Content,
            "Metadata/Items/Currency/CurrencyRerollRare",
            new UiItemPreviewOptions
            {
                Size = 32f,
                BackgroundRgba = 0x0C1017D8u,
                BorderRgba = 0x8A7A5AFFu,
            },
            "runtime_item_preview");
        _context.TrackDisposable(itemPreview);
        PlaceRelative(itemPreview.Root, panel.Content, 368f, 0f);

        IUiControl spriteSwatch = ui.CreateFrame(panel.Content, "runtime_sprite_swap");
        spriteSwatch.SetSize(44f, 44f);
        spriteSwatch.SetBackgroundColorRgba(0x141A24FFu);
        spriteSwatch.SetBorderColorRgba(0x8A7A5AFFu);
        spriteSwatch.SetBackgroundTexture("Art/2DArt/UIImages/Mods/ui-showcase/PanelTile");
        spriteSwatch.SetBorderSprites(
        [
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderTopLeft",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderTop",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderTopRight",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderLeft",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderRight",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderBottomLeft",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderBottom",
            "Art/2DArt/UIImages/Mods/ui-showcase/PanelBorderBottomRight",
        ]);
        spriteSwatch.SetAutoSize(false, false);
        PlaceRelative(spriteSwatch, panel.Content, 356f, 36f);

        ILabel diamondLabel = ui.CreateLabel(panel.Content, "Rounded panel + DDS diamond", "runtime_shape_label");
        diamondLabel.SetFont("Fonts[ \"TextBox\" ].Normal", 22f);
        diamondLabel.SetForegroundColorRgba(0xBEC2CCFFu);
        diamondLabel.SetSize(360f, 26f);
        PlaceRelative(diamondLabel, panel.Content, 38f, 40f);

        IPicture line = ui.Shapes.CreatePicture(
            panel.Content,
            new UiShape
            {
                Kind = UiShapeKind.LineHorizontal,
                Width = 400,
                Height = 4,
                GradientStartRgba = UiShape.PackRgba(242, 208, 138, 255),
                GradientEndRgba = UiShape.PackRgba(90, 70, 40, 0),
            },
            "runtime_line");
        PlaceRelative(line, panel.Content, 0f, 82f);

        _progressLabel = ui.CreateLabel(panel.Content, "Runtime progress: 50%", "runtime_progress_label");
        _progressLabel.SetFontSize(24f);
        _progressLabel.SetForegroundColorRgba(0xD2CCBEFFu);
        _progressLabel.SetSize(400f, 26f);
        PlaceRelative(_progressLabel, panel.Content, 0f, 98f);

        _progress = ui.CreateProgressBar(
            panel.Content,
            new UiProgressBarOptions
            {
                Width = 400f,
                Height = 22f,
                Value = 0.5,
                FillStartRgba = UiShape.PackRgba(184, 134, 46, 255),
                FillEndRgba = UiShape.PackRgba(240, 210, 122, 255),
                TrackRgba = UiShape.PackRgba(11, 14, 20, 230),
                TrackBorderRgba = UiShape.PackRgba(110, 98, 72, 255),
                CornerRadius = 6f,
            },
            "runtime_progress");
        _context.TrackDisposable(_progress);
        PlaceRelative(_progress.Root, panel.Content, 0f, 128f);

        _sliderLabel = ui.CreateLabel(panel.Content, "Interactive slider: 45", "runtime_slider_label");
        _sliderLabel.SetFont("Fonts.NormalSC", 24f);
        _sliderLabel.SetForegroundColorRgba(0xD2CCBEFFu);
        _sliderLabel.SetSize(400f, 26f);
        PlaceRelative(_sliderLabel, panel.Content, 0f, 174f);

        _slider = ui.CreateSlider(
            panel.Content,
            new UiSliderOptions
            {
                Width = 400f,
                Height = 28f,
                Minimum = 0.0,
                Maximum = 100.0,
                Value = 45.0,
                Step = 1.0,
                TrackThickness = 8f,
                KnobSize = 20f,
                FillStartRgba = UiShape.PackRgba(184, 134, 46, 255),
                FillEndRgba = UiShape.PackRgba(240, 210, 122, 255),
                KnobRgba = UiShape.PackRgba(232, 217, 176, 255),
                KnobBorderRgba = UiShape.PackRgba(74, 63, 42, 255),
                KnobBorderWidth = 2f,
            },
            "runtime_slider");
        _context.TrackDisposable(_slider);
        PlaceRelative(_slider.Root, panel.Content, 0f, 204f);
        _slider.ValueChanged += value =>
        {
            if (_sliderLabel is not null)
            {
                _sliderLabel.Text = $"Interactive slider: {value:0}";
            }
        };

        IPicture chip = ui.Shapes.CreatePicture(
            panel.Content,
            new UiShape
            {
                Kind = UiShapeKind.GradientLinear,
                Width = 190,
                Height = 42,
                GradientStartRgba = UiShape.PackRgba(126, 82, 38, 255),
                GradientEndRgba = UiShape.PackRgba(226, 184, 104, 255),
                BorderRgba = UiShape.PackRgba(255, 232, 178, 210),
                BorderWidth = 1.5f,
                CornerRadius = 9f,
                GradientHorizontal = true,
            },
            "runtime_gradient_chip");
        PlaceRelative(chip, panel.Content, 0f, 244f);

        ILabel chipLabel = ui.CreateLabel(panel.Content, "Runtime gradient shape", "runtime_chip_label");
        chipLabel.SetFont("Fonts.NormalSC", 22f);
        chipLabel.SetForegroundColorRgba(0xF0D08CFFu);
        chipLabel.SetSize(190f, 28f);
        PlaceRelative(chipLabel, panel.Content, 210f, 250f);

        ILabel richLine = ui.CreateLabel(panel.Content, string.Empty, "runtime_rich_label");
        richLine.SetFont("Fonts.Normal", 20f);
        richLine.SetRuns(
            new UiTextRun("Item Level: ", ColorRgba: 0xA8A69EFFu),
            new UiTextRun("86", ColorRgba: 0xF0D08CFFu, Bold: true),
            new UiTextRun("  ·  Quality: ", ColorRgba: 0xA8A69EFFu),
            new UiTextRun("+0%", ColorRgba: 0x7FB2FFFFu));
        richLine.SetSize(400f, 24f);
        PlaceRelative(richLine, panel.Content, 0f, 288f);

        IUiRichTextWidget interactiveRich = ui.CreateRichText(
            panel.Content,
            new UiRichTextOptions
            {
                FontId = "Fonts.Normal",
                FontSize = 18f,
                Width = 400f,
                Wrap = false,
                RunGap = 4f,
                HoverBackgroundRgba = 0x4A6A8A88u,
            },
            "runtime_rich_interactive");
        _context.TrackDisposable(interactiveRich);
        interactiveRich.SetRuns(
            new UiTextRun("Hover/click: ") { Id = "prompt" },
            new UiTextRun("[tag]")
            {
                Id = "tag",
                HoverBackgroundRgba = 0x6A552488u,
                OnClick = () => title.Text = "Runtime shapes · tag clicked",
                OnRightClick = () => title.Text = "Runtime shapes · tag right-clicked",
            },
            new UiTextRun("  "),
            new UiTextRun("[reset]")
            {
                Id = "reset",
                HoverBackgroundRgba = 0x385A4088u,
                OnClick = () => title.Text = "Runtime shapes & widgets",
            });
        interactiveRich.RunClicked += e =>
        {
            if (_extrasStatus is not null)
            {
                _extrasStatus.Text = $"Rich run: {e.Run.Id}";
            }

            _context?.Logger.Info($"UiShowcase rich run: {e.Run.Id}");
        };
        PlaceRelative(interactiveRich.Root, panel.Content, 0f, 316f);

        // Runtime extensibility strip: styled 4-tab strip, custom select/checkboxes, wrapped rich text.
        IUiPanelWidget extras = ui.CreatePanel(
            window,
            new UiPanelOptions
            {
                Width = 908f,
                Height = 198f,
                Padding = 14f,
                Style = new UiPanelStyle
                {
                    FillRgba = UiShape.PackRgba(20, 18, 24, 238),
                    BorderRgba = UiShape.PackRgba(132, 98, 56, 255),
                    BorderWidth = 2f,
                    CornerRadius = 10f,
                    Shadow = true,
                    ShadowBlur = 10f,
                    ShadowOffsetY = 3f,
                    ShadowRgba = UiShape.PackRgba(0, 0, 0, 140),
                },
            },
            "runtime_extras_panel");
        _context.TrackDisposable(extras);
        PlaceRelative(extras.Root, window, 36f, 728f);

        var theme = new UiControlTheme
        {
            BackgroundRgba = 0x141A24F2u,
            HoverBackgroundRgba = 0x232D3BFFu,
            PressedBackgroundRgba = 0x0D1118FFu,
            ActiveBackgroundRgba = 0x3A3222FFu,
            BorderRgba = 0x8A7A5AFFu,
            TextRgba = 0xE8D9B0FFu,
            MutedTextRgba = 0x9A9080FFu,
            NormalImage = "Art/2DArt/UIImages/Mods/ui-showcase/ButtonNormal",
            HoverImage = "Art/2DArt/UIImages/Mods/ui-showcase/ButtonHover",
            PressedImage = "Art/2DArt/UIImages/Mods/ui-showcase/ButtonPressed",
            FontId = "Fonts.Normal",
            FontSize = 18f,
            PaddingX = 6f,
            Gap = 2f,
        };

        IUiTabStrip tabs = ui.CreateTabStrip(
            extras.Content,
            new UiTabStripOptions
            {
                Width = 380f,
                Height = 170f,
                TabHeight = 28f,
                Theme = theme,
            },
            "runtime_tabs");
        _context.TrackDisposable(tabs);
        PlaceRelative(tabs.Root, extras.Content, 0f, 0f);
        string[] tabTitles = ["Overview", "Tags", "Items", "Settings"];
        string[] tabCaptions =
        [
            "Custom-styled 4-tab strip",
            "Independent tab pages",
            "Themeable hover/pressed art",
            "Click a tab to switch",
        ];
        for (int i = 0; i < tabTitles.Length; i++)
        {
            IUiControl page = tabs.AddTab(tabTitles[i]);
            ILabel caption = ui.CreateLabel(page, tabCaptions[i], $"runtime_tab_caption_{i}");
            caption.SetFont("Fonts.Normal", 18f);
            caption.SetForegroundColorRgba(0xD8D2C2FFu);
            caption.SetSize(344f, 26f);
            PlaceRelative(caption, page, 8f, 8f);
        }

        IUiSelect select = ui.CreateSelect(
            extras.Content,
            new UiSelectOptions
            {
                Width = 230f,
                Height = 26f,
                DropDownHeight = 104f,
                Placeholder = "Select item art...",
                Theme = theme,
            },
            "runtime_select");
        _context.TrackDisposable(select);
        select.AddItem("Chaos Orb");
        select.AddItem("Divine Orb");
        select.AddItem("Exalted Orb");
        select.AddItem("Mirror of Kalandra");
        PlaceRelative(select.Root, extras.Content, 400f, 4f);

        IUiStyledCheckBox hoverToggle = ui.CreateStyledCheckBox(
            extras.Content,
            new UiStyledCheckBoxOptions
            {
                Text = "Interactive rich runs",
                Width = 230f,
                Height = 24f,
                IsChecked = true,
                Theme = theme,
            },
            "runtime_hover_toggle");
        _context.TrackDisposable(hoverToggle);
        hoverToggle.CheckedChanged += value =>
        {
            interactiveRich.Visible = value;
            _context?.Logger.Info($"UiShowcase checkbox hover: {value}");
        };
        PlaceRelative(hoverToggle.Root, extras.Content, 400f, 42f);

        IUiStyledCheckBox previewToggle = ui.CreateStyledCheckBox(
            extras.Content,
            new UiStyledCheckBoxOptions
            {
                Text = "Item art preview",
                Width = 230f,
                Height = 24f,
                IsChecked = true,
                Theme = theme,
            },
            "runtime_preview_toggle");
        _context.TrackDisposable(previewToggle);
        previewToggle.CheckedChanged += value =>
        {
            itemPreview.Visible = value;
            _context?.Logger.Info($"UiShowcase checkbox preview: {value}");
        };
        PlaceRelative(previewToggle.Root, extras.Content, 400f, 74f);

        _extrasStatus = ui.CreateLabel(extras.Content, "Tabs · select · checkboxes", "runtime_extras_status");
        _extrasStatus.SetFont("Fonts.Normal", 18f);
        _extrasStatus.SetForegroundColorRgba(0xBEC2CCFFu);
        _extrasStatus.SetSize(240f, 24f);
        PlaceRelative(_extrasStatus, extras.Content, 400f, 108f);

        tabs.ActiveTabChanged += index =>
        {
            if (_extrasStatus is not null && index >= 0 && index < tabTitles.Length)
            {
                _extrasStatus.Text = $"Tab: {tabTitles[index]}";
            }

            if (index >= 0 && index < tabTitles.Length)
            {
                _context?.Logger.Info($"UiShowcase tab: {tabTitles[index]}");
            }
        };
        select.SelectionChanged += index =>
        {
            if (_extrasStatus is not null)
            {
                _extrasStatus.Text = index >= 0 ? $"Select: {select.SelectedText}" : "Select: (none)";
            }

            _context?.Logger.Info($"UiShowcase select: {select.SelectedText ?? "(none)"}");
        };

        IUiRichTextWidget wrappedRich = ui.CreateRichText(
            extras.Content,
            new UiRichTextOptions
            {
                FontId = "Fonts.Normal",
                FontSize = 18f,
                Width = 218f,
                Wrap = true,
                LineSpacing = 5f,
                RunGap = 3f,
            },
            "runtime_rich_wrapped");
        _context.TrackDisposable(wrappedRich);
        wrappedRich.SetRuns(
            new UiTextRun("Wrapped rich text: "),
            new UiTextRun("inline", ColorRgba: 0xF0D08CFFu),
            new UiTextRun(" measured "),
            new UiTextRun("segments", ColorRgba: 0x7FB2FFFFu),
            new UiTextRun(" with custom line spacing."));
        PlaceRelative(wrappedRich.Root, extras.Content, 650f, 4f);

        MakeVisibleRecursive(panel.Root, 0);
    }

    private static void PlaceRelative(IUiControl child, IUiControl parent, float x, float y)
    {
        UiRect bounds = parent.Rect;
        if (!child.MoveTo(bounds.X + x, bounds.Y + y))
        {
            child.SetPosition(x, y);
        }
    }

    private static void MakeVisibleRecursive(IUiControl control, int depth)
    {
        if (depth > 8)
        {
            return;
        }

        control.Visible = true;
        foreach (IUiControl child in control.Children)
        {
            MakeVisibleRecursive(child, depth + 1);
        }
    }
}
