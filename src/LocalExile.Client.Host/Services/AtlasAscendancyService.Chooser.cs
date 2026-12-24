using LocalExile.Client.Sdk;

namespace LocalExile.Client.Host.Services;

/// <summary>Native chooser part of <see cref="AtlasAscendancyService"/>: one active request across all mods.</summary>
public sealed partial class AtlasAscendancyService
{
    // Guarded by _gate.
    private Chooser? _chooserActive;
    private readonly List<Chooser> _chooserEnding = []; // replaced or disposed, waiting for the frame drain

    // Game thread (Tick) only.
    private Chooser? _chooserOpenFor;
    private AtlasAscendancyNative.ChooserWindow? _chooserWindow;
    private bool _chooserSeenAtlas;     // the Atlas tree was seen open on a tick after the window opened
    private bool _chooserWaitAtlasClosed; // after a cancel (ReopenWithAtlas): reopen only on the next Atlas open
    private bool _reportedNativeChooser;

    /// <inheritdoc />
    /// <remarks>
    /// True when the service is available and the chooser passed its checks (3.29.3d only). Turns false for the rest of the session if the chooser faults.
    /// </remarks>
    public bool SupportsNativeChooser => _reason == AtlasAscendancyUnavailable.None && _native?.ChooserOn == true;

    /// <inheritdoc />
    public IAtlasAscendancyChooser ShowChooser(AtlasAscendancyChooserRequest request)
    {
        NullAtlasAscendancyService.ValidateChooserRequest(request);
        // A copy: the mod may change its list later, and a list type of the mod's assembly would keep an unloaded mod alive.
        request = request with { AscendancyIds = request.AscendancyIds.ToArray() };
        Chooser chooser = new(this, request);
        Chooser? replaced;
        lock (_gate)
        {
            if (_disposed)
            {
                chooser.LastErrorValue = "The Atlas ascendancy service is disposed.";
                return chooser;
            }

            if (!SupportsNativeChooser)
            {
                chooser.LastErrorValue = _reason == AtlasAscendancyUnavailable.None
                    ? "The native Atlas ascendancy chooser is not enabled or has faulted in this LECE host."
                    : $"Atlas ascendancy wheels are unavailable: {_reason} ({_detail}).";
                return chooser;
            }

            replaced = _chooserActive;
            if (replaced is not null)
            {
                replaced.ActiveFlag = false;
                _chooserEnding.Add(replaced);
            }

            chooser.ActiveFlag = true;
            _chooserActive = chooser;
        }

        foreach (string ascendancyId in request.AscendancyIds)
        {
            _native?.AddFrameAscendancy(ascendancyId);
        }

        _trackingRequested = true;
        _log("INFO", Category, $"chooser requested: [{string.Join(", ", request.AscendancyIds)}], current {request.CurrentId ?? "none"}, " +
            $"canChange {request.CanChange}, reopenWithAtlas {request.ReopenWithAtlas}{(replaced is null ? "" : ", replaces the previous request")}");
        return chooser;
    }

