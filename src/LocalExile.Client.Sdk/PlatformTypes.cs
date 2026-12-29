using System.Diagnostics.CodeAnalysis;

namespace LocalExile.Client.Sdk;

/// <summary>
/// Control/value kind of a declarative mod setting field rendered in the ImGui Mod Settings tab and MCM.
/// </summary>
public enum ModSettingKind
{
    /// <summary>Boolean checkbox toggle.</summary>
    Bool = 0,

    /// <summary>Signed 32-bit integer value (slider when <see cref="ModSettingField.Min"/> and <see cref="ModSettingField.Max"/> are set, else numeric input).</summary>
    Int = 1,

    /// <summary>Floating-point value (slider when <see cref="ModSettingField.Min"/> and <see cref="ModSettingField.Max"/> are set, else numeric input).</summary>
    Float = 2,

    /// <summary>Editable text string value.</summary>
    String = 3,

    /// <summary>Enumerated single-selection dropdown from <see cref="ModSettingField.Choices"/>.</summary>
    Choice = 4,

    /// <summary>Arbitrary JSON value edited or preserved as raw JSON.</summary>
    Json = 5,

    /// <summary>Two-element numeric range pair (<c>[min, max]</c>).</summary>
    Range = 6,

    /// <summary>Multi-select choice list from <see cref="ModSettingField.Choices"/> (<c>"type": "choices"</c>).</summary>
    MultiChoice = 7,
}

/// <summary>
/// Metadata describing a single user-configurable setting declared in a mod's <c>settings.json</c>
/// or inferred from its settings POCO/record type.
/// </summary>
/// <param name="Key">JSON property key of this setting.</param>
/// <param name="Label">Human-readable label displayed in UI.</param>
/// <param name="Kind">Widget/value kind for UI rendering and coercion.</param>
/// <param name="DefaultValue">Default value used on first run or reset.</param>
/// <param name="Description">Optional tooltip/help description.</param>
/// <param name="Min">Optional minimum numeric bound for <see cref="ModSettingKind.Int"/> and <see cref="ModSettingKind.Float"/>.</param>
/// <param name="Max">Optional maximum numeric bound for <see cref="ModSettingKind.Int"/> and <see cref="ModSettingKind.Float"/>.</param>
/// <param name="Step">Optional increment step for numeric inputs.</param>
/// <param name="Choices">Optional ordered choice option values when <paramref name="Kind"/> is <see cref="ModSettingKind.Choice"/> or <see cref="ModSettingKind.MultiChoice"/>.</param>
/// <param name="Category">Optional grouping category header.</param>
/// <param name="ChoiceLabels">Optional display labels matching <paramref name="Choices"/> index-for-index.</param>
/// <param name="Unit">Optional display unit suffix (for example <c>"%"</c>, <c>"s"</c>, <c>"px"</c>).</param>
/// <param name="Format">Optional display format specifier (for example <c>"%.2f"</c>).</param>
/// <param name="When">Optional conditional visibility predicate map (<c>when</c> object in <c>settings.json</c>).</param>
/// <param name="Applies">Optional scope/lifecycle note (for example <c>"live"</c> or <c>"reload"</c>).</param>
public sealed record ModSettingField(
    string Key,
    string Label,
    ModSettingKind Kind,
    object? DefaultValue = null,
    string? Description = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    IReadOnlyList<string>? Choices = null,
    string? Category = null,
    IReadOnlyList<string>? ChoiceLabels = null,
    string? Unit = null,
    string? Format = null,
    IReadOnlyDictionary<string, object?>? When = null,
    string? Applies = null);

/// <summary>
/// Parsed settings schema and default JSON payload for a client mod.
/// </summary>
/// <param name="ModId">Owning mod identifier.</param>
/// <param name="Title">Display title shown in settings panels.</param>
/// <param name="Fields">Ordered list of editable fields.</param>
/// <param name="DefaultsJson">Serialized JSON object containing all default key-value pairs.</param>
public sealed record ModSettingsSchema(
    string ModId,
    string Title,
    IReadOnlyList<ModSettingField> Fields,
    string DefaultsJson = "{}");

