using System.Globalization;
using System.Text.RegularExpressions;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Registry for custom UI control factories usable from <c>.ui</c> layouts, wired live to
/// 3.29 <c>g_uiControlFactoryMap</c> when running on the native shim.
/// </summary>
public sealed class UiControlRegistry : IUiControlRegistry
{
    private sealed record LiveNativeCustomInstance(string ControlTypeName, UiControlNode HostNode, ICustomUiControl Behavior);

    private readonly Native.INativeBridge? _bridge;
    private readonly Dictionary<string, (Func<ICustomUiControl> Factory, IDisposable NativeSub)> _factories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, LiveNativeCustomInstance> _liveNativeInstances = [];
    private readonly Lock _gate = new();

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

    /// <summary>Number of live native custom UI control instances currently tracked from <c>.ui</c> parser hooks.</summary>
    public int LiveNativeInstanceCount
    {
        get { lock (_gate) { return _liveNativeInstances.Count; } }
    }

    /// <inheritdoc/>
    public IDisposable Register<TControl>(string controlTypeName) where TControl : class, ICustomUiControl, new() =>
        Register(controlTypeName, static () => new TControl());

    /// <inheritdoc/>
    public IDisposable Register(string controlTypeName, Func<ICustomUiControl> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controlTypeName);
        ArgumentNullException.ThrowIfNull(factory);

        string trimmedName = controlTypeName.Trim();
        IDisposable nativeSub = Native.NoopDisposable.Instance;
        lock (_gate)
        {
            if (_factories.ContainsKey(trimmedName))
            {
                throw new InvalidOperationException($"Custom UI control type '{trimmedName}' is already registered.");
            }

            if (_bridge is not null)
            {
                nativeSub = _bridge.RegisterNativeCustomUiControlKind(
                    trimmedName,
                    handle => HandleNativeCreated(trimmedName, factory, handle),
                    HandleNativePropertyChanged,
                    HandleNativeDestroyed);
            }

            _factories[trimmedName] = (factory, nativeSub);
        }

        return new Native.ActionDisposable(() =>
        {
            IDisposable? toDispose = null;
            LiveNativeCustomInstance[] orphaned;
            lock (_gate)
            {
                if (_factories.TryGetValue(trimmedName, out var entry))
                {
                    toDispose = entry.NativeSub;
                    _factories.Remove(trimmedName);
                }

                orphaned = [.. _liveNativeInstances.Values.Where(i => string.Equals(i.ControlTypeName, trimmedName, StringComparison.OrdinalIgnoreCase))];
                foreach (LiveNativeCustomInstance inst in orphaned)
                {
                    _liveNativeInstances.Remove(inst.HostNode.NativeControlHandle);
                }
            }

            foreach (LiveNativeCustomInstance inst in orphaned)
            {
                try { inst.Behavior.OnDestroy(); }
                catch { }
            }

            toDispose?.Dispose();
        });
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

        Func<ICustomUiControl>? factory;
        lock (_gate)
        {
            factory = _factories.TryGetValue(controlTypeName.Trim(), out var entry) ? entry.Factory : null;
        }

        return factory?.Invoke();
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
            try { inst.Behavior.OnFrame(deltaSeconds); }
            catch { }
        }
    }

    private void HandleNativeCreated(string controlTypeName, Func<ICustomUiControl> factory, nint nativeHandle)
    {
        if (nativeHandle == nint.Zero)
        {
            return;
        }

        ICustomUiControl behavior;
        try
        {
            behavior = factory();
        }
        catch
        {
            return;
        }

        string id = _bridge?.GetNativeUiId(nativeHandle) ?? string.Empty;
        var hostNode = new UiControlNode(id, controlTypeName, null, behavior)
        {
            NativeBridge = _bridge,
            NativeControlHandle = nativeHandle,
            IsNativeStockControl = true,
        };

        lock (_gate)
        {
            _liveNativeInstances[nativeHandle] = new LiveNativeCustomInstance(controlTypeName, hostNode, behavior);
        }

        try { behavior.OnInitialize(hostNode); }
        catch { }
    }

    private void HandleNativePropertyChanged(nint nativeHandle, string propertyName, string value)
    {
        LiveNativeCustomInstance? inst;
        lock (_gate)
        {
            _liveNativeInstances.TryGetValue(nativeHandle, out inst);
        }

        if (inst is null)
        {
            return;
        }

        try
        {
            inst.HostNode.SetProperty(propertyName, value);
        }
        catch
        {
            try { inst.Behavior.OnPropertyChanged(propertyName, value); }
            catch { }
        }
    }

    private void HandleNativeDestroyed(nint nativeHandle)
    {
        LiveNativeCustomInstance? inst;
        lock (_gate)
        {
            if (!_liveNativeInstances.Remove(nativeHandle, out inst))
            {
                return;
            }
        }

        try { inst.Behavior.OnDestroy(); }
        catch { }
    }
}

