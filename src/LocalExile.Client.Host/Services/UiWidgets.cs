using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>Root <c>Frame</c> node for composite widgets; exposes a callback invoked before destruction.</summary>
internal sealed class UiWidgetRootNode : UiControlNode
{
    internal Action? OnDestroyed { get; set; }

    internal UiWidgetRootNode(string id, UiControlNode? parent)
        : base(id, "Frame", parent)
    {
    }

    protected override void OnBeforeDestroy()
    {
        base.OnBeforeDestroy();
        Action? callback = OnDestroyed;
        OnDestroyed = null;
        callback?.Invoke();
    }
}

/// <summary>Common lifetime, visibility, and geometry plumbing for composite widget handles.</summary>
internal abstract class UiWidgetBase : IDisposable
{
    private bool _disposed;

    protected UiWidgetBase(UiService ui, UiWidgetRootNode root)
    {
        Ui = ui;
        RootNode = root;
        root.OnDestroyed = OnRootDestroyed;
    }

    protected UiService Ui { get; }

    protected UiWidgetRootNode RootNode { get; }

    protected bool IsDisposed => Volatile.Read(ref _disposed);

    /// <summary>Root <c>Frame</c> control representing the widget.</summary>
    public IUiControl Root => RootNode;

    /// <summary>Gets or sets whether the widget root is visible.</summary>
    public bool Visible
    {
        get => RootNode.Visible;
        set => RootNode.Visible = value;
    }

    /// <summary>Current screen-space rectangle of <see cref="Root"/>.</summary>
    public UiRect Rect => RootNode.Rect;

    protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

    /// <summary>Destroys the widget root (and its child controls) and releases subscriptions.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        try
        {
            DisposeCore();
        }
        finally
        {
            if (!RootNode.IsDestroyed)
            {
                RootNode.Destroy();
            }
        }
    }

    private void OnRootDestroyed()
    {
        if (Interlocked.Exchange(ref _disposed, true))
        {
            return;
        }

        DisposeCore();
    }

    protected virtual void DisposeCore()
    {
    }

    /// <summary>Places <paramref name="child"/> at (x, y) relative to its parent's current top-left corner.</summary>
    protected static void PlaceRelative(IUiControl child, IUiControl parent, float x, float y)
    {
        UiRect bounds = parent.Rect;
        if (!child.MoveTo(bounds.X + x, bounds.Y + y))
        {
            child.SetPosition(x, y);
        }
    }

    protected static float RequirePositive(float value, string name)
    {
        if (!float.IsFinite(value) || value <= 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and positive.");
        }

        return value;
    }

    protected static float RequireNonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and non-negative.");
        }

        return value;
    }

    protected static void RequireFinite(float value, string name)
    {
        if (!float.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite.");
        }
    }

    protected static int PixelSize(float value) =>
        Math.Max(1, (int)MathF.Round(value, MidpointRounding.AwayFromZero));
}

/// <summary>Composite panel widget: shadow picture, rounded background picture, and content frame.</summary>
internal sealed class UiPanelWidget : UiWidgetBase, IUiPanelWidget
{
    private readonly IPicture _shadow;
    private readonly IPicture _background;
    private readonly UiControlNode _content;
    private readonly float _padding;
    private float _width;
    private float _height;
    private UiPanelStyle _style;

    internal UiPanelWidget(UiService ui, UiWidgetRootNode root, UiPanelOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        _width = RequirePositive(options.Width, nameof(options.Width));
        _height = RequirePositive(options.Height, nameof(options.Height));
        _padding = RequireNonNegative(options.Padding, nameof(options.Padding));
        _style = options.Style ?? throw new ArgumentNullException(nameof(options), "Panel style cannot be null.");
        ValidateStyle(_style);

        root.SetSize(_width, _height);

        UiShape shadowInitial = _style.Shadow
            ? BuildShadowShape(_style)
            : new UiShape { Kind = UiShapeKind.Shadow, Width = 1, Height = 1, ShadowRgba = 0u };
        _shadow = Ui.Shapes.CreatePicture(root, shadowInitial, $"{root.Id}_shadow");
        _background = Ui.Shapes.CreatePicture(root, BuildBackgroundShape(_style), $"{root.Id}_background");
        _content = (UiControlNode)Ui.CreateFrame(root, $"{root.Id}_content");
        ApplyVisuals();
    }

    /// <inheritdoc/>
    public IUiControl Content => _content;

    /// <inheritdoc/>
    public UiPanelStyle Style => _style;

