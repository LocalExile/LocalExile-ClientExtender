using System.Globalization;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Host implementation of <see cref="IAtlasAscendancyService"/>: one shown wheel across all mods, mod state applied as a
/// snapshot on the frame drain, events raised from the frame drain. The native work is in <see cref="AtlasAscendancyNative"/>.
/// </summary>
public sealed partial class AtlasAscendancyService : IAtlasAscendancyService, IDisposable
{
    private const string Category = "atlas-ascendancy";

    private readonly Action<string, string, string> _log;
    private readonly AtlasAscendancyNative? _native;
    private readonly object _gate = new();
    private readonly List<Handle> _handles = [];
    private readonly List<Action> _pending = [];
    private volatile AtlasAscendancyUnavailable _reason;
    private volatile string _detail;
    private Handle? _shown;
    private volatile bool _trackingRequested;
    private int _sessionEnded;

    // Game thread (Tick) only.
    private Handle? _attached;
    private nint _attachedView;
    private nint _attachedWheel;
    private long _appliedVersion = -1;
    private nint _appliedAllocation;
    private bool _appliedVisible;
    private bool _reportedNativeUi;
    private volatile bool _disposed; // Tick and the event handlers read it without the gate
    private readonly Action _raiseAvailabilityChanged;

    // Native UI texts (ClientStrings PassiveTreeAscendancyPointLeft / PointsLeft, the character tree's wording).
    private readonly Func<string, string?>? _clientString;
    private string? _pointLeftFormat;
    private string? _pointsLeftFormat;

    public AtlasAscendancyService(INativeBridge bridge, IAddressLibrary addresses, Action<string, string, string> log, Func<string, string?>? clientString = null)
    {
        _log = log;
        _clientString = clientString;
        try
        {
            _native = AtlasAscendancyNative.TryCreate(bridge, addresses, log, out AtlasAscendancyUnavailable reason, out string detail);
            _reason = reason;
            _detail = detail;
        }
        catch (Exception ex)
        {
            _native = null;
            _reason = AtlasAscendancyUnavailable.Faulted;
            _detail = $"{ex.GetType().Name}: {ex.Message}";
        }

        _log(_reason == AtlasAscendancyUnavailable.None ? "INFO" : "DEBUG", Category,
            _reason == AtlasAscendancyUnavailable.None ? $"available ({_detail})" : $"unavailable: {_reason} ({_detail})");
        _raiseAvailabilityChanged = () => AvailabilityChanged?.Invoke();
        _reportedNativeUi = SupportsNativeUi;
        _reportedNativeChooser = SupportsNativeChooser;
    }

    /// <summary>For tests: a service over a backend that did not go through the build and byte checks.</summary>
    internal AtlasAscendancyService(AtlasAscendancyNative native, Action<string, string, string> log)
    {
        _log = log;
        _native = native;
        _detail = "";
        _raiseAvailabilityChanged = () => AvailabilityChanged?.Invoke();
        _reportedNativeUi = SupportsNativeUi;
        _reportedNativeChooser = SupportsNativeChooser;
    }

    /// <inheritdoc />
    public bool IsAvailable => _reason == AtlasAscendancyUnavailable.None;

    /// <inheritdoc />
    public AtlasAscendancyUnavailable Reason => _reason;

    /// <summary>Why the service is unavailable, for logs and diagnostics.</summary>
    public string Detail => _detail;

    /// <inheritdoc />
    public event Action? AvailabilityChanged;

    /// <inheritdoc />
    /// <remarks>
    /// True when the service is available and the native UI passed its checks (3.29.3d only). Turns false for the rest of the session if the stock button fails.
    /// </remarks>
    public bool SupportsNativeUi => _reason == AtlasAscendancyUnavailable.None && _native?.NativeUi == true;

    /// <inheritdoc />
    public IAtlasAscendancyWheel Register(AtlasAscendancyDefinition definition)
    {
        NullAtlasAscendancyService.ValidateDefinition(definition);
        Handle handle = new(this, definition);
        _native?.AddFrameAscendancy(definition.AscendancyId);
        lock (_gate)
        {
            if (!_disposed)
            {
                _handles.Add(handle);
            }
        }

        if (IsAvailable)
        {
            _trackingRequested = true;
        }

        _log("INFO", Category, $"registered wheel '{definition.AscendancyId}'");
        return handle;
    }

