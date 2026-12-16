using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Loading;

internal sealed class ScopedActions(INativeBridge bridge, ClientModLoader loader, LoadedClientMod mod)
    : IActionRegistry, IActionPresentationService, IDisposable
{
    private readonly Lock _gate = new();
    private List<IDisposable>? _leases = [];

    private ActionDisposable Own(IDisposable lease)
    {
        lock (_gate)
        {
            if (_leases is not null && !mod.IsUnloading && !mod.IsDisabled)
            {
                _leases.Add(lease);
                return new ActionDisposable(() =>
                {
                    lock (_gate) { _leases?.Remove(lease); }
                    lease.Dispose();
                });
            }
        }
        lease.Dispose();
        throw new ObjectDisposedException(nameof(ScopedActions));
    }

    public void Dispose()
    {
        // Drain even a callback that already unregistered itself. Release this lock
        // before waiting for native dispatch, which can be entering the wrapper.
        List<IDisposable>? leases;
        lock (_gate)
        {
            leases = _leases;
            _leases = null;
        }
        if (leases is null) return;
        for (int i = leases.Count - 1; i >= 0; --i)
        {
            try { leases[i].Dispose(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Action cleanup for {mod.Manifest.Id} failed: {ex}"); }
        }
    }

    public IDisposable RegisterAlias(string newActionId, string baseActionId, ActionRegistrationMode mode = ActionRegistrationMode.Both) =>
        Own(bridge.Actions.RegisterAlias(newActionId, baseActionId, mode));

    public IDisposable RegisterAdapter(string actionId, Action<ActionLifecycleEvent> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Own(bridge.Actions.RegisterAdapter(actionId, e =>
        {
            lock (_gate)
            {
                if (_leases is null || mod.IsUnloading || mod.IsDisabled) return;
                loader.ExecuteFaultIsolated(mod.Manifest.Id, () => callback(e));
            }
        }));
    }

    public ActionQueryResult QueryAction(string actionId) => bridge.Actions.QueryAction(actionId);
    public IReadOnlyList<ushort> ListRegisteredActionHashes() => bridge.Actions.ListRegisteredActionHashes();
    public ActionDiagnostics GetDiagnostics() => bridge.Actions.GetDiagnostics();

    public IDisposable SetProjectilePolicy(string skillOrActionId, ProjectilePresentationPolicy policy) =>
        Own(bridge.ActionPresentation.SetProjectilePolicy(skillOrActionId, policy));

    public IDisposable SetAnimationOverride(string skillOrActionId, AnimationSelectionOverride selection) =>
        Own(bridge.ActionPresentation.SetAnimationOverride(skillOrActionId, selection));
}
