using System.Security.Cryptography;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Host implementation of <see cref="ICustomStashTabService"/> (Path A grid-backed native custom stash tabs).
/// Coordinates multi-mod slot registrations by tab name, generates copyright-safe procedural DDS backdrops
/// with recessed slot sockets into the in-memory file overlay, and syncs the active <c>StashGridPage</c>
/// lazily when the stash is open.
/// </summary>
public sealed class CustomStashTabService : ICustomStashTabService, IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly IFileOverlayService _files;
    private readonly Action<string, string, string>? _log;
    private readonly Lock _gate = new();

    private readonly Dictionary<string, TabBucket> _tabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IDisposable> _activeBackdropOverlays = [];
    private long _version;
    private AppliedState? _lastApplied;
    private bool _disposed;

    private sealed class TabBucket(string tabName)
    {
        public string TabName { get; } = tabName;
        public List<(long Id, CustomStashTabSlotDeclaration Slot)> Slots { get; } = [];
        public List<(long Id, CustomStashTabOptions Options)> OptionsStack { get; } = [];
        public CustomStashTabOptions EffectiveOptions =>
            OptionsStack.Count > 0 ? OptionsStack[^1].Options : new CustomStashTabOptions(TabName);
    }

    private sealed record AppliedState(
        nint PageHandle,
        uint TabIndex,
        uint InventoryId,
        long Version,
        int PageW,
        int PageH,
        bool IsQuad,
        string? BackdropPath);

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

    private long _nextRegId;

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
    public IDisposable RegisterSlot(string tabName, CustomStashTabSlotDeclaration slot, CustomStashTabOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabName);
        ArgumentNullException.ThrowIfNull(slot);
        return RegisterSlots(tabName, [slot], options);
    }

    /// <inheritdoc/>
    public IDisposable RegisterSlots(string tabName, IEnumerable<CustomStashTabSlotDeclaration> slots, CustomStashTabOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabName);
        ArgumentNullException.ThrowIfNull(slots);
        var list = slots.ToList();
        if (list.Count == 0 && options is null)
        {
            return EmptyDisposable.Instance;
        }

        long regId;
        lock (_gate)
        {
            if (_disposed)
            {
                return EmptyDisposable.Instance;
            }

            regId = Interlocked.Increment(ref _nextRegId);
            if (!_tabs.TryGetValue(tabName, out TabBucket? bucket))
            {
                bucket = new TabBucket(tabName);
                _tabs[tabName] = bucket;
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
        }

        return new RegistrationHandle(() => Unregister(tabName, regId));
    }

    /// <inheritdoc/>
    public IDisposable ConfigureTab(string tabName, CustomStashTabOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabName);
        ArgumentNullException.ThrowIfNull(options);
        return RegisterSlots(tabName, [], options);
    }

    private void Unregister(string tabName, long regId)
    {
        bool shouldClearAll = false;
        lock (_gate)
        {
            if (_tabs.TryGetValue(tabName, out TabBucket? bucket))
            {
                bucket.Slots.RemoveAll(e => e.Id == regId);
                bucket.OptionsStack.RemoveAll(e => e.Id == regId);
                if (bucket.Slots.Count == 0 && bucket.OptionsStack.Count == 0)
                {
                    _tabs.Remove(tabName);
                }
            }

            _version++;
            shouldClearAll = _tabs.Count == 0 && _lastApplied is not null;
        }

        if (shouldClearAll && _bridge.SupportsCustomStashTabs)
        {
            ClearAppliedAndOverlays();
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<CustomStashTabSlotLayout> PlanLayout(string tabName, float pageWidth, float pageHeight, bool isQuad)
    {
        if (string.IsNullOrWhiteSpace(tabName))
        {
            return [];
        }

        List<CustomStashTabSlotDeclaration> decls;
        CustomStashTabOptions options;
        lock (_gate)
        {
            if (!_tabs.TryGetValue(tabName, out TabBucket? bucket) || bucket.Slots.Count == 0)
            {
                return [];
            }

            decls = bucket.Slots.Select(e => e.Slot).ToList();
            options = bucket.EffectiveOptions;
        }

        return CustomStashTabLayoutPlanner.Plan(decls, pageWidth, pageHeight, isQuad, options);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetRegisteredTabNames()
    {
        lock (_gate)
        {
            return [.. _tabs.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <inheritdoc/>
    public void SyncActiveTab()
    {
        if (!_bridge.SupportsCustomStashTabs)
        {
            return;
        }

        bool hasTabs;
        long currentVersion;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            hasTabs = _tabs.Count > 0;
            currentVersion = _version;
        }

        if (!hasTabs)
        {
            if (_lastApplied is not null)
            {
                ClearAppliedAndOverlays();
            }
            return;
        }

        if (!_bridge.TryGetActiveCustomStashPage(StashKind.Personal, out CustomStashTabPageInfo page))
        {
            return;
        }

        // Fast-path: nothing changed on the currently displayed page.
        int pageW = (int)MathF.Round(page.PageWidth);
        int pageH = (int)MathF.Round(page.PageHeight);
        AppliedState? prev = _lastApplied;
        if (prev is not null
            && prev.PageHandle == page.PageHandle
            && prev.TabIndex == page.TabIndex
            && prev.InventoryId == page.InventoryId
            && prev.Version == currentVersion
            && prev.PageW == pageW
            && prev.PageH == pageH
            && prev.IsQuad == page.IsQuad
            && page.IsCustom)
        {
            return;
        }

        // Look up tab name by server tab index.
        IReadOnlyList<StashTabInfo> tabs = _bridge.GetStashTabs(StashMode.Personal);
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
            return;
        }

        List<CustomStashTabSlotDeclaration>? decls = null;
        CustomStashTabOptions? options = null;
        lock (_gate)
        {
            if (_tabs.TryGetValue(match.Name, out TabBucket? bucket) && bucket.Slots.Count > 0)
            {
                decls = bucket.Slots.Select(e => e.Slot).ToList();
                options = bucket.EffectiveOptions;
            }
        }

        if (decls is null || options is null)
        {
            // Switched to a non-custom grid tab: if this page previously had a custom layout, revert it.
            if (page.IsCustom)
            {
                _bridge.ClearCustomStashLayout(page.PageHandle);
                if (prev?.PageHandle == page.PageHandle)
                {
                    _lastApplied = null;
                }
            }
            return;
        }

        IReadOnlyList<CustomStashTabSlotLayout> planned;
        try
        {
            planned = CustomStashTabLayoutPlanner.Plan(decls, page.PageWidth, page.PageHeight, page.IsQuad, options);
        }
        catch (Exception ex)
        {
            _log?.Invoke("ERROR", "custom_stash", $"Failed to plan custom stash tab '{match.Name}': {ex.Message}");
            return;
        }

        string? backdropPath = options.BackdropVfsPath;
        if (string.IsNullOrWhiteSpace(backdropPath) && pageW > 0 && pageH > 0)
        {
            backdropPath = EnsureProceduralBackdrop(match.Name, pageW, pageH, planned, options.DrawSlotSockets);
        }

        NmStatus st = _bridge.ApplyCustomStashLayout(
            page.PageHandle,
            backdropPath,
            planned is CustomStashTabSlotLayout[] arr ? arr : planned.ToArray());

        if (st == NmStatus.Ok)
        {
            _lastApplied = new AppliedState(
                page.PageHandle, page.TabIndex, page.InventoryId, currentVersion, pageW, pageH, page.IsQuad, backdropPath);
            _log?.Invoke("INFO", "custom_stash", $"Applied custom layout for tab '{match.Name}' (idx={page.TabIndex}, slots={planned.Count}, quad={page.IsQuad}).");
        }
        else
        {
            _log?.Invoke("WARN", "custom_stash", $"ApplyCustomStashLayout failed for tab '{match.Name}' (status={st}).");
        }
    }

    private string? EnsureProceduralBackdrop(
        string tabName,
        int pageW,
        int pageH,
        IReadOnlyList<CustomStashTabSlotLayout> slots,
        bool drawSlotSockets)
    {
        // Round dimensions down to safe even bounds capped at 1024 for fast encoding.
        int texW = Math.Clamp(pageW, 64, 1024);
        int texH = Math.Clamp(pageH, 64, 1024);

        // Scale slot positions if the backdrop texture was clamped below pageW/pageH.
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
        keyBuilder.Append(tabName).Append('|').Append(texW).Append('x').Append(texH).Append('|').Append(drawSlotSockets ? '1' : '0');
        foreach (CustomStashTabSlotLayout s in scaledSlots)
        {
            keyBuilder.Append('|').Append(s.Key).Append('@').Append((int)s.X).Append(',').Append((int)s.Y).Append(',').Append((int)s.CellSizePx);
        }
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyBuilder.ToString())))[..12].ToLowerInvariant();
        string vfsPath = $"Art/Textures/Interface/2D/CustomStash/tab_{hash}.dds";

        byte[] rgba = CustomStashTabLayoutPlanner.RenderBackdropRgba32(texW, texH, scaledSlots, drawSlotSockets);
        CustomStashTabLayoutPlanner.EncodeBackdropDds(rgba, texW, texH, out byte[] ddsBytes, out byte[] headerBytes);

        lock (_gate)
        {
            ClearBackdropOverlaysLocked();
            _activeBackdropOverlays.Add(_files.RegisterVirtualFile(vfsPath, ddsBytes));
            _activeBackdropOverlays.Add(_files.RegisterVirtualFile(vfsPath + ".header", headerBytes));
        }

        return vfsPath;
    }

    private void ClearAppliedAndOverlays()
    {
        if (_bridge.SupportsCustomStashTabs)
        {
            _bridge.ClearCustomStashLayout(0);
        }

        lock (_gate)
        {
            _lastApplied = null;
            ClearBackdropOverlaysLocked();
        }
    }

    private void ClearBackdropOverlaysLocked()
    {
        foreach (IDisposable handle in _activeBackdropOverlays)
        {
            handle.Dispose();
        }
        _activeBackdropOverlays.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _tabs.Clear();
        }

        ClearAppliedAndOverlays();
    }
}
