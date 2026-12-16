using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

[StructLayout(LayoutKind.Sequential)]
public struct NmProjectilePolicy
{
    public uint Mode;
    public int ProjectileRowIndex, ArtVariationIndex;
    public uint Flags;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmAnimationOverride
{
    public int AnimationId;
    public float SpeedMultiplier;
    public int WeaponClassFallback;
    public uint Flags;
    public fixed byte AnimationName[64];
}

[StructLayout(LayoutKind.Sequential)]
public struct NmActionDiagnostics
{
    public uint HookedMask, AliasesRegistered, AdaptersRegistered, ProjectilePolicies, AnimationOverrides, Reserved;
    public ulong LifecycleInvocations, SuppressedPrimaryEmissions, OverriddenProjectileSelects, OverriddenAnimationSelects;
}

internal static class ActionValidation
{
    internal static ushort Hash(string id)
    {
        if (!ActionCatalog.ValidId(id)) throw new ArgumentException("Expected a nonempty ASCII action or skill ID.", nameof(id));
        return PoeHashing.Hash16ActionFold(id);
    }

    internal static void Check(ProjectilePresentationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Flags != 0 || !Enum.IsDefined(policy.Mode) || policy.ArtVariationIndex < -1 ||
            (policy.Mode == ProjectilePolicyMode.OverrideRow && policy.ProjectileRowIndex < 0) ||
            (policy.Mode == ProjectilePolicyMode.OverrideArtVariation && policy.ArtVariationIndex < 0))
            throw new ArgumentOutOfRangeException(nameof(policy));
    }

    internal static AnimationSelectionOverride Resolve(AnimationSelectionOverride selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (selection.SpeedMultiplier <= 0 || !float.IsFinite(selection.SpeedMultiplier) ||
            selection.AnimationId is < -1 or >= 179 || selection.WeaponClassFallback is < -1 or >= 179)
            throw new ArgumentOutOfRangeException(nameof(selection));
        if (selection.AnimationName is not { } name) return selection;
        if (name.Length >= 64 || !ActionCatalog.Animations.TryGetValue(name, out int id))
            throw new ArgumentException($"Unknown animation '{name}'.", nameof(selection));
        return selection with { AnimationId = id };
    }
}

public sealed unsafe partial class NativeShimBridge : IActionRegistry, IActionPresentationService
{
    // A stale callback cannot resolve to a different mod after an unload or hot reload.
    private static long s_nextAdapter;
    private static readonly ConcurrentDictionary<nint, Action<ActionLifecyclePhase, ushort>> s_adapters = new();
    private readonly ConcurrentDictionary<ulong, IDisposable> _actionHandles = new();
    public IActionRegistry Actions => this;
    public IActionPresentationService ActionPresentation => this;