    /// <summary>The player left the instance (disconnect, logout or character change): the shown wheel loses its state.</summary>
    internal void HandleDisconnected() => Interlocked.Exchange(ref _sessionEnded, 1);

    /// <summary>Reconciles the shown wheel with the Atlas view; called once per frame from the frame drain.</summary>
    internal void Tick()
    {
        AtlasAscendancyNative? native = _native;
        if (native is null || _disposed || (_reason != AtlasAscendancyUnavailable.None && _attached is null))
        {
            Interlocked.Exchange(ref _sessionEnded, 0);
            RaisePending();
            return;
        }

        try
        {
            TickCore(native);
        }
        catch (Exception ex)
        {
            EnterFault(native, $"tick: {ex.GetType().Name}: {ex.Message}");
        }

        // The native UI can switch itself off (the stock button failed); mods then show their own button and counter.
        bool nativeUi = SupportsNativeUi;
        bool nativeChooser = SupportsNativeChooser;
        if (nativeUi != _reportedNativeUi || nativeChooser != _reportedNativeChooser)
        {
            _reportedNativeUi = nativeUi;
            _reportedNativeChooser = nativeChooser;
            if (!_pending.Contains(_raiseAvailabilityChanged))
            {
                _pending.Add(_raiseAvailabilityChanged);
            }
        }

        RaisePending();
    }

    private void TickCore(AtlasAscendancyNative native)
    {
        if (native.TryTakeFault(out string fault))
        {
            EnterFault(native, fault);
            return;
        }

        if (_reason != AtlasAscendancyUnavailable.None)
        {
            return;
        }

        // The flag is taken even while nothing is registered: a session that ended before the first registration must not
        // clear the first Show of a later one.
        bool tracking = _trackingRequested;
        bool viewLost = Interlocked.Exchange(ref _sessionEnded, 0) == 1;
        if (!tracking)
        {
            return;
        }

        native.EnsureTracking();
        if (viewLost)
        {
            EndSession(native);
        }

        viewLost |= native.TakeViewDestroyed();

        // The game destroyed the wheel (view closed, area change) or it is no longer in the view: re-attach later.
        if (_attached is not null && (native.TakeWheelDestroyed() || !native.IsIntact(_attachedView, _attachedWheel)))
        {
            Handle lost = _attached;
            viewLost = true;
            native.Forget();
            ClearAttached();
            _log("INFO", Category, $"wheel '{lost.Definition.AscendancyId}' left the view (view destroyed); re-attaches with the next view");
            Queue(lost, h => h.RaiseDetached(AtlasAscendancyDetachReason.ViewDestroyed));
        }

        Handle? desired;
        Handle[] handles;
        lock (_gate)
        {
            desired = _shown;
            handles = [.. _handles];
        }

        if (viewLost)
        {
            native.ForgetViewCheck();
            ForgetResolved(handles);
        }

        if (_attached is not null && _attached != desired)
        {
            Handle old = _attached;
            native.Remove(_attachedView, _attachedWheel);
            ClearAttached();
            _log("INFO", Category, $"wheel '{old.Definition.AscendancyId}' removed (hidden)");
            Queue(old, h => h.RaiseDetached(AtlasAscendancyDetachReason.Hidden));
        }

        if (!native.TryGetView(out AtlasAscendancyNative.AtlasView view, out string? notReady))
        {
            if (desired is not null)
            {
                native.LogWait($"wheel '{desired.Definition.AscendancyId}'", notReady ?? "");
            }

            DrainClicks(native);
            ForgetResolved(handles);
            TickChooser(native, null);
            return;
        }

        foreach (Handle handle in handles)
        {
            if (!handle.IsDisposed && handle.ResolvedView != view.View)
            {
                ResolveHandle(native, handle, view);
            }
        }

        if (desired is not null && _attached is null)
        {
            TryAttach(native, desired, view);
        }

        if (_attached is not null)
        {
            Apply(native);
        }

        if (native.NativeUi)
        {
            SyncNativeUi(native, view.View);
        }
        else
        {
            native.UpdatePointsBox(view.View, null); // the box made before a button failure turned the native UI off
        }

        DrainClicks(native);
        TickChooser(native, view);
    }