    /// <inheritdoc/>
    public void SetStyle(UiPanelStyle style)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(style);
        ValidateStyle(style);
        _style = style;
        ApplyVisuals();
    }

    /// <inheritdoc/>
    public void SetSize(float width, float height)
    {
        ThrowIfDisposed();
        _width = RequirePositive(width, nameof(width));
        _height = RequirePositive(height, nameof(height));
        RootNode.SetSize(_width, _height);
        ApplyVisuals();
    }

    private void ApplyVisuals()
    {
        Ui.Shapes.ApplyShape(_background, BuildBackgroundShape(_style), resize: true);
        PlaceRelative(_background, RootNode, 0f, 0f);
        _background.Visible = true;

        if (_style.Shadow)
        {
            int padding = UiShapeRasterizer.ComputeShadowPadding(_style.ShadowBlur);
            Ui.Shapes.ApplyShape(_shadow, BuildShadowShape(_style), resize: true);
            PlaceRelative(_shadow, RootNode, -padding + _style.ShadowOffsetX, -padding + _style.ShadowOffsetY);
            _shadow.Visible = true;
        }
        else
        {
            _shadow.Visible = false;
        }

        _content.SetSize(MathF.Max(0f, _width - (2f * _padding)), MathF.Max(0f, _height - (2f * _padding)));
        PlaceRelative(_content, RootNode, _padding, _padding);
    }

    private UiShape BuildBackgroundShape(UiPanelStyle style) => new()
    {
        Kind = UiShapeKind.RoundedRect,
        Width = PixelSize(_width),
        Height = PixelSize(_height),
        FillRgba = style.FillRgba,
        BorderRgba = style.BorderRgba,
        BorderWidth = style.BorderWidth,
        CornerRadius = style.CornerRadius,
    };

    private UiShape BuildShadowShape(UiPanelStyle style)
    {
        int padding = UiShapeRasterizer.ComputeShadowPadding(style.ShadowBlur);
        return new UiShape
        {
            Kind = UiShapeKind.Shadow,
            Width = PixelSize(_width) + (2 * padding),
            Height = PixelSize(_height) + (2 * padding),
            CornerRadius = style.CornerRadius,
            ShadowBlur = style.ShadowBlur,
            ShadowRgba = style.ShadowRgba,
        };
    }

    private static void ValidateStyle(UiPanelStyle style)
    {
        RequireNonNegative(style.BorderWidth, nameof(style.BorderWidth));
        RequireNonNegative(style.CornerRadius, nameof(style.CornerRadius));
        RequireNonNegative(style.ShadowBlur, nameof(style.ShadowBlur));
        RequireFinite(style.ShadowOffsetX, nameof(style.ShadowOffsetX));
        RequireFinite(style.ShadowOffsetY, nameof(style.ShadowOffsetY));
    }

    protected override void DisposeCore()
    {
        if (Ui.Shapes is UiShapeService shapes)
        {
            if (_shadow is not null) shapes.ReleasePicture(_shadow);
            if (_background is not null) shapes.ReleasePicture(_background);
        }
    }
}

/// <summary>Composite progress bar widget: rounded track picture plus gradient fill picture.</summary>
internal sealed class UiProgressBarWidget : UiWidgetBase, IUiProgressBarWidget
{
    private readonly UiProgressBarOptions _options;
    private readonly IPicture _track;
    private readonly IPicture _fill;
    private float _width;
    private float _height;
    private double _value;
    private int _lastFillWidth = -1;
    private int _lastFillHeight = -1;

    internal UiProgressBarWidget(UiService ui, UiWidgetRootNode root, UiProgressBarOptions options)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _width = RequirePositive(options.Width, nameof(options.Width));
        _height = RequirePositive(options.Height, nameof(options.Height));
        RequireNonNegative(options.TrackBorderWidth, nameof(options.TrackBorderWidth));
        RequireNonNegative(options.CornerRadius, nameof(options.CornerRadius));
        RequireNonNegative(options.Padding, nameof(options.Padding));
        _value = Clamp01(options.Value);

