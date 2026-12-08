using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>One row the host writes into the HUD menu.</summary>
/// <param name="ControlId">Native control id of the row button.</param>
/// <param name="Label">Row caption.</param>
/// <param name="Sprite">Normal icon sprite.</param>
/// <param name="HoverSprite">Hovered icon sprite.</param>
/// <param name="PressedSprite">Pressed icon sprite.</param>
public readonly record struct HudMenuRow(string ControlId, string Label, string Sprite, string HoverSprite, string PressedSprite);

/// <summary>
/// Pure, idempotent <c>HUD.ui</c> text patcher that appends mod rows to the HUD menu <c>StackLayout</c> (<c>id = menu</c>).
/// The menu is <c>auto_size = true</c>, so rows written into the markup grow it natively.
/// </summary>
public static class HudMenuPatcher
{
    /// <summary>HUD layout virtual path in PoE 3.29.</summary>
    public const string HudVirtualPath = "Metadata/UI/InGameState/HUD/HUD.ui";

    /// <summary>Control id of the HUD menu <c>StackLayout</c>.</summary>
    public const string MenuId = "menu";

    /// <summary>Prefix of every host-written row id.</summary>
    public const string RowIdPrefix = "lece_menu_";

    /// <summary>Prefix of the caption label id inside a row; it never starts a row id, so a label id cannot equal one.</summary>
    public const string LabelIdPrefix = "lece_menucap_";

    /// <summary>Control id of the menu's parent in <c>HUD.ui</c>.</summary>
    public const string MenuParentId = "HUDLeft";

    private static readonly Regex BlockBeginPattern = new(
        @"^[ \t]*begin\s+\w+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BlockEndPattern = new(
        @"^([ \t]*)end\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ControlIdPattern = new(
        @"\bid\s*=\s*([A-Za-z0-9_]+)\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MenuButtonTemplatePattern = new(
        @"\bid\s*=\s*MenuButton\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Appends <paramref name="rows"/> to the end of the HUD menu block. Rows whose id is already present are skipped;
    /// the text is returned unchanged when there is nothing to add or no menu block is found.
    /// </summary>
    // shortcut: the scan does not skip // or /* */ comments (stock HUD.ui has none); strip them first if a patch adds some.
    public static string PatchHudUi(string uiText, IReadOnlyList<HudMenuRow> rows)
    {
        ArgumentNullException.ThrowIfNull(uiText);
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return uiText;
        }

        string eol = uiText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = uiText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var presentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ControlIdPattern.Matches(uiText))
        {
            presentIds.Add(m.Groups[1].Value);
        }

        // Each open block remembers its own id (the first id line seen directly inside it).
        var blockIds = new Stack<string?>();
        int menuEndLine = -1;
        string menuEndIndent = "\t\t";
        for (int i = 0; i < lines.Length && menuEndLine < 0; i++)
        {
            string line = lines[i];
            if (BlockBeginPattern.IsMatch(line))
            {
                blockIds.Push(null);
            }
            else if (BlockEndPattern.Match(line) is { Success: true } endMatch)
            {
                if (blockIds.Count > 0 && string.Equals(blockIds.Pop(), MenuId, StringComparison.OrdinalIgnoreCase))
                {
                    menuEndLine = i;
                    menuEndIndent = endMatch.Groups[1].Value;
                }
            }
            else if (blockIds.Count > 0 && blockIds.Peek() is null && ControlIdPattern.Match(line) is { Success: true } idMatch)
            {
                blockIds.Pop();
                blockIds.Push(idMatch.Groups[1].Value);
            }
        }

        if (menuEndLine < 0)
        {
            return uiText;
        }

        bool usesTemplate = MenuButtonTemplatePattern.IsMatch(uiText);
        string unit = menuEndIndent.Contains(' ', StringComparison.Ordinal) && !menuEndIndent.Contains('\t', StringComparison.Ordinal) ? "    " : "\t";
        string rowIndent = menuEndIndent + unit;
        var sb = new StringBuilder();
        foreach (HudMenuRow row in rows)
        {
            if (!presentIds.Add(row.ControlId))
            {
                continue;
            }

            AppendRow(sb, row, rowIndent, unit, usesTemplate, eol);
        }

        if (sb.Length == 0)
        {
            return uiText;
        }

        var output = new StringBuilder(uiText.Length + sb.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (i == menuEndLine)
            {
                output.Append(sb);
            }

            output.Append(lines[i]);
            if (i < lines.Length - 1)
            {
                output.Append(eol);
            }
        }

