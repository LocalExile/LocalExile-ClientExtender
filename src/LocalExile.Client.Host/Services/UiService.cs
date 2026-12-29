using System.Globalization;
using System.Text.RegularExpressions;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

namespace LocalExile.Client.Host.Services;

// A fault-isolated initializer can return normally after the mod callback failed.
internal interface IFaultIsolatedUiControl : ICustomUiControl
{
    bool TryInitialize(IUiControl hostControl);

    void ICustomUiControl.OnInitialize(IUiControl hostControl) => TryInitialize(hostControl);

    static bool Initialize(ICustomUiControl behavior, IUiControl hostControl)
    {
        if (behavior is IFaultIsolatedUiControl isolated) return isolated.TryInitialize(hostControl);
        behavior.OnInitialize(hostControl);
        return true;
    }
}

internal sealed record CustomUiDrawableInstance(ICustomUiDrawable Drawable, UiControlNode HostNode);

/// <summary>
/// Registry for custom UI control factories usable from <c>.ui</c> layouts, wired live to
/// 3.29 <c>g_uiControlFactoryMap</c> when running on the native shim.
/// </summary>
public sealed class UiControlRegistry : IUiControlRegistry
{
    private enum NativeInstanceState { Initializing, Active, Failed }

    private sealed record LiveNativeCustomInstance(
        Registration Registration, nint Handle, UiControlNode HostNode, ICustomUiControl Behavior)
    {
        public NativeInstanceState State { get; set; } = NativeInstanceState.Initializing;
    }

    // A factory can unregister and re-register the very same delegate while it runs.
    private sealed class Registration(Func<ICustomUiControl?> factory)
        : CallbackRegistration<Func<ICustomUiControl?>>(factory)
    {
        public bool IsAttached { get; set; }
        public Dictionary<nint, object> PendingCreations { get; } = [];
    }

    private readonly Native.INativeBridge? _bridge;
    private readonly Dictionary<string, Registration> _factories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, LiveNativeCustomInstance> _liveNativeInstances = [];
    private readonly Lock _gate = new();
    private bool _shutdown;

    /// <summary>Creates a new <see cref="UiControlRegistry"/> optionally backed by <paramref name="bridge"/>.</summary>
    public UiControlRegistry(Native.INativeBridge? bridge = null)
    {
        _bridge = bridge;
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<string> RegisteredControlTypes
    {
        get { lock (_gate) { return [.. _factories.Keys]; } }
    }

    /// <summary>
    /// Number of initialized native custom UI controls currently tracked from <c>.ui</c> parser hooks.
    /// </summary>
    public int LiveNativeInstanceCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                foreach (LiveNativeCustomInstance instance in _liveNativeInstances.Values)
                {
                    if (instance.State == NativeInstanceState.Active) count++;
                }

                return count;
            }
        }
    }

    /// <inheritdoc/>
    public IDisposable Register<TControl>(string controlTypeName) where TControl : class, ICustomUiControl, new() =>
        Register(controlTypeName, static () => new TControl());

    /// <inheritdoc/>
    public IDisposable Register(string controlTypeName, Func<ICustomUiControl> factory) =>
        RegisterFactory(controlTypeName, factory);

    internal IDisposable RegisterFactory(string controlTypeName, Func<ICustomUiControl?> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controlTypeName);
        ArgumentNullException.ThrowIfNull(factory);

        string trimmedName = controlTypeName.Trim();
        var registration = new Registration(factory);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown, this);
            if (!_factories.TryAdd(trimmedName, registration))
            {
                throw new InvalidOperationException($"Custom UI control type '{trimmedName}' is already registered.");
            }
        }

        // Registration can synchronously create a control or shut the host down.
        // Publish the reservation first and release any subscription that arrives late.
        try
        {
            registration.Attach(_bridge?.RegisterNativeCustomUiControlKind(
                trimmedName,
                handle => HandleNativeCreated(trimmedName, registration, handle),
                (handle, key, value) => HandleNativePropertyChanged(registration, handle, key, value),
                handle => HandleNativeDestroyed(registration, handle)) ?? Native.NoopDisposable.Instance);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_shutdown, this);
                registration.IsAttached = true;
            }
        }
        catch
        {
            Unregister(trimmedName, registration);
            throw;
        }

        return new Native.ActionDisposable(() => Unregister(trimmedName, registration));
    }

    private void Unregister(string name, Registration registration)
    {
        IDisposable subscription;
        LiveNativeCustomInstance[] orphaned;
        lock (_gate)
        {
            if (_factories.GetValueOrDefault(name) != registration || registration.Target is null) return;
            subscription = registration.Retire();
            orphaned = [.. _liveNativeInstances.Values.Where(i => i.Registration == registration)];
            foreach (var instance in orphaned) _liveNativeInstances.Remove(instance.Handle);
        }

        // Keep the name reserved until the bridge has released its callbacks.
        // OnDestroy can then immediately register a replacement with that name.
        try { subscription.Dispose(); }
        finally
        {
            lock (_gate) { _factories.Remove(name); }
            DestroyInstances(orphaned);
        }
    }

    internal void Shutdown()
    {
        IDisposable[] subscriptions;
        LiveNativeCustomInstance[] orphaned;
        lock (_gate)
        {
            _shutdown = true;
            subscriptions = [.. _factories.Values.Select(entry => entry.Retire())];
            _factories.Clear();
            orphaned = [.. _liveNativeInstances.Values];
            _liveNativeInstances.Clear();
        }

        RegistrationCleanup.DisposeAll(subscriptions);
        DestroyInstances(orphaned);
    }

    private static void DestroyInstances(LiveNativeCustomInstance[] instances)
    {
        foreach (LiveNativeCustomInstance inst in instances)
        {
            try { inst.HostNode.DestroyCustomBehavior(); }
            catch { }
        }
    }

    /// <inheritdoc/>
    public bool IsRegistered(string controlTypeName)
    {
        if (string.IsNullOrWhiteSpace(controlTypeName))
        {
            return false;
        }

        lock (_gate)
        {
            return _factories.ContainsKey(controlTypeName.Trim());
        }
    }

    /// <inheritdoc/>
    public ICustomUiControl? CreateInstance(string controlTypeName)
    {
        if (string.IsNullOrWhiteSpace(controlTypeName))
        {
            return null;
        }

        string name = controlTypeName.Trim();
        Registration? registration;
        lock (_gate)
        {
            // Only synchronous parser callbacks participate in attachment rollback.
            // A managed window can outlive the failed registration.
            if (!_factories.TryGetValue(name, out registration) || !registration.IsAttached) return null;
        }

        var instance = registration.Target?.Invoke();
        lock (_gate)
        {
            return registration.Target is not null && _factories.GetValueOrDefault(name) == registration
                ? instance : null;
        }
    }

    internal void TickNativeInstances(float deltaSeconds)
    {
        LiveNativeCustomInstance[] snapshot;
        lock (_gate)
        {
            if (_liveNativeInstances.Count == 0)
            {
                return;
            }

            snapshot = [.. _liveNativeInstances.Values];
        }

        foreach (LiveNativeCustomInstance inst in snapshot)
        {
            // An earlier callback can remove a control or shut down the runtime.
            if (!CanDispatch(inst.HostNode)) continue;

            try { inst.Behavior.OnFrame(deltaSeconds); }
            catch { }
        }
    }

    /// <summary>Returns a snapshot of live native parser-created custom controls that implement <see cref="ICustomUiDrawable"/>.</summary>
    internal CustomUiDrawableInstance[] SnapshotNativeDrawables()
    {
        lock (_gate)
        {
            if (_liveNativeInstances.Count == 0)
            {
                return [];
            }

            List<CustomUiDrawableInstance>? drawables = null;
            foreach (LiveNativeCustomInstance inst in _liveNativeInstances.Values)
            {
                if (CanDispatchLocked(inst.HostNode) && inst.Behavior is ICustomUiDrawable drawable)
                {
                    (drawables ??= []).Add(new CustomUiDrawableInstance(drawable, inst.HostNode));
                }
            }

            return drawables is null ? [] : [.. drawables];
        }
    }

    internal bool CanDispatch(UiControlNode node)
    {
        lock (_gate)
        {
            return CanDispatchLocked(node);
        }
    }

    internal bool CanDeliverProperty(UiControlNode node)
    {
        lock (_gate)
        {
            return CanDeliverPropertyLocked(node);
        }
    }

    private bool CanDispatchLocked(UiControlNode node)
    {
        if (_shutdown || node.IsDestroyed || node.IsCustomDestroyed ||
            node.OwningWindow is { IsOpen: false })
        {
            return false;
        }

        return !node.IsNativeStockControl ||
            _liveNativeInstances.GetValueOrDefault(node.NativeControlHandle) is
                { State: NativeInstanceState.Active } inst &&
            ReferenceEquals(inst.HostNode, node);
    }

    private bool CanDeliverPropertyLocked(UiControlNode node)
    {
        if (_shutdown || node.IsDestroyed || node.IsCustomDestroyed ||
            node.OwningWindow is { IsOpen: false })
        {
            return false;
        }

        return !node.IsNativeStockControl ||
            _liveNativeInstances.GetValueOrDefault(node.NativeControlHandle) is
                { State: NativeInstanceState.Initializing or NativeInstanceState.Active } inst &&
            ReferenceEquals(inst.HostNode, node);
    }

    private void HandleNativeCreated(string controlTypeName, Registration registration, nint nativeHandle)
    {
        if (nativeHandle == nint.Zero) return;

        // Destruction can run inside the factory. A new creation can even
        // reuse the same handle before the first factory returns.
        object creation = new();
        lock (_gate)
        {
            if (registration.Target is null || _liveNativeInstances.ContainsKey(nativeHandle)) return;
            registration.PendingCreations[nativeHandle] = creation;
        }

        ICustomUiControl? behavior = null;
        string id = string.Empty;
        try
        {
            id = _bridge?.GetNativeUiId(nativeHandle) ?? string.Empty;
            lock (_gate)
            {
                if (registration.PendingCreations.GetValueOrDefault(nativeHandle) != creation) return;
            }
            behavior = registration.Target?.Invoke();
        }
        catch { }

        UiControlNode hostNode;
        LiveNativeCustomInstance instance;
        lock (_gate)
        {
            if (registration.PendingCreations.GetValueOrDefault(nativeHandle) != creation) return;
            registration.PendingCreations.Remove(nativeHandle);
            if (behavior is null || registration.Target is null || _liveNativeInstances.ContainsKey(nativeHandle))
                return;

            hostNode = new UiControlNode(id, controlTypeName, null, behavior)
            {
                NativeBridge = _bridge,
                NativeControlHandle = nativeHandle,
                IsNativeStockControl = true,
                CustomRegistry = this,
            };

            instance = new LiveNativeCustomInstance(registration, nativeHandle, hostNode, behavior);
            _liveNativeInstances[nativeHandle] = instance;
            // Direct destruction and window teardown may have no bridge notification.
            hostNode.TrackNodeNativeSubscription(new Native.ActionDisposable(() =>
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_liveNativeInstances.GetValueOrDefault(nativeHandle), instance))
                        _liveNativeInstances.Remove(nativeHandle);
                }
            }));
        }

        bool initialized;
        try { initialized = hostNode.InitializeCustomBehavior(); }
        catch { initialized = false; }

        lock (_gate)
        {
            if (!ReferenceEquals(_liveNativeInstances.GetValueOrDefault(nativeHandle), instance)) return;
            // Failed initialization leaves the instance inactive until teardown retires its node once.
            instance.State = initialized ? NativeInstanceState.Active : NativeInstanceState.Failed;
        }
    }

    private void HandleNativePropertyChanged(Registration registration, nint nativeHandle, string propertyName, string value)
    {
        LiveNativeCustomInstance? inst;
        lock (_gate)
        {
            if (!_liveNativeInstances.TryGetValue(nativeHandle, out inst) ||
                inst.Registration != registration || inst.State != NativeInstanceState.Active)
            {
                return;
            }
        }

        try
        {
            inst.HostNode.SetProperty(propertyName, value);
        }
        catch
        {
            // The first callback may have destroyed or replaced this instance before throwing.
            if (!CanDispatch(inst.HostNode)) return;
            try { inst.Behavior.OnPropertyChanged(propertyName, value); }
            catch { }
        }
    }

    private void HandleNativeDestroyed(Registration registration, nint nativeHandle)
    {
        LiveNativeCustomInstance? inst;
        lock (_gate)
        {
            registration.PendingCreations.Remove(nativeHandle);
            if (!_liveNativeInstances.TryGetValue(nativeHandle, out inst) || inst.Registration != registration)
            {
                return;
            }
            _liveNativeInstances.Remove(nativeHandle);
        }

        try { inst.HostNode.DestroyCustomBehavior(); }
        catch { }
    }
}

/// <summary>Base managed representation of a control inside a loaded <c>.ui</c> tree.</summary>
public class UiControlNode : IUiControl
{
    private enum ManagedInitialization { Pending, Started, Complete }

    private readonly List<UiControlNode> _children = [];
    private readonly List<IDisposable> _nodeNativeSubscriptions = [];
    private readonly Dictionary<string, string> _properties = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICustomUiControl? _customBehavior;
    private string _text = string.Empty;
    private bool _visible = true;
    private bool _enabled = true;
    private UiRect _rect;
    private bool _destroyed;
    private bool _nativeInvalidated;
    private bool _customDestroyed;
    private ManagedInitialization _managedInitialization;

    internal nint NativeControlHandle { get; set; }
    internal Native.INativeBridge? NativeBridge { get; set; }
    internal UiWindowNode? OwningWindow { get; set; }
    internal UiService? OwningUiService { get; set; }
    internal bool IsNativeStockControl { get; set; }
    internal bool IsDestroyed => _destroyed;
    internal bool IsNativeInvalidated => _nativeInvalidated;
    internal bool IsCustomDestroyed => _customDestroyed;
    internal UiControlRegistry? CustomRegistry { get; init; }

    /// <inheritdoc/>
    public virtual bool IsValid =>
        !_destroyed && !_nativeInvalidated && OwningWindow is not { IsOpen: false };

    internal void InvalidateNativeHandlesRecursive()
    {
        _nativeInvalidated = true;
        NativeControlHandle = nint.Zero;
        foreach (UiControlNode child in _children)
        {
            child.InvalidateNativeHandlesRecursive();
        }
    }

    private ICustomUiControl? PropertyDispatchableBehavior =>
        _customBehavior is not null && !_customDestroyed && CustomRegistry?.CanDeliverProperty(this) != false
            ? _customBehavior : null;

    /// <inheritdoc/>
    public nint NativeHandle => NativeControlHandle;

