using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

internal static class UiThemeHelper
{
    internal static void ApplyThemeImages(IUiControl control, UiControlTheme theme)
    {
        control.SetButtonImage(UiButtonImageState.Normal, theme.NormalImage ?? string.Empty);
        control.SetButtonImage(UiButtonImageState.Hover, theme.HoverImage ?? string.Empty);
        control.SetButtonImage(UiButtonImageState.Pressed, theme.PressedImage ?? string.Empty);
    }

    internal static void ApplyLabelFont(ILabel label, UiControlTheme theme)
    {
        if (!string.IsNullOrWhiteSpace(theme.FontId))
        {
            label.SetFont(theme.FontId, theme.FontSize);
        }

        label.SetTextAlign(UiTextAlign.MiddleLeft);
    }

    internal static uint ResolveBackground(UiControlTheme theme, bool active, bool hovered, bool pressed, bool enabled)
    {
        if (!enabled)
        {
            return theme.MutedTextRgba;
        }

        if (pressed)
        {
            return theme.PressedBackgroundRgba;
        }

        if (active)
        {
            return theme.ActiveBackgroundRgba;
        }

        return hovered ? theme.HoverBackgroundRgba : theme.BackgroundRgba;
    }

    internal static float Positive(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and positive.");
        }

        return value;
    }

    internal static float NonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and non-negative.");
        }

        return value;
    }
}

/// <summary>Custom-styled tab strip widget.</summary>
internal sealed class UiTabStripWidget : UiWidgetBase, IUiTabStrip
{
    private sealed class TabEntry
    {
        internal required string Title { get; set; }
        internal required bool Hidden { get; set; }
        internal required UiControlNode TabRoot { get; init; }
        internal required UiButtonNode Background { get; init; }
        internal required UiLabelNode Caption { get; init; }
        internal UiPictureNode? Icon { get; init; }
        internal required UiControlNode Content { get; init; }
        internal required UiControlInteractions Interactions { get; init; }
        internal bool Hovered { get; set; }
        internal bool Pressed { get; set; }
    }

    private readonly List<TabEntry> _tabs = [];
    private readonly float _tabHeight;
    private readonly float _tabWidth;
    private float _width;
    private float _height;
    private UiControlTheme _theme;
    private int _activeIndex = -1;

    internal UiTabStripWidget(UiService ui, UiWidgetRootNode root, UiTabStripOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        _width = UiThemeHelper.Positive(options.Width, nameof(options.Width));
        _height = UiThemeHelper.Positive(options.Height, nameof(options.Height));
        _tabHeight = UiThemeHelper.Positive(options.TabHeight, nameof(options.TabHeight));
        _tabWidth = UiThemeHelper.NonNegative(options.TabWidth, nameof(options.TabWidth));
        _theme = options.Theme ?? throw new ArgumentNullException(nameof(options), "Tab theme cannot be null.");
        root.SetSize(_width, _height);
        root.SetBackgroundColorRgba(0x00000000u);
    }

    /// <inheritdoc/>
    public int TabCount => _tabs.Count;

    /// <inheritdoc/>
    public int ActiveTabIndex => _activeIndex;

    /// <inheritdoc/>
    public UiControlTheme Theme
    {
        get => _theme;
        set
        {
            ThrowIfDisposed();
            _theme = value ?? throw new ArgumentNullException(nameof(value));
            ApplyAllStyles();
        }
    }

    /// <inheritdoc/>
    public event Action<int>? ActiveTabChanged;

