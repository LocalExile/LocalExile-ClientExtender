using System.Globalization;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>Shared pointer router for managed interaction handles, rich-text runs, and custom widgets.</summary>
internal sealed class UiPointerRouter : IDisposable
{
    private readonly InputService _input;
    private readonly CameraService? _camera;
    private readonly IDisposable _mouseSub;
    private readonly IDisposable? _frameSub;
    private readonly List<UiControlInteractions> _targets = [];
    private readonly List<(long Id, Action<IUiControl?> Callback)> _downObservers = [];
    private readonly Lock _gate = new();
    private UiControlInteractions? _hover;
    private UiControlInteractions? _pressed;
    private UiControlInteractions? _potentialDrag;
    private UiControlInteractions? _drag;
    private MouseButton _pressedButton;
    private bool _pressedConsumed;
    private float _downX;
    private float _downY;
    private float _lastX;
    private float _lastY;
    private KeyModifiers _lastModifiers;
    private long _lastClickTicks;
    private UiControlInteractions? _lastClickTarget;
    private float _lastClickX;
    private float _lastClickY;
    private long _nextObserverId;
    private bool _disposed;

    internal UiPointerRouter(InputService input, CameraService? camera, INativeBridge? bridge = null)
    {
        _input = input;
        _camera = camera;
        _mouseSub = input.OnMouse(HandleMouse, priority: 60, allowWhenTextInputFocused: true);
        if (bridge is not null)
        {
            try
            {
                _frameSub = bridge.RegisterFrameCallback(_ => PollPressed());
            }
            catch
            {
                _frameSub = null;
            }
        }
    }

    internal UiControlInteractions Register(
        IUiControl control,
        bool consumePointerEvents,
        int priority,
        bool dragEnabled,
        float dragThreshold)
    {
        var handle = new UiControlInteractions(this, control, consumePointerEvents, priority, dragEnabled, dragThreshold);
        lock (_gate)
        {
            _targets.Add(handle);
        }

        return handle;
    }

    internal void Unregister(UiControlInteractions handle)
    {
        if (_disposed)
        {
            return;
        }

        UiPointerEventArgs? leaveArgs = null;
        UiPointerEventArgs? dragEndArgs = null;
        lock (_gate)
        {
            if (_hover == handle)
            {
                _hover = null;
                leaveArgs = new UiPointerEventArgs(handle.Control, _lastX, _lastY, MouseButton.None, _lastModifiers);
            }

            if (_potentialDrag == handle)
            {
                _potentialDrag = null;
            }

            if (_drag == handle)
            {
                _drag = null;
                dragEndArgs = new UiPointerEventArgs(handle.Control, _lastX, _lastY, MouseButton.Left, _lastModifiers);
            }

            if (_pressed == handle)
            {
                _pressed = null;
                _pressedConsumed = false;
                handle.IsPressedInternal = false;
            }

            if (_lastClickTarget == handle)
            {
                _lastClickTarget = null;
            }

            handle.IsHoveredInternal = false;
            _targets.Remove(handle);
        }

        if (leaveArgs is not null)
        {
            handle.RaiseMouseLeave(leaveArgs);
        }

        if (dragEndArgs is not null)
        {
            handle.RaiseDragEnded(dragEndArgs);
        }
    }