    /// <inheritdoc/>
    public ulong VtableAddress =>
        NativeControlHandle != nint.Zero && NativeBridge is not null
            ? NativeBridge.GetNativeUiVtable(NativeControlHandle)
            : 0;

    /// <inheritdoc/>
    public uint Tag =>
        NativeControlHandle != nint.Zero && NativeBridge is not null
            ? NativeBridge.GetNativeUiTag(NativeControlHandle)
            : 0;

    /// <summary>Creates a new control node.</summary>
    public UiControlNode(string id, string controlType, UiControlNode? parent, ICustomUiControl? customBehavior = null)
    {
        Id = id;
        ControlType = controlType;
        Parent = parent;
        _customBehavior = customBehavior;
    }

    protected void ThrowIfDestroyed() => ObjectDisposedException.ThrowIf(_destroyed, this);

    protected void SetStoredProperty(string name, string value)
    {
        if (value.Length == 0)
        {
            _properties.Remove(name);
        }
        else
        {
            _properties[name] = value;
        }
    }

    /// <inheritdoc/>
    public string Id { get; internal set; }

    /// <inheritdoc/>
    public string ControlType { get; }

    /// <summary>The attached custom control behavior instance, if this node was instantiated from <see cref="UiControlRegistry"/>.</summary>
    public ICustomUiControl? CustomBehavior => _customBehavior;

    /// <inheritdoc/>
    public string Path
    {
        get
        {
            var segments = new Stack<string>();
            UiControlNode? cur = this;
            int steps = 0;
            while (cur is not null && cur.Parent is not null && cur is not UiWindowNode && steps++ < 256)
            {
                if (!string.IsNullOrEmpty(cur.Id))
                {
                    segments.Push(cur.Id);
                }

                cur = cur.Parent;
            }

            return segments.Count > 0 ? string.Join('.', segments) : Id;
        }
    }

    /// <inheritdoc/>
    public bool Visible
    {
        get
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return false;
            }

