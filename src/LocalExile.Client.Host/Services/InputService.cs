using System.Text.Json;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Centralized mod keybind registry persisted to <c>Client/Mods/keybinds.json</c> with conflict detection.
/// </summary>
public sealed class KeybindRegistry : IKeybindRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly Dictionary<int, string> StockPoeBareBindings = new()
    {
        [0x49] = "Inventory",          // I
        [0x43] = "Character",          // C
        [0x50] = "PassiveTree",        // P
        [0x47] = "Atlas",              // G
        [0x4B] = "Skills",             // K
        [0x4F] = "Options",            // O
        [0x4D] = "Microtransactions",  // M
        [0x55] = "WorldMap",           // U
        [0x53] = "Social",             // S
        [0x48] = "Challenges",         // H
        [0x56] = "LeagueMechanic",     // V
        [0x09] = "OverlayMap",         // Tab
        [0x20] = "ClosePanels",        // Space
        [0x31] = "Flask1",             // 1
        [0x32] = "Flask2",             // 2
        [0x33] = "Flask3",             // 3
        [0x34] = "Flask4",             // 4
        [0x35] = "Flask5",             // 5
        [0x51] = "Skill1",             // Q
        [0x57] = "Skill2",             // W
        [0x45] = "Skill3",             // E
        [0x52] = "Skill4",             // R
        [0x54] = "Skill5",             // T
    };

    private sealed class RegisteredKeybind
    {
        public required string Id { get; init; }
        public required string ModId { get; init; }
        public required string DisplayName { get; init; }
        public required KeyChord DefaultChord { get; init; }
        public KeyChord CurrentChord { get; set; }
        public required Func<bool> Callback { get; init; }
        public required bool AllowWhenTextInputFocused { get; init; }
        public required bool SuppressGameInput { get; init; }
        public required KeybindTriggerMode TriggerMode { get; init; }
        public required TimeSpan HoldDuration { get; init; }
        public required long Sequence { get; init; }

        public KeybindEntry ToSnapshot() => new(
            Id,
            ModId,
            DisplayName,
            DefaultChord,
            CurrentChord,
            AllowWhenTextInputFocused,
            SuppressGameInput)
        {
            TriggerMode = TriggerMode,
            HoldDuration = HoldDuration,
        };
    }

    private sealed class ActiveHoldState
    {
        public required string KeybindId { get; init; }
        public required KeyChord Chord { get; init; }
        public float ElapsedSeconds { get; set; }
        public bool Fired { get; set; }
    }

    private readonly Dictionary<string, RegisteredKeybind> _bindings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeyChord> _persistedOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActiveHoldState> _activeHolds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<KeybindConflict> _conflicts = [];
    private readonly Lock _gate = new();
    private readonly Action<string, string, string>? _log;
    private long _nextSequence;

    /// <inheritdoc/>
    public string ConfigPath { get; }

    /// <inheritdoc/>
    public IReadOnlyList<KeybindEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _bindings.Values.OrderBy(b => b.Sequence).Select(b => b.ToSnapshot())];
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<KeybindConflict> Conflicts
    {
        get
        {
            lock (_gate)
            {
                return [.. _conflicts];
            }
        }
    }

    /// <inheritdoc/>
    public event Action<KeybindConflict>? ConflictDetected;

    /// <summary>Creates a new <see cref="KeybindRegistry"/> backed by <paramref name="configPath"/>.</summary>
    public KeybindRegistry(string? configPath = null, Action<string, string, string>? log = null)
    {
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(AppContext.BaseDirectory, "Mods", "keybinds.json")
            : Path.GetFullPath(configPath);
        _log = log;
        Reload();
    }

    /// <inheritdoc/>
    public IDisposable Register(
        string id,
        string displayName,
        KeyChord defaultChord,
        Action onTriggered,
        bool allowWhenTextInputFocused = false,
        bool suppressGameInput = false) =>
        RegisterForMod("host", id, displayName, defaultChord, onTriggered, allowWhenTextInputFocused, suppressGameInput);

    /// <inheritdoc/>
    public IDisposable Register(
        string id,
        string displayName,
        KeyChord defaultChord,
        Func<bool> onTriggered,
        bool allowWhenTextInputFocused = false) =>
        RegisterForMod("host", id, displayName, defaultChord, onTriggered, KeybindTriggerMode.Press, TimeSpan.Zero, allowWhenTextInputFocused);

    /// <inheritdoc/>
    public IDisposable Register(
        string id,
        string displayName,
        KeyChord defaultChord,
        Func<bool> onTriggered,
        KeybindTriggerMode triggerMode,
        TimeSpan holdDuration = default,
        bool allowWhenTextInputFocused = false) =>
        RegisterForMod("host", id, displayName, defaultChord, onTriggered, triggerMode, holdDuration, allowWhenTextInputFocused);

    internal IDisposable RegisterForMod(
        string modId,
        string id,
        string displayName,
        KeyChord defaultChord,
        Action onTriggered,
        bool allowWhenTextInputFocused = false,
        bool suppressGameInput = false)
    {
        ArgumentNullException.ThrowIfNull(onTriggered);
        return RegisterForModCore(
            modId,
            id,
            displayName,
            defaultChord,
            () =>
            {
                onTriggered();
                return suppressGameInput;
            },
            KeybindTriggerMode.Press,
            TimeSpan.Zero,
            allowWhenTextInputFocused,
            suppressGameInput);
    }

    internal IDisposable RegisterForMod(
        string modId,
        string id,
        string displayName,
        KeyChord defaultChord,
        Func<bool> onTriggered,
        KeybindTriggerMode triggerMode = KeybindTriggerMode.Press,
        TimeSpan holdDuration = default,
        bool allowWhenTextInputFocused = false)
    {
        ArgumentNullException.ThrowIfNull(onTriggered);
        return RegisterForModCore(
            modId,
            id,
            displayName,
            defaultChord,
            onTriggered,
            triggerMode,
            holdDuration,
            allowWhenTextInputFocused,
            suppressGameInput: false);
    }

    private ActionDisposable RegisterForModCore(
        string modId,
        string id,
        string displayName,
        KeyChord defaultChord,
        Func<bool> onTriggered,
        KeybindTriggerMode triggerMode,
        TimeSpan holdDuration,
        bool allowWhenTextInputFocused,
        bool suppressGameInput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentNullException.ThrowIfNull(onTriggered);

        string trimmedId = id.Trim();
        TimeSpan effectiveHold = triggerMode == KeybindTriggerMode.Hold && holdDuration <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(350)
            : holdDuration;

        List<KeybindConflict> newConflicts;
        lock (_gate)
        {
            if (_bindings.ContainsKey(trimmedId))
            {
                throw new InvalidOperationException($"Keybind '{trimmedId}' is already registered.");
            }

            KeyChord activeChord = _persistedOverrides.TryGetValue(trimmedId, out KeyChord overridden)
                ? overridden
                : defaultChord;

            var entry = new RegisteredKeybind
            {
                Id = trimmedId,
                ModId = modId,
                DisplayName = displayName,
                DefaultChord = defaultChord,
                CurrentChord = activeChord,
                Callback = onTriggered,
                AllowWhenTextInputFocused = allowWhenTextInputFocused,
                SuppressGameInput = suppressGameInput,
                TriggerMode = triggerMode,
                HoldDuration = effectiveHold,
                Sequence = Interlocked.Increment(ref _nextSequence),
            };

            _bindings[trimmedId] = entry;
            newConflicts = RebuildConflictsLocked(trimmedId);
        }

        EmitConflicts(newConflicts);
        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _activeHolds.Remove(trimmedId);
                if (_bindings.Remove(trimmedId))
                {
                    RebuildConflictsLocked(null);
                }
            }
        });
    }

    /// <inheritdoc/>
    public KeyChord? GetBinding(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_gate)
        {
            if (_bindings.TryGetValue(id.Trim(), out RegisteredKeybind? entry))
            {
                return entry.CurrentChord;
            }

            if (_persistedOverrides.TryGetValue(id.Trim(), out KeyChord persisted))
            {
                return persisted;
            }

            return null;
        }
    }

    /// <inheritdoc/>
    public bool Rebind(string id, KeyChord newChord, out IReadOnlyList<KeybindConflict> conflicts)
    {
        conflicts = [];
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        string trimmedId = id.Trim();
        List<KeybindConflict> detected;
        lock (_gate)
        {
            if (!_bindings.TryGetValue(trimmedId, out RegisteredKeybind? entry))
            {
                return false;
            }

            entry.CurrentChord = newChord;
            if (newChord == entry.DefaultChord)
            {
                _persistedOverrides.Remove(trimmedId);
            }
            else
            {
                _persistedOverrides[trimmedId] = newChord;
            }

            detected = RebuildConflictsLocked(trimmedId);
        }

        Save();
        EmitConflicts(detected);
        conflicts = detected;
        return true;
    }

    /// <inheritdoc/>
    public bool ResetBinding(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        string trimmedId = id.Trim();
        List<KeybindConflict> detected;
        lock (_gate)
        {
            if (!_bindings.TryGetValue(trimmedId, out RegisteredKeybind? entry))
            {
                return false;
            }

            entry.CurrentChord = entry.DefaultChord;
            _persistedOverrides.Remove(trimmedId);
            detected = RebuildConflictsLocked(trimmedId);
        }

        Save();
        EmitConflicts(detected);
        return true;
    }

    /// <inheritdoc/>
    public void Save()
    {
        Dictionary<string, string> serialized;
        lock (_gate)
        {
            serialized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, KeyChord> kv in _persistedOverrides.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                serialized[kv.Key] = kv.Value.ToString();
            }
        }

        string? dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(serialized, JsonOptions);
        string tempPath = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, ConfigPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    /// <inheritdoc/>
    public void Reload()
    {
        var loaded = new Dictionary<string, KeyChord>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(ConfigPath))
        {
            try
            {
                string json = File.ReadAllText(ConfigPath);
                Dictionary<string, string>? raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
                if (raw is not null)
                {
                    foreach (KeyValuePair<string, string> kv in raw)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && KeyChord.TryParse(kv.Value, out KeyChord chord))
                        {
                            loaded[kv.Key.Trim()] = chord;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _log?.Invoke("WARN", "keybinds", $"Failed to load '{ConfigPath}': {ex.Message}");
            }
        }

        List<KeybindConflict> detected;
        lock (_gate)
        {
            _persistedOverrides.Clear();
            foreach (KeyValuePair<string, KeyChord> kv in loaded)
            {
                _persistedOverrides[kv.Key] = kv.Value;
            }

            foreach (RegisteredKeybind entry in _bindings.Values)
            {
                entry.CurrentChord = _persistedOverrides.TryGetValue(entry.Id, out KeyChord overridden)
                    ? overridden
                    : entry.DefaultChord;
            }

            detected = RebuildConflictsLocked(null);
        }

        EmitConflicts(detected);
    }

    internal bool TryDispatchKeyDown(int virtualKey, KeyModifiers modifiers, bool isTextInputFocused)
    {
        var chord = KeyChord.FromKey(virtualKey, modifiers);
        BeginHoldTracking(chord, isTextInputFocused);
        return DispatchMatchingChord(chord, KeybindTriggerMode.Press, isTextInputFocused);
    }

    internal bool TryDispatchKeyUp(int virtualKey, KeyModifiers modifiers, bool isTextInputFocused)
    {
        var chord = KeyChord.FromKey(virtualKey, modifiers);
        CancelHoldTrackingForKey(virtualKey);
        return DispatchMatchingChord(chord, KeybindTriggerMode.Release, isTextInputFocused);
    }

    internal bool TryDispatchMouseDown(MouseButton button, KeyModifiers modifiers, bool isTextInputFocused)
    {
        if (button == MouseButton.None)
        {
            return false;
        }

        var chord = KeyChord.FromMouse(button, modifiers);
        BeginHoldTracking(chord, isTextInputFocused);
        return DispatchMatchingChord(chord, KeybindTriggerMode.Press, isTextInputFocused);
    }

    internal bool TryDispatchMouseUp(MouseButton button, KeyModifiers modifiers, bool isTextInputFocused)
    {
        if (button == MouseButton.None)
        {
            return false;
        }

        var chord = KeyChord.FromMouse(button, modifiers);
        CancelHoldTrackingForMouse(button);
        return DispatchMatchingChord(chord, KeybindTriggerMode.Release, isTextInputFocused);
    }

    internal bool TryDispatchMouseWheel(int wheelDelta, KeyModifiers modifiers, bool isTextInputFocused)
    {
        if (wheelDelta == 0)
        {
            return false;
        }

        MouseButton button = wheelDelta > 0 ? MouseButton.WheelUp : MouseButton.WheelDown;
        var chord = KeyChord.FromMouse(button, modifiers);
        return DispatchMatchingChord(chord, KeybindTriggerMode.Press, isTextInputFocused);
    }

    internal void TickHoldBindings(float deltaSeconds, bool isTextInputFocused)
    {
        if (deltaSeconds <= 0f)
        {
            return;
        }

        List<RegisteredKeybind>? toFire = null;
        lock (_gate)
        {
            if (_activeHolds.Count == 0)
            {
                return;
            }

            foreach (ActiveHoldState hold in _activeHolds.Values)
            {
                if (hold.Fired)
                {
                    continue;
                }

                if (!_bindings.TryGetValue(hold.KeybindId, out RegisteredKeybind? kb) ||
                    kb.TriggerMode != KeybindTriggerMode.Hold ||
                    (isTextInputFocused && !kb.AllowWhenTextInputFocused))
                {
                    continue;
                }

                hold.ElapsedSeconds += deltaSeconds;
                if (hold.ElapsedSeconds >= (float)kb.HoldDuration.TotalSeconds)
                {
                    hold.Fired = true;
                    toFire ??= [];
                    toFire.Add(kb);
                }
            }
        }

        if (toFire is null)
        {
            return;
        }

        foreach (RegisteredKeybind kb in toFire)
        {
            try
            {
                _ = kb.Callback();
            }
            catch (Exception ex)
            {
                _log?.Invoke("ERROR", kb.ModId, $"Keybind '{kb.Id}' hold callback failed: {ex.Message}");
            }
        }
    }

    private void BeginHoldTracking(KeyChord chord, bool isTextInputFocused)
    {
        if (chord.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            foreach (RegisteredKeybind kb in _bindings.Values)
            {
                if (kb.TriggerMode == KeybindTriggerMode.Hold &&
                    kb.CurrentChord == chord &&
                    (!isTextInputFocused || kb.AllowWhenTextInputFocused) &&
                    !_activeHolds.ContainsKey(kb.Id))
                {
                    _activeHolds[kb.Id] = new ActiveHoldState
                    {
                        KeybindId = kb.Id,
                        Chord = chord,
                    };
                }
            }
        }
    }

    private void CancelHoldTrackingForKey(int virtualKey)
    {
        lock (_gate)
        {
            if (_activeHolds.Count == 0)
            {
                return;
            }

            List<string>? toRemove = null;
            foreach (KeyValuePair<string, ActiveHoldState> kv in _activeHolds)
            {
                if (kv.Value.Chord.MouseButton == MouseButton.None && kv.Value.Chord.VirtualKey == virtualKey)
                {
                    toRemove ??= [];
                    toRemove.Add(kv.Key);
                }
            }

            if (toRemove is not null)
            {
                foreach (string id in toRemove)
                {
                    _activeHolds.Remove(id);
                }
            }
        }
    }

    private void CancelHoldTrackingForMouse(MouseButton button)
    {
        lock (_gate)
        {
            if (_activeHolds.Count == 0)
            {
                return;
            }

            List<string>? toRemove = null;
            foreach (KeyValuePair<string, ActiveHoldState> kv in _activeHolds)
            {
                if (kv.Value.Chord.MouseButton == button)
                {
                    toRemove ??= [];
                    toRemove.Add(kv.Key);
                }
            }

            if (toRemove is not null)
            {
                foreach (string id in toRemove)
                {
                    _activeHolds.Remove(id);
                }
            }
        }
    }

    private bool DispatchMatchingChord(KeyChord chord, KeybindTriggerMode mode, bool isTextInputFocused)
    {
        if (chord.IsEmpty)
        {
            return false;
        }

        RegisteredKeybind[] matches;
        lock (_gate)
        {
            matches = [.. _bindings.Values
                .Where(b => b.CurrentChord == chord &&
                            b.TriggerMode == mode &&
                            (!isTextInputFocused || b.AllowWhenTextInputFocused))
                .OrderBy(b => b.Sequence)];
        }

        bool suppress = false;
        foreach (RegisteredKeybind kb in matches)
        {
            try
            {
                bool callbackSuppress = kb.Callback();
                if (callbackSuppress || kb.SuppressGameInput)
                {
                    suppress = true;
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("ERROR", kb.ModId, $"Keybind '{kb.Id}' callback failed: {ex.Message}");
            }
        }

        return suppress;
    }

    private List<KeybindConflict> RebuildConflictsLocked(string? focusId)
    {
        _conflicts.Clear();
        List<KeybindConflict> focusConflicts = [];
        RegisteredKeybind[] ordered = [.. _bindings.Values.OrderBy(b => b.Sequence)];

        for (int i = 0; i < ordered.Length; i++)
        {
            if (ordered[i].CurrentChord.IsEmpty)
            {
                continue;
            }

            for (int j = i + 1; j < ordered.Length; j++)
            {
                if (ordered[i].CurrentChord == ordered[j].CurrentChord)
                {
                    bool secondIsFocus = focusId is not null && string.Equals(ordered[j].Id, focusId, StringComparison.OrdinalIgnoreCase);
                    string primary = secondIsFocus ? ordered[j].Id : ordered[i].Id;
                    string other = secondIsFocus ? ordered[i].Id : ordered[j].Id;
                    var conflict = new KeybindConflict(
                        primary,
                        other,
                        ordered[i].CurrentChord,
                        $"Keybind conflict on '{ordered[i].CurrentChord}': '{primary}' conflicts with '{other}'.");
                    _conflicts.Add(conflict);
                    if (focusId is null ||
                        string.Equals(ordered[i].Id, focusId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ordered[j].Id, focusId, StringComparison.OrdinalIgnoreCase))
                    {
                        focusConflicts.Add(conflict);
                    }
                }
            }

            // Warn on conflicts against bare stock Path of Exile bindings (no modifiers).
            KeyChord chord = ordered[i].CurrentChord;
            if (chord.MouseButton == MouseButton.None &&
                chord.Modifiers == KeyModifiers.None &&
                StockPoeBareBindings.TryGetValue(chord.VirtualKey, out string? stockAction))
            {
                var stockConflict = new KeybindConflict(
                    ordered[i].Id,
                    $"stock:{stockAction}",
                    chord,
                    $"Keybind '{ordered[i].Id}' on '{chord}' conflicts with stock Path of Exile binding '{stockAction}'.")
                {
                    IsStockConflict = true,
                };
                _conflicts.Add(stockConflict);
                if (focusId is null || string.Equals(ordered[i].Id, focusId, StringComparison.OrdinalIgnoreCase))
                {
                    focusConflicts.Add(stockConflict);
                }
            }
        }

        return focusConflicts;
    }

    private void EmitConflicts(List<KeybindConflict> conflicts)
    {
        foreach (KeybindConflict conflict in conflicts)
        {
            _log?.Invoke("WARN", "keybinds", conflict.Message);
            ConflictDetected?.Invoke(conflict);
        }
    }
}

