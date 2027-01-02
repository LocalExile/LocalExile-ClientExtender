using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Host implementation of <see cref="IStashTabViewService"/> that renders composable dynamic
/// custom-currency / slotted stash tab views over vanilla normal, premium, or quad backing tabs
/// using procedural copyright-safe socket chrome and <see cref="OverlayService"/> textures.
/// </summary>
public sealed class StashTabViewService : IStashTabViewService, IDisposable
{
    internal const string TextureOwnerKey = "lece.stash_tab_views";
    private const int MaxCachedIcons = 128;

    // Default interior margins of PoE's StashPanel in 1600-high virtual UI space, kept as
    // proportional/bounded offsets so the view aligns cleanly over the grid across resolutions
    // without obscuring the top tab strip or bottom search bar.
    private const float GridInsetLeftVirtual = 22f;
    private const float GridInsetRightVirtual = 22f;
    private const float GridInsetTopVirtual = 140f;
    private const float GridInsetBottomVirtual = 76f;
    private const float HeaderBarHeightVirtual = 38f;
    private const float GroupHeaderHeightVirtual = 28f;
    private const float GroupGapVirtual = 12f;
    private const float ContentPaddingVirtual = 14f;
    private const float MinSocketSizeVirtual = 28f;
    private const float MaxSocketSizeVirtual = 160f;

    // Procedural copyright-safe PoE-inspired dark iron/slate colors (packed ABGR ImU32).
    private static readonly uint PanelBgAbgr = OverlayColors.Rgba(12, 11, 10, 246);
    private static readonly uint PanelBorderOuterAbgr = OverlayColors.Rgba(62, 53, 42, 255);
    private static readonly uint PanelBorderInnerAbgr = OverlayColors.Rgba(34, 29, 23, 255);
    private static readonly uint SocketFillEmptyAbgr = OverlayColors.Rgba(7, 6, 6, 255);
    private static readonly uint SocketFillOccupiedAbgr = OverlayColors.Rgba(19, 17, 15, 255);
    private static readonly uint SocketShadowTopLeftAbgr = OverlayColors.Rgba(2, 2, 2, 255);
    private static readonly uint SocketRimBottomRightAbgr = OverlayColors.Rgba(52, 44, 34, 255);
    private static readonly uint SocketRimOccupiedAbgr = OverlayColors.Rgba(138, 112, 68, 255);
    private static readonly uint SocketRimHoveredAbgr = OverlayColors.Rgba(210, 178, 110, 255);
    private static readonly uint GroupTextAbgr = OverlayColors.Rgba(214, 192, 146, 255);
    private static readonly uint GroupLineAbgr = OverlayColors.Rgba(78, 66, 48, 210);
    private static readonly uint FallbackLabelAbgr = OverlayColors.Rgba(165, 152, 128, 220);
    private static readonly uint StackTextAbgr = OverlayColors.Rgba(255, 245, 214, 255);
    private static readonly uint StackShadowAbgr = OverlayColors.Rgba(0, 0, 0, 230);
    private const uint EmptyIconTintAbgr = 0x55FFFFFFu;
    private const uint OccupiedIconTintAbgr = 0xFFFFFFFFu;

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
        float socketSize = viewDef is not null && float.IsFinite(viewDef.SocketSize)
            ? Math.Clamp(viewDef.SocketSize, MinSocketSizeVirtual, MaxSocketSizeVirtual)
            : 72f;
        float padding = viewDef is not null && float.IsFinite(viewDef.SocketPadding)
            ? Math.Clamp(viewDef.SocketPadding, 2f, 40f)
            : 10f;
        bool showHeader = viewDef?.ShowHeader ?? true;
        float headerHeight = showHeader ? HeaderBarHeightVirtual : 0f;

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

