using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Manages custom loading-screen image pools, dynamic resolvers, and <c>mod.json</c>
/// declarative <c>"loadingScreens"</c> registrations, bridging them to the native
/// <c>AreaLoadingState::PickImage</c> hook.
/// </summary>
public sealed class LoadingScreenService : ILoadingScreenService, IDisposable
{
    private sealed class ResolverEntry
    {
        public required long Id { get; init; }
        public required int Priority { get; init; }
        public required bool OverrideStock { get; init; }
        public required Func<LoadingScreenContext, string?> Resolver { get; init; }
    }

    private sealed class PoolState(string[] paths, LoadingScreenSelectionMode mode, Func<int, int> randomNext)
    {
        private long _seqIndex = -1;

        public string Pick()
        {
            if (paths.Length == 1)
            {
                return paths[0];
            }

            if (mode == LoadingScreenSelectionMode.Sequential)
            {
                long next = Interlocked.Increment(ref _seqIndex);
                int idx = (int)((ulong)next % (ulong)paths.Length);
                return paths[idx];
            }

            int r = randomNext(paths.Length);
            if ((uint)r >= (uint)paths.Length)
            {
                r = 0;
            }

            return paths[r];
        }
    }

    private sealed class RegistrationHandle(LoadingScreenService owner, long id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.RemoveEntry(id);
            }
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    [ThreadStatic]
    private static int s_resolveDepth;

    private readonly INativeBridge _bridge;
    private readonly Action<string, string, string>? _log;
    private readonly Func<int, int> _randomNext;
    private readonly Lock _gate = new();
    private readonly Lock _bridgeSync = new();
    private readonly List<ResolverEntry> _entries = [];
    private readonly List<Action<LoadingScreenContext>> _showingListeners = [];
    private long _nextEntryId;
    private bool _appliedNativeHookInstalled;
    private bool _disposed;

    /// <summary>Creates a new <see cref="LoadingScreenService"/> bound to <paramref name="bridge"/>.</summary>
    public LoadingScreenService(
        INativeBridge bridge,
        Action<string, string, string>? log = null,
        Func<int, int>? randomNext = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _log = log;
        _randomNext = randomNext ?? (max => Random.Shared.Next(max));
    }

    /// <summary>Number of currently registered resolvers/pools (for diagnostics and tests).</summary>
    public int ActiveResolverCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <inheritdoc/>
    public event Action<LoadingScreenContext>? LoadingScreenShowing
    {
        add
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _showingListeners.Add(value);
            }