    private void CheckActionTable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_table->ActionRegisterAlias is null || _table->ActionUnregister is null ||
            _table->ActionQueryHash is null || _table->ActionListRegistered is null ||
            _table->ActionSubscribeAdapter is null || _table->ActionSetProjectilePolicy is null ||
            _table->ActionSetAnimationOverride is null || _table->ActionClearOverride is null ||
            _table->ActionGetDiagnostics is null)
            throw new NotSupportedException("The native shim has an incomplete action service table.");
    }

    private byte[] ActionIdBytes(string id)
    {
        CheckActionTable();
        ActionValidation.Hash(id);
        return Encoding.UTF8.GetBytes(id + '\0');
    }

    private ActionDisposable TrackAction(ulong handle, bool policy = false, nint adapter = 0)
    {
        var lease = new ActionDisposable(() =>
        {
            if (adapter != 0) s_adapters.TryRemove(adapter, out _);
            try
            {
                var status = policy ? _table->ActionClearOverride(handle) : _table->ActionUnregister(handle);
                if (status != NmStatus.ErrNotFound) EnsureOk(status, "Remove action registration");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Failed to release action handle {handle}: {ex}");
            }
            finally { _actionHandles.TryRemove(handle, out _); }
        });
        _actionHandles[handle] = lease;
        if (Volatile.Read(ref _disposed)) lease.Dispose();
        return lease;
    }

    public IDisposable RegisterAlias(string newActionId, string baseActionId, ActionRegistrationMode mode = ActionRegistrationMode.Both)
    {
        ulong handle;
        fixed (byte* name = ActionIdBytes(newActionId), parent = ActionIdBytes(baseActionId))
            EnsureOk(_table->ActionRegisterAlias(name, parent, (uint)mode, &handle), "ActionRegisterAlias");
        return TrackAction(handle);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnActionPhase(ushort hash, uint phase, nint token)
    {
        try
        {
            if (s_adapters.TryGetValue(token, out var callback)) callback((ActionLifecyclePhase)phase, hash);
        }
        catch { /* Exceptions cannot propagate across the unmanaged boundary. */ }
    }

    public IDisposable RegisterAdapter(string actionId, Action<ActionLifecycleEvent> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        nint token = (nint)Interlocked.Increment(ref s_nextAdapter);
        s_adapters[token] = (phase, hash) => callback(new(actionId, hash, phase));
        try
        {
            ulong handle;
            fixed (byte* id = ActionIdBytes(actionId))
                EnsureOk(_table->ActionSubscribeAdapter(id, &OnActionPhase, token, &handle), "ActionSubscribeAdapter");
            return TrackAction(handle, adapter: token);
        }
        catch
        {
            s_adapters.TryRemove(token, out _);
            throw;
        }
    }

    public ActionQueryResult QueryAction(string actionId)
    {
        ushort hash;
        byte found;
        fixed (byte* id = ActionIdBytes(actionId))
            EnsureOk(_table->ActionQueryHash(id, &hash, &found), "ActionQueryHash");
        return new(hash, found != 0);
    }

    public IReadOnlyList<ushort> ListRegisteredActionHashes()
    {
        CheckActionTable();
        uint count;
        EnsureOk(_table->ActionListRegistered(null, 0, &count), "ActionListRegistered");
        while (count != 0)
        {
            var hashes = new ushort[count];
            fixed (ushort* buffer = hashes)
            {
                var status = _table->ActionListRegistered(buffer, count, &count);
                if (status == NmStatus.ErrBufferTooSmall) continue;
                EnsureOk(status, "ActionListRegistered");
            }
            return count == hashes.Length ? hashes : hashes[..(int)count];
        }
        return [];
    }

    public IDisposable SetProjectilePolicy(string skillOrActionId, ProjectilePresentationPolicy policy)
    {
        ActionValidation.Check(policy);
        NmProjectilePolicy native = new() { Mode = (uint)policy.Mode, ProjectileRowIndex = policy.ProjectileRowIndex,
            ArtVariationIndex = policy.ArtVariationIndex, Flags = policy.Flags };
        ulong handle;
        fixed (byte* id = ActionIdBytes(skillOrActionId))
            EnsureOk(_table->ActionSetProjectilePolicy(id, &native, &handle), "ActionSetProjectilePolicy");
        return TrackAction(handle, policy: true);
    }

    public IDisposable SetAnimationOverride(string skillOrActionId, AnimationSelectionOverride selection)
    {
        var resolved = ActionValidation.Resolve(selection);
        NmAnimationOverride native = new() { AnimationId = resolved.AnimationId, SpeedMultiplier = resolved.SpeedMultiplier,
            WeaponClassFallback = resolved.WeaponClassFallback, Flags = resolved.SuppressStockOverride ? 1u : 0 };
        if (resolved.AnimationName is { } name) Encoding.UTF8.GetBytes(name, new Span<byte>(native.AnimationName, 64));
        ulong handle;
        fixed (byte* id = ActionIdBytes(skillOrActionId))
            EnsureOk(_table->ActionSetAnimationOverride(id, &native, &handle), "ActionSetAnimationOverride");
        return TrackAction(handle, policy: true);
    }

    public ActionDiagnostics GetDiagnostics()
    {
        CheckActionTable();
        NmActionDiagnostics d;
        EnsureOk(_table->ActionGetDiagnostics(&d), "ActionGetDiagnostics");
        return new(d.HookedMask, d.AliasesRegistered, d.AdaptersRegistered, d.ProjectilePolicies, d.AnimationOverrides,
            d.LifecycleInvocations, d.SuppressedPrimaryEmissions, d.OverriddenProjectileSelects, d.OverriddenAnimationSelects);
    }
}