    /// <summary>Opens, watches and closes the chooser window; game thread, from <see cref="TickCore"/>.</summary>
    private void TickChooser(AtlasAscendancyNative native, AtlasAscendancyNative.AtlasView? view)
    {
        if (native.TryTakeChooserFault(out string fault))
        {
            FailChooser(native, $"the native chooser faulted: {fault}", AtlasAscendancyChooserCloseReason.Unavailable, "ERROR");
            return;
        }

        // Choices first: a confirm in the open window finishes its request.
        while (native.TryTakeChoice(out AtlasAscendancyNative.ChoiceFact choice))
        {
            Chooser? open = _chooserOpenFor;
            AtlasAscendancyNative.ChooserWindow? window = _chooserWindow;
            if (open is null || window is null || choice.Window != window.Window || !window.Ids.Contains(choice.AscendancyId, StringComparer.Ordinal))
            {
                _log("WARN", Category, $"chooser: '{choice.AscendancyId}' confirmed in a window LECE did not open; the stock confirm was skipped, nothing sent");
                continue;
            }

            CloseOpenWindow(native, hide: false);
            AtlasAscendancyChoice args = new(choice.AscendancyId, AtlasAscendancyNative.ModeOf(choice.Mode));
            _log("INFO", Category, $"chooser: '{args.AscendancyId}' confirmed (mode {args.Mode}); the stock ascendancy packet was not sent");
            Finish(open);
            _pending.Add(() => open.RaiseConfirmed(args));
            _pending.Add(() => open.RaiseClosed(AtlasAscendancyChooserCloseReason.Confirmed));
        }

        Chooser[] ending;
        Chooser? active;
        lock (_gate)
        {
            ending = [.. _chooserEnding];
            _chooserEnding.Clear();
            active = _chooserActive;
        }

        foreach (Chooser chooser in ending)
        {
            _chooserWaitAtlasClosed = false; // a new or no request: no pending "reopen on the next Atlas open"
            if (chooser == _chooserOpenFor)
            {
                CloseOpenWindow(native, hide: true);
            }

            if (!chooser.Ended)
            {
                chooser.Ended = true;
                _log("INFO", Category, "chooser: request hidden (disposed or replaced)");
                _pending.Add(() => chooser.RaiseClosed(AtlasAscendancyChooserCloseReason.Hidden));
            }
        }

        bool atlasOpen = native.IsAtlasPanelOpen();
        if (_chooserOpenFor is { } shown && _chooserWindow is { } win)
        {
            bool stillOpen = native.IsChooserOpen(win);
            if (stillOpen && atlasOpen)
            {
                _chooserSeenAtlas = true;
            }

            // The player closed the window, or the Atlas tree closed under it (only once it was seen open with the window).
            if (!stillOpen || (!atlasOpen && _chooserSeenAtlas))
            {
                CloseOpenWindow(native, hide: stillOpen);
                _log("INFO", Category, $"chooser: cancelled ({(stillOpen ? "Atlas tree closed" : "window closed")})");
                if (shown.Request.ReopenWithAtlas && shown.IsActive)
                {
                    _chooserWaitAtlasClosed = true;
                }
                else
                {
                    Finish(shown);
                }

                _pending.Add(() => shown.RaiseClosed(AtlasAscendancyChooserCloseReason.Cancelled));
            }
        }

        if (_chooserWaitAtlasClosed && !atlasOpen)
        {
            _chooserWaitAtlasClosed = false;
        }

        if (_chooserOpenFor is null && active is { IsActive: true } && atlasOpen && !_chooserWaitAtlasClosed)
        {
            if (view is not { } v)
            {
                native.LogWait("chooser", "no Atlas passive tree view yet");
            }
            else
            {
                AtlasAscendancyNative.ChooserOpenResult result = native.OpenChooser(v, active.Request.AscendancyIds, active.Request.CurrentId,
                    active.Request.CanChange, active.Request.Description);
                if (result.Window is { } opened)
                {
                    _chooserOpenFor = active;
                    _chooserWindow = opened;
                    _chooserSeenAtlas = false;
                    active.OpenFlag = true;
                    active.LastErrorValue = null;
                }
                else if (result.Transient)
                {
                    native.LogWait("chooser", result.Error ?? "");
                }
                else
                {
                    _log("WARN", Category, $"chooser: request refused: {result.Error}");
                    active.LastErrorValue = result.Error;
                    Finish(active);
                    _pending.Add(() => active.RaiseClosed(AtlasAscendancyChooserCloseReason.InvalidRequest));
                }
            }
        }
    }

    /// <summary>Forgets the open window; hides it first when <paramref name="hide"/> (game thread).</summary>
    private void CloseOpenWindow(AtlasAscendancyNative? native, bool hide)
    {
        if (_chooserWindow is { } window && hide && native is not null)
        {
            try
            {
                native.HideChooser(window);
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"chooser: hiding the window failed: {ex.Message}");
            }
        }

        if (_chooserOpenFor is { } open)
        {
            open.OpenFlag = false;
        }