/// <summary>
/// Low-level suppressible keyboard/mouse input service implementing <see cref="IInputService"/>.
/// Tracks suppressed mouse buttons so suppressing a button-down event (for example <c>Ctrl+Shift+RMB</c>)
/// cleanly suppresses its matching button-up event as well.
/// </summary>
public sealed class InputService : IInputService, IDisposable
{
    private sealed record KeyHandlerEntry(long Id, int Priority, bool AllowWhenTextInputFocused, Action<KeyEventArgs> Handler);
    private sealed record MouseHandlerEntry(long Id, int Priority, bool AllowWhenTextInputFocused, Action<MouseEventArgs> Handler);
    private sealed record CharHandlerEntry(long Id, int Priority, bool AllowWhenTextInputFocused, Action<CharEventArgs> Handler);

    private readonly INativeBridge _bridge;
    private readonly KeybindRegistry _keybinds;
    private readonly List<KeyHandlerEntry> _keyHandlers = [];
    private readonly List<MouseHandlerEntry> _mouseHandlers = [];
    private readonly List<CharHandlerEntry> _charHandlers = [];
    private readonly HashSet<int> _pressedKeys = [];
    private readonly HashSet<int> _suppressedKeys = [];
    private readonly HashSet<MouseButton> _pressedMouseButtons = [];
    private readonly HashSet<MouseButton> _suppressedMouseButtons = [];
    private readonly Lock _gate = new();
    private readonly IDisposable _keySub;
    private readonly IDisposable _mouseSub;
    private readonly IDisposable _charSub;
    private long _nextHandlerId;
    private KeyModifiers _activeModifiers;
    private (int X, int Y) _mousePosition;
    private bool _hasObservedMousePosition;
    private bool _disposed;