        root.SetSize(_width, _height);
        _track = Ui.Shapes.CreatePicture(root, BuildTrackShape(), $"{root.Id}_track");
        _fill = Ui.Shapes.CreatePicture(root, BuildFillShape(1, 1), $"{root.Id}_fill");
        UpdateVisuals(updateTrack: true, forceFill: true);
    }

    /// <inheritdoc/>
    public double Value
    {
        get => _value;
        set => SetValueCore(value);
    }

    /// <inheritdoc/>
    public event Action<double>? ValueChanged;

    /// <inheritdoc/>
    public void SetValue(double value) => SetValueCore(value);

    /// <inheritdoc/>
    public void SetSize(float width, float height)
    {
        ThrowIfDisposed();
        _width = RequirePositive(width, nameof(width));
        _height = RequirePositive(height, nameof(height));
        RootNode.SetSize(_width, _height);
        UpdateVisuals(updateTrack: true, forceFill: true);
    }

    protected override void DisposeCore()
    {
        var shapes = (UiShapeService)Ui.Shapes;
        if (_fill is not null) shapes.ReleasePicture(_fill);
        if (_track is not null) shapes.ReleasePicture(_track);
    }

    private void SetValueCore(double value)
    {
        ThrowIfDisposed();
        double next = Clamp01(value);
        if (next == _value)
        {
            return;
        }

        _value = next;
        UpdateVisuals(updateTrack: false, forceFill: false);
        ValueChanged?.Invoke(next);
    }

    private void UpdateVisuals(bool updateTrack, bool forceFill)
    {
        if (updateTrack)
        {
            Ui.Shapes.ApplyShape(_track, BuildTrackShape(), resize: true);
            PlaceRelative(_track, RootNode, 0f, 0f);
        }

        float padding = MathF.Min(_options.Padding, MathF.Max(0f, (MathF.Min(_width, _height) * 0.5f) - 0.5f));
        int innerWidth = Math.Max(0, (int)MathF.Round(_width - (2f * padding), MidpointRounding.AwayFromZero));
        int innerHeight = Math.Max(0, (int)MathF.Round(_height - (2f * padding), MidpointRounding.AwayFromZero));
        int fillWidth = innerWidth <= 0 || innerHeight <= 0 || _value <= 0.0
            ? 0
            : Math.Max(1, (int)Math.Round(innerWidth * _value, MidpointRounding.AwayFromZero));

        if (fillWidth < 1 || innerHeight < 1)
        {
            _fill.Visible = false;
            return;
        }

        _fill.Visible = true;
        if (forceFill || fillWidth != _lastFillWidth || innerHeight != _lastFillHeight)
        {
            ((UiShapeService)Ui.Shapes).ApplyShape(
                _fill, BuildFillShape(fillWidth, innerHeight), resize: true, ephemeral: true);
            _lastFillWidth = fillWidth;
            _lastFillHeight = innerHeight;
        }

        PlaceRelative(_fill, RootNode, padding, padding);
    }

    private UiShape BuildTrackShape() => new()
    {
        Kind = UiShapeKind.RoundedRect,
        Width = PixelSize(_width),
        Height = PixelSize(_height),
        FillRgba = _options.TrackRgba,
        BorderRgba = _options.TrackBorderRgba,
        BorderWidth = _options.TrackBorderWidth,
        CornerRadius = _options.CornerRadius,
    };

    private UiShape BuildFillShape(int width, int height)
    {
        float padding = MathF.Min(_options.Padding, MathF.Max(0f, (MathF.Min(_width, _height) * 0.5f) - 0.5f));
        return new UiShape
        {
            Kind = UiShapeKind.GradientLinear,
            Width = Math.Max(1, width),
            Height = Math.Max(1, height),
            CornerRadius = MathF.Max(0f, _options.CornerRadius - padding),
            GradientStartRgba = _options.FillStartRgba,
            GradientEndRgba = _options.FillEndRgba,
            GradientHorizontal = true,
        };
    }

    private static double Clamp01(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        return Math.Clamp(value, 0.0, 1.0);
    }
}

/// <summary>Composite interactive horizontal slider widget with low-level mouse drag support.</summary>
internal sealed class UiSliderWidget : UiWidgetBase, IUiSliderWidget
{
    private readonly UiSliderOptions _options;
    private readonly IInputService? _input;
    private readonly ICameraService? _camera;
    private readonly IPicture _track;
    private readonly IPicture _fill;
    private readonly IPicture _knob;
    private readonly double _minimum;
    private readonly double _maximum;
    private readonly double _step;
    private float _width;
    private float _height;
    private double _value;
    private int _pixelWidth;
    private int _pixelHeight;
    private int _knobPixels;
    private int _trackPixels;
    private int _lastFillWidth = -1;
    private IDisposable? _mouseSub;
    private bool _dragging;

