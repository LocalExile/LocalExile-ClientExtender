using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Host.Transport;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host;

/// <summary>Configuration options for booting <see cref="ClientHostRuntime"/>.</summary>
public sealed record ClientHostOptions
{
    /// <summary>Extender semantic version advertised during handshake.</summary>
    public string ExtenderVersion { get; init; } = SdkVersion.Current;

    /// <summary>Preferred wire transport (defaults to <see cref="NetTransportKind.HostRuleset"/>).</summary>
    public NetTransportKind TransportKind { get; init; } = NetTransportKind.HostRuleset;

    /// <summary>Host ruleset slot id (<c>0x00..0xAE</c>) when using <see cref="NetTransportKind.HostRuleset"/>.</summary>
    public byte HostRulesetId { get; init; } = IRulesetRegistry.DefaultHostChannelRulesetId;

    /// <summary>Optional pre-loaded address library; when null, built from the active <see cref="INativeBridge"/>.</summary>
    public IAddressLibrary? AddressLibrary { get; init; }

    /// <summary>Maximum unhandled exceptions before a mod is automatically disabled by the fault wall.</summary>
    public int MaxModFaults { get; init; } = 3;

    /// <summary>Optional shadow-copy root directory for collectible mod loading.</summary>
    public string? ShadowCopyRoot { get; init; }

    /// <summary>Optional path for the centralized keybind registry JSON file (defaults to <c>&lt;ModsRootDirectory&gt;/keybinds.json</c>, i.e. <c>Client/Mods/keybinds.json</c>).</summary>
    public string? KeybindsPath { get; init; }

    /// <summary>Optional <c>Client/Mods</c> root directory used to auto-detect <c>.merged-cache/</c> at <c>t=0</c> and default <c>keybinds.json</c>.</summary>
    public string? ModsRootDirectory { get; init; }

    /// <summary>Optional explicit path to <c>Client/Mods/.merged-cache/</c> mounted at <c>t=0</c> before any mod loads.</summary>
    public string? MergedCacheDirectory { get; init; }

    /// <summary>Whether to automatically mount <c>.merged-cache/</c> at <c>t=0</c> during runtime construction (default <c>true</c>).</summary>
    public bool AutoMountMergedCache { get; init; } = true;

    /// <summary>Whether to automatically rebuild a stale <c>.merged-cache/</c> when stock client archives are present (default <c>true</c>).</summary>
    public bool AutoRebuildMergedCache { get; init; } = true;

    /// <summary>Optional structured log sink <c>(level, source, message)</c>.</summary>
    public Action<string, string, string>? LogSink { get; init; }

    /// <summary>Optional loopback HTTP/JSON playtest control port (<c>0</c> = disabled; set via <c>LECE_CTL_PORT</c>).</summary>
    public int ControlPort { get; init; }

    /// <summary>Optional explicit bearer token for <see cref="ControlPort"/> (null generates a 64-hex CSPRNG token).</summary>
    public string? ControlToken { get; init; }

    /// <summary>Optional directory where <c>lece-ctl-&lt;port&gt;.token</c> is written when <see cref="ControlPort"/> is enabled.</summary>
    public string? ControlTokenDirectory { get; init; }