    /// <inheritdoc/>
    public IUiControl AddTab(string title, string? iconPath = null, bool hidden = false)
    {
        ThrowIfDisposed();
        int index = _tabs.Count;
        string caption = title ?? string.Empty;
        float tabWidth = ComputeTabWidth(Math.Max(1, _tabs.Count + 1));
        var tabRoot = (UiControlNode)Ui.CreateFrame(RootNode, $"{RootNode.Id}_tab_{index}");
        tabRoot.SetSize(tabWidth, _tabHeight);
        var background = (UiButtonNode)Ui.CreateButton(tabRoot, string.Empty, $"{RootNode.Id}_tabbg_{index}");
        background.SetSize(tabWidth, _tabHeight);
        PlaceRelative(background, tabRoot, 0f, 0f);
        var label = (UiLabelNode)Ui.CreateLabel(tabRoot, caption, $"{RootNode.Id}_tablabel_{index}");
        UiThemeHelper.ApplyLabelFont(label, _theme);
        float initialLabelX = _theme.PaddingX;
        float initialLabelWidth = MathF.Max(1f, tabWidth - (2f * _theme.PaddingX));
        UiPictureNode? icon = null;
        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            icon = (UiPictureNode)Ui.CreatePicture(tabRoot, iconPath, $"{RootNode.Id}_tabicon_{index}");
            float iconSize = MathF.Max(1f, _tabHeight - 8f);
            icon.SetSize(iconSize, iconSize);
            PlaceRelative(icon, tabRoot, 4f, 4f);
            initialLabelX = MathF.Max(_theme.PaddingX, iconSize + 8f);
            initialLabelWidth = MathF.Max(1f, tabWidth - initialLabelX - _theme.PaddingX);
        }

        label.SetSize(initialLabelWidth, _tabHeight);
        PlaceRelative(label, tabRoot, initialLabelX, 0f);

        UiControlInteractions interactions = Ui.CreateInteractions(tabRoot, consumePointerEvents: true, priority: 15);
        var entry = new TabEntry
        {
            Title = caption,
            Hidden = hidden,
            TabRoot = tabRoot,
            Background = background,
            Caption = label,
            Icon = icon,
            Content = (UiControlNode)Ui.CreateFrame(RootNode, $"{RootNode.Id}_tabpage_{index}"),
            Interactions = interactions,
        };
        entry.Content.SetSize(_width, MathF.Max(1f, _height - _tabHeight));
        PlaceRelative(entry.Content, RootNode, 0f, _tabHeight);
        entry.Content.Visible = false;
        interactions.MouseEnter += _ =>
        {
            entry.Hovered = true;
            ApplyTabStyle(entry, index, index == _activeIndex);
        };
        interactions.MouseLeave += _ =>
        {
            entry.Hovered = false;
            entry.Pressed = false;
            ApplyTabStyle(entry, index, index == _activeIndex);
        };
        interactions.PointerDown += _ =>
        {
            entry.Pressed = true;
            ApplyTabStyle(entry, index, index == _activeIndex);
        };
        interactions.PointerUp += _ =>
        {
            entry.Pressed = false;
            ApplyTabStyle(entry, index, index == _activeIndex);
        };
        interactions.Clicked += _ =>
        {
            if (!entry.Hidden && index != _activeIndex)
            {
                SelectTab(index);
            }
        };

        _tabs.Add(entry);
        if (_activeIndex < 0 && !hidden)
        {
            _activeIndex = index;
        }