/// <summary>
/// Per-mod persistent settings service backed by optional <c>&lt;ModDirectory&gt;/settings.json</c> schema defaults
/// merged with user overrides stored outside the mod folder at <c>&lt;ModDataDirectory&gt;/user-settings.json</c>,
/// so mod upgrades never clobber player configuration.
/// All typed serialization routes through <see cref="Protocol.CollectibleJsonCodec"/> to keep collectible ALCs unloadable.
/// </summary>
public interface IModSettingsService
{
    /// <summary>Identifier of the owning mod.</summary>
    string ModId { get; }

    /// <summary>Full path to the persistent user override file (<c>&lt;ModDataDirectory&gt;/user-settings.json</c>).</summary>
    string UserSettingsPath { get; }

    /// <summary>Parsed schema from <c>settings.json</c> or inferred from <see cref="Load{T}"/>, if available.</summary>
    ModSettingsSchema? Schema { get; }

    /// <summary>
    /// Loads the mod's settings merged from <c>settings.json</c> defaults and <see cref="UserSettingsPath"/>
    /// into a new <typeparamref name="T"/> instance without pinning collectible ALCs.
    /// </summary>
    /// <typeparam name="T">Mod settings class/record with a parameterless constructor.</typeparam>
    T Load<T>() where T : new();

    /// <summary>
    /// Atomically persists <paramref name="settings"/> to <see cref="UserSettingsPath"/> and raises <see cref="Changed"/>.
    /// </summary>
    /// <typeparam name="T">Mod settings type.</typeparam>
    /// <param name="settings">Settings object to persist.</param>
    void Save<T>(T settings);

    /// <summary>
    /// Removes user overrides so subsequent <see cref="Load{T}"/> calls return schema/type defaults, and raises <see cref="Changed"/>.
    /// </summary>
    void Reset();

    /// <summary>
    /// Returns a snapshot of the effective key-value map (defaults merged with user overrides) for generic settings UIs.
    /// </summary>
    IReadOnlyDictionary<string, object?> GetRawValues();

    /// <summary>
    /// Updates a single setting key in <see cref="UserSettingsPath"/> atomically and raises <see cref="Changed"/>.
    /// </summary>
    /// <param name="key">Setting property key.</param>
    /// <param name="value">New primitive/JSON value.</param>
    void SetRawValue(string key, object? value);

    /// <summary>
    /// Atomically writes a complete map of raw user setting overrides to <see cref="UserSettingsPath"/> and raises <see cref="Changed"/>.
    /// </summary>
    /// <param name="values">Key-value dictionary to persist.</param>
    void SaveRawValues(IReadOnlyDictionary<string, object?> values);

    /// <summary>Raised whenever settings are saved, updated via UI/MCM, or reset.</summary>
    event Action? Changed;
}

/// <summary>No-op fallback <see cref="IModSettingsService"/> used only as a default interface fallback.</summary>
public sealed class NullModSettingsService : IModSettingsService
{
    /// <summary>Shared singleton instance.</summary>
    public static NullModSettingsService Instance { get; } = new();

    /// <inheritdoc/>
    public string ModId => string.Empty;

    /// <inheritdoc/>
    public string UserSettingsPath => string.Empty;

    /// <inheritdoc/>
    public ModSettingsSchema? Schema => null;

    /// <inheritdoc/>
    public event Action? Changed { add { } remove { } }

    /// <inheritdoc/>
    public T Load<T>() where T : new() => new();

    /// <inheritdoc/>
    public void Save<T>(T settings) { }

    /// <inheritdoc/>
    public void Reset() { }

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, object?> GetRawValues() => new Dictionary<string, object?>();

    /// <inheritdoc/>
    public void SetRawValue(string key, object? value) { }

    /// <inheritdoc/>
    public void SaveRawValues(IReadOnlyDictionary<string, object?> values) { }
}

/// <summary>
/// Metadata snapshot describing a service registered in <see cref="IServiceRegistry"/>.
/// </summary>
/// <param name="ContractName">Full type name or logical contract identifier.</param>
/// <param name="Name">Optional disambiguating registration name.</param>
/// <param name="OwnerModId">Identifier of the mod (or <c>"host"</c>) that owns the registration.</param>
public sealed record ServiceRegistrationInfo(string ContractName, string? Name, string OwnerModId);

