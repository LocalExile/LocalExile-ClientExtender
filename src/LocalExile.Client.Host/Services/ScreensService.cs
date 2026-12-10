using System.Globalization;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Pure geometry solver for <see cref="ScreenSlot.LeagueCardModes"/> checkbox injection inside
/// PoE 3.29's <c>500×905</c> <c>LeagueCard</c> layout budget (verified in RE report #9).
/// </summary>
public static class LeagueCardLayoutSolver
{
    /// <summary>Stock league card width in virtual UI units.</summary>
    public const float CardWidth = 500f;

    /// <summary>Stock league card height in virtual UI units.</summary>
    public const float CardHeight = 905f;

    /// <summary>Horizontal card padding (<c>0x1436ae774 = 74.0f</c>).</summary>
    public const float HorizontalPadding = 74f;

    /// <summary>Maximum equalized checkbox width (<c>500 - 74 = 426.0f</c>).</summary>
    public const float MaxCheckboxWidth = CardWidth - HorizontalPadding;

    /// <summary>Bottom Y limit inside the card leaving 20 units bottom margin (<c>905 - 20 = 885.0f</c>).</summary>
    public const float BottomLimitY = CardHeight - 20f;

    /// <summary>Default gap between description label and mode <c>StackLayout</c> (<c>0x1436ae688 = 48.0f</c>).</summary>
    public const float DefaultTopGap = 48f;

    /// <summary>Compacted gap between description label and mode <c>StackLayout</c> when vertical budget is tight.</summary>
    public const float CompactTopGap = 16f;

    /// <summary>Stock checkbox height (<c>"Button"."Size".y = 59.0f</c>).</summary>
    public const float StockCheckboxHeight = 59f;

    /// <summary>Minimum compacted checkbox height.</summary>
    public const float MinCheckboxHeight = 36f;

    /// <summary>Computed compaction and width-equalization result for a single <c>LeagueCard</c>.</summary>
    /// <param name="ModeStackY">Target Y coordinate for the mode <c>StackLayout</c>.</param>
    /// <param name="GapCompacted"><c>true</c> if the description-to-stack gap was tightened from 48 to 16.</param>
    /// <param name="CheckboxHeight">Equalized height applied to every checkbox in the mode stack.</param>
    /// <param name="EqualizedWidth">Equalized width applied to every checkbox in the mode stack (clamped to 426).</param>
    /// <param name="TotalCheckboxes">Total checkbox count (<c>stock + mod</c>).</param>
    public readonly record struct LeagueCardLayoutResult(
        float ModeStackY,
        bool GapCompacted,
        float CheckboxHeight,
        float EqualizedWidth,
        int TotalCheckboxes);

    /// <summary>
    /// Computes the equalized checkbox width, compacted checkbox height, and mode <c>StackLayout</c> Y offset
    /// for a <c>LeagueCard</c> containing stock plus injected mod checkboxes.
    /// </summary>
    public static LeagueCardLayoutResult Solve(
        float descBottomY,
        float currentModeStackY,
        int stockCount,
        int modCount,
        ReadOnlySpan<float> checkboxNaturalWidths)
    {
        int total = Math.Max(0, stockCount) + Math.Max(0, modCount);
        float maxW = 0f;
        foreach (float w in checkboxNaturalWidths)
        {
            if (w > maxW)
            {
                maxW = w;
            }
        }

        float eqWidth = Math.Min(MaxCheckboxWidth, maxW);
        if (total == 0)
        {
            return new LeagueCardLayoutResult(currentModeStackY, false, StockCheckboxHeight, eqWidth, 0);
        }

        float stackY = currentModeStackY;
        float availH = BottomLimitY - stackY;
        bool gapCompacted = false;

        if (total * StockCheckboxHeight > availH)
        {
            float compactY = descBottomY + CompactTopGap;
            if (compactY < stackY)
            {
                stackY = compactY;
                availH = BottomLimitY - stackY;
                gapCompacted = true;
            }
        }

        float cbH = availH > 0f
            ? Math.Min(StockCheckboxHeight, Math.Max(MinCheckboxHeight, MathF.Floor(availH / total)))
            : MinCheckboxHeight;

        return new LeagueCardLayoutResult(stackY, gapCompacted, cbH, eqWidth, total);
    }
}

/// <summary>
/// Deterministic conflict-free auto-flow layout solver for managed <see cref="ScreenSlot"/> toolbars.
/// </summary>
public static class SlotFlowLayoutEngine
{
    /// <summary>Input item descriptor for slot flow calculation.</summary>
    public readonly record struct SlotFlowItem(string Id, float Width, float Height, float Spacing);

    /// <summary>Slot flow bounds and direction parameters.</summary>
    public readonly record struct SlotLayoutSpec(
        float OriginX,
        float OriginY,
        float MaxSpan,
        float DefaultItemWidth,
        float DefaultItemHeight,
        bool IsVertical,
        bool RightToLeft = false);

    /// <summary>Returns the verified 3.29.3d virtual-coordinate layout spec for <paramref name="slot"/>.</summary>
    public static SlotLayoutSpec GetSpec(ScreenSlot slot, bool minimapVisible = false, bool rightSidePanelOpen = false) => slot switch
    {
        ScreenSlot.InventoryToolbar => new SlotLayoutSpec(OriginX: 24f, OriginY: 682f, MaxSpan: 920f, DefaultItemWidth: 112f, DefaultItemHeight: 34f, IsVertical: false),
        ScreenSlot.StashHeader => new SlotLayoutSpec(OriginX: 24f, OriginY: 10f, MaxSpan: 860f, DefaultItemWidth: 116f, DefaultItemHeight: 32f, IsVertical: false),
        ScreenSlot.StashFooter => new SlotLayoutSpec(OriginX: 24f, OriginY: 1300f, MaxSpan: 560f, DefaultItemWidth: 116f, DefaultItemHeight: 32f, IsVertical: false),
        ScreenSlot.MapTabBar => new SlotLayoutSpec(OriginX: 24f, OriginY: 890f, MaxSpan: 840f, DefaultItemWidth: 124f, DefaultItemHeight: 32f, IsVertical: false),
        ScreenSlot.BlightTabBar => new SlotLayoutSpec(OriginX: 24f, OriginY: 977f, MaxSpan: 840f, DefaultItemWidth: 130f, DefaultItemHeight: 32f, IsVertical: false),
        ScreenSlot.PassiveTreeHeader => new SlotLayoutSpec(OriginX: 340f, OriginY: 16f, MaxSpan: 960f, DefaultItemWidth: 130f, DefaultItemHeight: 34f, IsVertical: false),
        ScreenSlot.HudTopRight => new SlotLayoutSpec(
            OriginX: 2544f - (rightSidePanelOpen ? 986f : (minimapVisible ? 420f : 0f)),
            OriginY: 16f,
            MaxSpan: 900f,
            DefaultItemWidth: 320f,
            DefaultItemHeight: 56f,
            IsVertical: true,
            RightToLeft: true),
        ScreenSlot.CreateCharacterBar => new SlotLayoutSpec(OriginX: 24f, OriginY: 12f, MaxSpan: 720f, DefaultItemWidth: 150f, DefaultItemHeight: 36f, IsVertical: false),
        _ => new SlotLayoutSpec(OriginX: 0f, OriginY: 0f, MaxSpan: 426f, DefaultItemWidth: 220f, DefaultItemHeight: 48f, IsVertical: true),
    };

