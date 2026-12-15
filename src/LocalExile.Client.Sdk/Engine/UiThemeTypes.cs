namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Reusable dark-theme colours, state images, font, and spacing for custom styled controls created by the host
/// (<see cref="IUiTabStrip"/>, <see cref="IUiSelect"/>, <see cref="IUiStyledCheckBox"/>).
/// </summary>
public sealed record UiControlTheme
{
    /// <summary>Normal background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint BackgroundRgba { get; init; } = 0x141A24F2u;

    /// <summary>Hover background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint HoverBackgroundRgba { get; init; } = 0x232D3BFFu;

    /// <summary>Pressed background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint PressedBackgroundRgba { get; init; } = 0x0D1118FFu;

    /// <summary>Selected/active background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint ActiveBackgroundRgba { get; init; } = 0x3A3222FFu;

    /// <summary>Border colour in <c>0xRRGGBBAA</c>; zero alpha disables the border.</summary>
    public uint BorderRgba { get; init; } = 0x8A7A5AFFu;

    /// <summary>Primary text colour in <c>0xRRGGBBAA</c>.</summary>
    public uint TextRgba { get; init; } = 0xE8D9B0FFu;

    /// <summary>Secondary/disabled text colour in <c>0xRRGGBBAA</c>.</summary>
    public uint MutedTextRgba { get; init; } = 0x9A9080FFu;

    /// <summary>Optional normal-state image path (same path rules as <c>.ui</c> button state images).</summary>
    public string? NormalImage { get; init; }

    /// <summary>Optional hover-state image path.</summary>
    public string? HoverImage { get; init; }

    /// <summary>Optional pressed-state image path.</summary>
    public string? PressedImage { get; init; }

    /// <summary>Font identifier accepted by <see cref="IUiControl.SetFont"/>.</summary>
    public string FontId { get; init; } = "Fonts.Normal";

    /// <summary>Font point size in virtual units, or <c>0</c> for the face default.</summary>
    public float FontSize { get; init; } = 16f;

    /// <summary>Horizontal inner padding in virtual UI units.</summary>
    public float PaddingX { get; init; } = 8f;

    /// <summary>Vertical inner padding in virtual UI units.</summary>
    public float PaddingY { get; init; } = 3f;

    /// <summary>Gap between repeated controls/rows in virtual UI units.</summary>
    public float Gap { get; init; } = 2f;
}

/// <summary>Options for <see cref="IUiService.CreateTabStrip"/>.</summary>
public sealed record UiTabStripOptions
{
    /// <summary>Overall strip width in virtual UI units (must be positive).</summary>
    public float Width { get; init; } = 360f;

    /// <summary>Overall strip height in virtual UI units (must be positive).</summary>
    public float Height { get; init; } = 220f;

    /// <summary>Height of the tab-header row in virtual UI units (must be positive).</summary>
    public float TabHeight { get; init; } = 30f;

    /// <summary>Minimum width of one tab button in virtual UI units; <c>0</c> shares the width evenly among tabs.</summary>
    public float TabWidth { get; init; }

    /// <summary>Visual theme for tab backgrounds, borders, images, and captions.</summary>
    public UiControlTheme Theme { get; init; } = new();
}

/// <summary>
/// Custom-styled tab strip built from <c>ImageButton</c> tab backgrounds and aligned native <c>Label</c> captions,
/// with a content <c>Frame</c> per tab. Unlike the stock <c>TabContainer</c>, every tab state uses the supplied theme.
/// </summary>
public interface IUiTabStrip : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the tab strip.</summary>
    IUiControl Root { get; }

    /// <summary>Number of tabs.</summary>
    int TabCount { get; }

    /// <summary>Zero-based active tab index, or <c>-1</c> when there are no tabs.</summary>
    int ActiveTabIndex { get; }

    /// <summary>Gets or sets the visual theme used for newly created and existing tabs.</summary>
    UiControlTheme Theme { get; set; }

    /// <summary>Appends a tab with a caption and optional icon and returns its content container frame.</summary>
    /// <param name="title">Tab caption.</param>
    /// <param name="iconPath">Optional virtual icon texture path shown before the caption.</param>
    /// <param name="hidden">Whether the tab starts hidden/disabled.</param>
    /// <returns>Content container for the tab (positioned below the tab row).</returns>
    IUiControl AddTab(string title, string? iconPath = null, bool hidden = false);

    /// <summary>Selects a tab by zero-based index.</summary>
    /// <param name="index">Tab index in <c>[0, TabCount)</c>.</param>
    void SelectTab(int index);

    /// <summary>Removes all tabs and their content containers.</summary>
    void ClearTabs();

    /// <summary>Resizes the strip and lays out tabs and content pages.</summary>
    /// <param name="width">New width in virtual UI units (positive).</param>
    /// <param name="height">New height in virtual UI units (positive).</param>
    void SetSize(float width, float height);

    /// <summary>Raised on the game thread when the active tab changes.</summary>
    event Action<int>? ActiveTabChanged;
}