    internal IDisposable ObserveDown(Action<IUiControl?> callback)
    {
        long id = Interlocked.Increment(ref _nextObserverId);
        lock (_gate)
        {
            _downObservers.Add((id, callback));
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _downObservers.RemoveAll(o => o.Id == id);
            }
        });
    }

    private void HandleMouse(MouseEventArgs args)
    {
        if (_disposed || args.Handled)
        {
            return;
        }

        if (!TryClientToVirtual(args.X, args.Y, out float x, out float y))
        {
            x = args.X;
            y = args.Y;
        }

        _lastX = x;
        _lastY = y;
        _lastModifiers = args.Modifiers;

        switch (args.Kind)
        {
            case InputEventKind.Move:
                ProcessMove(x, y, args.Modifiers);
                break;
            case InputEventKind.Wheel:
                ProcessWheel(x, y, args);
                break;
            case InputEventKind.Down:
                ProcessDown(x, y, args);
                break;
            case InputEventKind.Up:
                if (ProcessUp(x, y, args.Button, args.Modifiers))
                {
                    args.Handled = true;
                }
                break;
        }
    }

    private void PollPressed()
    {
        if (_disposed)
        {
            return;
        }

        UiControlInteractions? pressed;
        MouseButton button;
        lock (_gate)
        {
            pressed = _pressed;
            button = _pressedButton;
        }

        if (pressed is null || button == MouseButton.None)
        {
            return;
        }

        bool stillDown;
        try
        {
            stillDown = _input.IsMouseButtonDown(button);
        }
        catch
        {
            stillDown = false;
        }

        if (!stillDown)
        {
            float x = _lastX;
            float y = _lastY;
            KeyModifiers mods = _input.ActiveModifiers;
            _ = ProcessUp(x, y, button, mods);
        }
    }

    private void ProcessMove(float x, float y, KeyModifiers modifiers)
    {
        UiControlInteractions? hit = HitTest(x, y);
        UiControlInteractions? oldHover;
        UiControlInteractions? newHover;
        lock (_gate)
        {
            oldHover = _hover;
            newHover = hit;
            if (!ReferenceEquals(oldHover, newHover))
            {
                if (oldHover is not null)
                {
                    oldHover.IsHoveredInternal = false;
                }

                if (newHover is not null)
                {
                    newHover.IsHoveredInternal = true;
                }

                _hover = newHover;
            }
        }

        if (!ReferenceEquals(oldHover, newHover))
        {
            if (oldHover is not null)
            {
                oldHover.RaiseMouseLeave(new UiPointerEventArgs(oldHover.Control, x, y, MouseButton.None, modifiers));
            }

            if (newHover is not null)
            {
                newHover.RaiseMouseEnter(new UiPointerEventArgs(newHover.Control, x, y, MouseButton.None, modifiers));
            }
        }

        UiControlInteractions? pressed;
        UiControlInteractions? potentialDrag;
        UiControlInteractions? drag;
        lock (_gate)
        {
            pressed = _pressed;
            potentialDrag = _potentialDrag;
            drag = _drag;
        }

        if (pressed is null)
        {
            return;
        }

        if (drag is null && potentialDrag is not null)
        {
            float dx = x - _downX;
            float dy = y - _downY;
            float threshold = MathF.Max(0f, potentialDrag.DragThreshold);
            if ((dx * dx) + (dy * dy) >= threshold * threshold)
            {
                lock (_gate)
                {
                    _drag = potentialDrag;
                    _potentialDrag = null;
                }

                potentialDrag.RaiseDragStarted(new UiPointerEventArgs(potentialDrag.Control, x, y, MouseButton.Left, modifiers));
                drag = potentialDrag;
            }
        }

        if (drag is not null)
        {
            drag.RaiseDragMoved(new UiPointerEventArgs(drag.Control, x, y, MouseButton.Left, modifiers));
        }
    }

    private void ProcessWheel(float x, float y, MouseEventArgs args)
    {
        UiControlInteractions? hit = HitTest(x, y);
        if (hit is null || !hit.HasWheelHandlers)
        {
            return;
        }

        var ev = new UiPointerEventArgs(hit.Control, x, y, args.Button, args.Modifiers, args.WheelDelta);
        hit.RaiseWheel(ev);
        if (ev.Handled)
        {
            args.Handled = true;
        }
    }

    private void ProcessDown(float x, float y, MouseEventArgs args)
    {
        UiControlInteractions? hit = HitTest(x, y);
        Action<IUiControl?>[] observers;
        lock (_gate)
        {
            observers = _downObservers.Select(o => o.Callback).ToArray();
        }

        foreach (Action<IUiControl?> observer in observers)
        {
            try
            {
                observer(hit?.Control);
            }
            catch
            {
                // Fail-open on observer exceptions.
            }
        }

        if (hit is null)
        {
            return;
        }

        bool consumed = hit.ConsumePointerEvents;
        if (!ReferenceEquals(_hover, hit))
        {
            UiControlInteractions? oldHover;
            lock (_gate)
            {
                oldHover = _hover;
                if (oldHover is not null)
                {
                    oldHover.IsHoveredInternal = false;
                }

                _hover = hit;
                hit.IsHoveredInternal = true;
            }

            oldHover?.RaiseMouseLeave(new UiPointerEventArgs(oldHover.Control, x, y, MouseButton.None, args.Modifiers));
            hit.RaiseMouseEnter(new UiPointerEventArgs(hit.Control, x, y, MouseButton.None, args.Modifiers));
        }

        var ev = new UiPointerEventArgs(hit.Control, x, y, args.Button, args.Modifiers);
        hit.RaisePointerDown(ev);
        if (ev.Handled)
        {
            consumed = true;
        }

        lock (_gate)
        {
            _pressed = hit;
            _pressedButton = args.Button;
            _pressedConsumed = consumed;
            hit.IsPressedInternal = true;
            _downX = x;
            _downY = y;
            _potentialDrag = args.Button == MouseButton.Left && hit.DragEnabled ? hit : null;
            _drag = null;
        }

        if (consumed)
        {
            args.Handled = true;
        }
    }

    private bool ProcessUp(float x, float y, MouseButton button, KeyModifiers modifiers)
    {
        UiControlInteractions? pressed;
        UiControlInteractions? drag;
        bool consumed;
        lock (_gate)
        {
            pressed = _pressed;
            drag = _drag;
            consumed = _pressedConsumed;
            _pressed = null;
            _potentialDrag = null;
            _drag = null;
            _pressedConsumed = false;
            if (pressed is not null)
            {
                pressed.IsPressedInternal = false;
            }
        }

        if (pressed is null)
        {
            return false;
        }

        var upEv = new UiPointerEventArgs(pressed.Control, x, y, button, modifiers);
        pressed.RaisePointerUp(upEv);
        if (upEv.Handled)
        {
            consumed = true;
        }

        if (drag is not null)
        {
            drag.RaiseDragEnded(new UiPointerEventArgs(drag.Control, x, y, MouseButton.Left, modifiers));
            return consumed;
        }

        if (pressed.ConsumePointerEvents)
        {
            consumed = true;
        }

        UiControlInteractions? releaseHit = HitTest(x, y);
        bool clickedSame = ReferenceEquals(releaseHit, pressed);
        if (button == MouseButton.Left && clickedSame)
        {
            bool doubleClick = false;
            lock (_gate)
            {
                long now = Environment.TickCount64;
                float dx = x - _lastClickX;
                float dy = y - _lastClickY;
                if (ReferenceEquals(_lastClickTarget, pressed) &&
                    now - _lastClickTicks <= 400 &&
                    (dx * dx) + (dy * dy) <= 64f)
                {
                    doubleClick = true;
                    _lastClickTarget = null;
                }
                else
                {
                    _lastClickTicks = now;
                    _lastClickTarget = pressed;
                    _lastClickX = x;
                    _lastClickY = y;
                }
            }

            pressed.RaiseClicked(new UiPointerEventArgs(pressed.Control, x, y, MouseButton.Left, modifiers));
            if (doubleClick)
            {
                pressed.RaiseDoubleClicked(new UiPointerEventArgs(pressed.Control, x, y, MouseButton.Left, modifiers));
            }
        }
        else if (button == MouseButton.Right && clickedSame)
        {
            pressed.RaiseRightClicked(new UiPointerEventArgs(pressed.Control, x, y, MouseButton.Right, modifiers));
        }

        return consumed;
    }

    private UiControlInteractions? HitTest(float x, float y)
    {
        UiControlInteractions[] snapshot;
        lock (_gate)
        {
            if (_targets.Count == 0)
            {
                return null;
            }

            snapshot = [.. _targets];
        }

        UiControlInteractions? best = null;
        int bestPriority = int.MinValue;
        long bestOrder = long.MinValue;
        foreach (UiControlInteractions target in snapshot)
        {
            if (!target.IsHitTestVisible())
            {
                continue;
            }

            UiRect rect;
            try
            {
                rect = target.Control.Rect;
            }
            catch
            {
                continue;
            }

            if (rect.Width <= 0f || rect.Height <= 0f)
            {
                continue;
            }

            if (x < rect.X || x >= rect.X + rect.Width || y < rect.Y || y >= rect.Y + rect.Height)
            {
                continue;
            }

            if (target.Priority > bestPriority || (target.Priority == bestPriority && target.Order > bestOrder))
            {
                best = target;
                bestPriority = target.Priority;
                bestOrder = target.Order;
            }
        }

        return best;
    }

    private bool TryClientToVirtual(int clientX, int clientY, out float uiX, out float uiY)
    {
        if (_camera is not null)
        {
            CameraState state = _camera.GetState();
            if (state.ViewportHeight > 0f && state.TryClientPixelsToVirtualUi(clientX, clientY, out uiX, out uiY))
            {
                return true;
            }
        }

        uiX = clientX;
        uiY = clientY;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RegistrationCleanup.DisposeAll([_mouseSub, _frameSub ?? NoopDisposable.Instance]);
        UiControlInteractions[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _targets];
            _targets.Clear();
            _hover = null;
            _pressed = null;
            _potentialDrag = null;
            _drag = null;
            _downObservers.Clear();
        }

        foreach (UiControlInteractions target in snapshot)
        {
            target.MarkDisposed();
        }
    }
}