        LayoutTabs();
        return entry.Content;
    }

    /// <inheritdoc/>
    public void SelectTab(int index)
    {
        ThrowIfDisposed();
        if (index < 0 || index >= _tabs.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Tab index {index} is out of range [0, {_tabs.Count}).");
        }

        if (_activeIndex == index)
        {
            return;
        }

        _activeIndex = index;
        LayoutTabs();
        ActiveTabChanged?.Invoke(index);
    }

    /// <inheritdoc/>
    public void ClearTabs()
    {
        ThrowIfDisposed();
        foreach (TabEntry entry in _tabs)
        {
            entry.Interactions.Dispose();
            if (!entry.TabRoot.IsDestroyed) entry.TabRoot.Destroy();
            if (!entry.Content.IsDestroyed) entry.Content.Destroy();
        }

        _tabs.Clear();
        _activeIndex = -1;
    }

    /// <inheritdoc/>
    public void SetSize(float width, float height)
    {
        ThrowIfDisposed();
        _width = UiThemeHelper.Positive(width, nameof(width));
        _height = UiThemeHelper.Positive(height, nameof(height));
        RootNode.SetSize(_width, _height);
        LayoutTabs();
    }

    private float ComputeTabWidth(int visibleCount)
    {
        if (_tabWidth > 0f)
        {
            return _tabWidth;
        }

        int count = Math.Max(1, visibleCount);
        float gap = MathF.Max(0f, _theme.Gap);
        return MathF.Max(1f, (_width - (gap * (count - 1))) / count);
    }

    private void LayoutTabs()
    {
        int visibleCount = 0;
        foreach (TabEntry entry in _tabs)
        {
            if (!entry.Hidden)
            {
                visibleCount++;
            }
        }

        float gap = MathF.Max(0f, _theme.Gap);
        float tabWidth = ComputeTabWidth(visibleCount);
        int visibleIndex = 0;
        for (int i = 0; i < _tabs.Count; i++)
        {
            TabEntry entry = _tabs[i];
            bool showTab = !entry.Hidden;
            entry.TabRoot.Visible = showTab;
            if (!showTab)
            {
                entry.Content.Visible = false;
                continue;
            }

            float x = visibleIndex * (tabWidth + gap);
            visibleIndex++;
            entry.TabRoot.SetSize(tabWidth, _tabHeight);
            PlaceRelative(entry.TabRoot, RootNode, x, 0f);
            entry.Background.SetSize(tabWidth, _tabHeight);
            PlaceRelative(entry.Background, entry.TabRoot, 0f, 0f);
            float captionX = _theme.PaddingX;
            float iconSize = MathF.Max(1f, _tabHeight - 8f);
            if (entry.Icon is not null)
            {
                entry.Icon.SetSize(iconSize, iconSize);
                PlaceRelative(entry.Icon, entry.TabRoot, 4f, 4f);
                captionX = MathF.Max(captionX, iconSize + 8f);
            }

            entry.Caption.SetSize(MathF.Max(1f, tabWidth - captionX - _theme.PaddingX), _tabHeight);
            PlaceRelative(entry.Caption, entry.TabRoot, captionX, 0f);
            ApplyTabStyle(entry, i, i == _activeIndex);
            entry.Content.SetSize(_width, MathF.Max(1f, _height - _tabHeight));
            PlaceRelative(entry.Content, RootNode, 0f, _tabHeight);
            entry.Content.Visible = i == _activeIndex;
        }
    }

    private void ApplyAllStyles()
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            ApplyTabStyle(_tabs[i], i, i == _activeIndex);
        }

        LayoutTabs();
    }

    private void ApplyTabStyle(TabEntry entry, int index, bool active)
    {
        _ = index;
        _ = active;
        bool isActive = _tabs.IndexOf(entry) == _activeIndex;
        entry.Background.SetBackgroundColorRgba(
            UiThemeHelper.ResolveBackground(_theme, isActive, entry.Hovered, entry.Pressed, true));
        entry.Background.SetBorderColorRgba(_theme.BorderRgba);
        UiThemeHelper.ApplyThemeImages(entry.Background, _theme);
        entry.Caption.SetForegroundColorRgba(isActive ? _theme.TextRgba : _theme.MutedTextRgba);
        UiThemeHelper.ApplyLabelFont(entry.Caption, _theme);
        entry.Caption.SetTextAlign(UiTextAlign.MiddleCentre);
    }

    protected override void DisposeCore()
    {
        foreach (TabEntry entry in _tabs)
        {
            entry.Interactions.Dispose();
        }

        _tabs.Clear();
    }
}

/// <summary>Custom-styled dropdown/select widget.</summary>
internal sealed class UiSelectWidget : UiWidgetBase, IUiSelect
{
    private sealed class ItemEntry
    {
        internal required string Text { get; init; }
        internal required bool Enabled { get; init; }
        internal required uint Tag { get; init; }
        internal required UiControlNode RowRoot { get; init; }
        internal required UiButtonNode Background { get; init; }
        internal required UiLabelNode Caption { get; init; }
        internal UiControlInteractions? Interactions { get; init; }
        internal bool Hovered { get; set; }
        internal bool Pressed { get; set; }
    }

    private readonly float _width;
    private readonly float _height;
    private readonly List<ItemEntry> _items = [];
    private readonly UiControlNode _headerRoot;
    private readonly UiButtonNode _headerBackground;
    private readonly UiLabelNode _headerLabel;
    private readonly UiLabelNode _arrowLabel;
    private readonly UiControlNode _panel;
    private readonly UiControlInteractions _headerInteractions;
    private readonly IDisposable? _downObserver;
    private UiControlTheme _theme;
    private float _dropDownHeight;
    private string _placeholder;
    private string _arrowGlyph;
    private int _selectedIndex = -1;
    private int _scrollOffset;
    private bool _isOpen;
    private bool _enabled = true;
    private bool _visible = true;
    private bool _headerHovered;
    private bool _headerPressed;

