using System.Globalization;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Manages stock item tooltip augmentation (<c>ui.item_popup_rebuild</c>) and a NativeMods-owned
/// custom anchored tooltip overlay for mod controls and <see cref="IUiItemGrid"/>.
/// </summary>
public sealed class TooltipService : ITooltipService, IDisposable
{
    /// <summary>Virtual path of the NativeMods-owned custom tooltip overlay <c>.ui</c> layout.</summary>
    public const string OverlayVirtualPath = "Metadata/UI/Mods/NativeMods/CustomTooltipOverlay.ui";

    /// <summary>Virtual path of the NativeMods-owned minimal single-line PoE HUD tooltip overlay <c>.ui</c> layout.</summary>
    public const string SimpleOverlayVirtualPath = "Metadata/UI/Mods/NativeMods/SimpleTooltipOverlay.ui";

    private const int MaxOverlayLines = 24;
    private const float OverlayWidth = 580f;
    private const float LabelWidth = OverlayWidth - 20f;
    private const float LineTop = 40f;
    private const float LineHeight = 26f;
    private const float SimpleBarHeight = 40f;
    private const float CursorOffsetX = 18f;
    private const float CursorOffsetY = 18f;

    private sealed record AugmenterEntry(
        long Id,
        int Priority,
        TooltipAugmentMode Mode,
        Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> Augmenter);
    private sealed record AttachedTooltipEntry(long Id, IUiControl Control, Func<TooltipContent?> ContentProvider, string OwnerModId);

    private readonly INativeBridge _bridge;
    private readonly UiService _ui;
    private readonly FileOverlayService _files;
    private readonly HoverService _hover;
    private CameraService? _camera;
    private InputService? _input;
    private Action<string, string, string>? _log;
    private bool _placementMeasureFailed;
    private readonly Lock _gate = new();
    private readonly List<AugmenterEntry> _augmenters = [];
    private readonly List<AttachedTooltipEntry> _attachedTooltips = [];
    private readonly IDisposable _overlayRegistration;
    private readonly IDisposable _simpleOverlayRegistration;
    private readonly IDisposable _nativeTooltipSub;
    private IUiWindow? _overlayWindow;
    private nint _overlayParentHandle;
    private IUiWindow? _simpleOverlayWindow;
    private nint _simpleOverlayParentHandle;
    private TooltipContent? _activeCustomTooltip;
    private TooltipStyle _activeStyle = TooltipStyle.Rich;
    private (float X, float Y) _customTooltipPos;
    private float _activeOverlayWidth = OverlayWidth;
    private float _activeOverlayHeight = 48f;
    private bool _followCursorActive;
    private float _lastRichWidth = OverlayWidth;
    private bool _lastRichHasTitle = true;
    private long _lastZOrderGeneration = -1;
    private nint _cachedCentreHandle;
    private float _cachedCentreW;
    private float _cachedCentreH;
    private float _cachedCentreViewW;
    private float _cachedCentreX;
    private float _cachedCentreY;
    private bool _hasCachedCentre;
    private string? _activeTooltipOwnerModId;
    private long _activeAttachedEntryId;
    private long _nextId;
    private bool _disposed;
    private bool _hoverSubscribed;

    /// <summary>Creates a new <see cref="TooltipService"/>.</summary>
    public TooltipService(INativeBridge bridge, UiService ui, FileOverlayService files, HoverService hover)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _hover = hover ?? throw new ArgumentNullException(nameof(hover));