/// <summary>Concrete pointer interaction handle backed by <see cref="UiPointerRouter"/>.</summary>
internal sealed class UiControlInteractions : IUiControlInteractions
{
    private readonly UiPointerRouter? _router;
    private bool _disposed;

    internal UiControlInteractions(
        UiPointerRouter? router,
        IUiControl control,
        bool consumePointerEvents,
        int priority,
        bool dragEnabled,
        float dragThreshold)
    {
        _router = router;
        Control = control;
        ConsumePointerEvents = consumePointerEvents;
        Priority = priority;
        DragEnabled = dragEnabled;
        DragThreshold = dragThreshold;
        Order = Interlocked.Increment(ref s_order);
    }

    private static long s_order;

    internal long Order { get; }

    internal int Priority { get; }

    internal bool IsHoveredInternal { get; set; }

    internal bool IsPressedInternal { get; set; }

    internal bool IsDisposed => _disposed;

    /// <inheritdoc/>
    public IUiControl Control { get; }

    /// <inheritdoc/>
    public bool IsHovered => IsHoveredInternal;

    /// <inheritdoc/>
    public bool IsPressed => IsPressedInternal;

    /// <inheritdoc/>
    public bool DragEnabled { get; set; }

    /// <inheritdoc/>
    public bool ConsumePointerEvents { get; set; }

    /// <inheritdoc/>
    public float DragThreshold { get; set; }

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? MouseEnter;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? MouseLeave;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? PointerDown;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? PointerUp;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? Clicked;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? RightClicked;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? DoubleClicked;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? DragStarted;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? DragMoved;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? DragEnded;

    /// <inheritdoc/>
    public event Action<UiPointerEventArgs>? Wheel;

    internal bool HasWheelHandlers => Wheel is not null;

    internal bool IsHitTestVisible()
    {
        if (_disposed)
        {
            return false;
        }

        if (Control is UiControlNode node)
        {
            if (node.IsDestroyed || !node.IsEffectivelyVisible())
            {
                return false;
            }

            try
            {
                return node.IsEnabled;
            }
            catch
            {
                return false;
            }
        }

        try
        {
            return Control.Visible && Control.IsEnabled;
        }
        catch
        {
            return false;
        }
    }

    internal void RaiseMouseEnter(UiPointerEventArgs args) => Invoke(MouseEnter, args);
    internal void RaiseMouseLeave(UiPointerEventArgs args) => Invoke(MouseLeave, args);
    internal void RaisePointerDown(UiPointerEventArgs args) => Invoke(PointerDown, args);
    internal void RaisePointerUp(UiPointerEventArgs args) => Invoke(PointerUp, args);
    internal void RaiseClicked(UiPointerEventArgs args) => Invoke(Clicked, args);
    internal void RaiseRightClicked(UiPointerEventArgs args) => Invoke(RightClicked, args);
    internal void RaiseDoubleClicked(UiPointerEventArgs args) => Invoke(DoubleClicked, args);
    internal void RaiseDragStarted(UiPointerEventArgs args) => Invoke(DragStarted, args);
    internal void RaiseDragMoved(UiPointerEventArgs args) => Invoke(DragMoved, args);
    internal void RaiseDragEnded(UiPointerEventArgs args) => Invoke(DragEnded, args);
    internal void RaiseWheel(UiPointerEventArgs args) => Invoke(Wheel, args);

    private static void Invoke(Action<UiPointerEventArgs>? handlers, UiPointerEventArgs args)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<UiPointerEventArgs>)d)(args);
            }
            catch
            {
                // Fail-open on user callback exceptions.
            }
        }
    }

    internal void MarkDisposed()
    {
        _disposed = true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _router?.Unregister(this);
    }
}

/// <summary>Window drag handle implemented via <see cref="IUiControlInteractions"/>.</summary>
internal sealed class UiWindowDragHandle : IUiWindowDragHandle
{
    private readonly UiControlInteractions _interactions;
    private readonly UiDragMoveOptions _options;
    private readonly CameraService? _camera;
    private float _startPointerX;
    private float _startPointerY;
    private UiRect _startRect;
    private bool _dragging;
    private bool _enabled = true;
    private bool _disposed;