    /// <summary>Width of the HUD the <see cref="ScreenSlot.HudTopRight"/> spec is laid out on.</summary>
    public const float HudLayoutWidth = 2560f;

    /// <summary>
    /// Returns the <c>SetPosition</c> offset that puts a HUD control's top-left corner at <paramref name="rect"/>.
    /// The game positions a control by its offset from where its layout centres it, and the live HUD is as wide as
    /// the window's aspect (2844 at 16:9), so the rect keeps its distance from the right edge. It assumes the live HUD
    /// is 1600 high at every aspect, so the Y term is a plain difference.
    /// </summary>
    /// <param name="rect">Target rect on the <see cref="HudLayoutWidth"/>-wide HUD.</param>
    /// <param name="centred">The control's live rect at offset (0, 0).</param>
    public static (float X, float Y) HudOffset(UiRect rect, UiRect centred)
    {
        float liveWidth = 2f * (centred.X + (centred.Width / 2f));
        return (rect.X + (liveWidth - HudLayoutWidth) - centred.X, rect.Y - centred.Y);
    }

    /// <summary>Computes non-overlapping rectangles for all ordered items in a slot, wrapping cleanly whenever <see cref="SlotLayoutSpec.MaxSpan"/> is exceeded.</summary>
    public static UiRect[] ComputeRects(SlotLayoutSpec spec, ReadOnlySpan<SlotFlowItem> items)
    {
        if (items.Length == 0)
        {
            return [];
        }

        var results = new UiRect[items.Length];
        float cursor = 0f;
        float crossOffset = 0f;
        float lineCrossMax = 0f;
        float wrapGap = 6f;

        for (int i = 0; i < items.Length; i++)
        {
            float w = items[i].Width > 0f ? items[i].Width : spec.DefaultItemWidth;
            float h = items[i].Height > 0f ? items[i].Height : spec.DefaultItemHeight;
            float gap = Math.Max(0f, items[i].Spacing);

            if (spec.IsVertical)
            {
                if (spec.MaxSpan > 0f && cursor > 0f && cursor + h > spec.MaxSpan)
                {
                    crossOffset += lineCrossMax + wrapGap;
                    cursor = 0f;
                    lineCrossMax = 0f;
                }

                float x = spec.RightToLeft
                    ? Math.Max(0f, spec.OriginX - crossOffset - w)
                    : spec.OriginX + crossOffset;
                float y = spec.OriginY + cursor;
                results[i] = new UiRect(x, y, w, h);
                cursor += h + gap;
                lineCrossMax = Math.Max(lineCrossMax, w);
            }
            else
            {
                if (spec.MaxSpan > 0f && cursor > 0f && cursor + w > spec.MaxSpan)
                {
                    crossOffset += lineCrossMax + wrapGap;
                    cursor = 0f;
                    lineCrossMax = 0f;
                }

                float x = spec.RightToLeft ? Math.Max(0f, spec.OriginX - cursor - w) : spec.OriginX + cursor;
                float y = spec.OriginY + crossOffset;
                results[i] = new UiRect(x, y, w, h);
                cursor += w + gap;
                lineCrossMax = Math.Max(lineCrossMax, h);
            }
        }

        return results;
    }
}

/// <summary>
/// Tracks in-game and pre-game screen transitions, active stash tab metadata, managed conflict-free
/// auto-flow toolbar slots, and <see cref="ScreenSlot.LeagueCardModes"/> checkbox injection.
/// </summary>
public sealed class ScreensService : IScreensService, IDisposable
{
    private sealed class ManagedSlotAttachment : ISlotAttachment
    {
        private readonly ScreensService _owner;
        private readonly Action _onDispose;
        private bool _disposed;

        public ManagedSlotAttachment(
            ScreensService owner,
            ScreenSlot slot,
            string id,
            string virtualUiPath,
            SlotAttachmentOptions options,
            long sequence,
            nint rawParentHandle,
            float rawX,
            float rawY,
            Action? buttonClickCallback,
            IDisposable? generatedOverlay,
            Action onDispose)
        {
            _owner = owner;
            Slot = slot;
            Id = id;
            VirtualUiPath = virtualUiPath;
            Options = options;
            Sequence = sequence;
            RawParentHandle = rawParentHandle;
            RawX = rawX;
            RawY = rawY;
            ButtonClickCallback = buttonClickCallback;
            GeneratedOverlay = generatedOverlay;
            _onDispose = onDispose;
        }

        public ScreenSlot Slot { get; }
        public string Id { get; }
        public string VirtualUiPath { get; }
        public SlotAttachmentOptions Options { get; internal set; }
        public long Sequence { get; }
        public nint RawParentHandle { get; }
        public float RawX { get; }
        public float RawY { get; }
        public Action? ButtonClickCallback { get; }
        public IDisposable? GeneratedOverlay { get; }
        public bool IsRawAttachment => RawParentHandle != nint.Zero;
        public bool MeasureFailed { get; set; }
        public bool AttachedInGame { get; internal set; }
        public int Order => Options.Order;
        public bool IsAttached { get; internal set; }
        public IUiControl? Control { get; internal set; }
        public UiRect ComputedRect { get; internal set; }
        internal nint MountedParentHandle { get; set; }
        internal nint MountedInGameUiHandle { get; set; }
        internal string? MountedWindowId { get; set; }
        internal IDisposable? TooltipBinding { get; set; }

        public event Action<IUiControl>? Mounted;
        public event Action? Unmounted;