            if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
                NativeBridge.TryGetNativeUiVisible(NativeControlHandle, out bool nativeVisible))
            {
                _visible = nativeVisible;
                return nativeVisible;
            }

            return _visible;
        }
        set
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return;
            }

            _visible = value;
            _properties["visible"] = value ? "true" : "false";
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                NativeBridge.SetNativeUiVisible(NativeControlHandle, value);
            }

            PropertyDispatchableBehavior?.OnPropertyChanged("visible", _properties["visible"]);
        }
    }

    /// <inheritdoc/>
    public virtual string Text
    {
        get
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return string.Empty;
            }

            if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
                (IsNativeStockControl || SupportsNativeButtonCaption(ControlType) || string.Equals(ControlType, "Label", StringComparison.OrdinalIgnoreCase)))
            {
                string? nativeText = NativeBridge.GetNativeUiText(NativeControlHandle);
                if (nativeText is not null)
                {
                    _text = nativeText;
                    _properties["text"] = nativeText;
                    return nativeText;
                }
            }

            return _text;
        }
        set
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return;
            }

            string normalized = value ?? string.Empty;
            if (string.Equals(_text, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _text = normalized;
            _properties["text"] = _text;
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                bool isCaptionButton = SupportsNativeButtonCaption(ControlType);
                if (isCaptionButton || string.Equals(ControlType, "Label", StringComparison.OrdinalIgnoreCase))
                {
                    NativeBridge.SetNativeUiText(NativeControlHandle, _text, isCaptionButton);
                }
            }

            PropertyDispatchableBehavior?.OnPropertyChanged("text", _text);
        }
    }

    internal string RawBaseText => _text;

    internal bool RawVisible => _visible;

    internal void SetBaseTextSilent(string text)
    {
        _text = text;
        _properties["text"] = text;
    }

    /// <inheritdoc/>
    public UiRect Rect
    {
        get
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return default;
            }

            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                if (NativeBridge.TryGetNativeUiRect(NativeControlHandle, out UiRect nativeRect))
                {
                    _rect = nativeRect;
                    return _rect;
                }

                return default;
            }

            return _rect;
        }
    }

    /// <inheritdoc/>
    public bool IsEnabled
    {
        get
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return false;
            }

            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                if (NativeBridge.TryGetNativeUiEnabled(NativeControlHandle, out bool nativeEnabled))
                {
                    _enabled = nativeEnabled;
                    _properties["enabled"] = nativeEnabled ? "true" : "false";
                    return nativeEnabled;
                }

                return false;
            }

            return _enabled;
        }
        set
        {
            ThrowIfDestroyed();
            if (_nativeInvalidated)
            {
                return;
            }

            _enabled = value;
            _properties["enabled"] = value ? "true" : "false";
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                NativeBridge.SetNativeUiEnabled(NativeControlHandle, value);
            }

            PropertyDispatchableBehavior?.OnPropertyChanged("enabled", _properties["enabled"]);
        }
    }

    /// <inheritdoc/>
    public void SetPosition(float x, float y)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return;
        }

        _rect = _rect with { X = x, Y = y };
        _properties["location"] = string.Create(CultureInfo.InvariantCulture, $"{x}, {y}");
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiPosition(NativeControlHandle, x, y);
        }
    }

    /// <inheritdoc/>
    public void SetSize(float width, float height)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return;
        }

        _rect = _rect with { Width = width, Height = height };
        _properties["size"] = string.Create(CultureInfo.InvariantCulture, $"{width}, {height}");
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiSize(NativeControlHandle, width, height);
        }
    }

    /// <inheritdoc/>
    public void SetWidth(float width)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return;
        }

        _rect = _rect with { Width = width };
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiWidth(NativeControlHandle, width);
        }
    }

    /// <inheritdoc/>
    public void SetHeight(float height)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return;
        }

        _rect = _rect with { Height = height };
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiHeight(NativeControlHandle, height);
        }
    }

    /// <inheritdoc/>
    public bool SetFont(string fontId, float fontSize = 0f)
    {
        ThrowIfDestroyed();
        ArgumentException.ThrowIfNullOrWhiteSpace(fontId);
        uint rounded = NormalizeFontSize(fontSize, allowZero: true);
        if (_nativeInvalidated)
        {
            return false;
        }

        string normalized = fontId.Trim();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiFont(NativeControlHandle, normalized, rounded))
        {
            return false;
        }

        _properties["font"] = normalized;
        if (rounded > 0u)
        {
            _properties["font_size"] = rounded.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            _properties.Remove("font_size");
        }

        return true;
    }

    /// <inheritdoc/>
    public bool SetFontSize(float fontSize)
    {
        ThrowIfDestroyed();
        uint rounded = NormalizeFontSize(fontSize, allowZero: false);
        if (_nativeInvalidated)
        {
            return false;
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiFont(NativeControlHandle, string.Empty, rounded))
        {
            return false;
        }

        _properties["font_size"] = rounded.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static uint NormalizeFontSize(float fontSize, bool allowZero)
    {
        if (!float.IsFinite(fontSize) || fontSize < 0f || fontSize > 512f ||
            (!allowZero && fontSize <= 0f))
        {
            throw new ArgumentOutOfRangeException(
                nameof(fontSize),
                fontSize,
                "Font size must be between 1 and 512 points (or 0 to use the font's default size).");
        }

        if (fontSize == 0f)
        {
            return 0u;
        }

        return (uint)Math.Clamp((int)MathF.Round(fontSize, MidpointRounding.AwayFromZero), 1, 512);
    }

    /// <inheritdoc/>
    public bool SetBackgroundColorRgba(uint rgba) => SetStyleColor("background_colour", 0, rgba);

    /// <inheritdoc/>
    public bool SetBorderColorRgba(uint rgba) => SetStyleColor("pixel_border_colour", 1, rgba);

    /// <inheritdoc/>
    public bool SetForegroundColorRgba(uint rgba) => SetStyleColor("foreground_colour", 2, rgba);

    /// <inheritdoc/>
    public bool SetOutlineColorRgba(uint rgba) => SetStyleColor("outline_colour", 3, rgba);

    /// <inheritdoc/>
    public bool SetGlowColorRgba(uint rgba) => SetStyleColor("glow_colour", 4, rgba);

    private bool SetStyleColor(string propertyName, int nativeSlot, uint rgba)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return false;
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            bool applied = nativeSlot switch
            {
                0 => NativeBridge.SetNativeUiBackgroundColor(NativeControlHandle, rgba),
                1 => NativeBridge.SetNativeUiBorderColor(NativeControlHandle, rgba),
                2 => NativeBridge.SetNativeUiForegroundColor(NativeControlHandle, rgba),
                3 => NativeBridge.SetNativeUiOutlineColor(NativeControlHandle, rgba),
                4 => NativeBridge.SetNativeUiGlowColor(NativeControlHandle, rgba),
                _ => false,
            };
            if (!applied)
            {
                return false;
            }

            if (nativeSlot == 2 && string.Equals(ControlType, "Label", StringComparison.OrdinalIgnoreCase))
            {
                _ = NativeBridge.SetNativeUiLabelColor(NativeControlHandle, rgba);
            }
        }

        _properties[propertyName] = FormatStyleColor(rgba);
        return true;
    }

    /// <inheritdoc/>
    public bool SetBackgroundTexture(string texturePath)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return false;
        }

        string normalized = (texturePath ?? string.Empty).Trim();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiBackgroundTexture(NativeControlHandle, normalized))
        {
            return false;
        }

        if (normalized.Length == 0)
        {
            _properties.Remove("background");
        }
        else
        {
            _properties["background"] = normalized;
        }

        return true;
    }

    /// <inheritdoc/>
    public bool SetBorderSprites(IReadOnlyList<string> texturePaths)
    {
        ThrowIfDestroyed();
        ArgumentNullException.ThrowIfNull(texturePaths);
        int count = texturePaths.Count;
        if (count is not (0 or 1 or 8))
        {
            throw new ArgumentException("Pass zero, one, or eight border sprite paths.", nameof(texturePaths));
        }

        if (_nativeInvalidated)
        {
            return false;
        }

        string[] normalized = new string[count];
        for (int i = 0; i < count; i++)
        {
            normalized[i] = (texturePaths[i] ?? string.Empty).Trim();
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiBorderSprites(NativeControlHandle, normalized))
        {
            return false;
        }

        if (count == 0 || normalized.All(static p => p.Length == 0))
        {
            _properties.Remove("border");
        }
        else
        {
            string[] expanded = count == 1
                ? Enumerable.Repeat(normalized[0], 8).ToArray()
                : normalized;
            _properties["border"] = string.Join(", ", expanded);
        }

        return true;
    }

    /// <inheritdoc/>
    public bool SetAutoSize(bool autoWidth, bool autoHeight)
    {
        ThrowIfDestroyed();
        if (_nativeInvalidated)
        {
            return false;
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiAutoSize(NativeControlHandle, autoWidth, autoHeight))
        {
            return false;
        }

        _properties["auto_size"] = string.Create(
            CultureInfo.InvariantCulture,
            $"{(autoWidth ? "true" : "false")}, {(autoHeight ? "true" : "false")}");
        return true;
    }

    private static string FormatStyleColor(uint rgba)
    {
        uint r = (rgba >> 24) & 0xFFu;
        uint g = (rgba >> 16) & 0xFFu;
        uint b = (rgba >> 8) & 0xFFu;
        uint a = rgba & 0xFFu;
        return string.Create(CultureInfo.InvariantCulture, $"argb( {a}, {r}, {g}, {b} )");
    }

    /// <inheritdoc/>
    public bool SetTextAlign(UiTextAlign align)
    {
        ThrowIfDestroyed();
        if (align < UiTextAlign.TopLeft || align > UiTextAlign.BottomRight)
        {
            throw new ArgumentOutOfRangeException(nameof(align), align, "Unknown text alignment.");
        }

        if (_nativeInvalidated)
        {
            return false;
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiTextAlign(NativeControlHandle, align))
        {
            return false;
        }

        _properties["text_align"] = align.ToString();
        return true;
    }

    /// <inheritdoc/>
    public bool SetButtonImage(UiButtonImageState state, string texturePath)
    {
        ThrowIfDestroyed();
        ArgumentNullException.ThrowIfNull(texturePath);
        if (_nativeInvalidated)
        {
            return false;
        }

        string normalized = texturePath.Trim();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            !NativeBridge.SetNativeUiButtonImage(NativeControlHandle, state, normalized))
        {
            return false;
        }

        string propertyName = state switch
        {
            UiButtonImageState.Normal => "normal_image",
            UiButtonImageState.Hover => "hover_image",
            UiButtonImageState.Pressed => "pressed_image",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown button image state."),
        };
        if (normalized.Length == 0)
        {
            _properties.Remove(propertyName);
        }
        else
        {
            _properties[propertyName] = normalized;
        }

        return true;
    }

    /// <inheritdoc/>
    public UiSize MeasureText(string text)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null &&
            NativeBridge.TryMeasureNativeUiText(NativeControlHandle, text ?? string.Empty, out float width, out float height))
        {
            return new UiSize(width, height);
        }

        return default;
    }

    /// <inheritdoc/>
    public void SetAnchor(byte xAnchor, float xOffset, byte yAnchor, float yOffset)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiAnchor(NativeControlHandle, xAnchor, xOffset, yAnchor, yOffset);
        }
    }

    /// <inheritdoc/>
    public void SetAutoWidth(bool enabled)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiAutoWidth(NativeControlHandle, enabled);
        }
    }

    /// <inheritdoc/>
    public void UpdateLayout()
    {
        ThrowIfDestroyed();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.UpdateNativeUiLayout(NativeControlHandle);
        }
    }

    /// <summary>Typed parent node.</summary>
    public UiControlNode? Parent { get; internal set; }

    IUiControl? IUiControl.Parent
    {
        get
        {
            if (Parent is not null)
            {
                return Parent;
            }

            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                nint nativeParent = NativeBridge.GetNativeUiParent(NativeControlHandle);
                if (nativeParent != nint.Zero)
                {
                    return WrapChildHandle(nativeParent);
                }
            }

            return null;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<IUiControl> Children
    {
        get
        {
            ThrowIfDestroyed();
            return IsNativeStockControl ? GetChildren() : _children;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<IUiControl> GetChildren()
    {
        ThrowIfDestroyed();
        if (NativeControlHandle == nint.Zero || NativeBridge is null)
        {
            return _children;
        }

        IReadOnlyList<nint> nativeHandles = NativeBridge.GetNativeUiChildren(NativeControlHandle);
        if (nativeHandles.Count == 0)
        {
            return _children;
        }

        var merged = new List<IUiControl>(_children.Count + nativeHandles.Count);
        var seenHandles = new HashSet<nint>();
        foreach (UiControlNode managedChild in _children)
        {
            merged.Add(managedChild);
            if (managedChild.NativeControlHandle != nint.Zero)
            {
                seenHandles.Add(managedChild.NativeControlHandle);
            }
        }

        foreach (nint handle in nativeHandles)
        {
            if (handle != nint.Zero && seenHandles.Add(handle))
            {
                IUiControl? wrapped = WrapChildHandle(handle);
                if (wrapped is not null)
                {
                    merged.Add(wrapped);
                }
            }
        }

        return merged;
    }

    private IUiControl? WrapChildHandle(nint handle)
    {
        if (handle == nint.Zero)
        {
            return null;
        }

        if (OwningUiService is not null)
        {
            return OwningUiService.WrapControl(handle);
        }

        string id = NativeBridge?.GetNativeUiId(handle) ?? string.Empty;
        return new UiControlNode(id, "Control", null)
        {
            NativeBridge = NativeBridge,
            NativeControlHandle = handle,
            IsNativeStockControl = true,
        };
    }

    internal List<UiControlNode> MutableChildren => _children;

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, string> Properties => _properties;

    /// <inheritdoc/>
    public string? GetProperty(string name)
    {
        ThrowIfDestroyed();
        return _properties.TryGetValue(name, out string? value) ? value : null;
    }

    /// <inheritdoc/>
    public void SetProperty(string name, string value)
    {
        ThrowIfDestroyed();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_nativeInvalidated)
        {
            return;
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            if (string.Equals(name, "text", StringComparison.OrdinalIgnoreCase))
            {
                Text = value;
                return;
            }

            if (string.Equals(name, "visible", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out bool visibleVal))
            {
                Visible = visibleVal;
                return;
            }

            if (string.Equals(name, "enabled", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out bool enabledVal))
            {
                IsEnabled = enabledVal;
                return;
            }
        }

        _properties[name] = value;
        if (string.Equals(name, "text", StringComparison.OrdinalIgnoreCase))
        {
            _text = value;
        }
        else if (string.Equals(name, "visible", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out bool v))
        {
            _visible = v;
        }
        else if (string.Equals(name, "enabled", StringComparison.OrdinalIgnoreCase) && bool.TryParse(value, out bool en))
        {
            _enabled = en;
        }
        else if (string.Equals(name, "location", StringComparison.OrdinalIgnoreCase) && TryParseFloatPair(value, out float lx, out float ly))
        {
            _rect = _rect with { X = lx, Y = ly };
        }
        else if (string.Equals(name, "size", StringComparison.OrdinalIgnoreCase) && TryParseFloatPair(value, out float sw, out float sh))
        {
            _rect = _rect with { Width = sw, Height = sh };
        }

        PropertyDispatchableBehavior?.OnPropertyChanged(name, value);
    }

    private static bool TryParseFloatPair(string raw, out float a, out float b)
    {
        a = 0f;
        b = 0f;
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 2
            && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out a)
            && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out b);
    }

    internal static string GetShortControlTypeName(string controlType)
    {
        int ns = controlType.LastIndexOf("::", StringComparison.Ordinal);
        return ns >= 0 ? controlType[(ns + 2)..] : controlType;
    }

    internal static bool SupportsNativeButtonCaption(string controlType)
    {
        string shortName = GetShortControlTypeName(controlType);
        return string.Equals(shortName, "Button", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(shortName, "GreenButton", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsClickableButtonControl(string controlType)
    {
        string shortName = GetShortControlTypeName(controlType);
        return SupportsNativeButtonCaption(shortName) ||
            string.Equals(shortName, "BasicButton", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(shortName, "ImageButton", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(shortName, "IconLabelButton", StringComparison.OrdinalIgnoreCase);
    }

    internal bool IsEffectivelyVisible()
    {
        UiControlNode? cur = this;
        int steps = 0;
        while (cur is not null && steps++ < 256)
        {
            if (cur._destroyed || cur._nativeInvalidated)
            {
                return false;
            }

            bool visible = cur._visible;
            if (cur.NativeControlHandle != nint.Zero && cur.NativeBridge is not null &&
                cur.NativeBridge.TryGetNativeUiVisible(cur.NativeControlHandle, out bool nativeVisible))
            {
                visible = nativeVisible;
            }

            if (!visible)
            {
                return false;
            }

            if (cur is UiWindowNode win && !win.IsOpen)
            {
                return false;
            }

            cur = cur.Parent;
        }

        return true;
    }

    internal void AddChild(UiControlNode child)
    {
        ThrowIfDestroyed();
        child.Parent = this;
        AssignOwningWindowRecursive(child, this as UiWindowNode ?? OwningWindow);

        _children.Add(child);
    }

    private static void AssignOwningWindowRecursive(UiControlNode node, UiWindowNode? owner)
    {
        if (node is UiWindowNode || node.OwningWindow == owner)
        {
            return;
        }

        node.OwningWindow = owner;
        foreach (UiControlNode child in node._children)
        {
            AssignOwningWindowRecursive(child, owner);
        }
    }

    /// <inheritdoc/>
    public void AddChild(IUiControl child) => AddChild(child, -1);

    /// <inheritdoc/>
    public void AddChild(IUiControl child, int index)
    {
        ArgumentNullException.ThrowIfNull(child);
        ThrowIfDestroyed();
        if (child is not UiControlNode node)
        {
            throw new ArgumentException("Child control must be created by UiService.", nameof(child));
        }

        node.ThrowIfDestroyed();
        node.Parent?.RemoveChild(node);
        node.Parent = this;
        AssignOwningWindowRecursive(node, this as UiWindowNode ?? OwningWindow);

        if (index >= 0 && index < _children.Count)
        {
            _children.Insert(index, node);
        }
        else
        {
            _children.Add(node);
        }

        if (NativeControlHandle != nint.Zero && node.NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.AddNativeUiChild(NativeControlHandle, node.NativeControlHandle, index);
        }
    }

    /// <inheritdoc/>
    public bool RemoveChild(IUiControl child)
    {
        ArgumentNullException.ThrowIfNull(child);
        ThrowIfDestroyed();
        if (child is not UiControlNode node || !_children.Remove(node))
        {
            return false;
        }

        string removedPath = node.Path;
        UiWindowNode? owner = this as UiWindowNode ?? OwningWindow;
        node.Parent = null;
        AssignOwningWindowRecursive(node, null);
        if (NativeControlHandle != nint.Zero && node.NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.RemoveNativeUiChild(NativeControlHandle, node.NativeControlHandle);
        }

        owner?.NotifyControlSubtreeRemoved(removedPath);
        return true;
    }

    internal void TrackNodeNativeSubscription(IDisposable subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        _nodeNativeSubscriptions.Add(subscription);
    }

    private void ReleaseNodeNativeSubscriptions()
    {
        if (_nodeNativeSubscriptions.Count == 0)
        {
            return;
        }

        IDisposable[] snapshot = [.. _nodeNativeSubscriptions];
        _nodeNativeSubscriptions.Clear();
        foreach (IDisposable sub in snapshot)
        {
            try { sub.Dispose(); }
            catch { }
        }
    }

    /// <summary>Optional hook for subclasses to release native subscriptions before destruction.</summary>
    protected virtual void OnBeforeDestroy() { }

    /// <inheritdoc/>
    public void Destroy()
    {
        if (_destroyed)
        {
            return;
        }

        UiWindowNode? owner = (this as UiWindowNode) ?? OwningWindow;
        owner?.BeforeTeardown?.Invoke();
        OnBeforeDestroy();
        ReleaseNodeNativeSubscriptions();
        string? subtreePath = Parent is not null ? Path : null;

        if (Parent is not null)
        {
            if (!Parent.IsDestroyed)
            {
                Parent.RemoveChild(this);
            }
            else
            {
                Parent = null;
            }
        }

        try
        {
            if (this is UiWindowNode win)
            {
                win.MarkClosedOnDestroy();
            }
        }
        finally
        {
            try
            {
                DestroyCustomRecursive();
            }
            finally
            {
                foreach (UiControlNode child in _children.ToArray())
                {
                    child.Destroy();
                }

                _children.Clear();

                if (NativeControlHandle != nint.Zero && NativeBridge is not null)
                {
                    NativeBridge.DestroyNativeUiControl(NativeControlHandle);
                    NativeControlHandle = nint.Zero;
                }

                _destroyed = true;
                if (owner is not null && !string.IsNullOrEmpty(subtreePath) && owner != this)
                {
                    owner.NotifyControlSubtreeRemoved(subtreePath);
                }
            }
        }
    }

    internal void DestroyNativeHandlesRecursive()
    {
        foreach (UiControlNode child in _children.ToArray())
        {
            child.DestroyNativeHandlesRecursive();
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.DestroyNativeUiControl(NativeControlHandle);
            NativeControlHandle = nint.Zero;
        }
    }

    internal bool InitializeCustomBehavior()
    {
        if (_destroyed || _customDestroyed || _customBehavior is not { } behavior) return false;
        return IFaultIsolatedUiControl.Initialize(behavior, this);
    }

    internal void CollectManagedBehaviors(
        ref OrderedDictionary<UiControlNode, ICustomUiControl>? controls, bool drawablesOnly = false, int depth = 0)
    {
        if (_destroyed || (drawablesOnly && depth > 256)) return;

        // The registry dispatches parser-created controls independently, even when mounted.
        if (!IsNativeStockControl && !_customDestroyed && _customBehavior is not null &&
            (!drawablesOnly || (_customBehavior is ICustomUiDrawable &&
                _managedInitialization == ManagedInitialization.Complete)))
        {
            (controls ??= new(ReferenceEqualityComparer.Instance)).TryAdd(this, _customBehavior);
        }

        foreach (UiControlNode child in _children)
        {
            child.CollectManagedBehaviors(ref controls, drawablesOnly, depth + 1);
        }
    }

    internal void InitializeCustomRecursive(UiControlRegistry registry)
    {
        OrderedDictionary<UiControlNode, ICustomUiControl>? controls = null;
        CollectManagedBehaviors(ref controls);
        if (controls is null) return;

        foreach (UiControlNode node in controls.Keys)
        {
            try { node.EnsureManagedInitialized(registry); }
            catch { /* Leave the failed control inactive and initialize its siblings. */ }
        }
    }

    private bool IsManagedAttached(UiControlRegistry registry) =>
        OwningWindow is { IsAttached: true } && registry.CanDispatch(this) &&
        (CustomRegistry is null || CustomRegistry == registry || CustomRegistry.CanDispatch(this));

    internal bool CanDispatchManaged(UiControlRegistry registry) =>
        _managedInitialization == ManagedInitialization.Complete && IsManagedAttached(registry);

    internal void EnsureManagedInitialized(UiControlRegistry registry)
    {
        if (_managedInitialization == ManagedInitialization.Pending &&
            _customBehavior is { } behavior && IsManagedAttached(registry))
        {
            // A nested frame or a failed initializer must not tick a partially initialized control.
            _managedInitialization = ManagedInitialization.Started;
            if (IFaultIsolatedUiControl.Initialize(behavior, this))
                _managedInitialization = ManagedInitialization.Complete;
        }
    }

    internal void DestroyCustomRecursive()
    {
        foreach (UiControlNode child in _children.ToArray())
        {
            child.DestroyCustomRecursive();
        }

        DestroyCustomBehavior();
    }

    internal void DestroyCustomBehavior()
    {
        if (_customDestroyed) return;
        _customDestroyed = true;
        if (_customBehavior is not null)
        {
            ReleaseNodeNativeSubscriptions();
            _customBehavior.OnDestroy();
        }
    }

    /// <inheritdoc/>
    public IUiControl? Find(string idPath)
    {
        ThrowIfDestroyed();
        if (string.IsNullOrWhiteSpace(idPath))
        {
            return null;
        }

        string[] segments = idPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        UiControlNode? managedMatch = null;
        if (segments.Length == 1)
        {
            managedMatch = FindBySingleId(this, segments[0]);
        }
        else
        {
            // First try strict dotted traversal from this node (or matching root).
            UiControlNode? current = this;
            int startIndex = 0;
            if (string.Equals(current.Id, segments[0], StringComparison.OrdinalIgnoreCase))
            {
                startIndex = 1;
            }

            bool foundAll = true;
            for (int i = startIndex; i < segments.Length; i++)
            {
                UiControlNode? next = FindBySingleId(current, segments[i]);
                if (next is null)
                {
                    foundAll = false;
                    break;
                }

                current = next;
            }

            if (foundAll)
            {
                managedMatch = current;
            }
        }

        if (managedMatch is not null)
        {
            return managedMatch;
        }

        // Fall back to live native stock UI tree query via FindNativeUiChild for native stock controls.
        if (IsNativeStockControl && NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            nint nativeMatch = NativeBridge.FindNativeUiChild(NativeControlHandle, idPath.Trim());
            if (nativeMatch != nint.Zero)
            {
                return WrapChildHandle(nativeMatch);
            }
        }

        return null;
    }

    private static UiControlNode? FindBySingleId(UiControlNode root, string targetId)
    {
        foreach (UiControlNode child in root._children)
        {
            if (string.Equals(child.Id, targetId, StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }
        }

        foreach (UiControlNode child in root._children)
        {
            UiControlNode? nested = FindBySingleId(child, targetId);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public T? Find<T>(string idPath) where T : class, IUiControl => Find(idPath) as T;

    /// <inheritdoc/>
    public T Require<T>(string idPath) where T : class, IUiControl =>
        Find<T>(idPath) ?? throw new KeyNotFoundException($"UI control '{idPath}' of type {typeof(T).Name} was not found under '{Id}'.");
}

/// <summary>Managed <see cref="IButton"/> implementation.</summary>
public sealed class UiButtonNode(string id, UiControlNode? parent, string controlType = "Button")
    : UiControlNode(id, controlType, parent), IButton, IClickableControl
{
    /// <inheritdoc/>
    public bool Enabled
    {
        get => IsEnabled;
        set => IsEnabled = value;
    }

    /// <inheritdoc/>
    public event Action? Clicked;

    /// <inheritdoc/>
    public void Click()
    {
        ThrowIfDestroyed();
        if (IsEnabled && IsEffectivelyVisible())
        {
            Clicked?.Invoke();
        }
    }
}

/// <summary>Managed <see cref="IClickableControl"/> implementation for dynamically created button-like stock controls
/// (<c>BasicButton</c>, <c>GreenButton</c>, <c>ImageButton</c>, <c>IconLabelButton</c>).</summary>
public sealed class UiClickableControlNode(string id, UiControlNode? parent, string controlType)
    : UiControlNode(id, controlType, parent), IButton, IImageButton
{
    /// <inheritdoc/>
    public bool Enabled
    {
        get => IsEnabled;
        set => IsEnabled = value;
    }

    /// <inheritdoc/>
    public event Action? Clicked;

    /// <inheritdoc/>
    public void Click()
    {
        ThrowIfDestroyed();
        if (IsEnabled && IsEffectivelyVisible())
        {
            Clicked?.Invoke();
        }
    }
}

/// <summary>Managed <see cref="ILabel"/> implementation.</summary>
public sealed class UiLabelNode(string id, UiControlNode? parent) : UiControlNode(id, "Label", parent), ILabel
{
    /// <inheritdoc/>
    public string? ForegroundColor
    {
        get => GetProperty("foreground_colour");
        set
        {
            if (value is not null)
            {
                SetProperty("foreground_colour", value);
                if (TryParseColorRgba(value, out uint rgba))
                {
                    SetForegroundColorRgba(rgba);
                }
            }
        }
    }

    /// <inheritdoc/>
    public new void SetForegroundColorRgba(uint rgba)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            _ = NativeBridge.SetNativeUiLabelColor(NativeControlHandle, rgba);
            _ = NativeBridge.SetNativeUiForegroundColor(NativeControlHandle, rgba);
        }
    }

    internal static bool TryParseColorRgba(string raw, out uint rgba)
    {
        rgba = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string s = raw.Trim();
        if (s.StartsWith("Colours.", StringComparison.OrdinalIgnoreCase))
        {
            string named = s[8..].Trim();
            rgba = named.ToLowerInvariant() switch
            {
                "white" => 0xFFFFFFFFu,
                "black" => 0x000000FFu,
                "red" => 0xFF4040FFu,
                "green" => 0x60FF60FFu,
                "blue" => 0x6090FFFFu,
                "yellow" => 0xFFFF60FFu,
                "gold" => 0xDFCF99FFu,
                "orange" => 0xFFA030FFu,
                "cyan" => 0x50FFFFFFu,
                "purple" => 0xC060FFFFu,
                "grey" or "gray" => 0x999999FFu,
                _ => 0u,
            };
            return rgba != 0u;
        }

        if (s.StartsWith('#'))
        {
            string hex = s[1..];
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            {
                rgba = (rgb << 8) | 0xFFu;
                return true;
            }

            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint full))
            {
                rgba = full;
                return true;
            }

            return false;
        }

        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgba);
        }

        if ((s.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) || s.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase)) && s.EndsWith(')'))
        {
            int open = s.IndexOf('(');
            string[] parts = s[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries);
            if ((parts.Length == 3 || parts.Length == 4) &&
                byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r) &&
                byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte g) &&
                byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b))
            {
                byte a = 255;
                if (parts.Length == 4)
                {
                    if (byte.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte ab))
                    {
                        a = ab;
                    }
                    else if (float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float af))
                    {
                        a = (byte)Math.Clamp((int)MathF.Round(af * 255f), 0, 255);
                    }
                }

                rgba = ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
                return true;
            }
        }

        return false;
    }
}