        _chooserOpenFor = null;
        _chooserWindow = null;
        _chooserSeenAtlas = false;
    }

    /// <summary>Ends a request for good (no event).</summary>
    private void Finish(Chooser chooser)
    {
        lock (_gate)
        {
            chooser.ActiveFlag = false;
            if (_chooserActive == chooser)
            {
                _chooserActive = null;
            }
        }

        chooser.Ended = true;
        _chooserWaitAtlasClosed = false;
    }

    /// <summary>Session end: the window and the request are gone; the UI may be torn down, so the window is not touched.</summary>
    private void EndChooserSession()
    {
        CloseOpenWindow(null, hide: false);
        Chooser? active;
        lock (_gate)
        {
            active = _chooserActive;
        }

        if (active is not null && !active.Ended)
        {
            Finish(active);
            _log("INFO", Category, "chooser: request cleared (session ended)");
            _pending.Add(() => active.RaiseClosed(AtlasAscendancyChooserCloseReason.SessionEnded));
        }

        _chooserWaitAtlasClosed = false;
    }

    /// <summary>The chooser (or the whole service) became unavailable: hide the window, end the request.</summary>
    private void FailChooser(AtlasAscendancyNative native, string message, AtlasAscendancyChooserCloseReason reason, string level)
    {
        _log(level, Category, message);
        CloseOpenWindow(native, hide: true);
        Chooser? active;
        lock (_gate)
        {
            active = _chooserActive;
        }

        if (active is not null && !active.Ended)
        {
            active.LastErrorValue = message;
            Finish(active);
            _pending.Add(() => active.RaiseClosed(reason));
        }

        if (!_pending.Contains(_raiseAvailabilityChanged))
        {
            _pending.Add(_raiseAvailabilityChanged);
        }
    }

    private void DisposeChoosers()
    {
        // Under _gate (service Dispose): no events after dispose.
        _chooserActive?.MarkInactive();
        _chooserActive = null;
        foreach (Chooser chooser in _chooserEnding)
        {
            chooser.MarkInactive();
        }

        _chooserEnding.Clear();
    }

    // ------------------------------------------------------------------ chooser handle

    private sealed class Chooser(AtlasAscendancyService service, AtlasAscendancyChooserRequest request) : IAtlasAscendancyChooser
    {
        private volatile bool _disposed;
        private volatile bool _active;
        private volatile bool _open;
        private volatile string? _lastError;

        // Game thread only: a terminal Closed was raised (or the handle ended without one).
        public bool Ended;

        public AtlasAscendancyChooserRequest Request { get; } = request;

        public bool IsActive => _active && !_disposed;

        public bool IsOpen => _open && !_disposed;

        public string? LastError => _lastError;

        public bool ActiveFlag { set => _active = value; }

        public bool OpenFlag { set => _open = value; }

        public string? LastErrorValue { set => _lastError = value; }

        public event Action<AtlasAscendancyChoice>? Confirmed;

        public event Action<AtlasAscendancyChooserCloseReason>? Closed;

        public void RaiseConfirmed(AtlasAscendancyChoice choice) => Raise(Confirmed, d => ((Action<AtlasAscendancyChoice>)d)(choice), false);

        // Closed(Hidden) also reaches a handle the mod disposed (the documented "disposed" case).
        public void RaiseClosed(AtlasAscendancyChooserCloseReason reason) =>
            Raise(Closed, d => ((Action<AtlasAscendancyChooserCloseReason>)d)(reason), reason == AtlasAscendancyChooserCloseReason.Hidden);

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
                    service._log("WARN", Category, $"chooser event handler threw: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        public void MarkInactive()
        {
            _active = false;
            _open = false;
            _disposed = true;
        }

        public void Dispose()
        {
            lock (service._gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_active)
                {
                    _active = false;
                    if (service._chooserActive == this)
                    {
                        service._chooserActive = null;
                    }

                    service._chooserEnding.Add(this);
                }
            }
        }
    }
}