    internal UiWindowDragHandle(
        UiPointerRouter? router,
        IUiControl target,
        IUiControl handle,
        UiDragMoveOptions options,
        CameraService? camera)
    {
        Target = target;
        Handle = handle;
        _options = options;
        _camera = camera;
        _interactions = router is not null
            ? router.Register(handle, options.ConsumePointerEvents, priority: 20, dragEnabled: true, options.DragThreshold)
            : new UiControlInteractions(null, handle, options.ConsumePointerEvents, 20, true, options.DragThreshold);
        _interactions.PointerDown += OnPointerDown;
        _interactions.DragStarted += OnDragStarted;
        _interactions.DragMoved += OnDragMoved;
        _interactions.DragEnded += OnDragEnded;
    }

    /// <inheritdoc/>
    public IUiControl Target { get; }

    /// <inheritdoc/>
    public IUiControl Handle { get; }

    /// <inheritdoc/>
    public bool IsDragging => _dragging;

    /// <inheritdoc/>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            _interactions.DragEnabled = value;
        }
    }

    /// <inheritdoc/>
    public event Action<UiRect>? Moved;

    private void OnPointerDown(UiPointerEventArgs args)
    {
        if (!_enabled || args.Button != MouseButton.Left)
        {
            return;
        }

        _startPointerX = args.X;
        _startPointerY = args.Y;
        _startRect = Target.Rect;
        _dragging = false;
    }

    private void OnDragStarted(UiPointerEventArgs args)
    {
        if (!_enabled)
        {
            return;
        }

        _dragging = true;
    }

    private void OnDragMoved(UiPointerEventArgs args)
    {
        if (!_enabled || !_dragging || _disposed)
        {
            return;
        }

        float dx = args.X - _startPointerX;
        float dy = args.Y - _startPointerY;
        float newX = _startRect.X + dx;
        float newY = _startRect.Y + dy;

        if (_options.ClampToViewport)
        {
            CameraState state = _camera?.GetState() ?? CameraState.Invalid;
            float virtualWidth = state.ViewportHeight > 0f
                ? CameraState.VirtualUiHeight * (state.ViewportWidth / state.ViewportHeight)
                : 0f;
            float maxX = virtualWidth > 0f ? MathF.Max(0f, virtualWidth - _startRect.Width) : float.PositiveInfinity;
            float maxY = MathF.Max(0f, CameraState.VirtualUiHeight - _startRect.Height);
            newX = Math.Clamp(newX, 0f, maxX);
            newY = Math.Clamp(newY, 0f, maxY);
        }
        else
        {
            if (_options.MinX.HasValue) newX = MathF.Max(newX, _options.MinX.Value);
            if (_options.MinY.HasValue) newY = MathF.Max(newY, _options.MinY.Value);
            if (_options.MaxX.HasValue) newX = MathF.Min(newX, _options.MaxX.Value);
            if (_options.MaxY.HasValue) newY = MathF.Min(newY, _options.MaxY.Value);
        }

        Target.MoveTo(newX, newY);
        Moved?.Invoke(Target.Rect);
    }

    private void OnDragEnded(UiPointerEventArgs args)
    {
        _dragging = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dragging = false;
        _interactions.PointerDown -= OnPointerDown;
        _interactions.DragStarted -= OnDragStarted;
        _interactions.DragMoved -= OnDragMoved;
        _interactions.DragEnded -= OnDragEnded;
        _interactions.Dispose();
    }
}

/// <summary>Composite rich-text widget built from measured native Label runs.</summary>
internal sealed class UiRichTextWidget : UiWidgetBase, IUiRichTextWidget
{
    private sealed class RunEntry
    {
        internal required UiTextRun Run { get; init; }
        internal required int RunIndex { get; init; }
        internal required ILabel Label { get; init; }
        internal required float MeasuredWidth { get; init; }
        internal required float MeasuredHeight { get; init; }
        internal UiControlInteractions? Interactions { get; init; }
    }

    private readonly List<RunEntry> _entries = [];
    private readonly List<UiTextRun> _runs = [];
    private string _fontId;
    private float _fontSize;
    private float _width;
    private float _height;
    private float _lineSpacing;
    private float _runGap;
    private bool _wrapRequested;
    private bool _wrap;
    private UiTextAlign _align;
    private readonly uint? _hoverBackgroundRgba;

    internal UiRichTextWidget(UiService ui, UiWidgetRootNode root, UiRichTextOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!float.IsFinite(options.Width) || options.Width < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Rich text Width must be finite and non-negative.");
        }

        if (!float.IsFinite(options.LineSpacing) || options.LineSpacing < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Rich text LineSpacing must be finite and non-negative.");
        }

        if (!float.IsFinite(options.RunGap) || options.RunGap < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Rich text RunGap must be finite and non-negative.");
        }