/// <summary>Managed <see cref="ITextBox"/> implementation.</summary>
public sealed class UiTextBoxNode(string id, UiControlNode? parent) : UiControlNode(id, "TextBox", parent), ITextBox
{
    private bool _suppressNativeTextChanged;
    private string _placeholder = string.Empty;

    /// <inheritdoc/>
    public int MaxLength { get; set; }

    /// <inheritdoc/>
    public string Placeholder
    {
        get => _placeholder;
        set
        {
            ThrowIfDestroyed();
            if (IsNativeInvalidated)
            {
                return;
            }

            string normalized = value ?? string.Empty;
            if (string.Equals(_placeholder, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _placeholder = normalized;
            SetStoredProperty("empty_text", normalized);
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                NativeBridge.SetNativeUiTextBoxEmptyText(NativeControlHandle, normalized);
            }
        }
    }

    /// <inheritdoc/>
    public event Action<string>? TextChanged;

    /// <inheritdoc/>
    public event Action<string>? Submitted;

    /// <inheritdoc/>
    public override string Text
    {
        get
        {
            ThrowIfDestroyed();
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                string? nativeText = NativeBridge.GetNativeUiTextBoxText(NativeControlHandle);
                if (nativeText is not null)
                {
                    string clamped = ClampText(nativeText);
                    SetBaseTextSilent(clamped);
                    return clamped;
                }
            }

            return base.Text;
        }
        set
        {
            ThrowIfDestroyed();
            if (IsNativeInvalidated)
            {
                return;
            }

            string next = ClampText(value ?? string.Empty);
            string current = RawBaseText;
            if (string.Equals(current, next, StringComparison.Ordinal))
            {
                return;
            }

            SetBaseTextSilent(next);
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                _suppressNativeTextChanged = true;
                try
                {
                    NativeBridge.SetNativeUiTextBoxText(NativeControlHandle, next);
                }
                finally
                {
                    _suppressNativeTextChanged = false;
                }
            }

            TextChanged?.Invoke(next);
        }
    }

    /// <inheritdoc/>
    public void Submit()
    {
        ThrowIfDestroyed();
        if (IsNativeInvalidated)
        {
            return;
        }

        Submitted?.Invoke(Text);
    }

    internal void OnNativeTextChanged()
    {
        if (_suppressNativeTextChanged || IsDestroyed)
        {
            return;
        }

        string? nativeText = NativeControlHandle != nint.Zero && NativeBridge is not null
            ? NativeBridge.GetNativeUiTextBoxText(NativeControlHandle)
            : null;
        if (nativeText is null)
        {
            return;
        }

        string next = ClampText(nativeText);
        if (next.Length < nativeText.Length && NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            _suppressNativeTextChanged = true;
            try
            {
                NativeBridge.SetNativeUiTextBoxText(NativeControlHandle, next);
            }
            finally
            {
                _suppressNativeTextChanged = false;
            }
        }

        if (!string.Equals(RawBaseText, next, StringComparison.Ordinal))
        {
            SetBaseTextSilent(next);
            TextChanged?.Invoke(next);
        }
    }

    internal void OnNativeSubmitted()
    {
        if (IsDestroyed)
        {
            return;
        }

        Submitted?.Invoke(Text);
    }

    private string ClampText(string text)
    {
        if (MaxLength > 0 && text.Length > MaxLength)
        {
            int len = MaxLength;
            if (len > 0 && char.IsHighSurrogate(text[len - 1]))
            {
                len--;
            }

            return text[..len];
        }

        return text;
    }
}

/// <summary>Managed <see cref="ICheckBox"/> implementation.</summary>
public sealed class UiCheckBoxNode(string id, UiControlNode? parent) : UiControlNode(id, "CheckBox", parent), ICheckBox
{
    private bool _isChecked;
    private bool _suppressNativeCheckedChanged;

    /// <inheritdoc/>
    public bool IsChecked
    {
        get
        {
            ThrowIfDestroyed();
            if (IsNativeInvalidated)
            {
                return false;
            }

            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                bool? nativeChecked = NativeBridge.GetNativeUiCheckBoxChecked(NativeControlHandle);
                if (nativeChecked.HasValue)
                {
                    _isChecked = nativeChecked.Value;
                }
            }

            return _isChecked;
        }
        set
        {
            ThrowIfDestroyed();
            if (IsNativeInvalidated)
            {
                return;
            }

            if (_isChecked != value)
            {
                _isChecked = value;
                SetProperty("checked", value ? "true" : "false");
                if (NativeControlHandle != nint.Zero && NativeBridge is not null)
                {
                    _suppressNativeCheckedChanged = true;
                    try
                    {
                        NativeBridge.SetNativeUiCheckBoxChecked(NativeControlHandle, value);
                    }
                    finally
                    {
                        _suppressNativeCheckedChanged = false;
                    }
                }

                CheckedChanged?.Invoke(value);
            }
        }
    }

    /// <inheritdoc/>
    public event Action<bool>? CheckedChanged;

    internal void OnNativeCheckedChanged()
    {
        if (_suppressNativeCheckedChanged || IsDestroyed)
        {
            return;
        }

        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            bool? nativeChecked = NativeBridge.GetNativeUiCheckBoxChecked(NativeControlHandle);
            if (nativeChecked.HasValue && nativeChecked.Value != _isChecked)
            {
                _isChecked = nativeChecked.Value;
                SetProperty("checked", _isChecked ? "true" : "false");
                CheckedChanged?.Invoke(_isChecked);
            }
        }
    }
}

/// <summary>Managed <see cref="IUiWindow"/> implementation.</summary>
public sealed class UiWindowNode : UiControlNode, IUiWindow
{
    private readonly Action<UiWindowNode> _reloadAction;
    private readonly Action<UiWindowNode> _closeAction;
    private readonly Action<UiWindowNode, string>? _subtreeRemovedAction;
    private readonly List<IDisposable> _nativeSubscriptions = [];

    internal UiWindowNode(
        string windowId,
        string sourcePath,
        Action<UiWindowNode> reloadAction,
        Action<UiWindowNode> closeAction,
        Action<UiWindowNode, string>? subtreeRemovedAction = null,
        bool isEmbeddedChildWindow = false)
        : base(windowId, "Frame", null)
    {
        SourcePath = sourcePath;
        _reloadAction = reloadAction;
        _closeAction = closeAction;
        _subtreeRemovedAction = subtreeRemovedAction;
        IsEmbeddedChildWindow = isEmbeddedChildWindow;
    }

    internal bool IsEmbeddedChildWindow { get; }

    // Removing an embedded window or its host frame leaves the window open and
    // its children's owner unchanged. Follow the current chain before each callback.
    internal bool IsAttached
    {
        get
        {
            UiControlNode? node = this;
            for (int depth = 0; node is not null && depth < 256; depth++, node = node.Parent)
            {
                if (node.IsDestroyed) return false;
                if (node is UiWindowNode window)
                {
                    if (!window.IsOpen) return false;
                    if (!window.IsEmbeddedChildWindow) return true;
                }
                if (node.Parent is null) return node.IsNativeStockControl;
            }
            return false;
        }
    }

    /// <summary>
    /// Runs before <see cref="UiControlNode.Destroy"/> touches native controls on this window or any of its children,
    /// which is also how Close, dynamic child Destroy, LIFO mod unload, and a replace by id end for windows under the HUD
    /// (set for those, so a freed InGameUI is noticed before its controls are used).
    /// </summary>
    internal Action? BeforeTeardown { get; set; }

    internal void TrackNativeSubscription(IDisposable subscription)
    {
        _nativeSubscriptions.Add(subscription);
    }

    internal void ReleaseNativeSubscriptions()
    {
        IDisposable[] snapshot = [.. _nativeSubscriptions];
        _nativeSubscriptions.Clear();
        foreach (IDisposable sub in snapshot)
        {
            sub.Dispose();
        }
    }

    internal void NotifyControlSubtreeRemoved(string controlPath) =>
        _subtreeRemovedAction?.Invoke(this, controlPath);

    internal void RaiseClosed() => Closed?.Invoke();

    internal void MarkClosedOnDestroy()
    {
        bool wasOpen = IsOpen;
        IsOpen = false;
        ReleaseNativeSubscriptions();
        if (wasOpen)
        {
            _closeAction(this);
            Closed?.Invoke();
        }
    }

    /// <inheritdoc/>
    public string SourcePath { get; }

    /// <inheritdoc/>
    public bool IsOpen { get; internal set; } = true;

    /// <inheritdoc/>
    public override bool IsValid => base.IsValid && IsOpen;

    /// <inheritdoc/>
    public event Action? Closed;

    /// <inheritdoc/>
    public void Reload()
    {
        ThrowIfDestroyed();
        if (!IsOpen)
        {
            throw new InvalidOperationException($"Cannot reload closed UI window '{Id}'.");
        }

        _reloadAction(this);
    }

    /// <inheritdoc/>
    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        if (IsEmbeddedChildWindow)
        {
            Destroy();
            return;
        }

        IsOpen = false;
        ReleaseNativeSubscriptions();
        DestroyCustomRecursive();
        _closeAction(this);
        Closed?.Invoke();
    }

    /// <inheritdoc/>
    public void Dispose() => Close();
}

