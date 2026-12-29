using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Managed <see cref="IAtlasExtensionService"/> wrapping the <c>nm_atlas_cluster_*</c> exports on
/// <see cref="INativeBridge"/> with per-handle tracking and deterministic clear-and-replay isolation so one mod
/// unloading never wipes another active mod's Atlas cluster jewel registrations.
/// </summary>
public sealed class AtlasExtensionService : IAtlasExtensionService, IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly Action<string, string, string>? _log;
    private readonly object _gate = new();
    private readonly List<AlsoGrantHandle> _alsoGrants = [];
    private readonly List<EmptyNodeRewriteHandle> _emptyNodeRewrites = [];
    private readonly List<MarkerStatHandle> _markerStats = [];
    private bool _disposed;

    /// <summary>Creates a new <see cref="AtlasExtensionService"/> backed by <paramref name="bridge"/>.</summary>
    public AtlasExtensionService(INativeBridge bridge, Action<string, string, string>? log = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _log = log;
    }

    /// <inheritdoc />
    public bool IsSupported => !Volatile.Read(ref _disposed) && _bridge.SupportsAtlasClusterRegistration;

    /// <inheritdoc />
    public IAtlasExtensionHandle RegisterAlsoGrant(AtlasAlsoGrantRegistration registration)
    {
        NullAtlasExtensionService.ValidateAlsoGrant(registration);
        lock (_gate)
        {
            if (_disposed || !_bridge.SupportsAtlasClusterRegistration)
            {
                return NullAtlasExtensionService.Instance.RegisterAlsoGrant(registration);
            }

            NmStatus status = _bridge.RegisterAtlasClusterAlsoGrant(
                registration.ReusedStatId,
                registration.TargetStatId);
            if (status != NmStatus.Ok)
            {
                _log?.Invoke(
                    "WARN",
                    "AtlasExtensions",
                    $"RegisterAlsoGrant({registration.ReusedStatId} -> {registration.TargetStatId}) " +
                    $"failed with {status}.");
                return NullAtlasExtensionService.Instance.RegisterAlsoGrant(registration);
            }

            var handle = new AlsoGrantHandle(this, registration);
            _alsoGrants.Add(handle);
            return handle;
        }
    }

    /// <inheritdoc />
    public IAtlasExtensionHandle RegisterAlsoGrant(uint reusedStatId, uint targetStatId) =>
        RegisterAlsoGrant(new AtlasAlsoGrantRegistration(reusedStatId, targetStatId));

    /// <inheritdoc />
    public IAtlasExtensionHandle RegisterEmptyNodeRewrite(AtlasEmptyNodeRewriteRegistration registration)
    {
        NullAtlasExtensionService.ValidateEmptyNodeRewrite(registration);
        lock (_gate)
        {
            if (_disposed || !_bridge.SupportsAtlasClusterRegistration)
            {
                return NullAtlasExtensionService.Instance.RegisterEmptyNodeRewrite(registration);
            }

            NmStatus status = _bridge.RegisterAtlasClusterEmptyNodeRewrite(
                registration.SourcePrefix,
                registration.TargetNodeId);
            if (status != NmStatus.Ok)
            {
                _log?.Invoke(
                    "WARN",
                    "AtlasExtensions",
                    $"RegisterEmptyNodeRewrite('{registration.SourcePrefix}' -> '{registration.TargetNodeId}') " +
                    $"failed with {status}.");
                return NullAtlasExtensionService.Instance.RegisterEmptyNodeRewrite(registration);
            }

            var handle = new EmptyNodeRewriteHandle(this, registration);
            _emptyNodeRewrites.Add(handle);
            return handle;
        }
    }

    /// <inheritdoc />
    public IAtlasExtensionHandle RegisterEmptyNodeRewrite(string sourcePrefix, string targetNodeId) =>
        RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration(sourcePrefix, targetNodeId));

    /// <inheritdoc />
    public IAtlasExtensionHandle SetMarkerStatId(uint statId)
    {
        NullAtlasExtensionService.ValidateMarkerStatId(statId);
        lock (_gate)
        {
            if (_disposed || !_bridge.SupportsAtlasClusterRegistration)
            {
                return NullAtlasExtensionService.Instance.SetMarkerStatId(statId);
            }

            NmStatus status = _bridge.SetAtlasClusterMarkerStatId(statId);
            if (status != NmStatus.Ok)
            {
                _log?.Invoke(
                    "WARN",
                    "AtlasExtensions",
                    $"SetMarkerStatId({statId}) failed with {status}.");
                return NullAtlasExtensionService.Instance.SetMarkerStatId(statId);
            }

            var handle = new MarkerStatHandle(this, statId);
            _markerStats.Add(handle);
            return handle;
        }
    }

    /// <inheritdoc />
    public uint GetMarkerStatId()
    {
        if (Volatile.Read(ref _disposed))
        {
            return 0;
        }

        lock (_gate)
        {
            if (_disposed || !_bridge.SupportsAtlasClusterRegistration)
            {
                return 0;
            }

            return _bridge.GetAtlasClusterMarkerStatId();
        }
    }

    /// <summary>
    /// Removes a batch of handles (for example, all registrations owned by an unloading mod) under a single lock,
    /// replaying remaining active registrations at most once per category.
    /// </summary>
    internal void UnregisterBatch(IReadOnlyList<IAtlasExtensionHandle> handles)
    {
        if (handles.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            bool replayAlsoGrants = false;
            bool replayEmptyRewrites = false;
            bool replayMarkerStat = false;

            for (int i = 0; i < handles.Count; i++)
            {
                switch (handles[i])
                {
                    case AlsoGrantHandle alsoGrant when _alsoGrants.Remove(alsoGrant):
                        alsoGrant.MarkUnregistered();
                        replayAlsoGrants = true;
                        break;
                    case EmptyNodeRewriteHandle rewrite when _emptyNodeRewrites.Remove(rewrite):
                        rewrite.MarkUnregistered();
                        replayEmptyRewrites = true;
                        break;
                    case MarkerStatHandle marker when _markerStats.Remove(marker):
                        marker.MarkUnregistered();
                        replayMarkerStat = true;
                        break;
                }
            }

            if (_disposed || !_bridge.SupportsAtlasClusterRegistration)
            {
                return;
            }

            if (replayAlsoGrants)
            {
                ReplayAlsoGrantsLocked();
            }

            if (replayEmptyRewrites)
            {
                ReplayEmptyNodeRewritesLocked();
            }

            if (replayMarkerStat)
            {
                ReplayMarkerStatLocked();
            }
        }
    }

    private void UnregisterAlsoGrant(AlsoGrantHandle handle)
    {
        lock (_gate)
        {
            if (!_alsoGrants.Remove(handle))
            {
                return;
            }

            handle.MarkUnregistered();
            if (!_disposed && _bridge.SupportsAtlasClusterRegistration)
            {
                ReplayAlsoGrantsLocked();
            }
        }
    }

    private void UnregisterEmptyNodeRewrite(EmptyNodeRewriteHandle handle)
    {
        lock (_gate)
        {
            if (!_emptyNodeRewrites.Remove(handle))
            {
                return;
            }

            handle.MarkUnregistered();
            if (!_disposed && _bridge.SupportsAtlasClusterRegistration)
            {
                ReplayEmptyNodeRewritesLocked();
            }
        }
    }

    private void UnregisterMarkerStat(MarkerStatHandle handle)
    {
        lock (_gate)
        {
            if (!_markerStats.Remove(handle))
            {
                return;
            }

            handle.MarkUnregistered();
            if (!_disposed && _bridge.SupportsAtlasClusterRegistration)
            {
                ReplayMarkerStatLocked();
            }
        }
    }

    private void ReplayAlsoGrantsLocked()
    {
        NmStatus clearStatus = _bridge.ClearAtlasClusterAlsoGrants();
        if (clearStatus != NmStatus.Ok)
        {
            _log?.Invoke(
                "WARN",
                "AtlasExtensions",
                $"ClearAtlasClusterAlsoGrants during replay failed with {clearStatus}.");
        }

        for (int i = 0; i < _alsoGrants.Count; i++)
        {
            AtlasAlsoGrantRegistration reg = _alsoGrants[i].Registration;
            NmStatus status = _bridge.RegisterAtlasClusterAlsoGrant(reg.ReusedStatId, reg.TargetStatId);
            if (status != NmStatus.Ok)
            {
                _log?.Invoke(
                    "WARN",
                    "AtlasExtensions",
                    $"Replay RegisterAlsoGrant({reg.ReusedStatId} -> {reg.TargetStatId}) failed with {status}.");
            }
        }
    }

    private void ReplayEmptyNodeRewritesLocked()
    {
        NmStatus clearStatus = _bridge.ClearAtlasClusterEmptyNodeRewrites();
        if (clearStatus != NmStatus.Ok)
        {
            _log?.Invoke(
                "WARN",
                "AtlasExtensions",
                $"ClearAtlasClusterEmptyNodeRewrites during replay failed with {clearStatus}.");
        }

        for (int i = 0; i < _emptyNodeRewrites.Count; i++)
        {
            AtlasEmptyNodeRewriteRegistration reg = _emptyNodeRewrites[i].Registration;
            NmStatus status = _bridge.RegisterAtlasClusterEmptyNodeRewrite(reg.SourcePrefix, reg.TargetNodeId);
            if (status != NmStatus.Ok)
            {
                _log?.Invoke(
                    "WARN",
                    "AtlasExtensions",
                    $"Replay RegisterEmptyNodeRewrite('{reg.SourcePrefix}' -> '{reg.TargetNodeId}') " +
                    $"failed with {status}.");
            }
        }
    }

    private void ReplayMarkerStatLocked()
    {
        if (_markerStats.Count == 0)
        {
            return;
        }

        uint activeStatId = _markerStats[^1].StatId;
        NmStatus status = _bridge.SetAtlasClusterMarkerStatId(activeStatId);
        if (status != NmStatus.Ok)
        {
            _log?.Invoke(
                "WARN",
                "AtlasExtensions",
                $"Replay SetMarkerStatId({activeStatId}) failed with {status}.");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            for (int i = 0; i < _alsoGrants.Count; i++)
            {
                _alsoGrants[i].MarkUnregistered();
            }

            for (int i = 0; i < _emptyNodeRewrites.Count; i++)
            {
                _emptyNodeRewrites[i].MarkUnregistered();
            }

            for (int i = 0; i < _markerStats.Count; i++)
            {
                _markerStats[i].MarkUnregistered();
            }

            _alsoGrants.Clear();
            _emptyNodeRewrites.Clear();
            _markerStats.Clear();

            if (_bridge.SupportsAtlasClusterRegistration)
            {
                _bridge.ClearAtlasClusterAlsoGrants();
                _bridge.ClearAtlasClusterEmptyNodeRewrites();
            }
        }
    }

    private sealed class AlsoGrantHandle(
        AtlasExtensionService owner,
        AtlasAlsoGrantRegistration registration) : IAtlasExtensionHandle
    {
        private int _unregistered;

        public AtlasAlsoGrantRegistration Registration { get; } = registration;
        public bool IsRegistered => Volatile.Read(ref _unregistered) == 0 && owner.IsSupported;

        internal void MarkUnregistered() => Volatile.Write(ref _unregistered, 1);

        public void Unregister()
        {
            if (Interlocked.Exchange(ref _unregistered, 1) == 0)
            {
                owner.UnregisterAlsoGrant(this);
            }
        }

        public void Dispose() => Unregister();
    }

    private sealed class EmptyNodeRewriteHandle(
        AtlasExtensionService owner,
        AtlasEmptyNodeRewriteRegistration registration) : IAtlasExtensionHandle
    {
        private int _unregistered;

        public AtlasEmptyNodeRewriteRegistration Registration { get; } = registration;
        public bool IsRegistered => Volatile.Read(ref _unregistered) == 0 && owner.IsSupported;

        internal void MarkUnregistered() => Volatile.Write(ref _unregistered, 1);

        public void Unregister()
        {
            if (Interlocked.Exchange(ref _unregistered, 1) == 0)
            {
                owner.UnregisterEmptyNodeRewrite(this);
            }
        }

        public void Dispose() => Unregister();
    }

    private sealed class MarkerStatHandle(AtlasExtensionService owner, uint statId) : IAtlasExtensionHandle
    {
        private int _unregistered;

        public uint StatId { get; } = statId;
        public bool IsRegistered => Volatile.Read(ref _unregistered) == 0 && owner.IsSupported;

        internal void MarkUnregistered() => Volatile.Write(ref _unregistered, 1);

        public void Unregister()
        {
            if (Interlocked.Exchange(ref _unregistered, 1) == 0)
            {
                owner.UnregisterMarkerStat(this);
            }
        }

        public void Dispose() => Unregister();
    }
}
