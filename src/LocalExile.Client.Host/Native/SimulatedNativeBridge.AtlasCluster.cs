namespace LocalExile.Client.Host.Native;

public sealed partial class SimulatedNativeBridge
{
    private const int MaxSimAtlasEmptyNodeRewrites = 256;
    private const int MaxSimAtlasNodeIdChars = 128;

    private readonly List<(uint ReusedStatId, uint TargetStatId)> _simAtlasAlsoGrants = [];
    private readonly List<(string SourcePrefix, string TargetNodeId)> _simAtlasEmptyNodeRewrites = [];
    private readonly List<uint> _simAtlasClusterMarkerStack = [];

    private volatile bool _enableSimulatedAtlasClusterRegistration = true;

    /// <summary>
    /// Controls whether <see cref="SupportsAtlasClusterRegistration"/> reports supported in simulated host tests.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableSimulatedAtlasClusterRegistration
    {
        get => _enableSimulatedAtlasClusterRegistration;
        set => _enableSimulatedAtlasClusterRegistration = value;
    }

    /// <summary>Returns a snapshot of currently registered simulated Atlas cluster also-grant pairs.</summary>
    public IReadOnlyList<(uint ReusedStatId, uint TargetStatId)> GetSimulatedAtlasAlsoGrants()
    {
        lock (_gate)
        {
            return [.. _simAtlasAlsoGrants];
        }
    }

    /// <summary>Returns a snapshot of currently registered simulated Atlas cluster empty-node rewrite rules.</summary>
    public IReadOnlyList<(string SourcePrefix, string TargetNodeId)> GetSimulatedAtlasEmptyNodeRewrites()
    {
        lock (_gate)
        {
            return [.. _simAtlasEmptyNodeRewrites];
        }
    }

    private void ClearSimAtlasClusterStateLocked()
    {
        _simAtlasAlsoGrants.Clear();
        _simAtlasEmptyNodeRewrites.Clear();
        _simAtlasClusterMarkerStack.Clear();
    }

    private static bool IsValidBoundedSimAtlasString(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxSimAtlasNodeIdChars)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\0')
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public bool SupportsAtlasClusterRegistration =>
        EnableSimulatedAtlasClusterRegistration && !Volatile.Read(ref _disposed);

    /// <inheritdoc/>
    public NmStatus RegisterAtlasClusterAlsoGrant(uint reusedStatId, uint targetStatId)
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasClusterRegistration)
        {
            return NmStatus.ErrNotInitialized;
        }

        if (reusedStatId == 0 || targetStatId == 0 || reusedStatId == targetStatId)
        {
            return NmStatus.ErrInvalidArg;
        }

        lock (_gate)
        {
            if (_disposed || !EnableSimulatedAtlasClusterRegistration)
            {
                return NmStatus.ErrNotInitialized;
            }

            int existing = _simAtlasAlsoGrants.FindIndex(p => p.ReusedStatId == reusedStatId);
            if (existing >= 0)
            {
                _simAtlasAlsoGrants.RemoveAt(existing);
            }

            _simAtlasAlsoGrants.Add((reusedStatId, targetStatId));
            return NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public NmStatus ClearAtlasClusterAlsoGrants()
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasClusterRegistration)
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_gate)
        {
            if (_disposed || !EnableSimulatedAtlasClusterRegistration)
            {
                return NmStatus.ErrNotInitialized;
            }

            _simAtlasAlsoGrants.Clear();
            return NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public NmStatus RegisterAtlasClusterEmptyNodeRewrite(string sourcePrefix, string targetNodeId)
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasClusterRegistration)
        {
            return NmStatus.ErrNotInitialized;
        }

        if (!IsValidBoundedSimAtlasString(sourcePrefix) || !IsValidBoundedSimAtlasString(targetNodeId))
        {
            return NmStatus.ErrInvalidArg;
        }

        lock (_gate)
        {
            if (_disposed || !EnableSimulatedAtlasClusterRegistration)
            {
                return NmStatus.ErrNotInitialized;
            }

            int existing = _simAtlasEmptyNodeRewrites.FindIndex(
                r => string.Equals(r.SourcePrefix, sourcePrefix, StringComparison.Ordinal));
            if (existing < 0 && _simAtlasEmptyNodeRewrites.Count >= MaxSimAtlasEmptyNodeRewrites)
            {
                return NmStatus.ErrQueueFull;
            }

            if (existing >= 0)
            {
                _simAtlasEmptyNodeRewrites[existing] = (sourcePrefix, targetNodeId);
                return NmStatus.Ok;
            }

            _simAtlasEmptyNodeRewrites.Add((sourcePrefix, targetNodeId));
            return NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public NmStatus ClearAtlasClusterEmptyNodeRewrites()
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasClusterRegistration)
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_gate)
        {
            if (_disposed || !EnableSimulatedAtlasClusterRegistration)
            {
                return NmStatus.ErrNotInitialized;
            }

            _simAtlasEmptyNodeRewrites.Clear();
            return NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public NmStatus SetAtlasClusterMarkerStatId(uint statId)
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasClusterRegistration)
        {
            return NmStatus.ErrNotInitialized;
        }

        if (statId == 0)
        {
            return NmStatus.Ok;
        }

        lock (_gate)
        {
            if (_disposed || !EnableSimulatedAtlasClusterRegistration)
            {
                return NmStatus.ErrNotInitialized;
            }

            _simAtlasClusterMarkerStack.Remove(statId);
            _simAtlasClusterMarkerStack.Add(statId);
            return NmStatus.Ok;
        }
    }

    /// <summary>
    /// Internal test helper mirroring C++ <c>atlas_cluster_remove_marker_stat_id</c>:
    /// removes a previously stacked marker stat ID, restoring the prior active entry (or 0 if empty).
    /// </summary>
    internal void RemoveAtlasClusterMarkerStatId(uint statId)
    {
        if (statId == 0 || Volatile.Read(ref _disposed))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _simAtlasClusterMarkerStack.Remove(statId);
        }
    }

    /// <inheritdoc/>
    public uint GetAtlasClusterMarkerStatId()
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasClusterRegistration)
        {
            return 0;
        }

        lock (_gate)
        {
            if (_disposed || !EnableSimulatedAtlasClusterRegistration)
            {
                return 0;
            }

            return _simAtlasClusterMarkerStack.Count == 0 ? 0u : _simAtlasClusterMarkerStack[^1];
        }
    }
}