/// <summary>
/// Loads, parses, tracks, reloads, and closes <c>.ui</c> windows backed by <see cref="IFileOverlayService"/>
/// and <see cref="UiControlRegistry"/>.
/// </summary>
public sealed class UiService : IUiService
{
    private static readonly Regex ConstRegex = new(@"^const\s+(\$[A-Za-z0-9_]+)\s*=\s*(.+?)\s*;?\s*$", RegexOptions.Compiled);
    private static readonly Regex BeginRegex = new(@"^begin\s+([A-Za-z0-9_]+)(?:\s+based\s+on\s+([A-Za-z0-9_]+))?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PropRegex = new(@"^([A-Za-z0-9_]+)\s*=\s*(.+?)\s*;?\s*$", RegexOptions.Compiled);

    private const string CompactSocketsHostOwnerKey = "__host__";

    private readonly IFileOverlayService _files;
    private readonly UiControlRegistry _controlRegistry;
    private readonly Native.INativeBridge? _bridge;
    private readonly UiShapeService _shapes;
    private readonly Dictionary<string, UiWindowNode> _windows = new(StringComparer.OrdinalIgnoreCase);
    // Windows created with CreateWindowInto under the InGameUI, with that InGameUI: the game frees them with it.
    private readonly Dictionary<UiWindowNode, nint> _inGameUiWindows = [];
    // Unnamed embedded windows need their own roots for frame callbacks, drawing and the ctl /ui route.
    // Strong on purpose: often nothing else roots a mounted panel (wrappers are not cached). Freed on Close/Destroy/unload.
    private readonly List<UiWindowNode> _unnamedEmbeddedWindows = [];
    private readonly HashSet<string> _compactSocketsOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private TooltipService? _tooltips;
    private InputService? _input;
    private CameraService? _camera;
    private IDatTableService? _datTables;
    private UiPointerRouter? _pointerRouter;
    private long _nextDynamicControlId;
    private long _freshPanelSeq;

    internal event Action<string>? WindowTreeInvalidated;
    internal event Action<string, string>? ControlSubtreeRemoved;

    /// <summary>Creates a new <see cref="UiService"/>.</summary>
    public UiService(IFileOverlayService files, UiControlRegistry controlRegistry, Native.INativeBridge? bridge = null)
    {
        _files = files;
        _controlRegistry = controlRegistry;
        _bridge = bridge;
        _shapes = new UiShapeService(this, files);
    }

    /// <inheritdoc/>
    public IUiShapeService Shapes => _shapes;

    internal void AttachPhase4Services(TooltipService? tooltips, InputService? input, CameraService? camera = null, IDatTableService? datTables = null)
    {
        _tooltips = tooltips;
        _input = input;
        _camera = camera;
        if (datTables is not null)
        {
            _datTables = datTables;
        }

        _pointerRouter?.Dispose();
        _pointerRouter = input is not null ? new UiPointerRouter(input, camera, _bridge) : null;
    }

    internal void ShutdownRuntime()
    {
        _pointerRouter?.Dispose();
        _pointerRouter = null;
        _shapes.ClearCache();
    }

    internal UiPointerRouter? PointerRouter => _pointerRouter;

    internal TooltipService? TooltipProvider => _tooltips;

    internal IDatTableService? DatTables => _datTables;

    /// <inheritdoc/>
    public IReadOnlyCollection<IUiWindow> OpenWindows
    {
        get { lock (_gate) { return [.. _windows.Values]; } }
    }

    /// <summary>
    /// Open windows mounted with <see cref="CreateWindowInto"/> without a window id whose parent chain reaches a game
    /// (stock) control without passing another window: nested ones show up in their outer window's tree, and detached
    /// ones are not on screen (they stay tracked in case they are attached again). Not part of
    /// <see cref="OpenWindows"/>; host diagnostics only. Game thread only: parent links and open state change outside
    /// <c>_gate</c>. Drops closed and destroyed windows from the tracked list. Only the managed chain is checked: a stock
    /// control the game unlinks from its tree without destroying it still counts as attached.
    /// </summary>
    internal IReadOnlyList<IUiWindow> GetUnnamedEmbeddedRootWindows()
    {
        SyncInGameUi?.Invoke();
        lock (_gate)
        {
            _unnamedEmbeddedWindows.RemoveAll(static w => w.IsDestroyed || !w.IsOpen);
            return [.. _unnamedEmbeddedWindows.Where(static w => IsAttachedRoot(w))];
        }
    }

    private static bool IsAttachedRoot(UiWindowNode window)
    {
        UiControlNode top = window;
        int steps = 0;
        for (UiControlNode? cur = window.Parent; cur is not null && steps < 256; cur = cur.Parent, steps++)
        {
            if (cur is UiWindowNode)
            {
                return false;
            }

            top = cur;
        }

        return top.IsNativeStockControl;
    }

    /// <inheritdoc/>
    public IUiControl? GetRootControl()
    {
        if (_bridge is null)
        {
            return null;
        }

        nint root = _bridge.GetNativeUiRoot();
        if (root == nint.Zero)
        {
            return null;
        }

        string id = _bridge.GetNativeUiId(root) ?? "__root__";
        if (string.IsNullOrEmpty(id))
        {
            id = "__root__";
        }

        return new UiControlNode(id, "Frame", null)
        {
            NativeBridge = _bridge,
            NativeControlHandle = root,
            OwningUiService = this,
            IsNativeStockControl = true,
        };
    }

    /// <inheritdoc/>
    public IUiControl? WrapControl(nint nativeHandle)
    {
        if (nativeHandle == nint.Zero || _bridge is null)
        {
            return null;
        }

        string id = _bridge.GetNativeUiId(nativeHandle) ?? string.Empty;
        UiControlKind kind = _bridge.ClassifyNativeUiControl(nativeHandle);
        UiControlNode node = kind switch
        {
            UiControlKind.Label => new UiLabelNode(id, null),
            UiControlKind.Button => new UiButtonNode(id, null),
            UiControlKind.TextBox => new UiTextBoxNode(id, null),
            UiControlKind.CheckBox => new UiCheckBoxNode(id, null),
            UiControlKind.Picture => new UiPictureNode(id, null),
            UiControlKind.ScrollableFrame => new UiScrollableFrameNode(id, null),
            UiControlKind.TabContainer => new UiTabContainerNode(id, null),
            UiControlKind.ComboBox => new UiComboBoxNode(id, null),
            UiControlKind.ListBox => new UiListBoxNode(id, null),
            UiControlKind.Frame => new UiControlNode(id, "Frame", null),
            UiControlKind.StackLayout => new UiControlNode(id, "StackLayout", null),
            UiControlKind.ScrollBar => new UiControlNode(id, "ScrollBar", null),
            UiControlKind.FlowLayout => new UiControlNode(id, "FlowLayout", null),
            UiControlKind.ItemPopup => new UiControlNode(id, "ItemPopup", null),
            UiControlKind.TooltipBubble => new UiControlNode(id, "TooltipBubble", null),
            UiControlKind.WorldItemLabel => new UiControlNode(id, "WorldItemLabel", null),
            _ => new UiControlNode(id, "Control", null),
        };

        node.NativeBridge = _bridge;
        node.NativeControlHandle = nativeHandle;
        node.OwningUiService = this;
        node.IsNativeStockControl = true;
        return node;
    }

    /// <inheritdoc/>
    public IUiWindow Load(string virtualPath, string? windowId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        SyncInGameUi?.Invoke();
        string source = _files.ReadAllText(virtualPath)
            ?? throw new FileNotFoundException($"UI layout '{virtualPath}' was not found in any overlay or stock archive.", virtualPath);

        UiControlNode parsedRoot = ParseUiDocument(source, virtualPath, out string? rootIds);
        string resolvedId = !string.IsNullOrWhiteSpace(windowId)
            ? windowId.Trim()
            : !string.IsNullOrEmpty(parsedRoot.Id)
                ? parsedRoot.Id
                : Path.GetFileNameWithoutExtension(virtualPath);

        var window = new UiWindowNode(resolvedId, virtualPath, ReloadInternal, CloseInternal, OnControlSubtreeRemoved);
        AttachParsedTree(window, parsedRoot);

        UiWindowNode? replaced = null;
        lock (_gate)
        {
            if (_windows.TryGetValue(resolvedId, out UiWindowNode? existing))
            {
                replaced = existing;
                existing.IsOpen = false;
                existing.ReleaseNativeSubscriptions();
                if (existing.NativeControlHandle != nint.Zero && _bridge is not null)
                {
                    _bridge.SetNativeUiVisible(existing.NativeControlHandle, false);
                }

                existing.DestroyCustomRecursive();
            }

            BindNativeControlsIfLive(window, virtualPath, rootIds);
            _windows[resolvedId] = window;
        }

        if (replaced is not null)
        {
            FinalizeReplacedWindow(replaced, resolvedId);
        }

        window.InitializeCustomRecursive(_controlRegistry);
        return window;
    }

    /// <inheritdoc/>
    public IUiWindow CreateWindowInto(IUiControl parent, string virtualPath, string? windowId = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        if (parent is not UiControlNode parentNode)
        {
            throw new ArgumentException("Parent control must be created by UiService.", nameof(parent));
        }

        ObjectDisposedException.ThrowIf(parentNode.IsDestroyed, parentNode);
        SyncInGameUi?.Invoke();

        string source = _files.ReadAllText(virtualPath)
            ?? throw new FileNotFoundException($"UI layout '{virtualPath}' was not found in any overlay or stock archive.", virtualPath);

        UiControlNode parsedRoot = ParseUiDocument(source, virtualPath, out string? rootIds);
        string resolvedId = !string.IsNullOrWhiteSpace(windowId)
            ? windowId.Trim()
            : !string.IsNullOrEmpty(parsedRoot.Id)
                ? parsedRoot.Id
                : Path.GetFileNameWithoutExtension(virtualPath);

        var window = new UiWindowNode(resolvedId, virtualPath, ReloadInternal, CloseInternal, OnControlSubtreeRemoved, isEmbeddedChildWindow: true);
        AttachParsedTree(window, parsedRoot);
        parentNode.AddChild(window);

        UiWindowNode? replaced = null;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(windowId) && _windows.TryGetValue(resolvedId, out UiWindowNode? existing))
            {
                replaced = existing;
                existing.IsOpen = false;
                existing.ReleaseNativeSubscriptions();
                if (existing.NativeControlHandle != nint.Zero && _bridge is not null)
                {
                    _bridge.SetNativeUiVisible(existing.NativeControlHandle, false);
                }

                existing.DestroyCustomRecursive();
            }

            if (_bridge is not null && parentNode.NativeControlHandle != nint.Zero)
            {
                nint nativeChildWindow = _bridge.CreateNativeUiWindowInto(parentNode.NativeControlHandle, virtualPath, rootIds);
                if (nativeChildWindow != nint.Zero)
                {
                    window.NativeBridge = _bridge;
                    window.NativeControlHandle = nativeChildWindow;
                    _bridge.SetNativeUiVisible(nativeChildWindow, window.RawVisible);
                    BindChildrenRecursive(window, nativeChildWindow, window);
                }
            }

            if (!string.IsNullOrWhiteSpace(windowId))
            {
                _windows[resolvedId] = window;
            }
            else
            {
                _unnamedEmbeddedWindows.RemoveAll(static w => w.IsDestroyed || !w.IsOpen);
                _unnamedEmbeddedWindows.Add(window);
            }

            if (window.NativeControlHandle != nint.Zero && InGameUiAncestor(parentNode.NativeControlHandle) is var inGameUi && inGameUi != nint.Zero)
            {
                _inGameUiWindows[window] = inGameUi;
                window.BeforeTeardown = () => SyncInGameUi?.Invoke();
            }
        }

        if (replaced is not null)
        {
            FinalizeReplacedWindow(replaced, resolvedId);
        }