        internal void RaiseMounted(IUiControl control) => Mounted?.Invoke(control);
        internal void RaiseUnmounted() => Unmounted?.Invoke();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _onDispose();
            GeneratedOverlay?.Dispose();
        }
    }

    private sealed class ManagedLeagueModeRegistration : ILeagueModeRegistration
    {
        private readonly ScreensService _owner;
        private readonly Dictionary<string, bool> _checkedByLeague = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ICheckBox> _liveCheckBoxes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<IDisposable> _liveSubscriptions = [];
        private readonly Lock _stateGate = new();
        private bool _lastChecked;
        private bool _disposed;

        public ManagedLeagueModeRegistration(ScreensService owner, LeagueModeCheckboxOptions options, long sequence)
        {
            _owner = owner;
            Options = options;
            Sequence = sequence;
            _lastChecked = options.DefaultChecked;
        }

        public LeagueModeCheckboxOptions Options { get; }
        public long Sequence { get; }
        public string Id => Options.Id;
        public string Caption => Options.Caption;
        public bool IsChecked { get { lock (_stateGate) { return _lastChecked; } } }

        public event Action<string, bool>? CheckedChanged;

        public bool AppliesToLeague(string leagueId) => Options.LeagueFilter is null || Options.LeagueFilter(leagueId);

        public bool GetChecked(string leagueId)
        {
            lock (_stateGate)
            {
                return !string.IsNullOrWhiteSpace(leagueId) && _checkedByLeague.TryGetValue(leagueId, out bool value)
                    ? value
                    : Options.DefaultChecked;
            }
        }

        public void SetChecked(string leagueId, bool isChecked)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(leagueId);
            ICheckBox? live = null;
            bool changed;
            lock (_stateGate)
            {
                bool prev = _checkedByLeague.TryGetValue(leagueId, out bool existing) ? existing : Options.DefaultChecked;
                changed = prev != isChecked || !_checkedByLeague.ContainsKey(leagueId);
                _checkedByLeague[leagueId] = isChecked;
                _lastChecked = isChecked;
                _liveCheckBoxes.TryGetValue(leagueId, out live);
            }

            if (live is not null && live.IsChecked != isChecked)
            {
                live.IsChecked = isChecked;
            }
            else if (changed)
            {
                CheckedChanged?.Invoke(leagueId, isChecked);
            }
        }

        internal void ClearLiveBindings()
        {
            IDisposable[] subs;
            lock (_stateGate)
            {
                subs = [.. _liveSubscriptions];
                _liveSubscriptions.Clear();
                _liveCheckBoxes.Clear();
            }

            foreach (IDisposable sub in subs)
            {
                try { sub.Dispose(); }
                catch { }
            }
        }

        internal void BindLiveCheckBox(string leagueId, ICheckBox checkBox, IDisposable? nativeSub)
        {
            lock (_stateGate)
            {
                _liveCheckBoxes[leagueId] = checkBox;
                if (nativeSub is not null)
                {
                    _liveSubscriptions.Add(nativeSub);
                }
            }

            checkBox.CheckedChanged += isChecked =>
            {
                lock (_stateGate)
                {
                    _checkedByLeague[leagueId] = isChecked;
                    _lastChecked = isChecked;
                }

                CheckedChanged?.Invoke(leagueId, isChecked);
            };
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ClearLiveBindings();
            _owner.UnregisterLeagueMode(this);
        }
    }

    private readonly INativeBridge _bridge;
    private readonly UiService _ui;
    private readonly FileOverlayService _files;
    private readonly Action<string, string, string>? _log;
    private TooltipService? _tooltips;
    private readonly Lock _gate = new();
    private readonly List<ManagedSlotAttachment> _slotAttachments = [];
    private readonly List<ManagedLeagueModeRegistration> _leagueModes = [];
    private readonly IDisposable _leagueFillSub;
    private readonly HudMenuEntryRegistry _hudMenu;
    private long _nextSequence;
    private PreGameScreen _currentPreGameScreen = PreGameScreen.Unknown;
    private GamePanel _activePanels = GamePanel.None;
    private StashTabInfo? _activeStashTab;
    private nint _lastInGameUiHandle;
    // Windows of a freed InGameUI (handles already cleared) and HUD changes, closed and raised by the next Tick so no
    // handler runs inside another service call or off the game thread.
    private List<UiWindowNode> _pendingFreedWindows = [];
    private List<HudChangedEventArgs> _pendingHudChanges = [];
    private nint _lastOverlayHandle;
    private bool _lastMinimapVisible;
    private bool _lastRightPanelOpen;
    private IReadOnlyList<LeagueCardInfo> _activeLeagueCards = [];
    private readonly Dictionary<int, LeagueCardLayoutSolver.LeagueCardLayoutResult> _lastLeagueCardLayouts = [];
    private bool _disposed;

    /// <summary>Creates a new <see cref="ScreensService"/>.</summary>
    public ScreensService(INativeBridge bridge, UiService ui, FileOverlayService files, Action<string, string, string>? log = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _log = log;
        _leagueFillSub = _bridge.RegisterLeagueOverlayFilledCallback(HandleLeagueOverlayFilled);
        _hudMenu = new HudMenuEntryRegistry(bridge, files, log);
        _ui.SyncInGameUi = SyncInGameUiHandle;
    }

    internal void AttachTooltipService(TooltipService? tooltips) => _tooltips = tooltips;

    /// <summary>Lets HUD menu rows receive clicks. Called once the input service exists.</summary>
    internal void AttachInput(InputService input) => _hudMenu.AttachInput(input);

    /// <inheritdoc/>
    public IHudMenuEntry RegisterHudMenuEntry(string id, string label, string sprite, Action onClick, string? hoverSprite = null, string? pressedSprite = null) =>
        RegisterHudMenuEntryForMod("host", id, label, sprite, onClick, hoverSprite, pressedSprite);

    internal IHudMenuEntry RegisterHudMenuEntryForMod(string ownerModId, string id, string label, string sprite, Action onClick, string? hoverSprite = null, string? pressedSprite = null) =>
        _hudMenu.Register(ownerModId, id, label, sprite, onClick, hoverSprite, pressedSprite);

    /// <summary>Rows currently written into the HUD menu, in order (diagnostics/tests).</summary>
    internal IReadOnlyList<HudMenuRow> HudMenuRows => _hudMenu.SnapshotRows();

    /// <inheritdoc/>
    public PreGameScreen CurrentPreGameScreen => _currentPreGameScreen;

    /// <inheritdoc/>
    public GamePanel ActivePanels => _activePanels;

    /// <inheritdoc/>
    public StashTabInfo? ActiveStashTab => _activeStashTab;

    /// <inheritdoc/>
    public IReadOnlyList<LeagueCardInfo> ActiveLeagueCards => _activeLeagueCards;

    /// <summary>Last computed <see cref="LeagueCardLayoutSolver.LeagueCardLayoutResult"/> per card index (for diagnostics/tests).</summary>
    public IReadOnlyDictionary<int, LeagueCardLayoutSolver.LeagueCardLayoutResult> LastLeagueCardLayouts
    {
        get { lock (_gate) { return new Dictionary<int, LeagueCardLayoutSolver.LeagueCardLayoutResult>(_lastLeagueCardLayouts); } }
    }

    /// <inheritdoc/>
    public event Action<ScreenChangedEventArgs>? ScreenChanged;

    /// <inheritdoc/>
    public event Action<PreGameScreenChangedEventArgs>? PreGameScreenChanged;

    /// <inheritdoc/>
    public event Action<ActiveStashTabChangedEventArgs>? ActiveStashTabChanged;

    /// <inheritdoc/>
    public event Action<LeagueOverlayFilledEventArgs>? LeagueOverlayFilled;

    /// <inheritdoc/>
    public event Action<HudChangedEventArgs>? HudChanged;

    /// <inheritdoc/>
    public bool IsPanelOpen(GamePanel panel) => panel != GamePanel.None && (_activePanels & panel) == panel;

    /// <inheritdoc/>
    public IUiControl? GetPanelControl(GamePanel panel)
    {
        nint handle = _bridge.GetPanelControlHandle(panel);
        return handle != nint.Zero ? _ui.WrapControl(handle) : null;
    }

    /// <inheritdoc/>
    public ISlotAttachment RegisterSlot(ScreenSlot slot, string id, string virtualUiPath, SlotAttachmentOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualUiPath);

        long seq = Interlocked.Increment(ref _nextSequence);
        SlotAttachmentOptions opts = options ?? new SlotAttachmentOptions();
        ManagedSlotAttachment? attachment = null;
        attachment = new ManagedSlotAttachment(
            this,
            slot,
            id.Trim(),
            virtualUiPath,
            opts,
            seq,
            nint.Zero,
            0f,
            0f,
            buttonClickCallback: null,
            generatedOverlay: null,
            onDispose: () => RemoveSlotAttachment(attachment!));

        lock (_gate)
        {
            if (_slotAttachments.Any(a => !a.IsRawAttachment && a.Slot == slot && string.Equals(a.Id, attachment.Id, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Slot attachment '{attachment.Id}' is already registered in slot '{slot}'.");
            }

            _slotAttachments.Add(attachment);
        }

        SyncSlotAttachments(slot);
        return attachment;
    }

    /// <inheritdoc/>
    public ISlotAttachment RegisterSlotButton(ScreenSlot slot, string id, string text, Action onClick, SlotAttachmentOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(onClick);

        long seq = Interlocked.Increment(ref _nextSequence);
        string safeId = SanitizeControlId(id);
        SlotAttachmentOptions opts = options ?? new SlotAttachmentOptions();
        SlotFlowLayoutEngine.SlotLayoutSpec spec = SlotFlowLayoutEngine.GetSpec(slot);
        float w = opts.Width > 0f ? opts.Width : spec.DefaultItemWidth;
        float h = opts.Height > 0f ? opts.Height : spec.DefaultItemHeight;

        string virtualPath = $"Metadata/UI/Mods/NativeMods/Slots/{slot}_{safeId}_{seq}.ui";
        // The .ui parser has no escape for a quote inside a quoted value.
        string escapedText = (text ?? string.Empty).Replace('"', '\'').Replace('\n', ' ').Replace('\r', ' ');
        // The root id carries the sequence: the same button id in two slots that share a parent (StashHeader and
        // StashFooter) would be a duplicate id, and the game deletes every child of the parent when a load hits one.
        string uiSource = string.Create(
            CultureInfo.InvariantCulture,
            $"// NativeMods slot button\n<DEFINITIONS>\n\nbegin Frame\n\tid = slot_{safeId}_{seq};\n\tsize = {w}, {h};\n\tvisible = true;\n\tmouse_enabled = true;\n\n\tbegin Button\n\t\tid = btn;\n\t\tlocation = 0, 0;\n\t\tsize = {w}, {h};\n\t\ttext = \"{escapedText}\";\n\tend\nend\n");

        IDisposable overlaySub = _files.RegisterVirtualTextFileForMod("nativemods.slots", virtualPath, uiSource, priority: 100);
        ManagedSlotAttachment? attachment = null;
        attachment = new ManagedSlotAttachment(
            this,
            slot,
            id.Trim(),
            virtualPath,
            opts,
            seq,
            nint.Zero,
            0f,
            0f,
            buttonClickCallback: onClick,
            generatedOverlay: overlaySub,
            onDispose: () => RemoveSlotAttachment(attachment!));

        lock (_gate)
        {
            if (_slotAttachments.Any(a => !a.IsRawAttachment && a.Slot == slot && string.Equals(a.Id, attachment.Id, StringComparison.OrdinalIgnoreCase)))
            {
                overlaySub.Dispose();
                throw new InvalidOperationException($"Slot attachment '{attachment.Id}' is already registered in slot '{slot}'.");
            }

            _slotAttachments.Add(attachment);
        }

        SyncSlotAttachments(slot);
        return attachment;
    }

    /// <inheritdoc/>
    public ILeagueModeRegistration RegisterLeagueCardMode(LeagueModeCheckboxOptions options, Action<string, bool>? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Caption);

        long seq = Interlocked.Increment(ref _nextSequence);
        var reg = new ManagedLeagueModeRegistration(this, options, seq);
        if (onChanged is not null)
        {
            reg.CheckedChanged += onChanged;
        }

        lock (_gate)
        {
            if (_leagueModes.Any(m => string.Equals(m.Id, options.Id, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"League card mode checkbox '{options.Id}' is already registered.");
            }

            _leagueModes.Add(reg);
        }

        // If LeagueOverlay is currently open with active cards, inject immediately.
        if (_activeLeagueCards.Count > 0 && _lastOverlayHandle != nint.Zero)
        {
            InjectLeagueCardModes(_activeLeagueCards);
        }

        return reg;
    }

    /// <inheritdoc/>
    public ISlotAttachment AttachToControl(nint parentHandle, string virtualUiPath, string? id = null, float x = 0f, float y = 0f)
    {
        if (parentHandle == nint.Zero)
        {
            throw new ArgumentException("Parent native control handle cannot be zero.", nameof(parentHandle));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(virtualUiPath);

        long seq = Interlocked.Increment(ref _nextSequence);
        string resolvedId = string.IsNullOrWhiteSpace(id) ? $"raw_{seq}" : id.Trim();
        ManagedSlotAttachment? attachment = null;
        attachment = new ManagedSlotAttachment(
            this,
            ScreenSlot.HudTopRight,
            resolvedId,
            virtualUiPath,
            new SlotAttachmentOptions(),
            seq,
            parentHandle,
            x,
            y,
            buttonClickCallback: null,
            generatedOverlay: null,
            onDispose: () => RemoveSlotAttachment(attachment!));

        SyncInGameUiHandle();
        attachment.AttachedInGame = _currentPreGameScreen == PreGameScreen.InGame || _lastInGameUiHandle != nint.Zero;

        lock (_gate)
        {
            _slotAttachments.Add(attachment);
        }

        MountAttachment(attachment, parentHandle, new UiRect(x, y, 0f, 0f));
        return attachment;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ISlotAttachment> GetSlotAttachments(ScreenSlot slot)
    {
        lock (_gate)
        {
            return [.. _slotAttachments
                .Where(a => !a.IsRawAttachment && a.Slot == slot)
                .OrderBy(a => a.Order)
                .ThenBy(a => a.Sequence)
                .ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Polls native screen, panel, and stash tab state on the game thread and synchronizes managed slots.
    /// </summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        using IDisposable? snapshot = _bridge.BeginScreensSnapshot();

        // Before PreGameScreenChanged: its handlers must not reach slot controls the old InGameUI took down with it.
        SyncInGameUiHandle();
        RaisePendingHudChanges();

        PreGameScreen nextScreen = _bridge.GetPreGameScreen();
        if (nextScreen != _currentPreGameScreen)
        {
            PreGameScreen prev = _currentPreGameScreen;
            _currentPreGameScreen = nextScreen;

            if (nextScreen != PreGameScreen.LeagueOverlay)
            {
                _activeLeagueCards = [];
                _lastOverlayHandle = nint.Zero;
            }

            if (prev == PreGameScreen.CreateCharacter && nextScreen != PreGameScreen.CreateCharacter)
            {
                DetachSlot(ScreenSlot.CreateCharacterBar);
            }

            PreGameScreenChanged?.Invoke(new PreGameScreenChangedEventArgs(prev, nextScreen));

            if (nextScreen == PreGameScreen.CreateCharacter)
            {
                SyncSlotAttachments(ScreenSlot.CreateCharacterBar);
            }
        }

        GamePanel nextPanels = _bridge.GetActivePanels();
        if (nextPanels != _activePanels)
        {
            GamePanel diff = _activePanels ^ nextPanels;
            _activePanels = nextPanels;
            foreach (GamePanel panel in EnumerateIndividualPanels(diff))
            {
                bool isOpen = (_activePanels & panel) == panel;
                IUiControl? ctrl = isOpen ? GetPanelControl(panel) : null;
                ScreenChanged?.Invoke(new ScreenChangedEventArgs(panel, isOpen, ctrl));
            }
        }

        StashTabInfo? nextTab = IsPanelOpen(GamePanel.Stash) ? _bridge.GetActiveStashTab() : null;
        if (!Equals(nextTab, _activeStashTab))
        {
            StashTabInfo? prevTab = _activeStashTab;
            _activeStashTab = nextTab;
            ActiveStashTabChanged?.Invoke(new ActiveStashTabChangedEventArgs(prevTab, nextTab));
        }

        bool minimapVisible = _bridge.IsMinimapVisible();
        bool rightPanelOpen = _bridge.IsRightSidePanelOpen() || IsPanelOpen(GamePanel.Inventory);
        bool hudLayoutChanged = minimapVisible != _lastMinimapVisible || rightPanelOpen != _lastRightPanelOpen;
        _lastMinimapVisible = minimapVisible;
        _lastRightPanelOpen = rightPanelOpen;

        // Sync all managed slots whose target parent handle is active or changed.
        SyncSlotAttachments(ScreenSlot.HudTopRight, forceRelayout: hudLayoutChanged);
        SyncSlotAttachments(ScreenSlot.InventoryToolbar);
        SyncSlotAttachments(ScreenSlot.StashHeader);
        SyncSlotAttachments(ScreenSlot.StashFooter);
        SyncSlotAttachments(ScreenSlot.MapTabBar);
        SyncSlotAttachments(ScreenSlot.BlightTabBar);
        SyncSlotAttachments(ScreenSlot.PassiveTreeHeader);
        if (_currentPreGameScreen == PreGameScreen.CreateCharacter)
        {
            SyncSlotAttachments(ScreenSlot.CreateCharacterBar);
        }

        _hudMenu.Tick();
    }

    private void HandleLeagueOverlayFilled(nint overlayHandle, IReadOnlyList<LeagueCardInfo> cards)
    {
        if (_disposed)
        {
            return;
        }

        _lastOverlayHandle = overlayHandle;
        _activeLeagueCards = cards ?? [];

        if (_currentPreGameScreen != PreGameScreen.LeagueOverlay)
        {
            PreGameScreen prev = _currentPreGameScreen;
            _currentPreGameScreen = PreGameScreen.LeagueOverlay;
            SyncInGameUiHandle();
            PreGameScreenChanged?.Invoke(new PreGameScreenChangedEventArgs(prev, PreGameScreen.LeagueOverlay));
        }

        InjectLeagueCardModes(_activeLeagueCards);
        LeagueOverlayFilled?.Invoke(new LeagueOverlayFilledEventArgs(overlayHandle, _activeLeagueCards));
    }

    private void InjectLeagueCardModes(IReadOnlyList<LeagueCardInfo> cards)
    {
        ManagedLeagueModeRegistration[] registrations;
        lock (_gate)
        {
            registrations = [.. _leagueModes.OrderBy(m => m.Options.Order).ThenBy(m => m.Sequence).ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];
            _lastLeagueCardLayouts.Clear();
        }

        foreach (ManagedLeagueModeRegistration reg in registrations)
        {
            reg.ClearLiveBindings();
        }

        foreach (LeagueCardInfo card in cards)
        {
            if (card.ModeStackHandle == nint.Zero)
            {
                continue;
            }

            List<ManagedLeagueModeRegistration> matching = [.. registrations.Where(r => r.AppliesToLeague(card.LeagueId))];
            if (matching.Count == 0)
            {
                continue;
            }

            IReadOnlyList<nint> existingChildren = _bridge.GetNativeUiChildren(card.ModeStackHandle);
            List<nint> allCheckBoxHandles = [.. existingChildren];
            List<float> naturalWidths = [];
            if (card.MaxStockCheckboxWidth > 0f && card.StockCheckboxCount > 0)
            {
                naturalWidths.Add(card.MaxStockCheckboxWidth);
            }

            foreach (nint stockHandle in existingChildren)
            {
                if (_bridge.TryGetNativeUiRect(stockHandle, out UiRect stockRect) && stockRect.Width > 0f)
                {
                    naturalWidths.Add(stockRect.Width);
                }
            }

            foreach (ManagedLeagueModeRegistration reg in matching)
            {
                bool initialChecked = reg.GetChecked(card.LeagueId);
                nint cbHandle = _bridge.CreateNativeUiCheckBoxChild(card.ModeStackHandle, reg.Caption, initialChecked);
                if (cbHandle != nint.Zero)
                {
                    _bridge.SetNativeUiAnchor(cbHandle, xAnchor: 3, xOffset: 0f, yAnchor: 0xFF, yOffset: 0f);
                    _bridge.SetNativeUiAutoWidth(cbHandle, true);
                    _bridge.UpdateNativeUiLayout(cbHandle);

                    float measuredW = reg.Options.NaturalWidth;
                    if (_bridge.TryGetNativeUiRect(cbHandle, out UiRect cbRect) && cbRect.Width > 0f)
                    {
                        measuredW = cbRect.Width;
                    }

                    naturalWidths.Add(measuredW);
                    allCheckBoxHandles.Add(cbHandle);

                    var cbNode = new UiCheckBoxNode($"league_mode_{SanitizeControlId(reg.Id)}_{card.CardIndex}", null)
                    {
                        NativeBridge = _bridge,
                        NativeControlHandle = cbHandle,
                    };
                    cbNode.SetBaseTextSilent(reg.Caption);
                    cbNode.SetProperty("checked", initialChecked ? "true" : "false");
                    IDisposable nativeSub = _bridge.SubscribeNativeUiCheckBoxChanged(cbHandle, cbNode.OnNativeCheckedChanged);
                    reg.BindLiveCheckBox(card.LeagueId, cbNode, nativeSub);
                }
                else
                {
                    naturalWidths.Add(reg.Options.NaturalWidth);
                }
            }

            LeagueCardLayoutSolver.LeagueCardLayoutResult layout = LeagueCardLayoutSolver.Solve(
                card.DescBottomY,
                card.ModeStackY,
                card.StockCheckboxCount,
                matching.Count,
                naturalWidths.ToArray());

            lock (_gate)
            {
                _lastLeagueCardLayouts[card.CardIndex] = layout;
            }

            foreach (nint cbHandle in allCheckBoxHandles)
            {
                _bridge.SetNativeUiAutoWidth(cbHandle, false);
                _bridge.SetNativeUiWidth(cbHandle, layout.EqualizedWidth);
                _bridge.SetNativeUiHeight(cbHandle, layout.CheckboxHeight);
            }

            _bridge.UpdateNativeUiLayout(card.ModeStackHandle);
            if (layout.GapCompacted)
            {
                // The game places a control by the distance between its centre and its parent's.
                float stackHeight = layout.TotalCheckboxes * layout.CheckboxHeight;
                _bridge.SetNativeUiPosition(
                    card.ModeStackHandle,
                    0f,
                    layout.ModeStackY + ((stackHeight - LeagueCardLayoutSolver.CardHeight) / 2f));
            }

            if (card.CardHandle != nint.Zero)
            {
                _bridge.UpdateNativeUiLayout(card.CardHandle);
            }
        }
    }

    private void SyncSlotAttachments(ScreenSlot slot, bool forceRelayout = false)
    {
        if (slot == ScreenSlot.LeagueCardModes)
        {
            return;
        }

        ManagedSlotAttachment[] items;
        lock (_gate)
        {
            // Runs for every slot each frame: skip the sort/allocation when nothing uses this slot.
            bool any = false;
            foreach (ManagedSlotAttachment a in _slotAttachments)
            {
                if (!a.IsRawAttachment && a.Slot == slot)
                {
                    any = true;
                    break;
                }
            }

            if (!any)
            {
                return;
            }

            items = [.. _slotAttachments
                .Where(a => !a.IsRawAttachment && a.Slot == slot)
                .OrderBy(a => a.Order)
                .ThenBy(a => a.Sequence)
                .ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase)];
        }

        if (items.Length == 0)
        {
            return;
        }

        if (slot is not (ScreenSlot.CreateCharacterBar or ScreenSlot.LeagueCardModes))
        {
            SyncInGameUiHandle();
        }

        nint targetParent = ResolveSlotParentHandle(slot);
        if (targetParent == nint.Zero)
        {
            foreach (ManagedSlotAttachment item in items)
            {
                if (item.IsAttached)
                {
                    UnmountAttachment(item, destroyNative: true);
                }
            }

            return;
        }

        SlotFlowLayoutEngine.SlotLayoutSpec spec = SlotFlowLayoutEngine.GetSpec(slot, _lastMinimapVisible, _lastRightPanelOpen);
        var flowItems = new SlotFlowLayoutEngine.SlotFlowItem[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            flowItems[i] = new SlotFlowLayoutEngine.SlotFlowItem(
                items[i].Id,
                items[i].Options.Width,
                items[i].Options.Height,
                items[i].Options.Spacing);
        }

        UiRect[] rects = SlotFlowLayoutEngine.ComputeRects(spec, flowItems);
        for (int i = 0; i < items.Length; i++)
        {
            ManagedSlotAttachment item = items[i];
            UiRect rect = rects[i];

            if (!item.IsAttached || item.MountedParentHandle != targetParent)
            {
                if (item.IsAttached)
                {
                    UnmountAttachment(item, destroyNative: true);
                }

                MountAttachment(item, targetParent, rect);
            }
            else if (forceRelayout || item.ComputedRect != rect)
            {
                item.ComputedRect = rect;
                if (item.Control is not null)
                {
                    if (rect.Width > 0f && rect.Height > 0f)
                    {
                        item.Control.SetSize(rect.Width, rect.Height);
                    }

                    Place(item.Control, item, rect);
                }
            }
        }
    }

    private nint ResolveSlotParentHandle(ScreenSlot slot)
    {
        nint direct = _bridge.GetSlotParentHandle(slot);
        if (direct != nint.Zero)
        {
            return direct;
        }

        return slot switch
        {
            ScreenSlot.InventoryToolbar => IsPanelOpen(GamePanel.Inventory) ? _bridge.GetPanelControlHandle(GamePanel.Inventory) : nint.Zero,
            ScreenSlot.StashHeader or ScreenSlot.StashFooter => IsPanelOpen(GamePanel.Stash) ? _bridge.GetPanelControlHandle(GamePanel.Stash) : nint.Zero,
            ScreenSlot.MapTabBar => IsPanelOpen(GamePanel.MapStash) ? _bridge.GetPanelControlHandle(GamePanel.MapStash) : nint.Zero,
            ScreenSlot.BlightTabBar => IsPanelOpen(GamePanel.BlightStash) ? _bridge.GetPanelControlHandle(GamePanel.BlightStash) : nint.Zero,
            ScreenSlot.PassiveTreeHeader => IsPanelOpen(GamePanel.PassiveTree) ? _bridge.GetPanelControlHandle(GamePanel.PassiveTree) : nint.Zero,
            ScreenSlot.HudTopRight => _bridge.GetInGameUiHandle() is var hud && hud != nint.Zero ? hud : (IsPanelOpen(GamePanel.Hud) ? _bridge.GetPanelControlHandle(GamePanel.Hud) : nint.Zero),
            ScreenSlot.CreateCharacterBar => _currentPreGameScreen == PreGameScreen.CreateCharacter ? _bridge.GetNativeUiRoot() : nint.Zero,
            _ => nint.Zero,
        };
    }

    private void MountAttachment(ManagedSlotAttachment attachment, nint parentHandle, UiRect rect)
    {
        IUiControl? parent = _ui.WrapControl(parentHandle);
        if (parent is null)
        {
            return;
        }

        string winId = $"__slot_{attachment.Slot}_{SanitizeControlId(attachment.Id)}_{attachment.Sequence}";
        IUiWindow win = _ui.CreateWindowInto(parent, attachment.VirtualUiPath, winId);
        if (rect.Width > 0f && rect.Height > 0f)
        {
            win.SetSize(rect.Width, rect.Height);
        }

        Place(win, attachment, rect);

        IButton? button = attachment.ButtonClickCallback is not null ? win.Find<IButton>("btn") : null;
        if (attachment.ButtonClickCallback is not null && button is not null)
        {
            button.Clicked += attachment.ButtonClickCallback;
        }

        attachment.TooltipBinding?.Dispose();
        attachment.TooltipBinding = null;
        if (!string.IsNullOrWhiteSpace(attachment.Options.Tooltip) && _tooltips is not null)
        {
            string tipText = attachment.Options.Tooltip.Trim();
            IUiControl tipTarget = (IUiControl?)button ?? win;
            attachment.TooltipBinding = _tooltips.AttachTooltip(tipTarget, () => TooltipContent.FromLines(tipText, []));
        }

        attachment.Control = win;
        attachment.ComputedRect = rect;
        attachment.MountedParentHandle = parentHandle;
        attachment.MountedInGameUiHandle = _bridge.GetInGameUiHandle();
        attachment.MountedWindowId = winId;
        attachment.IsAttached = true;
        attachment.RaiseMounted(win);
    }

    private void Place(IUiControl control, ManagedSlotAttachment attachment, UiRect rect)
    {
        // shortcut: only the HUD slot is measured; the panel slots keep their old placement until checked in game.
        // The offset is measured on mount and on minimap/panel toggles only; a window resize or UI-scale change keeps
        // the old offset until the next zone change, because the host has no resize event.
        // Raw AttachToControl attachments also use HudTopRight but keep the caller's x, y.
        if (attachment.Slot == ScreenSlot.HudTopRight && !attachment.IsRawAttachment
            && control is UiControlNode { NativeControlHandle: not 0 } node)
        {
            control.SetPosition(0f, 0f);
            _bridge.UpdateNativeUiLayout(node.NativeControlHandle);
            if (_bridge.TryGetNativeUiRect(node.NativeControlHandle, out UiRect centred) && centred.Width > 0f)
            {
                (float x, float y) = SlotFlowLayoutEngine.HudOffset(rect, centred);
                control.SetPosition(x, y);
                attachment.MeasureFailed = false;
                return;
            }

            // Logged once per failure streak, not on every relayout.
            if (!attachment.MeasureFailed)
            {
                attachment.MeasureFailed = true;
                _log?.Invoke("WARN", "screens", $"Could not measure HUD attachment '{attachment.Id}'; placing it at ({rect.X}, {rect.Y}), which may be off-screen.");
            }
        }

        control.SetPosition(rect.X, rect.Y);
    }

    private static void UnmountAttachment(ManagedSlotAttachment attachment, bool destroyNative)
    {
        bool wasAttached = attachment.IsAttached;
        attachment.TooltipBinding?.Dispose();
        attachment.TooltipBinding = null;

        if (attachment.Control is UiWindowNode win)
        {
            if (destroyNative)
            {
                win.Close();
            }
            else
            {
                // Native parent was already torn down by InGameState::Leave — avoid double-freeing stale native pointers.
                ForgetNativeWindow(win);
            }
        }

        attachment.Control = null;
        attachment.MountedParentHandle = nint.Zero;
        attachment.MountedInGameUiHandle = nint.Zero;
        attachment.MountedWindowId = null;
        attachment.IsAttached = false;
        if (wasAttached)
        {
            attachment.RaiseUnmounted();
        }
    }

    /// <summary>Closes <paramref name="win"/> without any native call, for a window whose native parent is gone.</summary>
    internal static void ForgetNativeWindow(UiWindowNode win)
    {
        ClearNativeHandlesRecursive(win);
        win.Close();
    }

    /// <summary>The game's active UI root (the current screen's root control), or zero.</summary>
    internal nint ActiveUiRoot => _bridge.GetNativeUiRoot();

    /// <summary>
    /// True when <paramref name="root"/> is still the active UI root and <paramref name="control"/> is one of its
    /// children, with <paramref name="marker"/> still its native child. Only live controls are queried, so a control
    /// freed with an old root is never dereferenced; the marker tells our control from a stock one reallocated at its
    /// address.
    /// </summary>
    internal bool IsChildOfActiveUiRoot(nint root, UiControlNode control, UiControlNode? marker)
    {
        if (root == nint.Zero || root != ActiveUiRoot)
        {
            return false;
        }

        nint handle = control.NativeControlHandle;
        if (handle == nint.Zero)
        {
            return true;
        }

        return _bridge.GetNativeUiChildren(root).Contains(handle)
            && (marker is not { NativeControlHandle: not 0 } || _bridge.FindNativeUiChild(handle, marker.Id) == marker.NativeControlHandle);
    }

    private static void ClearNativeHandlesRecursive(UiControlNode node)
    {
        node.NativeControlHandle = nint.Zero;
        foreach (UiControlNode child in node.MutableChildren)
        {
            ClearNativeHandlesRecursive(child);
        }
    }

    /// <summary>
    /// Detaches the in-game slot attachments now if the InGameUI pointer changed (rebuilt or gone), so callers between
    /// two ticks don't reach controls freed with the old one.
    /// </summary>
    internal void SyncInGameUiHandle()
    {
        nint inGameUi = _bridge.GetInGameUiHandle();
        nint previous;
        lock (_gate)
        {
            if (inGameUi == _lastInGameUiHandle)
            {
                return;
            }

            previous = _lastInGameUiHandle;
            _lastInGameUiHandle = inGameUi;
            _pendingHudChanges.Add(new HudChangedEventArgs(previous, inGameUi));
        }

        // Clear every freed window's handles before any handler runs, so a Closed/Unmounted handler that touches a
        // sibling window cannot reach the freed controls through it.
        List<UiWindowNode> freed = _ui.TakeWindowsOfFreedInGameUi(inGameUi);
        foreach (UiWindowNode win in freed)
        {
            ClearNativeHandlesRecursive(win);
        }

        lock (_gate)
        {
            _pendingFreedWindows.AddRange(freed);
        }

        InvalidateInGameAttachments(inGameUi);
    }

    /// <summary>Closes the windows of freed InGameUIs, then raises <see cref="HudChanged"/> for each change, in order.</summary>
    private void RaisePendingHudChanges()
    {
        List<UiWindowNode> freed;
        List<HudChangedEventArgs> changes;
        lock (_gate)
        {
            if (_pendingFreedWindows.Count == 0 && _pendingHudChanges.Count == 0)
            {
                return;
            }

            (freed, _pendingFreedWindows) = (_pendingFreedWindows, []);
            (changes, _pendingHudChanges) = (_pendingHudChanges, []);
        }

        foreach (UiWindowNode win in freed)
        {
            try
            {
                if (win.IsOpen && !win.IsDestroyed)
                {
                    win.Close();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", "screens", $"Closing window '{win.Id}' of the freed InGameUI threw: {ex.Message}");
            }
        }

        foreach (HudChangedEventArgs change in changes)
        {
            HudChanged?.Invoke(change);
        }
    }

    internal void UpdateSlotSize(ISlotAttachment attachment, float width, float height)
    {
        if (attachment is not ManagedSlotAttachment managed || managed.IsRawAttachment)
        {
            return;
        }

        bool sizeChanged;
        lock (_gate)
        {
            if (!_slotAttachments.Contains(managed))
            {
                return;
            }

            sizeChanged = MathF.Abs(managed.Options.Width - width) > 0.5f
                || MathF.Abs(managed.Options.Height - height) > 0.5f;
            if (sizeChanged)
            {
                managed.Options = managed.Options with { Width = width, Height = height };
            }
        }

        SyncSlotAttachments(managed.Slot, forceRelayout: sizeChanged);
    }

    private void DetachSlot(ScreenSlot slot)
    {
        ManagedSlotAttachment[] items;
        lock (_gate)
        {
            items = [.. _slotAttachments.Where(a => !a.IsRawAttachment && a.Slot == slot)];
        }

        foreach (ManagedSlotAttachment item in items)
        {
            if (item.IsAttached)
            {
                UnmountAttachment(item, destroyNative: false);
            }
        }
    }

    private void InvalidateInGameAttachments(nint currentInGameUi)
    {
        ManagedSlotAttachment[] items;
        lock (_gate)
        {
            items = [.. _slotAttachments.Where(a =>
                (!a.IsRawAttachment && a.Slot is not (ScreenSlot.CreateCharacterBar or ScreenSlot.LeagueCardModes))
                || (a.IsRawAttachment && a.AttachedInGame))];
        }

        foreach (ManagedSlotAttachment item in items)
        {
            if (!item.IsAttached)
            {
                continue;
            }

            // Never orphan a control that is already mounted onto the currently live InGameUI tree.
            if (currentInGameUi != nint.Zero &&
                (item.MountedParentHandle == currentInGameUi || item.MountedInGameUiHandle == currentInGameUi))
            {
                continue;
            }

            UnmountAttachment(item, destroyNative: false);
        }
    }

    private void RemoveSlotAttachment(ManagedSlotAttachment attachment)
    {
        bool removed;
        lock (_gate)
        {
            removed = _slotAttachments.Remove(attachment);
        }

        if (attachment.IsAttached)
        {
            bool isInGameAttachment =
                (!attachment.IsRawAttachment && attachment.Slot is not (ScreenSlot.CreateCharacterBar or ScreenSlot.LeagueCardModes))
                || (attachment.IsRawAttachment && attachment.AttachedInGame);
            bool destroyNative = true;
            if (isInGameAttachment && attachment.MountedInGameUiHandle != nint.Zero)
            {
                nint currentInGameUi = _bridge.GetInGameUiHandle();
                if (currentInGameUi != attachment.MountedInGameUiHandle)
                {
                    // Native InGameUI tree was already torn down by InGameState::Leave — never double-free.
                    destroyNative = false;
                }
            }

            UnmountAttachment(attachment, destroyNative);
        }

        if (removed && !attachment.IsRawAttachment)
        {
            SyncSlotAttachments(attachment.Slot, forceRelayout: true);
        }
    }

    private void UnregisterLeagueMode(ManagedLeagueModeRegistration registration)
    {
        lock (_gate)
        {
            _leagueModes.Remove(registration);
        }
    }

    private static List<GamePanel> EnumerateIndividualPanels(GamePanel mask)
    {
        ReadOnlySpan<GamePanel> all =
        [
            GamePanel.Hud,
            GamePanel.Inventory,
            GamePanel.Stash,
            GamePanel.MapStash,
            GamePanel.BlightStash,
            GamePanel.PassiveTree,
            GamePanel.Vendor,
            GamePanel.AtlasPassiveTree,
            GamePanel.NpcDialogue,
            GamePanel.PlayerTrade,
            GamePanel.EscapeMenu,
            GamePanel.DeathScreen,
            GamePanel.CharacterSheet,
            GamePanel.MapDevice,
            GamePanel.CraftingBench,
            GamePanel.TradeMarket,
            GamePanel.CurrencyExchange,
            GamePanel.VendorBuy,
            GamePanel.VendorSell,
            GamePanel.Cosmetics,
            GamePanel.Minimap,
            GamePanel.LeftSide,
            GamePanel.RightSide,
            GamePanel.GuildStash,
            GamePanel.TradeStash,
            GamePanel.ChatBox,
            GamePanel.MapReceptacle,
            GamePanel.DynamicCraftingBench,
        ];

        List<GamePanel> list = [];
        foreach (GamePanel panel in all)
        {
            if ((mask & panel) == panel)
            {
                list.Add(panel);
            }
        }

        return list;
    }

    private static string SanitizeControlId(string raw)
    {
        Span<char> buffer = stackalloc char[Math.Min(raw.Length, 48)];
        int len = 0;
        foreach (char c in raw)
        {
            if (len >= buffer.Length)
            {
                break;
            }

            buffer[len++] = char.IsLetterOrDigit(c) || c == '_' ? c : '_';
        }

        return len > 0 ? new string(buffer[..len]) : "item";
    }

    /// <inheritdoc/>
    public bool CloseAllPanels() => _bridge.CloseAllInGamePanels();

    /// <inheritdoc/>
    public bool OpenSplitStackDialog(uint inventoryId, uint itemId, uint maxStack, ushort flags = 0, ushort extra = 0) =>
        _bridge.OpenSplitStackDialog(inventoryId, itemId, maxStack, flags, extra);

    /// <inheritdoc/>
    public bool SetInventoryCosmeticsTab(bool showCosmetics) => _bridge.SetInventoryCosmeticsTab(showCosmetics);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ui.SyncInGameUi = null;
        _leagueFillSub.Dispose();
        _hudMenu.Dispose();

        ManagedSlotAttachment[] attachments;
        ManagedLeagueModeRegistration[] modes;
        lock (_gate)
        {
            attachments = [.. _slotAttachments];
            _slotAttachments.Clear();
            modes = [.. _leagueModes];
            _leagueModes.Clear();
        }

        foreach (ManagedSlotAttachment a in attachments)
        {
            if (a.IsAttached)
            {
                UnmountAttachment(a, destroyNative: true);
            }

            a.GeneratedOverlay?.Dispose();
        }

        foreach (ManagedLeagueModeRegistration m in modes)
        {
            m.ClearLiveBindings();
        }
    }
}