    internal UiSelectWidget(UiService ui, UiWidgetRootNode root, UiSelectOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        _width = UiThemeHelper.Positive(options.Width, nameof(options.Width));
        _height = UiThemeHelper.Positive(options.Height, nameof(options.Height));
        _dropDownHeight = UiThemeHelper.Positive(options.DropDownHeight, nameof(options.DropDownHeight));
        _theme = options.Theme ?? throw new ArgumentNullException(nameof(options), "Select theme cannot be null.");
        _placeholder = options.Placeholder ?? string.Empty;
        _arrowGlyph = options.ArrowGlyph ?? "v";
        root.SetSize(_width, _height);
        root.SetBackgroundColorRgba(0x00000000u);

        _headerRoot = (UiControlNode)Ui.CreateFrame(root, $"{root.Id}_header");
        _headerRoot.SetSize(_width, _height);
        PlaceRelative(_headerRoot, root, 0f, 0f);
        _headerBackground = (UiButtonNode)Ui.CreateButton(_headerRoot, string.Empty, $"{root.Id}_headerbg");
        _headerBackground.SetSize(_width, _height);
        PlaceRelative(_headerBackground, _headerRoot, 0f, 0f);
        _headerLabel = (UiLabelNode)Ui.CreateLabel(_headerRoot, _placeholder, $"{root.Id}_headerlabel");
        _headerLabel.SetSize(MathF.Max(1f, _width - (2f * _theme.PaddingX) - 18f), _height);
        PlaceRelative(_headerLabel, _headerRoot, _theme.PaddingX, 0f);
        _arrowLabel = (UiLabelNode)Ui.CreateLabel(_headerRoot, _arrowGlyph, $"{root.Id}_arrow");
        _arrowLabel.SetSize(18f, _height);
        PlaceRelative(_arrowLabel, _headerRoot, MathF.Max(1f, _width - 22f), 0f);
        _arrowLabel.SetTextAlign(UiTextAlign.MiddleCentre);

        _panel = (UiControlNode)Ui.CreateFrame(root, $"{root.Id}_panel");
        _panel.SetSize(_width, 1f);
        PlaceRelative(_panel, root, 0f, _height);
        _panel.Visible = false;

        _headerInteractions = Ui.CreateInteractions(_headerRoot, consumePointerEvents: true, priority: 60);
        _headerInteractions.MouseEnter += _ =>
        {
            _headerHovered = true;
            ApplyHeaderStyle();
        };
        _headerInteractions.MouseLeave += _ =>
        {
            _headerHovered = false;
            _headerPressed = false;
            ApplyHeaderStyle();
        };
        _headerInteractions.PointerDown += _ =>
        {
            _headerPressed = true;
            ApplyHeaderStyle();
        };
        _headerInteractions.PointerUp += _ =>
        {
            _headerPressed = false;
            ApplyHeaderStyle();
        };
        _headerInteractions.Clicked += _ =>
        {
            if (!_enabled)
            {
                return;
            }

            if (_isOpen)
            {
                CloseDropDown();
            }
            else
            {
                OpenDropDown();
            }
        };
        _downObserver = Ui.ObservePointerDown(OnPointerDownAnywhere);
        ApplyHeaderStyle();
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> Items => _items.Select(i => i.Text).ToArray();

    /// <inheritdoc/>
    public int ItemCount => _items.Count;

    /// <inheritdoc/>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            ThrowIfDisposed();
            if (value < -1 || value >= _items.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"SelectedIndex must be in [-1, {_items.Count}).");
            }

            if (_selectedIndex == value)
            {
                return;
            }