/// <summary>Base managed representation of a control inside a loaded <c>.ui</c> tree.</summary>
public class UiControlNode : IUiControl
{
    private readonly List<UiControlNode> _children = [];
    private readonly List<IDisposable> _nodeNativeSubscriptions = [];
    private readonly Dictionary<string, string> _properties = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICustomUiControl? _customBehavior;
    private string _text = string.Empty;
    private bool _visible = true;
    private bool _enabled = true;
    private UiRect _rect;
    private bool _destroyed;
    private bool _customDestroyed;

    internal nint NativeControlHandle { get; set; }
    internal Native.INativeBridge? NativeBridge { get; set; }
    internal UiWindowNode? OwningWindow { get; set; }
    internal UiService? OwningUiService { get; set; }
    internal bool IsNativeStockControl { get; set; }
    internal bool IsDestroyed => _destroyed;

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
            _visible = value;
            _properties["visible"] = value ? "true" : "false";
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                NativeBridge.SetNativeUiVisible(NativeControlHandle, value);
            }

            _customBehavior?.OnPropertyChanged("visible", _properties["visible"]);
        }
    }

    /// <inheritdoc/>
    public virtual string Text
    {
        get
        {
            ThrowIfDestroyed();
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

            _customBehavior?.OnPropertyChanged("text", _text);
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
            _enabled = value;
            _properties["enabled"] = value ? "true" : "false";
            if (NativeControlHandle != nint.Zero && NativeBridge is not null)
            {
                NativeBridge.SetNativeUiEnabled(NativeControlHandle, value);
            }

            _customBehavior?.OnPropertyChanged("enabled", _properties["enabled"]);
        }
    }

    /// <inheritdoc/>
    public void SetPosition(float x, float y)
    {
        ThrowIfDestroyed();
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
        _rect = _rect with { Height = height };
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiHeight(NativeControlHandle, height);
        }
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

        _customBehavior?.OnPropertyChanged(name, value);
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

    internal static bool SupportsNativeButtonCaption(string controlType) =>
        string.Equals(controlType, "Button", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(controlType, "GreenButton", StringComparison.OrdinalIgnoreCase);

    internal static bool IsClickableButtonControl(string controlType) =>
        SupportsNativeButtonCaption(controlType) ||
        string.Equals(controlType, "BasicButton", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(controlType, "ImageButton", StringComparison.OrdinalIgnoreCase);

    internal bool IsEffectivelyVisible()
    {
        UiControlNode? cur = this;
        while (cur is not null)
        {
            if (cur._destroyed || !cur._visible)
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
        UiWindowNode? owner = (this as UiWindowNode) ?? OwningWindow;
        if (owner is not null)
        {
            AssignOwningWindowRecursive(child, owner);
        }

        _children.Add(child);
    }

    private static void AssignOwningWindowRecursive(UiControlNode node, UiWindowNode owner)
    {
        if (node is UiWindowNode)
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
        UiWindowNode? owner = (this as UiWindowNode) ?? OwningWindow;
        if (owner is not null)
        {
            AssignOwningWindowRecursive(node, owner);
        }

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
        if (NativeControlHandle != nint.Zero && node.NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.RemoveNativeUiChild(NativeControlHandle, node.NativeControlHandle);
        }

        node.Parent = null;
        UiWindowNode? owner = (this as UiWindowNode) ?? OwningWindow;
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

    internal void InitializeCustomRecursive()
    {
        _customBehavior?.OnInitialize(this);
        foreach (UiControlNode child in _children.ToArray())
        {
            child.InitializeCustomRecursive();
        }
    }

    internal void TickCustomRecursive(float deltaSeconds)
    {
        _customBehavior?.OnFrame(deltaSeconds);
        foreach (UiControlNode child in _children.ToArray())
        {
            child.TickCustomRecursive(deltaSeconds);
        }
    }

    internal void DestroyCustomRecursive()
    {
        foreach (UiControlNode child in _children.ToArray())
        {
            child.DestroyCustomRecursive();
        }

        if (!_customDestroyed)
        {
            _customDestroyed = true;
            _customBehavior?.OnDestroy();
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

    /// <inheritdoc/>
    public bool SetNativeTooltip(string? poeMarkup, NativeTooltipAnchor anchor = NativeTooltipAnchor.Above, float maxWidth = 0f)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle == nint.Zero || NativeBridge is null)
        {
            return false;
        }

        return NativeBridge.SetNativeUiTextTooltip(NativeControlHandle, poeMarkup, anchor, maxWidth);
    }

    /// <inheritdoc/>
    public bool SetNativeHeaderTooltip(
        string title,
        string? bodyMarkup,
        NativeTooltipHeaderStyle style = NativeTooltipHeaderStyle.Passive,
        NativeTooltipAnchor anchor = NativeTooltipAnchor.Above,
        float maxWidth = 460f)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle == nint.Zero || NativeBridge is null)
        {
            return false;
        }

        return NativeBridge.SetNativeUiHeaderTooltip(NativeControlHandle, title, bodyMarkup, style, anchor, maxWidth);
    }

    /// <inheritdoc/>
    public bool SetNativeItemTooltip(uint inventoryId, uint itemId, NativeTooltipAnchor anchor = NativeTooltipAnchor.Above)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle == nint.Zero || NativeBridge is null)
        {
            return false;
        }

        return NativeBridge.SetNativeUiItemTooltip(NativeControlHandle, inventoryId, itemId, anchor);
    }

    /// <inheritdoc/>
    public bool ClearNativeTooltip(NativeTooltipAnchor anchor = NativeTooltipAnchor.Above)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle == nint.Zero || NativeBridge is null)
        {
            return false;
        }

        return NativeBridge.ClearNativeUiTooltip(NativeControlHandle, anchor);
    }
}