        window.InitializeCustomRecursive(_controlRegistry);
        return window;
    }

    /// <inheritdoc/>
    public IUiWindow? TryCreateWindowInto(IUiControl parent, string virtualPath, string? windowId = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (string.IsNullOrWhiteSpace(virtualPath)
            || parent is not UiControlNode parentNode
            || parentNode.IsDestroyed
            || !parentNode.IsValid)
        {
            return null;
        }

        SyncInGameUi?.Invoke();
        if (parentNode.IsDestroyed || !parentNode.IsValid)
        {
            return null;
        }

        string? source = _files.ReadAllText(virtualPath);
        if (source is null)
        {
            return null;
        }

        UiControlNode parsedRoot = ParseUiDocument(source, virtualPath, out string? rootIds);
        bool expectNative = _bridge is not null && parentNode.NativeControlHandle != nint.Zero;
        nint nativeChildWindow = nint.Zero;
        if (expectNative)
        {
            nativeChildWindow = _bridge!.CreateNativeUiWindowInto(
                parentNode.NativeControlHandle, virtualPath, rootIds);
            if (nativeChildWindow == nint.Zero)
            {
                return null;
            }
        }

        string resolvedId = !string.IsNullOrWhiteSpace(windowId)
            ? windowId.Trim()
            : !string.IsNullOrEmpty(parsedRoot.Id)
                ? parsedRoot.Id
                : Path.GetFileNameWithoutExtension(virtualPath);

        var window = new UiWindowNode(
            resolvedId, virtualPath, ReloadInternal, CloseInternal, OnControlSubtreeRemoved,
            isEmbeddedChildWindow: true);
        AttachParsedTree(window, parsedRoot);
        parentNode.AddChild(window);

        if (nativeChildWindow != nint.Zero && _bridge is not null)
        {
            window.NativeBridge = _bridge;
            window.NativeControlHandle = nativeChildWindow;
            _bridge.SetNativeUiVisible(nativeChildWindow, window.RawVisible);
            BindChildrenRecursive(window, nativeChildWindow, window);
        }

        nint inGameUi = window.NativeControlHandle != nint.Zero
            ? InGameUiAncestor(parentNode.NativeControlHandle)
            : nint.Zero;
        if (inGameUi != nint.Zero)
        {
            window.BeforeTeardown = () => SyncInGameUi?.Invoke();
        }

        UiWindowNode? replaced = null;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(windowId)
                && _windows.TryGetValue(resolvedId, out UiWindowNode? existing))
            {
                replaced = existing;
                existing.IsOpen = false;
            }

            if (!string.IsNullOrWhiteSpace(windowId))
            {
                _windows[resolvedId] = window;
            }
            else
            {
                _unnamedEmbeddedWindows.RemoveAll(static w => w.IsDestroyed || !w.IsOpen);
                _unnamedEmbeddedWindows.Add(window);
            }

            if (inGameUi != nint.Zero)
            {
                _inGameUiWindows[window] = inGameUi;
            }
        }

        if (replaced is not null)
        {
            replaced.ReleaseNativeSubscriptions();
            if (replaced.NativeControlHandle != nint.Zero && _bridge is not null)
            {
                _bridge.SetNativeUiVisible(replaced.NativeControlHandle, false);
            }

            replaced.DestroyCustomRecursive();
            FinalizeReplacedWindow(replaced, resolvedId);
        }

        window.InitializeCustomRecursive(_controlRegistry);
        return window;
    }

    /// <inheritdoc/>
    public IUiWindow? CreateFreshPanel(
        IUiControl parent,
        string uiMarkup,
        string? virtualPathPrefix = null,
        string? windowId = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(uiMarkup);

        long seq = Interlocked.Increment(ref _freshPanelSeq);
        string prefix = string.IsNullOrWhiteSpace(virtualPathPrefix)
            ? "Metadata/UI/Mods/_fresh/panel"
            : virtualPathPrefix.Replace('\\', '/').Trim().TrimStart('/');
        if (prefix.EndsWith(".ui", StringComparison.OrdinalIgnoreCase))
        {
            prefix = prefix[..^3];
        }

        string saltedPath = string.Create(CultureInfo.InvariantCulture, $"{prefix}_{seq}.ui");
        string saltedMarkup = SaltRootControlId(uiMarkup, seq);

        IDisposable virtualReg = _files.RegisterVirtualTextFile(saltedPath, saltedMarkup);
        IUiWindow? window;
        try
        {
            window = TryCreateWindowInto(parent, saltedPath, windowId);
        }
        catch
        {
            virtualReg.Dispose();
            throw;
        }

        if (window is null)
        {
            virtualReg.Dispose();
            return null;
        }

        int disposed = 0;
        void DisposeVirtualReg()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                virtualReg.Dispose();
            }
        }

        window.Closed += DisposeVirtualReg;
        if (!window.IsOpen || (window is UiControlNode node && node.IsDestroyed))
        {
            DisposeVirtualReg();
        }

        return window;
    }

    /// <inheritdoc/>
    public float VirtualScreenWidth
    {
        get
        {
            CameraState? cam = _camera?.GetState();
            if (cam is { ViewportWidth: > 0f, ViewportHeight: > 0f }
                && float.IsFinite(cam.ViewportWidth)
                && float.IsFinite(cam.ViewportHeight))
            {
                return CameraState.VirtualUiHeight * (cam.ViewportWidth / cam.ViewportHeight);
            }

            return 2560f;
        }
    }

    /// <inheritdoc/>
    public bool SetPanelTopLeftPosition(IUiControl panel, float x, float y)
    {
        ArgumentNullException.ThrowIfNull(panel);
        if (!panel.IsValid || !float.IsFinite(x) || !float.IsFinite(y))
        {
            return false;
        }

        if (panel.NativeHandle == nint.Zero)
        {
            panel.SetPosition(x, y);
            return true;
        }

        return panel.MoveTo(x, y);
    }

    internal static string SaltRootControlId(string uiMarkup, long seq)
    {
        string normalized = uiMarkup.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);
        string[] lines = normalized.Split('\n');
        int rootBeginIdx = -1;
        int depth = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith("begin ", StringComparison.OrdinalIgnoreCase))
            {
                if (depth == 0 && rootBeginIdx < 0)
                {
                    rootBeginIdx = i;
                }

                depth++;
                continue;
            }

            if (string.Equals(trimmed, "end", StringComparison.OrdinalIgnoreCase))
            {
                depth = Math.Max(0, depth - 1);
                if (depth == 0 && rootBeginIdx >= 0)
                {
                    break;
                }

                continue;
            }

            if (depth == 1 && rootBeginIdx >= 0)
            {
                Match m = PropRegex.Match(trimmed);
                if (m.Success && string.Equals(m.Groups[1].Value, "id", StringComparison.OrdinalIgnoreCase))
                {
                    string rawVal = m.Groups[2].Value.Trim().Trim('"');
                    string indent = lines[i][..^lines[i].TrimStart().Length];
                    lines[i] = string.Create(
                        CultureInfo.InvariantCulture, $"{indent}id = {rawVal}_{seq}");
                    return string.Join("\n", lines);
                }
            }
        }

        if (rootBeginIdx >= 0)
        {
            var result = new List<string>(lines.Length + 1);
            for (int i = 0; i < lines.Length; i++)
            {
                result.Add(lines[i]);
                if (i == rootBeginIdx)
                {
                    result.Add(string.Create(CultureInfo.InvariantCulture, $"    id = fresh_panel_{seq}"));
                }
            }

            return string.Join("\n", result);
        }

        return uiMarkup;
    }

    /// <inheritdoc/>
    public IUiWindow? GetWindow(string windowId)
    {
        if (string.IsNullOrWhiteSpace(windowId))
        {
            return null;
        }

        lock (_gate)
        {
            return _windows.TryGetValue(windowId, out UiWindowNode? w) ? w : null;
        }
    }

    /// <inheritdoc/>
    public bool CloseWindow(string windowId)
    {
        UiWindowNode? window;
        lock (_gate)
        {
            _windows.TryGetValue(windowId, out window);
        }

        if (window is null)
        {
            return false;
        }

        window.Close();
        return true;
    }

    /// <inheritdoc/>
    public void ReloadWindow(string windowId)
    {
        UiWindowNode? window = GetWindow(windowId) as UiWindowNode
            ?? throw new KeyNotFoundException($"UI window '{windowId}' is not open.");
        window.Reload();
    }

    /// <inheritdoc/>
    public IDisposable RegisterControl<TControl>(string controlTypeName) where TControl : class, ICustomUiControl, new() =>
        _controlRegistry.Register<TControl>(controlTypeName);

    /// <inheritdoc/>
    public IDisposable RegisterControl(string controlTypeName, Func<ICustomUiControl> factory) =>
        _controlRegistry.Register(controlTypeName, factory);

    /// <inheritdoc/>
    public IUiControl CreateControl(IUiControl parent, UiControlKind kind, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent is not UiControlNode parentNode)
        {
            throw new ArgumentException("Parent control must be created by UiService.", nameof(parent));
        }

        ObjectDisposedException.ThrowIf(parentNode.IsDestroyed, parentNode);
        string resolvedId = !string.IsNullOrWhiteSpace(id)
            ? id.Trim()
            : $"{kind.ToString().ToLowerInvariant()}_{Interlocked.Increment(ref _nextDynamicControlId)}";

        UiControlNode node = kind switch
        {
            UiControlKind.Frame => new UiControlNode(resolvedId, "Frame", parentNode),
            UiControlKind.Label => new UiLabelNode(resolvedId, parentNode),
            UiControlKind.Button => new UiButtonNode(resolvedId, parentNode),
            UiControlKind.TextBox => new UiTextBoxNode(resolvedId, parentNode),
            UiControlKind.CheckBox => new UiCheckBoxNode(resolvedId, parentNode),
            UiControlKind.Picture => new UiPictureNode(resolvedId, parentNode),
            UiControlKind.StackLayout => new UiControlNode(resolvedId, "StackLayout", parentNode),
            UiControlKind.ScrollableFrame => new UiScrollableFrameNode(resolvedId, parentNode),
            UiControlKind.TabContainer => new UiTabContainerNode(resolvedId, parentNode),
            UiControlKind.ComboBox => new UiComboBoxNode(resolvedId, parentNode),
            UiControlKind.ListBox => new UiListBoxNode(resolvedId, parentNode),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), $"Unsupported UiControlKind '{kind}'."),
        };

        node.OwningUiService = this;
        node.NativeBridge = _bridge;

        if (_bridge is not null && parentNode.NativeControlHandle != nint.Zero)
        {
            nint nativeHandle = _bridge.CreateNativeUiControl(parentNode.NativeControlHandle, kind, resolvedId);
            if (nativeHandle != nint.Zero)
            {
                node.NativeControlHandle = nativeHandle;
                WireDynamicControlNativeEvents(node, parentNode);
            }
        }

        parentNode.AddChild(node);
        return node;
    }

    /// <inheritdoc/>
    public IUiControl CreateControl(IUiControl parent, string controlTypeName, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlTypeName);
        if (parent is not UiControlNode parentNode)
        {
            throw new ArgumentException("Parent control must be created by UiService.", nameof(parent));
        }

        ObjectDisposedException.ThrowIf(parentNode.IsDestroyed, parentNode);
        string resolvedTypeName = ResolveCanonicalControlTypeName(controlTypeName);
        string resolvedId = !string.IsNullOrWhiteSpace(id)
            ? id.Trim()
            : $"{UiControlNode.GetShortControlTypeName(resolvedTypeName).ToLowerInvariant()}_{Interlocked.Increment(ref _nextDynamicControlId)}";

        UiControlNode node = InstantiateNamedControl(resolvedId, resolvedTypeName, parentNode);
        node.OwningUiService = this;
        node.NativeBridge = _bridge;

        if (_bridge is not null && parentNode.NativeControlHandle != nint.Zero)
        {
            nint nativeHandle = _bridge.CreateNativeUiControlByName(parentNode.NativeControlHandle, resolvedTypeName, resolvedId);
            if (nativeHandle != nint.Zero)
            {
                node.NativeControlHandle = nativeHandle;
                WireDynamicControlNativeEvents(node, parentNode);
            }
        }

        parentNode.AddChild(node);
        return node;
    }

    /// <inheritdoc/>
    public IImageButton CreateImageButton(IUiControl parent, string? id = null) =>
        (IImageButton)CreateControl(parent, "ImageButton", id);

    /// <inheritdoc/>
    public IUiControl CreateFlowLayout(IUiControl parent, string? id = null) =>
        CreateControl(parent, "FlowLayout", id);

    /// <inheritdoc/>
    public IUiControl CreateStackLayout(IUiControl parent, string? id = null) =>
        CreateControl(parent, "StackLayout", id);

    /// <inheritdoc/>
    public IUiControl CreateCollapsableFrame(IUiControl parent, string? id = null) =>
        CreateControl(parent, "CollapsableFrame", id);

    /// <inheritdoc/>
    public IUiControl CreateTable(IUiControl parent, string? id = null) =>
        CreateControl(parent, "Table", id);

    /// <inheritdoc/>
    public IUiControl CreateScrollBar(IUiControl parent, string? id = null) =>
        CreateControl(parent, "ScrollBar", id);

    private static string ResolveCanonicalControlTypeName(string controlTypeName)
    {
        string requested = controlTypeName.Trim();
        string shortName = UiControlNode.GetShortControlTypeName(requested);
        return shortName.ToLowerInvariant() switch
        {
            "frame" => "Frame",
            "label" => "Label",
            "scalabletextlabel" => "ScalableTextLabel",
            "button" => "Button",
            "basicbutton" => "BasicButton",
            "greenbutton" => "GreenButton",
            "imagebutton" => "ImageButton",
            "iconlabelbutton" => "IconLabelButton",
            "textbox" => "TextBox",
            "checkbox" => "CheckBox",
            "picture" => "Picture",
            "creditspicture" => "CreditsPicture",
            "stacklayout" => "StackLayout",
            "flowlayout" => "FlowLayout",
            "scrollableframe" => "ScrollableFrame",
            "collapsableframe" => "CollapsableFrame",
            "tabcontainer" => "TabContainer",
            "table" => "Table",
            "scrollbar" => "ScrollBar",
            "progressbar" => "ProgressBar",
            "combobox" => "ComboBox",
            "controllistbox" or "listbox" => "ControlListBox",
            "contextmenu" => "ContextMenu",
            "popup" => "Popup",
            "videodisplay" => "VideoDisplay",
            "itempopup" => "ItemPopup",
            "tooltipbubble" => "TooltipBubble",
            "worlditemlabel" => "WorldItemLabel",
            _ => requested,
        };
    }

    private static UiControlNode InstantiateNamedControl(string resolvedId, string controlTypeName, UiControlNode parentNode)
    {
        if (UiControlNode.IsClickableButtonControl(controlTypeName))
        {
            return string.Equals(UiControlNode.GetShortControlTypeName(controlTypeName), "Button", StringComparison.OrdinalIgnoreCase)
                ? new UiButtonNode(resolvedId, parentNode, "Button")
                : new UiClickableControlNode(resolvedId, parentNode, controlTypeName);
        }

        return controlTypeName.ToLowerInvariant() switch
        {
            "label" => new UiLabelNode(resolvedId, parentNode),
            "textbox" => new UiTextBoxNode(resolvedId, parentNode),
            "checkbox" => new UiCheckBoxNode(resolvedId, parentNode),
            "picture" => new UiPictureNode(resolvedId, parentNode),
            "scrollableframe" => new UiScrollableFrameNode(resolvedId, parentNode),
            "tabcontainer" => new UiTabContainerNode(resolvedId, parentNode),
            "combobox" => new UiComboBoxNode(resolvedId, parentNode),
            "controllistbox" or "listbox" => new UiListBoxNode(resolvedId, parentNode),
            _ => new UiControlNode(resolvedId, controlTypeName, parentNode),
        };
    }

    /// <inheritdoc/>
    public IUiControl CreateFrame(IUiControl parent, string? id = null) =>
        CreateControl(parent, UiControlKind.Frame, id);

    /// <inheritdoc/>
    public ILabel CreateLabel(IUiControl parent, string text = "", string? id = null)
    {
        var label = (ILabel)CreateControl(parent, UiControlKind.Label, id);
        if (!string.IsNullOrEmpty(text))
        {
            label.Text = text;
        }

        return label;
    }

    /// <inheritdoc/>
    public IButton CreateButton(IUiControl parent, string text = "", string? id = null)
    {
        var button = (IButton)CreateControl(parent, UiControlKind.Button, id);
        if (!string.IsNullOrEmpty(text))
        {
            button.Text = text;
        }

        return button;
    }

    /// <inheritdoc/>
    public IPicture CreatePicture(IUiControl parent, string? texturePath = null, string? id = null)
    {
        var picture = (IPicture)CreateControl(parent, UiControlKind.Picture, id);
        if (!string.IsNullOrWhiteSpace(texturePath))
        {
            picture.SetTexture(texturePath);
        }

        return picture;
    }

    /// <inheritdoc/>
    public IScrollableFrame CreateScrollableFrame(IUiControl parent, string? id = null) =>
        (IScrollableFrame)CreateControl(parent, UiControlKind.ScrollableFrame, id);

    /// <inheritdoc/>
    public ITabContainer CreateTabContainer(IUiControl parent, string? id = null) =>
        (ITabContainer)CreateControl(parent, UiControlKind.TabContainer, id);

    /// <inheritdoc/>
    public IComboBox CreateComboBox(IUiControl parent, string? id = null) =>
        (IComboBox)CreateControl(parent, UiControlKind.ComboBox, id);

    /// <inheritdoc/>
    public IListBox CreateListBox(IUiControl parent, string? id = null) =>
        (IListBox)CreateControl(parent, UiControlKind.ListBox, id);

    internal UiWidgetRootNode CreateWidgetRoot(IUiControl parent, string idPrefix, string? id)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (parent is not UiControlNode parentNode)
        {
            throw new ArgumentException("Parent control must be created by UiService.", nameof(parent));
        }

        ObjectDisposedException.ThrowIf(parentNode.IsDestroyed, parentNode);
        string resolvedId = !string.IsNullOrWhiteSpace(id)
            ? id.Trim()
            : $"{idPrefix}_{Interlocked.Increment(ref _nextDynamicControlId)}";
        var root = new UiWidgetRootNode(resolvedId, parentNode)
        {
            OwningUiService = this,
            NativeBridge = _bridge,
        };

        if (_bridge is not null && parentNode.NativeControlHandle != nint.Zero)
        {
            nint nativeHandle = _bridge.CreateNativeUiControl(parentNode.NativeControlHandle, UiControlKind.Frame, resolvedId);
            if (nativeHandle != nint.Zero)
            {
                root.NativeControlHandle = nativeHandle;
            }
        }

        parentNode.AddChild(root);
        return root;
    }

    /// <inheritdoc/>
    public IUiPanelWidget CreatePanel(IUiControl parent, UiPanelOptions options, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        UiWidgetRootNode root = CreateWidgetRoot(parent, "panel", id);
        try
        {
            return new UiPanelWidget(this, root, options);
        }
        catch
        {
            if (!root.IsDestroyed)
            {
                root.Destroy();
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public IUiProgressBarWidget CreateProgressBar(IUiControl parent, UiProgressBarOptions options, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        UiWidgetRootNode root = CreateWidgetRoot(parent, "progress_bar", id);
        try
        {
            return new UiProgressBarWidget(this, root, options);
        }
        catch
        {
            if (!root.IsDestroyed)
            {
                root.Destroy();
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public IUiSliderWidget CreateSlider(IUiControl parent, UiSliderOptions options, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        UiWidgetRootNode root = CreateWidgetRoot(parent, "slider", id);
        try
        {
            return new UiSliderWidget(this, root, options, _input, _camera);
        }
        catch
        {
            if (!root.IsDestroyed)
            {
                root.Destroy();
            }

            throw;
        }
    }

    internal UiControlInteractions CreateInteractions(
        IUiControl control,
        bool consumePointerEvents,
        int priority = 0,
        bool dragEnabled = false,
        float dragThreshold = 2f)
    {
        if (control is not UiControlNode node)
        {
            throw new ArgumentException("Control must be created by UiService.", nameof(control));
        }

        ObjectDisposedException.ThrowIf(node.IsDestroyed, node);
        return _pointerRouter is not null
            ? _pointerRouter.Register(control, consumePointerEvents, priority, dragEnabled, dragThreshold)
            : new UiControlInteractions(null, control, consumePointerEvents, priority, dragEnabled, dragThreshold);
    }

    internal IDisposable ObservePointerDown(Action<IUiControl?> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return _pointerRouter is not null ? _pointerRouter.ObserveDown(callback) : EmptyDisposable.Instance;
    }

    private sealed class EmptyDisposable : IDisposable
    {
        internal static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    /// <inheritdoc/>
    public bool TryResolveItemArt(string itemIdOrName, out UiItemArt? art) =>
        UiItemArtResolver.TryResolve(_datTables, itemIdOrName, out art);

    /// <inheritdoc/>
    public IUiItemPreview CreateItemPreview(IUiControl parent, string itemIdOrName, UiItemPreviewOptions? options = null, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        options ??= new UiItemPreviewOptions();
        UiWidgetRootNode root = CreateWidgetRoot(parent, "item_preview", id);
        try
        {
            var widget = new UiItemPreviewWidget(this, root, options);
            if (!string.IsNullOrWhiteSpace(itemIdOrName))
            {
                widget.TrySetItem(itemIdOrName);
            }

            return widget;
        }
        catch
        {
            if (!root.IsDestroyed) root.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public IUiControlInteractions AttachInteractions(IUiControl control, bool consumePointerEvents = true)
    {
        ArgumentNullException.ThrowIfNull(control);
        return CreateInteractions(control, consumePointerEvents);
    }

    /// <inheritdoc/>
    public IUiWindowDragHandle EnableWindowDrag(IUiControl target, IUiControl dragHandle, UiDragMoveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(dragHandle);
        if (dragHandle is not UiControlNode handleNode)
        {
            throw new ArgumentException("Drag handle must be created by UiService.", nameof(dragHandle));
        }

        ObjectDisposedException.ThrowIf(handleNode.IsDestroyed, handleNode);
        options ??= new UiDragMoveOptions();
        return new UiWindowDragHandle(_pointerRouter, target, dragHandle, options, _camera);
    }

    /// <inheritdoc/>
    public IUiWindowChrome CreateWindowChrome(IUiControl window, UiWindowChromeOptions? options = null, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        options ??= new UiWindowChromeOptions();
        UiWidgetRootNode root = CreateWidgetRoot(window, "window_chrome", id);
        try
        {
            return new UiWindowChromeWidget(this, root, window, options);
        }
        catch
        {
            if (!root.IsDestroyed) root.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public IUiRichTextWidget CreateRichText(IUiControl parent, UiRichTextOptions? options = null, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        options ??= new UiRichTextOptions();
        UiWidgetRootNode root = CreateWidgetRoot(parent, "rich_text", id);
        try
        {
            return new UiRichTextWidget(this, root, options);
        }
        catch
        {
            if (!root.IsDestroyed) root.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public IUiTabStrip CreateTabStrip(IUiControl parent, UiTabStripOptions? options = null, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        options ??= new UiTabStripOptions();
        UiWidgetRootNode root = CreateWidgetRoot(parent, "tab_strip", id);
        try
        {
            return new UiTabStripWidget(this, root, options);
        }
        catch
        {
            if (!root.IsDestroyed) root.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public IUiSelect CreateSelect(IUiControl parent, UiSelectOptions? options = null, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        options ??= new UiSelectOptions();
        UiWidgetRootNode root = CreateWidgetRoot(parent, "select", id);
        try
        {
            return new UiSelectWidget(this, root, options);
        }
        catch
        {
            if (!root.IsDestroyed) root.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public IUiStyledCheckBox CreateStyledCheckBox(IUiControl parent, UiStyledCheckBoxOptions? options = null, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        options ??= new UiStyledCheckBoxOptions();
        UiWidgetRootNode root = CreateWidgetRoot(parent, "checkbox", id);
        try
        {
            return new UiStyledCheckBoxWidget(this, root, options);
        }
        catch
        {
            if (!root.IsDestroyed) root.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public IUiItemGrid CreateItemGrid(IUiControl parent, UiItemGridOptions options, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(options);
        if (parent is not UiControlNode parentNode)
        {
            throw new ArgumentException("Parent control must be created by UiService.", nameof(parent));
        }

        ObjectDisposedException.ThrowIf(parentNode.IsDestroyed, parentNode);
        string resolvedId = !string.IsNullOrWhiteSpace(id)
            ? id.Trim()
            : $"item_grid_{Interlocked.Increment(ref _nextDynamicControlId)}";

        var grid = new UiItemGridControl(resolvedId, parentNode, this, _tooltips, _input, _camera, options)
        {
            OwningUiService = this,
            NativeBridge = _bridge,
        };

        if (_bridge is not null && parentNode.NativeControlHandle != nint.Zero)
        {
            nint nativeHandle = _bridge.CreateNativeUiControl(parentNode.NativeControlHandle, UiControlKind.Frame, resolvedId);
            if (nativeHandle != nint.Zero)
            {
                grid.NativeControlHandle = nativeHandle;
            }
        }

        parentNode.AddChild(grid);
        grid.InitializeGridVisuals();
        return grid;
    }

    /// <inheritdoc/>
    public bool IsCompactSocketsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _compactSocketsOwners.Count > 0;
            }
        }
    }

    /// <inheritdoc/>
    public void SetCompactSocketsEnabled(bool enabled) =>
        SetCompactSocketsEnabledForOwner(CompactSocketsHostOwnerKey, enabled);

    internal void SetCompactSocketsEnabledForOwner(string ownerId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        bool nextState;
        bool shouldPush;
        lock (_gate)
        {
            bool prevState = _compactSocketsOwners.Count > 0;
            if (enabled)
            {
                _compactSocketsOwners.Add(ownerId);
            }
            else
            {
                _compactSocketsOwners.Remove(ownerId);
            }

            nextState = _compactSocketsOwners.Count > 0;
            shouldPush = prevState != nextState || enabled;
        }

        if (shouldPush)
        {
            _bridge?.SetCompactSocketsEnabled(nextState);
        }
    }

    internal void ClearCompactSocketsForOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return;
        }

        bool shouldPush = false;
        bool nextState = false;
        lock (_gate)
        {
            bool prevState = _compactSocketsOwners.Count > 0;
            if (_compactSocketsOwners.Remove(ownerId))
            {
                nextState = _compactSocketsOwners.Count > 0;
                shouldPush = prevState != nextState;
            }
        }

        if (shouldPush)
        {
            try
            {
                _bridge?.SetCompactSocketsEnabled(nextState);
            }
            catch
            {
                // Ignore teardown errors if the native bridge is already shutting down.
            }
        }
    }

    internal void ResetCompactSockets()
    {
        bool hadAny;
        lock (_gate)
        {
            hadAny = _compactSocketsOwners.Count > 0;
            _compactSocketsOwners.Clear();
        }

        if (hadAny)
        {
            try
            {
                _bridge?.SetCompactSocketsEnabled(false);
            }
            catch
            {
                // Ignore teardown errors if the native bridge is already shutting down.
            }
        }
    }

    private void WireDynamicControlNativeEvents(UiControlNode node, UiControlNode parentNode)
    {
        if (_bridge is null || node.NativeControlHandle == nint.Zero)
        {
            return;
        }

        if (node is IClickableControl clickable)
        {
            IDisposable sub = _bridge.SubscribeNativeUiClick(node.NativeControlHandle, clickable.Click);
            node.TrackNodeNativeSubscription(sub);
        }
        else if (node is UiTextBoxNode tb)
        {
            IDisposable sub1 = _bridge.SubscribeNativeUiTextBoxChanged(node.NativeControlHandle, tb.OnNativeTextChanged);
            IDisposable sub2 = _bridge.SubscribeNativeUiTextBoxSubmitted(node.NativeControlHandle, tb.OnNativeSubmitted);
            node.TrackNodeNativeSubscription(sub1);
            node.TrackNodeNativeSubscription(sub2);
        }
        else if (node is UiCheckBoxNode cb)
        {
            IDisposable sub = _bridge.SubscribeNativeUiCheckBoxChanged(node.NativeControlHandle, cb.OnNativeCheckedChanged);
            node.TrackNodeNativeSubscription(sub);
        }
        else if (node is UiTabContainerNode tc)
        {
            tc.BindNativeSubscription();
        }
        else if (node is UiComboBoxNode combo)
        {
            combo.BindNativeSubscription();
        }
        else if (node is UiListBoxNode lb)
        {
            lb.BindNativeSubscription();
        }
    }

    private OrderedDictionary<UiControlNode, ICustomUiControl>? SnapshotManagedBehaviors(bool drawablesOnly)
    {
        // Capture the full frame before any callback can move controls between branches or windows.
        // Named embedded windows can also occur in both the tree and the window list.
        OrderedDictionary<UiControlNode, ICustomUiControl>? controls = null;
        lock (_gate)
        {
            if (_windows.Count > 0)
            {
                foreach (UiWindowNode win in _windows.Values)
                {
                    if (win.IsAttached) win.CollectManagedBehaviors(ref controls, drawablesOnly);
                }
            }

            foreach (UiWindowNode win in _unnamedEmbeddedWindows)
            {
                if (win.IsOpen && IsAttachedRoot(win)) win.CollectManagedBehaviors(ref controls, drawablesOnly);
            }
        }

        return controls;
    }

    /// <summary>Advances attached managed controls and parser-created controls once per frame.</summary>
    public void TickCustomControls(float deltaSeconds)
    {
        var controls = SnapshotManagedBehaviors(drawablesOnly: false);
        if (controls is not null)
        {
            foreach (var (node, behavior) in controls)
            {
                try
                {
                    // A node detached during initialization may have since been mounted again.
                    node.EnsureManagedInitialized(_controlRegistry);
                    if (node.CanDispatchManaged(_controlRegistry)) behavior.OnFrame(deltaSeconds);
                }
                catch { /* Continue with the other managed controls and parser instances. */ }
            }
        }

        _controlRegistry.TickNativeInstances(deltaSeconds);
    }

    /// <summary>
    /// Renders all live custom <c>.ui</c> controls implementing <see cref="ICustomUiDrawable"/> into the active
    /// overlay screen draw list (foreground, click-through). Called by the host overlay renderer each frame; no-ops
    /// when the overlay is unavailable, no drawable is visible, or the control/window has an empty rect.
    /// </summary>
    /// <param name="ui">Overlay draw writer for the current frame.</param>
    public void RenderCustomDrawables(IOverlayDraw ui)
    {
        if (ui is null)
        {
            return;
        }

        OverlayState overlayState = ui.State;
        if (!overlayState.IsInitialized || overlayState.DisplayWidth == 0 || overlayState.DisplayHeight == 0)
        {
            return;
        }

        CustomUiDrawableInstance[] nativeDrawables = _controlRegistry.SnapshotNativeDrawables();
        var managedDrawables = SnapshotManagedBehaviors(drawablesOnly: true);
        if (nativeDrawables.Length == 0 && managedDrawables is null) return;

        HashSet<nint>? nativeHandles = null;
        if (managedDrawables is not null && nativeDrawables.Length > 0)
        {
            nativeHandles = [];
            foreach (var instance in nativeDrawables)
            {
                if (instance.HostNode.NativeControlHandle != nint.Zero)
                    nativeHandles.Add(instance.HostNode.NativeControlHandle);
            }
        }

        CameraState? camera = null;
        var target = new OverlayUiDrawTarget(ui);
        bool drawing = false;
        try
        {
            foreach (var instance in nativeDrawables)
            {
                Draw(instance.HostNode, instance.Drawable);
            }

            if (managedDrawables is null) return;
            foreach (var (node, behavior) in managedDrawables)
            {
                // The parser may already have supplied this control.
                if (nativeHandles?.Contains(node.NativeControlHandle) == true) continue;
                Draw(node, (ICustomUiDrawable)behavior);
            }
        }
        finally
        {
            if (drawing) ui.EndScreenDraw();
        }

        bool CanDraw(UiControlNode node) => node.IsNativeStockControl
            ? _controlRegistry.CanDispatch(node)
            : node.CanDispatchManaged(_controlRegistry);

        void Draw(UiControlNode node, ICustomUiDrawable drawable)
        {
            // Earlier draws can move, hide or detach a sibling. Read its current layout
            // just before delivery, and recheck lifetime after preparing the context.
            if (!CanDraw(node) || !TryGetCustomDrawableRect(node, out UiRect rect)) return;
            camera ??= GetOverlayCameraState();
            var context = new UiOverlayDrawContext(
                target, camera, overlayState.DisplayWidth, overlayState.DisplayHeight, rect);
            if (!context.IsActive) return;
            if (!drawing)
            {
                ui.BeginScreenDraw(OverlayDrawLayer.Foreground);
                drawing = true;
            }

            if (!CanDraw(node)) return;
            try { drawable.OnDraw(context); }
            catch { /* Continue with the other drawables. */ }
        }
    }

    private static bool TryGetCustomDrawableRect(UiControlNode node, out UiRect rect)
    {
        rect = default;
        try
        {
            if (node.IsDestroyed || !node.IsEffectivelyVisible())
            {
                return false;
            }

            UiRect current = node.Rect;
            if (!float.IsFinite(current.X) || !float.IsFinite(current.Y) ||
                !float.IsFinite(current.Width) || !float.IsFinite(current.Height) ||
                current.Width <= 0f || current.Height <= 0f)
            {
                return false;
            }

            rect = current;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private CameraState GetOverlayCameraState()
    {
        try
        {
            return _camera?.GetState() ?? _bridge?.GetCameraState() ?? CameraState.Invalid;
        }
        catch
        {
            return CameraState.Invalid;
        }
    }

    private void ReloadInternal(UiWindowNode window)
    {
        SyncInGameUi?.Invoke();
        string source = _files.ReadAllText(window.SourcePath)
            ?? throw new FileNotFoundException($"UI layout '{window.SourcePath}' could not be reloaded.", window.SourcePath);

        WindowTreeInvalidated?.Invoke(window.Id);
        window.ReleaseNativeSubscriptions();
        DestroyNestedChildWindows(window);
        if (!window.IsOpen || window.IsDestroyed)
        {
            return;
        }

        window.DestroyCustomRecursive();
        if (!window.IsOpen || window.IsDestroyed)
        {
            window.MutableChildren.Clear();
            return;
        }

        window.MutableChildren.Clear();
        UiControlNode parsedRoot = ParseUiDocument(source, window.SourcePath, out _);
        AttachParsedTree(window, parsedRoot);
        if (window.NativeControlHandle != nint.Zero && _bridge is not null)
        {
            _bridge.SetNativeUiVisible(window.NativeControlHandle, window.RawVisible);
            BindChildrenRecursive(window, window.NativeControlHandle, window);
        }

        window.InitializeCustomRecursive(_controlRegistry);
    }

    private void CloseInternal(UiWindowNode window)
    {
        window.ReleaseNativeSubscriptions();
        DestroyNestedChildWindows(window);
        DetachFromParentIfAttached(window);

        if (window.NativeControlHandle != nint.Zero && _bridge is not null)
        {
            _bridge.SetNativeUiVisible(window.NativeControlHandle, false);
        }

        lock (_gate)
        {
            if (_windows.TryGetValue(window.Id, out UiWindowNode? existing) && ReferenceEquals(existing, window))
            {
                _windows.Remove(window.Id);
            }

            _inGameUiWindows.Remove(window);
            _unnamedEmbeddedWindows.Remove(window);
        }

        WindowTreeInvalidated?.Invoke(window.Id);
    }

    /// <summary>
    /// Set by <see cref="ScreensService"/>: notices an InGameUI change before a window call can reach the freed one
    /// (callbacks such as AreaEntered run before the frame's Tick).
    /// </summary>
    internal Action? SyncInGameUi { get; set; }

    /// <summary>The InGameUI when <paramref name="control"/> is it or one of its descendants, otherwise zero.</summary>
    private nint InGameUiAncestor(nint control)
    {
        nint inGameUi = _bridge?.GetInGameUiHandle() ?? nint.Zero;
        for (int depth = 0; inGameUi != nint.Zero && control != nint.Zero && depth < 64; depth++)
        {
            if (control == inGameUi)
            {
                return inGameUi;
            }

            control = _bridge!.GetNativeUiParent(control);
        }

        return nint.Zero;
    }

    /// <summary>
    /// Removes and returns the windows created with <see cref="CreateWindowInto"/> under an InGameUI other than
    /// <paramref name="currentInGameUi"/> (zero: all of them). The game freed that InGameUI with every control in it.
    /// </summary>
    internal List<UiWindowNode> TakeWindowsOfFreedInGameUi(nint currentInGameUi)
    {
        List<UiWindowNode> freed = [];
        lock (_gate)
        {
            foreach ((UiWindowNode window, nint inGameUi) in _inGameUiWindows)
            {
                if (inGameUi != currentInGameUi)
                {
                    freed.Add(window);
                }
            }

            foreach (UiWindowNode window in freed)
            {
                _inGameUiWindows.Remove(window);
            }
        }

        return freed;
    }

    private void FinalizeReplacedWindow(UiWindowNode replaced, string resolvedId)
    {
        lock (_gate)
        {
            _inGameUiWindows.Remove(replaced);
        }

        DestroyNestedChildWindows(replaced);
        DetachFromParentIfAttached(replaced);
        WindowTreeInvalidated?.Invoke(resolvedId);
        try
        {
            replaced.RaiseClosed();
        }
        finally
        {
            if (replaced.IsEmbeddedChildWindow && !replaced.IsDestroyed)
            {
                replaced.IsOpen = false;
                replaced.Destroy();
            }
        }
    }

    private static void DetachFromParentIfAttached(UiWindowNode window)
    {
        if (window.Parent is UiControlNode parent)
        {
            if (!parent.IsDestroyed)
            {
                parent.RemoveChild(window);
            }
            else
            {
                window.Parent = null;
            }
        }
    }

    private static void DestroyNestedChildWindows(UiControlNode root)
    {
        List<UiWindowNode> nestedWindows = [];
        CollectNestedChildWindowsPostOrder(root, nestedWindows);
        foreach (UiWindowNode nested in nestedWindows)
        {
            nested.Destroy();
        }
    }

    private static void CollectNestedChildWindowsPostOrder(UiControlNode root, List<UiWindowNode> output)
    {
        foreach (UiControlNode child in root.MutableChildren.ToArray())
        {
            CollectNestedChildWindowsPostOrder(child, output);
            if (child is UiWindowNode childWindow)
            {
                output.Add(childWindow);
            }
        }
    }

    private void OnControlSubtreeRemoved(UiWindowNode window, string controlPath)
    {
        if (!string.IsNullOrWhiteSpace(controlPath))
        {
            ControlSubtreeRemoved?.Invoke(window.Id, controlPath);
        }
    }

    private void BindNativeControlsIfLive(UiWindowNode window, string virtualPath, string? rootIds)
    {
        if (_bridge is null)
        {
            return;
        }

        nint nativeRoot = _bridge.CreateNativeUiWindow(virtualPath, rootIds);
        if (nativeRoot == nint.Zero)
        {
            return;
        }

        window.NativeBridge = _bridge;
        window.NativeControlHandle = nativeRoot;
        _bridge.SetNativeUiVisible(nativeRoot, window.RawVisible);
        BindChildrenRecursive(window, nativeRoot, window);
    }

    private void BindChildrenRecursive(UiWindowNode window, nint nativeParent, UiControlNode parentNode)
    {
        if (_bridge is null)
        {
            return;
        }

        foreach (UiControlNode child in parentNode.MutableChildren)
        {
            nint nativeChild = nint.Zero;
            if (!string.IsNullOrWhiteSpace(child.Id))
            {
                nativeChild = _bridge.FindNativeUiChild(nativeParent, child.Id);
                if (nativeChild == nint.Zero && window.NativeControlHandle != nint.Zero && !string.IsNullOrWhiteSpace(child.Path))
                {
                    nativeChild = _bridge.FindNativeUiChild(window.NativeControlHandle, child.Path);
                }
            }

            if (nativeChild != nint.Zero)
            {
                child.NativeBridge = _bridge;
                child.NativeControlHandle = nativeChild;

                // Synchronize parsed initial visibility & text so reused native windows reset any
                // hidden rows or stale captions from previous open/close cycles.
                _bridge.SetNativeUiVisible(nativeChild, child.RawVisible);
                if (child is UiButtonNode button)
                {
                    if (UiControlNode.SupportsNativeButtonCaption(child.ControlType) &&
                        (child.Properties.ContainsKey("text") || !string.IsNullOrEmpty(child.RawBaseText)))
                    {
                        _bridge.SetNativeUiText(nativeChild, child.RawBaseText, isButton: true);
                    }

                    window.TrackNativeSubscription(_bridge.SubscribeNativeUiClick(nativeChild, button.Click));
                }
                else if (child is UiLabelNode && (child.Properties.ContainsKey("text") || !string.IsNullOrEmpty(child.RawBaseText)))
                {
                    _bridge.SetNativeUiText(nativeChild, child.RawBaseText, isButton: false);
                }
                else if (child is UiTextBoxNode textBox)
                {
                    if (child.Properties.ContainsKey("text") || !string.IsNullOrEmpty(textBox.RawBaseText))
                    {
                        _bridge.SetNativeUiTextBoxText(nativeChild, textBox.RawBaseText);
                    }

                    window.TrackNativeSubscription(_bridge.SubscribeNativeUiTextBoxChanged(nativeChild, textBox.OnNativeTextChanged));
                    window.TrackNativeSubscription(_bridge.SubscribeNativeUiTextBoxSubmitted(nativeChild, textBox.OnNativeSubmitted));
                }
                else if (child is UiCheckBoxNode checkBox)
                {
                    if (child.Properties.TryGetValue("checked", out string? checkedProp) && bool.TryParse(checkedProp, out bool initialChecked))
                    {
                        _bridge.SetNativeUiCheckBoxChecked(nativeChild, initialChecked);
                    }

                    window.TrackNativeSubscription(_bridge.SubscribeNativeUiCheckBoxChanged(nativeChild, checkBox.OnNativeCheckedChanged));
                }
                else if (child is UiPictureNode picture && !string.IsNullOrWhiteSpace(picture.TexturePath))
                {
                    _bridge.SetNativeUiPictureTexture(nativeChild, picture.TexturePath!);
                }
                else if (child is UiTabContainerNode tabContainer)
                {
                    tabContainer.BindNativeSubscription();
                }
                else if (child is UiComboBoxNode comboBox)
                {
                    comboBox.BindNativeSubscription();
                }
                else if (child is UiListBoxNode listBox)
                {
                    listBox.BindNativeSubscription();
                }

                BindChildrenRecursive(window, nativeChild, child);
            }
            else
            {
                BindChildrenRecursive(window, nativeParent, child);
            }
        }
    }

    private static void AttachParsedTree(UiWindowNode window, UiControlNode parsedRoot)
    {
        foreach (KeyValuePair<string, string> prop in parsedRoot.Properties)
        {
            window.SetProperty(prop.Key, prop.Value);
        }

        foreach (UiControlNode child in parsedRoot.MutableChildren)
        {
            window.AddChild(child);
        }
    }

    /// <param name="rootIds">The top-level control ids, '\n'-separated, for the native duplicate-id check before
    /// Control::Load; null when a top-level block has no id.</param>
    private UiControlNode ParseUiDocument(string source, string virtualPath, out string? rootIds)
    {
        var constants = new Dictionary<string, string>(StringComparer.Ordinal);
        var templates = new Dictionary<string, UiControlNode>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<UiControlNode>();
        var topLevel = new List<UiControlNode>();
        UiControlNode? root = null;

        string[] lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            string raw = lines[lineIdx];
            int comment = FindLineComment(raw);
            string line = (comment >= 0 ? raw[..comment] : raw).Trim();
            if (line.Length == 0 || string.Equals(line, "<DEFINITIONS>", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Match constMatch = ConstRegex.Match(line);
            if (constMatch.Success)
            {
                constants[constMatch.Groups[1].Value] = constMatch.Groups[2].Value.Trim();
                continue;
            }

            Match beginMatch = BeginRegex.Match(line);
            if (beginMatch.Success)
            {
                string typeName = beginMatch.Groups[1].Value;
                string? basedOn = beginMatch.Groups[2].Success ? beginMatch.Groups[2].Value : null;
                UiControlNode? parent = stack.Count > 0 ? stack.Peek() : null;
                UiControlNode node = InstantiateControl(typeName, parent);

                if (basedOn is not null && templates.TryGetValue(basedOn, out UiControlNode? template))
                {
                    foreach (KeyValuePair<string, string> kv in template.Properties)
                    {
                        if (!string.Equals(kv.Key, "id", StringComparison.OrdinalIgnoreCase))
                        {
                            node.SetProperty(kv.Key, kv.Value);
                        }
                    }
                }

                if (parent is not null)
                {
                    parent.AddChild(node);
                }
                else
                {
                    root ??= node;
                    topLevel.Add(node);
                }

                stack.Push(node);
                continue;
            }

            if (string.Equals(line, "end", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count == 0)
                {
                    throw new FormatException($"{virtualPath}({lineIdx + 1}): unexpected 'end' with no matching 'begin'.");
                }

                UiControlNode completed = stack.Pop();
                if (!string.IsNullOrEmpty(completed.Id))
                {
                    // Guard against duplicate sibling IDs (verified fatal in 07-spike-results.md!). Top-level blocks are
                    // siblings too: the game loads them all into the same parent.
                    IEnumerable<UiControlNode> siblings = completed.Parent is not null ? completed.Parent.MutableChildren : topLevel;
                    int dupCount = siblings.Count(c => string.Equals(c.Id, completed.Id, StringComparison.OrdinalIgnoreCase));
                    if (dupCount > 1)
                    {
                        throw new FormatException($"{virtualPath}({lineIdx + 1}): duplicate sibling control id '{completed.Id}'.");
                    }

                    templates[completed.Id] = completed;
                }

                continue;
            }

            if (stack.Count > 0)
            {
                Match propMatch = PropRegex.Match(line);
                if (propMatch.Success)
                {
                    string key = propMatch.Groups[1].Value;
                    string val = UnquoteAndSubstitute(propMatch.Groups[2].Value, constants);
                    UiControlNode current = stack.Peek();
                    if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
                    {
                        current.Id = val;
                    }
                    else
                    {
                        current.SetProperty(key, val);
                    }
                }
            }
        }

        if (stack.Count > 0)
        {
            throw new FormatException($"{virtualPath}: unclosed 'begin {stack.Peek().ControlType}' block.");
        }

        string[] namedTopLevel = [.. topLevel.Where(n => !string.IsNullOrEmpty(n.Id)).Select(n => n.Id)];
        rootIds = namedTopLevel.Length > 0 ? string.Join('\n', namedTopLevel) : null;
        return root ?? throw new FormatException($"{virtualPath}: no root control definition found.");
    }

    private UiControlNode InstantiateControl(string typeName, UiControlNode? parent)
    {
        if (UiControlNode.IsClickableButtonControl(typeName))
        {
            return new UiButtonNode(string.Empty, parent, typeName);
        }

        if (string.Equals(typeName, "Label", StringComparison.OrdinalIgnoreCase))
        {
            return new UiLabelNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "TextBox", StringComparison.OrdinalIgnoreCase))
        {
            return new UiTextBoxNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "CheckBox", StringComparison.OrdinalIgnoreCase))
        {
            return new UiCheckBoxNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "Picture", StringComparison.OrdinalIgnoreCase))
        {
            return new UiPictureNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "ScrollableFrame", StringComparison.OrdinalIgnoreCase))
        {
            return new UiScrollableFrameNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "TabContainer", StringComparison.OrdinalIgnoreCase))
        {
            return new UiTabContainerNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "ComboBox", StringComparison.OrdinalIgnoreCase))
        {
            return new UiComboBoxNode(string.Empty, parent);
        }

        if (string.Equals(typeName, "ControlListBox", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(typeName, "ListBox", StringComparison.OrdinalIgnoreCase))
        {
            return new UiListBoxNode(string.Empty, parent);
        }

        ICustomUiControl? custom = _controlRegistry.CreateInstance(typeName);
        return new UiControlNode(string.Empty, typeName, parent, custom) { CustomRegistry = _controlRegistry };
    }

    private static int FindLineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '"' && (i == 0 || line[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && line[i] == '/' && line[i + 1] == '/')
            {
                return i;
            }
        }

        return -1;
    }

    private static string UnquoteAndSubstitute(string rawValue, Dictionary<string, string> constants)
    {
        string trimmed = rawValue.Trim().TrimEnd(';').Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            return trimmed[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        foreach (KeyValuePair<string, string> kv in constants)
        {
            if (trimmed.Contains(kv.Key, StringComparison.Ordinal))
            {
                trimmed = trimmed.Replace(kv.Key, kv.Value, StringComparison.Ordinal);
            }
        }

        return trimmed;
    }
}