        float gridWidth = (columns * socketSize) + ((columns - 1) * padding);
        float startX = Math.Max(ContentPaddingVirtual, (safeWidth - gridWidth) * 0.5f);
        float cursorY = headerHeight + ContentPaddingVirtual;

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
        if (_disposed || !ui.State.IsInitialized || !_screens.IsPanelOpen(GamePanel.Stash))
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

        UiRect viewRectVirtual = ComputeGridRectVirtual(stashRect);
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

        const OverlayWindowFlags windowFlags =
            OverlayWindowFlags.NoTitleBar |
            OverlayWindowFlags.NoResize |
            OverlayWindowFlags.NoMove |
            OverlayWindowFlags.NoCollapse |
            OverlayWindowFlags.NoSavedSettings |
            OverlayWindowFlags.NoScrollbar |
            OverlayWindowFlags.NoFocusOnAppearing |
            OverlayWindowFlags.NoBringToFrontOnFocus;

        ui.SetNextWindowPos(px, py, OverlayCond.Always);
        ui.SetNextWindowSize(pw, ph, OverlayCond.Always);
        ui.PushStyleColor(OverlayStyleColor.WindowBg, PanelBgAbgr);
        ui.PushStyleColor(OverlayStyleColor.Border, PanelBorderOuterAbgr);
        ui.PushStyleVar(OverlayStyleVar.WindowPadding, 0f, 0f);
        ui.PushStyleVar(OverlayStyleVar.WindowBorderSize, 1f);
        ui.PushStyleVar(OverlayStyleVar.WindowRounding, 0f);