/// <summary>
/// Mod-to-mod dependency injection and IPC service registry.
/// Registrations made by a client mod are automatically unregistered when that mod unloads so collectible ALCs never leak.
/// Supports both direct typed shared-contract lookup and ALC-safe serialized JSON contract invocation.
/// </summary>
public interface IServiceRegistry
{
    /// <summary>
    /// Registers a service instance under contract <typeparamref name="TService"/> (and optional <paramref name="name"/>).
    /// Disposing the returned handle unregisters the service.
    /// </summary>
    /// <typeparam name="TService">Shared contract interface or class.</typeparam>
    /// <param name="instance">Service implementation instance.</param>
    /// <param name="name">Optional secondary registration key.</param>
    IDisposable Register<TService>(TService instance, string? name = null) where TService : class;

    /// <summary>Attempts to resolve a registered service of contract <typeparamref name="TService"/>.</summary>
    /// <typeparam name="TService">Shared contract interface or class.</typeparam>
    /// <param name="service">Receives the resolved service if present.</param>
    /// <param name="name">Optional secondary registration key.</param>
    bool TryGet<TService>([NotNullWhen(true)] out TService? service, string? name = null) where TService : class;

    /// <summary>Resolves a registered service of contract <typeparamref name="TService"/> or throws <see cref="KeyNotFoundException"/>.</summary>
    /// <typeparam name="TService">Shared contract interface or class.</typeparam>
    /// <param name="name">Optional secondary registration key.</param>
    TService GetRequired<TService>(string? name = null) where TService : class;

    /// <summary>
    /// Registers a named ALC-safe JSON RPC contract handler usable across collectible mod boundaries without a shared contract DLL.
    /// </summary>
    /// <param name="contractName">Unique logical contract name (for example <c>loottools.price_check</c>).</param>
    /// <param name="handler">Handler accepting a UTF-8 JSON request string and returning a UTF-8 JSON response string (or <c>null</c>).</param>
    IDisposable RegisterJsonContract(string contractName, Func<string, string?> handler);

    /// <summary>
    /// Invokes a named ALC-safe JSON RPC contract using <see cref="Protocol.CollectibleJsonCodec"/>.
    /// </summary>
    /// <typeparam name="TRequest">Request payload type.</typeparam>
    /// <typeparam name="TResponse">Expected response payload type.</typeparam>
    /// <param name="contractName">Registered logical contract name.</param>
    /// <param name="request">Request payload instance.</param>
    /// <param name="response">Receives the deserialized response when found and valid.</param>
    bool TryInvokeContract<TRequest, TResponse>(string contractName, TRequest request, [MaybeNullWhen(false)] out TResponse response);

    /// <summary>Returns a snapshot of all currently registered typed and JSON services.</summary>
    IReadOnlyList<ServiceRegistrationInfo> GetRegisteredServices();
}

/// <summary>No-op fallback <see cref="IServiceRegistry"/> used only as a default interface fallback.</summary>
public sealed class NullServiceRegistry : IServiceRegistry
{
    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>Shared singleton instance.</summary>
    public static NullServiceRegistry Instance { get; } = new();

    /// <inheritdoc/>
    public IDisposable Register<TService>(TService instance, string? name = null) where TService : class => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public bool TryGet<TService>([NotNullWhen(true)] out TService? service, string? name = null) where TService : class
    {
        service = null;
        return false;
    }

    /// <inheritdoc/>
    public TService GetRequired<TService>(string? name = null) where TService : class =>
        throw new KeyNotFoundException($"Service '{typeof(TService).FullName}' is not registered.");