        _fontId = string.IsNullOrWhiteSpace(options.FontId) ? "Fonts.Normal" : options.FontId.Trim();
        _fontSize = options.FontSize;
        _width = options.Width;
        _wrapRequested = options.Wrap;
        _wrap = options.Wrap && options.Width > 0f;
        _lineSpacing = options.LineSpacing;
        _runGap = options.RunGap;
        _align = options.Align;
        _hoverBackgroundRgba = options.HoverBackgroundRgba;
        RootNode.SetSize(MathF.Max(1f, _width), 1f);
    }

    /// <inheritdoc/>
    public IReadOnlyList<UiTextRun> Runs => _runs;

    /// <inheritdoc/>
    public float Width
    {
        get => _width;
        set
        {
            ThrowIfDisposed();
            if (!float.IsFinite(value) || value < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Width must be finite and non-negative.");
            }

            _width = value;
            _wrap = _wrapRequested && value > 0f;
            BuildLayout();
        }
    }

    /// <inheritdoc/>
    public float Height => _height;

    /// <inheritdoc/>
    public float LineSpacing
    {
        get => _lineSpacing;
        set
        {
            ThrowIfDisposed();
            if (!float.IsFinite(value) || value < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "LineSpacing must be finite and non-negative.");
            }

            _lineSpacing = value;
            BuildLayout();
        }
    }

    /// <inheritdoc/>
    public bool Wrap
    {
        get => _wrap;
        set
        {
            ThrowIfDisposed();
            _wrapRequested = value;
            _wrap = value && _width > 0f;
            BuildLayout();
        }
    }

    /// <inheritdoc/>
    public void SetRuns(params UiTextRun[] runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        SetRuns((IEnumerable<UiTextRun>)runs);
    }

    /// <inheritdoc/>
    public void SetRuns(IEnumerable<UiTextRun> runs)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(runs);
        _runs.Clear();
        foreach (UiTextRun run in runs)
        {
            if (run.Text is null)
            {
                _runs.Add(run with { Text = string.Empty });
            }
            else
            {
                _runs.Add(run);
            }
        }

        BuildLayout();
    }

    /// <inheritdoc/>
    public void Clear()
    {
        ThrowIfDisposed();
        _runs.Clear();
        BuildLayout();
    }

    /// <inheritdoc/>
    public void SetPosition(float x, float y)
    {
        ThrowIfDisposed();
        if (!((IUiControl)RootNode).MoveTo(x, y))
        {
            RootNode.SetPosition(x, y);
        }
    }

    /// <inheritdoc/>
    public void SetFont(string fontId, float fontSize = 0f)
    {
        ThrowIfDisposed();
        _fontId = string.IsNullOrWhiteSpace(fontId) ? "Fonts.Normal" : fontId.Trim();
        _fontSize = fontSize;
        BuildLayout();
    }

    /// <inheritdoc/>
    public event Action<UiRichTextPointerEventArgs>? RunClicked;

    /// <inheritdoc/>
    public event Action<UiRichTextPointerEventArgs>? RunRightClicked;

    /// <inheritdoc/>
    public event Action<UiRichTextPointerEventArgs>? RunHovered;

    /// <inheritdoc/>
    public event Action<UiRichTextPointerEventArgs>? RunHoverLeft;

    protected override void DisposeCore()
    {
        ClearEntries();
        _runs.Clear();
    }

    private void ClearEntries()
    {
        foreach (RunEntry entry in _entries)
        {
            entry.Interactions?.Dispose();
            if (entry.Label is UiControlNode node && !node.IsDestroyed)
            {
                node.Destroy();
            }
        }

        _entries.Clear();
    }

    private void BuildLayout()
    {
        ClearEntries();
        var chunks = new List<(int RunIndex, UiTextRun Run, string Text)>();
        for (int i = 0; i < _runs.Count; i++)
        {
            UiTextRun run = _runs[i];
            if (string.IsNullOrEmpty(run.Text))
            {
                continue;
            }

            int start = 0;
            while (start <= run.Text.Length)
            {
                int nl = run.Text.IndexOf('\n', start);
                bool hasNewline = nl >= 0;
                int end = hasNewline ? nl : run.Text.Length;
                string lineText = run.Text[start..end];
                if (_wrap && _width > 0f)
                {
                    AppendWrappedChunks(chunks, i, run, lineText);
                }
                else if (lineText.Length > 0)
                {
                    chunks.Add((i, run, lineText));
                }

                if (!hasNewline)
                {
                    break;
                }

                chunks.Add((i, run, "\n"));
                start = nl + 1;
                if (start > run.Text.Length)
                {
                    break;
                }
            }
        }

        int lineIndex = 0;
        float lineX = 0f;
        float lineMaxHeight = 0f;
        int lastPlacedRunIndex = -1;
        var lineHeights = new List<float>();
        var placements = new List<(RunEntry Entry, float X, int Line)>();
        var lineWidths = new List<float>();

        foreach ((int runIndex, UiTextRun run, string chunkText) in chunks)
        {
            if (chunkText == "\n")
            {
                lineHeights.Add(lineMaxHeight);
                lineWidths.Add(lineX);
                lineIndex++;
                lineX = 0f;
                lineMaxHeight = 0f;
                lastPlacedRunIndex = -1;
                continue;
            }

            string markup = UiRichText.Format([run with { Text = chunkText }]);
            ILabel label = Ui.CreateLabel(RootNode, string.Empty, $"{RootNode.Id}_run_{_entries.Count}");
            UiControlNode labelNode = (UiControlNode)label;
            if (!string.IsNullOrWhiteSpace(_fontId))
            {
                label.SetFont(_fontId, _fontSize);
            }

            if (_align != UiTextAlign.MiddleLeft)
            {
                label.SetTextAlign(_align);
            }

            // Measure the plain run text with the label's native style, then apply the styled markup for display.
            label.Text = chunkText;
            UiSize measured = label.MeasureText(chunkText);
            if (measured.Width <= 0f || measured.Height <= 0f)
            {
                measured = new UiSize(MathF.Max(1f, chunkText.Length * 8f), _fontSize > 0f ? _fontSize + 4f : 22f);
            }

            label.Text = markup;

            float labelWidth = MathF.Max(1f, measured.Width + 1f);
            float labelHeight = MathF.Max(1f, measured.Height + 1f);
            if (lineX > 0.01f && lastPlacedRunIndex >= 0 && lastPlacedRunIndex != runIndex)
            {
                lineX += _runGap;
            }

            bool startsLine = lineX <= 0.01f;
            if (_wrap && _width > 0f && !startsLine && lineX + labelWidth > _width + 0.01f)
            {
                lineHeights.Add(lineMaxHeight);
                lineWidths.Add(lineX);
                lineIndex++;
                lineX = 0f;
                lineMaxHeight = 0f;
                lastPlacedRunIndex = -1;
            }

            bool interactive = run.Interactive || run.OnClick is not null || run.OnRightClick is not null;
            UiControlInteractions? interactions = interactive
                ? Ui.CreateInteractions(label, consumePointerEvents: true, priority: 5)
                : null;
            UiTextRun capturedRun = run;
            int capturedIndex = runIndex;
            UiControlNode capturedLabel = labelNode;
            if (interactions is not null)
            {
                interactions.MouseEnter += _ =>
                {
                    uint? hoverBg = capturedRun.HoverBackgroundRgba ?? _hoverBackgroundRgba;
                    if (hoverBg.HasValue)
                    {
                        capturedLabel.SetBackgroundColorRgba(hoverBg.Value);
                    }

                    RunHovered?.Invoke(new UiRichTextPointerEventArgs(capturedIndex, capturedRun, MouseButton.None, KeyModifiers.None));
                };
                interactions.MouseLeave += _ =>
                {
                    if (capturedRun.HoverBackgroundRgba.HasValue || _hoverBackgroundRgba.HasValue)
                    {
                        capturedLabel.SetBackgroundColorRgba(0u);
                    }

                    RunHoverLeft?.Invoke(new UiRichTextPointerEventArgs(capturedIndex, capturedRun, MouseButton.None, KeyModifiers.None));
                };
                interactions.Clicked += e =>
                {
                    try { capturedRun.OnClick?.Invoke(); } catch { }
                    RunClicked?.Invoke(new UiRichTextPointerEventArgs(capturedIndex, capturedRun, MouseButton.Left, e.Modifiers));
                };
                interactions.RightClicked += e =>
                {
                    try { capturedRun.OnRightClick?.Invoke(); } catch { }
                    RunRightClicked?.Invoke(new UiRichTextPointerEventArgs(capturedIndex, capturedRun, MouseButton.Right, e.Modifiers));
                };
            }

            var entry = new RunEntry
            {
                Run = capturedRun,
                RunIndex = capturedIndex,
                Label = label,
                MeasuredWidth = labelWidth,
                MeasuredHeight = labelHeight,
                Interactions = interactions,
            };
            _entries.Add(entry);
            placements.Add((entry, lineX, lineIndex));
            lineX += labelWidth;
            lastPlacedRunIndex = runIndex;
            lineMaxHeight = MathF.Max(lineMaxHeight, labelHeight);
        }

        lineHeights.Add(lineMaxHeight);
        lineWidths.Add(lineX);
        while (lineHeights.Count > 1 && lineHeights[^1] <= 0f && lineWidths[^1] <= 0f && lineIndex >= lineHeights.Count - 1)
        {
            // Keep a trailing empty line only when an explicit newline ended the last line.
            break;
        }

        float y = 0f;
        float contentWidth = 0f;
        for (int i = 0; i < lineHeights.Count; i++)
        {
            contentWidth = MathF.Max(contentWidth, lineWidths[i]);
            float h = lineHeights[i];
            if (i < lineHeights.Count - 1)
            {
                y += h + _lineSpacing;
            }
            else
            {
                y += h;
            }
        }

        float[] lineTops = new float[lineHeights.Count];
        float cursorY = 0f;
        for (int i = 0; i < lineHeights.Count; i++)
        {
            lineTops[i] = cursorY;
            cursorY += lineHeights[i] + _lineSpacing;
        }

        for (int i = 0; i < placements.Count; i++)
        {
            (RunEntry entry, float x, int line) = placements[i];
            entry.Label.SetSize(entry.MeasuredWidth, entry.MeasuredHeight);
            PlaceRelative(entry.Label, RootNode, x, lineTops[line]);
        }

        _height = MathF.Max(1f, y);
        float finalWidth = _width > 0f ? _width : MathF.Max(1f, contentWidth);
        RootNode.SetSize(finalWidth, _height);
    }

    private static void AppendWrappedChunks(List<(int RunIndex, UiTextRun Run, string Text)> chunks, int runIndex, UiTextRun run, string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            while (i < text.Length && char.IsWhiteSpace(text[i]) && text[i] != '\n')
            {
                i++;
            }

            if (i == start)
            {
                i++;
            }

            chunks.Add((runIndex, run, text[start..i]));
        }
    }
}

