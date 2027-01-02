using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Host implementation of <see cref="IStashTabViewService"/> that renders composable dynamic
/// custom-currency / slotted stash tab views over vanilla normal, premium, or quad backing tabs
/// using procedural copyright-safe dark-fantasy chrome and <see cref="OverlayService"/> textures.
/// </summary>
public sealed class StashTabViewService : IStashTabViewService, IDisposable
{
    internal const string TextureOwnerKey = "lece.stash_tab_views";
    private const int MaxCachedIcons = 128;

    // Calibrated interior grid margins of PoE's StashPanel in 1600-high virtual UI space,
    // leaving the top tab strip and bottom search bar uncovered. Views can override any edge
    // via StashTabViewDefinition.GridInset*.
    internal const float DefaultGridInsetLeftVirtual = 18f;
    internal const float DefaultGridInsetRightVirtual = 22f;
    internal const float DefaultGridInsetTopVirtual = 205f;
    internal const float DefaultGridInsetBottomVirtual = 328f;
    private const int BackgroundTexSize = 256;

    private const float HeaderBarHeightVirtual = 44f;
    private const float GroupHeaderHeightVirtual = 30f;
    private const float GroupGapVirtual = 16f;
    private const float ContentPaddingVirtual = 18f;
    private const float MinSocketSizeVirtual = 28f;
    private const float MaxSocketSizeVirtual = 160f;

    private sealed class ViewEntry
    {
        public required string Key { get; init; }
        public required StashTabViewDefinition Definition { get; init; }
        public required long Sequence { get; init; }
        public bool AffinityEnabled { get; set; }
        public IDisposable? AffinityRouteSub { get; set; }
    }

    private sealed record SlotEntry(
        string Id,
        string ViewKey,
        long Sequence,
        StashTabSlotRegistration Registration);

    private readonly record struct PendingForwardedClick(uint ButtonCode, int TargetX, int TargetY);

    private readonly IScreensService _screens;
    private readonly IInventoryService _inventory;
    private readonly IStashAffinityService _stashAffinity;
    private readonly ICameraService _camera;
    private readonly OverlayService _overlay;
    private readonly IDatTableService? _datTables;
    private readonly Action<string, string, string>? _log;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ViewEntry> _views = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _affinityOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SlotEntry> _slots = [];
    private readonly HashSet<string> _loadedTexturePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UiItemArt?> _artCache = new(StringComparer.OrdinalIgnoreCase);

    private long _nextSequence;
    private int _passThroughFrames;
    private PendingForwardedClick? _pendingClick;
    private OverlayTextureHandle _backgroundTexture;
    private bool _backgroundAttempted;
    private OverlayFontHandle _serifFont;
    private bool _fontAttempted;
    private bool _disposed;

    /// <summary>Creates a new <see cref="StashTabViewService"/>.</summary>
    public StashTabViewService(
        IScreensService screens,
        IInventoryService inventory,
        IStashAffinityService stashAffinity,
        ICameraService camera,
        OverlayService overlay,
        IDatTableService? datTables = null,
        Action<string, string, string>? log = null)
    {
        _screens = screens ?? throw new ArgumentNullException(nameof(screens));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _stashAffinity = stashAffinity ?? throw new ArgumentNullException(nameof(stashAffinity));
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _datTables = datTables;
        _log = log;
    }

    /// <summary>Returns the count of explicitly registered views.</summary>
    public int ViewCount
    {
        get { lock (_gate) { return _views.Count; } }
    }

    /// <summary>Returns the count of registered slots across all views.</summary>
    public int SlotCount
    {
        get { lock (_gate) { return _slots.Count; } }
    }

    /// <inheritdoc/>
    public IDisposable RegisterView(StashTabViewDefinition view)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentException.ThrowIfNullOrWhiteSpace(view.Key);

        string key = view.Key.Trim();
        long seq = Interlocked.Increment(ref _nextSequence);
        var entry = new ViewEntry
        {
            Key = key,
            Definition = view with { Key = key },
            Sequence = seq,
            AffinityEnabled = view.AffinityEnabled,
        };

        bool registerAffinity = view.AutoRegisterAffinityRoute;
        lock (_gate)
        {
            if (_views.ContainsKey(key))
            {
                throw new InvalidOperationException($"Stash tab view '{key}' is already registered.");
            }

            if (_affinityOverrides.TryGetValue(key, out bool existingAffinity))
            {
                entry.AffinityEnabled = existingAffinity;
            }

            _views[key] = entry;
        }