    internal UiSliderWidget(UiService ui, UiWidgetRootNode root, UiSliderOptions options, IInputService? input, ICameraService? camera)
        : base(ui, root)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _width = RequirePositive(options.Width, nameof(options.Width));
        _height = RequirePositive(options.Height, nameof(options.Height));
        if (!double.IsFinite(options.Minimum) || !double.IsFinite(options.Maximum))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Slider Minimum and Maximum must be finite.");
        }

        if (options.Maximum <= options.Minimum)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Slider Maximum must be greater than Minimum.");
        }

        if (!double.IsFinite(options.Step) || options.Step < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Step, "Slider Step must be finite and non-negative.");
        }

        RequirePositive(options.TrackThickness, nameof(options.TrackThickness));
        RequirePositive(options.KnobSize, nameof(options.KnobSize));
        RequireNonNegative(options.TrackBorderWidth, nameof(options.TrackBorderWidth));
        RequireNonNegative(options.KnobBorderWidth, nameof(options.KnobBorderWidth));
        _minimum = options.Minimum;
        _maximum = options.Maximum;
        _step = options.Step;
        _value = ClampAndSnap(options.Value);
        _input = input;
        _camera = camera;

        root.SetSize(_width, _height);
        ComputeDimensions();
        _track = Ui.Shapes.CreatePicture(root, BuildTrackShape(), $"{root.Id}_track");
        _fill = Ui.Shapes.CreatePicture(root, BuildFillShape(1), $"{root.Id}_fill");
        _knob = Ui.Shapes.CreatePicture(root, BuildKnobShape(), $"{root.Id}_knob");
        ApplyStaticVisuals();

        if (_input is not null)
        {
            _mouseSub = _input.OnMouse(HandleMouse, priority: 50, allowWhenTextInputFocused: true);
        }
    }

    /// <inheritdoc/>
    public double Minimum => _minimum;

    /// <inheritdoc/>
    public double Maximum => _maximum;

    /// <inheritdoc/>
    public double Step => _step;

    /// <inheritdoc/>
    public double Value
    {
        get => _value;
        set => SetValueCore(value);
    }

    /// <inheritdoc/>
    public event Action<double>? ValueChanged;

    /// <inheritdoc/>
    public void SetValue(double value) => SetValueCore(value);

    /// <inheritdoc/>
    public void SetSize(float width, float height)
    {
        ThrowIfDisposed();
        _width = RequirePositive(width, nameof(width));
        _height = RequirePositive(height, nameof(height));
        RootNode.SetSize(_width, _height);
        ComputeDimensions();
        ApplyStaticVisuals();
    }

    protected override void DisposeCore()
    {
        _dragging = false;
        _mouseSub?.Dispose();
        _mouseSub = null;
        var shapes = (UiShapeService)Ui.Shapes;
        if (_fill is not null) shapes.ReleasePicture(_fill);
        if (_track is not null) shapes.ReleasePicture(_track);
        if (_knob is not null) shapes.ReleasePicture(_knob);
    }

    private void SetValueCore(double raw)
    {
        ThrowIfDisposed();
        double next = ClampAndSnap(raw);
        if (next == _value)
        {
            return;
        }

        _value = next;
        UpdateValueVisuals(forceFill: false);
        ValueChanged?.Invoke(next);
    }

    private double ClampAndSnap(double raw)
    {
        double clamped = double.IsNaN(raw) ? _minimum : Math.Clamp(raw, _minimum, _maximum);
        if (clamped <= _minimum || clamped >= _maximum || _step <= 0.0)
        {
            return clamped;
        }

        double steps = Math.Round((clamped - _minimum) / _step, MidpointRounding.AwayFromZero);
        double snapped = _minimum + (steps * _step);
        snapped = Math.Clamp(snapped, _minimum, _maximum);
        return Math.Round(snapped, 10);
    }

    private void ComputeDimensions()
    {
        _pixelWidth = PixelSize(_width);
        _pixelHeight = PixelSize(_height);
        int maxKnob = Math.Max(1, Math.Min(_pixelWidth, _pixelHeight));
        _knobPixels = Math.Clamp((int)MathF.Round(_options.KnobSize, MidpointRounding.AwayFromZero), 1, maxKnob);
        _trackPixels = Math.Clamp((int)MathF.Round(_options.TrackThickness, MidpointRounding.AwayFromZero), 1, _pixelHeight);
    }

    private void ApplyStaticVisuals()
    {
        Ui.Shapes.ApplyShape(_track, BuildTrackShape(), resize: true);
        PlaceRelative(_track, RootNode, 0f, (_pixelHeight - _trackPixels) * 0.5f);
        Ui.Shapes.ApplyShape(_knob, BuildKnobShape(), resize: true);
        UpdateValueVisuals(forceFill: true);
    }

    private void UpdateValueVisuals(bool forceFill)
    {
        double span = _maximum - _minimum;
        float t = span <= 0.0 ? 0f : (float)Math.Clamp((_value - _minimum) / span, 0.0, 1.0);
        float knobRadius = _knobPixels * 0.5f;
        float knobCenter = knobRadius + (t * (_pixelWidth - _knobPixels));
        float knobLeft = knobCenter - knobRadius;
        float trackY = (_pixelHeight - _trackPixels) * 0.5f;
        int fillWidth = Math.Max(1, (int)MathF.Round(knobCenter, MidpointRounding.AwayFromZero));
        _fill.Visible = true;
        if (forceFill || fillWidth != _lastFillWidth)
        {
            ((UiShapeService)Ui.Shapes).ApplyShape(_fill, BuildFillShape(fillWidth), resize: true, ephemeral: true);
            _lastFillWidth = fillWidth;
        }

        PlaceRelative(_fill, RootNode, 0f, trackY);
        PlaceRelative(_knob, RootNode, MathF.Round(knobLeft), (_pixelHeight - _knobPixels) * 0.5f);
    }

    private UiShape BuildTrackShape() => new()
    {
        Kind = UiShapeKind.RoundedRect,
        Width = _pixelWidth,
        Height = _trackPixels,
        FillRgba = _options.TrackRgba,
        BorderRgba = _options.TrackBorderRgba,
        BorderWidth = _options.TrackBorderWidth,
        CornerRadius = _trackPixels * 0.5f,
    };

    private UiShape BuildFillShape(int width) => new()
    {
        Kind = UiShapeKind.GradientLinear,
        Width = Math.Max(1, width),
        Height = _trackPixels,
        CornerRadius = _trackPixels * 0.5f,
        GradientStartRgba = _options.FillStartRgba,
        GradientEndRgba = _options.FillEndRgba,
        GradientHorizontal = true,
    };

    private UiShape BuildKnobShape() => new()
    {
        Kind = UiShapeKind.RoundedRect,
        Width = _knobPixels,
        Height = _knobPixels,
        FillRgba = _options.KnobRgba,
        BorderRgba = _options.KnobBorderRgba,
        BorderWidth = _options.KnobBorderWidth,
        CornerRadius = _knobPixels * 0.5f,
    };

    private void HandleMouse(MouseEventArgs args)
    {
        if (IsDisposed || RootNode.IsDestroyed || !RootNode.IsEffectivelyVisible())
        {
            return;
        }

        if (args.Kind == InputEventKind.Up && args.Button == MouseButton.Left)
        {
            if (!_dragging)
            {
                return;
            }

            _dragging = false;
            args.Handled = true;
            if (TryClientToVirtual(args.X, args.Y, out float uiX, out _))
            {
                UiRect bounds = RootNode.Rect;
                ApplyValueFromUiX(uiX, bounds.X);
            }

            return;
        }

        // InputService suppresses the paired Up event when a handled Left Down is followed by its release, so a
        // drag that is still marked active when the left button is no longer held has ended without delivering Up.
        if (_dragging && _input is not null && !_input.IsMouseButtonDown(MouseButton.Left))
        {
            _dragging = false;
            return;
        }

        if (args.Kind == InputEventKind.Down && args.Button == MouseButton.Left)
        {
            _dragging = false;
            if (!TryClientToVirtual(args.X, args.Y, out float uiX, out float uiY))
            {
                return;
            }

            UiRect bounds = RootNode.Rect;
            if (bounds.Width <= 0f || bounds.Height <= 0f)
            {
                return;
            }

            if (uiX < bounds.X || uiX >= bounds.X + bounds.Width || uiY < bounds.Y || uiY >= bounds.Y + bounds.Height)
            {
                return;
            }

            _dragging = true;
            args.Handled = true;
            ApplyValueFromUiX(uiX, bounds.X);
            return;
        }

        if (args.Kind == InputEventKind.Move && _dragging)
        {
            args.Handled = true;
            if (TryClientToVirtual(args.X, args.Y, out float moveUiX, out _))
            {
                UiRect bounds = RootNode.Rect;
                ApplyValueFromUiX(moveUiX, bounds.X);
            }
        }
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

    private void ApplyValueFromUiX(float uiX, float boundsX)
    {
        float knobRadius = _knobPixels * 0.5f;
        float travel = _pixelWidth - _knobPixels;
        double t = travel <= 0.0001f
            ? 0.0
            : Math.Clamp((uiX - boundsX - knobRadius) / travel, 0.0, 1.0);
        double raw = _minimum + (t * (_maximum - _minimum));
        SetValueCore(raw);
    }
}