/// <summary>Resolves item art from BaseItemTypes/ItemVisualIdentity and unique item tables.</summary>
internal static class UiItemArtResolver
{
    internal static bool TryResolve(IDatTableService? dat, string? itemIdOrName, out UiItemArt? art)
    {
        art = null;
        if (dat is null || string.IsNullOrWhiteSpace(itemIdOrName))
        {
            return false;
        }

        string key = itemIdOrName.Trim();
        if (key.StartsWith("Art/", StringComparison.OrdinalIgnoreCase) ||
            key.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) && key.Contains('/'))
        {
            art = new UiItemArt(string.Empty, Path.GetFileNameWithoutExtension(key), 1, 1, 0, string.Empty, key);
            return true;
        }

        IDatTable? baseTypes = dat.GetTable("BaseItemTypes");
        if (baseTypes is not null)
        {
            IDatRow? row = baseTypes.FindById(key) ?? baseTypes.FindFirst("Name", key, StringComparison.OrdinalIgnoreCase);
            if (row is null && key.StartsWith("Metadata/Items/", StringComparison.OrdinalIgnoreCase) is false)
            {
                row = baseTypes.FindById("Metadata/Items/" + key.TrimStart('/'));
            }

            if (row is not null && TryBuildBaseArt(dat, row, out art))
            {
                return true;
            }
        }

