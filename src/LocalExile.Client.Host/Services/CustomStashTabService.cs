using System.Security.Cryptography;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Host implementation of <see cref="ICustomStashTabService"/> (Path A grid-backed native custom stash tabs).
/// Coordinates multi-mod slot registrations by tab name and stash kind, generates copyright-safe procedural
/// DDS backdrops with recessed slot sockets into the in-memory file overlay, and syncs the active
/// <c>StashGridPage</c> strictly on the game frame thread.
/// </summary>
public sealed class CustomStashTabService : ICustomStashTabService, IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly IFileOverlayService _files;
    private readonly Action<string, string, string>? _log;
    private readonly Lock _gate = new();

    private readonly Dictionary<TabKey, TabBucket> _tabs = [];
    private readonly Dictionary<nint, List<IDisposable>> _pageOverlays = [];
    private readonly Dictionary<nint, TabKey> _pageTabKeys = [];
    private readonly HashSet<nint> _pendingClearPages = [];
    private bool _pendingClearAll;
    private long _version;
    private PageEvalKey? _lastEvaluated;
    private const int MaxNullMatchBackoffs = 64;
    private const int MaxClearBackoffs = 64;

    private readonly Dictionary<NullMatchKey, (int Attempts, long NextRetryTs)> _nullMatchBackoffs = [];
    private readonly Dictionary<nint, (int Attempts, long NextRetryTs)> _clearPageBackoffs = [];
    private int _clearAllAttempts;
    private long _nextClearAllRetryTs;
    private bool _disposed;
    private long _nextRegId;

    private readonly record struct NullMatchKey(nint PageHandle, StashKind StashKind, uint TabIndex, uint InventoryId);

    private readonly record struct TabKey(StashKind Kind, string Name)
    {
        public static TabKey Create(StashKind kind, string name) => new(kind, name.ToUpperInvariant());
    }

    private sealed class TabBucket(StashKind kind, string tabName)
    {
        public StashKind Kind { get; } = kind;
        public string TabName { get; } = tabName;
        public List<(long Id, CustomStashTabSlotDeclaration Slot)> Slots { get; } = [];
        public List<(long Id, CustomStashTabOptions Options)> OptionsStack { get; } = [];
        public CustomStashTabOptions EffectiveOptions =>
            OptionsStack.Count > 0 ? OptionsStack[^1].Options : new CustomStashTabOptions(TabName, Kind);
    }

    private sealed record PageEvalKey(
        nint PageHandle,
        StashKind StashKind,
        uint TabIndex,
        uint InventoryId,
        long Version,
        int PageW,
        int PageH,
        bool IsQuad,
        bool IsCustom);

    private sealed class RegistrationHandle(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    public CustomStashTabService(
        INativeBridge bridge,
        IFileOverlayService files,
        Action<string, string, string>? log = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _log = log;
    }

    /// <inheritdoc/>
    public IDisposable RegisterSlot(
        string tabName,
        CustomStashTabSlotDeclaration slot,
        CustomStashTabOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabName);
        ArgumentNullException.ThrowIfNull(slot);
        return RegisterSlots(tabName, [slot], options);
    }

    /// <inheritdoc/>
    public IDisposable RegisterSlots(
        string tabName,
        IEnumerable<CustomStashTabSlotDeclaration> slots,
        CustomStashTabOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabName);
        ArgumentNullException.ThrowIfNull(slots);
        if (options is not null)
        {
            CustomStashTabLayoutPlanner.ValidateOptions(options);
        }

        var list = slots.ToList();
        var batchKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (CustomStashTabSlotDeclaration slot in list)
        {
            CustomStashTabLayoutPlanner.ValidateDeclaration(slot);
            if (!batchKeys.Add(slot.Key))
            {
                throw new ArgumentException(
                    $"Duplicate custom stash slot Key '{slot.Key}' in registration batch for '{tabName}'.",
                    nameof(slots));
            }
        }

        if (list.Count == 0 && options is null)
        {
            return EmptyDisposable.Instance;
        }

        StashKind kind = options?.StashKind ?? StashKind.Personal;
        var key = TabKey.Create(kind, tabName);
        long regId;
        lock (_gate)
        {
            if (_disposed)
            {
                return EmptyDisposable.Instance;
            }

            if (_tabs.TryGetValue(key, out TabBucket? existing))
            {
                foreach (CustomStashTabSlotDeclaration slot in list)
                {
                    if (existing.Slots.Any(e => string.Equals(e.Slot.Key, slot.Key, StringComparison.Ordinal)))
                    {
                        throw new ArgumentException(
                            $"Custom stash slot Key '{slot.Key}' is already registered on tab '{tabName}'.",
                            nameof(slots));
                    }
                }
            }

            regId = Interlocked.Increment(ref _nextRegId);
            if (!_tabs.TryGetValue(key, out TabBucket? bucket))
            {
                bucket = new TabBucket(kind, tabName);
                _tabs[key] = bucket;
            }

            foreach (CustomStashTabSlotDeclaration slot in list)
            {
                bucket.Slots.Add((regId, slot));
            }

            if (options is not null)
            {
                bucket.OptionsStack.Add((regId, options));
            }

            _version++;
            _lastEvaluated = null;
        }

        return new RegistrationHandle(() => Unregister(key, regId));
    }

    /// <inheritdoc/>
    public IDisposable ConfigureTab(string tabName, CustomStashTabOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabName);
        ArgumentNullException.ThrowIfNull(options);
        return RegisterSlots(tabName, [], options);
    }

    // Never call native ClearCustomStashLayout off the game frame thread; defer to SyncActiveTab().
    private void Unregister(TabKey key, long regId)
    {
        lock (_gate)
        {
            if (_tabs.TryGetValue(key, out TabBucket? bucket))
            {
                bucket.Slots.RemoveAll(e => e.Id == regId);
                bucket.OptionsStack.RemoveAll(e => e.Id == regId);
                if (bucket.Slots.Count == 0 && bucket.OptionsStack.Count == 0)
                {
                    _tabs.Remove(key);
                }
            }

            _version++;
            _lastEvaluated = null;
            _nullMatchBackoffs.Clear();
            bool anySlotsLeft = _tabs.Values.Any(b => b.Slots.Count > 0);
            if (!anySlotsLeft && (_pageOverlays.Count > 0 || _pageTabKeys.Count > 0))
            {
                _pendingClearAll = true;
            }
            else if (!_tabs.TryGetValue(key, out TabBucket? remaining) || remaining.Slots.Count == 0)
            {
                foreach (var (pagePtr, tabKey) in _pageTabKeys)
                {
                    if (tabKey == key)
                    {
                        _pendingClearPages.Add(pagePtr);
                    }
                }
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<CustomStashTabSlotLayout> PlanLayout(
        string tabName,
        float pageWidth,
        float pageHeight,
        bool isQuad) => PlanLayout(tabName, StashKind.Personal, pageWidth, pageHeight, isQuad);

    /// <inheritdoc/>
    public IReadOnlyList<CustomStashTabSlotLayout> PlanLayout(
        string tabName,
        StashKind stashKind,
        float pageWidth,
        float pageHeight,
        bool isQuad)
    {
        if (string.IsNullOrWhiteSpace(tabName) || stashKind is not (StashKind.Personal or StashKind.Guild))
        {
            return [];
        }

        List<CustomStashTabSlotDeclaration>? decls = null;
        CustomStashTabOptions? options = null;
        var key = TabKey.Create(stashKind, tabName);
        lock (_gate)
        {
            if (_tabs.TryGetValue(key, out TabBucket? bucket) && bucket.Slots.Count > 0)
            {
                decls = bucket.Slots.Select(e => e.Slot).ToList();
                options = bucket.EffectiveOptions;
            }
        }

        if (decls is null || options is null)
        {
            return [];
        }

        return CustomStashTabLayoutPlanner.Plan(decls, pageWidth, pageHeight, isQuad, options);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetRegisteredTabNames()
    {
        lock (_gate)
        {
            return [.. _tabs.Values
                .Select(b => b.TabName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <inheritdoc/>
    public void SyncActiveTab()
    {
        if (!_bridge.SupportsCustomStashTabs)
        {
            return;
        }

        bool clearAll;
        bool clearAllPending;
        List<nint>? clearPages = null;
        List<StashKind> activeKinds;
        long currentVersion;
        PageEvalKey? prevEval;
        long nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_gate)
        {
            clearAllPending = _pendingClearAll;
            clearAll = clearAllPending && nowTs >= _nextClearAllRetryTs;
            if (clearAll)
            {
                _pendingClearAll = false;
            }
            if (!clearAllPending && _pendingClearPages.Count > 0)
            {
                foreach (nint p in _pendingClearPages)
                {
                    if (!_clearPageBackoffs.TryGetValue(p, out var cb) || nowTs >= cb.NextRetryTs)
                    {
                        clearPages ??= [];
                        clearPages.Add(p);
                    }
                }
                if (clearPages is not null)
                {
                    foreach (nint p in clearPages)
                    {
                        _pendingClearPages.Remove(p);
                    }
                }
            }
            activeKinds = _tabs.Count > 0
                ? [.. _tabs.Values.Where(b => b.Slots.Count > 0).Select(b => b.Kind).Distinct()]
                : [];
            currentVersion = _version;
            prevEval = _lastEvaluated;
        }

        if (clearAllPending && !clearAll)
        {
            // Wait for backed-off clear-all to drain before applying any new layout.
            return;
        }

        if (clearAll)
        {
            int attempts;
            lock (_gate) { attempts = _clearAllAttempts; }
            NmStatus clearSt = ClearPageSafe(0, logWarn: ShouldLogClearRetry(attempts));
            if (IsTransientClearError(clearSt))
            {
                // Preserve pending clear & overlays; retry immediately once, then exponential backoff up to 30s.
                lock (_gate)
                {
                    _pendingClearAll = true;
                    _lastEvaluated = null;
                    (_clearAllAttempts, _nextClearAllRetryTs) = ComputeNextClearBackoff(_clearAllAttempts);
                }
                return;
            }
            lock (_gate)
            {
                _clearAllAttempts = 0;
                _nextClearAllRetryTs = 0;
                _pendingClearPages.Clear();
                _clearPageBackoffs.Clear();
                DisposeAllOverlaysLocked();
                _nullMatchBackoffs.Clear();
                _lastEvaluated = null;
                prevEval = null;
            }
            if (activeKinds.Count == 0)
            {
                return;
            }
        }
        else if (clearPages is { Count: > 0 })
        {
            for (int i = 0; i < clearPages.Count; i++)
            {
                nint pagePtr = clearPages[i];
                int attempts;
                lock (_gate)
                {
                    attempts = _clearPageBackoffs.TryGetValue(pagePtr, out var prev) ? prev.Attempts : 0;
                }
                NmStatus clearSt = ClearPageSafe(pagePtr, logWarn: ShouldLogClearRetry(attempts));
                lock (_gate)
                {
                    if (IsTransientClearError(clearSt))
                    {
                        _pendingClearPages.Add(pagePtr);
                        RecordClearPageBackoffLocked(pagePtr, nowTs);
                        if (clearSt is NmStatus.ErrInvalidArg or NmStatus.ErrNotInitialized)
                        {
                            for (int j = i + 1; j < clearPages.Count; j++)
                            {
                                _pendingClearPages.Add(clearPages[j]);
                            }
                            return;
                        }
                    }
                    else
                    {
                        _clearPageBackoffs.Remove(pagePtr);
                        DisposePageOverlaysLocked(pagePtr);
                        RemoveNullMatchBackoffsForPageLocked(pagePtr);
                        if (_lastEvaluated?.PageHandle == pagePtr)
                        {
                            _lastEvaluated = null;
                        }
                        if (prevEval?.PageHandle == pagePtr)
                        {
                            prevEval = null;
                        }
                    }
                }
            }
            bool hasPendingClear;
            lock (_gate) { hasPendingClear = _pendingClearPages.Count > 0; }
            if (hasPendingClear && activeKinds.Count == 0)
            {
                return;
            }
        }

        if (activeKinds.Count == 0)
        {
            return;
        }

        CustomStashTabPageInfo page = default;
        bool foundPage = false;
        foreach (StashKind kind in activeKinds)
        {
            if (_bridge.TryGetActiveCustomStashPage(kind, out page))
            {
                foundPage = true;
                break;
            }
        }

        if (!foundPage)
        {
            return;
        }

        float clampedPageW = float.IsFinite(page.PageWidth)
            ? Math.Clamp(page.PageWidth, 0f, CustomStashTabLayoutPlanner.MaxOptionPixels)
            : 0f;
        float clampedPageH = float.IsFinite(page.PageHeight)
            ? Math.Clamp(page.PageHeight, 0f, CustomStashTabLayoutPlanner.MaxOptionPixels)
            : 0f;
        int pageW = (int)MathF.Round(clampedPageW);
        int pageH = (int)MathF.Round(clampedPageH);
        var evalKey = new PageEvalKey(
            page.PageHandle, page.StashKind, page.TabIndex, page.InventoryId,
            currentVersion, pageW, pageH, page.IsQuad, page.IsCustom);

        // Fast-path: skip GetStashTabs/Plan/DDS work if this exact page+version was already evaluated
        // (covers steady-state custom tabs, non-custom tabs, and failed-apply backoff).
        if (prevEval == evalKey)
        {
            return;
        }

        var nullKey = new NullMatchKey(page.PageHandle, page.StashKind, page.TabIndex, page.InventoryId);
        lock (_gate)
        {
            if (_nullMatchBackoffs.TryGetValue(nullKey, out var backoff) && nowTs < backoff.NextRetryTs)
            {
                return;
            }
        }

        StashMode mode = (StashMode)(uint)page.StashKind;
        IReadOnlyList<StashTabInfo> tabs = _bridge.GetStashTabs(mode);
        StashTabInfo? match = null;
        for (int i = 0; i < tabs.Count; i++)
        {
            if (tabs[i].Index == (int)page.TabIndex)
            {
                match = tabs[i];
                break;
            }
        }

        if (match is null || string.IsNullOrWhiteSpace(match.Name))
        {
            // Transient per-page exponential backoff (0.5s, 1s, 2s, 4s, 8s, 16s, capped at 30s).
            lock (_gate)
            {
                int attempts = _nullMatchBackoffs.TryGetValue(nullKey, out var prev) ? prev.Attempts : 0;
                if (attempts == 0 && _nullMatchBackoffs.Count >= MaxNullMatchBackoffs)
                {
                    EvictNullMatchBackoffsLocked(nowTs);
                }
                double delaySec = Math.Min(30.0, 0.5 * (1 << Math.Min(attempts, 6)));
                long nextRetry = System.Diagnostics.Stopwatch.GetTimestamp()
                    + (long)(delaySec * System.Diagnostics.Stopwatch.Frequency);
                _nullMatchBackoffs[nullKey] = (Math.Min(attempts + 1, 6), nextRetry);
            }
            return;
        }
        lock (_gate)
        {
            _nullMatchBackoffs.Remove(nullKey);
        }

        List<CustomStashTabSlotDeclaration>? decls = null;
        CustomStashTabOptions? options = null;
        var tabKey = TabKey.Create(page.StashKind, match.Name);
        lock (_gate)
        {
            if (_tabs.TryGetValue(tabKey, out TabBucket? bucket) && bucket.Slots.Count > 0)
            {
                decls = bucket.Slots.Select(e => e.Slot).ToList();
                options = bucket.EffectiveOptions;
            }
        }

        if (decls is null || options is null)
        {
            if (page.IsCustom)
            {
                if (clearPages is not null && clearPages.Contains(page.PageHandle))
                {
                    // Already attempted clearing this page earlier on the same tick.
                    return;
                }
                int attempts;
                lock (_gate)
                {
                    if (_clearPageBackoffs.TryGetValue(page.PageHandle, out var cb))
                    {
                        if (nowTs < cb.NextRetryTs)
                        {
                            return;
                        }
                        attempts = cb.Attempts;
                    }
                    else
                    {
                        attempts = 0;
                    }
                }
                NmStatus clearSt = ClearPageSafe(page.PageHandle, logWarn: ShouldLogClearRetry(attempts));
                if (!IsTransientClearError(clearSt))
                {
                    lock (_gate)
                    {
                        _pendingClearPages.Remove(page.PageHandle);
                        _clearPageBackoffs.Remove(page.PageHandle);
                        RemoveNullMatchBackoffsForPageLocked(page.PageHandle);
                        DisposePageOverlaysLocked(page.PageHandle);
                        if (!_disposed && _version == currentVersion)
                        {
                            _lastEvaluated = evalKey with { IsCustom = false };
                        }
                    }
                }
                else
                {
                    lock (_gate)
                    {
                        _pendingClearPages.Add(page.PageHandle);
                        RecordClearPageBackoffLocked(page.PageHandle, nowTs);
                    }
                }
            }
            else
            {
                lock (_gate)
                {
                    if (!_disposed && _version == currentVersion)
                    {
                        _lastEvaluated = evalKey;
                    }
                }
            }
            return;
        }

        IReadOnlyList<CustomStashTabSlotLayout> planned;
        try
        {
            planned = CustomStashTabLayoutPlanner.Plan(decls, clampedPageW, clampedPageH, page.IsQuad, options);
        }
        catch (Exception ex)
        {
            _log?.Invoke("ERROR", "custom_stash", $"Failed to plan custom stash tab '{match.Name}': {ex.Message}");
            lock (_gate)
            {
                _lastEvaluated = evalKey;
            }
            return;
        }

        string? backdropPath = options.BackdropVfsPath;
        List<IDisposable>? newOverlays = null;
        if (string.IsNullOrWhiteSpace(backdropPath) && pageW > 0 && pageH > 0)
        {
            try
            {
                (backdropPath, newOverlays) = BuildProceduralBackdrop(
                    match.Name, pageW, pageH, planned, options.DrawSlotSockets);
            }
            catch (Exception ex)
            {
                _log?.Invoke("ERROR", "custom_stash",
                    $"Failed to generate backdrop for tab '{match.Name}': {ex.Message}");
                lock (_gate)
                {
                    _lastEvaluated = evalKey;
                }
                return;
            }
        }

        NmStatus st = _bridge.ApplyCustomStashLayout(
            page.PageHandle,
            backdropPath,
            planned is CustomStashTabSlotLayout[] arr ? arr : planned.ToArray());

        if (st == NmStatus.Ok)
        {
            bool discardNewOverlays = false;
            // Commit-last: swap and dispose prior overlays ONLY after native apply succeeds.
            lock (_gate)
            {
                bool anySlotsLeftNow = _tabs.Values.Any(b => b.Slots.Count > 0);
                if (_disposed)
                {
                    _pendingClearAll = true;
                    _lastEvaluated = null;
                    discardNewOverlays = true;
                }
                else if (!anySlotsLeftNow)
                {
                    // Keep newOverlays mounted until _pendingClearAll clears the native layout next tick.
                    DisposePageOverlaysLocked(page.PageHandle);
                    if (newOverlays is { Count: > 0 })
                    {
                        _pageOverlays[page.PageHandle] = newOverlays;
                    }
                    _pageTabKeys[page.PageHandle] = tabKey;
                    _clearAllAttempts = 0;
                    _nextClearAllRetryTs = 0;
                    _pendingClearAll = true;
                    _lastEvaluated = null;
                }
                else if (_version != currentVersion &&
                         (!_tabs.TryGetValue(tabKey, out TabBucket? cur) || cur.Slots.Count == 0))
                {
                    // Keep newOverlays mounted until _pendingClearPages clears the native layout next tick.
                    DisposePageOverlaysLocked(page.PageHandle);
                    if (newOverlays is { Count: > 0 })
                    {
                        _pageOverlays[page.PageHandle] = newOverlays;
                    }
                    _pageTabKeys[page.PageHandle] = tabKey;
                    _clearPageBackoffs.Remove(page.PageHandle);
                    _pendingClearPages.Add(page.PageHandle);
                    _lastEvaluated = null;
                }
                else
                {
                    DisposePageOverlaysLocked(page.PageHandle);
                    if (newOverlays is { Count: > 0 })
                    {
                        _pageOverlays[page.PageHandle] = newOverlays;
                    }
                    _pageTabKeys[page.PageHandle] = tabKey;
                    _pendingClearPages.Remove(page.PageHandle);
                    _clearPageBackoffs.Remove(page.PageHandle);
                    _lastEvaluated = _version == currentVersion ? evalKey with { IsCustom = true } : null;
                }
            }
            if (discardNewOverlays)
            {
                if (newOverlays is not null)
                {
                    DisposeList(newOverlays);
                }
                return;
            }
            _log?.Invoke("INFO", "custom_stash",
                $"Applied custom layout for tab '{match.Name}' " +
                $"(kind={page.StashKind}, idx={page.TabIndex}, slots={planned.Count}, quad={page.IsQuad}).");
        }
        else
        {
            // Dispose only the uncommitted new overlay handles; preserve any existing live backdrop.
            if (newOverlays is not null)
            {
                DisposeList(newOverlays);
            }
            bool suppressRetry = st != NmStatus.ErrInvalidArg
                || _bridge.TryGetActiveCustomStashPage(page.StashKind, out _);
            if (suppressRetry)
            {
                lock (_gate)
                {
                    _lastEvaluated = evalKey;
                }
            }
            _log?.Invoke("WARN", "custom_stash",
                $"ApplyCustomStashLayout failed for tab '{match.Name}' (status={st}).");
        }
    }

    private (string VfsPath, List<IDisposable> Handles) BuildProceduralBackdrop(
        string tabName,
        int pageW,
        int pageH,
        IReadOnlyList<CustomStashTabSlotLayout> slots,
        bool drawSlotSockets)
    {
        // Clamp texture dimensions to [64, 1024] for bounded encoding time and memory.
        int texW = Math.Clamp(pageW, 64, 1024);
        int texH = Math.Clamp(pageH, 64, 1024);

        IReadOnlyList<CustomStashTabSlotLayout> scaledSlots = slots;
        if (texW != pageW || texH != pageH)
        {
            float sx = texW / (float)pageW;
            float sy = texH / (float)pageH;
            scaledSlots = slots.Select(s => s with
            {
                X = s.X * sx,
                Y = s.Y * sy,
                CellSizePx = s.CellSizePx * Math.Min(sx, sy),
            }).ToList();
        }

        var keyBuilder = new StringBuilder();
        keyBuilder.Append(tabName)
            .Append('|').Append(texW).Append('x').Append(texH)
            .Append('|').Append(drawSlotSockets ? '1' : '0');
        foreach (CustomStashTabSlotLayout s in scaledSlots)
        {
            keyBuilder.Append('|').Append(s.Key)
                .Append('@').Append((int)s.X).Append(',').Append((int)s.Y)
                .Append(',').Append(s.WidthCells).Append('x').Append(s.HeightCells)
                .Append(',').Append((int)s.CellSizePx);
        }
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(keyBuilder.ToString()));
        string hash = Convert.ToHexString(hashBytes)[..12].ToLowerInvariant();
        string vfsPath = $"Art/Textures/Interface/2D/CustomStash/tab_{hash}.dds";

        byte[] rgba = CustomStashTabLayoutPlanner.RenderBackdropRgba32(texW, texH, scaledSlots, drawSlotSockets);
        CustomStashTabLayoutPlanner.EncodeBackdropDds(rgba, texW, texH, out byte[] ddsBytes, out byte[] headerBytes);

        var handles = new List<IDisposable>(2);
        try
        {
            handles.Add(_files.RegisterVirtualFile(vfsPath, ddsBytes));
            handles.Add(_files.RegisterVirtualFile(vfsPath + ".header", headerBytes));
        }
        catch
        {
            DisposeList(handles);
            throw;
        }
        return (vfsPath, handles);
    }

    private static bool IsTransientClearError(NmStatus status) =>
        status is NmStatus.ErrInvalidArg or NmStatus.ErrGameException or NmStatus.ErrNotInitialized;

    private static bool ShouldLogClearRetry(int priorAttempts) =>
        priorAttempts == 4 || (priorAttempts % 10 == 0);

    private static (int Attempts, long NextRetryTs) ComputeNextClearBackoff(int priorAttempts)
    {
        if (priorAttempts == 0)
        {
            // Retry immediately on the next tick for a single transient/off-thread error.
            return (1, 0);
        }
        int nextAttempts = priorAttempts + 1;
        double delaySec = Math.Min(30.0, 0.5 * (1 << Math.Min(priorAttempts - 1, 6)));
        long nextRetry = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)(delaySec * System.Diagnostics.Stopwatch.Frequency);
        return (nextAttempts, nextRetry);
    }

    private void RecordClearPageBackoffLocked(nint pageHandle, long nowTs)
    {
        int attempts = _clearPageBackoffs.TryGetValue(pageHandle, out var prev) ? prev.Attempts : 0;
        if (attempts == 0 && _clearPageBackoffs.Count >= MaxClearBackoffs)
        {
            List<nint>? expired = null;
            nint oldestKey = 0;
            long oldestRetry = long.MaxValue;
            foreach (var (key, value) in _clearPageBackoffs)
            {
                if (!_pendingClearPages.Contains(key) && nowTs >= value.NextRetryTs)
                {
                    expired ??= [];
                    expired.Add(key);
                }
                if (value.NextRetryTs < oldestRetry)
                {
                    oldestRetry = value.NextRetryTs;
                    oldestKey = key;
                }
            }
            if (expired is not null)
            {
                foreach (nint key in expired)
                {
                    _clearPageBackoffs.Remove(key);
                }
            }
            if (_clearPageBackoffs.Count >= MaxClearBackoffs)
            {
                // Drop oldest handle from both maps so evicted entries cannot reset to attempts==0 churn.
                _clearPageBackoffs.Remove(oldestKey);
                _pendingClearPages.Remove(oldestKey);
            }
        }
        _clearPageBackoffs[pageHandle] = ComputeNextClearBackoff(attempts);
    }

    private NmStatus ClearPageSafe(nint pageHandle, bool logWarn = true)
    {
        NmStatus st = _bridge.ClearCustomStashLayout(pageHandle);
        if (logWarn && st != NmStatus.Ok && st != NmStatus.ErrNotFound)
        {
            _log?.Invoke("WARN", "custom_stash",
                $"ClearCustomStashLayout(page=0x{pageHandle:X}) returned {st}.");
        }
        return st;
    }

    private void RemoveNullMatchBackoffsForPageLocked(nint pageHandle)
    {
        List<NullMatchKey>? remove = null;
        foreach (NullMatchKey key in _nullMatchBackoffs.Keys)
        {
            if (key.PageHandle == pageHandle)
            {
                remove ??= [];
                remove.Add(key);
            }
        }
        if (remove is not null)
        {
            foreach (NullMatchKey key in remove)
            {
                _nullMatchBackoffs.Remove(key);
            }
        }
    }

    private void EvictNullMatchBackoffsLocked(long nowTs)
    {
        List<NullMatchKey>? expired = null;
        NullMatchKey oldestKey = default;
        long oldestRetry = long.MaxValue;
        foreach (var (key, value) in _nullMatchBackoffs)
        {
            if (nowTs >= value.NextRetryTs)
            {
                expired ??= [];
                expired.Add(key);
            }
            if (value.NextRetryTs < oldestRetry)
            {
                oldestRetry = value.NextRetryTs;
                oldestKey = key;
            }
        }
        if (expired is not null)
        {
            foreach (NullMatchKey key in expired)
            {
                _nullMatchBackoffs.Remove(key);
            }
        }
        if (_nullMatchBackoffs.Count >= MaxNullMatchBackoffs)
        {
            _nullMatchBackoffs.Remove(oldestKey);
        }
    }

    private void DisposePageOverlaysLocked(nint pageHandle)
    {
        _pageTabKeys.Remove(pageHandle);
        if (_pageOverlays.Remove(pageHandle, out List<IDisposable>? handles))
        {
            DisposeList(handles);
        }
    }

    private void DisposeAllOverlaysLocked()
    {
        _pageTabKeys.Clear();
        foreach (List<IDisposable> handles in _pageOverlays.Values)
        {
            DisposeList(handles);
        }
        _pageOverlays.Clear();
    }

    private static void DisposeList(List<IDisposable> handles)
    {
        foreach (IDisposable handle in handles)
        {
            handle.Dispose();
        }
        handles.Clear();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        // Release managed overlay handles immediately; defer native ClearCustomStashLayout
        // to the game frame thread (SyncActiveTab).
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _tabs.Clear();
            _version++;
            _lastEvaluated = null;
            _nullMatchBackoffs.Clear();
            _pendingClearPages.Clear();
            _clearPageBackoffs.Clear();
            _clearAllAttempts = 0;
            _nextClearAllRetryTs = 0;
            _pendingClearAll = true;
            DisposeAllOverlaysLocked();
        }
    }
}
