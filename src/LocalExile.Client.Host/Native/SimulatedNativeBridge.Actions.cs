using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

public sealed partial class SimulatedNativeBridge : IActionRegistry, IActionPresentationService
{
    private readonly object _actionGate = new();
    private readonly Dictionary<ushort, ActionAliasDeclaration> _aliases = [];
    private readonly List<(string Id, Action<ActionLifecycleEvent> Callback, object Token)> _adapters = [];
    private readonly List<(string Id, ProjectilePresentationPolicy Policy, object Token)> _projectiles = [];
    private readonly List<(string Id, AnimationSelectionOverride Selection, object Token)> _animations = [];
    private ulong _phases, _suppressed, _rowChanges, _animationChanges;
    public IActionRegistry Actions => this;
    public IActionPresentationService ActionPresentation => this;

    public IDisposable RegisterAlias(string newActionId, string baseActionId, ActionRegistrationMode mode = ActionRegistrationMode.Both)
    {
        ushort hash = ActionValidation.Hash(newActionId), parent = ActionValidation.Hash(baseActionId);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (hash == 0) throw new ArgumentException("ActionTypes HASH16 cannot be zero.", nameof(newActionId));
        lock (_actionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (ActionCatalog.Reserved.Contains(hash) || _aliases.ContainsKey(hash))
                throw new InvalidOperationException($"ActionTypes HASH16 collision for '{newActionId}'.");
            if (_aliases.TryGetValue(parent, out var previous)
                ? previous.NewActionId != baseActionId || previous.Mode != ActionRegistrationMode.Both && previous.Mode != mode
                : ActionCatalog.Factories.GetValueOrDefault(parent) != baseActionId)
                throw new InvalidOperationException($"No compatible base factory for '{baseActionId}'.");
            _aliases.Add(hash, new(newActionId, baseActionId, mode));
            return new ActionDisposable(() => { lock (_actionGate) _aliases.Remove(hash); });
        }
    }

    private ActionDisposable AddAction<T>(List<T> entries, T item)
    {
        lock (_actionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            entries.Add(item);
            return new ActionDisposable(() => { lock (_actionGate) entries.Remove(item); });
        }
    }

    public IDisposable RegisterAdapter(string actionId, Action<ActionLifecycleEvent> callback)
    {
        ushort hash = ActionValidation.Hash(actionId);
        ArgumentNullException.ThrowIfNull(callback);
        lock (_actionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_aliases.TryGetValue(hash, out var alias) && alias.NewActionId != actionId)
                throw new InvalidOperationException($"ActionTypes HASH16 collision for '{actionId}'.");
            if (!_aliases.ContainsKey(hash) && ActionCatalog.Factories.TryGetValue(hash, out var stock) && stock != actionId)
                throw new InvalidOperationException($"ActionTypes HASH16 collision for '{actionId}'.");
            var item = (actionId, callback, new object());
            _adapters.Add(item);
            return new ActionDisposable(() => { lock (_actionGate) _adapters.Remove(item); });
        }
    }

    public ActionQueryResult QueryAction(string actionId)
    {
        ushort hash = ActionValidation.Hash(actionId);
        lock (_actionGate) return new(hash, ActionCatalog.Factories.ContainsKey(hash) || _aliases.ContainsKey(hash));
    }

    public IReadOnlyList<ushort> ListRegisteredActionHashes()
    {
        lock (_actionGate) return [.. ActionCatalog.Factories.Keys.Concat(_aliases.Keys).Order()];
    }

    public IDisposable SetProjectilePolicy(string skillOrActionId, ProjectilePresentationPolicy policy)
    {
        ActionValidation.Hash(skillOrActionId);
        ActionValidation.Check(policy);
        return AddAction(_projectiles, (skillOrActionId, policy, new object()));
    }

    public IDisposable SetAnimationOverride(string skillOrActionId, AnimationSelectionOverride selection)
    {
        ActionValidation.Hash(skillOrActionId);
        return AddAction(_animations, (skillOrActionId, ActionValidation.Resolve(selection), new object()));
    }

    private readonly List<PlayerActionEvent> _actionEvents = [];

    /// <summary>Whether something polls for action events, which is when the live shim records them.</summary>
    public bool RecordingActionEvents { get; private set; }

    /// <summary>Set to false to act like a client build without the action event addresses.</summary>
    public bool ActionEventsAvailable { get; set; } = true;

    /// <summary>Records an action event as the game would. Ignored while nothing polls.</summary>
    public void SimulateActionEvent(PlayerActionEvent actionEvent)
    {
        ArgumentNullException.ThrowIfNull(actionEvent);
        lock (_actionGate) if (RecordingActionEvents) _actionEvents.Add(actionEvent);
    }

    public IReadOnlyList<PlayerActionEvent> PollActionEvents()
    {
        lock (_actionGate)
        {
            if (Volatile.Read(ref _disposed)) return [];
            RecordingActionEvents = ActionEventsAvailable;
            PlayerActionEvent[] events = [.. _actionEvents];
            _actionEvents.Clear();
            return events;
        }
    }

    public void StopActionEvents()
    {
        lock (_actionGate)
        {
            RecordingActionEvents = false;
            _actionEvents.Clear();
        }
    }

    public ActionDiagnostics GetDiagnostics()
    {
        lock (_actionGate) return new(0, (uint)_aliases.Count, (uint)_adapters.Count, (uint)_projectiles.Count,
            (uint)_animations.Count, _phases, _suppressed, _rowChanges, _animationChanges);
    }

    public void DispatchActionLifecycle(string actionId, ActionLifecyclePhase phase)
    {
        ushort hash = ActionValidation.Hash(actionId);
        if (!Enum.IsDefined(phase)) throw new ArgumentOutOfRangeException(nameof(phase));
        lock (_actionGate)
        {
            ++_phases;
            foreach (var adapter in _adapters.ToArray())
            {
                if (adapter.Id != actionId || !_adapters.Contains(adapter)) continue;
                try { adapter.Callback(new(actionId, hash, phase)); }
                catch { /* Mirror the native callback wall. */ }
            }
        }
    }

    public ProjectilePresentationPolicy EvalProjectilePolicy(string id, int rowCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        lock (_actionGate)
        {
            var policy = _projectiles.LastOrDefault(x => x.Id == id).Policy ?? new(ProjectilePolicyMode.Stock);
            if (policy.Mode == ProjectilePolicyMode.OverrideRow)
            {
                if (policy.ProjectileRowIndex >= rowCount) return new(ProjectilePolicyMode.Stock);
                ++_rowChanges;
            }
            if (policy.Mode == ProjectilePolicyMode.SuppressClientPredicted) ++_suppressed;
            return policy;
        }
    }

    public AnimationSelectionOverride? EvalAnimationOverride(string id)
    {
        lock (_actionGate)
        {
            var selection = _animations.LastOrDefault(x => x.Id == id).Selection;
            if (selection != null) ++_animationChanges;
            return selection;
        }
    }
}