        return TryResolveUnique(dat, key, out art);
    }

    private static bool TryBuildBaseArt(IDatTableService dat, IDatRow row, out UiItemArt? art)
    {
        art = null;
        string id = row.GetString("Id");
        string name = row.GetString("Name");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = id;
        }

        int width = row.GetInt32("Width", 1);
        int height = row.GetInt32("Height", 1);
        int drop = row.GetInt32("DropLevel");
        string visualId = string.Empty;
        string icon = string.Empty;
        ulong? iviKey = row.GetForeignRow("ItemVisualIdentity");
        if (iviKey.HasValue)
        {
            IDatRow? visual = dat.GetRow("ItemVisualIdentity", (int)iviKey.Value);
            if (visual is not null)
            {
                visualId = visual.GetString("Id");
                icon = NormalizeIconPath(visual.GetString("DDSFile"));
            }
        }

        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(icon))
        {
            return false;
        }

        art = new UiItemArt(id, name, Math.Max(1, width), Math.Max(1, height), drop, visualId, icon);
        return true;
    }

    private static bool TryResolveUnique(IDatTableService dat, string uniqueName, out UiItemArt? art)
    {
        art = null;
        IDatTable? layout = dat.GetTable("UniqueStashLayout");
        IDatTable? words = dat.GetTable("Words");
        IDatTable? visuals = dat.GetTable("ItemVisualIdentity");
        if (layout is null || words is null || visuals is null)
        {
            return false;
        }

        foreach (IDatRow row in layout.Rows)
        {
            ulong? wordsKey = row.GetForeignRow("WordsKey");
            if (!wordsKey.HasValue)
            {
                continue;
            }

            IDatRow? word = words.GetRow((int)wordsKey.Value);
            if (word is null)
            {
                continue;
            }

            string name = word.GetString("Text");
            if (string.IsNullOrWhiteSpace(name))
            {
                name = word.GetString("Text2");
            }

            if (!string.Equals(name, uniqueName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string icon = string.Empty;
            string visualId = string.Empty;
            ulong? iviKey = row.GetForeignRow("ItemVisualIdentityKey");
            if (iviKey.HasValue)
            {
                IDatRow? visual = visuals.GetRow((int)iviKey.Value);
                if (visual is not null)
                {
                    visualId = visual.GetString("Id");
                    icon = NormalizeIconPath(visual.GetString("DDSFile"));
                }
            }

            if (string.IsNullOrWhiteSpace(icon))
            {
                continue;
            }

            int width = row.GetInt32("OverrideWidth", 1);
            int height = row.GetInt32("OverrideHeight", 1);
            art = new UiItemArt(string.Empty, name, Math.Max(1, width), Math.Max(1, height), 0, visualId, icon, IsUnique: true);
            return true;
        }

        return false;
    }

    private static string NormalizeIconPath(string raw)
    {
        string icon = (raw ?? string.Empty).Trim();
        if (icon.Length == 0)
        {
            return string.Empty;
        }

        if (!icon.StartsWith("Art/", StringComparison.OrdinalIgnoreCase))
        {
            if (icon.StartsWith("2DItems/", StringComparison.OrdinalIgnoreCase))
            {
                icon = "Art/" + icon;
            }
            else if (!icon.Contains('/'))
            {
                icon = "Art/2DItems/" + icon;
            }
        }

        if (!icon.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
        {
            icon += ".dds";
        }

        return icon;
    }
}

/// <summary>Composite stock item-art preview.</summary>
internal sealed class UiItemPreviewWidget : UiWidgetBase, IUiItemPreview
{
    private readonly UiPictureNode _icon;
    private readonly UiControlNode _rootNode;
    private UiItemArt? _art;
    private string? _overridePath;
    private float _size;

    internal UiItemPreviewWidget(UiService ui, UiWidgetRootNode root, UiItemPreviewOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!float.IsFinite(options.Size) || options.Size <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Size, "Preview size must be finite and positive.");
        }

        _rootNode = root;
        _size = options.Size;
        _overridePath = string.IsNullOrWhiteSpace(options.IconPathOverride) ? null : options.IconPathOverride.Trim();
        root.SetSize(_size, _size);
        root.SetBackgroundColorRgba(options.BackgroundRgba);
        root.SetBorderColorRgba(options.BorderRgba);
        _icon = (UiPictureNode)Ui.CreatePicture(root, null, $"{root.Id}_icon");
        _icon.SetSize(_size, _size);
        PlaceRelative(_icon, root, 0f, 0f);
        _icon.Visible = false;
    }

    /// <inheritdoc/>
    public IPicture Icon => _icon;

    /// <inheritdoc/>
    public UiItemArt? Art => _art;

    /// <inheritdoc/>
    public bool TrySetItem(string itemIdOrName)
    {
        ThrowIfDisposed();
        if (!UiItemArtResolver.TryResolve(Ui.DatTables, itemIdOrName, out UiItemArt? art) || art is null)
        {
            _art = null;
            ApplyIcon();
            return false;
        }

        _art = art;
        ApplyIcon();
        return _icon.Visible;
    }

    /// <inheritdoc/>
    public void SetIconOverride(string? texturePath)
    {
        ThrowIfDisposed();
        string normalized = (texturePath ?? string.Empty).Trim();
        _overridePath = normalized.Length == 0 ? null : normalized;
        ApplyIcon();
    }

    /// <inheritdoc/>
    public void SetSize(float size)
    {
        ThrowIfDisposed();
        if (!float.IsFinite(size) || size <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Preview size must be finite and positive.");
        }

        _size = size;
        _rootNode.SetSize(_size, _size);
        _icon.SetSize(_size, _size);
    }

    private void ApplyIcon()
    {
        string path = !string.IsNullOrWhiteSpace(_overridePath)
            ? _overridePath
            : _art?.IconPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            _icon.Visible = false;
            return;
        }

        if (!string.Equals(_icon.TexturePath, path, StringComparison.OrdinalIgnoreCase))
        {
            _icon.SetTexture(path);
        }

        _icon.Visible = true;
    }
}

/// <summary>Custom draggable title bar/chrome attached to a window.</summary>
internal sealed class UiWindowChromeWidget : UiWidgetBase, IUiWindowChrome
{
    private readonly IUiControl _window;
    private readonly UiWindowChromeOptions _options;
    private readonly UiLabelNode _titleLabel;
    private readonly IButton? _closeButton;
    private UiControlInteractions? _closeInteractions;
    private IUiWindowDragHandle? _drag;
    private float _width = 300f;
    private bool _draggable;

    internal UiWindowChromeWidget(UiService ui, UiWidgetRootNode root, IUiControl window, UiWindowChromeOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(options);
        if (!float.IsFinite(options.Height) || options.Height <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Height, "Window chrome height must be positive.");
        }

        _window = window;
        _options = options;
        _draggable = options.Draggable;
        root.SetSize(_width, options.Height);
        root.SetBackgroundColorRgba(options.BackgroundRgba);
        root.SetBorderColorRgba(options.BorderRgba);
        if (!string.IsNullOrWhiteSpace(options.BackgroundTexture))
        {
            root.SetBackgroundTexture(options.BackgroundTexture);
        }

