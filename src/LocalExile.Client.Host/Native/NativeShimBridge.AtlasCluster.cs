using System.Buffers;
using System.Text;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// Dynamic export bindings for the generic Atlas Cluster Jewel registration C ABI
/// (<c>nm_atlas_cluster_*</c>) exported directly from <c>LocalExile.ClientHost.dll</c>.
/// Resolved lazily via <see cref="ResolveClientHostExport"/> so the main
/// <c>nm_abi_table_t</c> layout stays untouched.
/// Note: <c>_phase1Gate</c> is intentionally held across <see cref="EnsureAtlasClusterExportsResolved"/>
/// and the native call to match <c>NativeShimBridge</c> disposal/init serialization.
/// </summary>
public sealed unsafe partial class NativeShimBridge
{
    private const int MaxAtlasNodeIdChars = 128;

    private static readonly object s_atlasClusterExportLock = new();
    private static int s_atlasClusterExportsResolved;
    private static delegate* unmanaged[Cdecl]<uint, uint, NmStatus> s_atlasClusterRegisterAlsoGrant;
    private static delegate* unmanaged[Cdecl]<NmStatus> s_atlasClusterClearAlsoGrants;
    private static delegate* unmanaged[Cdecl]<byte*, byte*, NmStatus> s_atlasClusterRegisterEmptyNodeRewrite;
    private static delegate* unmanaged[Cdecl]<NmStatus> s_atlasClusterClearEmptyNodeRewrites;
    private static delegate* unmanaged[Cdecl]<uint, NmStatus> s_atlasClusterSetMarkerStatId;
    private static delegate* unmanaged[Cdecl]<uint> s_atlasClusterGetMarkerStatId;

    private static bool EnsureAtlasClusterExportsResolved()
    {
        if (Volatile.Read(ref s_atlasClusterExportsResolved) != 0)
        {
            return true;
        }

        lock (s_atlasClusterExportLock)
        {
            if (s_atlasClusterExportsResolved != 0)
            {
                return true;
            }

            nint regAlso = ResolveClientHostExport("nm_atlas_cluster_register_also_grant");
            nint clrAlso = ResolveClientHostExport("nm_atlas_cluster_clear_also_grants");
            nint regRewrite = ResolveClientHostExport("nm_atlas_cluster_register_empty_node_rewrite");
            nint clrRewrite = ResolveClientHostExport("nm_atlas_cluster_clear_empty_node_rewrites");
            nint setMarker = ResolveClientHostExport("nm_atlas_cluster_set_marker_stat_id");
            nint getMarker = ResolveClientHostExport("nm_atlas_cluster_get_marker_stat_id");

            s_atlasClusterRegisterAlsoGrant = (delegate* unmanaged[Cdecl]<uint, uint, NmStatus>)regAlso;
            s_atlasClusterClearAlsoGrants = (delegate* unmanaged[Cdecl]<NmStatus>)clrAlso;
            s_atlasClusterRegisterEmptyNodeRewrite = (delegate* unmanaged[Cdecl]<byte*, byte*, NmStatus>)regRewrite;
            s_atlasClusterClearEmptyNodeRewrites = (delegate* unmanaged[Cdecl]<NmStatus>)clrRewrite;
            s_atlasClusterSetMarkerStatId = (delegate* unmanaged[Cdecl]<uint, NmStatus>)setMarker;
            s_atlasClusterGetMarkerStatId = (delegate* unmanaged[Cdecl]<uint>)getMarker;

            // Only latch once every export resolves so a transient/missing DLL load can be retried.
            bool allResolved = regAlso != nint.Zero && clrAlso != nint.Zero && regRewrite != nint.Zero &&
                clrRewrite != nint.Zero && setMarker != nint.Zero && getMarker != nint.Zero;
            if (allResolved)
            {
                Volatile.Write(ref s_atlasClusterExportsResolved, 1);
            }
            return allResolved;
        }
    }

    private static bool IsValidBoundedAtlasString(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxAtlasNodeIdChars)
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

    private bool IsAtlasClusterBridgeAlive() =>
        _phase1Gate is not null && !Volatile.Read(ref _disposed) && _table is not null;

    private bool IsAtlasClusterBuildSupportedLocked() =>
        !Volatile.Read(ref _disposed) && _table is not null && NativeBuildId == NmBuildId.Build3293d328228;

    /// <inheritdoc/>
    public bool SupportsAtlasClusterRegistration
    {
        get
        {
            if (!IsAtlasClusterBridgeAlive())
            {
                return false;
            }

            lock (_phase1Gate)
            {
                if (!IsAtlasClusterBuildSupportedLocked())
                {
                    return false;
                }

                return EnsureAtlasClusterExportsResolved();
            }
        }
    }