    /// <inheritdoc/>
    public IDisposable RegisterJsonContract(string contractName, Func<string, string?> handler) => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public bool TryInvokeContract<TRequest, TResponse>(string contractName, TRequest request, [MaybeNullWhen(false)] out TResponse response)
    {
        response = default;
        return false;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ServiceRegistrationInfo> GetRegisteredServices() => [];
}

/// <summary>
/// ALC-safe mod-to-mod publish/subscribe event bus.
/// When publisher and subscriber share the same runtime type, payloads are delivered directly with zero allocation;
/// when publisher and subscriber live in separate collectible ALCs on the same topic, payloads fall back seamlessly
/// to <see cref="Protocol.CollectibleJsonCodec"/> serialization so neither ALC is ever pinned.
/// Subscriptions are automatically disposed and fault-isolated per mod.
/// </summary>
public interface IModEventBus
{
    /// <summary>Publishes <paramref name="payload"/> to all subscribers of <paramref name="topic"/> (defaults to <c>typeof(T).FullName</c>).</summary>
    /// <typeparam name="T">Payload type.</typeparam>
    /// <param name="payload">Event payload instance.</param>
    /// <param name="topic">Optional explicit topic name (recommended for cross-ALC decoupled events).</param>
    void Publish<T>(T payload, string? topic = null);

    /// <summary>Subscribes to events of type <typeparamref name="T"/> on <paramref name="topic"/> (defaults to <c>typeof(T).FullName</c>).</summary>
    /// <typeparam name="T">Expected payload type.</typeparam>
    /// <param name="handler">Callback invoked on each matching publication.</param>
    /// <param name="topic">Optional explicit topic name.</param>
    IDisposable Subscribe<T>(Action<T> handler, string? topic = null);

    /// <summary>Publishes a pre-serialized JSON payload on <paramref name="topic"/>.</summary>
    /// <param name="topic">Topic identifier.</param>
    /// <param name="payloadJson">UTF-8 JSON payload.</param>
    void PublishJson(string topic, string payloadJson);

    /// <summary>Subscribes to raw JSON payloads published on <paramref name="topic"/>.</summary>
    /// <param name="topic">Topic identifier.</param>
    /// <param name="handler">Callback receiving serialized JSON payloads.</param>
    IDisposable SubscribeJson(string topic, Action<string> handler);
}

/// <summary>No-op fallback <see cref="IModEventBus"/> used only as a default interface fallback.</summary>
public sealed class NullModEventBus : IModEventBus
{
    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>Shared singleton instance.</summary>
    public static NullModEventBus Instance { get; } = new();

    /// <inheritdoc/>
    public void Publish<T>(T payload, string? topic = null) { }

    /// <inheritdoc/>
    public IDisposable Subscribe<T>(Action<T> handler, string? topic = null) => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public void PublishJson(string topic, string payloadJson) { }

    /// <inheritdoc/>
    public IDisposable SubscribeJson(string topic, Action<string> handler) => EmptyDisposable.Instance;
}

/// <summary>
/// ALC-safe per-mod state preservation bag that survives hot reloads.
/// Values are serialized through <see cref="Protocol.CollectibleJsonCodec"/> so holding state across a reload
/// never pins the old collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>.
/// </summary>
public interface IModReloadState
{
    /// <summary>All keys currently stored in this mod's reload-preservation bag.</summary>
    IReadOnlyCollection<string> Keys { get; }

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/> in serialized form.</summary>
    /// <typeparam name="T">Serializable value type.</typeparam>
    /// <param name="key">State key.</param>
    /// <param name="value">Value to preserve across hot reload.</param>
    void Set<T>(string key, T value);

    /// <summary>Attempts to retrieve and deserialize the value stored under <paramref name="key"/>.</summary>
    /// <typeparam name="T">Target deserialized type.</typeparam>
    /// <param name="key">State key.</param>
    /// <param name="value">Receives the deserialized value if present.</param>
    bool TryGet<T>(string key, [MaybeNullWhen(false)] out T value);

    /// <summary>Removes a single key from the reload-preservation bag.</summary>
    bool Remove(string key);

    /// <summary>Clears all entries from the reload-preservation bag.</summary>
    void Clear();
}

/// <summary>No-op fallback <see cref="IModReloadState"/> used only as a default interface fallback.</summary>
public sealed class NullModReloadState : IModReloadState
{
    /// <summary>Shared singleton instance.</summary>
    public static NullModReloadState Instance { get; } = new();