        if (!string.IsNullOrWhiteSpace(options.BorderTexture))
        {
            ((IUiControl)root).SetBorderTexture(options.BorderTexture);
        }

        _titleLabel = (UiLabelNode)Ui.CreateLabel(root, options.Title ?? string.Empty, $"{root.Id}_title");
        _titleLabel.SetFont(options.FontId, options.FontSize);
        _titleLabel.SetTextAlign(UiTextAlign.MiddleLeft);
        _titleLabel.SetForegroundColorRgba(options.TextRgba);

        if (options.ShowCloseButton)
        {
            IUiControl closeControl = Ui.CreateButton(root, string.Empty, $"{root.Id}_close");
            _closeButton = (IButton)closeControl;
            _closeButton.SetFont(options.FontId, options.FontSize);
            _closeButton.SetTextAlign(UiTextAlign.MiddleCentre);
            _closeButton.SetBackgroundColorRgba(options.ButtonBackgroundRgba);
            _closeButton.SetBorderColorRgba(options.BorderRgba);
            _closeButton.SetForegroundColorRgba(options.ButtonTextRgba);
            _closeButton.Text = string.IsNullOrEmpty(options.CloseGlyph) ? "X" : options.CloseGlyph;
            if (!string.IsNullOrWhiteSpace(options.CloseButtonNormalImage))
            {
                _closeButton.SetButtonImage(UiButtonImageState.Normal, options.CloseButtonNormalImage);
            }
            if (!string.IsNullOrWhiteSpace(options.CloseButtonHoverImage))
            {
                _closeButton.SetButtonImage(UiButtonImageState.Hover, options.CloseButtonHoverImage);
            }
            if (!string.IsNullOrWhiteSpace(options.CloseButtonPressedImage))
            {
                _closeButton.SetButtonImage(UiButtonImageState.Pressed, options.CloseButtonPressedImage);
            }

            _closeInteractions = Ui.CreateInteractions(_closeButton, consumePointerEvents: true, priority: 30);
            _closeInteractions.MouseEnter += _ => _closeButton.SetBackgroundColorRgba(options.ButtonHoverBackgroundRgba);
            _closeInteractions.MouseLeave += _ => _closeButton.SetBackgroundColorRgba(options.ButtonBackgroundRgba);
            _closeInteractions.PointerDown += _ => _closeButton.SetBackgroundColorRgba(options.ButtonPressedBackgroundRgba);
            _closeInteractions.PointerUp += _ => _closeButton.SetBackgroundColorRgba(options.ButtonBackgroundRgba);
            _closeInteractions.Clicked += _ => OnCloseClicked();
        }

        if (_draggable)
        {
            _drag = Ui.EnableWindowDrag(window, root, new UiDragMoveOptions
            {
                ConsumePointerEvents = true,
                DragThreshold = 2f,
                ClampToViewport = true,
            });
        }

        float windowWidth = TryGetWindowWidth();
        if (windowWidth > 0f)
        {
            _width = windowWidth;
        }

        ApplyLayout();
        if (windowWidth > 0f)
        {
            PlaceRelative(root, window, 0f, 0f);
        }
    }

    /// <inheritdoc/>
    public IUiControl TitleBar => RootNode;

    /// <inheritdoc/>
    public ILabel TitleLabel => _titleLabel;

    /// <inheritdoc/>
    public IUiControl? CloseButton => (IUiControl?)_closeButton;

    /// <inheritdoc/>
    public string Title
    {
        get => _titleLabel.Text;
        set
        {
            ThrowIfDisposed();
            _titleLabel.Text = value ?? string.Empty;
        }
    }

    /// <inheritdoc/>
    public bool Draggable
    {
        get => _draggable;
        set
        {
            ThrowIfDisposed();
            _draggable = value;
            if (_drag is not null)
            {
                _drag.Enabled = value;
            }
        }
    }

    /// <inheritdoc/>
    public event Action? CloseRequested;

    /// <inheritdoc/>
    public void SyncLayout()
    {
        ThrowIfDisposed();
        float width = TryGetWindowWidth();
        if (width > 0f)
        {
            _width = width;
        }

        ApplyLayout();
    }

    /// <inheritdoc/>
    public void SetSize(float width)
    {
        ThrowIfDisposed();
        if (!float.IsFinite(width) || width <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be finite and positive.");
        }

        _width = width;
        ApplyLayout();
    }

    private float TryGetWindowWidth()
    {
        try
        {
            return _window.Rect.Width;
        }
        catch
        {
            return 0f;
        }
    }

    private void ApplyLayout()
    {
        float height = _options.Height;
        float padding = MathF.Max(0f, _options.PaddingX);
        float closeWidth = _closeButton is not null ? MathF.Min(MathF.Max(1f, _options.CloseButtonWidth), MathF.Max(1f, _width)) : 0f;
        float closeGap = _closeButton is not null ? MathF.Min(4f, closeWidth * 0.25f) : 0f;
        float titleWidth = MathF.Max(0f, _width - (2f * padding) - closeWidth - closeGap);
        RootNode.SetSize(_width, height);
        _titleLabel.SetSize(MathF.Max(1f, titleWidth), MathF.Max(1f, height));
        PlaceRelative(_titleLabel, RootNode, padding, 0f);
        if (_closeButton is not null)
        {
            float closeX = MathF.Max(0f, _width - closeWidth - 2f);
            _closeButton.SetSize(closeWidth, MathF.Max(1f, height - 4f));
            PlaceRelative(_closeButton, RootNode, closeX, 2f);
        }
    }

    private void OnCloseClicked()
    {
        if (IsDisposed)
        {
            return;
        }

        CloseRequested?.Invoke();
        if (!_options.CloseWindowOnClick)
        {
            return;
        }

        if (_window is IUiWindow win && win.IsOpen)
        {
            win.Close();
        }
        else
        {
            _window.Visible = false;
        }
    }

    protected override void DisposeCore()
    {
        _closeInteractions?.Dispose();
        _closeInteractions = null;
        _drag?.Dispose();
        _drag = null;
    }
}