        _overlayRegistration = _files.RegisterVirtualTextFileForMod("nativemods.tooltips", OverlayVirtualPath, BuildTooltipOverlayUi(), priority: 100);
        _simpleOverlayRegistration = _files.RegisterVirtualTextFileForMod("nativemods.tooltips", SimpleOverlayVirtualPath, BuildSimpleTooltipOverlayUi(), priority: 100);
        _nativeTooltipSub = _bridge.RegisterItemTooltipBuildCallback(EvaluateItemTooltipAugmenters);
    }

    internal void AttachCameraService(CameraService camera) => _camera = camera;

    internal void AttachInputService(InputService input) => _input = input;

    internal void AttachLog(Action<string, string, string> log) => _log = log;

    /// <inheritdoc/>
    public bool IsCustomTooltipVisible
    {
        get
        {
            lock (_gate)
            {
                return _activeCustomTooltip is not null;
            }
        }
    }

    /// <inheritdoc/>
    public TooltipContent? ActiveCustomTooltip
    {
        get
        {
            lock (_gate)
            {
                return _activeCustomTooltip;
            }
        }
    }

    /// <inheritdoc/>
    public (float X, float Y) CustomTooltipPosition
    {
        get
        {
            lock (_gate)
            {
                return _customTooltipPos;
            }
        }
    }

    /// <summary>Gets the active custom tooltip overlay window (for diagnostics and tests).</summary>
    public IUiWindow? OverlayWindow =>
        _activeStyle == TooltipStyle.Simple && _simpleOverlayWindow is not null
            ? _simpleOverlayWindow
            : _overlayWindow;

    /// <summary>Gets the minimal single-line simple tooltip overlay window, if mounted (for diagnostics and tests).</summary>
    public IUiWindow? SimpleOverlayWindow => _simpleOverlayWindow;

    /// <inheritdoc/>
    public IDisposable RegisterItemTooltipAugmenter(Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> augmenter, int priority = 0) =>
        RegisterItemTooltipAugmenter(augmenter, TooltipAugmentMode.Append, priority);

    /// <inheritdoc/>
    public IDisposable RegisterItemTooltipAugmenter(
        Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> augmenter,
        TooltipAugmentMode mode,
        int priority = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(augmenter);

        long id = Interlocked.Increment(ref _nextId);
        var entry = new AugmenterEntry(id, priority, mode, augmenter);
        lock (_gate)
        {
            _augmenters.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _augmenters.RemoveAll(e => e.Id == id);
            }
        });
    }

    /// <summary>Evaluates all registered stock item tooltip augmenters in priority order, honoring Prepend/Replace/Append modes.</summary>
    public IReadOnlyList<TooltipSection> EvaluateItemTooltipAugmenters(ItemTooltipContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_disposed)
        {
            return [];
        }

        AugmenterEntry[] snapshot;
        lock (_gate)
        {
            if (_augmenters.Count == 0)
            {
                return [];
            }

            snapshot = [.. _augmenters.OrderBy(e => e.Priority).ThenBy(e => e.Id)];
        }

        var prepended = new List<TooltipSection>();
        var appended = new List<TooltipSection>();
        foreach (AugmenterEntry entry in snapshot)
        {
            try
            {
                IReadOnlyList<TooltipSection>? sections = entry.Augmenter(context);
                if (sections is not null)
                {
                    foreach (TooltipSection section in sections)
                    {
                        if (section is null || section.Lines is not { Count: > 0 })
                        {
                            continue;
                        }

                        TooltipAugmentMode effectiveMode = section.Mode != TooltipAugmentMode.Append
                            ? section.Mode
                            : entry.Mode;

                        TooltipSection normalized = section.Mode == effectiveMode
                            ? section
                            : section with { Mode = effectiveMode };

                        switch (effectiveMode)
                        {
                            case TooltipAugmentMode.Replace:
                                prepended.Clear();
                                appended.Clear();
                                appended.Add(normalized);
                                break;
                            case TooltipAugmentMode.Prepend:
                                prepended.Add(normalized);
                                break;
                            default:
                                appended.Add(normalized);
                                break;
                        }
                    }
                }
            }
            catch
            {
                // Fail-open so a faulting mod augmenter never breaks stock item tooltips.
            }
        }

        if (prepended.Count == 0)
        {
            return appended;
        }

        prepended.AddRange(appended);
        return prepended;
    }

    /// <inheritdoc/>
    public void ShowTooltip(TooltipContent content, float screenX, float screenY) =>
        ShowTooltipForMod("host", content, screenX, screenY, attachedEntryId: 0);

    /// <inheritdoc/>
    public void ShowCursorTooltip(TooltipContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        TooltipContent effective = content.FollowCursor.HasValue ? content : content with { FollowCursor = true };
        ShowTooltipForMod("host", effective, 0f, 0f, attachedEntryId: 0);
    }

    internal void ShowTooltipForMod(string ownerModId, TooltipContent content, float screenX, float screenY, long attachedEntryId = 0, bool? followCursorOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(content);

        bool followCursor = followCursorOverride ?? (content.FollowCursor == true);

        lock (_gate)
        {
            _activeCustomTooltip = content;
            _activeStyle = content.Style;
            _customTooltipPos = (screenX, screenY);
            _activeTooltipOwnerModId = ownerModId;
            _activeAttachedEntryId = attachedEntryId;
            _followCursorActive = followCursor;
        }

        IUiWindow? activeOverlay = EnsureOverlayMounted(content.Style);
        if (activeOverlay is null)
        {
            return;
        }

        EnsureOverlayTopmost(activeOverlay);
        if (content.Style == TooltipStyle.Simple)
        {
            SyncSimpleOverlayVisuals(activeOverlay, content, screenX, screenY, followCursor);
        }
        else
        {
            SyncRichOverlayVisuals(activeOverlay, content, screenX, screenY, followCursor);
        }
    }

    /// <summary>
    /// Advances per-frame custom tooltip tracking on the game thread: maintains topmost Z-order above newly opened
    /// windows and smoothly tracks the mouse cursor when <see cref="TooltipContent.FollowCursor"/> is active.
    /// </summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        TooltipContent? active;
        TooltipStyle style;
        bool followCursor;
        float width;
        float height;
        (float X, float Y) lastPos;
        lock (_gate)
        {
            active = _activeCustomTooltip;
            style = _activeStyle;
            followCursor = _followCursorActive;
            width = _activeOverlayWidth;
            height = _activeOverlayHeight;
            lastPos = _customTooltipPos;
        }

        if (active is null)
        {
            return;
        }

        IUiWindow? overlay = style == TooltipStyle.Simple ? _simpleOverlayWindow : _overlayWindow;
        if (overlay is not { IsOpen: true })
        {
            return;
        }

        if (_lastZOrderGeneration != _ui.ZOrderGeneration)
        {
            EnsureOverlayTopmost(overlay);
        }

        if (followCursor && TryGetCursorUiPosition(out float cursorUiX, out float cursorUiY))
        {
            (float nextX, float nextY) = ComputeCursorTooltipPosition(cursorUiX, cursorUiY, width, height);
            if (MathF.Abs(nextX - lastPos.X) >= 0.5f || MathF.Abs(nextY - lastPos.Y) >= 0.5f)
            {
                lock (_gate)
                {
                    _customTooltipPos = (nextX, nextY);
                }

                PlaceOverlay(overlay, nextX, nextY, width, height, allowCachedCentre: true);
            }
        }
    }

    /// <inheritdoc/>
    public void HideTooltip()
    {
        lock (_gate)
        {
            _activeCustomTooltip = null;
            _activeTooltipOwnerModId = null;
            _activeAttachedEntryId = 0;
            _followCursorActive = false;
        }

        if (_overlayWindow is { IsOpen: true })
        {
            _overlayWindow.Visible = false;
        }

        if (_simpleOverlayWindow is { IsOpen: true })
        {
            _simpleOverlayWindow.Visible = false;
        }
    }

    internal void HideTooltipForMod(string ownerModId)
    {
        bool shouldHide;
        lock (_gate)
        {
            shouldHide = _activeCustomTooltip is not null &&
                         string.Equals(_activeTooltipOwnerModId, ownerModId, StringComparison.OrdinalIgnoreCase);
        }

        if (shouldHide)
        {
            HideTooltip();
        }
    }

    /// <inheritdoc/>
    public IDisposable AttachTooltip(IUiControl control, Func<TooltipContent?> contentProvider) =>
        AttachTooltipForMod("host", control, contentProvider);

    /// <inheritdoc/>
    public bool InvalidateHoveredItemTooltip() => !_disposed && _bridge.InvalidateHoveredItemTooltip();

    internal IDisposable AttachTooltipForMod(string ownerModId, IUiControl control, Func<TooltipContent?> contentProvider)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(contentProvider);

        long id = Interlocked.Increment(ref _nextId);
        var entry = new AttachedTooltipEntry(id, control, contentProvider, ownerModId);
        lock (_gate)
        {
            _attachedTooltips.Add(entry);
        }

        UpdateHoverSubscription();
        return new ActionDisposable(() =>
        {
            bool hideActive;
            lock (_gate)
            {
                _attachedTooltips.RemoveAll(e => e.Id == id);
                hideActive = _activeAttachedEntryId == id;
            }

            if (hideActive)
            {
                HideTooltip();
            }

            UpdateHoverSubscription();
        });
    }

    // Hover polling reads native hover state every frame while anyone listens, so only
    // listen while an attached tooltip exists.
    private void UpdateHoverSubscription()
    {
        lock (_gate)
        {
            bool want = !_disposed && (_attachedTooltips.Count > 0 || _activeAttachedEntryId != 0);
            if (want == _hoverSubscribed)
            {
                return;
            }

            _hoverSubscribed = want;
            if (want)
            {
                _hover.HoverChanged += HandleHoverChanged;
            }
            else
            {
                _hover.HoverChanged -= HandleHoverChanged;
            }
        }
    }

    /// <summary>
    /// Updates attached control tooltip display for a hovered control (invoked automatically by
    /// <see cref="HoverService.HoverChanged"/> and callable directly for managed controls / tests).
    /// </summary>
    public void NotifyControlHovered(IUiControl? hoveredControl, float? anchorX = null, float? anchorY = null)
    {
        if (_disposed)
        {
            return;
        }

        AttachedTooltipEntry? matched = null;
        if (hoveredControl is not null)
        {
            lock (_gate)
            {
                for (int i = _attachedTooltips.Count - 1; i >= 0; i--)
                {
                    AttachedTooltipEntry entry = _attachedTooltips[i];
                    if (MatchesControl(entry.Control, hoveredControl))
                    {
                        matched = entry;
                        break;
                    }
                }
            }
        }

        if (matched is null)
        {
            bool wasAttached;
            lock (_gate)
            {
                wasAttached = _activeAttachedEntryId != 0;
            }

            if (wasAttached)
            {
                HideTooltip();
            }

            return;
        }

        TooltipContent? content = null;
        try
        {
            content = matched.ContentProvider();
        }
        catch
        {
            content = null;
        }

        if (content is null)
        {
            HideTooltip();
            return;
        }

        bool followCursor = content.FollowCursor ?? (anchorX is null && anchorY is null && TryGetCursorUiPosition(out _, out _));

        UiRect target = matched.Control.Rect;
        float estimatedWidth = ResolveTooltipWidth(content);
        float x = anchorX ?? (target.X + target.Width + 8f);
        if (anchorX is null && x + estimatedWidth > VirtualUiWidth())
        {
            // No room on the right: put it left of the control rather than over it.
            x = target.X - 8f - estimatedWidth;
        }

        float y = anchorY ?? target.Y;
        ShowTooltipForMod(matched.OwnerModId, content, x, y, matched.Id, followCursorOverride: followCursor);
    }

    /// <summary>Hides and tears down the tooltip overlay on server disconnect.</summary>
    public void HandleDisconnected()
    {
        HideTooltip();
        TeardownOverlay();
    }

    private void HandleHoverChanged(HoverChangedEventArgs args) => NotifyControlHovered(args.Control);

    private static bool MatchesControl(IUiControl registered, IUiControl hovered)
    {
        if (ReferenceEquals(registered, hovered))
        {
            return true;
        }

        if (registered.NativeHandle != nint.Zero && registered.NativeHandle == hovered.NativeHandle)
        {
            return true;
        }

        return false;
    }

    private IUiWindow? EnsureOverlayMounted(TooltipStyle style)
    {
        if (_disposed)
        {
            return null;
        }

        if (style == TooltipStyle.Simple)
        {
            if (_overlayWindow is { IsOpen: true })
            {
                _overlayWindow.Visible = false;
            }

            return EnsureOverlayWindowMounted(
                ref _simpleOverlayWindow,
                ref _simpleOverlayParentHandle,
                SimpleOverlayVirtualPath,
                "nativemods_simple_tooltip");
        }

        if (_simpleOverlayWindow is { IsOpen: true })
        {
            _simpleOverlayWindow.Visible = false;
        }

        return EnsureOverlayWindowMounted(
            ref _overlayWindow,
            ref _overlayParentHandle,
            OverlayVirtualPath,
            "nativemods_custom_tooltip");
    }

    private IUiWindow? EnsureOverlayWindowMounted(
        ref IUiWindow? slot,
        ref nint parentHandleSlot,
        string virtualPath,
        string windowId)
    {
        nint liveParent = _bridge.GetInGameUiHandle();
        if (liveParent == nint.Zero)
        {
            liveParent = _bridge.GetNativeUiRoot();
        }

        if (slot is { IsOpen: true } existing)
        {
            bool parentChanged = liveParent != nint.Zero && parentHandleSlot != liveParent;
            bool missingNative = liveParent != nint.Zero && existing.NativeHandle == nint.Zero;
            if (parentChanged || missingNative)
            {
                if (existing is UiWindowNode oldNode)
                {
                    if (parentChanged && parentHandleSlot != nint.Zero)
                    {
                        ScreensService.ForgetNativeWindow(oldNode);
                    }
                    else
                    {
                        oldNode.Close();
                    }
                }
                else
                {
                    existing.Close();
                }

                slot = null;
                parentHandleSlot = nint.Zero;
                _hasCachedCentre = false;
            }
        }

        if (slot is null || !slot.IsOpen)
        {
            _hasCachedCentre = false;
            if (liveParent != nint.Zero && _ui.WrapControl(liveParent) is { } parentCtrl)
            {
                IUiWindow mounted = _ui.CreateWindowInto(parentCtrl, virtualPath, windowId);
                if (mounted.NativeHandle == nint.Zero)
                {
                    // Avoid caching an unmounted zombie overlay if the native load failed.
                    mounted.Close();
                    slot = null;
                    parentHandleSlot = nint.Zero;
                    return null;
                }

                slot = mounted;
                parentHandleSlot = liveParent;
                if (ReferenceEquals(slot, _overlayWindow))
                {
                    _lastRichWidth = OverlayWidth;
                    _lastRichHasTitle = true;
                }
            }
            else
            {
                slot = _ui.Load(virtualPath, windowId);
                parentHandleSlot = nint.Zero;
                if (ReferenceEquals(slot, _overlayWindow))
                {
                    _lastRichWidth = OverlayWidth;
                    _lastRichHasTitle = true;
                }
            }
        }

        return slot;
    }

    private void EnsureOverlayTopmost(IUiWindow overlay)
    {
        if (!overlay.IsOpen)
        {
            return;
        }

        _ = overlay.BringToFront();
        _lastZOrderGeneration = _ui.ZOrderGeneration;
    }

    private float ResolveTooltipWidth(TooltipContent content)
    {
        float maxAllowed = MathF.Max(120f, VirtualUiWidth() - 16f);
        if (content.Width is float explicitWidth && explicitWidth >= 80f && float.IsFinite(explicitWidth))
        {
            return MathF.Min(explicitWidth, maxAllowed);
        }

        if (content.Style == TooltipStyle.Simple)
        {
            string displayText = ResolveSimpleTooltipText(content);
            float maxSimple = MathF.Max(120f, MathF.Min(760f, VirtualUiWidth() - 32f));
            return Math.Clamp(MathF.Ceiling(EstimateTextWidth(displayText) + 36f), 120f, maxSimple);
        }

        return OverlayWidth;
    }

    private static TooltipLine? TryGetFirstBodyLine(TooltipContent content)
    {
        if (content.Sections is { Count: > 0 } sections)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                if (sections[i]?.Lines is { Count: > 0 } lines)
                {
                    return lines[0];
                }
            }
        }

        return null;
    }

    private static string ResolveSimpleTooltipText(TooltipContent content)
    {
        string raw = !string.IsNullOrEmpty(content.Title)
            ? content.Title
            : TryGetFirstBodyLine(content)?.Text ?? string.Empty;
        return raw.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
    }

    private void SyncSimpleOverlayVisuals(IUiWindow overlay, TooltipContent content, float screenX, float screenY, bool followCursor)
    {
        if (!overlay.IsOpen)
        {
            return;
        }

        string displayText = ResolveSimpleTooltipText(content);
        string color = !string.IsNullOrWhiteSpace(content.TitleColor)
            ? content.TitleColor
            : TryGetFirstBodyLine(content) is { } firstLine
                ? ResolveLineColor(firstLine)
                : "Colours.White";

        float width = ResolveTooltipWidth(content);
        float labelWidth = MathF.Max(60f, width - 24f);
        const float height = SimpleBarHeight;

        if (overlay.Find<ILabel>("simple_text") is { } label)
        {
            label.Visible = true;
            label.SetSize(labelWidth, 28f);
            label.Text = displayText;
            label.ForegroundColor = color;
        }

        (float placedX, float placedY) = ComputePlacedCoordinates(screenX, screenY, width, height, followCursor);
        lock (_gate)
        {
            _activeOverlayWidth = width;
            _activeOverlayHeight = height;
            _customTooltipPos = (placedX, placedY);
        }

        overlay.SetSize(width, height);
        PlaceOverlay(overlay, placedX, placedY, width, height, allowCachedCentre: false);
        overlay.Visible = true;
    }

    private void SyncRichOverlayVisuals(IUiWindow overlay, TooltipContent content, float screenX, float screenY, bool followCursor)
    {
        if (!overlay.IsOpen)
        {
            return;
        }

        float width = ResolveTooltipWidth(content);
        float labelWidth = MathF.Max(80f, width - 20f);
        bool hasTitle = !string.IsNullOrEmpty(content.Title);
        bool widthChanged = MathF.Abs(_lastRichWidth - width) >= 0.5f;
        bool titleModeChanged = _lastRichHasTitle != hasTitle;

        if (overlay.Find<ILabel>("tooltip_title") is { } titleLabel)
        {
            titleLabel.Visible = hasTitle;
            if (hasTitle)
            {
                if (widthChanged)
                {
                    titleLabel.SetSize(labelWidth, 26f);
                }

                titleLabel.Text = FitTooltipTitle(content.Title, labelWidth);
                titleLabel.ForegroundColor = content.TitleColor ?? GetRarityColor(content.Rarity);
            }
            else
            {
                titleLabel.Text = string.Empty;
            }
        }

        var flattened = new List<(string Text, string Color)>();
        foreach (TooltipSection section in content.Sections)
        {
            if (section.PrependSeparator && flattened.Count > 0 && flattened.Count < MaxOverlayLines)
            {
                flattened.Add(("----------------", "rgb(120, 110, 95)"));
            }

            foreach (TooltipLine line in section.Lines)
            {
                if (flattened.Count >= MaxOverlayLines)
                {
                    break;
                }

                string resolvedColor = ResolveLineColor(line);
                foreach (string wrapped in WrapTooltipLine(line.Text, labelWidth))
                {
                    if (flattened.Count >= MaxOverlayLines)
                    {
                        break;
                    }

                    flattened.Add((wrapped, resolvedColor));
                }
            }
        }

        float firstLineY = hasTitle ? LineTop : 10f;
        for (int i = 0; i < MaxOverlayLines; i++)
        {
            if (overlay.Find<ILabel>($"line_{i}") is { } lineLabel)
            {
                if (widthChanged)
                {
                    lineLabel.SetSize(labelWidth, LineHeight);
                }

                if (titleModeChanged)
                {
                    lineLabel.SetPosition(10f, firstLineY + (i * LineHeight));
                }

                if (i < flattened.Count)
                {
                    lineLabel.Visible = true;
                    lineLabel.Text = flattened[i].Text;
                    lineLabel.ForegroundColor = flattened[i].Color;
                }
                else
                {
                    lineLabel.Visible = false;
                    lineLabel.Text = string.Empty;
                }
            }
        }

        _lastRichWidth = width;
        _lastRichHasTitle = hasTitle;

        float height = flattened.Count == 0
            ? 48f
            : Math.Max(48f, firstLineY + 10f + (flattened.Count * LineHeight));

        (float placedX, float placedY) = ComputePlacedCoordinates(screenX, screenY, width, height, followCursor);
        lock (_gate)
        {
            _activeOverlayWidth = width;
            _activeOverlayHeight = height;
            _customTooltipPos = (placedX, placedY);
        }

        overlay.SetSize(width, height);
        PlaceOverlay(overlay, placedX, placedY, width, height, allowCachedCentre: false);
        overlay.Visible = true;
    }

    private (float X, float Y) ComputePlacedCoordinates(float screenX, float screenY, float width, float height, bool followCursor)
    {
        if (followCursor && TryGetCursorUiPosition(out float cursorUiX, out float cursorUiY))
        {
            return ComputeCursorTooltipPosition(cursorUiX, cursorUiY, width, height);
        }

        return ClampToVirtualViewport(screenX, screenY, width, height);
    }

    private bool TryGetCursorUiPosition(out float uiX, out float uiY)
    {
        uiX = 0f;
        uiY = 0f;
        if (_input is null || !_input.HasObservedMousePosition)
        {
            return false;
        }

        (int mx, int my) = _input.MousePosition;
        if (_camera is not null)
        {
            CameraState cam = _camera.GetState();
            if (cam.ViewportHeight > 0f && cam.TryClientPixelsToVirtualUi(mx, my, out uiX, out uiY))
            {
                return true;
            }
        }

        OverlayState ov = _bridge.OverlayGetState();
        if (ov.DisplayHeight > 0)
        {
            (uiX, uiY) = UiCoordinates.ClientPixelsToVirtualUi(mx, my, ov.DisplayHeight);
            return true;
        }

        return false;
    }

    internal (float X, float Y) ComputeCursorTooltipPosition(float cursorUiX, float cursorUiY, float width, float height)
    {
        const float virtualHeight = CameraState.VirtualUiHeight;
        float virtualWidth = VirtualUiWidth();

        float maxX = Math.Max(0f, virtualWidth - width);
        float maxY = Math.Max(0f, virtualHeight - height);

        float x = cursorUiX + CursorOffsetX;
        if (x + width > virtualWidth)
        {
            x = cursorUiX - CursorOffsetX - width;
        }

        x = Math.Clamp(x, 0f, maxX);

        float y = cursorUiY + CursorOffsetY;
        if (y + height > virtualHeight)
        {
            y = cursorUiY - CursorOffsetY - height;
        }

        y = Math.Clamp(y, 0f, maxY);
        return (x, y);
    }

    // Puts the overlay's top-left corner at (x, y), in the units of IUiControl.Rect. The game takes a root window's
    // SetPosition as an offset from where it centres the window, and that depends on the window's size, so the centred
    // position is measured on every size/content change and reused during smooth cursor-follow moves.
    private void PlaceOverlay(IUiWindow overlay, float x, float y, float width, float height, bool allowCachedCentre)
    {
        float viewWidth = VirtualUiWidth();
        if (allowCachedCentre &&
            _hasCachedCentre &&
            _cachedCentreHandle == overlay.NativeHandle &&
            MathF.Abs(_cachedCentreW - width) < 0.5f &&
            MathF.Abs(_cachedCentreH - height) < 0.5f &&
            MathF.Abs(_cachedCentreViewW - viewWidth) < 0.5f)
        {
            overlay.SetPosition(x - _cachedCentreX, y - _cachedCentreY);
            overlay.UpdateLayout();
            return;
        }

        overlay.SetPosition(0f, 0f);
        overlay.UpdateLayout();
        UiRect centred = overlay.Rect;
        if (centred.Width <= 0f)
        {
            _hasCachedCentre = false;
            if (!_placementMeasureFailed)
            {
                _placementMeasureFailed = true;
                _log?.Invoke("WARN", "tooltips", $"Could not measure the tooltip overlay; placing it at ({x}, {y}), which may be off-screen.");
            }

            overlay.SetPosition(x, y);
            return;
        }

        _placementMeasureFailed = false;
        _cachedCentreHandle = overlay.NativeHandle;
        _cachedCentreW = width;
        _cachedCentreH = height;
        _cachedCentreViewW = viewWidth;
        _cachedCentreX = centred.X;
        _cachedCentreY = centred.Y;
        _hasCachedCentre = true;
        overlay.SetPosition(x - centred.X, y - centred.Y);
    }

    private float VirtualUiWidth()
    {
        CameraState? cam = _camera?.GetState();
        if (cam is { IsValid: true, ViewportWidth: > 0, ViewportHeight: > 0 })
        {
            return CameraState.VirtualUiHeight * (cam.ViewportWidth / cam.ViewportHeight);
        }

        OverlayState ov = _bridge.OverlayGetState();
        if (ov is { DisplayWidth: > 0, DisplayHeight: > 0 })
        {
            return CameraState.VirtualUiHeight * ((float)ov.DisplayWidth / ov.DisplayHeight);
        }

        return CameraState.VirtualUiHeight * (16f / 9f);
    }

    private (float X, float Y) ClampToVirtualViewport(float x, float y, float width, float height)
    {
        const float virtualHeight = CameraState.VirtualUiHeight;
        float virtualWidth = VirtualUiWidth();

        float maxX = Math.Max(0f, virtualWidth - width);
        float maxY = Math.Max(0f, virtualHeight - height);

        float clampedX = x;
        if (clampedX + width > virtualWidth)
        {
            clampedX = x - width - 16f;
        }

        clampedX = Math.Clamp(clampedX, 0f, maxX);

        float clampedY = y;
        if (clampedY + height > virtualHeight)
        {
            clampedY = y - height - 8f;
        }

        clampedY = Math.Clamp(clampedY, 0f, maxY);
        return (clampedX, clampedY);
    }

    private static string ResolveLineColor(TooltipLine line)
    {
        if (!string.IsNullOrWhiteSpace(line.Color))
        {
            return line.Color;
        }

        if (line.RgbaColor != 0)
        {
            uint rgba = line.RgbaColor;
            uint r = (rgba >> 24) & 0xFFu;
            uint g = (rgba >> 16) & 0xFFu;
            uint b = (rgba >> 8) & 0xFFu;
            return string.Create(CultureInfo.InvariantCulture, $"rgb({r}, {g}, {b})");
        }

        return "Colours.White";
    }

    // Fonts.Normal advance widths in UI units, a little on the wide side of what the English 3.29.3d client draws (a
    // 45-character sentence measured 526 units, so about 11.7 a character; 24 W's did not fit in 560). Characters
    // outside ASCII were not measured and count as the widest one. A Label wraps text that is too wide by itself and
    // the extra rows then cover the next line, so erring wide is the safe side.
    // shortcut: a table, not the game's font metrics; upgrade if the shim ever exposes text measuring.
    private static float CharWidth(char c) => c switch
    {
        'W' or 'M' or '@' or '%' => 26f,
        'm' or 'w' => 22f,
        >= 'A' and <= 'Z' => 16f,
        'i' or 'l' or 'j' or 'I' or '.' or ',' or ';' or ':' or '\'' or '!' or '|' => 7f,
        ' ' or 't' or 'f' or 'r' or '(' or ')' or '[' or ']' => 11f,
        > '\u007F' => 26f,
        _ => 15f,
    };

    internal static float EstimateTextWidth(string text)
    {
        float width = 0f;
        foreach (char c in text)
        {
            width += CharWidth(c);
        }

        return width;
    }

    // The length of the longest prefix of text whose estimated width is at most maxWidth, never ending between the
    // two halves of a surrogate pair.
    private static int FittingLength(ReadOnlySpan<char> text, float maxWidth)
    {
        int length = 0;
        float width = 0f;
        while (length < text.Length && width + CharWidth(text[length]) <= maxWidth)
        {
            width += CharWidth(text[length]);
            length++;
        }

        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return length;
    }

    internal static string FitTooltipTitle(string? title, float maxWidth)
    {
        // Fonts.NormalSC renders lower case as wider small capitals.
        const float smallCapsScale = 1.25f;
        if (string.IsNullOrEmpty(title) || EstimateTextWidth(title) * smallCapsScale <= maxWidth)
        {
            return title ?? string.Empty;
        }

        int length = FittingLength(title, (maxWidth / smallCapsScale) - EstimateTextWidth("..."));
        return title[..length].TrimEnd() + "...";
    }

    internal static IEnumerable<string> WrapTooltipLine(string? text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield return string.Empty;
            yield break;
        }

        string[] explicitLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (string rawLine in explicitLines)
        {
            // Trailing whitespace draws nothing; kept, it could wrap into a blank row.
            string line = rawLine.TrimEnd();
            int pos = 0;
            while (true)
            {
                // Each row only measures what it takes, so a very long line costs its rows, not rows x its length.
                ReadOnlySpan<char> rest = line.AsSpan(pos);
                int fit = FittingLength(rest, maxWidth);
                if (fit == rest.Length)
                {
                    yield return line[pos..];
                    break;
                }

                // At least one character (or surrogate pair) so the loop always advances.
                if (fit == 0)
                {
                    fit = char.IsHighSurrogate(rest[0]) && rest.Length > 1 ? 2 : 1;
                }

                // Break at the last space that fits, unless only whitespace comes before it (indentation).
                int breakAt = rest[..Math.Min(fit + 1, rest.Length)].LastIndexOf(' ');
                int take = breakAt > 0 && !rest[..breakAt].IsWhiteSpace() ? breakAt : fit;
                if (!rest[..take].IsWhiteSpace())
                {
                    yield return rest[..take].TrimEnd().ToString();
                }

                // Indentation wider than the label is dropped rather than drawn as a blank row; take is at least
                // one, so this always moves on, whatever kind of whitespace it is.
                pos += take;
                while (pos < line.Length && char.IsWhiteSpace(line[pos]))
                {
                    pos++;
                }

                if (pos == line.Length)
                {
                    // The last row was a single over-wide character; the line ends with it (it never ends in spaces).
                    break;
                }
            }
        }
    }

    private void TeardownOverlay()
    {
        TeardownSingleOverlay(ref _overlayWindow, ref _overlayParentHandle);
        TeardownSingleOverlay(ref _simpleOverlayWindow, ref _simpleOverlayParentHandle);
        _hasCachedCentre = false;
    }

    private void TeardownSingleOverlay(ref IUiWindow? slot, ref nint parentHandleSlot)
    {
        if (slot is { IsOpen: true } win)
        {
            nint liveHud = _bridge.GetInGameUiHandle();
            nint liveRoot = _bridge.GetNativeUiRoot();
            bool stillLive = parentHandleSlot == nint.Zero
                || parentHandleSlot == liveHud
                || parentHandleSlot == liveRoot;
            if (!stillLive && win is UiWindowNode node)
            {
                ScreensService.ForgetNativeWindow(node);
            }
            else
            {
                win.Close();
            }
        }

        slot = null;
        parentHandleSlot = nint.Zero;
    }

    private static string GetRarityColor(ItemRarity rarity) => rarity switch
    {
        ItemRarity.Magic => "rgb(136, 136, 255)",
        ItemRarity.Rare => "rgb(255, 255, 119)",
        ItemRarity.Unique => "rgb(175, 96, 37)",
        _ => "Colours.White",
    };

    internal static string BuildTooltipOverlayUi()
    {
        var sb = new StringBuilder();
        // The game's .ui parser needs the <DEFINITIONS> line (not at byte 0), a semicolon after every property and
        // unquoted ids; without them it throws while loading the window.
        sb.AppendLine("// NativeMods custom tooltip");
        sb.AppendLine("<DEFINITIONS>");
        sb.AppendLine();
        sb.AppendLine("begin Frame");
        sb.AppendLine("  id = nativemods_custom_tooltip;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  size = {OverlayWidth}, 120;");
        sb.AppendLine("  background_colour = argb( 242, 14, 14, 18 );");
        sb.AppendLine("  pixel_border_colour = argb( 230, 155, 130, 88 );");
        sb.AppendLine("  mouse_enabled = false;");
        sb.AppendLine("  visible = false;");
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = tooltip_title;");
        sb.AppendLine("    location = 10, 8;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    size = {LabelWidth}, 26;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine("    font = Fonts.NormalSC;");
        sb.AppendLine("    foreground_colour = rgb( 255, 224, 130 );");
        sb.AppendLine("    mouse_enabled = false;");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        for (int i = 0; i < MaxOverlayLines; i++)
        {
            float y = LineTop + (i * LineHeight);
            sb.AppendLine("  begin Label");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    id = line_{i};");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    location = 10, {y};");
            sb.AppendLine(CultureInfo.InvariantCulture, $"    size = {LabelWidth}, {LineHeight};");
            sb.AppendLine("    auto_size = false;");
            sb.AppendLine("    text_align = MiddleLeft;");
            sb.AppendLine("    font = Fonts.Normal;");
            sb.AppendLine("    foreground_colour = rgb( 232, 230, 224 );");
            sb.AppendLine("    mouse_enabled = false;");
            sb.AppendLine("    visible = false;");
            sb.AppendLine("    text = \"\";");
            sb.AppendLine("  end");
        }

        sb.AppendLine("end");
        return sb.ToString();
    }

    internal static string BuildSimpleTooltipOverlayUi()
    {
        var sb = new StringBuilder();
        sb.AppendLine("// NativeMods simple HUD tooltip");
        sb.AppendLine("<DEFINITIONS>");
        sb.AppendLine();
        sb.AppendLine("begin Frame");
        sb.AppendLine("  id = nativemods_simple_tooltip;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  size = 320, {SimpleBarHeight};");
        sb.AppendLine("  background_colour = argb( 236, 0, 0, 0 );");
        sb.AppendLine("  mouse_enabled = false;");
        sb.AppendLine("  visible = false;");
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = simple_text;");
        sb.AppendLine("    location = 12, 6;");
        sb.AppendLine("    size = 296, 28;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleCenter;");
        sb.AppendLine("    font = Fonts.Normal;");
        sb.AppendLine("    foreground_colour = Colours.White;");
        sb.AppendLine("    mouse_enabled = false;");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        sb.AppendLine("end");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hover.HoverChanged -= HandleHoverChanged;
        _nativeTooltipSub.Dispose();
        TeardownOverlay();
        _overlayRegistration.Dispose();
        _simpleOverlayRegistration.Dispose();

        lock (_gate)
        {
            _augmenters.Clear();
            _attachedTooltips.Clear();
            _activeCustomTooltip = null;
            _activeTooltipOwnerModId = null;
            _activeAttachedEntryId = 0;
            _followCursorActive = false;
        }
    }
}