    /// <inheritdoc/>
    public IReadOnlyCollection<string> Keys => [];

    /// <inheritdoc/>
    public void Set<T>(string key, T value) { }

    /// <inheritdoc/>
    public bool TryGet<T>(string key, [MaybeNullWhen(false)] out T value)
    {
        value = default;
        return false;
    }

    /// <inheritdoc/>
    public bool Remove(string key) => false;

    /// <inheritdoc/>
    public void Clear() { }
}

/// <summary>
/// Rolling per-mod CPU timing telemetry measured in microseconds across frame, overlay, and input callbacks.
/// </summary>
/// <param name="LastFrameMicroseconds">Duration in microseconds of the mod's most recent frame callback invocation.</param>
/// <param name="AverageFrameMicroseconds">Cumulative average duration in microseconds across all frame callbacks.</param>
/// <param name="PeakFrameMicroseconds">Maximum observed frame callback duration in microseconds.</param>
/// <param name="FrameCallbackCount">Total number of frame callback invocations recorded.</param>
/// <param name="LastOverlayMicroseconds">Duration in microseconds of the mod's most recent overlay draw callback.</param>
/// <param name="AverageOverlayMicroseconds">Cumulative average duration in microseconds across all overlay callbacks.</param>
/// <param name="PeakOverlayMicroseconds">Maximum observed overlay callback duration in microseconds.</param>
/// <param name="OverlayCallbackCount">Total number of overlay draw callback invocations recorded.</param>
/// <param name="LastInputMicroseconds">Duration in microseconds of the mod's most recent input/keybind callback.</param>
/// <param name="AverageInputMicroseconds">Cumulative average duration in microseconds across all input callbacks.</param>
/// <param name="PeakInputMicroseconds">Maximum observed input callback duration in microseconds.</param>
/// <param name="InputCallbackCount">Total number of input callback invocations recorded.</param>
public sealed record PerModProfilerStats(
    double LastFrameMicroseconds = 0,
    double AverageFrameMicroseconds = 0,
    double PeakFrameMicroseconds = 0,
    long FrameCallbackCount = 0,
    double LastOverlayMicroseconds = 0,
    double AverageOverlayMicroseconds = 0,
    double PeakOverlayMicroseconds = 0,
    long OverlayCallbackCount = 0,
    double LastInputMicroseconds = 0,
    double AverageInputMicroseconds = 0,
    double PeakInputMicroseconds = 0,
    long InputCallbackCount = 0);

/// <summary>
/// Structured diagnostic, health, dependency, and profiling snapshot for a loaded client mod.
/// </summary>
/// <param name="Id">Unique mod identifier.</param>
/// <param name="Name">Human-readable mod name.</param>
/// <param name="Version">Mod version string.</param>
/// <param name="Author">Mod author attribution.</param>
/// <param name="Description">Short mod description.</param>
/// <param name="ModDirectory">Directory containing the mod's manifest and assets.</param>
/// <param name="ModDataDirectory">Writable per-mod persistent data directory outside <paramref name="ModDirectory"/>.</param>
/// <param name="Generation">Load/hot-reload generation counter (starts at 1).</param>
/// <param name="IsDisabled">Whether the mod was disabled by the host fault isolation wall.</param>
/// <param name="DisabledReason">Human-readable reason why the mod was disabled, if any.</param>
/// <param name="FaultCount">Total caught unhandled exceptions attributed to this mod.</param>
/// <param name="LastFault">Most recent unhandled exception caught for this mod, if any.</param>
/// <param name="HasSettings">Whether this mod exposes editable settings via <see cref="IModSettingsService"/>.</param>
/// <param name="Profiler">Per-mod frame/overlay/input CPU microsecond telemetry.</param>
/// <param name="Depends">Hard dependency mod ids declared by the manifest.</param>
/// <param name="OptionalDepends">Optional dependency mod ids declared by the manifest.</param>
/// <param name="Conflicts">Conflicting mod ids declared by the manifest.</param>
public sealed record ModInfo(
    string Id,
    string Name,
    string Version,
    string Author,
    string Description,
    string ModDirectory,
    string ModDataDirectory,
    int Generation,
    bool IsDisabled,
    string? DisabledReason,
    int FaultCount,
    Exception? LastFault,
    bool HasSettings,
    PerModProfilerStats Profiler,
    IReadOnlyList<string> Depends,
    IReadOnlyList<string> OptionalDepends,
    IReadOnlyList<string> Conflicts)
{
    /// <summary>Display name for the current host UI language (the manifest's <c>localizedNames</c> entry when it has one); <c>null</c> means use <see cref="Name"/>.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Display description for the current host UI language (the manifest's <c>localizedDescriptions</c> entry when it has one); <c>null</c> means use <see cref="Description"/>.</summary>
    public string? DisplayDescription { get; init; }

    /// <summary>Gets <see cref="DisplayName"/> when present, else the upstream <see cref="Name"/>.</summary>
    public string DisplayNameOrName => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;

    /// <summary>Gets <see cref="DisplayDescription"/> when present, else the upstream <see cref="Description"/>.</summary>
    public string DisplayDescriptionOrDescription => string.IsNullOrWhiteSpace(DisplayDescription) ? Description : DisplayDescription;
}

/// <summary>
/// Host registry exposing structured metadata, health/fault diagnostics, per-mod profiler stats,
/// and live settings access for all loaded LECE client mods.
/// </summary>
public interface IModRegistryService
{
    /// <summary>Returns structured snapshots for all currently loaded client mods.</summary>
    IReadOnlyList<ModInfo> GetLoadedMods();