        try
        {
            ui.BeginWindow($"##lece_stash_tab_view_{viewDef.Key}", windowFlags);
            try
            {
                float headerHeightPx = layout.HeaderHeight * scaleY;
                if (viewDef.ShowHeader && headerHeightPx >= 18f)
                {
                    RenderHeader(ui, viewDef, layout, pw, headerHeightPx);
                }

                float canvasHeightPx = Math.Max(1f, ph - headerHeightPx);
                OverlayCanvasInput input = ui.BeginCanvas(
                    $"##lece_stash_canvas_{viewDef.Key}",
                    pw,
                    canvasHeightPx,
                    PanelBgAbgr);
                try
                {
                    RenderCanvasContent(ui, viewDef, activeTab, layout, input, pw, canvasHeightPx, headerHeightPx, scaleX, scaleY);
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
            ui.PopStyleVar(3);
            ui.PopStyleColor(2);
        }
    }

    private void RenderHeader(
        IOverlayDraw ui,
        StashTabViewDefinition viewDef,
        StashTabViewLayout layout,
        float widthPx,
        float headerHeightPx)
    {
        ui.SetCursorPosX(8f);
        ui.SetCursorPosY(Math.Max(2f, (headerHeightPx - 18f) * 0.5f));
        string title = string.IsNullOrWhiteSpace(layout.Title) ? viewDef.Key : layout.Title;
        ui.TextColored(GroupTextAbgr, title);

        bool affinity = IsAffinityEnabled(viewDef.Key);
        const float toggleWidthPx = 92f;
        if (widthPx > toggleWidthPx + 80f)
        {
            ui.SameLine();
            ui.SetCursorPosX(widthPx - toggleWidthPx);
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
        StashTabViewLayout layout,
        OverlayCanvasInput input,
        float widthPx,
        float heightPx,
        float headerHeightPx,
        float scaleX,
        float scaleY)
    {
        float yOffsetPx = headerHeightPx;
        float invScaleX = scaleX > 0f ? 1f / scaleX : 1f;
        float invScaleY = scaleY > 0f ? 1f / scaleY : 1f;

        // Inner panel bevel.
        ui.CanvasRect(1f, 1f, widthPx - 1f, heightPx - 1f, PanelBorderInnerAbgr, filled: false, thickness: 1f);

        // Group section headers and horizontal hairlines.
        foreach (StashTabViewGroupLayout group in layout.Groups)
        {
            if (string.IsNullOrEmpty(group.Label))
            {
                continue;
            }

            float gy = (group.HeaderY * scaleY) - yOffsetPx;
            float gx = ContentPaddingVirtual * scaleX;
            float gr = widthPx - gx;
            ui.CanvasText(gx, gy + 2f, GroupTextAbgr, group.Label);
            ui.CanvasLine(gx, gy + (GroupHeaderHeightVirtual * scaleY) - 4f, gr, gy + (GroupHeaderHeightVirtual * scaleY) - 4f, GroupLineAbgr, 1f);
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

            // Recessed dark socket background + inner shadow/bevel chrome.
            ui.CanvasRect(x0, y0, x1, y1, slot.IsOccupied ? SocketFillOccupiedAbgr : SocketFillEmptyAbgr, filled: true);
            ui.CanvasLine(x0, y0, x1, y0, SocketShadowTopLeftAbgr, 1.5f);
            ui.CanvasLine(x0, y0, x0, y1, SocketShadowTopLeftAbgr, 1.5f);
            uint rimColor = isHovered
                ? SocketRimHoveredAbgr
                : slot.IsOccupied
                    ? SocketRimOccupiedAbgr
                    : SocketRimBottomRightAbgr;
            ui.CanvasLine(x0, y1, x1, y1, rimColor, 1f);
            ui.CanvasLine(x1, y0, x1, y1, rimColor, 1f);
            if (isHovered || slot.IsOccupied)
            {
                ui.CanvasRect(x0, y0, x1, y1, rimColor, filled: false, thickness: isHovered ? 1.5f : 1f);
            }

            // Icon rendering (reusing OverlayService DDS cache when available).
            OverlayTextureHandle tex = TryGetIconTexture(slot.ResolvedIconPath);
            float pad = Math.Max(3f, Math.Min(x1 - x0, y1 - y0) * 0.1f);
            if (tex.IsValid)
            {
                uint tint = slot.IsOccupied ? OccupiedIconTintAbgr : EmptyIconTintAbgr;
                ui.CanvasImage(tex, x0 + pad, y0 + pad, x1 - pad, y1 - pad, tint);
            }
            else if (!string.IsNullOrWhiteSpace(slot.ResolvedLabel))
            {
                string shortLabel = BuildShortLabel(slot.ResolvedLabel);
                ui.CanvasText(x0 + pad, y0 + pad, FallbackLabelAbgr, shortLabel);
            }

            // Stack count badge for occupied slots.
            if (slot.IsOccupied && slot.TotalStackSize > 0)
            {
                string countText = FormatStackCount(slot.TotalStackSize);
                float textX = x0 + pad;
                float textY = y0 + Math.Max(2f, pad * 0.4f);
                ui.CanvasText(textX + 1f, textY + 1f, StackShadowAbgr, countText);
                ui.CanvasText(textX, textY, StackTextAbgr, countText);
            }
        }

        if (hovered is not null && viewDef.OnSlotClicked is not null)
        {
            OverlayMouseButton? clickedBtn = input.LeftClicked
                ? OverlayMouseButton.Left
                : input.RightClicked
                    ? OverlayMouseButton.Right
                    : input.MiddleClicked
                        ? OverlayMouseButton.Middle
                        : null;

            if (clickedBtn.HasValue)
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
        }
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

    internal static UiRect ComputeGridRectVirtual(UiRect stashRect)
    {
        float x = stashRect.X + GridInsetLeftVirtual;
        float y = stashRect.Y + GridInsetTopVirtual;
        float width = stashRect.Width - GridInsetLeftVirtual - GridInsetRightVirtual;
        float height = stashRect.Height - GridInsetTopVirtual - GridInsetBottomVirtual;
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
        }

        foreach (IDisposable sub in affinitySubs)
        {
            sub.Dispose();
        }

        _overlay.ReleaseGameTexturesForOwner(TextureOwnerKey);
    }
}