        if (registerAffinity)
        {
            try
            {
                string routeId = $"lece.stash_tab_view.{key}";
                IDisposable routeSub = _stashAffinity.RegisterRoute(
                    routeId,
                    ctx => EvaluateAutoAffinityRoute(key, ctx),
                    view.AffinityRoutePriority);

                bool stillActive;
                lock (_gate)
                {
                    stillActive = !_disposed && _views.TryGetValue(key, out ViewEntry? current) && current.Sequence == seq;
                    if (stillActive)
                    {
                        entry.AffinityRouteSub = routeSub;
                    }
                }

                if (!stillActive)
                {
                    routeSub.Dispose();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", "StashTabViews", $"Failed to register auto affinity route for '{key}': {ex.Message}");
            }
        }

        return new ActionDisposable(() =>
        {
            IDisposable? toDispose = null;
            lock (_gate)
            {
                if (_views.TryGetValue(key, out ViewEntry? current) && current.Sequence == seq)
                {
                    _views.Remove(key);
                    toDispose = current.AffinityRouteSub;
                }
            }

            toDispose?.Dispose();
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterSlot(StashTabSlotRegistration slot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentException.ThrowIfNullOrWhiteSpace(slot.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(slot.ViewKey);

        if (string.IsNullOrWhiteSpace(slot.BaseItemTypeId) &&
            string.IsNullOrWhiteSpace(slot.MetadataPrefix) &&
            slot.Matcher is null)
        {
            throw new ArgumentException(
                $"Slot '{slot.Id}' must specify at least one of BaseItemTypeId, MetadataPrefix, or Matcher.",
                nameof(slot));
        }

        string id = slot.Id.Trim();
        string viewKey = slot.ViewKey.Trim();
        long seq = Interlocked.Increment(ref _nextSequence);
        var normalized = slot with
        {
            Id = id,
            ViewKey = viewKey,
            BaseItemTypeId = string.IsNullOrWhiteSpace(slot.BaseItemTypeId) ? null : slot.BaseItemTypeId.Trim(),
            MetadataPrefix = string.IsNullOrWhiteSpace(slot.MetadataPrefix) ? null : slot.MetadataPrefix.Trim(),
            Group = string.IsNullOrWhiteSpace(slot.Group) ? null : slot.Group.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(slot.DisplayName) ? null : slot.DisplayName.Trim(),
            IconPath = string.IsNullOrWhiteSpace(slot.IconPath) ? null : slot.IconPath.Trim(),
        };

        lock (_gate)
        {
            if (_slots.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Stash tab view slot '{id}' is already registered.");
            }

            _slots.Add(new SlotEntry(id, viewKey, seq, normalized));
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _slots.RemoveAll(s => s.Sequence == seq);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterSlots(IEnumerable<StashTabSlotRegistration> slots)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var handles = new List<IDisposable>();
        try
        {
            foreach (StashTabSlotRegistration slot in slots)
            {
                handles.Add(RegisterSlot(slot));
            }
        }
        catch
        {
            for (int i = handles.Count - 1; i >= 0; i--)
            {
                handles[i].Dispose();
            }

            throw;
        }

        return new ActionDisposable(() =>
        {
            for (int i = handles.Count - 1; i >= 0; i--)
            {
                handles[i].Dispose();
            }
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<StashTabViewDefinition> GetRegisteredViews()
    {
        lock (_gate)
        {
            return [.. _views.Values.OrderBy(v => v.Sequence).Select(v => v.Definition)];
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<StashTabSlotRegistration> GetRegisteredSlots(string viewKey)
    {
        if (string.IsNullOrWhiteSpace(viewKey))
        {
            return [];
        }

        string trimmed = viewKey.Trim();
        lock (_gate)
        {
            return
            [
                .. _slots
                    .Where(s => string.Equals(s.ViewKey, trimmed, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.Registration.Order)
                    .ThenBy(s => s.Sequence)
                    .Select(s => s.Registration),
            ];
        }
    }

    /// <inheritdoc/>
    public StashTabViewDefinition? FindMatchingView(StashTabInfo? tab)
    {
        if (tab is null)
        {
            return null;
        }

        ViewEntry[] snapshot;
        lock (_gate)
        {
            if (_views.Count == 0)
            {
                return null;
            }

            snapshot = [.. _views.Values.OrderBy(v => v.Sequence)];
        }

        foreach (ViewEntry entry in snapshot)
        {
            if (MatchesTab(entry.Definition, tab))
            {
                return entry.Definition;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public bool IsAffinityEnabled(string viewKey)
    {
        if (string.IsNullOrWhiteSpace(viewKey))
        {
            return false;
        }

        string trimmed = viewKey.Trim();
        lock (_gate)
        {
            if (_views.TryGetValue(trimmed, out ViewEntry? entry))
            {
                return entry.AffinityEnabled;
            }

            return _affinityOverrides.TryGetValue(trimmed, out bool enabled) && enabled;
        }
    }

    /// <inheritdoc/>
    public void SetAffinityEnabled(string viewKey, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(viewKey))
        {
            return;
        }

        string trimmed = viewKey.Trim();
        Action<bool>? callback = null;
        bool changed = false;

        lock (_gate)
        {
            _affinityOverrides[trimmed] = enabled;
            if (_views.TryGetValue(trimmed, out ViewEntry? entry))
            {
                changed = entry.AffinityEnabled != enabled;
                entry.AffinityEnabled = enabled;
                if (changed)
                {
                    callback = entry.Definition.OnAffinityToggled;
                }
            }
        }

        if (changed && callback is not null)
        {
            try
            {
                callback(enabled);
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", "StashTabViews", $"OnAffinityToggled failed for '{trimmed}': {ex.Message}");
            }
        }
    }

    /// <inheritdoc/>
    public StashTabViewLayout? BuildLayout(
        string viewKey,
        float panelWidth,
        float panelHeight,
        IReadOnlyList<HoveredItemInfo>? items = null)
    {
        if (string.IsNullOrWhiteSpace(viewKey))
        {
            return null;
        }

        string trimmed = viewKey.Trim();
        StashTabViewDefinition? viewDef;
        SlotEntry[] orderedSlots;
        lock (_gate)
        {
            viewDef = _views.TryGetValue(trimmed, out ViewEntry? entry) ? entry.Definition : null;
            orderedSlots =
            [
                .. _slots
                    .Where(s => string.Equals(s.ViewKey, trimmed, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.Registration.Order)
                    .ThenBy(s => s.Sequence),
            ];
        }

        if (orderedSlots.Length == 0)
        {
            return null;
        }

        float safeWidth = float.IsFinite(panelWidth) && panelWidth > 0f ? panelWidth : 800f;
        float safeHeight = float.IsFinite(panelHeight) && panelHeight > 0f ? panelHeight : 800f;
        float socketSize = viewDef is not null && float.IsFinite(viewDef.SocketSize)
            ? Math.Clamp(viewDef.SocketSize, MinSocketSizeVirtual, MaxSocketSizeVirtual)
            : 72f;
        float padding = viewDef is not null && float.IsFinite(viewDef.SocketPadding)
            ? Math.Clamp(viewDef.SocketPadding, 2f, 40f)
            : 10f;
        bool showHeader = viewDef?.ShowHeader ?? true;
        float headerHeight = showHeader ? HeaderBarHeightVirtual : 0f;
        StashTabViewHorizontalAlignment hAlign = viewDef?.HorizontalAlignment ?? StashTabViewHorizontalAlignment.Center;
        StashTabViewVerticalAlignment vAlign = viewDef?.VerticalAlignment ?? StashTabViewVerticalAlignment.Top;

        float usableWidth = Math.Max(socketSize, safeWidth - (ContentPaddingVirtual * 2f));
        int autoColumns = Math.Max(1, (int)MathF.Floor((usableWidth + padding) / (socketSize + padding)));
        int columns = viewDef is { Columns: > 0 } ? Math.Min(viewDef.Columns, Math.Max(1, autoColumns)) : autoColumns;

        // Assign items to their first matching slot (single-pass so stacks never double-count).
        IReadOnlyList<HoveredItemInfo> sourceItems = items ?? [];
        var slotItemBuckets = new List<HoveredItemInfo>[orderedSlots.Length];
        for (int i = 0; i < orderedSlots.Length; i++)
        {
            slotItemBuckets[i] = [];
        }

        var unmatched = new List<HoveredItemInfo>();
        foreach (HoveredItemInfo item in sourceItems)
        {
            int matchedIndex = -1;
            for (int i = 0; i < orderedSlots.Length; i++)
            {
                if (MatchesSlot(orderedSlots[i].Registration, item))
                {
                    matchedIndex = i;
                    break;
                }
            }

            if (matchedIndex >= 0)
            {
                slotItemBuckets[matchedIndex].Add(item);
            }
            else
            {
                unmatched.Add(item);
            }
        }

        // Preserve first-seen group order while keeping slots ordered by (Order, Sequence) inside each group.
        var groupOrder = new List<string?>();
        var groupMap = new Dictionary<string, List<(int Index, SlotEntry Entry)>>(StringComparer.OrdinalIgnoreCase);
        var ungrouped = new List<(int Index, SlotEntry Entry)>();

        for (int i = 0; i < orderedSlots.Length; i++)
        {
            SlotEntry se = orderedSlots[i];
            if (se.Registration.Group is null)
            {
                if (ungrouped.Count == 0)
                {
                    groupOrder.Add(null);
                }

                ungrouped.Add((i, se));
            }
            else
            {
                if (!groupMap.TryGetValue(se.Registration.Group, out List<(int, SlotEntry)>? bucket))
                {
                    bucket = [];
                    groupMap[se.Registration.Group] = bucket;
                    groupOrder.Add(se.Registration.Group);
                }

                bucket.Add((i, se));
            }
        }

        // Compute total content block height first so VerticalAlignment (Top/Center/Bottom) works accurately.
        float totalGroupsHeight = 0f;
        for (int gi = 0; gi < groupOrder.Count; gi++)
        {
            string? label = groupOrder[gi];
            List<(int Index, SlotEntry Entry)> bucket = label is null ? ungrouped : groupMap[label];
            if (!string.IsNullOrEmpty(label))
            {
                totalGroupsHeight += GroupHeaderHeightVirtual;
            }

            int rowCount = (bucket.Count + columns - 1) / columns;
            totalGroupsHeight += (rowCount * socketSize) + (Math.Max(0, rowCount - 1) * padding);
            if (gi + 1 < groupOrder.Count)
            {
                totalGroupsHeight += GroupGapVirtual;
            }
        }

        float availableBodyHeight = Math.Max(0f, safeHeight - headerHeight - (ContentPaddingVirtual * 2f));
        float extraY = Math.Max(0f, availableBodyHeight - totalGroupsHeight);
        float verticalOffset = vAlign switch
        {
            StashTabViewVerticalAlignment.Center => extraY * 0.5f,
            StashTabViewVerticalAlignment.Bottom => extraY,
            _ => 0f,
        };

        float cursorY = headerHeight + ContentPaddingVirtual + verticalOffset;
        var groups = new List<StashTabViewGroupLayout>(groupOrder.Count);
        var allSlots = new List<StashTabViewSlotState>(orderedSlots.Length);

        for (int gi = 0; gi < groupOrder.Count; gi++)
        {
            string? label = groupOrder[gi];
            List<(int Index, SlotEntry Entry)> bucket = label is null ? ungrouped : groupMap[label];
            float groupHeaderY = cursorY;
            if (!string.IsNullOrEmpty(label))
            {
                cursorY += GroupHeaderHeightVirtual;
            }

            int usedCols = Math.Min(columns, bucket.Count);
            float groupGridWidth = (usedCols * socketSize) + (Math.Max(0, usedCols - 1) * padding);
            float startX = hAlign switch
            {
                StashTabViewHorizontalAlignment.Left => ContentPaddingVirtual,
                StashTabViewHorizontalAlignment.Right => Math.Max(ContentPaddingVirtual, safeWidth - ContentPaddingVirtual - groupGridWidth),
                _ => Math.Max(ContentPaddingVirtual, (safeWidth - groupGridWidth) * 0.5f),
            };

            var groupSlots = new List<StashTabViewSlotState>(bucket.Count);
            for (int localIdx = 0; localIdx < bucket.Count; localIdx++)
            {
                (int slotIdx, SlotEntry entry) = bucket[localIdx];
                int col = localIdx % columns;
                int row = localIdx / columns;
                float x = startX + (col * (socketSize + padding));
                float y = cursorY + (row * (socketSize + padding));

                List<HoveredItemInfo> matchedItems = slotItemBuckets[slotIdx];
                ulong totalStack = 0;
                foreach (HoveredItemInfo mi in matchedItems)
                {
                    totalStack += mi.StackSize == 0 ? 1u : mi.StackSize;
                }

                uint clampedStack = totalStack > uint.MaxValue ? uint.MaxValue : (uint)totalStack;
                (string iconPath, string resolvedLabel) = ResolveSlotVisuals(entry.Registration);
                var state = new StashTabViewSlotState(
                    Registration: entry.Registration,
                    GroupIndex: gi,
                    Column: col,
                    Row: row,
                    X: x,
                    Y: y,
                    Width: socketSize,
                    Height: socketSize,
                    IsOccupied: matchedItems.Count > 0,
                    TotalStackSize: clampedStack,
                    MatchingItems: matchedItems,
                    ResolvedIconPath: iconPath,
                    ResolvedLabel: resolvedLabel);

                groupSlots.Add(state);
                allSlots.Add(state);
            }

            int rowCount = (bucket.Count + columns - 1) / columns;
            cursorY += (rowCount * socketSize) + (Math.Max(0, rowCount - 1) * padding);
            if (gi + 1 < groupOrder.Count)
            {
                cursorY += GroupGapVirtual;
            }

            groups.Add(new StashTabViewGroupLayout(label, groupHeaderY, groupSlots));
        }

        cursorY += ContentPaddingVirtual;

        return new StashTabViewLayout(
            ViewKey: trimmed,
            Title: viewDef?.Title ?? trimmed,
            Columns: columns,
            ContentWidth: safeWidth,
            ContentHeight: cursorY,
            HeaderHeight: headerHeight,
            Groups: groups,
            Slots: allSlots,
            UnmatchedItems: unmatched);
    }

    /// <inheritdoc/>
    public StashTabViewSlotState? HitTestSlot(StashTabViewLayout layout, float localX, float localY)
    {
        ArgumentNullException.ThrowIfNull(layout);
        foreach (StashTabViewSlotState slot in layout.Slots)
        {
            if (localX >= slot.X && localX <= slot.X + slot.Width &&
                localY >= slot.Y && localY <= slot.Y + slot.Height)
            {
                return slot;
            }
        }

        return null;
    }

    /// <summary>Invalidates cached item art metadata and overlay textures when an asset reloads.</summary>
    public void HandleAssetInvalidated(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return;
        }

        string norm = virtualPath.Replace('\\', '/').TrimStart('/');
        lock (_gate)
        {
            _loadedTexturePaths.Remove(norm);
        }
    }

    /// <summary>Renders the active dynamic stash tab view, if the stash is open on a matching backing tab.</summary>
    public void RenderOverlay(IOverlayDraw ui)
    {
        if (_disposed || !ui.State.IsInitialized)
        {
            return;
        }

        // Dispatch any queued synthetic click onto the backing tab during a NoMouseInputs pass-through frame.
        PendingForwardedClick? pendingToSend = null;
        bool passThrough = false;
        lock (_gate)
        {
            if (_passThroughFrames > 0)
            {
                passThrough = true;
                _passThroughFrames--;
                if (_pendingClick.HasValue && _passThroughFrames == 1)
                {
                    pendingToSend = _pendingClick;
                    _pendingClick = null;
                }
            }
        }

        if (pendingToSend.HasValue)
        {
            PendingForwardedClick click = pendingToSend.Value;
            _overlay.SendSyntheticInput(OverlaySyntheticInputKind.MouseMove, 0, click.TargetX, click.TargetY);
            _overlay.SendSyntheticInput(OverlaySyntheticInputKind.MouseClick, click.ButtonCode, click.TargetX, click.TargetY);
        }

        if (!_screens.IsPanelOpen(GamePanel.Stash))
        {
            return;
        }

        StashTabInfo? activeTab = _screens.ActiveStashTab;
        StashTabViewDefinition? viewDef = FindMatchingView(activeTab);
        if (viewDef is null || activeTab is null)
        {
            return;
        }

        IUiControl? stashControl = _screens.GetPanelControl(GamePanel.Stash);
        if (stashControl is not { Visible: true, Rect: { Width: > 0, Height: > 0 } stashRect })
        {
            return;
        }

        UiRect viewRectVirtual = ComputeGridRectVirtual(stashRect, viewDef);
        if (viewRectVirtual.Width <= 10f || viewRectVirtual.Height <= 10f)
        {
            return;
        }

        uint invId = viewDef.InventoryId ?? activeTab.Id;
        IReadOnlyList<HoveredItemInfo> items = invId != 0 ? _inventory.GetInventoryItems(invId) : [];
        StashTabViewLayout? layout = BuildLayout(viewDef.Key, viewRectVirtual.Width, viewRectVirtual.Height, items);
        if (layout is null)
        {
            return;
        }

        if (!TryMapVirtualToPixels(
                viewRectVirtual,
                _camera.GetState(),
                ui.State.DisplayWidth,
                ui.State.DisplayHeight,
                out float px,
                out float py,
                out float pw,
                out float ph,
                out float scaleX,
                out float scaleY))
        {
            return;
        }

        StashTabViewTheme theme = viewDef.Theme ?? StashTabViewTheme.DarkFantasy;

        OverlayWindowFlags windowFlags =
            OverlayWindowFlags.NoTitleBar |
            OverlayWindowFlags.NoResize |
            OverlayWindowFlags.NoMove |
            OverlayWindowFlags.NoCollapse |
            OverlayWindowFlags.NoSavedSettings |
            OverlayWindowFlags.NoScrollbar |
            OverlayWindowFlags.NoFocusOnAppearing |
            OverlayWindowFlags.NoBringToFrontOnFocus;

        if (passThrough)
        {
            windowFlags |= OverlayWindowFlags.NoMouseInputs;
        }

        ui.SetNextWindowPos(px, py, OverlayCond.Always);
        ui.SetNextWindowSize(pw, ph, OverlayCond.Always);
        ui.PushStyleColor(OverlayStyleColor.WindowBg, theme.HeaderBackground);
        ui.PushStyleColor(OverlayStyleColor.Border, theme.BorderOuter);
        ui.PushStyleVar(OverlayStyleVar.WindowPadding, 0f, 0f);
        ui.PushStyleVar(OverlayStyleVar.WindowBorderSize, 1f);
        ui.PushStyleVar(OverlayStyleVar.WindowRounding, 0f);

        OverlayFontHandle serif = TryGetSerifFont();
        bool pushedFont = false;
        if (serif.IsValid)
        {
            ui.PushFont(serif, Math.Clamp(16f * scaleY, 12f, 22f));
            pushedFont = true;
        }

        try
        {
            ui.BeginWindow($"##lece_stash_tab_view_{viewDef.Key}", windowFlags);
            try
            {
                float headerHeightPx = layout.HeaderHeight * scaleY;
                if (viewDef.ShowHeader && headerHeightPx >= 20f)
                {
                    RenderHeader(ui, viewDef, layout, theme, pw, headerHeightPx, scaleX);
                }

                float canvasHeightPx = Math.Max(1f, ph - headerHeightPx);
                OverlayCanvasInput input = ui.BeginCanvas(
                    $"##lece_stash_canvas_{viewDef.Key}",
                    pw,
                    canvasHeightPx,
                    theme.PanelBackground);
                try
                {
                    RenderCanvasContent(
                        ui,
                        viewDef,
                        activeTab,
                        stashControl,
                        stashRect,
                        invId,
                        layout,
                        theme,
                        input,
                        px,
                        py,
                        pw,
                        canvasHeightPx,
                        headerHeightPx,
                        scaleX,
                        scaleY);
                }
                finally
                {
                    ui.EndCanvas();
                }
            }
            finally
            {
                ui.EndWindow();
            }
        }
        finally
        {
            if (pushedFont)
            {
                ui.PopFont();
            }

            ui.PopStyleVar(3);
            ui.PopStyleColor(2);
        }
    }

    private void RenderHeader(
        IOverlayDraw ui,
        StashTabViewDefinition viewDef,
        StashTabViewLayout layout,
        StashTabViewTheme theme,
        float widthPx,
        float headerHeightPx,
        float scaleX)
    {
        float padX = Math.Max(10f, 16f * scaleX);
        ui.SetCursorPosX(padX);
        ui.SetCursorPosY(Math.Max(2f, (headerHeightPx - 18f) * 0.5f));
        string title = string.IsNullOrWhiteSpace(layout.Title) ? viewDef.Key : layout.Title;
        ui.TextColored(theme.TitleText, title);

        bool affinity = IsAffinityEnabled(viewDef.Key);
        float toggleWidthPx = Math.Max(118f, 152f * scaleX);
        float rightMarginPx = Math.Max(12f, 18f * scaleX);
        if (widthPx > toggleWidthPx + rightMarginPx + 80f)
        {
            ui.SameLine();
            ui.SetCursorPosX(widthPx - toggleWidthPx - rightMarginPx);
            ui.SetCursorPosY(Math.Max(1f, (headerHeightPx - 20f) * 0.5f));
            if (ui.Checkbox($"Affinity##{viewDef.Key}", ref affinity))
            {
                SetAffinityEnabled(viewDef.Key, affinity);
            }
        }
    }

    private void RenderCanvasContent(
        IOverlayDraw ui,
        StashTabViewDefinition viewDef,
        StashTabInfo activeTab,
        IUiControl stashControl,
        UiRect stashRect,
        uint inventoryId,
        StashTabViewLayout layout,
        StashTabViewTheme theme,
        OverlayCanvasInput input,
        float panelScreenX,
        float panelScreenY,
        float widthPx,
        float heightPx,
        float headerHeightPx,
        float scaleX,
        float scaleY)
    {
        float yOffsetPx = headerHeightPx;
        float invScaleX = scaleX > 0f ? 1f / scaleX : 1f;
        float invScaleY = scaleY > 0f ? 1f / scaleY : 1f;

        // Subtle engraved slate-teal stone background image (procedural, zero copyrighted assets)
        // with vertical gradient fallback when textures are unavailable.
        OverlayTextureHandle bgTex = viewDef.ShowBackgroundPattern ? TryGetBackgroundTexture() : default;
        if (bgTex.IsValid)
        {
            ui.CanvasImage(bgTex, 0f, 0f, widthPx, heightPx, theme.BackgroundTextureTint);
        }
        else
        {
            const int bands = 6;
            float bandH = heightPx / bands;
            for (int b = 0; b < bands; b++)
            {
                float t = bands > 1 ? b / (float)(bands - 1) : 0f;
                uint bandColor = LerpAbgr(theme.PanelBackground, theme.PanelBackgroundBottom, t);
                ui.CanvasRect(0f, b * bandH, widthPx, (b + 1) * bandH + 0.5f, bandColor, filled: true);
            }
        }

        // Tarnished bronze header divider rule right at top of canvas.
        if (viewDef.ShowHeader)
        {
            ui.CanvasLine(0f, 0.5f, widthPx, 0.5f, theme.AccentGold, 1.5f);
            ui.CanvasLine(0f, 2f, widthPx, 2f, theme.BorderInner, 1f);
        }

        // Inner recessed iron border and antique corner flourishes.
        ui.CanvasRect(3f, 3f, widthPx - 3f, heightPx - 3f, theme.BorderInner, filled: false, thickness: 1f);
        if (viewDef.ShowCornerFlourishes)
        {
            DrawCornerFlourishes(ui, 4f, 4f, widthPx - 4f, heightPx - 4f, Math.Clamp(Math.Min(widthPx, heightPx) * 0.045f, 12f, 24f), theme.CornerFlourish, 1.5f);
        }

        // Centered antique-gold group section headers with flanking divider rules.
        foreach (StashTabViewGroupLayout group in layout.Groups)
        {
            if (string.IsNullOrEmpty(group.Label))
            {
                continue;
            }

            float gy = (group.HeaderY * scaleY) - yOffsetPx;
            float gx = ContentPaddingVirtual * scaleX;
            float gr = widthPx - gx;
            float lineY = gy + (GroupHeaderHeightVirtual * scaleY) - 6f;

            ui.CanvasText(gx + 3f, gy + 2f, theme.StackShadow, group.Label);
            ui.CanvasText(gx + 2f, gy + 1f, theme.GroupText, group.Label);
            ui.CanvasLine(gx, lineY, gr, lineY, theme.GroupLine, 1f);
            if (viewDef.ShowCornerFlourishes)
            {
                ui.CanvasCircle(gx, lineY, 2f, theme.AccentGold, filled: true);
                ui.CanvasCircle(gr, lineY, 2f, theme.AccentGold, filled: true);
            }
        }

        // Hit-test hover & clicks in view-local virtual UI units.
        StashTabViewSlotState? hovered = input.IsHovered
            ? HitTestSlot(layout, input.MouseX * invScaleX, (input.MouseY + yOffsetPx) * invScaleY)
            : null;

        foreach (StashTabViewSlotState slot in layout.Slots)
        {
            if (!slot.IsOccupied && !viewDef.ShowEmptySockets)
            {
                continue;
            }

            float x0 = slot.X * scaleX;
            float y0 = (slot.Y * scaleY) - yOffsetPx;
            float x1 = x0 + (slot.Width * scaleX);
            float y1 = y0 + (slot.Height * scaleY);
            bool isHovered = hovered is not null && string.Equals(hovered.Registration.Id, slot.Registration.Id, StringComparison.OrdinalIgnoreCase);

            // Outer recessed well + 2-step inset dark bevel.
            ui.CanvasRect(x0 - 1f, y0 - 1f, x1 + 1f, y1 + 1f, theme.BorderInner, filled: true);
            ui.CanvasRect(x0, y0, x1, y1, slot.IsOccupied ? theme.SocketOccupiedFill : theme.SocketEmptyFill, filled: true);
            ui.CanvasLine(x0, y0, x1, y0, theme.SocketShadow, 2f);
            ui.CanvasLine(x0, y0, x0, y1, theme.SocketShadow, 2f);
            ui.CanvasLine(x0 + 1f, y0 + 1f, x1 - 1f, y0 + 1f, theme.SocketShadow, 1f);
            ui.CanvasLine(x0 + 1f, y0 + 1f, x0 + 1f, y1 - 1f, theme.SocketShadow, 1f);

            uint rimColor = isHovered
                ? theme.SocketRimHovered
                : slot.IsOccupied
                    ? theme.SocketRimOccupied
                    : theme.SocketRimEmpty;
            ui.CanvasLine(x0, y1, x1, y1, rimColor, 1.2f);
            ui.CanvasLine(x1, y0, x1, y1, rimColor, 1.2f);
            ui.CanvasRect(x0, y0, x1, y1, rimColor, filled: false, thickness: isHovered ? 1.8f : slot.IsOccupied ? 1.2f : 0.8f);

            if (viewDef.ShowCornerFlourishes && (slot.IsOccupied || isHovered))
            {
                float tick = Math.Clamp((x1 - x0) * 0.16f, 5f, 10f);
                DrawCornerFlourishes(ui, x0, y0, x1, y1, tick, rimColor, 1.5f);
            }

            // Icon rendering (reusing OverlayService DDS cache when available).
            OverlayTextureHandle tex = TryGetIconTexture(slot.ResolvedIconPath);
            float pad = Math.Max(4f, Math.Min(x1 - x0, y1 - y0) * 0.11f);
            if (tex.IsValid)
            {
                uint tint = slot.IsOccupied ? theme.OccupiedIconTint : theme.EmptyIconTint;
                ui.CanvasImage(tex, x0 + pad, y0 + pad, x1 - pad, y1 - pad, tint);
            }
            else if (!string.IsNullOrWhiteSpace(slot.ResolvedLabel))
            {
                string shortLabel = BuildShortLabel(slot.ResolvedLabel);
                ui.CanvasText(x0 + pad, y0 + pad, theme.FallbackLabel, shortLabel);
            }

            // Crisp stack count badge for occupied slots.
            if (slot.IsOccupied && slot.TotalStackSize > 0)
            {
                string countText = FormatStackCount(slot.TotalStackSize);
                float textX = x0 + Math.Max(4f, pad * 0.65f);
                float textY = y0 + Math.Max(2f, pad * 0.35f);
                ui.CanvasText(textX + 1f, textY + 1f, theme.StackShadow, countText);
                ui.CanvasText(textX, textY, theme.StackText, countText);
            }
        }

        // Hover tooltip styled like a classic dark-fantasy ARPG currency tooltip:
        // centered header band, muted grey/white stack size, optional blue description, and subtle helper footer.
        if (hovered is not null && !string.IsNullOrWhiteSpace(hovered.ResolvedLabel))
        {
            RenderPoEStyleTooltip(ui, hovered, theme, scaleX, scaleY);
        }

        // Click handling + backing-tab forwarding so players can take out / interact with items directly.
        OverlayMouseButton? clickedBtn = input.LeftClicked
            ? OverlayMouseButton.Left
            : input.RightClicked
                ? OverlayMouseButton.Right
                : input.MiddleClicked
                    ? OverlayMouseButton.Middle
                    : null;

        if (clickedBtn.HasValue && hovered is not null)
        {
            if (viewDef.OnSlotClicked is not null)
            {
                try
                {
                    viewDef.OnSlotClicked(new StashTabViewSlotInteraction(
                        ViewKey: viewDef.Key,
                        Slot: hovered,
                        Button: clickedBtn.Value,
                        IsCtrlHeld: false,
                        ActiveTab: activeTab));
                }
                catch (Exception ex)
                {
                    _log?.Invoke("WARN", "StashTabViews", $"OnSlotClicked failed for '{viewDef.Key}/{hovered.Registration.Id}': {ex.Message}");
                }
            }

            if (viewDef.ForwardClicksToBackingTab && hovered.IsOccupied && hovered.MatchingItems.Count > 0)
            {
                HoveredItemInfo targetItem = hovered.MatchingItems[0];
                int gridW = activeTab.Type == StashTabType.Quad ? 24 : 12;
                int gridH = activeTab.Type == StashTabType.Quad ? 24 : 12;
                if (inventoryId != 0 && _inventory.GetInventoryInfo(inventoryId) is { Width: > 0, Height: > 0 } invInfo)
                {
                    gridW = invInfo.Width;
                    gridH = invInfo.Height;
                }

                float targetCenterX;
                float targetCenterY;
                if (TryComputeBackingCellScreenCenter(
                        stashControl,
                        stashRect,
                        targetItem,
                        gridW,
                        gridH,
                        _camera.GetState(),
                        ui.State.DisplayWidth,
                        ui.State.DisplayHeight,
                        out float exactX,
                        out float exactY))
                {
                    targetCenterX = exactX;
                    targetCenterY = exactY;
                }
                else
                {
                    // Fallback: PoE stash cells are square (width == height), anchored to the top of the grid area.
                    float cellSize = widthPx / gridW;
                    targetCenterX = panelScreenX + ((targetItem.GridX + (Math.Max(1, targetItem.Width) * 0.5f)) * cellSize);
                    targetCenterY = panelScreenY + ((targetItem.GridY + (Math.Max(1, targetItem.Height) * 0.5f)) * cellSize);
                }

                uint buttonCode = clickedBtn.Value switch
                {
                    OverlayMouseButton.Right => 2u,
                    OverlayMouseButton.Middle => 3u,
                    _ => 1u,
                };

                _log?.Invoke(
                    "INFO",
                    "StashTabViews",
                    $"Forwarding {clickedBtn.Value} click for '{targetItem.BaseName}' at cell ({targetItem.GridX},{targetItem.GridY}) of {gridW}x{gridH} -> screen ({(int)MathF.Round(targetCenterX)},{(int)MathF.Round(targetCenterY)})");

                lock (_gate)
                {
                    _passThroughFrames = 3;
                    _pendingClick = new PendingForwardedClick(
                        buttonCode,
                        (int)MathF.Round(targetCenterX),
                        (int)MathF.Round(targetCenterY));
                }
            }
        }
    }

    private static void RenderPoEStyleTooltip(
        IOverlayDraw ui,
        StashTabViewSlotState slot,
        StashTabViewTheme theme,
        float scaleX,
        float scaleY)
    {
        uint tooltipBg = OverlayColors.Rgba(5, 5, 5, 242);
        uint headerBg = OverlayColors.Rgba(58, 50, 38, 250);
        uint borderCol = OverlayColors.Rgba(108, 92, 62, 255);
        uint titleCol = OverlayColors.Rgba(214, 196, 162, 255);
        uint labelGrey = OverlayColors.Rgba(136, 136, 136, 255);
        uint valueWhite = OverlayColors.Rgba(255, 255, 255, 255);
        uint descBlue = OverlayColors.Rgba(136, 136, 255, 255);
        uint hintMuted = OverlayColors.Rgba(158, 148, 126, 235);
        uint dividerCol = OverlayColors.Rgba(92, 80, 58, 220);

        string title = slot.ResolvedLabel;
        uint maxStack = slot.MatchingItems.Count > 0 && slot.MatchingItems[0].MaxStackSize > 0
            ? slot.MatchingItems[0].MaxStackSize
            : 0u;
        string stackValue = maxStack > 0
            ? $"{slot.TotalStackSize}/{maxStack}"
            : slot.TotalStackSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string? description = slot.Registration.Description;

        float fontScale = Math.Max(0.7f, scaleY);
        float estCharW = 8.2f * fontScale;
        float minWidth = Math.Max(210f * scaleX, (title.Length * estCharW) + (36f * scaleX));
        if (!string.IsNullOrWhiteSpace(description))
        {
            minWidth = Math.Max(minWidth, Math.Min(360f * scaleX, (description.Length * estCharW * 0.85f) + (28f * scaleX)));
        }

        float padX = Math.Max(8f, 12f * scaleX);
        float padY = Math.Max(6f, 8f * scaleY);
        float headerH = Math.Max(24f, 34f * scaleY);
        float lineH = Math.Max(16f, 22f * scaleY);
        float contentH = headerH + (padY * 2f) + lineH; // header + stack line
        if (!string.IsNullOrWhiteSpace(description))
        {
            contentH += lineH + (10f * scaleY);
        }

        contentH += lineH + (10f * scaleY); // hint footer + divider

        ui.PushStyleColor(OverlayStyleColor.WindowBg, tooltipBg);
        ui.PushStyleColor(OverlayStyleColor.Border, borderCol);
        ui.PushStyleVar(OverlayStyleVar.WindowPadding, 0f, 0f);
        ui.PushStyleVar(OverlayStyleVar.WindowBorderSize, 1f);
        ui.PushStyleVar(OverlayStyleVar.WindowRounding, 0f);
        try
        {
            ui.BeginTooltip();
            try
            {
                ui.BeginCanvas("##lece_stash_tooltip_canvas", minWidth, contentH, tooltipBg);
                try
                {
                    // Framed dark-bronze header band.
                    ui.CanvasRect(0f, 0f, minWidth, headerH, headerBg, filled: true);
                    ui.CanvasLine(0f, headerH, minWidth, headerH, borderCol, 1f);
                    ui.CanvasRect(0.5f, 0.5f, minWidth - 0.5f, contentH - 0.5f, borderCol, filled: false, thickness: 1f);

                    float titleX = Math.Max(padX, (minWidth - (title.Length * estCharW * 0.9f)) * 0.5f);
                    float titleY = Math.Max(3f, (headerH - (15f * fontScale)) * 0.5f);
                    ui.CanvasText(titleX + 1f, titleY + 1f, theme.StackShadow, title);
                    ui.CanvasText(titleX, titleY, titleCol, title);

                    // Centered "Stack Size: X/Y" line.
                    float curY = headerH + padY;
                    string stackLabel = "Stack Size: ";
                    float totalStackW = (stackLabel.Length + stackValue.Length) * estCharW * 0.85f;
                    float stackX = Math.Max(padX, (minWidth - totalStackW) * 0.5f);
                    ui.CanvasText(stackX, curY, labelGrey, stackLabel);
                    ui.CanvasText(stackX + (stackLabel.Length * estCharW * 0.85f), curY, valueWhite, stackValue);
                    curY += lineH;

                    // Optional blue description line separated by a muted divider.
                    if (!string.IsNullOrWhiteSpace(description))
                    {
                        curY += 3f * scaleY;
                        ui.CanvasLine(padX, curY, minWidth - padX, curY, dividerCol, 1f);
                        curY += 6f * scaleY;
                        float descX = Math.Max(padX, (minWidth - (description.Length * estCharW * 0.82f)) * 0.5f);
                        ui.CanvasText(descX, curY, descBlue, description);
                        curY += lineH;
                    }

                    // Muted divider + helper hint.
                    curY += 3f * scaleY;
                    ui.CanvasLine(padX, curY, minWidth - padX, curY, dividerCol, 1f);
                    curY += 6f * scaleY;
                    string hint = slot.IsOccupied
                        ? (slot.MatchingItems.Count > 1
                            ? $"Click to withdraw ({slot.MatchingItems.Count} stacks)"
                            : "Click to withdraw from stash")
                        : "Empty slot";
                    float hintX = Math.Max(padX, (minWidth - (hint.Length * estCharW * 0.78f)) * 0.5f);
                    ui.CanvasText(hintX, curY, hintMuted, hint);
                }
                finally
                {
                    ui.EndCanvas();
                }
            }
            finally
            {
                ui.EndTooltip();
            }
        }
        finally
        {
            ui.PopStyleVar(3);
            ui.PopStyleColor(2);
        }
    }

    private static void DrawCornerFlourishes(IOverlayDraw ui, float x0, float y0, float x1, float y1, float len, uint color, float thickness)
    {
        // Top-left
        ui.CanvasLine(x0, y0, x0 + len, y0, color, thickness);
        ui.CanvasLine(x0, y0, x0, y0 + len, color, thickness);
        // Top-right
        ui.CanvasLine(x1 - len, y0, x1, y0, color, thickness);
        ui.CanvasLine(x1, y0, x1, y0 + len, color, thickness);
        // Bottom-left
        ui.CanvasLine(x0, y1 - len, x0, y1, color, thickness);
        ui.CanvasLine(x0, y1, x0 + len, y1, color, thickness);
        // Bottom-right
        ui.CanvasLine(x1 - len, y1, x1, y1, color, thickness);
        ui.CanvasLine(x1, y1 - len, x1, y1, color, thickness);
    }

    private static uint LerpAbgr(uint a, uint b, float t)
    {
        float clamped = Math.Clamp(t, 0f, 1f);
        uint rA = a & 0xFFu, gA = (a >> 8) & 0xFFu, bA = (a >> 16) & 0xFFu, aA = (a >> 24) & 0xFFu;
        uint rB = b & 0xFFu, gB = (b >> 8) & 0xFFu, bB = (b >> 16) & 0xFFu, aB = (b >> 24) & 0xFFu;
        uint r = (uint)MathF.Round(rA + ((rB - (float)rA) * clamped));
        uint g = (uint)MathF.Round(gA + ((gB - (float)gA) * clamped));
        uint bl = (uint)MathF.Round(bA + ((bB - (float)bA) * clamped));
        uint al = (uint)MathF.Round(aA + ((aB - (float)aA) * clamped));
        return (al << 24) | (bl << 16) | (g << 8) | r;
    }

    private OverlayTextureHandle TryGetBackgroundTexture()
    {
        lock (_gate)
        {
            if (_backgroundAttempted)
            {
                return _backgroundTexture;
            }

            _backgroundAttempted = true;
        }

        byte[] rgba = GenerateProceduralBackgroundRgba32(BackgroundTexSize);
        OverlayTextureHandle handle = _overlay.CreateOrUpdateTextureForOwner(
            TextureOwnerKey,
            BackgroundTexSize,
            BackgroundTexSize,
            rgba);

        lock (_gate)
        {
            _backgroundTexture = handle;
        }

        return handle;
    }

    private OverlayFontHandle TryGetSerifFont()
    {
        lock (_gate)
        {
            if (_fontAttempted)
            {
                return _serifFont;
            }

            _fontAttempted = true;
        }

        // Load a standard OS-provided serif font (never pulling from GGG/PoE assets) for a classic fantasy feel.
        string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string[] candidates = ["palab.ttf", "georgia.ttf", "pala.ttf", "times.ttf"];
        OverlayFontHandle loaded = default;
        if (!string.IsNullOrWhiteSpace(fontsDir) && Directory.Exists(fontsDir))
        {
            foreach (string file in candidates)
            {
                string fullPath = Path.Combine(fontsDir, file);
                if (!File.Exists(fullPath))
                {
                    continue;
                }

                try
                {
                    OverlayFontHandle handle = _overlay.LoadFontFromFileForOwner(TextureOwnerKey, fullPath, 16f);
                    if (handle.IsValid)
                    {
                        loaded = handle;
                        break;
                    }
                }
                catch
                {
                    // Fall back to next candidate or default overlay font.
                }
            }
        }

        lock (_gate)
        {
            _serifFont = loaded;
        }

        return loaded;
    }

    /// <summary>
    /// Generates a seamless 100%-original engraved slate-teal damask/stone background image
    /// (zero copyrighted assets) reminiscent of classic ARPG specialty stash panels.
    /// </summary>
    internal static byte[] GenerateProceduralBackgroundRgba32(int size)
    {
        var rgba = new byte[size * size * 4];
        float invSize = 1f / size;
        float twoPi = MathF.PI * 2f;

        for (int y = 0; y < size; y++)
        {
            float v = y * invSize;
            float dy = (v - 0.5f) * 2f;
            for (int x = 0; x < size; x++)
            {
                float u = x * invSize;
                float dx = (u - 0.5f) * 2f;

                // Soft radial vignette (lighter luminous slate-teal center, darker shadowed edges).
                float distSq = (dx * dx * 0.85f) + (dy * dy * 0.72f);
                float vig = Math.Clamp(1f - (distSq * 0.58f), 0.25f, 1.0f);

                // Symmetric procedural damask / diamond scrollwork lattice (tile-friendly).
                float sx = MathF.Sin(u * twoPi * 4f);
                float sy = MathF.Sin(v * twoPi * 4f);
                float lattice = MathF.Abs(sx * sy);
                float arch = MathF.Cos((u + v) * twoPi * 2f) * MathF.Cos((u - v) * twoPi * 2f);
                float swirl = MathF.Sin((u * twoPi * 6f) + MathF.Sin(v * twoPi * 3f)) * 0.5f + 0.5f;
                float ornament = (lattice * 0.45f) + ((arch * 0.5f + 0.5f) * 0.35f) + (swirl * 0.2f);
                float ridge = ornament > 0.62f ? (ornament - 0.62f) * 2.1f : 0f;

                // Subtle deterministic stone grain noise.
                uint h = (uint)(x * 374761393 + y * 668265263);
                h = (h ^ (h >> 13)) * 1274126177u;
                float grain = (((h >> 24) & 0xFFu) / 255f - 0.5f) * 0.08f;

                // Deep slate-teal / verdigris-iron palette (matching dark fantasy ARPG chrome).
                float lum = Math.Clamp(0.28f + (ridge * 0.24f) + grain, 0.12f, 0.75f) * vig;
                byte r = (byte)Math.Clamp((int)(lum * 64f + (ridge * 10f * vig)), 0, 255);
                byte g = (byte)Math.Clamp((int)(lum * 96f + (ridge * 14f * vig)), 0, 255);
                byte b = (byte)Math.Clamp((int)(lum * 94f + (ridge * 11f * vig)), 0, 255);

                int idx = ((y * size) + x) * 4;
                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = 248;
            }
        }

        return rgba;
    }

    private OverlayTextureHandle TryGetIconTexture(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            return default;
        }

        string norm = iconPath.Replace('\\', '/').TrimStart('/');
        lock (_gate)
        {
            if (!_loadedTexturePaths.Contains(norm) && _loadedTexturePaths.Count >= MaxCachedIcons)
            {
                return default;
            }
        }

        OverlayTextureHandle handle = _overlay.LoadGameTextureForOwner(TextureOwnerKey, norm);
        if (handle.IsValid)
        {
            lock (_gate)
            {
                _loadedTexturePaths.Add(norm);
            }
        }

        return handle;
    }

    private (string IconPath, string Label) ResolveSlotVisuals(StashTabSlotRegistration slot)
    {
        string icon = slot.IconPath ?? string.Empty;
        string label = slot.DisplayName ?? slot.BaseItemTypeId ?? slot.MetadataPrefix ?? slot.Id;

        if (!string.IsNullOrWhiteSpace(icon) && !string.IsNullOrWhiteSpace(slot.DisplayName))
        {
            return (icon, label);
        }

        string lookupKey = slot.BaseItemTypeId ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(lookupKey) && _datTables is not null)
        {
            UiItemArt? art;
            lock (_gate)
            {
                if (!_artCache.TryGetValue(lookupKey, out art))
                {
                    UiItemArtResolver.TryResolve(_datTables, lookupKey, out art);
                    _artCache[lookupKey] = art;
                }
            }

            if (art is not null)
            {
                if (string.IsNullOrWhiteSpace(icon) && !string.IsNullOrWhiteSpace(art.IconPath))
                {
                    icon = art.IconPath;
                }

                if (string.IsNullOrWhiteSpace(slot.DisplayName) && !string.IsNullOrWhiteSpace(art.Name))
                {
                    label = art.Name;
                }
            }
        }

        return (icon, label);
    }

    private StashAffinityRoute? EvaluateAutoAffinityRoute(string viewKey, StashAffinityItemContext ctx)
    {
        StashTabViewDefinition? viewDef;
        SlotEntry[] slots;
        bool affinityEnabled;
        lock (_gate)
        {
            if (_disposed || !_views.TryGetValue(viewKey, out ViewEntry? entry))
            {
                return null;
            }

            viewDef = entry.Definition;
            affinityEnabled = entry.AffinityEnabled;
            if (!affinityEnabled)
            {
                return null;
            }

            slots = [.. _slots.Where(s => string.Equals(s.ViewKey, viewKey, StringComparison.OrdinalIgnoreCase))];
        }

        if (slots.Length == 0)
        {
            return null;
        }

        bool matchesAny = false;
        foreach (SlotEntry se in slots)
        {
            if (MatchesSlot(se.Registration, ctx.Item))
            {
                matchesAny = true;
                break;
            }
        }

        if (!matchesAny)
        {
            return null;
        }

        int? targetIndex = ResolveTargetTabIndex(viewDef);
        if (!targetIndex.HasValue || targetIndex.Value is < 0 or > ushort.MaxValue)
        {
            return null;
        }

        return new StashAffinityRoute((ushort)targetIndex.Value);
    }

    private int? ResolveTargetTabIndex(StashTabViewDefinition viewDef)
    {
        if (viewDef.TabIndex.HasValue)
        {
            return viewDef.TabIndex.Value;
        }

        IReadOnlyList<StashTabInfo> tabs = _inventory.GetStashTabs(viewDef.StashMode);
        foreach (StashTabInfo tab in tabs)
        {
            if (MatchesTab(viewDef, tab))
            {
                return tab.Index;
            }
        }

        return null;
    }

    internal static bool MatchesTab(StashTabViewDefinition view, StashTabInfo tab)
    {
        if (tab.Mode != view.StashMode)
        {
            return false;
        }

        bool supportedType = tab.Type is StashTabType.Normal or StashTabType.Premium
            || (view.AllowQuadTab && tab.Type == StashTabType.Quad);
        if (!supportedType)
        {
            return false;
        }

        bool hasBinding = view.TabId.HasValue || view.TabIndex.HasValue || !string.IsNullOrWhiteSpace(view.TabName);
        if (!hasBinding)
        {
            return false;
        }

        if (view.TabId.HasValue && tab.Id != view.TabId.Value)
        {
            return false;
        }

        if (view.TabIndex.HasValue && tab.Index != view.TabIndex.Value)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(view.TabName) &&
            !string.Equals(tab.Name, view.TabName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal static bool MatchesSlot(StashTabSlotRegistration slot, HoveredItemInfo item)
    {
        string metadata = item.MetadataPath ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(slot.BaseItemTypeId) &&
            string.Equals(metadata, slot.BaseItemTypeId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(slot.MetadataPrefix) &&
            metadata.StartsWith(slot.MetadataPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (slot.Matcher is not null)
        {
            try
            {
                return slot.Matcher(item);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    internal static bool TryComputeBackingCellScreenCenter(
        IUiControl stashControl,
        UiRect stashRect,
        HoveredItemInfo item,
        int gridW,
        int gridH,
        CameraState camera,
        uint displayWidth,
        uint displayHeight,
        out float screenX,
        out float screenY)
    {
        screenX = 0f;
        screenY = 0f;
        if (gridW <= 0 || gridH <= 0 || !TryFindBackingGridRectVirtual(stashControl, stashRect, gridW, gridH, out UiRect gridVirtual))
        {
            return false;
        }

        if (!TryMapVirtualToPixels(gridVirtual, camera, displayWidth, displayHeight, out float gx, out float gy, out float gw, out float gh, out _, out _))
        {
            return false;
        }

        float cellW = gw / gridW;
        float cellH = gh / gridH;
        screenX = gx + ((item.GridX + (Math.Max(1, item.Width) * 0.5f)) * cellW);
        screenY = gy + ((item.GridY + (Math.Max(1, item.Height) * 0.5f)) * cellH);
        return float.IsFinite(screenX) && float.IsFinite(screenY);
    }

    private static bool TryFindBackingGridRectVirtual(
        IUiControl stashControl,
        UiRect stashRect,
        int gridW,
        int gridH,
        out UiRect bestRect)
    {
        bestRect = default;
        if (stashControl.NativeHandle == nint.Zero)
        {
            return false;
        }

        float expectedAspect = (float)gridW / gridH;
        float bestScore = float.MaxValue;
        UiRect candidate = default;
        bool found = false;
        int budget = 300;
        var visited = new HashSet<nint> { stashControl.NativeHandle };

        void Walk(IUiControl node, int depth)
        {
            if (depth <= 0 || budget <= 0)
            {
                return;
            }

            IReadOnlyList<IUiControl> children;
            try
            {
                children = node.GetChildren();
            }
            catch
            {
                return;
            }

            foreach (IUiControl child in children)
            {
                if (budget <= 0 || child.NativeHandle == nint.Zero || !visited.Add(child.NativeHandle) || !child.Visible)
                {
                    continue;
                }

                budget--;
                UiRect r = child.Rect;
                bool wideEnough = r.Width >= stashRect.Width * 0.72f && r.Width <= stashRect.Width * 1.05f;
                bool belowHeader = r.Y >= stashRect.Y + 100f && r.Y + r.Height <= stashRect.Y + stashRect.Height + 16f;
                if (wideEnough && belowHeader && r.Height > 100f)
                {
                    float aspect = r.Width / r.Height;
                    float aspectDiff = MathF.Abs(aspect - expectedAspect);
                    if (aspectDiff <= 0.12f)
                    {
                        // Prefer the tightest matching square grid control.
                        float score = aspectDiff + (MathF.Abs(r.Width - (stashRect.Width * 0.94f)) / stashRect.Width);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            candidate = r;
                            found = true;
                        }
                    }
                }

                Walk(child, depth - 1);
            }
        }

        Walk(stashControl, 6);
        bestRect = candidate;
        return found;
    }

    internal static UiRect ComputeGridRectVirtual(UiRect stashRect, StashTabViewDefinition? view = null)
    {
        float left = view?.GridInsetLeft ?? DefaultGridInsetLeftVirtual;
        float right = view?.GridInsetRight ?? DefaultGridInsetRightVirtual;
        float top = view?.GridInsetTop ?? DefaultGridInsetTopVirtual;
        float bottom = view?.GridInsetBottom ?? DefaultGridInsetBottomVirtual;
        float x = stashRect.X + left;
        float y = stashRect.Y + top;
        float width = stashRect.Width - left - right;
        float height = stashRect.Height - top - bottom;
        return new UiRect(x, y, Math.Max(0f, width), Math.Max(0f, height));
    }

    internal static bool TryMapVirtualToPixels(
        UiRect virtualRect,
        CameraState camera,
        uint displayWidth,
        uint displayHeight,
        out float px,
        out float py,
        out float pw,
        out float ph,
        out float scaleX,
        out float scaleY)
    {
        px = py = pw = ph = 0f;
        scaleX = scaleY = 1f;
        if (displayWidth == 0 || displayHeight == 0 ||
            virtualRect.Width <= 0f || virtualRect.Height <= 0f)
        {
            return false;
        }

        if (float.IsFinite(camera.ViewportWidth) && float.IsFinite(camera.ViewportHeight) &&
            camera.ViewportWidth > 0f && camera.ViewportHeight > 0f)
        {
            float uiScale = camera.ViewportHeight / CameraState.VirtualUiHeight;
            scaleX = uiScale * (displayWidth / camera.ViewportWidth);
            scaleY = uiScale * (displayHeight / camera.ViewportHeight);
            px = virtualRect.X * scaleX;
            py = virtualRect.Y * scaleY;
        }
        else
        {
            float uiScale = displayHeight / CameraState.VirtualUiHeight;
            scaleX = uiScale;
            scaleY = uiScale;
            px = virtualRect.X * scaleX;
            py = virtualRect.Y * scaleY;
        }

        pw = virtualRect.Width * scaleX;
        ph = virtualRect.Height * scaleY;
        return float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pw) && float.IsFinite(ph) && pw > 0f && ph > 0f;
    }

    internal static string FormatStackCount(uint stack) => stack switch
    {
        >= 1_000_000 => $"{stack / 1_000_000f:0.#}M",
        >= 10_000 => $"{stack / 1_000f:0.#}k",
        _ => stack.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static string BuildShortLabel(string label)
    {
        string trimmed = label.Trim();
        int slash = trimmed.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slash + 1)..];
        }

        return trimmed.Length <= 8 ? trimmed : trimmed[..8];
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        List<IDisposable> affinitySubs = [];
        OverlayTextureHandle bgToDestroy;
        lock (_gate)
        {
            foreach (ViewEntry entry in _views.Values)
            {
                if (entry.AffinityRouteSub is not null)
                {
                    affinitySubs.Add(entry.AffinityRouteSub);
                }
            }

            _views.Clear();
            _slots.Clear();
            _affinityOverrides.Clear();
            _artCache.Clear();
            _loadedTexturePaths.Clear();
            _pendingClick = null;
            _passThroughFrames = 0;
            bgToDestroy = _backgroundTexture;
            _backgroundTexture = default;
            _serifFont = default;
        }

        if (bgToDestroy.IsValid)
        {
            _overlay.DestroyTexture(bgToDestroy);
        }

        foreach (IDisposable sub in affinitySubs)
        {
            sub.Dispose();
        }

        _overlay.ReleaseGameTexturesForOwner(TextureOwnerKey);
    }
}