            _selectedIndex = value;
            EnsureSelectedVisible();
            UpdateHeaderText();
            ApplyAllRowStyles();
            SelectionChanged?.Invoke(value);
        }
    }

    /// <inheritdoc/>
    public string? SelectedText => _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex].Text : null;

    /// <inheritdoc/>
    public bool IsOpen => _isOpen;

    /// <inheritdoc/>
    public float DropDownHeight
    {
        get => _dropDownHeight;
        set
        {
            ThrowIfDisposed();
            _dropDownHeight = UiThemeHelper.Positive(value, nameof(value));
            _scrollOffset = Math.Clamp(_scrollOffset, 0, Math.Max(0, _items.Count - VisibleRowCount));
            LayoutRows();
            if (_isOpen)
            {
                LayoutOpenState();
            }
        }
    }

    /// <inheritdoc/>
    public UiControlTheme Theme
    {
        get => _theme;
        set
        {
            ThrowIfDisposed();
            _theme = value ?? throw new ArgumentNullException(nameof(value));
            ApplyHeaderStyle();
            ApplyAllRowStyles();
            _panel.SetBackgroundColorRgba(_theme.BackgroundRgba);
            _panel.SetBorderColorRgba(_theme.BorderRgba);
        }
    }

    /// <inheritdoc/>
    public new bool Visible
    {
        get => _visible;
        set
        {
            ThrowIfDisposed();
            _visible = value;
            base.Visible = value;
            if (!value)
            {
                CloseDropDown();
            }
        }
    }

    /// <inheritdoc/>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            ThrowIfDisposed();
            _enabled = value;
            RootNode.IsEnabled = value;
            if (!value)
            {
                CloseDropDown();
            }

            ApplyHeaderStyle();
            ApplyAllRowStyles();
        }
    }

    /// <inheritdoc/>
    public event Action<int>? SelectionChanged;

    /// <inheritdoc/>
    public event Action<bool>? DropDownChanged;

    private int VisibleRowCount => Math.Max(1, (int)MathF.Floor(_dropDownHeight / _height));

    /// <inheritdoc/>
    public int AddItem(string text, bool enabled = true, uint tag = 0)
    {
        ThrowIfDisposed();
        string caption = text ?? string.Empty;
        int index = _items.Count;
        var rowRoot = (UiControlNode)Ui.CreateFrame(_panel, $"{RootNode.Id}_item_{index}");
        rowRoot.SetSize(_width, _height);
        var background = (UiButtonNode)Ui.CreateButton(rowRoot, string.Empty, $"{RootNode.Id}_itembg_{index}");
        background.SetSize(_width, _height);
        PlaceRelative(background, rowRoot, 0f, 0f);
        var label = (UiLabelNode)Ui.CreateLabel(rowRoot, caption, $"{RootNode.Id}_itemlabel_{index}");
        label.SetSize(MathF.Max(1f, _width - (2f * _theme.PaddingX)), _height);
        PlaceRelative(label, rowRoot, _theme.PaddingX, 0f);
        rowRoot.Visible = false;
        UiControlInteractions? interactions = Ui.CreateInteractions(rowRoot, consumePointerEvents: true, priority: 100);
        var entry = new ItemEntry
        {
            Text = caption,
            Enabled = enabled,
            Tag = tag,
            RowRoot = rowRoot,
            Background = background,
            Caption = label,
            Interactions = interactions,
        };
        interactions.MouseEnter += _ =>
        {
            entry.Hovered = true;
            ApplyRowStyle(entry, index);
        };
        interactions.MouseLeave += _ =>
        {
            entry.Hovered = false;
            entry.Pressed = false;
            ApplyRowStyle(entry, index);
        };
        interactions.PointerDown += _ =>
        {
            entry.Pressed = true;
            ApplyRowStyle(entry, index);
        };
        interactions.PointerUp += _ =>
        {
            entry.Pressed = false;
            ApplyRowStyle(entry, index);
        };
        interactions.Clicked += _ =>
        {
            if (!entry.Enabled)
            {
                return;
            }

            SelectedIndex = index;
            CloseDropDown();
        };
        interactions.Wheel += e =>
        {
            ScrollBy(e.WheelDelta > 0 ? -1 : e.WheelDelta < 0 ? 1 : 0);
            e.Handled = true;
        };
        _items.Add(entry);
        LayoutRows();
        if (_items.Count == 1 && _selectedIndex < 0)
        {
            // no automatic selection; placeholder stays visible until chosen
        }

        return index;
    }

    /// <inheritdoc/>
    public void ClearItems()
    {
        ThrowIfDisposed();
        CloseDropDown();
        foreach (ItemEntry item in _items)
        {
            item.Interactions?.Dispose();
            if (!item.RowRoot.IsDestroyed)
            {
                item.RowRoot.Destroy();
            }
        }

        _items.Clear();
        _scrollOffset = 0;
        bool changed = _selectedIndex != -1;
        _selectedIndex = -1;
        UpdateHeaderText();
        if (changed)
        {
            SelectionChanged?.Invoke(-1);
        }
    }

    /// <inheritdoc/>
    public void OpenDropDown()
    {
        ThrowIfDisposed();
        if (!_enabled || _isOpen || _items.Count == 0)
        {
            return;
        }

        _isOpen = true;
        EnsureSelectedVisible();
        _panel.Visible = true;
        LayoutOpenState();
        DropDownChanged?.Invoke(true);
    }

    /// <inheritdoc/>
    public bool CloseDropDown()
    {
        if (IsDisposed || !_isOpen)
        {
            return false;
        }

        _isOpen = false;
        _panel.Visible = false;
        RootNode.SetSize(_width, _height);
        DropDownChanged?.Invoke(false);
        return true;
    }

    private void OnPointerDownAnywhere(IUiControl? hit)
    {
        if (!_isOpen)
        {
            return;
        }

        if (hit is null || !IsOwnControl(hit))
        {
            CloseDropDown();
        }
    }

    private bool IsOwnControl(IUiControl control)
    {
        if (ReferenceEquals(control, RootNode) || ReferenceEquals(control, _headerRoot) ||
            ReferenceEquals(control, _headerBackground) || ReferenceEquals(control, _panel))
        {
            return true;
        }

        foreach (ItemEntry item in _items)
        {
            if (ReferenceEquals(control, item.RowRoot) || ReferenceEquals(control, item.Background))
            {
                return true;
            }
        }

        return false;
    }

    private void ScrollBy(int delta)
    {
        if (!_isOpen || delta == 0)
        {
            return;
        }

        int max = Math.Max(0, _items.Count - VisibleRowCount);
        int next = Math.Clamp(_scrollOffset + delta, 0, max);
        if (next == _scrollOffset)
        {
            return;
        }

        _scrollOffset = next;
        LayoutRows();
        LayoutOpenState();
    }

    private void EnsureSelectedVisible()
    {
        if (_selectedIndex < 0)
        {
            return;
        }

        int visible = VisibleRowCount;
        if (_selectedIndex < _scrollOffset)
        {
            _scrollOffset = _selectedIndex;
        }
        else if (_selectedIndex >= _scrollOffset + visible)
        {
            _scrollOffset = Math.Max(0, _selectedIndex - visible + 1);
        }

        _scrollOffset = Math.Clamp(_scrollOffset, 0, Math.Max(0, _items.Count - visible));
    }

    private void UpdateHeaderText()
    {
        string text = SelectedText ?? _placeholder;
        _headerLabel.Text = text;
        _headerLabel.SetForegroundColorRgba(SelectedText is null ? _theme.MutedTextRgba : _theme.TextRgba);
    }

    private void LayoutOpenState()
    {
        int visible = Math.Min(VisibleRowCount, _items.Count);
        float panelHeight = MathF.Max(1f, visible * _height);
        _panel.SetSize(_width, panelHeight);
        PlaceRelative(_panel, RootNode, 0f, _height);
        RootNode.SetSize(_width, _height + panelHeight + 2f);
        LayoutRows();
    }

    private void LayoutRows()
    {
        int visibleCount = VisibleRowCount;
        _scrollOffset = Math.Clamp(_scrollOffset, 0, Math.Max(0, _items.Count - visibleCount));
        int shown = 0;
        for (int i = 0; i < _items.Count; i++)
        {
            ItemEntry item = _items[i];
            bool inWindow = _isOpen && i >= _scrollOffset && i < _scrollOffset + visibleCount;
            item.RowRoot.Visible = inWindow;
            if (!inWindow)
            {
                continue;
            }

            float y = shown * _height;
            item.RowRoot.SetSize(_width, _height);
            PlaceRelative(item.RowRoot, _panel, 0f, y);
            item.Background.SetSize(_width, _height);
            PlaceRelative(item.Background, item.RowRoot, 0f, 0f);
            item.Caption.SetSize(MathF.Max(1f, _width - (2f * _theme.PaddingX)), _height);
            PlaceRelative(item.Caption, item.RowRoot, _theme.PaddingX, 0f);
            shown++;
            ApplyRowStyle(item, i);
        }

        if (_isOpen)
        {
            int visible = Math.Min(visibleCount, _items.Count);
            _panel.SetSize(_width, MathF.Max(1f, visible * _height));
            RootNode.SetSize(_width, _height + MathF.Max(1f, visible * _height) + 2f);
        }
    }

    private void ApplyHeaderStyle()
    {
        _headerBackground.SetBackgroundColorRgba(
            UiThemeHelper.ResolveBackground(_theme, false, _headerHovered, _headerPressed, _enabled));
        _headerBackground.SetBorderColorRgba(_theme.BorderRgba);
        UiThemeHelper.ApplyThemeImages(_headerBackground, _theme);
        UiThemeHelper.ApplyLabelFont(_headerLabel, _theme);
        UiThemeHelper.ApplyLabelFont(_arrowLabel, _theme);
        _arrowLabel.SetTextAlign(UiTextAlign.MiddleCentre);
        _headerLabel.SetForegroundColorRgba(
            !_enabled ? _theme.MutedTextRgba : SelectedText is null ? _theme.MutedTextRgba : _theme.TextRgba);
        _arrowLabel.SetForegroundColorRgba(_enabled ? _theme.TextRgba : _theme.MutedTextRgba);
        _panel.SetBackgroundColorRgba(_theme.BackgroundRgba);
        _panel.SetBorderColorRgba(_theme.BorderRgba);
    }

    private void ApplyAllRowStyles()
    {
        for (int i = 0; i < _items.Count; i++)
        {
            ApplyRowStyle(_items[i], i);
        }
    }

    private void ApplyRowStyle(ItemEntry item, int index)
    {
        bool selected = index == _selectedIndex;
        bool enabled = item.Enabled && _enabled;
        item.Background.SetBackgroundColorRgba(
            UiThemeHelper.ResolveBackground(_theme, selected, item.Hovered, item.Pressed, enabled));
        item.Background.SetBorderColorRgba(_theme.BorderRgba);
        UiThemeHelper.ApplyThemeImages(item.Background, _theme);
        UiThemeHelper.ApplyLabelFont(item.Caption, _theme);
        item.Caption.SetForegroundColorRgba(enabled ? _theme.TextRgba : _theme.MutedTextRgba);
    }

    protected override void DisposeCore()
    {
        _downObserver?.Dispose();
        _headerInteractions.Dispose();
        foreach (ItemEntry item in _items)
        {
            item.Interactions?.Dispose();
        }

        _items.Clear();
    }
}