    /// <summary>Returns the <see cref="ModInfo"/> for <paramref name="modId"/>, or <c>null</c> if not loaded.</summary>
    /// <param name="modId">Target mod identifier.</param>
    ModInfo? GetMod(string modId);

    /// <summary>Returns <c>true</c> if <paramref name="modId"/> is currently loaded and not disabled.</summary>
    /// <param name="modId">Target mod identifier.</param>
    bool IsModLoaded(string modId);

    /// <summary>Returns the live <see cref="IModSettingsService"/> for <paramref name="modId"/>, or <c>null</c> if not loaded.</summary>
    /// <param name="modId">Target mod identifier.</param>
    IModSettingsService? GetModSettings(string modId);

    /// <summary>Triggers an asynchronous hot reload of <paramref name="modId"/> (including cascading dependents).</summary>
    /// <param name="modId">Target mod identifier.</param>
    /// <returns><c>true</c> if the mod was loaded and reloaded cleanly; otherwise <c>false</c>.</returns>
    Task<bool> ReloadModAsync(string modId) => Task.FromResult(false);

    /// <summary>Raised when a client mod finishes loading or hot-reloading.</summary>
    event Action<ModInfo>? ModLoaded;

    /// <summary>Raised when a client mod is unloaded (passing its mod id).</summary>
    event Action<string>? ModUnloaded;

    /// <summary>Raised when a client mod throws an unhandled exception inside the fault wall: <c>(modId, exception, wasDisabled)</c>.</summary>
    event Action<string, Exception, bool>? ModFaulted;
}

/// <summary>No-op fallback <see cref="IModRegistryService"/> used only as a default interface fallback.</summary>
public sealed class NullModRegistryService : IModRegistryService
{
    /// <summary>Shared singleton instance.</summary>
    public static NullModRegistryService Instance { get; } = new();

    /// <inheritdoc/>
    public event Action<ModInfo>? ModLoaded { add { } remove { } }

    /// <inheritdoc/>
    public event Action<string>? ModUnloaded { add { } remove { } }

    /// <inheritdoc/>
    public event Action<string, Exception, bool>? ModFaulted { add { } remove { } }

    /// <inheritdoc/>
    public IReadOnlyList<ModInfo> GetLoadedMods() => [];

    /// <inheritdoc/>
    public ModInfo? GetMod(string modId) => null;

    /// <inheritdoc/>
    public bool IsModLoaded(string modId) => false;

    /// <inheritdoc/>
    public IModSettingsService? GetModSettings(string modId) => null;
}