    /// <summary>
    /// Debounce duration after an instance socket drops to <c>0</c> before raising <see cref="IGameLifecycle.Disconnected"/>,
    /// avoiding spurious disconnect events during rapid zone-transition socket handoffs.
    /// </summary>
    public TimeSpan DisconnectDebounce { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Enables opt-in live directory hot-reload watching (<c>LECE_HOT_RELOAD=1</c>) on <see cref="ModsRootDirectory"/>
    /// for mod DLLs, <c>mod.json</c>, and overlay assets (<c>.ui</c>, <c>.dds</c>, <c>.ot</c>, <c>.ao</c>, etc.).
    /// </summary>
    public bool EnableHotReload { get; init; }

    /// <summary>Debounce window used when <see cref="EnableHotReload"/> is enabled (default <c>250ms</c>).</summary>
    public TimeSpan HotReloadDebounce { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Whether to register the built-in ImGui <c>"Mod Settings"</c> tab (<c>lece.mod_settings</c>) on
    /// <see cref="ClientHostRuntime.Overlay"/> when <see cref="EnableModConfigMenu"/> is <c>false</c> (default <c>true</c>).
    /// Automatically suppressed when <see cref="EnableModConfigMenu"/> is <c>true</c> so there is no duplicate tab.
    /// </summary>
    public bool EnableBuiltInModSettingsTab { get; init; } = true;

    /// <summary>
    /// Optional explicit enablement for <see cref="ClientHostRuntime.StartupChatBanner"/>.
    /// When <c>null</c> (default), reads <c>LECE_STARTUP_CHAT_BANNER</c> (defaulting to <c>true</c>).
    /// </summary>
    public bool? StartupChatBannerEnabled { get; init; }

    /// <summary>
    /// Enables the centralized Pause Menu (<c>EscapeMenu</c>) <c>"Mods"</c> button and Skyrim-MCM-style
    /// <see cref="ClientHostRuntime.ModConfigMenu"/> (default <c>true</c>).
    /// </summary>
    public bool EnableModConfigMenu { get; init; } = true;
}

/// <summary>
/// Core managed runtime booted by the native script extender shim (<c>LocalExile.ClientHost.dll</c>).
/// Coordinates the address library, engine services, script-extender registries, transport channels,
/// built-in server-driven UI handler, handshake negotiation, and collectible <see cref="ClientModLoader"/>.
/// </summary>
public sealed class ClientHostRuntime : IDisposable
{
    private sealed class UiEventKeyComparer : IEqualityComparer<(string WindowId, string ControlPath, string EventName)>
    {
        public static readonly UiEventKeyComparer Instance = new();

        public bool Equals((string WindowId, string ControlPath, string EventName) x, (string WindowId, string ControlPath, string EventName) y) =>
            string.Equals(x.WindowId, y.WindowId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.ControlPath, y.ControlPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.EventName, y.EventName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string WindowId, string ControlPath, string EventName) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.WindowId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ControlPath),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.EventName));
    }

    private readonly INativeBridge _bridge;
    private readonly ClientHostOptions _options;
    private readonly GameThreadScheduler _gameThreadScheduler;
    private readonly IDisposable _frameSub;
    private readonly InputOptionsKeybindRows? _inputOptionsRows;
    private readonly INetChannel _systemChannel;
    private readonly List<IDisposable> _systemSubs = [];
    private readonly Dictionary<(string WindowId, string ControlPath, string EventName), Action> _subscribedUiEvents = new(UiEventKeyComparer.Instance);
    private readonly EnvelopeChunkReassembler _passiveChatChunkReassembler = new();
    private readonly bool _useBuiltInModSettingsTab;
    private readonly RegistryMcmHostAdapter? _mcmHostAdapter;
    private readonly object _mergedCacheGate = new();
    private readonly object _handshakeSendGate = new();
    private bool _mountingMergedCache;
    private MergedCacheMountResult? _mergedCacheMount;
    private IDisposable? _customUiDrawableRenderer;
    private IDisposable? _stashTabViewRenderer;
    private IDisposable? _hotReloadWatcherHandle;
    private IDisposable? _builtInModSettingsTabHandle;
    private readonly LeceCjkFont _builtInSettingsCjkFont;
    private bool _started;
    private bool _disposed;
    private long _frameCount;
    private long _lastAutoHandshakeTimestamp;
    private long _lastConnPollTimestamp;
    private long _disconnectedSinceTimestamp;
    private ulong _lastObservedConnectionToken;
    private ulong _handshakeConnectionToken;
    private readonly LinkedList<string?> _areaSendAttempts = new();
    private bool _warnedEffectiveAreaMismatch;
    private bool _isLiveConnected;

    /// <summary>Test hook: the MCM mod entries exactly as the live registry-backed adapter reports them.</summary>
    internal IReadOnlyList<McmModEntry> McmEntriesForTests => _mcmHostAdapter is null ? [] : _mcmHostAdapter.GetMods();

    internal bool IsDisposed => Volatile.Read(ref _disposed);

    internal int SubscribedUiEventCount => _subscribedUiEvents.Count;

    /// <summary>Total number of game frames processed by this host runtime.</summary>
    public long FrameCount => Interlocked.Read(ref _frameCount);

    /// <summary>Underlying native shim or simulated bridge.</summary>
    public INativeBridge Bridge => _bridge;

    /// <summary>Active build-matched 3.29 address library.</summary>
    public IAddressLibrary Addresses { get; }

    /// <summary>Game-thread scheduler.</summary>
    public IModScheduler Scheduler { get; }

    /// <summary>File overlay service.</summary>
    public FileOverlayService FileOverlayService { get; }

    /// <summary>Custom UI control registry.</summary>
    public UiControlRegistry UiControls { get; }

    /// <summary>Native UI service.</summary>
    public UiService Ui { get; }

    /// <summary>System clipboard service.</summary>
    public ClipboardService Clipboard { get; }

    /// <summary>Client chat interceptor &amp; send service.</summary>
    public ChatService Chat { get; }

    /// <summary>Custom GEAL built-in registry.</summary>
    public GealBuiltinRegistry GealBuiltins { get; }

    /// <summary>GEAL script service.</summary>
    public ScriptService Scripts { get; }

    /// <summary>Audio playback service.</summary>
    public AudioService Audio { get; }

    /// <summary>Client stats service.</summary>
    public StatsService Stats { get; }

    /// <summary>Client lifecycle events.</summary>
    public GameLifecycle Lifecycle { get; }

    /// <summary>In-game and pre-game screen/panel state and managed auto-flow toolbar slots.</summary>
    public ScreensService Screens { get; }

    /// <summary>Centralized keybind registry persisted to <c>Client/Mods/keybinds.json</c>.</summary>
    public KeybindRegistry Keybinds { get; }

    /// <summary>Low-level suppressible keyboard/mouse input service.</summary>
    public InputService Input { get; }

    /// <summary>Hovered UI control, hovered item, and cursor item inspection service.</summary>
    public HoverService Hover { get; }

    /// <summary>NativeMods-owned HUD toast notification overlay service.</summary>
    public ToastService Toasts { get; }

    /// <summary>Pre-game Login-TCP character creation hook service.</summary>
    public PreGameService PreGame { get; }

    /// <summary>Client item-filter visibility, style inspection, on-demand evaluation, and reload service.</summary>
    public ItemFilterService ItemFilter { get; }

    /// <summary>Live camera projection, world-to-screen transform, and per-mod zoom override service.</summary>
    public CameraService Camera { get; }

    /// <summary>Stock item tooltip augmentation and custom anchored tooltip overlay service.</summary>
    public TooltipService Tooltips { get; }

    /// <summary>Custom Ctrl+Click stash affinity router and stock affinity bitset service.</summary>
    public StashAffinityService StashAffinity { get; }

    /// <summary>Dynamic custom-currency / slotted stash tab view service.</summary>
    public StashTabViewService StashTabViews { get; }

    /// <summary>Extended 32-bit stack deserialization, millions stack formatting, and per-entity stack override service.</summary>
    public StackExtensionService StackExtension { get; }

    /// <summary>Client-side Tier 1 ServerBridge 0.3.0/0.4.0/1.2.0 protocol dispatcher.</summary>
    public ServerBridgeTier1Handler Tier1Handler { get; }

    /// <summary>World object &amp; effect service.</summary>
    public WorldService World { get; }

    /// <summary>Custom ruleset registry.</summary>
    public RulesetRegistry Rulesets { get; }

    /// <summary>Custom opcode handler-group registry.</summary>
    public OpcodeRegistry Opcodes { get; }

    /// <summary>Append-only content registry.</summary>
    public ContentRegistry Content { get; }

    /// <summary>Raw memory service (only handed out to mods with <c>RawAccess = true</c>).</summary>
    public RawMemoryService RawMemory { get; }

    /// <summary>Channel router for mod and system envelopes.</summary>
    public ClientChannelRouter Router { get; }

    /// <summary>Generic Dear ImGui + ImPlot in-game overlay and Mod-Tab Hub service.</summary>
    public OverlayService Overlay { get; }

    /// <summary>Active opt-in <c>127.0.0.1</c> loopback playtest control server, if enabled.</summary>
    public OverlayControlServer? ControlServer { get; private set; }

    /// <summary>Collectible mod loader with hot reload and fault isolation.</summary>
    public ClientModLoader Loader { get; }

    /// <summary>Mod-to-mod IPC &amp; dependency injection service registry.</summary>
    public ServiceRegistry Services { get; }

    /// <summary>Mod-to-mod publish/subscribe event bus.</summary>
    public ModEventBus Events { get; }

    /// <summary>Structured mod metadata, health/fault telemetry, profiler stats, and settings lookup registry.</summary>
    public ModRegistryService Mods { get; }

    /// <summary>Read-only runtime <c>.datc64</c>, <c>ClientStrings</c>, and PoE localization lookup service.</summary>
    public DatTableService DatTables { get; }

    /// <summary>Inventory, stash tabs, and deep item inspection service (SDK 1.6.0+).</summary>
    public InventoryService Inventory { get; }

    /// <summary>Live entity buffs, debuffs, and active flasks service (SDK 1.6.0+).</summary>
    public BuffsService Buffs { get; }

    /// <summary>Player identity, lifecycle events, and actor skills/cooldowns service (SDK 1.6.0+).</summary>
    public PlayerService Player { get; }

    /// <summary>Terrain walkability grid, height queries, and minimap icons service (SDK 1.6.0+).</summary>
    public TerrainService Terrain { get; }

    /// <summary>Character and Atlas passive skill tree allocation and search service (SDK 1.6.0+).</summary>
    public PassiveTreeService PassiveTree { get; }

    /// <summary>Custom Central Atlas beacons and counter plaques service (unreleased).</summary>
    public AtlasWidgetService AtlasWidgets { get; }

    /// <summary>Native Atlas ascendancy wheels (unreleased; 3.29.3d).</summary>
    public AtlasAscendancyService AtlasAscendancy { get; }

    /// <summary>Atlas cluster jewel extension registration service.</summary>
    public AtlasExtensionService AtlasExtensions { get; }

    /// <summary>League category overrides for single parts of the client (unreleased).</summary>
    public LeagueCategoryService LeagueCategory { get; }

    /// <summary>The Crucible Forge popup of the 3.21 league (unreleased).</summary>
    public CrucibleForgeService CrucibleForge { get; }

    /// <summary>Read-only stock packet and ruleset observer service (SDK 1.6.0+).</summary>
    public PacketObserverService PacketObserver { get; }

    /// <summary>Local client-side world-entry startup chat greeting service (SDK 1.6.0+).</summary>
    public StartupChatBannerService StartupChatBanner { get; }

    /// <summary>
    /// Centralized Pause Menu (<c>EscapeMenu</c>) <c>"Mods"</c> button and Mod Configuration Menu service (SDK 1.6.0+),
    /// or <c>null</c> when <see cref="ClientHostOptions.EnableModConfigMenu"/> is <c>false</c>.
    /// </summary>
    public ModConfigMenuService? ModConfigMenu { get; }

    /// <summary>Most recent <see cref="ServerHandshake"/> received from the LocalExile server, if negotiated.</summary>
    public ServerHandshake? LastServerHandshake { get; private set; }

    /// <summary>Result of the <c>t=0</c> <c>Client/Mods/.merged-cache/</c> auto-mount, if a merged cache was discovered and mounted.</summary>
    public MergedCacheMountResult? MergedCacheMount => Volatile.Read(ref _mergedCacheMount);

    /// <summary>Raised when a <see cref="ServerHandshake"/> is received and processed.</summary>
    public event Action<ServerHandshake>? HandshakeCompleted;

    /// <summary>Creates a new <see cref="ClientHostRuntime"/> over <paramref name="bridge"/>.</summary>
    public ClientHostRuntime(INativeBridge bridge, ClientHostOptions? options = null)
        : this(bridge, options, null) { }

    internal ClientHostRuntime(INativeBridge bridge, ClientHostOptions? options, AudioService.PlaybackSession? playback)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _options = options ?? new ClientHostOptions();

        Addresses = _options.AddressLibrary is JsonAddressLibrary jsonAddr
            ? jsonAddr.WithBridge(_bridge)
            : _options.AddressLibrary ?? JsonAddressLibrary.FromBridge(_bridge);
        _gameThreadScheduler = new GameThreadScheduler(_bridge);
        Scheduler = _gameThreadScheduler;
        FileOverlayService = new FileOverlayService(_bridge);
        FileOverlayService.AttachLog(Log);
        DatTables = new DatTableService(FileOverlayService);
        FileOverlayService.AssetInvalidated += DatTables.HandleAssetInvalidated;
        UiControls = new UiControlRegistry(_bridge);
        Ui = new UiService(FileOverlayService, UiControls, _bridge);
        Ui.WindowTreeInvalidated += DetachWindowUiEvents;
        Ui.ControlSubtreeRemoved += DetachControlSubtreeUiEvents;
        Clipboard = new ClipboardService(_bridge);
        Chat = new ChatService(_bridge);
        GealBuiltins = new GealBuiltinRegistry(_bridge);
        Scripts = new ScriptService(_bridge, GealBuiltins, Chat);
        Audio = playback?.Attach(_bridge) ?? new AudioService(_bridge);
        Stats = new StatsService(_bridge);
        Lifecycle = new GameLifecycle(_bridge);
        Screens = new ScreensService(_bridge, Ui, FileOverlayService, Log);
        _gameThreadScheduler.BeforeQueuedWork = Screens.SyncInGameUiHandle;
        string? resolvedKeybindsPath = !string.IsNullOrWhiteSpace(_options.KeybindsPath)
            ? _options.KeybindsPath
            : !string.IsNullOrWhiteSpace(_options.ModsRootDirectory)
                ? Path.Combine(_options.ModsRootDirectory, "keybinds.json")
                : null;
        Keybinds = new KeybindRegistry(resolvedKeybindsPath, Log);
        Input = new InputService(_bridge, Keybinds);
        Screens.AttachInput(Input);
        _inputOptionsRows = InputOptionsKeybindRows.TryInstall(_bridge, Addresses, Keybinds, Log, Input);
        AtlasAscendancy = new AtlasAscendancyService(_bridge, Addresses, Log, id => DatTables.GetClientString(id));
        Hover = new HoverService(_bridge, Ui);
        Camera = new CameraService(_bridge);
        Tooltips = new TooltipService(_bridge, Ui, FileOverlayService, Hover);
        Tooltips.AttachLog(Log);
        Tooltips.AttachCameraService(Camera);
        Screens.AttachTooltipService(Tooltips);
        Ui.AttachPhase4Services(Tooltips, Input, Camera, DatTables);
        StashAffinity = new StashAffinityService(_bridge);
        StackExtension = new StackExtensionService(_bridge);
        Toasts = new ToastService(Ui, FileOverlayService, Screens);
        PreGame = new PreGameService(_bridge, Log);
        World = new WorldService(_bridge, Lifecycle);
        ItemFilter = new ItemFilterService(_bridge, World, Log);
        Inventory = new InventoryService(_bridge);
        Buffs = new BuffsService(_bridge, Log);
        Player = new PlayerService(_bridge, Lifecycle, Log);
        Terrain = new TerrainService(_bridge, Lifecycle);
        PassiveTree = new PassiveTreeService(_bridge);
        AtlasWidgets = new AtlasWidgetService(_bridge, Log);
        AtlasExtensions = new AtlasExtensionService(_bridge, Log);
        LeagueCategory = new LeagueCategoryService(_bridge, Addresses, Log);
        CrucibleForge = new CrucibleForgeService(_bridge, Scheduler, Log);
        PacketObserver = new PacketObserverService(_bridge, Log);
        Rulesets = new RulesetRegistry(_bridge);
        Opcodes = new OpcodeRegistry(_bridge);
        Content = new ContentRegistry(FileOverlayService);
        RawMemory = new RawMemoryService(Addresses, _bridge);
        Services = new ServiceRegistry();
        Events = new ModEventBus();

        // Ensure .merged-cache/ reflects installed mods when stock archives are present, then mount before loading mods.
        if (_options.AutoMountMergedCache)
        {
            string? resolvedMergedCache = ResolveMergedCacheDirectory(_options);
            bool skipMountStaleCache = false;
            if (_options.AutoRebuildMergedCache &&
                !string.IsNullOrWhiteSpace(_options.ModsRootDirectory) &&
                Directory.Exists(_options.ModsRootDirectory) &&
                !string.IsNullOrWhiteSpace(resolvedMergedCache))
            {
                string defaultCacheDir = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(Path.Combine(_options.ModsRootDirectory, LocalExile.Client.Waypoint.WaypointModInstaller.MergedCacheDirectoryName)));
                string effectiveCacheDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedMergedCache));
                StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string? clientDir = Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.ModsRootDirectory)))?.FullName;
                if (string.Equals(defaultCacheDir, effectiveCacheDir, pathComparison) &&
                    !string.IsNullOrWhiteSpace(clientDir) &&
                    LocalExile.Client.Waypoint.LeceCacheBridge.HasStockSource(clientDir))
                {
                    try
                    {
                        var rebuilt = LocalExile.Client.Waypoint.LeceCacheBridge.EnsureMergedCacheUpToDate(clientDir, _options.ModsRootDirectory);
                        if (rebuilt is { Ok: true, Rebuilt: true })
                        {
                            Log("INFO", "content",
                                $"LECE rebuilt .merged-cache/ automatically ({rebuilt.MergedTables.Count} table(s), {rebuilt.GeneratedOverlays.Count} overlay(s), digest={rebuilt.ContentRowMapDigest ?? "none"}). " +
                                "Restart the game once if newly merged .datc64 tables were added after t=0.");
                        }
                        else if (rebuilt is { Ok: false, Error: not null })
                        {
                            Log("WARN", "content", $"LECE automatic .merged-cache/ rebuild skipped: {rebuilt.Error}");
                            if (LocalExile.Client.Waypoint.LeceCacheBridge.IsBridgeOwnedCache(effectiveCacheDir))
                            {
                                skipMountStaleCache = true;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("WARN", "content", $"LECE automatic .merged-cache/ check failed: {ex.Message}");
                        if (LocalExile.Client.Waypoint.LeceCacheBridge.IsBridgeOwnedCache(effectiveCacheDir))
                        {
                            skipMountStaleCache = true;
                        }
                    }
                }
            }

            if (!skipMountStaleCache && !string.IsNullOrWhiteSpace(resolvedMergedCache) && Directory.Exists(resolvedMergedCache))
            {
                MountMergedCache(resolvedMergedCache);
            }
        }

        IClientTransport transport = CreateTransport(_options.TransportKind, _options.HostRulesetId);
        Router = new ClientChannelRouter(_bridge, Opcodes, transport, Scheduler);
        string? defaultOverlayIniPath = !string.IsNullOrWhiteSpace(_options.ModsRootDirectory)
            ? Path.Combine(_options.ModsRootDirectory, "overlay.ini")
            : null;
        Overlay = new OverlayService(
            _bridge,
            Log,
            () => [.. Loader!.LoadedMods.Select(static m => $"{m.Manifest.Id} v{m.Manifest.Version} (gen={m.Generation})")],
            files: FileOverlayService,
            defaultIniPath: defaultOverlayIniPath);
        _builtInSettingsCjkFont = new LeceCjkFont(Overlay, Log);
        FileOverlayService.AssetInvalidated += HandleOverlayTextureInvalidated;
        _customUiDrawableRenderer = Overlay.RegisterRenderer(
            "lece.ui.custom_drawables",
            ui =>
            {
                if (ui.State.IsInitialized)
                {
                    Ui.RenderCustomDrawables(ui);
                }
            },
            priority: 100,
            drawWhenHidden: true);
        StashTabViews = new StashTabViewService(Screens, Inventory, StashAffinity, Camera, Overlay, DatTables, Log);
        FileOverlayService.AssetInvalidated += StashTabViews.HandleAssetInvalidated;
        _stashTabViewRenderer = Overlay.RegisterRenderer(
            "lece.ui.stash_tab_views",
            ui =>
            {
                if (ui.State.IsInitialized)
                {
                    StashTabViews.RenderOverlay(ui);
                }
            },
            priority: 110,
            drawWhenHidden: true);
        Loader = new ClientModLoader(this, _options.ShadowCopyRoot, _options.MaxModFaults);
        Mods = new ModRegistryService(Loader);

        StartupChatBanner = new StartupChatBannerService(
            Lifecycle,
            () => Loader.LoadedMods.Count(static m => !m.IsDisabled),
            (text, sender, argb) => _bridge.TryAddLocalChatMessage(text, sender, argb),
            Log,
            enabled: _options.StartupChatBannerEnabled);

        _useBuiltInModSettingsTab = _options.EnableBuiltInModSettingsTab && !_options.EnableModConfigMenu;
        if (_options.EnableModConfigMenu)
        {
            _mcmHostAdapter = new RegistryMcmHostAdapter(
                Loader,
                Mods,
                _options.ModsRootDirectory,
                StartupChatBanner,
                includeHostEntry: true);
            ModConfigMenu = new ModConfigMenuService(
                this,
                new McmServiceOptions
                {
                    HostAdapter = _mcmHostAdapter,
                    ModsRootDirectory = _options.ModsRootDirectory,
                    StartupBanner = StartupChatBanner,
                    InjectEscapeMenuButton = true,
                    EscapeMenuControlProvider = () => Screens.GetPanelControl(GamePanel.EscapeMenu),
                    TextPatchRegistrar = (path, patcher, prio) => FileOverlayService.RegisterTextPatch(path, patcher, prio),
                });
        }

        if (_useBuiltInModSettingsTab)
        {
            Loader.ModLoaded += HandleModSettingsTabSync;
            Loader.ModUnloaded += HandleModSettingsTabSyncUnload;
        }

        _systemChannel = Router.CreateChannel(MessageCodec.SystemChannel);
        _systemSubs.Add(_systemChannel.On<ServerHandshake>(HandleServerHandshake));
        _systemSubs.Add(_systemChannel.On<ServerUiCommand>(HandleServerUiCommand));
        _systemSubs.Add(_bridge.RegisterAreaLifecycleCallback(HandleNativeAreaEntered, HandleNativeAreaLeft));
        _bridge.SetShaderDiagCallback(HandleShaderDiagnostic);
        Tier1Handler = new ServerBridgeTier1Handler(
            _systemChannel,
            Scheduler,
            Screens,
            Input,
            Hover,
            Toasts,
            World,
            Stats,
            Lifecycle,
            ItemFilter,
            Camera,
            Ui,
            Tooltips,
            StashAffinity,
            Audio,
            StackExtension,
            Overlay,
            Clipboard,
            Chat,
            FileOverlayService,
            Scripts,
            Inventory,
            Buffs,
            Player,
            Terrain,
            PassiveTree,
            Log);

        // Passive S->C ##NM chat fallback listener when HostRuleset is primary so servers
        // sending either 0x2c9 ruleset packets OR ##NM chat lines (including ##NM chk chunks) reach client mods seamlessly.
        if (_options.TransportKind == NetTransportKind.HostRuleset)
        {
            _systemSubs.Add(_bridge.RegisterChatInterceptor((_, text) =>
            {
                if (Router.TransportInfo.Kind == NetTransportKind.ChatFallback)
                {
                    return false;
                }

                if (MessageCodec.TryDecodeServerChatChunk(text, out byte[]? chunkFrame) && chunkFrame is not null)
                {
                    if (_passiveChatChunkReassembler.TryProcessFrame(chunkFrame, out ModEnvelope? envFromChunks) && envFromChunks is not null)
                    {
                        Router.DispatchEnvelope(envFromChunks);
                    }

                    return true;
                }

                if (!MessageCodec.TryDecodeServerChatEnvelope(text, out ModEnvelope? env) || env is null)
                {
                    return false;
                }

                Router.DispatchEnvelope(env);
                return true;
            }));
        }

        _frameSub = _bridge.RegisterFrameCallback(OnFrame);
    }

    private void HandleOverlayTextureInvalidated(string virtualPath) =>
        Overlay.InvalidateGameTextureCache(virtualPath);

    private void HandleModSettingsTabSync(LoadedClientMod _) => RefreshBuiltInModSettingsTab();

    private void HandleModSettingsTabSyncUnload(ModUnloadResult _) => RefreshBuiltInModSettingsTab();

    internal void RefreshBuiltInModSettingsTab()
    {
        if (!_useBuiltInModSettingsTab || Volatile.Read(ref _disposed))
        {
            return;
        }

        bool anySettings = Loader.LoadedMods.Any(static m => !m.IsDisabled && m.SettingsService.HasSettings);
        if (anySettings)
        {
            if (_builtInModSettingsTabHandle is null &&
                !Overlay.RegisteredTabs.Any(static t =>
                    string.Equals(t.Descriptor.Id, "lece.mod_settings", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(t.Descriptor.OwnerModId, "host", StringComparison.OrdinalIgnoreCase)))
            {
                _builtInModSettingsTabHandle = Overlay.RegisterTab(
                    new OverlayTabDescriptor(
                        Id: "lece.mod_settings",
                        Label: LeceText.T("Mod Settings", "模组设置"),
                        Group: "MODS",
                        Order: 50,
                        Summary: LeceText.T("Auto-generated settings editor for loaded LECE mods", "为已加载的 LECE 模组自动生成的设置编辑器"),
                        OwnerModId: "host"),
                    ui =>
                    {
                        bool pushed = _builtInSettingsCjkFont.Push(ui);
                        try
                        {
                            ModSettingsService.DrawModSettingsImGuiTab(ui, Mods);
                        }
                        finally
                        {
                            if (pushed)
                            {
                                ui.PopFont();
                            }
                        }
                    });
            }
        }
        else
        {
            Interlocked.Exchange(ref _builtInModSettingsTabHandle, null)?.Dispose();
        }
    }

    internal string ResolveModDataDirectory(string modId, string modDirectory)
    {
        string safeId = SanitizeModIdForPath(modId);
        if (!string.IsNullOrWhiteSpace(_options.ModsRootDirectory))
        {
            return Path.Combine(Path.GetFullPath(_options.ModsRootDirectory), ".data", safeId);
        }

        string fullModDir = Path.GetFullPath(modDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(fullModDir);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            return Path.Combine(parent, ".data", safeId);
        }

        return Path.Combine(Path.GetTempPath(), "localexile-mod-data", safeId);
    }

    private static string SanitizeModIdForPath(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return "unknown";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        char[] chars = modId.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] is '/' or '\\')
            {
                chars[i] = '_';
            }
        }

        string cleaned = new string(chars);
        return cleaned is "." or ".." ? "_" : cleaned;
    }

    /// <summary>Starts the managed host runtime.</summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        if (_options.EnableHotReload &&
            !string.IsNullOrWhiteSpace(_options.ModsRootDirectory) &&
            Directory.Exists(_options.ModsRootDirectory))
        {
            try
            {
                _hotReloadWatcherHandle = Loader.WatchDirectoryForHotReload(_options.ModsRootDirectory, _options.HotReloadDebounce);
                Log("INFO", "loader", $"Hot-reload file watcher active on '{_options.ModsRootDirectory}' (debounce={_options.HotReloadDebounce.TotalMilliseconds:F0}ms).");
            }
            catch (Exception ex)
            {
                Log("WARN", "loader", $"Failed to start hot-reload watcher on '{_options.ModsRootDirectory}': {ex.Message}");
            }
        }

        if (_options.ControlPort > 0)
        {
            try
            {
                ControlServer = OverlayControlServer.Start(
                    this,
                    _options.ControlPort,
                    _options.ControlToken,
                    _options.ControlTokenDirectory,
                    Log);
            }
            catch (Exception ex)
            {
                Log("ERROR", "ctl", $"Failed to start loopback control server on port {_options.ControlPort}: {ex.Message}");
            }
        }

        Log("INFO", "host", $"NativeMods managed host started (SDK {SdkVersion.Current}, build {Addresses.BuildVersion}, transport {Router.TransportInfo.Kind}).");
    }

    /// <summary>
    /// Mounts (or remounts) a <c>Client/Mods/.merged-cache/</c> directory into <see cref="FileOverlayService"/>
    /// and loads its <c>content-row-map.json</c> into <see cref="Content"/>.
    /// </summary>
    public MergedCacheMountResult MountMergedCache(string mergedCacheDirectory, int priority = 500)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedCacheDirectory);
        var messages = new List<(string Level, string Category, string Message)>();
        MergedCacheMountResult result;
        lock (_mergedCacheGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mountingMergedCache)
                throw new InvalidOperationException("A merged cache mount is already in progress on this thread.");
            _mountingMergedCache = true;
            try
            {
                result = FileOverlayService.MountMergedCache(mergedCacheDirectory, priority: priority,
                    log: (level, category, message) => messages.Add((level, category, message)));
                MergedCacheMountResult? previous = MergedCacheMount;
                Content.SetRowMap(result.RowMap);
                Volatile.Write(ref _mergedCacheMount, result.Mounted ? result : null);
                _warnedEffectiveAreaMismatch = false;
                previous?.OverlayHandle?.Dispose();
            }
            finally
            {
                _mountingMergedCache = false;
            }
        }

        foreach (var (level, category, message) in messages) Log(level, category, message);
        return result;
    }

    private static string? ResolveMergedCacheDirectory(ClientHostOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.MergedCacheDirectory))
        {
            return options.MergedCacheDirectory;
        }

        string? envCache = Environment.GetEnvironmentVariable("LECE_MERGED_CACHE_DIR");
        if (string.IsNullOrWhiteSpace(envCache))
        {
            envCache = Environment.GetEnvironmentVariable("NATIVEMODS_MERGED_CACHE_DIR");
        }
        if (!string.IsNullOrWhiteSpace(envCache))
        {
            return envCache;
        }

        if (!string.IsNullOrWhiteSpace(options.ModsRootDirectory))
        {
            return Path.Combine(options.ModsRootDirectory, ".merged-cache");
        }

        string? envMods = Environment.GetEnvironmentVariable("LECE_MODS_DIR");
        if (string.IsNullOrWhiteSpace(envMods))
        {
            envMods = Environment.GetEnvironmentVariable("NATIVEMODS_MODS_DIR");
        }
        if (!string.IsNullOrWhiteSpace(envMods))
        {
            return Path.Combine(envMods, ".merged-cache");
        }

        return null;
    }

    /// <summary>Sends a <see cref="ClientHandshake"/> advertising the extender, SDK, client build, installed mods, and mounted content row map digest.</summary>
    public ClientHandshake SendHandshake()
    {
        ContentRowMap? rowMap;
        MergedCacheMountResult? mount;
        string? areaDigest;
        lock (_mergedCacheGate)
        {
            mount = MergedCacheMount;
            rowMap = _mountingMergedCache ? null : Content.RowMap;
            areaDigest = ReferenceEquals(rowMap, mount?.RowMap) ? rowMap?.AreaRowsDigest : null;
        }
        if (areaDigest is not null)
        {
            bool matches = mount?.VerifiedAreaTableHash is { } hash && FileOverlayService.IsEffectiveAreaTable(hash);
            bool warn = false;
            lock (_mergedCacheGate)
            {
                if (!ReferenceEquals(mount, MergedCacheMount) || !ReferenceEquals(rowMap, Content.RowMap))
                    areaDigest = null;
                else if (!matches)
                {
                    areaDigest = null;
                    warn = !_warnedEffectiveAreaMismatch;
                    _warnedEffectiveAreaMismatch = true;
                }
            }
            if (warn)
                Log("WARN", "content", "The effective WorldAreas table differs from the merged cache. Remove any competing WorldAreas overlay and restart the client.");
        }
        var handshake = new ClientHandshake(
            ExtenderVersion: _options.ExtenderVersion,
            SdkVersion: SdkVersion.Current,
            Build: Addresses.Build,
            BuildVersion: Addresses.BuildVersion,
            ProtocolVersion: SdkVersion.ProtocolVersion,
            InstalledMods: Loader.GetInstalledModSummaries(),
            Capabilities:
            [
                "ui.server-driven",
                "files.overlay",
                "geal.builtins",
                "rulesets.0x2c9",
                "chat.fallback",
                "screens.slots",
                "input.keybinds",
                "hover.items",
                "toasts.hud",
                "pregame.options",
                "world.entities",
                "stats.live",
                "lifecycle.areas",
                "itemfilter.live",
                "camera.projection",
                "content.row-map",
                "ui.rich-controls",
                "ui.item-grid",
                "tooltips.augment",
                "stash.affinity",
                "geal.native-builtins",
                "rulesets.native",
                "ui.custom-controls",
                "stacks.u32",
                "ui.compact-sockets",
                "audio.spatial",
                "world.play-effect",
                "overlay.imgui",
                "transport.chunking",
                "rpc.correlation",
                "platform.settings",
                "platform.ipc",
                "platform.dat-tables",
                "files.sprites",
                "files.text-patches",
                "tier1.overlay",
                "tier1.clipboard",
                "tier1.chat",
                "tier1.files",
                "tier1.scripts",
                "tier1.ui-ex",
                "tier1.phase5",
            ],
            ContentRowMapDigest: rowMap?.Digest)
        {
            AreaRowsDigest = areaDigest,
            GameplayContentDigest = rowMap?.GameplayDigest,
            CosmeticContentDigest = rowMap?.CosmeticDigest,
        };

        // Sent outside the gate. A remount after the recheck is no different from one after the send: on the
        // native bridge the digest is only ever the one bound to the table the game loaded at startup.
        // A synchronous reply sees the newest attempt. A success supersedes all older attempts.
        LinkedListNode<string?> attempt;
        lock (_handshakeSendGate)
            attempt = _areaSendAttempts.AddLast(areaDigest);
        try
        {
            _systemChannel.Send(handshake);
        }
        catch
        {
            lock (_handshakeSendGate)
                if (attempt.List is not null) _areaSendAttempts.Remove(attempt);
            throw;
        }
        lock (_handshakeSendGate)
        {
            while (attempt.Previous is not null)
                _areaSendAttempts.RemoveFirst();
        }
        return handshake;
    }

    /// <summary>Switches the active wire transport at runtime.</summary>
    public void SwitchTransport(NetTransportKind kind, byte? rulesetId = null)
    {
        IClientTransport next = CreateTransport(kind, rulesetId ?? _options.HostRulesetId);
        Router.SwitchTransport(next);
    }

    /// <summary>Advances the host by one frame (draining game-thread queue, ticking mods, custom controls, rulesets, and lifecycle).</summary>
    public void TickFrame(float deltaSeconds = 1f / 60f)
    {
        if (IsDisposed) return;

        if (_bridge is SimulatedNativeBridge sim)
        {
            sim.SimulateFrame(deltaSeconds);
            return;
        }

        _bridge.DrainGameThreadQueue(deltaSeconds);
        OnFrame(deltaSeconds);
    }

    /// <summary>Notifies lifecycle and rulesets that the client entered an area.</summary>
    public void NotifyAreaEntered(
        string areaId,
        uint seed = 0,
        IReadOnlyList<byte>? activeRulesets = null,
        AreaTransitionType? transitionType = null)
    {
        Screens.SyncInGameUiHandle();
        AreaInfo? liveArea = _bridge.GetAreaInfo();
        AreaTransitionType effectiveTransition = transitionType ?? liveArea?.TransitionType ?? AreaTransitionType.Exit;
        var args = new AreaEventArgs(areaId, seed, activeRulesets ?? [], effectiveTransition)
        {
            Area = liveArea,
        };
        Lifecycle.RaiseAreaEntered(args);
        Rulesets.NotifyAreaEntered(args);
    }

    private void HandleNativeAreaEntered(AreaInfo area)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Screens.SyncInGameUiHandle();
        byte[] byteRulesets = [.. area.ActiveRulesetIds.Where(id => id <= byte.MaxValue).Select(id => (byte)id)];
        uint seed = area.AreaSeed != 0 ? area.AreaSeed : area.Hash16;
        var args = new AreaEventArgs(area.AreaId, seed, byteRulesets, area.TransitionType) { Area = area };
        Lifecycle.RaiseAreaEntered(args);
        Rulesets.NotifyAreaEntered(args);
    }

    private void HandleNativeAreaLeft(string areaId)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        NotifyAreaLeft(areaId);
    }

    /// <summary>Notifies lifecycle and rulesets that the client left an area.</summary>
    public void NotifyAreaLeft(string areaId)
    {
        Screens.SyncInGameUiHandle();
        Rulesets.NotifyAreaLeft();
        Lifecycle.RaiseAreaLeft(areaId);
    }

    /// <summary>Notifies lifecycle that the client connected to an instance server.</summary>
    public void NotifyConnected() => Lifecycle.RaiseConnected();

    /// <summary>Notifies lifecycle that the client disconnected from an instance server.</summary>
    public void NotifyDisconnected(string? reason = null)
    {
        Screens.SyncInGameUiHandle();
        LastServerHandshake = null;
        Router.ResetHandshakeState();
        Tier1Handler.HandleDisconnected();
        StackExtension.HandleDisconnected();
        Toasts.HandleDisconnected();
        Tooltips.HandleDisconnected();
        AtlasAscendancy.HandleDisconnected();
        Lifecycle.RaiseDisconnected(reason);
    }

    internal void Log(string level, string source, string message)
    {
        Overlay?.RecordManagedLog(level, source, message);
        _options.LogSink?.Invoke(level, source, message);
    }

    private IClientTransport CreateTransport(NetTransportKind kind, byte rulesetId) => kind switch
    {
        NetTransportKind.HostRuleset => new HostRulesetTransport(_bridge, rulesetId),
        NetTransportKind.ChatFallback => new ChatFallbackTransport(_bridge),
        _ => new HostRulesetTransport(_bridge, rulesetId),
    };

    // Automatic handshakes not answered on the current connection: the interval doubles from its start up to ten seconds
    // and stays there (a server without the ServerBridge never answers, and resending every 1.5 s cost a send and a log
    // line each time; one that loads the ServerBridge later is still found).
    private int _unansweredHandshakes;
    private ulong _unansweredForToken;

    private TimeSpan NextHandshakeInterval(TimeSpan first)
    {
        double seconds = first.TotalSeconds * Math.Pow(2, Math.Min(_unansweredHandshakes, 3));
        return TimeSpan.FromSeconds(Math.Min(seconds, 10));
    }

    private void OnFrame(float deltaSeconds)
    {
        // The bridge may have captured this callback before unregistration.
        if (IsDisposed) return;

        long frame = Interlocked.Increment(ref _frameCount);
        if (frame is 1 or 5 or 60 or 120)
        {
            Log("INFO", "host", $"Managed frame tick #{frame} (dt={deltaSeconds:F4}s, loadedMods={Loader.LoadedMods.Count}).");
        }

        // Lifecycle, timer and key handlers run before Screens.Tick: drop handles into a freed HUD first (closes stay queued).
        Screens.SyncInGameUiHandle();

        // Track live InstanceClient socket changes across area transitions (e.g. Lioneye's Watch -> The Coast)
        // and reconnects so every new Gateway TCP session immediately receives a fresh ClientHandshake.
        if (_bridge.SupportsConnectionToken)
        {
            bool shouldPoll = _bridge is not NativeShimBridge
                || _lastConnPollTimestamp == 0
                || Stopwatch.GetElapsedTime(_lastConnPollTimestamp) >= TimeSpan.FromMilliseconds(100);

            if (shouldPoll)
            {
                _lastConnPollTimestamp = Stopwatch.GetTimestamp();
                ulong currentToken = _bridge.GetActiveConnectionToken();

                if (currentToken != _lastObservedConnectionToken)
                {
                    ulong prevToken = _lastObservedConnectionToken;
                    _lastObservedConnectionToken = currentToken;

                    if (currentToken != 0)
                    {
                        _disconnectedSinceTimestamp = 0;
                        // Always clear the auto-handshake cooldown when a new encrypted connection token appears
                        // (including an immediate reconnect after a refused/unanswered pre-area attempt).
                        Interlocked.Exchange(ref _lastAutoHandshakeTimestamp, 0);
                        if (prevToken != 0 || LastServerHandshake is not null)
                        {
                            LastServerHandshake = null;
                            Router.ResetHandshakeState();
                            _handshakeConnectionToken = 0;
                            Log("INFO", "host", $"Detected new instance connection (token=0x{currentToken:X16}, prev=0x{prevToken:X16}); resetting handshake state for automatic re-handshake.");
                        }

                        if (!_isLiveConnected)
                        {
                            // May fire pre-area once S->C 0x0011 encrypts App+0x340 (before S->C 0x001d promotes it to App+0x348).
                            _isLiveConnected = true;
                            NotifyConnected();
                        }
                    }
                    else
                    {
                        Interlocked.Exchange(ref _lastAutoHandshakeTimestamp, 0);
                        if (LastServerHandshake is not null)
                        {
                            LastServerHandshake = null;
                            Router.ResetHandshakeState();
                            _handshakeConnectionToken = 0;
                        }

                        if (_isLiveConnected && _disconnectedSinceTimestamp == 0)
                        {
                            _disconnectedSinceTimestamp = Stopwatch.GetTimestamp();
                        }
                    }
                }

                if (_isLiveConnected && _lastObservedConnectionToken == 0 && _disconnectedSinceTimestamp != 0)
                {
                    if (_options.DisconnectDebounce <= TimeSpan.Zero ||
                        Stopwatch.GetElapsedTime(_disconnectedSinceTimestamp) >= _options.DisconnectDebounce)
                    {
                        _isLiveConnected = false;
                        _disconnectedSinceTimestamp = 0;
                        Log("INFO", "host", "Instance connection closed; notifying lifecycle listeners of disconnect.");
                        NotifyDisconnected("instance-disconnected");
                    }
                }
            }

            if (_lastObservedConnectionToken != 0 &&
                (LastServerHandshake is null || _handshakeConnectionToken != _lastObservedConnectionToken))
            {
                if (_unansweredForToken != _lastObservedConnectionToken)
                {
                    _unansweredForToken = _lastObservedConnectionToken;
                    _unansweredHandshakes = 0;
                }

                long lastTs = Interlocked.Read(ref _lastAutoHandshakeTimestamp);
                if (lastTs == 0 || Stopwatch.GetElapsedTime(lastTs) >= NextHandshakeInterval(TimeSpan.FromMilliseconds(1500)))
                {
                    Interlocked.Exchange(ref _lastAutoHandshakeTimestamp, Stopwatch.GetTimestamp());
                    try
                    {
                        SendHandshake();
                        _unansweredHandshakes++;
                        Log("INFO", "host", $"Sent automatic live ClientHandshake on frame #{frame} (token=0x{_lastObservedConnectionToken:X16}, mods={Loader.LoadedMods.Count}).");
                    }
                    catch
                    {
                        // Socket may still be completing its initial TCP handshake; retry on next interval.
                    }
                }
            }
        }
        else if (_bridge is NativeShimBridge && LastServerHandshake is null && frame >= 30)
        {
            // Fallback for minimal mock ABI tables that omit GetActiveConnectionToken.
            long lastTs = Interlocked.Read(ref _lastAutoHandshakeTimestamp);
            if (lastTs == 0 || Stopwatch.GetElapsedTime(lastTs) >= NextHandshakeInterval(TimeSpan.FromSeconds(2)))
            {
                Interlocked.Exchange(ref _lastAutoHandshakeTimestamp, Stopwatch.GetTimestamp());
                try
                {
                    SendHandshake();
                    _unansweredHandshakes++;
                    Log("INFO", "host", $"Sent automatic live ClientHandshake on frame #{frame} (mods={Loader.LoadedMods.Count}).");
                }
                catch
                {
                    // Expected before entering an instance (login / character select has no InstanceClient socket yet).
                }
            }
        }

        if (IsDisposed) return;
        _gameThreadScheduler.TickTimers(deltaSeconds);
        Input.Tick(deltaSeconds);
        Screens.Tick();
        Hover.Tick();
        Toasts.Tick(deltaSeconds);
        // A frame callback can replace this runtime on the same audio backend.
        // Leave the successor's pending gains and stop retries for its own frame.
        if (IsDisposed) return;
        Audio.TickSpatialChannels();
        if (IsDisposed) return;
        Player.TickActionEvents();
        if (IsDisposed) return;
        Lifecycle.RaiseFrame(deltaSeconds);
        Loader.TickAllMods(deltaSeconds);
        AtlasAscendancy.Tick();
        Ui.TickCustomControls(deltaSeconds);
        Rulesets.NotifyFrame(deltaSeconds);
        StartupChatBanner.Tick();
        ModConfigMenu?.Tick();
        Overlay.Tick();
    }

    private void HandleServerHandshake(ServerHandshake handshake)
    {
        LastServerHandshake = handshake;
        _handshakeConnectionToken = _lastObservedConnectionToken;
        Router.NotifyHandshakeCompleted(handshake);
        Log("INFO", "host", $"Handshake acknowledged by server {handshake.ServerVersion} (preferred transport {handshake.PreferredTransport}, token=0x{_handshakeConnectionToken:X16}).");
        if (handshake.ExpectedGameplayContentDigest is { } expectedGameplay &&
            !string.Equals(Content.RowMap?.GameplayDigest, expectedGameplay, StringComparison.OrdinalIgnoreCase))
        {
            Log("WARN", "host", $"Gameplay content differs from the server (server {expectedGameplay}, client {Content.RowMap?.GameplayDigest ?? "none"}).");
        }
        if (handshake.ExpectedAreaRowsDigest is { } expectedAreas && IsSha256Hex(expectedAreas))
        {
            string? mine;
            lock (_handshakeSendGate)
                mine = _areaSendAttempts.Last?.Value;
            bool same = string.Equals(mine, expectedAreas, StringComparison.OrdinalIgnoreCase);
            Log(same ? "INFO" : "WARN", "host", same
                ? $"Mod area rows match the server's ({expectedAreas})."
                : $"Mod area rows differ from the server's (server {expectedAreas}, client {mine ?? "none"}): the server may refuse entry to its mod areas.");
        }
        HandshakeCompleted?.Invoke(handshake);
    }

    internal static bool IsSha256Hex(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    internal const string AreaCacheRebuildHint =
        "Rebuild the cache with the full patch set: reinstall an installed mod with stock data for a deployment-managed cache, " +
        "or run `nativemods merge` with every original patch for a standalone cache. See the content and assets guide for commands.";

    internal void HandleServerUiCommand(ServerUiCommand cmd)
    {
        switch (cmd.Kind)
        {
            case ServerUiCommandKind.OpenWindow:
                if (!string.IsNullOrWhiteSpace(cmd.VirtualPath))
                {
                    Ui.Load(cmd.VirtualPath, string.IsNullOrWhiteSpace(cmd.WindowId) ? null : cmd.WindowId);
                }
                break;

            case ServerUiCommandKind.CloseWindow:
                if (!string.IsNullOrWhiteSpace(cmd.WindowId))
                {
                    Ui.CloseWindow(cmd.WindowId);
                }
                break;

            case ServerUiCommandKind.ReloadWindow:
                if (!string.IsNullOrWhiteSpace(cmd.WindowId))
                {
                    Ui.ReloadWindow(cmd.WindowId);
                }
                break;

            case ServerUiCommandKind.SetText:
                if (FindTargetControl(cmd.WindowId, cmd.ControlPath) is { } textTarget)
                {
                    textTarget.Text = cmd.Value ?? string.Empty;
                }
                break;

            case ServerUiCommandKind.SetVisible:
                if (FindTargetControl(cmd.WindowId, cmd.ControlPath) is { } visTarget && cmd.BoolValue.HasValue)
                {
                    visTarget.Visible = cmd.BoolValue.Value;
                }
                break;

            case ServerUiCommandKind.SetProperty:
                if (FindTargetControl(cmd.WindowId, cmd.ControlPath) is { } propTarget && !string.IsNullOrWhiteSpace(cmd.PropertyName))
                {
                    propTarget.SetProperty(cmd.PropertyName, cmd.Value ?? string.Empty);
                }
                break;

            case ServerUiCommandKind.SubscribeEvent:
                WireServerUiEvent(cmd);
                break;

            case ServerUiCommandKind.PlayAudio:
                if (!string.IsNullOrWhiteSpace(cmd.Value))
                {
                    if (cmd.Value.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                    {
                        Audio.PlaySoundFile(cmd.Value);
                    }
                    else
                    {
                        Audio.PlayEvent(cmd.Value);
                    }
                }
                break;

            case ServerUiCommandKind.PlayEffect:
                if (!string.IsNullOrWhiteSpace(cmd.Value) && uint.TryParse(cmd.ControlPath, out uint objId))
                {
                    World.PlayEffect(objId, cmd.Value);
                }
                break;
        }
    }

    private IUiControl? FindTargetControl(string windowId, string? controlPath)
    {
        IUiWindow? window = !string.IsNullOrWhiteSpace(windowId)
            ? Ui.GetWindow(windowId)
            : Ui.OpenWindows.FirstOrDefault();

        if (window is null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(controlPath) ? window : window.Find(controlPath);
    }

    private void WireServerUiEvent(ServerUiCommand cmd)
    {
        string eventName = cmd.EventName ?? "Clicked";
        string controlPath = cmd.ControlPath ?? string.Empty;
        string windowId = !string.IsNullOrWhiteSpace(cmd.WindowId)
            ? cmd.WindowId
            : (Ui.OpenWindows.FirstOrDefault()?.Id ?? string.Empty);

        var key = (windowId, controlPath, eventName);
        if (_subscribedUiEvents.ContainsKey(key))
        {
            return;
        }

        IUiControl? control = FindTargetControl(windowId, controlPath);
        if (control is null)
        {
            return;
        }

        Action? detach = null;
        if (control is IButton button && string.Equals(eventName, "Clicked", StringComparison.OrdinalIgnoreCase))
        {
            void OnClicked() => _systemChannel.Send(new ClientUiEventNotification(windowId, controlPath, "Clicked"));
            button.Clicked += OnClicked;
            detach = () => button.Clicked -= OnClicked;
        }
        else if (control is ICheckBox checkBox && string.Equals(eventName, "CheckedChanged", StringComparison.OrdinalIgnoreCase))
        {
            void OnChecked(bool isChecked) => _systemChannel.Send(new ClientUiEventNotification(windowId, controlPath, "CheckedChanged", isChecked ? "true" : "false"));
            checkBox.CheckedChanged += OnChecked;
            detach = () => checkBox.CheckedChanged -= OnChecked;
        }
        else if (control is ITextBox textBox && string.Equals(eventName, "Submitted", StringComparison.OrdinalIgnoreCase))
        {
            void OnSubmitted(string value) => _systemChannel.Send(new ClientUiEventNotification(windowId, controlPath, "Submitted", value));
            textBox.Submitted += OnSubmitted;
            detach = () => textBox.Submitted -= OnSubmitted;
        }
        else if (control is ITextBox textBox2 && string.Equals(eventName, "TextChanged", StringComparison.OrdinalIgnoreCase))
        {
            void OnTextChanged(string value) => _systemChannel.Send(new ClientUiEventNotification(windowId, controlPath, "TextChanged", value));
            textBox2.TextChanged += OnTextChanged;
            detach = () => textBox2.TextChanged -= OnTextChanged;
        }
        else if (control is IComboBox comboBox && string.Equals(eventName, "SelectionChanged", StringComparison.OrdinalIgnoreCase))
        {
            void OnSelectionChanged(int index) => _systemChannel.Send(new ClientUiEventNotification(windowId, controlPath, "SelectionChanged", index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            comboBox.SelectionChanged += OnSelectionChanged;
            detach = () => comboBox.SelectionChanged -= OnSelectionChanged;
        }
        else if (control is ITabContainer tabContainer && string.Equals(eventName, "ActiveTabChanged", StringComparison.OrdinalIgnoreCase))
        {
            void OnActiveTabChanged(int index) => _systemChannel.Send(new ClientUiEventNotification(windowId, controlPath, "ActiveTabChanged", index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            tabContainer.ActiveTabChanged += OnActiveTabChanged;
            detach = () => tabContainer.ActiveTabChanged -= OnActiveTabChanged;
        }

        if (detach is not null)
        {
            _subscribedUiEvents[key] = detach;
        }
    }

    private void DetachWindowUiEvents(string windowId)
    {
        if (string.IsNullOrWhiteSpace(windowId) || _subscribedUiEvents.Count == 0)
        {
            return;
        }

        var keys = _subscribedUiEvents.Keys
            .Where(k => string.Equals(k.WindowId, windowId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var k in keys)
        {
            if (_subscribedUiEvents.Remove(k, out Action? detach))
            {
                detach();
            }
        }
    }

    private void DetachControlSubtreeUiEvents(string windowId, string controlPath)
    {
        if (string.IsNullOrWhiteSpace(windowId) || string.IsNullOrWhiteSpace(controlPath) || _subscribedUiEvents.Count == 0)
        {
            return;
        }

        string prefix = controlPath + ".";
        var keys = _subscribedUiEvents.Keys
            .Where(k => string.Equals(k.WindowId, windowId, StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(k.ControlPath, controlPath, StringComparison.OrdinalIgnoreCase) ||
                         k.ControlPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        foreach (var k in keys)
        {
            if (_subscribedUiEvents.Remove(k, out Action? detach))
            {
                detach();
            }
        }
    }

    internal event Action<uint, uint, string>? ShaderDiagnosticReceived;

    private void HandleShaderDiagnostic(uint categoryHash, uint level, string message)
    {
        if (Volatile.Read(ref _disposed) || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        string hostLevel = level >= 2u ? "ERROR" : "WARN";
        Log(hostLevel, $"shader:0x{categoryHash:X8}", message);

        try
        {
            ShaderDiagnosticReceived?.Invoke(categoryHash, level, message);
        }
        catch
        {
            // Diagnostic subscribers (e.g. SSE stream) must never break the native callback path.
        }

        foreach (LoadedClientMod mod in Loader.LoadedMods)
        {
            string modId = mod.Manifest.Id;
            if (!string.IsNullOrWhiteSpace(modId) &&
                message.Contains(modId, StringComparison.OrdinalIgnoreCase))
            {
                Log(hostLevel, modId, $"[shader] {message}");
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        Audio.RetireFrames();
        _bridge.SetShaderDiagCallback(null);
        Loader.ModLoaded -= HandleModSettingsTabSync;
        Loader.ModUnloaded -= HandleModSettingsTabSyncUnload;
        FileOverlayService.AssetInvalidated -= StashTabViews.HandleAssetInvalidated;
        FileOverlayService.AssetInvalidated -= HandleOverlayTextureInvalidated;
        FileOverlayService.AssetInvalidated -= DatTables.HandleAssetInvalidated;
        Ui.WindowTreeInvalidated -= DetachWindowUiEvents;
        Ui.ControlSubtreeRemoved -= DetachControlSubtreeUiEvents;

        foreach (Action detach in _subscribedUiEvents.Values.ToArray())
        {
            detach();
        }

        _subscribedUiEvents.Clear();

        foreach (IDisposable sub in _systemSubs)
        {
            sub.Dispose();
        }

        _systemSubs.Clear();
        (_systemChannel as IDisposable)?.Dispose();
        RegistrationCleanup.DisposeAll([_frameSub]);
        Interlocked.Exchange(ref _hotReloadWatcherHandle, null)?.Dispose();
        Interlocked.Exchange(ref _builtInModSettingsTabHandle, null)?.Dispose();
        _builtInSettingsCjkFont.Dispose();
        lock (_mergedCacheGate)
        {
            Content.SetRowMap(null);
            Interlocked.Exchange(ref _mergedCacheMount, null)?.OverlayHandle?.Dispose();
        }
        Interlocked.Exchange(ref _stashTabViewRenderer, null)?.Dispose();
        Interlocked.Exchange(ref _customUiDrawableRenderer, null)?.Dispose();
        ControlServer?.Dispose();
        ControlServer = null;
        ModConfigMenu?.Dispose();
        _mcmHostAdapter?.Dispose();
        StartupChatBanner.Dispose();
        Tier1Handler.Dispose();
        Loader.Dispose();
        GealBuiltins.Shutdown();
        Rulesets.Shutdown();
        UiControls.Shutdown();
        Overlay.Dispose();
        StackExtension.Dispose();
        Ui.ResetCompactSockets();
        StashTabViews.Dispose();
        StashAffinity.Dispose();
        Tooltips.Dispose();
        Camera.Dispose();
        ItemFilter.Dispose();
        Player.Dispose();
        Buffs.Dispose();
        AtlasWidgets.Dispose();
        AtlasAscendancy.Dispose();
        AtlasExtensions.Dispose();
        LeagueCategory.Dispose();
        CrucibleForge.Dispose();
        World.Dispose();
        Stats.Dispose();
        Toasts.Dispose();
        Ui.ShutdownRuntime();
        Screens.Dispose();
        _inputOptionsRows?.Dispose();
        Input.Dispose();
        PreGame.Dispose();
        Router.Dispose();
    }

    /// <summary>
    /// Live <see cref="IMcmHostAdapter"/> bridging <see cref="ModConfigMenuService"/> directly onto
    /// <see cref="IModRegistryService"/> and <see cref="IModSettingsService"/> so saves/resets raise
    /// <see cref="IModSettingsService.Changed"/> live while delegating built-in <c>lece.host</c> settings
    /// and rich <c>settings.json</c> schema parsing to <see cref="LoaderMcmHostAdapter"/>.
    /// </summary>
    private sealed class RegistryMcmHostAdapter : IMcmHostAdapter, IDisposable
    {
        private readonly LoaderMcmHostAdapter _fallback;
        private readonly IModRegistryService _mods;
        private bool _disposed;

        public RegistryMcmHostAdapter(
            ClientModLoader loader,
            IModRegistryService mods,
            string? modsRootDirectory,
            StartupChatBannerService? startupBanner,
            bool? includeHostEntry)
        {
            _mods = mods ?? throw new ArgumentNullException(nameof(mods));
            _fallback = new LoaderMcmHostAdapter(loader, modsRootDirectory, startupBanner, includeHostEntry);
            _fallback.ModsChanged += OnFallbackModsChanged;
        }

        public event Action? ModsChanged;

        public IReadOnlyList<McmModEntry> GetMods()
        {
            var list = new List<McmModEntry>();
            foreach (McmModEntry entry in _fallback.GetMods())
            {
                if (entry.IsHostBuiltIn)
                {
                    list.Add(entry);
                }
            }

            foreach (ModInfo mod in _mods.GetLoadedMods().OrderBy(static m => m.Name, StringComparer.OrdinalIgnoreCase))
            {
                McmSettingsSchema? schema = GetSettingsSchema(mod.Id);
                list.Add(new McmModEntry(
                    Id: mod.Id,
                    Name: string.IsNullOrWhiteSpace(mod.DisplayNameOrName) ? mod.Id : mod.DisplayNameOrName,
                    Version: mod.Version,
                    Author: mod.Author,
                    Description: mod.DisplayDescriptionOrDescription,
                    ModDirectory: mod.ModDirectory,
                    ModDataDirectory: mod.ModDataDirectory,
                    Generation: mod.Generation,
                    Enabled: !mod.IsDisabled,
                    IsDisabled: mod.IsDisabled,
                    DisabledReason: mod.DisabledReason,
                    FaultCount: mod.FaultCount,
                    LastFaultMessage: mod.LastFault is null ? null : $"{mod.LastFault.GetType().Name}: {mod.LastFault.Message}",
                    Depends: mod.Depends,
                    OptionalDepends: mod.OptionalDepends,
                    Conflicts: mod.Conflicts,
                    HasSettings: mod.HasSettings || (schema is { Fields.Count: > 0 }),
                    IsHostBuiltIn: false,
                    AvgFrameMicroseconds: mod.Profiler.AverageFrameMicroseconds,
                    PeakFrameMicroseconds: mod.Profiler.PeakFrameMicroseconds,
                    AvgOverlayMicroseconds: mod.Profiler.AverageOverlayMicroseconds)
                {
                    CanonicalName = mod.Name,
                    CanonicalDescription = mod.Description,
                });
            }

            return list;
        }

        public McmSettingsSchema? GetSettingsSchema(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId))
            {
                return null;
            }

            McmSettingsSchema? parsed = _fallback.GetSettingsSchema(modId);
            if (parsed is not null)
            {
                return parsed;
            }

            if (string.Equals(modId, LoaderMcmHostAdapter.HostModId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            ModSettingsSchema? inferred = _mods.GetModSettings(modId)?.Schema;
            return inferred is { Fields.Count: > 0 } ? ConvertModSettingsSchema(inferred) : null;
        }

        public IReadOnlyDictionary<string, JsonNode?> GetCommittedSettings(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId) ||
                string.Equals(modId, LoaderMcmHostAdapter.HostModId, StringComparison.OrdinalIgnoreCase))
            {
                return _fallback.GetCommittedSettings(modId);
            }

            McmSettingsSchema? schema = GetSettingsSchema(modId);
            if (schema is null)
            {
                return new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            }

            IModSettingsService? svc = _mods.GetModSettings(modId);
            if (svc is null)
            {
                return _fallback.GetCommittedSettings(modId);
            }

            var result = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (McmSettingField field in schema.Fields)
            {
                result[field.Key] = field.DefaultValue?.DeepClone();
            }

            IReadOnlyDictionary<string, object?> raw = svc.GetRawValues();
            var flattened = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object?> kv in raw)
            {
                JsonNode? node = RawObjectToJsonNode(kv.Value);
                flattened[kv.Key] = node;
                if (node is JsonObject obj)
                {
                    FlattenJsonObject(obj, kv.Key, flattened);
                }
            }

            // Apply renamed-key migration first, then explicit current-key overrides.
            foreach (KeyValuePair<string, string> rename in schema.EffectiveRenamed)
            {
                if (result.ContainsKey(rename.Value) &&
                    !flattened.ContainsKey(rename.Value) &&
                    flattened.TryGetValue(rename.Key, out JsonNode? oldNode))
                {
                    result[rename.Value] = oldNode?.DeepClone();
                }
            }

            foreach (McmSettingField field in schema.Fields)
            {
                if (flattened.TryGetValue(field.Key, out JsonNode? valNode))
                {
                    result[field.Key] = valNode?.DeepClone();
                }
            }

            return result;
        }

        public void SaveSettings(string modId, IReadOnlyDictionary<string, JsonNode?> values)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modId);
            ArgumentNullException.ThrowIfNull(values);

            if (string.Equals(modId, LoaderMcmHostAdapter.HostModId, StringComparison.OrdinalIgnoreCase))
            {
                _fallback.SaveSettings(modId, values);
                return;
            }

            IModSettingsService? svc = _mods.GetModSettings(modId);
            if (svc is null)
            {
                _fallback.SaveSettings(modId, values);
                return;
            }

            var rawValues = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> kv in values)
            {
                rawValues[kv.Key] = JsonNodeToRawObject(kv.Value);
            }

            svc.SaveRawValues(rawValues);
        }

        public void ResetSettings(string modId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modId);

            if (string.Equals(modId, LoaderMcmHostAdapter.HostModId, StringComparison.OrdinalIgnoreCase))
            {
                _fallback.ResetSettings(modId);
                return;
            }

            IModSettingsService? svc = _mods.GetModSettings(modId);
            if (svc is null)
            {
                _fallback.ResetSettings(modId);
                return;
            }

            svc.Reset();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _fallback.ModsChanged -= OnFallbackModsChanged;
            _fallback.Dispose();
        }

        private void OnFallbackModsChanged() => ModsChanged?.Invoke();

        private static McmSettingsSchema ConvertModSettingsSchema(ModSettingsSchema source)
        {
            var fields = new List<McmSettingField>(source.Fields.Count);
            foreach (ModSettingField f in source.Fields)
            {
                McmSettingKind kind = f.Kind switch
                {
                    ModSettingKind.Bool => McmSettingKind.Bool,
                    ModSettingKind.Int => McmSettingKind.Integer,
                    ModSettingKind.Float => McmSettingKind.Number,
                    ModSettingKind.String => McmSettingKind.String,
                    ModSettingKind.Choice => McmSettingKind.Choice,
                    ModSettingKind.MultiChoice => McmSettingKind.Choices,
                    ModSettingKind.Range => McmSettingKind.Range,
                    _ => McmSettingKind.Json,
                };

                List<McmChoiceOption>? options = null;
                if (f.Choices is { Count: > 0 })
                {
                    options = new List<McmChoiceOption>(f.Choices.Count);
                    for (int i = 0; i < f.Choices.Count; i++)
                    {
                        string val = f.Choices[i];
                        string label = f.ChoiceLabels is not null && i < f.ChoiceLabels.Count
                            ? f.ChoiceLabels[i]
                            : val;
                        options.Add(new McmChoiceOption(val, label));
                    }
                }

                Dictionary<string, JsonNode?>? whenMap = null;
                if (f.When is { Count: > 0 })
                {
                    whenMap = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, object?> kv in f.When)
                    {
                        whenMap[kv.Key] = RawObjectToJsonNode(kv.Value);
                    }
                }

                fields.Add(new McmSettingField(
                    Key: f.Key,
                    Label: f.Label,
                    Kind: kind,
                    DefaultValue: RawObjectToJsonNode(f.DefaultValue),
                    Description: f.Description,
                    Category: f.Category,
                    Min: f.Min,
                    Max: f.Max,
                    Step: f.Step,
                    Unit: f.Unit,
                    Options: options,
                    When: whenMap));
            }

            return new McmSettingsSchema(source.ModId, source.Title, fields);
        }

        private static void FlattenJsonObject(JsonObject obj, string prefix, Dictionary<string, JsonNode?> target)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in obj)
            {
                string key = $"{prefix}.{kv.Key}";
                target[key] = kv.Value;
                if (kv.Value is JsonObject child)
                {
                    FlattenJsonObject(child, key, target);
                }
            }
        }

        private static JsonNode? RawObjectToJsonNode(object? value)
        {
            switch (value)
            {
                case null:
                    return null;
                case JsonNode node:
                    return node.DeepClone();
                case bool b:
                    return JsonValue.Create(b);
                case int i:
                    return JsonValue.Create(i);
                case long l:
                    return JsonValue.Create(l);
                case float f:
                    return JsonValue.Create(f);
                case double d:
                    return JsonValue.Create(d);
                case decimal dec:
                    return JsonValue.Create(dec);
                case string s:
                    return JsonValue.Create(s);
                case JsonElement el:
                    return JsonNode.Parse(el.GetRawText());
                case IReadOnlyDictionary<string, object?> dict:
                {
                    var obj = new JsonObject();
                    foreach (KeyValuePair<string, object?> kv in dict)
                    {
                        obj[kv.Key] = RawObjectToJsonNode(kv.Value);
                    }

                    return obj;
                }
                case IDictionary rawDict:
                {
                    var obj = new JsonObject();
                    foreach (DictionaryEntry entry in rawDict)
                    {
                        string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                        obj[key] = RawObjectToJsonNode(entry.Value);
                    }

                    return obj;
                }
                case IEnumerable seq:
                {
                    var arr = new JsonArray();
                    foreach (object? item in seq)
                    {
                        arr.Add(RawObjectToJsonNode(item));
                    }

                    return arr;
                }
                default:
                    return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
        }

        private static JsonElement? JsonNodeToRawObject(JsonNode? node)
        {
            if (node is null)
            {
                return null;
            }

            // Round-trip through JsonDocument/JsonElement (zero reflection / zero ALC pinning)
            // so ModSettingsService.NormalizeRawValue preserves bool, long, double, string, arrays, and objects cleanly.
            using JsonDocument doc = JsonDocument.Parse(node.ToJsonString());
            return doc.RootElement.Clone();
        }
    }
}