            SyncNativeHook();
        }
        remove
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                _showingListeners.Remove(value);
            }

            SyncNativeHook();
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterPool(
        IEnumerable<string> virtualImagePaths,
        LoadingScreenSelectionMode mode,
        Func<LoadingScreenContext, bool>? predicate = null,
        int priority = 0,
        bool overrideStock = true) =>
        RegisterPool(virtualImagePaths, new LoadingScreenPoolOptions(mode, predicate, priority, overrideStock));

    /// <inheritdoc/>
    public IDisposable RegisterPool(IEnumerable<string> virtualImagePaths, LoadingScreenPoolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(virtualImagePaths);
        LoadingScreenPoolOptions opt = options ?? new LoadingScreenPoolOptions();
        string[] normalized = NormalizePool(virtualImagePaths);
        if (normalized.Length == 0)
        {
            return NoopDisposable.Instance;
        }

        var pool = new PoolState(normalized, opt.Mode, _randomNext);
        Func<LoadingScreenContext, bool>? predicate = opt.Predicate;
        return RegisterResolver(ctx =>
        {
            if (predicate is not null && !predicate(ctx))
            {
                return null;
            }

            return pool.Pick();
        }, opt.Priority, opt.OverrideStock);
    }

    /// <inheritdoc/>
    public IDisposable RegisterResolver(
        Func<LoadingScreenContext, string?> resolver,
        int priority = 0,
        bool overrideStock = true)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        long id;
        lock (_gate)
        {
            if (_disposed)
            {
                return NoopDisposable.Instance;
            }

            id = Interlocked.Increment(ref _nextEntryId);
            _entries.Add(new ResolverEntry
            {
                Id = id,
                Priority = priority,
                OverrideStock = overrideStock,
                Resolver = resolver,
            });
            SortEntriesLocked();
        }

        SyncNativeHook();
        return new RegistrationHandle(this, id);
    }

    /// <summary>
    /// Registers declarative <c>mod.json</c> <c>"loadingScreens"</c> pools for a mod.
    /// Precedence within the config is <c>byAreaId</c> &gt; <c>byAct</c> &gt; <c>globalPool</c>.
    /// </summary>
    public IDisposable RegisterDeclarative(LoadingScreenManifestConfig config, string modId)
    {
        ArgumentNullException.ThrowIfNull(config);

        Dictionary<string, PoolState>? byArea = null;
        if (config.ByAreaId is { Count: > 0 })
        {
            var dict = new Dictionary<string, PoolState>(StringComparer.OrdinalIgnoreCase);
            foreach ((string areaId, IReadOnlyList<string> paths) in config.ByAreaId)
            {
                if (string.IsNullOrWhiteSpace(areaId) || paths is null)
                {
                    continue;
                }

                string[] normalized = NormalizePool(paths);
                if (normalized.Length > 0)
                {
                    dict[areaId.Trim()] = new PoolState(normalized, config.Mode, _randomNext);
                }
            }

            if (dict.Count > 0)
            {
                byArea = dict;
            }
        }

        Dictionary<int, PoolState>? byAct = null;
        if (config.ByAct is { Count: > 0 })
        {
            var dict = new Dictionary<int, PoolState>();
            foreach ((int act, IReadOnlyList<string> paths) in config.ByAct)
            {
                if (paths is null)
                {
                    continue;
                }

                string[] normalized = NormalizePool(paths);
                if (normalized.Length > 0)
                {
                    dict[act] = new PoolState(normalized, config.Mode, _randomNext);
                }
            }

            if (dict.Count > 0)
            {
                byAct = dict;
            }
        }

        PoolState? globalPool = null;
        if (config.GlobalPool is { Count: > 0 })
        {
            string[] normalized = NormalizePool(config.GlobalPool);
            if (normalized.Length > 0)
            {
                globalPool = new PoolState(normalized, config.Mode, _randomNext);
            }
        }

        if (byArea is null && byAct is null && globalPool is null)
        {
            return NoopDisposable.Instance;
        }

        _log?.Invoke(
            "INFO",
            modId,
            $"Registered declarative loadingScreens (byAreaId={byArea?.Count ?? 0}, byAct={byAct?.Count ?? 0}, "
            + $"global={(globalPool is not null ? "yes" : "no")}, mode={config.Mode}, "
            + $"priority={config.Priority}, overrideStock={config.OverrideStock}).");

        return RegisterResolver(ctx =>
        {
            if (byArea is not null
                && !string.IsNullOrEmpty(ctx.AreaId)
                && byArea.TryGetValue(ctx.AreaId, out PoolState? areaPool))
            {
                return areaPool.Pick();
            }

            if (byAct is not null && byAct.TryGetValue(ctx.Act, out PoolState? actPool))
            {
                return actPool.Pick();
            }

            return globalPool?.Pick();
        }, config.Priority, config.OverrideStock);
    }

    /// <summary>
    /// Evaluates listeners and priority-ordered resolvers for <paramref name="context"/>,
    /// returning a normalized virtual <c>.dds</c> path or <c>null</c> to fall back to stock.
    /// </summary>
    public string? Resolve(LoadingScreenContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        s_resolveDepth++;
        try
        {
            ResolverEntry[] entriesSnapshot;
            Action<LoadingScreenContext>[] listenersSnapshot;
            lock (_gate)
            {
                if (_disposed)
                {
                    return null;
                }

                entriesSnapshot = _entries.Count > 0 ? [.. _entries] : [];
                listenersSnapshot = _showingListeners.Count > 0 ? [.. _showingListeners] : [];
            }

            foreach (Action<LoadingScreenContext> listener in listenersSnapshot)
            {
                try
                {
                    listener(context);
                }
                catch (Exception ex)
                {
                    _log?.Invoke("WARN", "LoadingScreens", $"LoadingScreenShowing listener threw: {ex.Message}");
                }
            }

            bool hasStock = !string.IsNullOrWhiteSpace(context.StockImagePath);
            foreach (ResolverEntry entry in entriesSnapshot)
            {
                if (!entry.OverrideStock && hasStock)
                {
                    continue;
                }

                string? candidate;
                try
                {
                    candidate = entry.Resolver(context);
                }
                catch (Exception ex)
                {
                    _log?.Invoke("WARN", "LoadingScreens", $"LoadingScreen resolver threw: {ex.Message}");
                    continue;
                }

                string? normalized = NormalizeVirtualPath(candidate);
                if (normalized is not null)
                {
                    return normalized;
                }
            }

            return null;
        }
        finally
        {
            s_resolveDepth--;
        }
    }

    /// <summary>
    /// Normalizes a virtual loading-screen path (converting backslashes to forward slashes,
    /// trimming whitespace and leading slashes, rejecting empty/traversal/control-char paths).
    /// Returns <c>null</c> if invalid.
    /// </summary>
    public static string? NormalizeVirtualPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string normalized = rawPath.Trim().Replace('\\', '/');
        while (normalized.StartsWith('/'))
        {
            normalized = normalized[1..];
        }

        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }

        if (normalized.Length <= 4
            || normalized.EndsWith('/')
            || !normalized.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
            || Encoding.UTF8.GetByteCount(normalized) > 511)
        {
            return null;
        }

        foreach (char c in normalized)
        {
            if (c < 0x20 || c == 0x7F || c == ':')
            {
                return null;
            }
        }

        foreach (string segment in normalized.Split('/'))
        {
            if (segment is ".." or ".")
            {
                return null;
            }
        }

        return normalized;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _entries.Clear();
            _showingListeners.Clear();
        }

        SyncNativeHook();
    }

    private void RemoveEntry(long id)
    {
        lock (_gate)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Id == id)
                {
                    _entries.RemoveAt(i);
                    break;
                }
            }
        }

        SyncNativeHook();
    }

    // Serializes native bridge arm/disarm calls; re-entrant calls from Resolve() defer to ThreadPool
    // so the native callback thread never blocks on _bridgeSync while another thread drains callbacks.
    private void SyncNativeHook()
    {
        if (s_resolveDepth > 0)
        {
            ThreadPool.QueueUserWorkItem(
                static state => ((LoadingScreenService)state!).SyncNativeHook(),
                this,
                preferLocal: false);
            return;
        }

        lock (_bridgeSync)
        {
            while (true)
            {
                bool wantInstalled;
                lock (_gate)
                {
                    wantInstalled = !_disposed && (_entries.Count > 0 || _showingListeners.Count > 0);
                }

                if (wantInstalled == _appliedNativeHookInstalled)
                {
                    return;
                }

                _bridge.SetLoadingScreenResolver(wantInstalled ? Resolve : null);
                _appliedNativeHookInstalled = wantInstalled;
            }
        }
    }

    private void SortEntriesLocked()
    {
        _entries.Sort(static (a, b) =>
        {
            int cmp = b.Priority.CompareTo(a.Priority);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });
    }

    private static string[] NormalizePool(IEnumerable<string> rawPaths)
    {
        var list = new List<string>();
        foreach (string p in rawPaths)
        {
            string? norm = NormalizeVirtualPath(p);
            if (norm is not null)
            {
                list.Add(norm);
            }
        }

        return [.. list];
    }
}