/// <summary>Managed <see cref="IButton"/> implementation.</summary>
public sealed class UiButtonNode(string id, UiControlNode? parent, string controlType = "Button")
    : UiControlNode(id, controlType, parent), IButton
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

    /// <inheritdoc/>
    public bool SetFlashing(bool enabled)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle == nint.Zero || NativeBridge is null)
        {
            return false;
        }

        return NativeBridge.SetNativeUiButtonFlashing(NativeControlHandle, enabled);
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
    public void SetForegroundColorRgba(uint rgba)
    {
        ThrowIfDestroyed();
        if (NativeControlHandle != nint.Zero && NativeBridge is not null)
        {
            NativeBridge.SetNativeUiLabelColor(NativeControlHandle, rgba);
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

    /// <inheritdoc/>
    public int MaxLength { get; set; }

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
    private bool _isDraggable;
    private IUiControl? _dragHandle;
    private bool _isDragging;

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

    internal long ZOrderSequence { get; set; }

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
        _isDragging = false;
        OwningUiService?.NotifyWindowDraggabilityChanged(this, enabled: false);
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
    public bool IsDraggable
    {
        get => _isDraggable;
        set
        {
            if (_isDraggable == value)
            {
                return;
            }

            _isDraggable = value;
            if (!value)
            {
                _isDragging = false;
            }

            OwningUiService?.NotifyWindowDraggabilityChanged(this, value && IsOpen && !IsDestroyed);
        }
    }

    /// <inheritdoc/>
    public IUiControl? DragHandle
    {
        get => _dragHandle;
        set => _dragHandle = value;
    }

    /// <inheritdoc/>
    public bool IsDragging
    {
        get => _isDragging;
        internal set => _isDragging = value;
    }

    /// <inheritdoc/>
    public void SetDraggable(bool enabled, IUiControl? dragHandle = null)
    {
        _dragHandle = dragHandle;
        IsDraggable = enabled;
    }

    /// <inheritdoc/>
    public bool BringToFront()
    {
        ThrowIfDestroyed();
        if (!IsOpen)
        {
            return false;
        }

        return OwningUiService?.BringWindowToFront(this) ?? false;
    }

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
        _isDragging = false;
        OwningUiService?.NotifyWindowDraggabilityChanged(this, enabled: false);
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
    private const float DefaultDragTitleBarHeight = 44f;

    private sealed class ActiveWindowDrag
    {
        public required UiWindowNode Window { get; init; }
        public required float OffsetX { get; init; }
        public required float OffsetY { get; init; }
        public required float InitialWidth { get; init; }
        public required float InitialHeight { get; init; }
        public float CurrentUiX { get; set; }
        public float CurrentUiY { get; set; }
        public float LastAppliedX { get; set; }
        public float LastAppliedY { get; set; }
        public (int X, int Y) LastMousePixels { get; set; }
    }

    private readonly IFileOverlayService _files;
    private readonly UiControlRegistry _controlRegistry;
    private readonly Native.INativeBridge? _bridge;
    private readonly Dictionary<string, UiWindowNode> _windows = new(StringComparer.OrdinalIgnoreCase);
    // Windows created with CreateWindowInto under the InGameUI, with that InGameUI: the game frees them with it.
    private readonly Dictionary<UiWindowNode, nint> _inGameUiWindows = [];
    // Windows mounted with CreateWindowInto and no id: not in _windows, tracked only so the ctl /ui route can reach them.
    // Strong on purpose: often nothing else roots a mounted panel (wrappers are not cached). Freed on Close/Destroy/unload.
    private readonly List<UiWindowNode> _unnamedEmbeddedWindows = [];
    private readonly HashSet<UiWindowNode> _draggableWindows = [];
    private readonly HashSet<string> _compactSocketsOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private TooltipService? _tooltips;
    private InputService? _input;
    private CameraService? _camera;
    private IDisposable? _dragMouseSub;
    private ActiveWindowDrag? _activeDrag;
    private long _nextDynamicControlId;
    private long _zOrderGeneration;

    internal event Action<string>? WindowTreeInvalidated;
    internal event Action<string, string>? ControlSubtreeRemoved;

    internal long ZOrderGeneration => Volatile.Read(ref _zOrderGeneration);

    private long NextZOrderSequence() => Interlocked.Increment(ref _zOrderGeneration);

    /// <summary>Creates a new <see cref="UiService"/>.</summary>
    public UiService(IFileOverlayService files, UiControlRegistry controlRegistry, Native.INativeBridge? bridge = null)
    {
        _files = files;
        _controlRegistry = controlRegistry;
        _bridge = bridge;
    }

    internal void AttachPhase4Services(TooltipService? tooltips, InputService? input, CameraService? camera = null)
    {
        if (!ReferenceEquals(_input, input))
        {
            DetachDragInputSubscription();
        }

        _tooltips = tooltips;
        _input = input;
        _camera = camera;
        SyncDragInputSubscription();
    }

    internal void DisposeDragSubscriptions()
    {
        EndActiveDrag();
        DetachDragInputSubscription();
        lock (_gate)
        {
            _draggableWindows.Clear();
        }
    }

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

        var window = new UiWindowNode(resolvedId, virtualPath, ReloadInternal, CloseInternal, OnControlSubtreeRemoved)
        {
            OwningUiService = this,
            ZOrderSequence = NextZOrderSequence(),
        };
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

        window.InitializeCustomRecursive();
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

        var window = new UiWindowNode(resolvedId, virtualPath, ReloadInternal, CloseInternal, OnControlSubtreeRemoved, isEmbeddedChildWindow: true)
        {
            OwningUiService = this,
            ZOrderSequence = NextZOrderSequence(),
        };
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

        window.InitializeCustomRecursive();
        return window;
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

        if (node is UiButtonNode btn)
        {
            IDisposable sub = _bridge.SubscribeNativeUiClick(node.NativeControlHandle, btn.Click);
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

    /// <summary>Advances per-frame callbacks on all custom UI controls in open windows and native parser instances.</summary>
    public void TickCustomControls(float deltaSeconds)
    {
        TickWindowDragging();

        UiWindowNode[]? snapshot = null;
        lock (_gate)
        {
            // Every frame: no copy when no window is open (the usual case).
            if (_windows.Count > 0)
            {
                snapshot = [.. _windows.Values];
            }
        }

        if (snapshot is not null)
        {
            foreach (UiWindowNode win in snapshot)
            {
                if (win.IsOpen)
                {
                    win.TickCustomRecursive(deltaSeconds);
                }
            }
        }

        _controlRegistry.TickNativeInstances(deltaSeconds);
    }

    internal bool BringWindowToFront(UiWindowNode window)
    {
        if (window.IsDestroyed || !window.IsOpen)
        {
            return false;
        }

        window.ZOrderSequence = NextZOrderSequence();

        if (window.Parent is UiControlNode managedParent && !managedParent.IsDestroyed)
        {
            List<UiControlNode> list = managedParent.MutableChildren;
            int idx = list.IndexOf(window);
            if (idx >= 0 && idx < list.Count - 1)
            {
                list.RemoveAt(idx);
                list.Add(window);
            }
        }

        if (window.NativeControlHandle != nint.Zero && _bridge is not null)
        {
            nint nativeParent = _bridge.GetNativeUiParent(window.NativeControlHandle);
            if (nativeParent == nint.Zero && window.Parent is { NativeControlHandle: not 0 } p)
            {
                nativeParent = p.NativeControlHandle;
            }

            if (nativeParent == nint.Zero)
            {
                nativeParent = _bridge.GetNativeUiRoot();
            }

            if (nativeParent == nint.Zero)
            {
                return false;
            }

            IReadOnlyList<nint> siblings = _bridge.GetNativeUiChildren(nativeParent);
            if (siblings.Count > 0 && siblings[^1] == window.NativeControlHandle)
            {
                return true;
            }

            return _bridge.AddNativeUiChild(nativeParent, window.NativeControlHandle, -1);
        }

        return true;
    }

    internal void NotifyWindowDraggabilityChanged(UiWindowNode window, bool enabled)
    {
        bool cancelDrag;
        lock (_gate)
        {
            if (enabled)
            {
                _draggableWindows.Add(window);
                cancelDrag = false;
            }
            else
            {
                _draggableWindows.Remove(window);
                cancelDrag = _activeDrag is { Window: var active } && ReferenceEquals(active, window);
            }
        }

        if (cancelDrag)
        {
            EndActiveDrag();
        }

        SyncDragInputSubscription();
    }

    private void SyncDragInputSubscription()
    {
        bool want;
        lock (_gate)
        {
            want = _input is not null && _draggableWindows.Count > 0;
        }

        if (want && _dragMouseSub is null && _input is not null)
        {
            _dragMouseSub = _input.OnMouse(HandleDragMouse, priority: -100, allowWhenTextInputFocused: true);
            _input.SuppressedMouseUp += HandleDragSuppressedMouseUp;
        }
        else if (!want && _dragMouseSub is not null)
        {
            DetachDragInputSubscription();
        }
    }

    private void DetachDragInputSubscription()
    {
        IDisposable? sub = Interlocked.Exchange(ref _dragMouseSub, null);
        if (sub is not null)
        {
            sub.Dispose();
        }

        if (_input is not null)
        {
            _input.SuppressedMouseUp -= HandleDragSuppressedMouseUp;
        }
    }

    private void HandleDragSuppressedMouseUp(MouseButton button)
    {
        if (button == MouseButton.Left)
        {
            EndActiveDrag();
        }
    }

    private void EndActiveDrag()
    {
        ActiveWindowDrag? prev;
        lock (_gate)
        {
            prev = _activeDrag;
            _activeDrag = null;
        }

        if (prev is not null)
        {
            prev.Window.IsDragging = false;
        }
    }

    private void HandleDragMouse(MouseEventArgs args)
    {
        if (args.Kind == InputEventKind.Move)
        {
            ActiveWindowDrag? active;
            lock (_gate)
            {
                active = _activeDrag;
            }

            if (active is not null)
            {
                (float uiX, float uiY) = ClientPixelsToVirtualUi(args.X, args.Y);
                active.CurrentUiX = uiX;
                active.CurrentUiY = uiY;
                active.LastMousePixels = (args.X, args.Y);
            }

            return;
        }

        if (args.Kind == InputEventKind.Up && args.Button == MouseButton.Left)
        {
            EndActiveDrag();
            return;
        }

        if (args.Kind != InputEventKind.Down || args.Button != MouseButton.Left || args.Handled)
        {
            return;
        }

        UiWindowNode[] candidates;
        lock (_gate)
        {
            if (_draggableWindows.Count == 0)
            {
                return;
            }

            var all = new HashSet<UiWindowNode>();
            foreach (UiWindowNode w in _windows.Values)
            {
                all.Add(w);
            }

            foreach (UiWindowNode w in _unnamedEmbeddedWindows)
            {
                all.Add(w);
            }

            foreach (UiWindowNode w in _draggableWindows)
            {
                all.Add(w);
            }

            candidates = [.. all];
        }

        (float cursorUiX, float cursorUiY) = ClientPixelsToVirtualUi(args.X, args.Y);

        // Sort topmost-first: compare native sibling index when sharing a parent, otherwise ZOrderSequence descending.
        List<(UiWindowNode Window, UiRect Rect, int NativeOrder)> ordered = [];
        Dictionary<nint, Dictionary<nint, int>>? siblingOrderCache = null;

        foreach (UiWindowNode win in candidates)
        {
            if (!win.IsOpen || win.IsDestroyed || !win.Visible || IsTooltipOverlayWindow(win))
            {
                continue;
            }

            UiRect winRect = win.Rect;
            if (winRect.Width <= 0f || winRect.Height <= 0f)
            {
                continue;
            }

            int nativeOrder = -1;
            if (win.NativeControlHandle != nint.Zero && _bridge is not null)
            {
                nint parent = _bridge.GetNativeUiParent(win.NativeControlHandle);
                if (parent != nint.Zero)
                {
                    siblingOrderCache ??= [];
                    if (!siblingOrderCache.TryGetValue(parent, out Dictionary<nint, int>? map))
                    {
                        map = [];
                        IReadOnlyList<nint> kids = _bridge.GetNativeUiChildren(parent);
                        for (int i = 0; i < kids.Count; i++)
                        {
                            map[kids[i]] = i;
                        }

                        siblingOrderCache[parent] = map;
                    }

                    if (map.TryGetValue(win.NativeControlHandle, out int idx))
                    {
                        nativeOrder = idx;
                    }
                }
            }

            ordered.Add((win, winRect, nativeOrder));
        }

        if (ordered.Count == 0)
        {
            return;
        }

        ordered.Sort((a, b) =>
        {
            if (a.NativeOrder >= 0 && b.NativeOrder >= 0 && a.NativeOrder != b.NativeOrder)
            {
                return b.NativeOrder.CompareTo(a.NativeOrder);
            }

            return b.Window.ZOrderSequence.CompareTo(a.Window.ZOrderSequence);
        });

        foreach ((UiWindowNode win, UiRect winRect, _) in ordered)
        {
            bool insideWindow = RectContains(winRect, cursorUiX, cursorUiY);
            UiRect dragRect = default;
            bool hasDragRect = false;

            if (win.IsDraggable)
            {
                if (win.DragHandle is { } handle)
                {
                    if (handle is UiControlNode hn && !hn.IsDestroyed && handle.Visible)
                    {
                        dragRect = handle.Rect;
                        hasDragRect = dragRect.Width > 0f && dragRect.Height > 0f;
                    }
                }
                else
                {
                    float barH = MathF.Min(DefaultDragTitleBarHeight, winRect.Height);
                    dragRect = new UiRect(winRect.X, winRect.Y, winRect.Width, barH);
                    hasDragRect = dragRect.Width > 0f && dragRect.Height > 0f;
                }
            }

            bool insideDrag = hasDragRect && RectContains(dragRect, cursorUiX, cursorUiY);
            if (!insideWindow && !insideDrag)
            {
                continue;
            }

            // The topmost window under the cursor owns this click.
            if (!win.IsDraggable || !insideDrag)
            {
                return;
            }

            if (IsPointOverInteractiveChild(win, win.DragHandle, cursorUiX, cursorUiY))
            {
                return;
            }

            var drag = new ActiveWindowDrag
            {
                Window = win,
                OffsetX = cursorUiX - winRect.X,
                OffsetY = cursorUiY - winRect.Y,
                InitialWidth = winRect.Width,
                InitialHeight = winRect.Height,
                CurrentUiX = cursorUiX,
                CurrentUiY = cursorUiY,
                LastAppliedX = winRect.X,
                LastAppliedY = winRect.Y,
                LastMousePixels = (args.X, args.Y),
            };

            lock (_gate)
            {
                _activeDrag = drag;
            }

            win.IsDragging = true;
            BringWindowToFront(win);
            args.Handled = true;
            return;
        }
    }

    private void TickWindowDragging()
    {
        ActiveWindowDrag? drag;
        lock (_gate)
        {
            drag = _activeDrag;
        }

        if (drag is null)
        {
            return;
        }

        UiWindowNode win = drag.Window;
        if (!win.IsOpen || win.IsDestroyed || !win.Visible || !win.IsDraggable ||
            (_input is not null && !_input.IsMouseButtonDown(MouseButton.Left)))
        {
            EndActiveDrag();
            return;
        }

        if (_input is not null && _input.HasObservedMousePosition)
        {
            (int mx, int my) = _input.MousePosition;
            if ((mx, my) != drag.LastMousePixels)
            {
                (float uiX, float uiY) = ClientPixelsToVirtualUi(mx, my);
                drag.CurrentUiX = uiX;
                drag.CurrentUiY = uiY;
                drag.LastMousePixels = (mx, my);
            }
        }

        UiRect currentRect = win.Rect;
        float winW = currentRect.Width > 0f ? currentRect.Width : drag.InitialWidth;
        float winH = currentRect.Height > 0f ? currentRect.Height : drag.InitialHeight;

        float virtualWidth = GetVirtualUiWidth();
        float maxX = MathF.Max(0f, virtualWidth - winW);
        float maxY = MathF.Max(0f, CameraState.VirtualUiHeight - winH);
        float targetX = Math.Clamp(drag.CurrentUiX - drag.OffsetX, 0f, maxX);
        float targetY = Math.Clamp(drag.CurrentUiY - drag.OffsetY, 0f, maxY);

        if (MathF.Abs(targetX - drag.LastAppliedX) < 0.5f && MathF.Abs(targetY - drag.LastAppliedY) < 0.5f)
        {
            return;
        }

        ((IUiControl)win).MoveTo(targetX, targetY);
        drag.LastAppliedX = targetX;
        drag.LastAppliedY = targetY;
    }

    private bool IsPointOverInteractiveChild(UiWindowNode window, IUiControl? dragHandle, float uiX, float uiY)
    {
        if (HasInteractiveManagedDescendantAt(window, dragHandle, uiX, uiY))
        {
            return true;
        }

        if (_bridge is not null && window.NativeControlHandle != nint.Zero)
        {
            nint hovered = _bridge.GetHoveredControlHandle();
            nint dragHandleNative = dragHandle?.NativeHandle ?? nint.Zero;
            if (hovered != nint.Zero && hovered != window.NativeControlHandle && hovered != dragHandleNative)
            {
                UiControlKind kind = _bridge.ClassifyNativeUiControl(hovered);
                if (kind is UiControlKind.Button or UiControlKind.TextBox or UiControlKind.CheckBox
                    or UiControlKind.ComboBox or UiControlKind.TabContainer or UiControlKind.ListBox or UiControlKind.ScrollBar)
                {
                    if (IsNativeDescendantOf(hovered, window.NativeControlHandle))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasInteractiveManagedDescendantAt(UiControlNode parent, IUiControl? dragHandle, float uiX, float uiY)
    {
        foreach (UiControlNode child in parent.MutableChildren)
        {
            if (child.IsDestroyed || !child.Visible)
            {
                continue;
            }

            if (!ReferenceEquals(child, dragHandle) && IsInteractiveControl(child) && child.IsEnabled)
            {
                UiRect r = child.Rect;
                if (r.Width > 0f && r.Height > 0f && RectContains(r, uiX, uiY))
                {
                    return true;
                }
            }

            if (child.MutableChildren.Count > 0 && HasInteractiveManagedDescendantAt(child, dragHandle, uiX, uiY))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInteractiveControl(UiControlNode node) =>
        node is IButton or ITextBox or ICheckBox or IComboBox or ITabContainer or IListBox
        || UiControlNode.IsClickableButtonControl(node.ControlType);

    private bool IsNativeDescendantOf(nint control, nint ancestor)
    {
        if (_bridge is null || control == nint.Zero || ancestor == nint.Zero)
        {
            return false;
        }

        nint cur = control;
        for (int depth = 0; depth < 16 && cur != nint.Zero; depth++)
        {
            if (cur == ancestor)
            {
                return true;
            }

            cur = _bridge.GetNativeUiParent(cur);
        }

        return false;
    }

    private static bool IsTooltipOverlayWindow(UiWindowNode win) =>
        string.Equals(win.Id, "nativemods_custom_tooltip", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(win.Id, "nativemods_simple_tooltip", StringComparison.OrdinalIgnoreCase);

    private static bool RectContains(UiRect rect, float x, float y) =>
        x >= rect.X && x <= rect.X + rect.Width && y >= rect.Y && y <= rect.Y + rect.Height;

    private (float UiX, float UiY) ClientPixelsToVirtualUi(int clientX, int clientY)
    {
        if (_camera is not null)
        {
            CameraState state = _camera.GetState();
            if (state.ViewportHeight > 0f && state.TryClientPixelsToVirtualUi(clientX, clientY, out float uiX, out float uiY))
            {
                return (uiX, uiY);
            }
        }

        if (_bridge is not null)
        {
            OverlayState ov = _bridge.OverlayGetState();
            if (ov.DisplayHeight > 0)
            {
                return UiCoordinates.ClientPixelsToVirtualUi(clientX, clientY, ov.DisplayHeight);
            }
        }

        return (clientX, clientY);
    }

    private float GetVirtualUiWidth()
    {
        if (_camera is not null)
        {
            CameraState cam = _camera.GetState();
            if (cam is { ViewportWidth: > 0f, ViewportHeight: > 0f })
            {
                return CameraState.VirtualUiHeight * (cam.ViewportWidth / cam.ViewportHeight);
            }
        }

        if (_bridge is not null)
        {
            OverlayState ov = _bridge.OverlayGetState();
            if (ov is { DisplayWidth: > 0, DisplayHeight: > 0 })
            {
                return CameraState.VirtualUiHeight * ((float)ov.DisplayWidth / ov.DisplayHeight);
            }
        }

        return CameraState.VirtualUiHeight * (16f / 9f);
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

        window.InitializeCustomRecursive();
    }

    private void CloseInternal(UiWindowNode window)
    {
        NotifyWindowDraggabilityChanged(window, enabled: false);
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
        NotifyWindowDraggabilityChanged(replaced, enabled: false);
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
        return new UiControlNode(string.Empty, typeName, parent, custom);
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