        return output.ToString();
    }

    private static void AppendRow(StringBuilder sb, HudMenuRow row, string indent, string unit, bool usesTemplate, string eol)
    {
        string inner = indent + unit;
        string labelInner = inner + unit;
        sb.Append(indent).Append(usesTemplate ? "begin IconLabelButton based on MenuButton" : "begin IconLabelButton").Append(eol);
        sb.Append(inner).Append("id = ").Append(row.ControlId).Append(';').Append(eol);
        if (!usesTemplate)
        {
            sb.Append(inner).Append("size = 47, 45;").Append(eol);
            sb.Append(inner).Append("margin = 0, 0, 0, 7;").Append(eol);
        }

        sb.Append(inner).Append("normal_image = \"").Append(SanitizeUiQuotedText(row.Sprite)).Append("\";").Append(eol);
        sb.Append(inner).Append("pressed_image = \"").Append(SanitizeUiQuotedText(row.PressedSprite)).Append("\";").Append(eol);
        sb.Append(inner).Append("hover_image = \"").Append(SanitizeUiQuotedText(row.HoverSprite)).Append("\";").Append(eol);
        sb.Append(inner).Append("begin Label").Append(eol);
        sb.Append(labelInner).Append("id = ").Append(BuildLabelId(row.ControlId)).Append(';').Append(eol);
        sb.Append(labelInner).Append("text = \"").Append(SanitizeUiQuotedText(row.Label)).Append("\";").Append(eol);
        sb.Append(labelInner).Append("auto_size = true, false;").Append(eol);
        sb.Append(labelInner).Append("auto_span = false, true;").Append(eol);
        sb.Append(labelInner).Append("text_align = MiddleLeft;").Append(eol);
        sb.Append(labelInner).Append("font = Fonts.Normal;").Append(eol);
        sb.Append(labelInner).Append("foreground_colour = Colours.White;").Append(eol);
        sb.Append(labelInner).Append("float = inside left, 55;").Append(eol);
        sb.Append(inner).Append("end").Append(eol);
        sb.Append(indent).Append("end").Append(eol);
    }

    // The .ui parser has no escape for a quote inside a quoted value.
    internal static string SanitizeUiQuotedText(string text) =>
        (text ?? string.Empty).Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>
    /// Builds a row control id <c>lece_menu_&lt;owner&gt;__&lt;entry&gt;</c> (lower case letters, digits and <c>_</c>).
    /// Distinct (owner, entry) pairs (after trimming) always get distinct ids, even compared case-insensitively.
    /// </summary>
    public static string BuildRowId(string ownerId, string entryId) =>
        RowIdPrefix + EncodeIdPart(ownerId) + "__" + EncodeIdPart(entryId);

    /// <summary>Caption label id of the row <paramref name="rowId"/>.</summary>
    public static string BuildLabelId(string rowId) =>
        LabelIdPrefix + (rowId.StartsWith(RowIdPrefix, StringComparison.Ordinal) ? rowId[RowIdPrefix.Length..] : rowId);

    // Injective: a-z and 0-9 as is, A-Z as "_c" + lower case, '_' as "_0", anything else as "_x" + 4 hex digits.
    // A '_' is followed by 'c', '0', 'x' or (between the two parts) '_', so an id decodes to exactly one pair.
    private static string EncodeIdPart(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value.Trim())
        {
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            {
                sb.Append(c);
            }
            else if (char.IsAsciiLetterUpper(c))
            {
                sb.Append("_c").Append(char.ToLowerInvariant(c));
            }
            else if (c == '_')
            {
                sb.Append("_0");
            }
            else
            {
                sb.Append("_x").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Owns HUD menu rows for <see cref="ScreensService"/>: keeps the <c>HUD.ui</c> text patch in step with the
/// registered entries, routes clicks on rows to their callbacks, and updates captions on the live menu.
/// </summary>
internal sealed class HudMenuEntryRegistry : IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly FileOverlayService _files;
    private readonly Action<string, string, string>? _log;
    private readonly Lock _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly Queue<Entry> _pendingClicks = new();
    private IDisposable? _patch;
    private IDisposable? _mouseSub;
    private bool _liveDirty;
    private int _entryCount;
    private long _nextSequence;
    private bool _disposed;

    public HudMenuEntryRegistry(INativeBridge bridge, FileOverlayService files, Action<string, string, string>? log)
    {
        _bridge = bridge;
        _files = files;
        _log = log;
    }

    /// <summary>Longest entry id; escaping can make the control id several times longer.</summary>
    public const int MaxEntryIdLength = 64;

    /// <summary>Stock icon (plus Normal/Hover/Down) used when an entry's sprite is not one the game loaded.</summary>
    public const string FallbackSprite = "Art/2DArt/UIImages/InGame/HUDOptionsPanel";

    /// <summary>Subscribes the row click handler. Runs ahead of mod mouse handlers so a row click never reaches the game.</summary>
    public void AttachInput(InputService input) =>
        _mouseSub ??= input.OnMouse(HandleMouse, priority: int.MinValue, allowWhenTextInputFocused: true);

    public IHudMenuEntry Register(string ownerId, string id, string label, string sprite, Action onClick, string? hoverSprite, string? pressedSprite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(id.Trim().Length, MaxEntryIdLength, nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(sprite);
        ArgumentNullException.ThrowIfNull(onClick);

        // A row whose picture the game does not know collapses and the rows below it overlap.
        string hover = string.IsNullOrWhiteSpace(hoverSprite) ? sprite : hoverSprite;
        string pressed = string.IsNullOrWhiteSpace(pressedSprite) ? sprite : pressedSprite;
        HashSet<string> late = _files.LateRegisteredSprites([sprite, hover, pressed]);
        string? fallbackWarning = null;
        if (late.Contains(sprite.Trim()))
        {
            fallbackWarning = $"HUD menu entry '{id.Trim()}' of '{ownerId}': sprite '{sprite}' was added with RegisterSprite after the game read its sprite list at startup, so the game cannot show it; using the Options icon. Declare the sprite in mod.json nativeClient.spritePatches and install the mod with Waypoint.";
            sprite = FallbackSprite + "Normal";
            hover = FallbackSprite + "Hover";
            pressed = FallbackSprite + "Down";
        }
        else
        {
            hover = late.Contains(hover.Trim()) ? sprite : hover;
            pressed = late.Contains(pressed.Trim()) ? sprite : pressed;
        }

        var entry = new Entry(
            this,
            id.Trim(),
            HudMenuPatcher.BuildRowId(ownerId, id),
            label ?? string.Empty,
            sprite,
            hover,
            pressed,
            onClick,
            Interlocked.Increment(ref _nextSequence));

        bool registerPatch;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Two rows with one id in the menu make Control::Load drop the menu's children. Row ids are injective in
            // (owner, id), so only the same id twice from one owner gets here.
            if (_entries.Any(e => string.Equals(e.ControlId, entry.ControlId, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"HUD menu entry '{entry.Id}' is already registered by '{ownerId}'.");
            }

            _entries.Add(entry);
            Volatile.Write(ref _entryCount, _entries.Count);
            _liveDirty = true;
            registerPatch = _patch is null;
        }

        if (fallbackWarning is not null)
        {
            _log?.Invoke("warn", "screens", fallbackWarning);
        }

        if (registerPatch)
        {
            IDisposable patch = _files.RegisterTextPatchForMod("host", HudMenuPatcher.HudVirtualPath, PatchHud, priority: 50);
            bool keep;
            lock (_gate)
            {
                keep = _patch is null && !_disposed;
                if (keep)
                {
                    _patch = patch;
                }
            }

            if (!keep)
            {
                patch.Dispose();
                InvalidateHud();
            }
        }
        else
        {
            InvalidateHud();
        }

        return entry;
    }

    /// <summary>Current rows in registration order (for the patcher and tests).</summary>
    public IReadOnlyList<HudMenuRow> SnapshotRows()
    {
        lock (_gate)
        {
            return [.. _entries.OrderBy(e => e.Sequence).Select(e => e.ToRow())];
        }
    }

    private string PatchHud(string uiText) => HudMenuPatcher.PatchHudUi(uiText, SnapshotRows());

    private void InvalidateHud() => _bridge.InvalidateCachedAsset(HudMenuPatcher.HudVirtualPath);

    private void OnEntryChanged(Entry entry, bool removed)
    {
        lock (_gate)
        {
            if (_disposed || (removed && !_entries.Remove(entry)))
            {
                return;
            }

            Volatile.Write(ref _entryCount, _entries.Count);
            _liveDirty = true;
        }

        InvalidateHud();
    }

    private void HandleMouse(MouseEventArgs args)
    {
        if (args.Kind != InputEventKind.Down || args.Button != MouseButton.Left || Volatile.Read(ref _entryCount) == 0)
        {
            return;
        }

        nint control = _bridge.GetHoveredControlHandle();
        // The hovered control is the row button or its caption label (another id prefix; its row is the parent).
        for (int depth = 0; depth < 3 && control != nint.Zero; depth++, control = _bridge.GetNativeUiParent(control))
        {
            string? controlId = _bridge.GetNativeUiId(control);
            if (controlId is null || !controlId.StartsWith(HudMenuPatcher.RowIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lock (_gate)
            {
                Entry? entry = _entries.FirstOrDefault(e => string.Equals(e.ControlId, controlId, StringComparison.OrdinalIgnoreCase));
                if (entry is not null)
                {
                    args.Handled = true;
                    _pendingClicks.Enqueue(entry);
                }
            }

            return;
        }
    }

    /// <summary>Runs queued row clicks and pushes caption/removal changes to the live menu. Game thread.</summary>
    public void Tick()
    {
        List<Entry>? clicks = null;
        bool dirty;
        Entry[] entries;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_pendingClicks.Count > 0)
            {
                // A row disposed (or its mod unloaded) after the click was queued does not run.
                clicks = [.. _pendingClicks.Where(_entries.Contains)];
                _pendingClicks.Clear();
            }

            dirty = _liveDirty;
            _liveDirty = false;
            entries = dirty ? [.. _entries] : [];
        }

        if (dirty)
        {
            SyncLiveMenu(entries);
        }

        if (clicks is not { Count: > 0 })
        {
            return;
        }

        // Looked up now, not at click time: the HUD may have been rebuilt in between.
        nint menu = FindMenu(_bridge.GetPanelControlHandle(GamePanel.Hud));
        if (menu != nint.Zero)
        {
            _bridge.SetNativeUiVisible(menu, false);
        }

        foreach (Entry entry in clicks)
        {
            try
            {
                entry.OnClick();
            }
            catch (Exception ex)
            {
                _log?.Invoke("warn", "screens", $"HUD menu entry '{entry.Id}' click handler failed: {ex.Message}");
            }
        }
    }

    // Rows already in the live menu: show registered ones with their current caption, hide removed ones.
    // Rows registered after the HUD was built are not in it yet; they come with the next HUD build.
    private void SyncLiveMenu(Entry[] entries)
    {
        nint menu = FindMenu(_bridge.GetPanelControlHandle(GamePanel.Hud));
        if (menu == nint.Zero)
        {
            return;
        }

        bool hasRows = false;
        foreach (nint row in _bridge.GetNativeUiChildren(menu))
        {
            string? rowId = _bridge.GetNativeUiId(row);
            if (rowId is null || !rowId.StartsWith(HudMenuPatcher.RowIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Entry? entry = entries.FirstOrDefault(e => string.Equals(e.ControlId, rowId, StringComparison.OrdinalIgnoreCase));
            _bridge.SetNativeUiVisible(row, entry is not null);
            hasRows = true;

            if (entry is not null)
            {
                foreach (nint child in _bridge.GetNativeUiChildren(row))
                {
                    if (string.Equals(_bridge.GetNativeUiId(child), HudMenuPatcher.BuildLabelId(entry.ControlId), StringComparison.OrdinalIgnoreCase))
                    {
                        _bridge.SetNativeUiText(child, entry.Label, isButton: false);
                    }
                }
            }
        }

        if (hasRows)
        {
            _bridge.UpdateNativeUiLayout(menu);
        }
    }

    // HUD.ui puts the menu at HUD > HUDLeft > menu under the in-game UI root. Breadth-first and only a few levels deep
    // (a full Find over the HUD tree is far too slow per call); only a "menu" whose parent is HUDLeft counts.
    private nint FindMenu(nint hud)
    {
        if (hud == nint.Zero)
        {
            return nint.Zero;
        }

        var level = new List<(nint Control, string? Id)> { (hud, null) };
        for (int depth = 0; depth < 5 && level.Count > 0; depth++)
        {
            var next = new List<(nint Control, string? Id)>();
            foreach ((nint parent, string? parentId) in level)
            {
                foreach (nint child in _bridge.GetNativeUiChildren(parent))
                {
                    string? id = _bridge.GetNativeUiId(child);
                    if (string.Equals(id, HudMenuPatcher.MenuId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(parentId, HudMenuPatcher.MenuParentId, StringComparison.OrdinalIgnoreCase))
                    {
                        return child;
                    }

                    next.Add((child, id));
                }
            }

            level = next;
        }

        return nint.Zero;
    }

    public void Dispose()
    {
        IDisposable? patch;
        IDisposable? mouse;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _entries.Clear();
            Volatile.Write(ref _entryCount, 0);
            _pendingClicks.Clear();
            patch = _patch;
            mouse = _mouseSub;
            _patch = null;
            _mouseSub = null;
        }

        mouse?.Dispose();
        patch?.Dispose();
    }

    private sealed class Entry(
        HudMenuEntryRegistry owner,
        string id,
        string controlId,
        string label,
        string sprite,
        string hoverSprite,
        string pressedSprite,
        Action onClick,
        long sequence) : IHudMenuEntry
    {
        private string _label = label;
        private int _disposed;

        public string Id { get; } = id;
        public string ControlId { get; } = controlId;
        public long Sequence { get; } = sequence;
        public Action OnClick { get; } = onClick;

        public string Label
        {
            get => Volatile.Read(ref _label);
            set
            {
                Volatile.Write(ref _label, value ?? string.Empty);
                if (Volatile.Read(ref _disposed) == 0)
                {
                    owner.OnEntryChanged(this, removed: false);
                }
            }
        }

        public HudMenuRow ToRow() => new(ControlId, Label, sprite, hoverSprite, pressedSprite);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.OnEntryChanged(this, removed: true);
            }
        }
    }
}