    /// <summary>
    /// Native UI: runs a pending stock-button click (the stock toggle), adopts a visibility the player changed
    /// with it (raising <see cref="IAtlasAscendancyWheel.VisibleChanged"/>), and keeps the header points box in step with
    /// <see cref="AtlasAscendancyWheelState.PointsLeft"/>.
    /// </summary>
    private void SyncNativeUi(AtlasAscendancyNative native, nint view)
    {
        if (_attached is { } handle)
        {
            if (native.RunButtonClick())
            {
                _log("INFO", Category, $"wheel '{handle.Definition.AscendancyId}': stock button clicked");
            }

            if (native.ReadVisible(_attachedWheel) is bool nativeVisible && nativeVisible != _appliedVisible)
            {
                bool adopt;
                lock (_gate)
                {
                    adopt = handle.VisibleValue == _appliedVisible; // the mod did not change Visible itself in the meantime
                    if (adopt)
                    {
                        handle.VisibleValue = nativeVisible;
                        handle.Version++;
                    }
                }

                if (adopt)
                {
                    _log("INFO", Category, $"wheel '{handle.Definition.AscendancyId}': {(nativeVisible ? "opened" : "closed")} in the game");
                    Queue(handle, h => h.RaiseVisibleChanged(nativeVisible));
                    Apply(native); // republish the snapshot with the adopted visibility
                }
            }
        }

        int? points = null;
        if (_attached is { } shown)
        {
            lock (_gate)
            {
                points = shown.State?.PointsLeft;
            }
        }

        native.UpdatePointsBox(view, points is int n ? FormatPointsLeft(Math.Max(0, n)) : null);
    }