    internal event Action<MouseButton>? SuppressedMouseUp;

    /// <summary>Creates a new <see cref="InputService"/>.</summary>
    public InputService(INativeBridge bridge, KeybindRegistry keybinds)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _keybinds = keybinds ?? throw new ArgumentNullException(nameof(keybinds));
        _keySub = _bridge.RegisterKeyCallback(HandleNativeKey);
        _mouseSub = _bridge.RegisterMouseCallback(HandleNativeMouse);
        _charSub = _bridge.RegisterCharCallback(HandleNativeChar);
    }

    /// <inheritdoc/>
    public bool IsTextInputFocused => _bridge.IsTextInputFocused();

    /// <inheritdoc/>
    public KeyModifiers ActiveModifiers => _activeModifiers;

    /// <inheritdoc/>
    public (int X, int Y) MousePosition => _mousePosition;

    internal bool HasObservedMousePosition => Volatile.Read(ref _hasObservedMousePosition);

    /// <inheritdoc/>
    public IKeybindRegistry Keybinds => _keybinds;

    /// <summary>Concrete <see cref="KeybindRegistry"/> instance.</summary>
    public KeybindRegistry KeybindRegistry => _keybinds;

    /// <inheritdoc/>
    public bool IsKeyDown(int virtualKey)
    {
        lock (_gate)
        {
            return _pressedKeys.Contains(virtualKey);
        }
    }

    /// <inheritdoc/>
    public bool IsMouseButtonDown(MouseButton button)
    {
        lock (_gate)
        {
            return _pressedMouseButtons.Contains(button);
        }
    }

    /// <inheritdoc/>
    public IDisposable OnKey(Action<KeyEventArgs> handler, int priority = 0, bool allowWhenTextInputFocused = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        long id = Interlocked.Increment(ref _nextHandlerId);
        var entry = new KeyHandlerEntry(id, priority, allowWhenTextInputFocused, handler);
        lock (_gate)
        {
            _keyHandlers.Add(entry);
            _keySnapshot = [.. _keyHandlers.OrderBy(h => h.Priority).ThenBy(h => h.Id)];
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _keyHandlers.RemoveAll(e => e.Id == id);
                _keySnapshot = [.. _keyHandlers.OrderBy(h => h.Priority).ThenBy(h => h.Id)];
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable OnMouse(Action<MouseEventArgs> handler, int priority = 0, bool allowWhenTextInputFocused = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        long id = Interlocked.Increment(ref _nextHandlerId);
        var entry = new MouseHandlerEntry(id, priority, allowWhenTextInputFocused, handler);
        lock (_gate)
        {
            _mouseHandlers.Add(entry);
            _mouseSnapshot = [.. _mouseHandlers.OrderBy(h => h.Priority).ThenBy(h => h.Id)];
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _mouseHandlers.RemoveAll(e => e.Id == id);
                _mouseSnapshot = [.. _mouseHandlers.OrderBy(h => h.Priority).ThenBy(h => h.Id)];
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable OnChar(Action<CharEventArgs> handler, int priority = 0, bool allowWhenTextInputFocused = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        long id = Interlocked.Increment(ref _nextHandlerId);
        var entry = new CharHandlerEntry(id, priority, allowWhenTextInputFocused, handler);
        lock (_gate)
        {
            _charHandlers.Add(entry);
            _charSnapshot = [.. _charHandlers.OrderBy(h => h.Priority).ThenBy(h => h.Id)];
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _charHandlers.RemoveAll(e => e.Id == id);
                _charSnapshot = [.. _charHandlers.OrderBy(h => h.Priority).ThenBy(h => h.Id)];
            }
        });
    }

    /// <summary>Advances hold-mode keybind timers on the game thread.</summary>
    internal void Tick(float deltaSeconds)
    {
        if (_disposed)
        {
            return;
        }

        _keybinds.TickHoldBindings(deltaSeconds, IsTextInputFocused);
    }

    // Sorted copies rebuilt on subscribe/unsubscribe so input events (every mouse move) neither sort nor allocate.
    private KeyHandlerEntry[] _keySnapshot = [];
    private MouseHandlerEntry[] _mouseSnapshot = [];
    private CharHandlerEntry[] _charSnapshot = [];

    private bool HandleNativeKey(KeyEventArgs args)
    {
        if (_disposed)
        {
            return false;
        }

        _activeModifiers = args.Modifiers;
        bool textFocused = args.IsTextInputFocused || _bridge.IsTextInputFocused();

        lock (_gate)
        {
            if (args.IsDown)
            {
                _pressedKeys.Add(args.VirtualKey);
            }
            else
            {
                _pressedKeys.Remove(args.VirtualKey);
            }
        }

        // KeyDown -> KeyUp suppression parity: if the matching KeyDown was suppressed, suppress KeyUp as well
        // so PoE never observes an unmatched WM_KEYUP.
        if (!args.IsDown)
        {
            bool wasSuppressed;
            lock (_gate)
            {
                wasSuppressed = _suppressedKeys.Remove(args.VirtualKey);
            }

            if (wasSuppressed)
            {
                _keybinds.TryDispatchKeyUp(args.VirtualKey, args.Modifiers, textFocused);
                args.Handled = true;
                return true;
            }
        }

        KeyHandlerEntry[] snapshot = Volatile.Read(ref _keySnapshot);

        foreach (KeyHandlerEntry entry in snapshot)
        {
            if (textFocused && !entry.AllowWhenTextInputFocused)
            {
                continue;
            }

            try
            {
                entry.Handler(args);
            }
            catch
            {
                // Fail-open on unhandled handler exception.
            }
        }

        if (!args.Handled)
        {
            if (args.IsDown && !args.IsRepeat)
            {
                if (_keybinds.TryDispatchKeyDown(args.VirtualKey, args.Modifiers, textFocused))
                {
                    args.Handled = true;
                }
            }
            else if (!args.IsDown)
            {
                if (_keybinds.TryDispatchKeyUp(args.VirtualKey, args.Modifiers, textFocused))
                {
                    args.Handled = true;
                }
            }
        }

        if (args.Handled && args.IsDown)
        {
            lock (_gate)
            {
                _suppressedKeys.Add(args.VirtualKey);
            }
        }

        return args.Handled;
    }

    private bool HandleNativeMouse(MouseEventArgs args)
    {
        if (_disposed)
        {
            return false;
        }

        _activeModifiers = args.Modifiers;
        _mousePosition = (args.X, args.Y);
        Volatile.Write(ref _hasObservedMousePosition, true);
        bool textFocused = args.IsTextInputFocused || _bridge.IsTextInputFocused();

        if (args.Button != MouseButton.None)
        {
            lock (_gate)
            {
                if (args.Kind == InputEventKind.Down)
                {
                    _pressedMouseButtons.Add(args.Button);
                }
                else if (args.Kind == InputEventKind.Up)
                {
                    _pressedMouseButtons.Remove(args.Button);
                }
            }
        }

        // If the matching button-down was suppressed (e.g. Ctrl+Shift+RMB), suppress button-up too
        // so PoE never executes OnMouseUp / OnRightClickDispatch (0x58/0x71/0x72).
        if (args.Kind == InputEventKind.Up && args.Button != MouseButton.None)
        {
            bool wasSuppressed;
            lock (_gate)
            {
                wasSuppressed = _suppressedMouseButtons.Remove(args.Button);
            }

            if (wasSuppressed)
            {
                try { SuppressedMouseUp?.Invoke(args.Button); }
                catch { }

                _keybinds.TryDispatchMouseUp(args.Button, args.Modifiers, textFocused);
                args.Handled = true;
                return true;
            }
        }

        MouseHandlerEntry[] snapshot = Volatile.Read(ref _mouseSnapshot);

        foreach (MouseHandlerEntry entry in snapshot)
        {
            if (textFocused && !entry.AllowWhenTextInputFocused)
            {
                continue;
            }

            try
            {
                entry.Handler(args);
            }
            catch
            {
                // Fail-open on unhandled handler exception.
            }
        }

        if (!args.Handled)
        {
            if (args.Kind == InputEventKind.Down && args.Button != MouseButton.None)
            {
                if (_keybinds.TryDispatchMouseDown(args.Button, args.Modifiers, textFocused))
                {
                    args.Handled = true;
                }
            }
            else if (args.Kind == InputEventKind.Up && args.Button != MouseButton.None)
            {
                if (_keybinds.TryDispatchMouseUp(args.Button, args.Modifiers, textFocused))
                {
                    args.Handled = true;
                }
            }
            else if (args.Kind == InputEventKind.Wheel && args.WheelDelta != 0)
            {
                if (_keybinds.TryDispatchMouseWheel(args.WheelDelta, args.Modifiers, textFocused))
                {
                    args.Handled = true;
                }
            }
        }

        if (args.Handled && args.Kind == InputEventKind.Down && args.Button != MouseButton.None)
        {
            lock (_gate)
            {
                _suppressedMouseButtons.Add(args.Button);
            }
        }

        return args.Handled;
    }

    private bool HandleNativeChar(CharEventArgs args)
    {
        if (_disposed)
        {
            return false;
        }

        bool textFocused = args.IsTextInputFocused || _bridge.IsTextInputFocused();
        CharHandlerEntry[] snapshot = Volatile.Read(ref _charSnapshot);
        foreach (CharHandlerEntry entry in snapshot)
        {
            if (textFocused && !entry.AllowWhenTextInputFocused)
            {
                continue;
            }

            try
            {
                entry.Handler(args);
            }
            catch
            {
                // Fail-open on unhandled handler exception.
            }
        }

        return args.Handled;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _keySub.Dispose();
        _mouseSub.Dispose();
        _charSub.Dispose();
        lock (_gate)
        {
            _keyHandlers.Clear();
            _mouseHandlers.Clear();
            _charHandlers.Clear();
            _keySnapshot = [];
            _mouseSnapshot = [];
            _charSnapshot = [];
            _pressedKeys.Clear();
            _suppressedKeys.Clear();
            _pressedMouseButtons.Clear();
            _suppressedMouseButtons.Clear();
        }
    }
}