    /// <inheritdoc/>
    public NmStatus RegisterAtlasClusterAlsoGrant(uint reusedStatId, uint targetStatId)
    {
        if (!IsAtlasClusterBridgeAlive())
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_phase1Gate)
        {
            if (!IsAtlasClusterBuildSupportedLocked())
            {
                return NmStatus.ErrNotInitialized;
            }

            if (!EnsureAtlasClusterExportsResolved() || s_atlasClusterRegisterAlsoGrant is null)
            {
                return NmStatus.ErrNotInitialized;
            }

            return s_atlasClusterRegisterAlsoGrant(reusedStatId, targetStatId);
        }
    }

    /// <inheritdoc/>
    public NmStatus ClearAtlasClusterAlsoGrants()
    {
        if (!IsAtlasClusterBridgeAlive())
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_phase1Gate)
        {
            if (!IsAtlasClusterBuildSupportedLocked())
            {
                return NmStatus.ErrNotInitialized;
            }

            if (!EnsureAtlasClusterExportsResolved() || s_atlasClusterClearAlsoGrants is null)
            {
                return NmStatus.ErrNotInitialized;
            }

            return s_atlasClusterClearAlsoGrants();
        }
    }

    /// <inheritdoc/>
    public NmStatus RegisterAtlasClusterEmptyNodeRewrite(string sourcePrefix, string targetNodeId)
    {
        if (!IsAtlasClusterBridgeAlive())
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_phase1Gate)
        {
            if (!IsAtlasClusterBuildSupportedLocked())
            {
                return NmStatus.ErrNotInitialized;
            }

            if (!EnsureAtlasClusterExportsResolved() || s_atlasClusterRegisterEmptyNodeRewrite is null)
            {
                return NmStatus.ErrNotInitialized;
            }

            if (!IsValidBoundedAtlasString(sourcePrefix) || !IsValidBoundedAtlasString(targetNodeId))
            {
                return NmStatus.ErrInvalidArg;
            }

            int prefixMax = Encoding.UTF8.GetMaxByteCount(sourcePrefix.Length) + 1;
            int targetMax = Encoding.UTF8.GetMaxByteCount(targetNodeId.Length) + 1;
            byte[]? prefixRented = prefixMax > 256 ? ArrayPool<byte>.Shared.Rent(prefixMax) : null;
            byte[]? targetRented = targetMax > 256 ? ArrayPool<byte>.Shared.Rent(targetMax) : null;
            try
            {
                Span<byte> prefixBuf = prefixRented is null ? stackalloc byte[prefixMax] : prefixRented.AsSpan(0, prefixMax);
                Span<byte> targetBuf = targetRented is null ? stackalloc byte[targetMax] : targetRented.AsSpan(0, targetMax);
                int prefixLen = Encoding.UTF8.GetBytes(sourcePrefix.AsSpan(), prefixBuf);
                int targetLen = Encoding.UTF8.GetBytes(targetNodeId.AsSpan(), targetBuf);
                prefixBuf[prefixLen] = 0;
                targetBuf[targetLen] = 0;
                fixed (byte* pPrefix = prefixBuf)
                fixed (byte* pTarget = targetBuf)
                {
                    return s_atlasClusterRegisterEmptyNodeRewrite(pPrefix, pTarget);
                }
            }
            finally
            {
                if (prefixRented is not null)
                {
                    ArrayPool<byte>.Shared.Return(prefixRented);
                }

                if (targetRented is not null)
                {
                    ArrayPool<byte>.Shared.Return(targetRented);
                }
            }
        }
    }

    /// <inheritdoc/>
    public NmStatus ClearAtlasClusterEmptyNodeRewrites()
    {
        if (!IsAtlasClusterBridgeAlive())
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_phase1Gate)
        {
            if (!IsAtlasClusterBuildSupportedLocked())
            {
                return NmStatus.ErrNotInitialized;
            }

            if (!EnsureAtlasClusterExportsResolved() || s_atlasClusterClearEmptyNodeRewrites is null)
            {
                return NmStatus.ErrNotInitialized;
            }

            return s_atlasClusterClearEmptyNodeRewrites();
        }
    }

    /// <inheritdoc/>
    public NmStatus SetAtlasClusterMarkerStatId(uint statId)
    {
        if (!IsAtlasClusterBridgeAlive())
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_phase1Gate)
        {
            if (!IsAtlasClusterBuildSupportedLocked())
            {
                return NmStatus.ErrNotInitialized;
            }

            if (!EnsureAtlasClusterExportsResolved() || s_atlasClusterSetMarkerStatId is null)
            {
                return NmStatus.ErrNotInitialized;
            }

            return s_atlasClusterSetMarkerStatId(statId);
        }
    }

    /// <inheritdoc/>
    public uint GetAtlasClusterMarkerStatId()
    {
        if (!IsAtlasClusterBridgeAlive())
        {
            return 0;
        }

        lock (_phase1Gate)
        {
            if (!IsAtlasClusterBuildSupportedLocked())
            {
                return 0;
            }

            if (!EnsureAtlasClusterExportsResolved() || s_atlasClusterGetMarkerStatId is null)
            {
                return 0;
            }

            return s_atlasClusterGetMarkerStatId();
        }
    }
}