    private string FormatPointsLeft(int points)
    {
        string format = points == 1
            ? _pointLeftFormat ??= LookupClientString("PassiveTreeAscendancyPointLeft") ?? "{0} Ascendancy Point Left"
            : _pointsLeftFormat ??= LookupClientString("PassiveTreeAscendancyPointsLeft") ?? "{0} Ascendancy Points Left";
        return format.Replace("{0}", points.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private string? LookupClientString(string id)
    {
        try
        {
            string? text = _clientString?.Invoke(id);
            return string.IsNullOrEmpty(text) || !text.Contains("{0}", StringComparison.Ordinal) ? null : text;
        }
        catch (Exception ex)
        {
            _log("WARN", Category, $"ClientStrings '{id}' unreadable, English text used: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Drops the resolved rows. They point into the client's tables, which the game may reload before the next view, and
    /// that view can get the old one's address.
    /// </summary>
    private static void ForgetResolved(Handle[] handles)
    {
        foreach (Handle handle in handles)
        {
            handle.Resolved = null;
            handle.ResolvedView = 0;
            handle.ResolveError = null;
        }
    }

    private void ResolveHandle(AtlasAscendancyNative native, Handle handle, in AtlasAscendancyNative.AtlasView view)
    {
        AtlasAscendancyNative.ResolveResult result;
        try
        {
            result = native.Resolve(view, handle.Definition.AscendancyId);
        }
        catch (InvalidOperationException ex)
        {
            result = AtlasAscendancyNative.ResolveResult.Fail($"client data unreadable: {ex.Message}");
        }

        handle.ResolvedView = view.View;
        if (result.Wheel is { } wheel)
        {
            handle.Resolved = wheel;
            handle.ResolveError = null;
            handle.NodesValue = wheel.Nodes;
            _log("INFO", Category, $"wheel '{handle.Definition.AscendancyId}' resolved: {wheel.Nodes.Count} nodes [{string.Join(' ', wheel.Nodes.Select(n => n.IsStart ? $"{n.GraphId}*" : n.GraphId.ToString(CultureInfo.InvariantCulture)))}]");
        }
        else
        {
            handle.Resolved = null;
            handle.ResolveError = result.Error;
            _log("WARN", Category, $"wheel '{handle.Definition.AscendancyId}' cannot be resolved: {result.Error}");
        }
    }

    private void TryAttach(AtlasAscendancyNative native, Handle handle, in AtlasAscendancyNative.AtlasView view)
    {
        if (handle.Resolved is not { } resolved)
        {
            bool report;
            lock (_gate)
            {
                report = _shown == handle && !handle.InvalidReported;
                if (report)
                {
                    handle.InvalidReported = true;
                    handle.LastErrorValue = handle.ResolveError ?? "the wheel could not be resolved";
                }
            }

            if (report)
            {
                Queue(handle, h => h.RaiseDetached(AtlasAscendancyDetachReason.InvalidDefinition));
            }

            return;
        }

        bool visible;
        lock (_gate)
        {
            visible = handle.VisibleValue;
        }

        nint wheel = native.Attach(
            view,
            resolved,
            handle.Definition.CentreX ?? AtlasAscendancyNative.DefaultCentreX,
            handle.Definition.CentreY ?? AtlasAscendancyNative.DefaultCentreY,
            visible,
            handle.Definition.ShowButton,
            out string? notReady);
        if (wheel == 0)
        {
            native.LogWait($"wheel '{handle.Definition.AscendancyId}'", notReady ?? "");
            return;
        }

        _attached = handle;
        _attachedView = view.View;
        _attachedWheel = wheel;
        _appliedVersion = -1;
        _appliedAllocation = 0;
        _appliedVisible = visible;
        handle.AttachedFlag = true;
        _log("INFO", Category, $"wheel '{handle.Definition.AscendancyId}' attached: wheel 0x{(ulong)wheel:x} view 0x{(ulong)view.View:x}");
        Queue(handle, h => h.RaiseAttached());
    }

    private void Apply(AtlasAscendancyNative native)
    {
        Handle handle = _attached!;
        long version;
        bool visible;
        FrozenState? state;
        lock (_gate)
        {
            version = handle.Version;
            visible = handle.VisibleValue;
            state = handle.State;
        }

        nint allocation = native.AllocationOf(_attachedWheel);
        if (version == _appliedVersion && allocation == _appliedAllocation)
        {
            return;
        }

        if (state is null || handle.Resolved is not { } resolved)
        {
            return; // hidden in the meantime; the next tick removes it
        }

        IReadOnlyList<AtlasAscendancyNode> nodes = resolved.Nodes;
        ushort minId = nodes.Count > 0 ? nodes[0].GraphId : (ushort)0;
        int span = nodes.Count > 0 ? nodes[^1].GraphId - minId + 1 : 0;
        byte[] flags = new byte[span];
        foreach (AtlasAscendancyNode node in nodes)
        {
            byte f = AtlasAscendancyNative.FlagNode;
            if (state.Allocated.Contains(node.GraphId))
            {
                f |= AtlasAscendancyNative.FlagAllocated;
            }

            if (state.Allocatable.Contains(node.GraphId))
            {
                f |= AtlasAscendancyNative.FlagAllocatable;
            }

            if (state.Refundable.Contains(node.GraphId))
            {
                f |= AtlasAscendancyNative.FlagRefundable;
            }

            flags[node.GraphId - minId] = f;
        }

        native.Publish(new AtlasAscendancyNative.HookSnapshot(_attachedView, _attachedWheel, allocation, minId, flags, handle, state.Tag, visible));
        native.SetVisible(_attachedWheel, visible);
        native.Refresh(_attachedWheel);
        _appliedVersion = version;
        _appliedAllocation = allocation;
        _appliedVisible = visible;
    }

    private void DrainClicks(AtlasAscendancyNative native)
    {
        while (native.TryTakeClick(out AtlasAscendancyNative.ClickFact click))
        {
            if (click.Owner is not Handle handle || handle != _attached || handle.Resolved is not { } resolved)
            {
                continue;
            }

            AtlasAscendancyNode? node = resolved.Nodes.FirstOrDefault(n => n.GraphId == click.GraphId);
            if (node is null)
            {
                continue;
            }

            AtlasAscendancyNodeClick args = new(node, click.WasAllocated, AtlasAscendancyNative.ModeOf(click.Mode), click.Tag);
            Queue(handle, h => h.RaiseNodeClicked(args));
        }
    }

    private void EndSession(AtlasAscendancyNative native)
    {
        Handle? shown;
        lock (_gate)
        {
            shown = _shown;
            _shown = null;
            if (shown is not null)
            {
                shown.State = null;
                shown.Version++;
            }
        }

        Handle? attached = _attached;
        if (attached is not null)
        {
            if (native.IsIntact(_attachedView, _attachedWheel))
            {
                native.Remove(_attachedView, _attachedWheel);
            }
            else
            {
                native.Forget();
            }

            ClearAttached();
        }

        foreach (Handle handle in new[] { shown, attached }.OfType<Handle>().Distinct())
        {
            _log("INFO", Category, $"wheel '{handle.Definition.AscendancyId}' cleared (session ended)");
            Queue(handle, h => h.RaiseDetached(AtlasAscendancyDetachReason.SessionEnded));
        }

        EndChooserSession();
    }

    private void EnterFault(AtlasAscendancyNative native, string message)
    {
        lock (_gate)
        {
            if (_disposed || _reason == AtlasAscendancyUnavailable.Disposed)
            {
                return;
            }

            _detail = message;
            _reason = AtlasAscendancyUnavailable.Faulted;
        }

        _log("ERROR", Category, $"faulted, wheels disabled: {message}");

        // Hide without touching the view further; the click hooks stay and keep swallowing wheel ids.
        Handle? attached = _attached;
        if (attached is not null)
        {
            try
            {
                if (native.IsIntact(_attachedView, _attachedWheel))
                {
                    native.SetVisible(_attachedWheel, false);
                }
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"hiding the wheel after the fault failed: {ex.Message}");
            }

            ClearAttached();
        }

        try
        {
            native.RemovePointsBox(); // also without a wheel: the next one can fail before the box of the last one is gone
        }
        catch (Exception ex)
        {
            _log("WARN", Category, $"removing the points box after the fault failed: {ex.Message}");
        }

        native.Forget();

        Handle? shown;
        lock (_gate)
        {
            shown = _shown;
            _shown = null;
            foreach (Handle handle in _handles)
            {
                handle.LastErrorValue = $"Atlas ascendancy wheels faulted: {message}";
                if (handle == shown)
                {
                    handle.State = null;
                    handle.Version++;
                }
            }
        }

        foreach (Handle handle in new[] { attached, shown }.OfType<Handle>().Distinct())
        {
            Queue(handle, h => h.RaiseDetached(AtlasAscendancyDetachReason.Unavailable));
        }

        FailChooser(native, "chooser closed: the service faulted", AtlasAscendancyChooserCloseReason.Unavailable, "INFO");
    }

    private void ClearAttached()
    {
        if (_attached is not null)
        {
            _attached.AttachedFlag = false;
        }

        _attached = null;
        _attachedView = 0;
        _attachedWheel = 0;
        _appliedVersion = -1;
        _appliedAllocation = 0;
    }

    private void Queue(Handle handle, Action<Handle> raise) => _pending.Add(() => raise(handle));

    private void RaisePending()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        Action[] pending = [.. _pending];
        _pending.Clear();
        foreach (Action action in pending)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"event handler threw: {ex.GetType().Name}: {ex.Message}");
            }
        }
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
            _shown = null;
            foreach (Handle handle in _handles)
            {
                handle.MarkDisposed();
            }

            _handles.Clear();
            DisposeChoosers();
        }