/// <summary>Custom-styled check box widget.</summary>
internal sealed class UiStyledCheckBoxWidget : UiWidgetBase, IUiStyledCheckBox
{
    private readonly UiButtonNode _box;
    private readonly UiLabelNode _checkGlyph;
    private readonly UiLabelNode _caption;
    private readonly UiControlInteractions _interactions;
    private readonly string _checkedGlyph;
    private readonly string _uncheckedGlyph;
    private UiControlTheme _theme;
    private float _width;
    private float _height;
    private bool _isChecked;
    private bool _enabled = true;
    private bool _visible = true;
    private bool _hovered;
    private bool _pressed;

    internal UiStyledCheckBoxWidget(UiService ui, UiWidgetRootNode root, UiStyledCheckBoxOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        _width = UiThemeHelper.Positive(options.Width, nameof(options.Width));
        _height = UiThemeHelper.Positive(options.Height, nameof(options.Height));
        _theme = options.Theme ?? throw new ArgumentNullException(nameof(options), "Check box theme cannot be null.");
        _isChecked = options.IsChecked;
        _checkedGlyph = options.CheckedGlyph ?? "x";
        _uncheckedGlyph = options.UncheckedGlyph ?? string.Empty;
        root.SetSize(_width, _height);
        root.SetBackgroundColorRgba(0x00000000u);

        _box = (UiButtonNode)Ui.CreateButton(root, string.Empty, $"{root.Id}_box");
        _box.SetSize(_height, _height);
        PlaceRelative(_box, root, 0f, 0f);
        _checkGlyph = (UiLabelNode)Ui.CreateLabel(root, string.Empty, $"{root.Id}_glyph");
        _checkGlyph.SetSize(_height, _height);
        PlaceRelative(_checkGlyph, root, 0f, 0f);
        _checkGlyph.SetTextAlign(UiTextAlign.MiddleCentre);
        _caption = (UiLabelNode)Ui.CreateLabel(root, options.Text ?? string.Empty, $"{root.Id}_caption");
        _caption.SetSize(MathF.Max(1f, _width - _height - 6f), _height);
        PlaceRelative(_caption, root, _height + 6f, 0f);
        _interactions = Ui.CreateInteractions(root, consumePointerEvents: true, priority: 15);
        _interactions.MouseEnter += _ =>
        {
            _hovered = true;
            ApplyStyle();
        };
        _interactions.MouseLeave += _ =>
        {
            _hovered = false;
            _pressed = false;
            ApplyStyle();
        };
        _interactions.PointerDown += _ =>
        {
            _pressed = true;
            ApplyStyle();
        };
        _interactions.PointerUp += _ =>
        {
            _pressed = false;
            ApplyStyle();
        };
        _interactions.Clicked += _ =>
        {
            if (_enabled)
            {
                IsChecked = !IsChecked;
            }
        };
        ApplyStyle();
    }