/// <summary>Options for <see cref="IUiService.CreateSelect"/> (custom-styled dropdown/combo box).</summary>
public sealed record UiSelectOptions
{
    /// <summary>Control width in virtual UI units (positive).</summary>
    public float Width { get; init; } = 200f;

    /// <summary>Header row height and minimum row height in virtual UI units (positive).</summary>
    public float Height { get; init; } = 28f;

    /// <summary>Maximum dropdown list height in virtual UI units (positive).</summary>
    public float DropDownHeight { get; init; } = 140f;

    /// <summary>Visual theme for the header and dropdown rows.</summary>
    public UiControlTheme Theme { get; init; } = new();

    /// <summary>Caption displayed when no item is selected.</summary>
    public string Placeholder { get; init; } = string.Empty;

    /// <summary>Glyph text shown at the right edge of the header.</summary>
    public string ArrowGlyph { get; init; } = "v";
}

/// <summary>
/// Custom-styled dropdown selection control using themeable <c>ImageButton</c> + <c>Label</c> rows. Supports item
/// enable/tag metadata, hover/selected colours, wheel scrolling, outside-click dismissal, and selection events.
/// </summary>
public interface IUiSelect : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the select and its dropdown panel.</summary>
    IUiControl Root { get; }

    /// <summary>Ordered item captions.</summary>
    IReadOnlyList<string> Items { get; }

    /// <summary>Number of items in the dropdown.</summary>
    int ItemCount { get; }

    /// <summary>Zero-based selected index, or <c>-1</c> when no item is selected.</summary>
    int SelectedIndex { get; set; }

    /// <summary>Selected item caption, or <c>null</c> when no item is selected.</summary>
    string? SelectedText { get; }

    /// <summary>Whether the dropdown list is currently open.</summary>
    bool IsOpen { get; }

    /// <summary>Maximum dropdown list height in virtual UI units.</summary>
    float DropDownHeight { get; set; }

    /// <summary>Gets or sets the visual theme and refreshes the header and rows.</summary>
    UiControlTheme Theme { get; set; }

    /// <summary>Gets or sets whether the select is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Gets or sets whether the select responds to clicks.</summary>
    bool Enabled { get; set; }

    /// <summary>Appends a selectable item and returns its zero-based index.</summary>
    /// <param name="text">Display caption.</param>
    /// <param name="enabled">Whether the item can be selected.</param>
    /// <param name="tag">Optional user-defined tag.</param>
    /// <returns>Zero-based index of the new item.</returns>
    int AddItem(string text, bool enabled = true, uint tag = 0);

    /// <summary>Removes all items and resets selection and open state.</summary>
    void ClearItems();

    /// <summary>Opens the dropdown list when items exist.</summary>
    void OpenDropDown();

    /// <summary>Closes the dropdown list if it is open.</summary>
    /// <returns><c>true</c> when it was open and is now closed.</returns>
    bool CloseDropDown();

    /// <summary>Raised on the game thread when the selected index changes.</summary>
    event Action<int>? SelectionChanged;

    /// <summary>Raised on the game thread when the dropdown opens or closes.</summary>
    event Action<bool>? DropDownChanged;
}

/// <summary>Options for <see cref="IUiService.CreateStyledCheckBox"/>.</summary>
public sealed record UiStyledCheckBoxOptions
{
    /// <summary>Caption text displayed next to the check box.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Overall clickable row width in virtual UI units (positive).</summary>
    public float Width { get; init; } = 220f;

    /// <summary>Row/box height in virtual UI units (positive).</summary>
    public float Height { get; init; } = 24f;

    /// <summary>Initial checked state.</summary>
    public bool IsChecked { get; init; }

    /// <summary>Glyph shown inside the box when checked.</summary>
    public string CheckedGlyph { get; init; } = "x";

    /// <summary>Glyph shown inside the box when unchecked (normally empty).</summary>
    public string UncheckedGlyph { get; init; } = string.Empty;

    /// <summary>Visual theme for the box, caption, and state images.</summary>
    public UiControlTheme Theme { get; init; } = new();
}

/// <summary>Custom-styled check box/toggle row with themeable box, check glyph, caption, hover and state images.</summary>
public interface IUiStyledCheckBox : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the check box row.</summary>
    IUiControl Root { get; }

    /// <summary>Gets or sets whether the box is checked; raises <see cref="CheckedChanged"/> when it changes.</summary>
    bool IsChecked { get; set; }

    /// <summary>Gets or sets the caption text.</summary>
    string Text { get; set; }

    /// <summary>Gets or sets whether the check box responds to clicks.</summary>
    bool Enabled { get; set; }

    /// <summary>Gets or sets whether the check box is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Gets or sets the visual theme and refreshes the control.</summary>
    UiControlTheme Theme { get; set; }

    /// <summary>Raised on the game thread when <see cref="IsChecked"/> changes.</summary>
    event Action<bool>? CheckedChanged;

    /// <summary>Resizes the clickable row.</summary>
    /// <param name="width">New width in virtual UI units (positive).</param>
    /// <param name="height">New height in virtual UI units (positive).</param>
    void SetSize(float width, float height);
}