        _reason = AtlasAscendancyUnavailable.Disposed;
        _attached = null;
        _native?.Dispose();
    }

    // ------------------------------------------------------------------ handle

    private sealed class FrozenState(AtlasAscendancyWheelState state)
    {
        public HashSet<ushort> Allocated { get; } = [.. state.Allocated ?? []];
        public HashSet<ushort> Allocatable { get; } = [.. state.Allocatable ?? []];
        public HashSet<ushort> Refundable { get; } = [.. state.Refundable ?? []];
        public long Tag { get; } = state.Tag;
        public int? PointsLeft { get; } = state.PointsLeft;
    }

    private sealed class Handle(AtlasAscendancyService service, AtlasAscendancyDefinition definition) : IAtlasAscendancyWheel
    {
        private volatile bool _disposed;
        private volatile IReadOnlyList<AtlasAscendancyNode> _nodes = [];
        private volatile string? _lastError;
        private volatile bool _attachedFlag;

        // Guarded by service._gate.
        public FrozenState? State;
        public long Version;
        public bool VisibleValue = true;
        public bool InvalidReported;

        // Game thread (Tick) only.
        public AtlasAscendancyNative.ResolvedWheel? Resolved;
        public nint ResolvedView;
        public string? ResolveError;

        public AtlasAscendancyDefinition Definition { get; } = definition;

        public bool IsDisposed => _disposed;

        public IReadOnlyList<AtlasAscendancyNode> NodesValue { set => _nodes = value; }

        public string? LastErrorValue { set => _lastError = value; }

        public bool AttachedFlag { set => _attachedFlag = value; }

        public bool IsShown
        {
            get
            {
                lock (service._gate)
                {
                    return service._shown == this;
                }
            }
        }

        public bool IsAttached => _attachedFlag && !_disposed;

        public string? LastError => _lastError;

        public IReadOnlyList<AtlasAscendancyNode> Nodes => _nodes;

        public bool Visible
        {
            get
            {
                lock (service._gate)
                {
                    return VisibleValue;
                }
            }
            set
            {
                lock (service._gate)
                {
                    if (VisibleValue != value)
                    {
                        VisibleValue = value;
                        Version++;
                    }
                }
            }
        }

        public bool Show(AtlasAscendancyWheelState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            FrozenState frozen = new(state);
            lock (service._gate)
            {
                if (_disposed || service._disposed)
                {
                    _lastError = "The wheel handle is disposed.";
                    return false;
                }

                if (!service.IsAvailable)
                {
                    _lastError = $"Atlas ascendancy wheels are unavailable: {service._reason} ({service._detail}).";
                    return false;
                }

                if (service._shown is { } other && other != this)
                {
                    _lastError = $"Another Atlas ascendancy wheel ('{other.Definition.AscendancyId}') is shown.";
                    return false;
                }

                InvalidReported = false; // InvalidDefinition is raised once per Show
                service._shown = this;
                State = frozen;
                Version++;
                _lastError = null;
                return true;
            }
        }

        public void Hide()
        {
            lock (service._gate)
            {
                ReleaseLocked();
            }
        }

        private void ReleaseLocked()
        {
            if (service._shown == this)
            {
                service._shown = null;
            }

            if (State is not null)
            {
                State = null;
                Version++;
            }
        }

        public event Action<AtlasAscendancyNodeClick>? NodeClicked;

        public event Action? Attached;

        public event Action<AtlasAscendancyDetachReason>? Detached;

        public event Action<bool>? VisibleChanged;

        public void RaiseVisibleChanged(bool visible) => Raise(VisibleChanged, d => ((Action<bool>)d)(visible), false);

        public void RaiseNodeClicked(AtlasAscendancyNodeClick click) => Raise(NodeClicked, d => ((Action<AtlasAscendancyNodeClick>)d)(click), false);

        public void RaiseAttached() => Raise(Attached, d => ((Action)d)(), false);

        // Detached(Hidden) also reaches a handle the mod disposed (the documented "Hide or dispose" case).
        public void RaiseDetached(AtlasAscendancyDetachReason reason) =>
            Raise(Detached, d => ((Action<AtlasAscendancyDetachReason>)d)(reason), reason == AtlasAscendancyDetachReason.Hidden);

        private void Raise(Delegate? handlers, Action<Delegate> invoke, bool evenIfDisposed)
        {
            if (handlers is null || (_disposed && !evenIfDisposed) || service._disposed)
            {
                return;
            }

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    invoke(handler);
                }
                catch (Exception ex)
                {
                    service._log("WARN", Category, $"wheel '{Definition.AscendancyId}' event handler threw: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        public void MarkDisposed()
        {
            _disposed = true;
            State = null;
        }

        public void Dispose()
        {
            lock (service._gate)
            {
                if (_disposed)
                {
                    return;
                }

                ReleaseLocked();
                _disposed = true;
                service._handles.Remove(this);
            }
        }
    }
}