    /// <inheritdoc/>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            ThrowIfDisposed();
            if (_isChecked == value)
            {
                return;
            }

            _isChecked = value;
            ApplyStyle();
            CheckedChanged?.Invoke(value);
        }
    }

    /// <inheritdoc/>
    public string Text
    {
        get => _caption.Text;
        set
        {
            ThrowIfDisposed();
            _caption.Text = value ?? string.Empty;
        }
    }

    /// <inheritdoc/>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            ThrowIfDisposed();
            _enabled = value;
            RootNode.IsEnabled = value;
            ApplyStyle();
        }
    }

    /// <inheritdoc/>
    public new bool Visible
    {
        get => _visible;
        set
        {
            ThrowIfDisposed();
            _visible = value;
            base.Visible = value;
        }
    }

    /// <inheritdoc/>
    public UiControlTheme Theme
    {
        get => _theme;
        set
        {
            ThrowIfDisposed();
            _theme = value ?? throw new ArgumentNullException(nameof(value));
            ApplyStyle();
        }
    }

    /// <inheritdoc/>
    public event Action<bool>? CheckedChanged;

    /// <inheritdoc/>
    public void SetSize(float width, float height)
    {
        ThrowIfDisposed();
        _width = UiThemeHelper.Positive(width, nameof(width));
        _height = UiThemeHelper.Positive(height, nameof(height));
        RootNode.SetSize(_width, _height);
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        _box.SetSize(_height, _height);
        PlaceRelative(_box, RootNode, 0f, 0f);
        _checkGlyph.SetSize(_height, _height);
        PlaceRelative(_checkGlyph, RootNode, 0f, 0f);
        _caption.SetSize(MathF.Max(1f, _width - _height - 6f), _height);
        PlaceRelative(_caption, RootNode, _height + 6f, 0f);
    }

    private void ApplyStyle()
    {
        ApplyLayout();
        _box.SetBackgroundColorRgba(
            UiThemeHelper.ResolveBackground(_theme, _isChecked, _hovered, _pressed, _enabled));
        _box.SetBorderColorRgba(_theme.BorderRgba);
        UiThemeHelper.ApplyThemeImages(_box, _theme);
        _checkGlyph.Text = string.IsNullOrEmpty(_checkedGlyph) && string.IsNullOrEmpty(_uncheckedGlyph)
            ? string.Empty
            : _isChecked ? _checkedGlyph : _uncheckedGlyph;
        UiThemeHelper.ApplyLabelFont(_checkGlyph, _theme);
        _checkGlyph.SetTextAlign(UiTextAlign.MiddleCentre);
        _checkGlyph.SetForegroundColorRgba(_enabled ? _theme.TextRgba : _theme.MutedTextRgba);
        UiThemeHelper.ApplyLabelFont(_caption, _theme);
        _caption.SetForegroundColorRgba(_enabled ? _theme.TextRgba : _theme.MutedTextRgba);
    }

    protected override void DisposeCore()
    {
        _interactions.Dispose();
    }
}
