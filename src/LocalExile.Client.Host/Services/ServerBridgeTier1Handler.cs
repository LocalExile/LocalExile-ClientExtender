using System.Text.RegularExpressions;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Client-side dispatcher for Tier 1 <c>ServerBridge 0.3.0</c>/<c>0.4.0</c> commands arriving on <see cref="MessageCodec.SystemChannel"/>.
/// Wires server-only single-<c>.cs</c> mods directly to <see cref="ScreensService"/>, <see cref="InputService"/>,
/// <see cref="HoverService"/>, <see cref="ToastService"/>, <see cref="WorldService"/>, <see cref="StatsService"/>,
/// <see cref="GameLifecycle"/>, <see cref="ItemFilterService"/>, and <see cref="CameraService"/> on the game thread,
/// and tears down all server-owned client resources cleanly on session disconnect or host disposal.
/// </summary>
public sealed partial class ServerBridgeTier1Handler : IDisposable
{
    private const string ServerBridgeModOwner = "server-bridge";

    // Phase 1 (0.3.0)
    private const string MsgRegisterSlotButton = "Tier1RegisterSlotButton";
    private const string MsgRemoveSlotButton = "Tier1RemoveSlotButton";
    private const string MsgSlotButtonClick = "Tier1SlotButtonClick";
    private const string MsgShowToast = "Tier1ShowToast";
    private const string MsgRegisterHotkey = "Tier1RegisterHotkey";
    private const string MsgUnregisterHotkey = "Tier1UnregisterHotkey";
    private const string MsgHotkeyTriggered = "Tier1HotkeyTriggered";
    private const string MsgQueryScreenState = "Tier1QueryScreenState";
    private const string MsgScreenStateResponse = "Tier1ScreenStateResponse";
    private const string MsgSetScreenSubscription = "Tier1SetScreenSubscription";
    private const string MsgScreenStateChanged = "Tier1ScreenStateChanged";
    private const string MsgQueryHoverState = "Tier1QueryHoverState";
    private const string MsgHoverStateResponse = "Tier1HoverStateResponse";
    private const string MsgSetHoverSubscription = "Tier1SetHoverSubscription";
    private const string MsgHoverStateChanged = "Tier1HoverStateChanged";

    // Phase 2 (0.4.0)
    private const string MsgQueryWorldEntities = "Tier1QueryWorldEntities";
    private const string MsgWorldEntitiesResponse = "Tier1WorldEntitiesResponse";
    private const string MsgQueryLocalPlayer = "Tier1QueryLocalPlayer";
    private const string MsgLocalPlayerResponse = "Tier1LocalPlayerResponse";
    private const string MsgQueryEntityStats = "Tier1QueryEntityStats";
    private const string MsgEntityStatsResponse = "Tier1EntityStatsResponse";
    private const string MsgQueryStat = "Tier1QueryStat";
    private const string MsgStatResponse = "Tier1StatResponse";
    private const string MsgQueryAreaInfo = "Tier1QueryAreaInfo";
    private const string MsgAreaInfoResponse = "Tier1AreaInfoResponse";
    private const string MsgSetAreaSubscription = "Tier1SetAreaSubscription";
    private const string MsgAreaChanged = "Tier1AreaChanged";
    private const string MsgQueryItemFilterState = "Tier1QueryItemFilterState";
    private const string MsgItemFilterStateResponse = "Tier1ItemFilterStateResponse";
    private const string MsgReloadItemFilter = "Tier1ReloadItemFilter";
    private const string MsgReloadItemFilterResponse = "Tier1ReloadItemFilterResponse";
    private const string MsgEvaluateWorldItemFilter = "Tier1EvaluateWorldItemFilter";
    private const string MsgEvaluateWorldItemFilterResponse = "Tier1EvaluateWorldItemFilterResponse";
    private const string MsgSetFilterSubscription = "Tier1SetFilterSubscription";
    private const string MsgFilterReloaded = "Tier1FilterReloaded";
    private const string MsgQueryCameraState = "Tier1QueryCameraState";
    private const string MsgCameraStateResponse = "Tier1CameraStateResponse";
    private const string MsgSetCameraZoomOverride = "Tier1SetCameraZoomOverride";

    // Phase 4 + 5 (1.2.0)
    private const string MsgShowTooltip = "Tier1ShowTooltip";
    private const string MsgHideTooltip = "Tier1HideTooltip";
    private const string MsgRegisterItemTooltipRule = "Tier1RegisterItemTooltipRule";
    private const string MsgRemoveItemTooltipRule = "Tier1RemoveItemTooltipRule";
    private const string MsgRegisterStashAffinityRoute = "Tier1RegisterStashAffinityRoute";
    private const string MsgRemoveStashAffinityRoute = "Tier1RemoveStashAffinityRoute";
    private const string MsgSetPictureTexture = "Tier1SetPictureTexture";
    private const string MsgSetComboBoxSelected = "Tier1SetComboBoxSelected";
    private const string MsgSelectTab = "Tier1SelectTab";
    private const string MsgCreateItemGrid = "Tier1CreateItemGrid";
    private const string MsgSetGridItem = "Tier1SetGridItem";
    private const string MsgRemoveGridItem = "Tier1RemoveGridItem";
    private const string MsgClearGrid = "Tier1ClearGrid";
    private const string MsgSetGridClickSubscription = "Tier1SetGridClickSubscription";
    private const string MsgGridCellClick = "Tier1GridCellClick";
    private const string MsgPlayAudioEx = "Tier1PlayAudioEx";
    private const string MsgPlayAudioExResponse = "Tier1PlayAudioExResponse";
    private const string MsgStopAudio = "Tier1StopAudio";
    private const string MsgPlaySoundAtPosition = "Tier1PlaySoundAtPosition";
    private const string MsgSetAudioPosition = "Tier1SetAudioPosition";
    private const string MsgSpawnClientObject = "Tier1SpawnClientObject";
    private const string MsgSpawnClientObjectResponse = "Tier1SpawnClientObjectResponse";
    private const string MsgRemoveClientObject = "Tier1RemoveClientObject";
    private const string MsgSetExtendedU32Stacks = "Tier1SetExtendedU32Stacks";
    private const string MsgSetEntityStackOverride = "Tier1SetEntityStackOverride";
    private const string MsgSetCompactSockets = "Tier1SetCompactSockets";

    // Phase 6 (1.3.0)
    private const string MsgQueryPlayerAllocationKey = "Tier1QueryPlayerAllocationKey";
    private const string MsgPlayerAllocationKeyResponse = "Tier1PlayerAllocationKeyResponse";
    private const string MsgQueryWorldItemAllocation = "Tier1QueryWorldItemAllocation";
    private const string MsgWorldItemAllocationResponse = "Tier1WorldItemAllocationResponse";
    private const string MsgQueryEntityLifePools = "Tier1QueryEntityLifePools";
    private const string MsgEntityLifePoolsResponse = "Tier1EntityLifePoolsResponse";
    private const string MsgQueryPlayerQuestFlag = "Tier1QueryPlayerQuestFlag";
    private const string MsgPlayerQuestFlagResponse = "Tier1PlayerQuestFlagResponse";
    private const string MsgQueryPlayerQuestFlags = "Tier1QueryPlayerQuestFlags";
    private const string MsgPlayerQuestFlagsResponse = "Tier1PlayerQuestFlagsResponse";

    // LECE 1.6.0 — Overlay
    private const string MsgRegisterOverlayTab = "Tier1RegisterOverlayTab";
    private const string MsgUpdateOverlayTabContent = "Tier1UpdateOverlayTabContent";
    private const string MsgUnregisterOverlayTab = "Tier1UnregisterOverlayTab";
    private const string MsgOverlayWidgetEvent = "Tier1OverlayWidgetEvent";
    private const string MsgSetOverlayVisible = "Tier1SetOverlayVisible";
    private const string MsgQueryOverlayState = "Tier1QueryOverlayState";
    private const string MsgOverlayStateResponse = "Tier1OverlayStateResponse";
    private const string MsgCaptureScreenshot = "Tier1CaptureScreenshot";
    private const string MsgCaptureScreenshotResponse = "Tier1CaptureScreenshotResponse";
    private const string MsgQueryRecentLogs = "Tier1QueryRecentLogs";
    private const string MsgRecentLogsResponse = "Tier1RecentLogsResponse";
    private const string MsgInvokeControlAction = "Tier1InvokeControlAction";
    private const string MsgInvokeControlActionResponse = "Tier1InvokeControlActionResponse";

    // LECE 1.6.0 — Phase 5 Gaps (Clipboard, Chat, Files, Scripts, UI, Stats, Audio, Toasts)
    private const string MsgGetClipboardText = "Tier1GetClipboardText";
    private const string MsgClipboardTextResponse = "Tier1ClipboardTextResponse";
    private const string MsgSetClipboardText = "Tier1SetClipboardText";
    private const string MsgSendChatLine = "Tier1SendChatLine";
    private const string MsgRegisterChatFilter = "Tier1RegisterChatFilter";
    private const string MsgRemoveChatFilter = "Tier1RemoveChatFilter";
    private const string MsgChatMessageMatched = "Tier1ChatMessageMatched";
    private const string MsgRegisterVirtualTextFile = "Tier1RegisterVirtualTextFile";
    private const string MsgRemoveVirtualFile = "Tier1RemoveVirtualFile";
    private const string MsgReadStockGameFile = "Tier1ReadStockGameFile";
    private const string MsgReadStockGameFileResponse = "Tier1ReadStockGameFileResponse";
    private const string MsgInvalidateAsset = "Tier1InvalidateAsset";
    private const string MsgInvokeGealFunction = "Tier1InvokeGealFunction";
    private const string MsgInvokeGealFunctionResponse = "Tier1InvokeGealFunctionResponse";
    private const string MsgQueryGealBuiltins = "Tier1QueryGealBuiltins";
    private const string MsgGealBuiltinsResponse = "Tier1GealBuiltinsResponse";
    private const string MsgCreateControl = "Tier1CreateControl";
    private const string MsgSetControlPosition = "Tier1SetControlPosition";
    private const string MsgSetControlSize = "Tier1SetControlSize";
    private const string MsgSetControlEnabled = "Tier1SetControlEnabled";
    private const string MsgDestroyControl = "Tier1DestroyControl";
    private const string MsgAddComboBoxItem = "Tier1AddComboBoxItem";
    private const string MsgAddTab = "Tier1AddTab";
    private const string MsgClearTabs = "Tier1ClearTabs";
    private const string MsgSetLocalStat = "Tier1SetLocalStat";
    private const string MsgSetAudioChannelVolume = "Tier1SetAudioChannelVolume";
    private const string MsgQueryAudioChannelPlaying = "Tier1QueryAudioChannelPlaying";
    private const string MsgAudioChannelPlayingResponse = "Tier1AudioChannelPlayingResponse";
    private const string MsgShowToastWithId = "Tier1ShowToastWithId";
    private const string MsgShowToastWithIdResponse = "Tier1ShowToastWithIdResponse";
    private const string MsgDismissToast = "Tier1DismissToast";
    private const string MsgClearToasts = "Tier1ClearToasts";

    private sealed class ServerOverlayTabState
    {
        public required string TabId { get; init; }
        public IDisposable? Registration { get; set; }
        public IReadOnlyList<ServerOverlayElementDto> Elements { get; set; } = [];
        public Dictionary<string, bool> BoolStates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> IntStates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, float> FloatStates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> StringStates { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Lock Gate { get; } = new();
    }

    private sealed class GridKeyComparer : IEqualityComparer<(string WindowId, string GridPath)>
    {
        public static readonly GridKeyComparer Instance = new();

        public bool Equals((string WindowId, string GridPath) x, (string WindowId, string GridPath) y) =>
            string.Equals(x.WindowId, y.WindowId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.GridPath, y.GridPath, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string WindowId, string GridPath) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.WindowId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.GridPath));
    }

    private sealed class SlotButtonKeyComparer : IEqualityComparer<(ScreenSlot Slot, string Id)>
    {
        public static readonly SlotButtonKeyComparer Instance = new();

        public bool Equals((ScreenSlot Slot, string Id) x, (ScreenSlot Slot, string Id) y) =>
            x.Slot == y.Slot && string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((ScreenSlot Slot, string Id) obj) =>
            HashCode.Combine((int)obj.Slot, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Id));
    }

    private readonly INetChannel _systemChannel;
    private readonly IModScheduler _scheduler;
    private readonly ScreensService _screens;
    private readonly InputService _input;
    private readonly HoverService _hover;
    private readonly ToastService _toasts;
    private readonly WorldService? _world;
    private readonly StatsService? _stats;
    private readonly GameLifecycle? _lifecycle;
    private readonly ItemFilterService? _itemFilter;
    private readonly CameraService? _camera;
    private readonly UiService? _ui;
    private readonly TooltipService? _tooltips;
    private readonly StashAffinityService? _stashAffinity;
    private readonly AudioService? _audio;
    private readonly StackExtensionService? _stackExtension;
    private readonly OverlayService? _overlay;
    private readonly ClipboardService? _clipboard;
    private readonly ChatService? _chat;
    private readonly FileOverlayService? _files;
    private readonly ScriptService? _scripts;
    private readonly InventoryService? _inventory;
    private readonly BuffsService? _buffs;
    private readonly PlayerService? _player;
    private readonly TerrainService? _terrain;
    private readonly PassiveTreeService? _passiveTree;
    private readonly Action<string, string, string>? _log;
    private readonly Dictionary<(ScreenSlot Slot, string Id), ISlotAttachment> _slotButtons = new(SlotButtonKeyComparer.Instance);
    private readonly Dictionary<string, IDisposable> _hotkeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDisposable> _tooltipRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDisposable> _affinityRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServerOverlayTabState> _overlayTabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IUiControl> _ownedControls = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> _ownedNamedStatPrev = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(uint EntityId, int StatId), int> _ownedNumericStatPrev = [];
    private readonly Dictionary<string, IDisposable> _chatFilters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDisposable> _virtualFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string WindowId, string GridPath), IUiItemGrid> _ownedGrids = new(GridKeyComparer.Instance);
    private readonly Dictionary<(string WindowId, string GridPath), Action> _gridClickSubs = new(GridKeyComparer.Instance);
    private readonly HashSet<int> _ownedAudioChannels = [];
    private readonly HashSet<uint> _ownedWorldObjects = [];
    private readonly List<IDisposable> _channelSubs = [];
    private readonly Lock _gate = new();
    private int _screenSubRefCount;
    private int _hoverSubRefCount;
    private int _areaSubRefCount;
    private int _filterSubRefCount;
    private float? _activeCameraZoomOverride;
    private bool _disposed;

    /// <summary>Number of server-registered declarative item tooltip rules currently active.</summary>
    public int RegisteredTooltipRuleCount
    {
        get { lock (_gate) { return _tooltipRules.Count; } }
    }

    /// <summary>Number of server-registered Ctrl+Click stash affinity routes currently active.</summary>
    public int RegisteredAffinityRouteCount
    {
        get { lock (_gate) { return _affinityRoutes.Count; } }
    }

    /// <summary>Number of server-started audio channels currently tracked for disconnect cleanup.</summary>
    public int OwnedAudioChannelCount
    {
        get { lock (_gate) { return _ownedAudioChannels.Count; } }
    }

    /// <summary>Number of server-spawned client-only world objects currently tracked for disconnect cleanup.</summary>
    public int OwnedWorldObjectCount
    {
        get { lock (_gate) { return _ownedWorldObjects.Count; } }
    }

    /// <summary>Number of server-registered managed <see cref="ScreenSlot"/> toolbar buttons currently active.</summary>
    public int RegisteredSlotButtonCount
    {
        get { lock (_gate) { return _slotButtons.Count; } }
    }

    /// <summary>Number of server-registered centralized keybinds/hotkeys currently active.</summary>
    public int RegisteredHotkeyCount
    {
        get { lock (_gate) { return _hotkeys.Count; } }
    }

    /// <summary>Whether opt-in screen/panel/stash-tab change notifications are currently active.</summary>
    public bool IsScreenSubscriptionActive
    {
        get { lock (_gate) { return _screenSubRefCount > 0; } }
    }

    /// <summary>Whether opt-in hover/cursor change notifications are currently active.</summary>
    public bool IsHoverSubscriptionActive
    {
        get { lock (_gate) { return _hoverSubRefCount > 0; } }
    }

    /// <summary>Whether opt-in area enter/leave notifications are currently active.</summary>
    public bool IsAreaSubscriptionActive
    {
        get { lock (_gate) { return _areaSubRefCount > 0; } }
    }

    /// <summary>Whether opt-in item-filter reload notifications are currently active.</summary>
    public bool IsFilterSubscriptionActive
    {
        get { lock (_gate) { return _filterSubRefCount > 0; } }
    }

    /// <summary>Active server-owned camera zoom override, or <c>null</c> when stock zoom is active.</summary>
    public float? ActiveCameraZoomOverride
    {
        get { lock (_gate) { return _activeCameraZoomOverride; } }
    }

    /// <summary>Creates and wires a new <see cref="ServerBridgeTier1Handler"/> onto <paramref name="systemChannel"/> (0.3.0 Phase 1 subset).</summary>
    public ServerBridgeTier1Handler(
        INetChannel systemChannel,
        IModScheduler scheduler,
        ScreensService screens,
        InputService input,
        HoverService hover,
        ToastService toasts,
        Action<string, string, string>? log = null)
        : this(
            systemChannel,
            scheduler,
            screens,
            input,
            hover,
            toasts,
            world: null,
            stats: null,
            lifecycle: null,
            itemFilter: null,
            camera: null,
            log: log)
    {
    }

    /// <summary>Creates and wires a new <see cref="ServerBridgeTier1Handler"/> onto <paramref name="systemChannel"/> with full 0.4.0 Phase 2 services.</summary>
    public ServerBridgeTier1Handler(
        INetChannel systemChannel,
        IModScheduler scheduler,
        ScreensService screens,
        InputService input,
        HoverService hover,
        ToastService toasts,
        WorldService? world,
        StatsService? stats,
        GameLifecycle? lifecycle,
        ItemFilterService? itemFilter,
        CameraService? camera,
        Action<string, string, string>? log = null)
        : this(
            systemChannel,
            scheduler,
            screens,
            input,
            hover,
            toasts,
            world,
            stats,
            lifecycle,
            itemFilter,
            camera,
            ui: null,
            tooltips: null,
            stashAffinity: null,
            audio: null,
            stackExtension: null,
            log: log)
    {
    }

    /// <summary>Creates and wires a new <see cref="ServerBridgeTier1Handler"/> onto <paramref name="systemChannel"/> with full 1.2.0 Phase 1/2/4/5 services.</summary>
    public ServerBridgeTier1Handler(
        INetChannel systemChannel,
        IModScheduler scheduler,
        ScreensService screens,
        InputService input,
        HoverService hover,
        ToastService toasts,
        WorldService? world,
        StatsService? stats,
        GameLifecycle? lifecycle,
        ItemFilterService? itemFilter,
        CameraService? camera,
        UiService? ui,
        TooltipService? tooltips,
        StashAffinityService? stashAffinity,
        AudioService? audio,
        StackExtensionService? stackExtension,
        Action<string, string, string>? log = null)
        : this(
            systemChannel,
            scheduler,
            screens,
            input,
            hover,
            toasts,
            world,
            stats,
            lifecycle,
            itemFilter,
            camera,
            ui,
            tooltips,
            stashAffinity,
            audio,
            stackExtension,
            overlay: null,
            clipboard: null,
            chat: null,
            files: null,
            scripts: null,
            inventory: null,
            buffs: null,
            player: null,
            terrain: null,
            passiveTree: null,
            log: log)
    {
    }

    /// <summary>Creates and wires a new <see cref="ServerBridgeTier1Handler"/> onto <paramref name="systemChannel"/> with full 1.6.0 Stage 1 services.</summary>
    public ServerBridgeTier1Handler(
        INetChannel systemChannel,
        IModScheduler scheduler,
        ScreensService screens,
        InputService input,
        HoverService hover,
        ToastService toasts,
        WorldService? world,
        StatsService? stats,
        GameLifecycle? lifecycle,
        ItemFilterService? itemFilter,
        CameraService? camera,
        UiService? ui,
        TooltipService? tooltips,
        StashAffinityService? stashAffinity,
        AudioService? audio,
        StackExtensionService? stackExtension,
        OverlayService? overlay,
        ClipboardService? clipboard,
        ChatService? chat,
        FileOverlayService? files,
        ScriptService? scripts,
        Action<string, string, string>? log = null)
        : this(
            systemChannel,
            scheduler,
            screens,
            input,
            hover,
            toasts,
            world,
            stats,
            lifecycle,
            itemFilter,
            camera,
            ui,
            tooltips,
            stashAffinity,
            audio,
            stackExtension,
            overlay,
            clipboard,
            chat,
            files,
            scripts,
            inventory: null,
            buffs: null,
            player: null,
            terrain: null,
            passiveTree: null,
            log: log)
    {
    }

    /// <summary>Creates and wires a new <see cref="ServerBridgeTier1Handler"/> onto <paramref name="systemChannel"/> with full 1.6.0 Stage 1 + Stage 2 services.</summary>
    public ServerBridgeTier1Handler(
        INetChannel systemChannel,
        IModScheduler scheduler,
        ScreensService screens,
        InputService input,
        HoverService hover,
        ToastService toasts,
        WorldService? world,
        StatsService? stats,
        GameLifecycle? lifecycle,
        ItemFilterService? itemFilter,
        CameraService? camera,
        UiService? ui,
        TooltipService? tooltips,
        StashAffinityService? stashAffinity,
        AudioService? audio,
        StackExtensionService? stackExtension,
        OverlayService? overlay,
        ClipboardService? clipboard,
        ChatService? chat,
        FileOverlayService? files,
        ScriptService? scripts,
        InventoryService? inventory,
        BuffsService? buffs,
        PlayerService? player,
        TerrainService? terrain,
        PassiveTreeService? passiveTree,
        Action<string, string, string>? log = null)
    {
        _systemChannel = systemChannel ?? throw new ArgumentNullException(nameof(systemChannel));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _screens = screens ?? throw new ArgumentNullException(nameof(screens));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _hover = hover ?? throw new ArgumentNullException(nameof(hover));
        _toasts = toasts ?? throw new ArgumentNullException(nameof(toasts));
        _world = world;
        _stats = stats;
        _lifecycle = lifecycle;
        _itemFilter = itemFilter;
        _camera = camera;
        _ui = ui;
        _tooltips = tooltips;
        _stashAffinity = stashAffinity;
        _audio = audio;
        _stackExtension = stackExtension;
        _overlay = overlay;
        _clipboard = clipboard;
        _chat = chat;
        _files = files;
        _scripts = scripts;
        _inventory = inventory;
        _buffs = buffs;
        _player = player;
        _terrain = terrain;
        _passiveTree = passiveTree;
        _log = log;

        // Phase 1 (0.3.0)
        _channelSubs.Add(_systemChannel.On<RegisterSlotButtonDto>(HandleRegisterSlotButton, MsgRegisterSlotButton));
        _channelSubs.Add(_systemChannel.On<RemoveSlotButtonDto>(HandleRemoveSlotButton, MsgRemoveSlotButton));
        _channelSubs.Add(_systemChannel.On<ShowToastDto>(HandleShowToast, MsgShowToast));
        _channelSubs.Add(_systemChannel.On<RegisterHotkeyDto>(HandleRegisterHotkey, MsgRegisterHotkey));
        _channelSubs.Add(_systemChannel.On<UnregisterHotkeyDto>(HandleUnregisterHotkey, MsgUnregisterHotkey));
        _channelSubs.Add(_systemChannel.On<QueryScreenStateDto>(HandleQueryScreenState, MsgQueryScreenState));
        _channelSubs.Add(_systemChannel.On<SetSubscriptionDto>(HandleSetScreenSubscription, MsgSetScreenSubscription));
        _channelSubs.Add(_systemChannel.On<QueryHoverStateDto>(HandleQueryHoverState, MsgQueryHoverState));
        _channelSubs.Add(_systemChannel.On<SetSubscriptionDto>(HandleSetHoverSubscription, MsgSetHoverSubscription));

        // Phase 2 (0.4.0)
        _channelSubs.Add(_systemChannel.On<QueryWorldEntitiesDto>(HandleQueryWorldEntities, MsgQueryWorldEntities));
        _channelSubs.Add(_systemChannel.On<QueryLocalPlayerDto>(HandleQueryLocalPlayer, MsgQueryLocalPlayer));
        _channelSubs.Add(_systemChannel.On<QueryEntityStatsDto>(HandleQueryEntityStats, MsgQueryEntityStats));
        _channelSubs.Add(_systemChannel.On<QueryStatDto>(HandleQueryStat, MsgQueryStat));
        _channelSubs.Add(_systemChannel.On<QueryAreaInfoDto>(HandleQueryAreaInfo, MsgQueryAreaInfo));
        _channelSubs.Add(_systemChannel.On<SetSubscriptionDto>(HandleSetAreaSubscription, MsgSetAreaSubscription));
        _channelSubs.Add(_systemChannel.On<QueryItemFilterStateDto>(HandleQueryItemFilterState, MsgQueryItemFilterState));
        _channelSubs.Add(_systemChannel.On<ReloadItemFilterDto>(HandleReloadItemFilter, MsgReloadItemFilter));
        _channelSubs.Add(_systemChannel.On<EvaluateWorldItemFilterDto>(HandleEvaluateWorldItemFilter, MsgEvaluateWorldItemFilter));
        _channelSubs.Add(_systemChannel.On<SetSubscriptionDto>(HandleSetFilterSubscription, MsgSetFilterSubscription));
        _channelSubs.Add(_systemChannel.On<QueryCameraStateDto>(HandleQueryCameraState, MsgQueryCameraState));
        _channelSubs.Add(_systemChannel.On<SetCameraZoomOverrideDto>(HandleSetCameraZoomOverride, MsgSetCameraZoomOverride));

        // Phase 4 + 5 (1.2.0)
        _channelSubs.Add(_systemChannel.On<ShowTooltipDto>(HandleShowTooltip, MsgShowTooltip));
        _channelSubs.Add(_systemChannel.On<HideTooltipDto>(HandleHideTooltip, MsgHideTooltip));
        _channelSubs.Add(_systemChannel.On<ItemTooltipRuleDto>(HandleRegisterItemTooltipRule, MsgRegisterItemTooltipRule));
        _channelSubs.Add(_systemChannel.On<RemoveRuleDto>(HandleRemoveItemTooltipRule, MsgRemoveItemTooltipRule));
        _channelSubs.Add(_systemChannel.On<StashAffinityRouteRuleDto>(HandleRegisterStashAffinityRoute, MsgRegisterStashAffinityRoute));
        _channelSubs.Add(_systemChannel.On<RemoveRuleDto>(HandleRemoveStashAffinityRoute, MsgRemoveStashAffinityRoute));
        _channelSubs.Add(_systemChannel.On<SetPictureTextureDto>(HandleSetPictureTexture, MsgSetPictureTexture));
        _channelSubs.Add(_systemChannel.On<SetComboBoxSelectedDto>(HandleSetComboBoxSelected, MsgSetComboBoxSelected));
        _channelSubs.Add(_systemChannel.On<SelectTabDto>(HandleSelectTab, MsgSelectTab));
        _channelSubs.Add(_systemChannel.On<CreateItemGridDto>(HandleCreateItemGrid, MsgCreateItemGrid));
        _channelSubs.Add(_systemChannel.On<SetGridItemDto>(HandleSetGridItem, MsgSetGridItem));
        _channelSubs.Add(_systemChannel.On<RemoveGridItemDto>(HandleRemoveGridItem, MsgRemoveGridItem));
        _channelSubs.Add(_systemChannel.On<ClearGridDto>(HandleClearGrid, MsgClearGrid));
        _channelSubs.Add(_systemChannel.On<SetGridClickSubscriptionDto>(HandleSetGridClickSubscription, MsgSetGridClickSubscription));
        _channelSubs.Add(_systemChannel.On<PlayAudioExDto>(HandlePlayAudioEx, MsgPlayAudioEx));
        _channelSubs.Add(_systemChannel.On<StopAudioDto>(HandleStopAudio, MsgStopAudio));
        _channelSubs.Add(_systemChannel.On<PlaySoundAtPositionDto>(HandlePlaySoundAtPosition, MsgPlaySoundAtPosition));
        _channelSubs.Add(_systemChannel.On<SetAudioPositionDto>(HandleSetAudioPosition, MsgSetAudioPosition));
        _channelSubs.Add(_systemChannel.On<SpawnClientObjectDto>(HandleSpawnClientObject, MsgSpawnClientObject));
        _channelSubs.Add(_systemChannel.On<RemoveClientObjectDto>(HandleRemoveClientObject, MsgRemoveClientObject));
        _channelSubs.Add(_systemChannel.On<SetExtendedU32StacksDto>(HandleSetExtendedU32Stacks, MsgSetExtendedU32Stacks));
        _channelSubs.Add(_systemChannel.On<SetEntityStackOverrideDto>(HandleSetEntityStackOverride, MsgSetEntityStackOverride));
        _channelSubs.Add(_systemChannel.On<SetCompactSocketsDto>(HandleSetCompactSockets, MsgSetCompactSockets));

        // Phase 6 (1.3.0)
        _channelSubs.Add(_systemChannel.On<QueryPlayerAllocationKeyDto>(HandleQueryPlayerAllocationKey, MsgQueryPlayerAllocationKey));
        _channelSubs.Add(_systemChannel.On<QueryWorldItemAllocationDto>(HandleQueryWorldItemAllocation, MsgQueryWorldItemAllocation));
        _channelSubs.Add(_systemChannel.On<QueryEntityLifePoolsDto>(HandleQueryEntityLifePools, MsgQueryEntityLifePools));
        _channelSubs.Add(_systemChannel.On<QueryPlayerQuestFlagDto>(HandleQueryPlayerQuestFlag, MsgQueryPlayerQuestFlag));
        _channelSubs.Add(_systemChannel.On<QueryPlayerQuestFlagsDto>(HandleQueryPlayerQuestFlags, MsgQueryPlayerQuestFlags));

        // LECE 1.6.0 — Overlay
        _channelSubs.Add(_systemChannel.On<RegisterOverlayTabDto>(HandleRegisterOverlayTab, MsgRegisterOverlayTab));
        _channelSubs.Add(_systemChannel.On<UpdateOverlayTabContentDto>(HandleUpdateOverlayTabContent, MsgUpdateOverlayTabContent));
        _channelSubs.Add(_systemChannel.On<UnregisterOverlayTabDto>(HandleUnregisterOverlayTab, MsgUnregisterOverlayTab));
        _channelSubs.Add(_systemChannel.On<SetOverlayVisibleDto>(HandleSetOverlayVisible, MsgSetOverlayVisible));
        _channelSubs.Add(_systemChannel.On<QueryOverlayStateDto>(HandleQueryOverlayState, MsgQueryOverlayState));
        _channelSubs.Add(_systemChannel.On<CaptureScreenshotDto>(HandleCaptureScreenshot, MsgCaptureScreenshot));
        _channelSubs.Add(_systemChannel.On<QueryRecentLogsDto>(HandleQueryRecentLogs, MsgQueryRecentLogs));
        _channelSubs.Add(_systemChannel.On<InvokeControlActionDto>(HandleInvokeControlAction, MsgInvokeControlAction));

        // LECE 1.6.0 — Phase 5 Gaps (Clipboard, Chat, Files, Scripts, UI, Stats, Audio, Toasts)
        _channelSubs.Add(_systemChannel.On<GetClipboardTextDto>(HandleGetClipboardText, MsgGetClipboardText));
        _channelSubs.Add(_systemChannel.On<SetClipboardTextDto>(HandleSetClipboardText, MsgSetClipboardText));
        _channelSubs.Add(_systemChannel.On<SendChatLineDto>(HandleSendChatLine, MsgSendChatLine));
        _channelSubs.Add(_systemChannel.On<RegisterChatFilterDto>(HandleRegisterChatFilter, MsgRegisterChatFilter));
        _channelSubs.Add(_systemChannel.On<RemoveChatFilterDto>(HandleRemoveChatFilter, MsgRemoveChatFilter));
        _channelSubs.Add(_systemChannel.On<RegisterVirtualTextFileDto>(HandleRegisterVirtualTextFile, MsgRegisterVirtualTextFile));
        _channelSubs.Add(_systemChannel.On<RemoveVirtualFileDto>(HandleRemoveVirtualFile, MsgRemoveVirtualFile));
        _channelSubs.Add(_systemChannel.On<ReadStockGameFileDto>(HandleReadStockGameFile, MsgReadStockGameFile));
        _channelSubs.Add(_systemChannel.On<InvalidateAssetDto>(HandleInvalidateAsset, MsgInvalidateAsset));
        _channelSubs.Add(_systemChannel.On<InvokeGealFunctionDto>(HandleInvokeGealFunction, MsgInvokeGealFunction));
        _channelSubs.Add(_systemChannel.On<QueryGealBuiltinsDto>(HandleQueryGealBuiltins, MsgQueryGealBuiltins));
        _channelSubs.Add(_systemChannel.On<CreateControlDto>(HandleCreateControl, MsgCreateControl));
        _channelSubs.Add(_systemChannel.On<SetControlPositionDto>(HandleSetControlPosition, MsgSetControlPosition));
        _channelSubs.Add(_systemChannel.On<SetControlSizeDto>(HandleSetControlSize, MsgSetControlSize));
        _channelSubs.Add(_systemChannel.On<SetControlEnabledDto>(HandleSetControlEnabled, MsgSetControlEnabled));
        _channelSubs.Add(_systemChannel.On<DestroyControlDto>(HandleDestroyControl, MsgDestroyControl));
        _channelSubs.Add(_systemChannel.On<AddComboBoxItemDto>(HandleAddComboBoxItem, MsgAddComboBoxItem));
        _channelSubs.Add(_systemChannel.On<AddTabDto>(HandleAddTab, MsgAddTab));
        _channelSubs.Add(_systemChannel.On<ClearTabsDto>(HandleClearTabs, MsgClearTabs));
        _channelSubs.Add(_systemChannel.On<SetLocalStatDto>(HandleSetLocalStat, MsgSetLocalStat));
        _channelSubs.Add(_systemChannel.On<SetAudioChannelVolumeDto>(HandleSetAudioChannelVolume, MsgSetAudioChannelVolume));
        _channelSubs.Add(_systemChannel.On<QueryAudioChannelPlayingDto>(HandleQueryAudioChannelPlaying, MsgQueryAudioChannelPlaying));
        _channelSubs.Add(_systemChannel.On<ShowToastWithIdDto>(HandleShowToastWithId, MsgShowToastWithId));
        _channelSubs.Add(_systemChannel.On<DismissToastDto>(HandleDismissToast, MsgDismissToast));
        _channelSubs.Add(_systemChannel.On<ClearToastsDto>(HandleClearToasts, MsgClearToasts));

        RegisterGameState160Handlers();

        if (_ui is not null)
        {
            _ui.WindowTreeInvalidated += HandleWindowTreeInvalidated;
        }
    }

    /// <summary>
    /// Cleans up all server-registered slot buttons, hotkeys, toasts, opt-in screen/hover/area/filter subscriptions,
    /// and server-owned camera zoom overrides when the client disconnects from an instance server.
    /// </summary>
    public void HandleDisconnected()
    {
        RunOnGameThreadGuarded(ClearSessionResourcesCore);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        bool alreadyDisposed;
        lock (_gate)
        {
            alreadyDisposed = _disposed;
            _disposed = true;
        }

        if (alreadyDisposed)
        {
            return;
        }

        if (_ui is not null)
        {
            _ui.WindowTreeInvalidated -= HandleWindowTreeInvalidated;
        }

        foreach (IDisposable sub in _channelSubs)
        {
            try
            {
                sub.Dispose();
            }
            catch
            {
                // Best-effort cleanup on shutdown.
            }
        }

        _channelSubs.Clear();
        ClearSessionResourcesCore();
    }

    // -------------------------------------------------------------------------
    // Phase 1 (0.3.0) Command & Query Handlers
    // -------------------------------------------------------------------------

    private void HandleRegisterSlotButton(RegisterSlotButtonDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id) || cmd.Slot == ScreenSlot.LeagueCardModes)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string trimmedId = cmd.Id.Trim();
            var key = (cmd.Slot, trimmedId);

            ISlotAttachment? existing;
            lock (_gate)
            {
                _slotButtons.Remove(key, out existing);
            }

            existing?.Dispose();

            var options = new SlotAttachmentOptions(
                Order: cmd.Order,
                Width: cmd.Width,
                Height: cmd.Height,
                Spacing: cmd.Spacing,
                Tooltip: cmd.Tooltip);

            try
            {
                ISlotAttachment attachment = _screens.RegisterSlotButton(
                    cmd.Slot,
                    trimmedId,
                    cmd.Text ?? string.Empty,
                    () =>
                    {
                        if (!IsDisposed())
                        {
                            _systemChannel.Send(new SlotButtonClickDto(cmd.Slot, trimmedId), MsgSlotButtonClick);
                        }
                    },
                    options);

                bool disposeImmediately = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        _slotButtons[key] = attachment;
                    }
                }

                if (disposeImmediately)
                {
                    attachment.Dispose();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", ServerBridgeModOwner, $"Failed to register slot button '{cmd.Slot}/{trimmedId}': {ex.Message}");
            }
        });
    }

    private void HandleRemoveSlotButton(RemoveSlotButtonDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            ISlotAttachment? existing;
            lock (_gate)
            {
                _slotButtons.Remove((cmd.Slot, cmd.Id.Trim()), out existing);
            }

            existing?.Dispose();
        });
    }

    private void HandleShowToast(ShowToastDto cmd)
    {
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            TimeSpan? duration = cmd.DurationMs > 0 ? TimeSpan.FromMilliseconds(cmd.DurationMs) : null;
            _toasts.ShowForMod(ServerBridgeModOwner, cmd.Title ?? string.Empty, cmd.Message ?? string.Empty, cmd.Severity, duration);
        });
    }

    private void HandleRegisterHotkey(RegisterHotkeyDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id) || string.IsNullOrWhiteSpace(cmd.DisplayName))
        {
            return;
        }

        if (!KeyChord.TryParse(cmd.DefaultChord, out KeyChord parsedChord) || parsedChord.IsEmpty)
        {
            _log?.Invoke("WARN", ServerBridgeModOwner, $"Ignored hotkey '{cmd.Id}' with invalid chord '{cmd.DefaultChord}'.");
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string trimmedId = cmd.Id.Trim();
            IDisposable? existing;
            lock (_gate)
            {
                _hotkeys.Remove(trimmedId, out existing);
            }

            existing?.Dispose();

            try
            {
                IDisposable reg = _input.KeybindRegistry.RegisterForMod(
                    ServerBridgeModOwner,
                    trimmedId,
                    cmd.DisplayName.Trim(),
                    parsedChord,
                    () =>
                    {
                        if (IsDisposed())
                        {
                            return;
                        }

                        KeyChord activeChord = _input.Keybinds.GetBinding(trimmedId) ?? parsedChord;
                        (int mx, int my) = _input.MousePosition;
                        _systemChannel.Send(
                            new HotkeyTriggeredDto(trimmedId, activeChord.ToString(), _input.IsTextInputFocused, mx, my),
                            MsgHotkeyTriggered);
                    },
                    cmd.AllowWhenTextInputFocused,
                    cmd.SuppressGameInput);

                bool disposeImmediately = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        _hotkeys[trimmedId] = reg;
                    }
                }

                if (disposeImmediately)
                {
                    reg.Dispose();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", ServerBridgeModOwner, $"Failed to register hotkey '{trimmedId}': {ex.Message}");
            }
        });
    }

    private void HandleUnregisterHotkey(UnregisterHotkeyDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            IDisposable? existing;
            lock (_gate)
            {
                _hotkeys.Remove(cmd.Id.Trim(), out existing);
            }

            existing?.Dispose();
        });
    }

    private void HandleQueryScreenState(QueryScreenStateDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            ScreenStateSnapshotDto snapshot = CaptureScreenSnapshot();
            _systemChannel.Send(new ScreenStateResponseDto(req.RequestId, snapshot), MsgScreenStateResponse);
        });
    }

    private void HandleSetScreenSubscription(SetSubscriptionDto cmd)
    {
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool attach = false;
            bool detach = false;
            lock (_gate)
            {
                if (cmd.Enabled)
                {
                    _screenSubRefCount++;
                    attach = _screenSubRefCount == 1;
                }
                else if (_screenSubRefCount > 0)
                {
                    _screenSubRefCount--;
                    detach = _screenSubRefCount == 0;
                }
            }

            if (attach)
            {
                _screens.ScreenChanged += OnScreenChanged;
                _screens.PreGameScreenChanged += OnPreGameScreenChanged;
                _screens.ActiveStashTabChanged += OnActiveStashTabChanged;
            }
            else if (detach)
            {
                _screens.ScreenChanged -= OnScreenChanged;
                _screens.PreGameScreenChanged -= OnPreGameScreenChanged;
                _screens.ActiveStashTabChanged -= OnActiveStashTabChanged;
            }
        });
    }

    private void HandleQueryHoverState(QueryHoverStateDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (req.Refresh)
            {
                _hover.RefreshHoveredItem();
            }

            HoverStateSnapshotDto snapshot = CaptureHoverSnapshot(_hover.HoveredControl, _hover.HoveredItem, _hover.CursorItem);
            _systemChannel.Send(new HoverStateResponseDto(req.RequestId, snapshot), MsgHoverStateResponse);
        });
    }

    private void HandleSetHoverSubscription(SetSubscriptionDto cmd)
    {
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool attach = false;
            bool detach = false;
            lock (_gate)
            {
                if (cmd.Enabled)
                {
                    _hoverSubRefCount++;
                    attach = _hoverSubRefCount == 1;
                }
                else if (_hoverSubRefCount > 0)
                {
                    _hoverSubRefCount--;
                    detach = _hoverSubRefCount == 0;
                }
            }

            if (attach)
            {
                _hover.HoverChanged += OnHoverChanged;
            }
            else if (detach)
            {
                _hover.HoverChanged -= OnHoverChanged;
            }
        });
    }

    // -------------------------------------------------------------------------
    // Phase 2 (0.4.0) Command & Query Handlers
    // -------------------------------------------------------------------------

    private void HandleQueryWorldEntities(QueryWorldEntitiesDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IReadOnlyList<WorldEntitySnapshot> entities;
            if (req.Query is { RequiredKind: WorldEntityKind.WorldItem, ExcludedKind: WorldEntityKind.None, FilterVisibleOnly: true, MetadataPrefix: null, Origin: null, MaxResults: null } &&
                _itemFilter is not null)
            {
                entities = _itemFilter.GetVisibleGroundItems(req.Query.MaxDistance);
            }
            else if (_world is not null)
            {
                WorldEntityQuery? sdkQuery = req.Query is null
                    ? null
                    : new WorldEntityQuery(
                        RequiredKind: req.Query.RequiredKind,
                        ExcludedKind: req.Query.ExcludedKind,
                        MetadataPrefix: req.Query.MetadataPrefix,
                        MaxDistance: req.Query.MaxDistance,
                        Origin: req.Query.Origin,
                        FilterVisibleOnly: req.Query.FilterVisibleOnly,
                        MaxResults: req.Query.MaxResults);
                entities = _world.GetEntities(sdkQuery);
            }
            else
            {
                entities = [];
            }

            WorldEntitySnapshotDto[] dtos = new WorldEntitySnapshotDto[entities.Count];
            for (int i = 0; i < entities.Count; i++)
            {
                dtos[i] = MapWorldEntity(entities[i]);
            }

            _systemChannel.Send(new WorldEntitiesResponseDto(req.RequestId, dtos), MsgWorldEntitiesResponse);
        });
    }

    private void HandleQueryLocalPlayer(QueryLocalPlayerDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            WorldEntitySnapshot? player = _world?.GetLocalPlayer();
            WorldEntitySnapshotDto? dto = player is null ? null : MapWorldEntity(player);
            _systemChannel.Send(new LocalPlayerResponseDto(req.RequestId, dto), MsgLocalPlayerResponse);
        });
    }

    private void HandleQueryEntityStats(QueryEntityStatsDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IReadOnlyDictionary<int, int> stats = _stats?.GetAllStats(req.EntityId) ?? new Dictionary<int, int>();
            uint resolvedEntityId = req.EntityId == 0 ? (_world?.GetLocalPlayer()?.EntityId ?? 0u) : req.EntityId;
            _systemChannel.Send(new EntityStatsResponseDto(req.RequestId, resolvedEntityId, stats), MsgEntityStatsResponse);
        });
    }

    private void HandleQueryStat(QueryStatDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            int value = 0;
            bool found = _stats is not null && _stats.TryReadStat(req.EntityId, req.StatId, out value);
            uint resolvedEntityId = req.EntityId == 0 ? (_world?.GetLocalPlayer()?.EntityId ?? 0u) : req.EntityId;
            _systemChannel.Send(new StatResponseDto(req.RequestId, resolvedEntityId, req.StatId, found, found ? value : 0), MsgStatResponse);
        });
    }

    private void HandleQueryAreaInfo(QueryAreaInfoDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            AreaInfo? area = _lifecycle?.CurrentArea;
            _systemChannel.Send(new AreaInfoResponseDto(req.RequestId, area), MsgAreaInfoResponse);
        });
    }

    private void HandleQueryPlayerAllocationKey(QueryPlayerAllocationKeyDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            uint key = _world?.GetPlayerAllocationKey(req.EntityId) ?? 0u;
            _systemChannel.Send(new PlayerAllocationKeyResponseDto(req.RequestId, key), MsgPlayerAllocationKeyResponse);
        });
    }

    private void HandleQueryWorldItemAllocation(QueryWorldItemAllocationDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            WorldItemAllocationInfo? alloc = _world?.GetWorldItemAllocation(req.EntityId);
            _systemChannel.Send(new WorldItemAllocationResponseDto(req.RequestId, alloc), MsgWorldItemAllocationResponse);
        });
    }

    private void HandleQueryEntityLifePools(QueryEntityLifePoolsDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            EntityLifePoolsSnapshot? pools = _world?.GetEntityLifePools(req.EntityId);
            _systemChannel.Send(new EntityLifePoolsResponseDto(req.RequestId, pools), MsgEntityLifePoolsResponse);
        });
    }

    private void HandleQueryPlayerQuestFlag(QueryPlayerQuestFlagDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool hasFlag = _world?.HasPlayerQuestFlag(req.FlagId, req.IsLeagueFlag, req.EntityId) ?? false;
            _systemChannel.Send(new PlayerQuestFlagResponseDto(req.RequestId, hasFlag), MsgPlayerQuestFlagResponse);
        });
    }

    private void HandleQueryPlayerQuestFlags(QueryPlayerQuestFlagsDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IReadOnlyList<uint> flags = _world?.GetPlayerQuestFlags(req.IsLeagueFlag, req.EntityId) ?? [];
            _systemChannel.Send(new PlayerQuestFlagsResponseDto(req.RequestId, flags), MsgPlayerQuestFlagsResponse);
        });
    }

    private void HandleSetAreaSubscription(SetSubscriptionDto cmd)
    {
        if (_lifecycle is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool attach = false;
            bool detach = false;
            lock (_gate)
            {
                if (cmd.Enabled)
                {
                    _areaSubRefCount++;
                    attach = _areaSubRefCount == 1;
                }
                else if (_areaSubRefCount > 0)
                {
                    _areaSubRefCount--;
                    detach = _areaSubRefCount == 0;
                }
            }

            if (attach)
            {
                _lifecycle.AreaEntered += OnAreaEntered;
                _lifecycle.AreaLeft += OnAreaLeft;
            }
            else if (detach)
            {
                _lifecycle.AreaEntered -= OnAreaEntered;
                _lifecycle.AreaLeft -= OnAreaLeft;
            }
        });
    }

    private void HandleQueryItemFilterState(QueryItemFilterStateDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            ItemFilterState state = _itemFilter?.GetState() ?? ItemFilterState.Empty;
            _systemChannel.Send(new ItemFilterStateResponseDto(req.RequestId, state), MsgItemFilterStateResponse);
        });
    }

    private void HandleReloadItemFilter(ReloadItemFilterDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool dispatched = _itemFilter is not null && _itemFilter.Reload();
            _systemChannel.Send(new ReloadItemFilterResponseDto(req.RequestId, dispatched), MsgReloadItemFilterResponse);
        });
    }

    private void HandleEvaluateWorldItemFilter(EvaluateWorldItemFilterDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            ItemFilterResult result = ItemFilterResult.Unevaluated;
            if (_itemFilter is not null)
            {
                if (req.LiveEvaluate)
                {
                    result = _itemFilter.EvaluateItem(req.EntityId);
                    if (!result.Evaluated)
                    {
                        result = _itemFilter.GetWorldItemResult(req.EntityId);
                    }
                }
                else
                {
                    result = _itemFilter.GetWorldItemResult(req.EntityId);
                    if (!result.Evaluated)
                    {
                        result = _itemFilter.EvaluateItem(req.EntityId);
                    }
                }
            }

            _systemChannel.Send(new EvaluateWorldItemFilterResponseDto(req.RequestId, result), MsgEvaluateWorldItemFilterResponse);
        });
    }

    private void HandleSetFilterSubscription(SetSubscriptionDto cmd)
    {
        if (_itemFilter is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool attach = false;
            bool detach = false;
            lock (_gate)
            {
                if (cmd.Enabled)
                {
                    _filterSubRefCount++;
                    attach = _filterSubRefCount == 1;
                }
                else if (_filterSubRefCount > 0)
                {
                    _filterSubRefCount--;
                    detach = _filterSubRefCount == 0;
                }
            }

            if (attach)
            {
                _itemFilter.FilterReloaded += OnFilterReloaded;
            }
            else if (detach)
            {
                _itemFilter.FilterReloaded -= OnFilterReloaded;
            }
        });
    }

    private void HandleQueryCameraState(QueryCameraStateDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            CameraState state = _camera?.GetState() ?? CameraState.Invalid;
            _systemChannel.Send(new CameraStateResponseDto(req.RequestId, state), MsgCameraStateResponse);
        });
    }

    private void HandleSetCameraZoomOverride(SetCameraZoomOverrideDto cmd)
    {
        if (_camera is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (cmd.ZoomOverride is float z && !float.IsNaN(z) && !float.IsInfinity(z) && z >= 0f)
            {
                bool disposedNow;
                lock (_gate)
                {
                    disposedNow = _disposed;
                    if (!disposedNow)
                    {
                        _activeCameraZoomOverride = z;
                    }
                }

                if (disposedNow)
                {
                    _camera.ClearZoomOverrideForOwner(ServerBridgeModOwner);
                }
                else
                {
                    _camera.SetZoomOverrideForOwner(ServerBridgeModOwner, z);
                }
            }
            else
            {
                lock (_gate)
                {
                    _activeCameraZoomOverride = null;
                }

        _camera.ClearZoomOverrideForOwner(ServerBridgeModOwner);
            }
        });
    }

    // -------------------------------------------------------------------------
    // Phase 4 + 5 (1.2.0) Command & Query Handlers
    // -------------------------------------------------------------------------

    private void HandleShowTooltip(ShowTooltipDto cmd)
    {
        if (_tooltips is null || cmd.Content is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            _tooltips.ShowTooltipForMod(ServerBridgeModOwner, cmd.Content, cmd.ScreenX, cmd.ScreenY);
        });
    }

    private void HandleHideTooltip(HideTooltipDto _)
    {
        if (_tooltips is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() => _tooltips.HideTooltipForMod(ServerBridgeModOwner));
    }

    private void HandleRegisterItemTooltipRule(ItemTooltipRuleDto cmd)
    {
        if (_tooltips is null || string.IsNullOrWhiteSpace(cmd.Id) || cmd.Sections is null || cmd.Sections.Count == 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string trimmedId = cmd.Id.Trim();
            IDisposable? existing;
            lock (_gate)
            {
                _tooltipRules.Remove(trimmedId, out existing);
            }

            existing?.Dispose();

            IReadOnlyList<TooltipSection> sections = [.. cmd.Sections];
            string? metadataPrefix = string.IsNullOrWhiteSpace(cmd.MetadataPrefix) ? null : cmd.MetadataPrefix.Trim();
            string? baseNameContains = string.IsNullOrWhiteSpace(cmd.BaseNameContains) ? null : cmd.BaseNameContains.Trim();
            uint? itemClassId = cmd.ItemClassId;
            ItemRarity? minRarity = cmd.MinRarity;
            bool? requireAltHeld = cmd.RequireAltHeld;

            IDisposable reg = _tooltips.RegisterItemTooltipAugmenter(
                ctx =>
                {
                    if (requireAltHeld.HasValue && ctx.IsAltHeld != requireAltHeld.Value)
                    {
                        return [];
                    }

                    if (metadataPrefix is not null &&
                        !ctx.Item.MetadataPath.StartsWith(metadataPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return [];
                    }

                    if (baseNameContains is not null &&
                        !ctx.Item.BaseName.Contains(baseNameContains, StringComparison.OrdinalIgnoreCase))
                    {
                        return [];
                    }

                    if (itemClassId.HasValue && ctx.Item.ItemClassId != itemClassId.Value)
                    {
                        return [];
                    }

                    if (minRarity.HasValue && ctx.Item.Rarity < minRarity.Value)
                    {
                        return [];
                    }

                    return sections;
                },
                cmd.Priority);

            bool disposeImmediately = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _tooltipRules[trimmedId] = reg;
                }
            }

            if (disposeImmediately)
            {
                reg.Dispose();
            }
        });
    }

    private void HandleRemoveItemTooltipRule(RemoveRuleDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            IDisposable? existing;
            lock (_gate)
            {
                _tooltipRules.Remove(cmd.Id.Trim(), out existing);
            }

            existing?.Dispose();
        });
    }

    private void HandleRegisterStashAffinityRoute(StashAffinityRouteRuleDto cmd)
    {
        if (_stashAffinity is null || string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string trimmedId = cmd.Id.Trim();
            IDisposable? existing;
            lock (_gate)
            {
                _affinityRoutes.Remove(trimmedId, out existing);
            }

            existing?.Dispose();

            string? metadataPrefix = string.IsNullOrWhiteSpace(cmd.MetadataPrefix) ? null : cmd.MetadataPrefix.Trim();
            string? baseNameContains = string.IsNullOrWhiteSpace(cmd.BaseNameContains) ? null : cmd.BaseNameContains.Trim();
            uint? itemClassId = cmd.ItemClassId;
            StashKind? stashKind = cmd.StashKind;
            var route = new StashAffinityRoute(cmd.TargetTabIndex, cmd.AffinityId, cmd.ReplaceStockTargets);

            try
            {
                IDisposable reg = _stashAffinity.RegisterRoute(
                    $"{ServerBridgeModOwner}:{trimmedId}",
                    ctx =>
                    {
                        if (stashKind.HasValue && ctx.StashKind != stashKind.Value)
                        {
                            return null;
                        }

                        if (metadataPrefix is not null &&
                            !ctx.Item.MetadataPath.StartsWith(metadataPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return null;
                        }

                        if (baseNameContains is not null &&
                            !ctx.Item.BaseName.Contains(baseNameContains, StringComparison.OrdinalIgnoreCase))
                        {
                            return null;
                        }

                        if (itemClassId.HasValue && ctx.Item.ItemClassId != itemClassId.Value)
                        {
                            return null;
                        }

                        return route;
                    },
                    cmd.Priority);

                bool disposeImmediately = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        _affinityRoutes[trimmedId] = reg;
                    }
                }

                if (disposeImmediately)
                {
                    reg.Dispose();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", ServerBridgeModOwner, $"Failed to register stash affinity route '{trimmedId}': {ex.Message}");
            }
        });
    }

    private void HandleRemoveStashAffinityRoute(RemoveRuleDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            IDisposable? existing;
            lock (_gate)
            {
                _affinityRoutes.Remove(cmd.Id.Trim(), out existing);
            }

            existing?.Dispose();
        });
    }

    private void HandleSetPictureTexture(SetPictureTextureDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath) || string.IsNullOrWhiteSpace(cmd.TexturePath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (FindUiControl(cmd.WindowId, cmd.ControlPath) is IPicture picture)
            {
                picture.SetTexture(cmd.TexturePath, cmd.ResizeToImage);
            }
        });
    }

    private void HandleSetComboBoxSelected(SetComboBoxSelectedDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (FindUiControl(cmd.WindowId, cmd.ControlPath) is IComboBox combo &&
                cmd.SelectedIndex >= -1 &&
                cmd.SelectedIndex < combo.ItemCount)
            {
                combo.SelectedIndex = cmd.SelectedIndex;
            }
        });
    }

    private void HandleSelectTab(SelectTabDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (FindUiControl(cmd.WindowId, cmd.ControlPath) is ITabContainer tabs &&
                cmd.TabIndex >= 0 &&
                cmd.TabIndex < tabs.TabCount)
            {
                tabs.SelectTab(cmd.TabIndex);
            }
        });
    }

    private void HandleCreateItemGrid(CreateItemGridDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.GridId) || cmd.Options is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IUiControl? parent = FindUiControl(cmd.WindowId, cmd.ParentControlPath);
            if (parent is null)
            {
                return;
            }

            string winId = cmd.WindowId.Trim();
            string gridId = cmd.GridId.Trim();
            var key = (winId, gridId);

            IUiItemGrid? previous;
            Action? previousClickDetach;
            lock (_gate)
            {
                _ownedGrids.Remove(key, out previous);
                _gridClickSubs.Remove(key, out previousClickDetach);
            }

            previousClickDetach?.Invoke();
            previous?.Dispose();

            try
            {
                IUiItemGrid grid = _ui.CreateItemGrid(parent, cmd.Options, gridId);
                bool disposeImmediately = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        _ownedGrids[key] = grid;
                    }
                }

                if (disposeImmediately)
                {
                    grid.Dispose();
                }
            }
            catch (Exception ex)
            {
                _log?.Invoke("WARN", ServerBridgeModOwner, $"Failed to create item grid '{winId}/{gridId}': {ex.Message}");
            }
        });
    }

    private void HandleSetGridItem(SetGridItemDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.GridPath) || cmd.Item is null || string.IsNullOrWhiteSpace(cmd.Item.ItemId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IUiItemGrid? grid = ResolveItemGrid(cmd.WindowId, cmd.GridPath);
            if (grid is null)
            {
                return;
            }

            grid.RemoveItem(cmd.Item.ItemId);
            grid.PlaceItem(new UiGridItem(
                ItemId: cmd.Item.ItemId,
                Col: cmd.Item.Col,
                Row: cmd.Item.Row,
                Width: cmd.Item.Width,
                Height: cmd.Item.Height,
                IconPath: cmd.Item.IconPath,
                StackSize: cmd.Item.StackSize,
                Rarity: cmd.Item.Rarity,
                Title: cmd.Item.Title,
                TooltipLines: cmd.Item.TooltipLines));
        });
    }

    private void HandleRemoveGridItem(RemoveGridItemDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.GridPath) || string.IsNullOrWhiteSpace(cmd.ItemId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            ResolveItemGrid(cmd.WindowId, cmd.GridPath)?.RemoveItem(cmd.ItemId);
        });
    }

    private void HandleClearGrid(ClearGridDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.GridPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            ResolveItemGrid(cmd.WindowId, cmd.GridPath)?.Clear();
        });
    }

    private void HandleSetGridClickSubscription(SetGridClickSubscriptionDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.GridPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string winId = cmd.WindowId.Trim();
            string gridPath = cmd.GridPath.Trim();
            var key = (winId, gridPath);

            if (!cmd.Enabled)
            {
                Action? detach;
                lock (_gate)
                {
                    _gridClickSubs.Remove(key, out detach);
                }

                detach?.Invoke();
                return;
            }

            lock (_gate)
            {
                if (_gridClickSubs.ContainsKey(key))
                {
                    return;
                }
            }

            IUiItemGrid? grid = ResolveItemGrid(winId, gridPath);
            if (grid is null)
            {
                return;
            }

            void OnLeftClick(UiGridCellEventArgs args)
            {
                if (!IsDisposed())
                {
                    _systemChannel.Send(new GridCellClickDto(winId, gridPath, args.Col, args.Row, args.Item?.ItemId, MouseButton.Left, args.Modifiers), MsgGridCellClick);
                }
            }

            void OnRightClick(UiGridCellEventArgs args)
            {
                if (!IsDisposed())
                {
                    _systemChannel.Send(new GridCellClickDto(winId, gridPath, args.Col, args.Row, args.Item?.ItemId, MouseButton.Right, args.Modifiers), MsgGridCellClick);
                }
            }

            void OnCtrlClick(UiGridCellEventArgs args)
            {
                if (!IsDisposed())
                {
                    _systemChannel.Send(new GridCellClickDto(winId, gridPath, args.Col, args.Row, args.Item?.ItemId, MouseButton.Left, args.Modifiers | KeyModifiers.Control), MsgGridCellClick);
                }
            }

            grid.CellClicked += OnLeftClick;
            grid.CellRightClicked += OnRightClick;
            grid.CellCtrlClicked += OnCtrlClick;

            Action detachAction = () =>
            {
                grid.CellClicked -= OnLeftClick;
                grid.CellRightClicked -= OnRightClick;
                grid.CellCtrlClicked -= OnCtrlClick;
            };

            bool detachImmediately = false;
            lock (_gate)
            {
                if (_disposed || _gridClickSubs.ContainsKey(key))
                {
                    detachImmediately = true;
                }
                else
                {
                    _gridClickSubs[key] = detachAction;
                }
            }

            if (detachImmediately)
            {
                detachAction();
            }
        });
    }

    private void HandlePlayAudioEx(PlayAudioExDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            int handle = 0;
            if (_audio is not null && !string.IsNullOrWhiteSpace(req.PathOrEvent))
            {
                handle = req.PathOrEvent.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                    ? _audio.PlaySoundFile(req.PathOrEvent, req.Volume, req.Loop)
                    : _audio.PlayEvent(req.PathOrEvent, req.Volume);

                if (handle > 0)
                {
                    bool stopImmediately = false;
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            stopImmediately = true;
                        }
                        else
                        {
                            _ownedAudioChannels.Add(handle);
                        }
                    }

                    if (stopImmediately)
                    {
                        _audio.StopChannel(handle);
                        handle = 0;
                    }
                }
            }

            _systemChannel.Send(new PlayAudioExResponseDto(req.RequestId, handle), MsgPlayAudioExResponse);
        });
    }

    private void HandleStopAudio(StopAudioDto cmd)
    {
        if (_audio is null || cmd.ChannelHandle <= 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            lock (_gate)
            {
                _ownedAudioChannels.Remove(cmd.ChannelHandle);
            }

            _audio.StopChannel(cmd.ChannelHandle);
        });
    }

    private void HandlePlaySoundAtPosition(PlaySoundAtPositionDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            int handle = 0;
            if (_audio is not null && !string.IsNullOrWhiteSpace(req.PathOrEvent))
            {
                AudioChannelHandle ch = _audio.PlaySoundAtPosition(
                    req.PathOrEvent,
                    req.X,
                    req.Y,
                    req.Z,
                    req.Volume,
                    req.MaxDistance,
                    req.Loop);
                handle = ch.Value;

                if (handle > 0)
                {
                    bool stopImmediately = false;
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            stopImmediately = true;
                        }
                        else
                        {
                            _ownedAudioChannels.Add(handle);
                        }
                    }

                    if (stopImmediately)
                    {
                        _audio.StopChannel(handle);
                        handle = 0;
                    }
                }
            }

            _systemChannel.Send(new PlayAudioExResponseDto(req.RequestId, handle), MsgPlayAudioExResponse);
        });
    }

    private void HandleSetAudioPosition(SetAudioPositionDto cmd)
    {
        if (_audio is null || cmd.ChannelHandle <= 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            _audio.SetChannelPosition(new AudioChannelHandle(cmd.ChannelHandle), cmd.X, cmd.Y, cmd.Z, cmd.MaxDistance);
        });
    }

    private void HandleSpawnClientObject(SpawnClientObjectDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            uint objectId = 0;
            if (_world is not null && !string.IsNullOrWhiteSpace(req.MetadataPath))
            {
                objectId = _world.SpawnClientObject(req.MetadataPath, req.X, req.Y, req.Z, req.RotationRadians, req.Scale);
                if (objectId != 0)
                {
                    bool removeImmediately = false;
                    lock (_gate)
                    {
                        if (_disposed)
                        {
                            removeImmediately = true;
                        }
                        else
                        {
                            _ownedWorldObjects.Add(objectId);
                        }
                    }

                    if (removeImmediately)
                    {
                        _world.RemoveClientObject(objectId);
                        objectId = 0;
                    }
                }
            }

            _systemChannel.Send(new SpawnClientObjectResponseDto(req.RequestId, objectId), MsgSpawnClientObjectResponse);
        });
    }

    private void HandleRemoveClientObject(RemoveClientObjectDto cmd)
    {
        if (_world is null || cmd.ObjectId == 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            lock (_gate)
            {
                _ownedWorldObjects.Remove(cmd.ObjectId);
            }

            _world.RemoveClientObject(cmd.ObjectId);
        });
    }

    private void HandleSetExtendedU32Stacks(SetExtendedU32StacksDto cmd)
    {
        if (_stackExtension is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            _stackExtension.SetExtendedU32StacksEnabledForOwner(ServerBridgeModOwner, cmd.Enabled);
            if (cmd.FormatMillions.HasValue)
            {
                _stackExtension.SetFormatMillionsEnabledForOwner(ServerBridgeModOwner, cmd.FormatMillions.Value);
            }
        });
    }

    private void HandleSetEntityStackOverride(SetEntityStackOverrideDto cmd)
    {
        if (_stackExtension is null || cmd.EntityId == 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            _stackExtension.SetEntityStackOverrideForOwner(ServerBridgeModOwner, cmd.EntityId, cmd.StackSize);
        });
    }

    private void HandleSetCompactSockets(SetCompactSocketsDto cmd)
    {
        if (_ui is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            _ui.SetCompactSocketsEnabledForOwner(ServerBridgeModOwner, cmd.Enabled);
        });
    }

    // -------------------------------------------------------------------------
    // LECE 1.6.0 — Overlay & Phase 5 Gap Handlers
    // -------------------------------------------------------------------------

    private void HandleRegisterOverlayTab(RegisterOverlayTabDto cmd)
    {
        if (_overlay is null || string.IsNullOrWhiteSpace(cmd.Id) || string.IsNullOrWhiteSpace(cmd.Label))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string tabId = cmd.Id.Trim();
            ServerOverlayTabState? existing;
            lock (_gate)
            {
                _overlayTabs.Remove(tabId, out existing);
            }

            existing?.Registration?.Dispose();

            var state = new ServerOverlayTabState
            {
                TabId = tabId,
                Elements = cmd.Elements ?? [],
            };
            SeedElementStates(state, state.Elements);

            var desc = new OverlayTabDescriptor(
                Id: tabId,
                Label: cmd.Label.Trim(),
                Group: string.IsNullOrWhiteSpace(cmd.Group) ? "SERVER" : cmd.Group.Trim(),
                Order: cmd.Order,
                Summary: cmd.Summary,
                OwnerModId: ServerBridgeModOwner);

            IDisposable reg = _overlay.RegisterTab(desc, ui => DrawServerOverlayTab(ui, state));
            state.Registration = reg;

            bool disposeImmediately = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _overlayTabs[tabId] = state;
                }
            }

            if (disposeImmediately)
            {
                reg.Dispose();
            }
        });
    }

    private void HandleUpdateOverlayTabContent(UpdateOverlayTabContentDto cmd)
    {
        if (_overlay is null || string.IsNullOrWhiteSpace(cmd.TabId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            ServerOverlayTabState? state;
            lock (_gate)
            {
                _overlayTabs.TryGetValue(cmd.TabId.Trim(), out state);
            }

            if (state is null)
            {
                return;
            }

            IReadOnlyList<ServerOverlayElementDto> elements = cmd.Elements ?? [];
            lock (state.Gate)
            {
                state.Elements = elements;
                SeedElementStates(state, elements);
            }
        });
    }

    private void HandleUnregisterOverlayTab(UnregisterOverlayTabDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.TabId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            ServerOverlayTabState? existing;
            lock (_gate)
            {
                _overlayTabs.Remove(cmd.TabId.Trim(), out existing);
            }

            existing?.Registration?.Dispose();
        });
    }

    private void HandleSetOverlayVisible(SetOverlayVisibleDto cmd)
    {
        if (_overlay is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _overlay.IsVisible = cmd.Visible;
            }
        });
    }

    private void HandleQueryOverlayState(QueryOverlayStateDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            OverlayState state = _overlay?.GetState() ?? OverlayState.Empty;
            _systemChannel.Send(new OverlayStateResponseDto(req.RequestId, state), MsgOverlayStateResponse);
        });
    }

    private void HandleCaptureScreenshot(CaptureScreenshotDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        if (_overlay is null)
        {
            _systemChannel.Send(new CaptureScreenshotResponseDto(req.RequestId, false, null, "Overlay service unavailable."), MsgCaptureScreenshotResponse);
            return;
        }

        int timeoutMs = req.TimeoutMs > 0 ? req.TimeoutMs : 3000;
        _ = Task.Run(async () =>
        {
            try
            {
                byte[]? png = await _overlay.CaptureScreenshotPngAsync(req.IncludeOverlay, timeoutMs).ConfigureAwait(false);
                if (!IsDisposed())
                {
                    _systemChannel.Send(
                        new CaptureScreenshotResponseDto(req.RequestId, png is { Length: > 0 }, png, png is { Length: > 0 } ? null : "Screenshot capture returned empty image."),
                        MsgCaptureScreenshotResponse);
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed())
                {
                    _systemChannel.Send(
                        new CaptureScreenshotResponseDto(req.RequestId, false, null, ex.Message),
                        MsgCaptureScreenshotResponse);
                }
            }
        });
    }

    private void HandleQueryRecentLogs(QueryRecentLogsDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IReadOnlyList<OverlayLogEntry> entries = _overlay?.GetRecentLogs(req.MaxCount > 0 ? req.MaxCount : 500) ?? [];
            _systemChannel.Send(new RecentLogsResponseDto(req.RequestId, entries), MsgRecentLogsResponse);
        });
    }

    private void HandleInvokeControlAction(InvokeControlActionDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (_overlay is null || string.IsNullOrWhiteSpace(req.ActionName))
            {
                _systemChannel.Send(new InvokeControlActionResponseDto(req.RequestId, false, "{}", "Overlay control action unavailable."), MsgInvokeControlActionResponse);
                return;
            }

            try
            {
                bool found = _overlay.TryInvokeControlAction(req.ActionName, req.RequestJson, out string responseJson);
                _systemChannel.Send(
                    new InvokeControlActionResponseDto(req.RequestId, found, responseJson ?? "{}", found ? null : $"Control action '{req.ActionName}' not found."),
                    MsgInvokeControlActionResponse);
            }
            catch (Exception ex)
            {
                _systemChannel.Send(
                    new InvokeControlActionResponseDto(req.RequestId, true, "{}", ex.Message),
                    MsgInvokeControlActionResponse);
            }
        });
    }

    private static void SeedElementStates(ServerOverlayTabState state, IReadOnlyList<ServerOverlayElementDto> elements)
    {
        var liveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectElementIds(elements, liveIds);
        foreach (string stale in state.BoolStates.Keys.Where(k => !liveIds.Contains(k)).ToArray())
            state.BoolStates.Remove(stale);
        foreach (string stale in state.FloatStates.Keys.Where(k => !liveIds.Contains(k)).ToArray())
            state.FloatStates.Remove(stale);
        foreach (string stale in state.IntStates.Keys.Where(k => !liveIds.Contains(k)).ToArray())
            state.IntStates.Remove(stale);
        foreach (string stale in state.StringStates.Keys.Where(k => !liveIds.Contains(k)).ToArray())
            state.StringStates.Remove(stale);

        SeedElementStatesCore(state, elements);
    }

    private static void CollectElementIds(IReadOnlyList<ServerOverlayElementDto> elements, HashSet<string> ids)
    {
        foreach (ServerOverlayElementDto el in elements)
        {
            if (!string.IsNullOrWhiteSpace(el.Id))
            {
                ids.Add(el.Id.Trim());
            }

            if (el.Children is { Count: > 0 })
            {
                CollectElementIds(el.Children, ids);
            }
        }
    }

    private static void SeedElementStatesCore(
        ServerOverlayTabState state, IReadOnlyList<ServerOverlayElementDto> elements)
    {
        foreach (ServerOverlayElementDto el in elements)
        {
            if (!string.IsNullOrWhiteSpace(el.Id))
            {
                string id = el.Id.Trim();
                switch (el.Kind)
                {
                    case 13: // Checkbox
                        state.BoolStates[id] = el.BoolValue;
                        break;
                    case 14: // SliderFloat
                        state.FloatStates[id] = el.FloatValue;
                        break;
                    case 15: // SliderInt
                    case 17: // Combo
                        state.IntStates[id] = el.IntValue;
                        break;
                    case 16: // InputText
                        state.StringStates[id] = el.Text ?? string.Empty;
                        break;
                }
            }

            if (el.Children is { Count: > 0 })
            {
                SeedElementStatesCore(state, el.Children);
            }
        }
    }

    private void DrawServerOverlayTab(IOverlayDraw ui, ServerOverlayTabState state)
    {
        IReadOnlyList<ServerOverlayElementDto> snapshot;
        lock (state.Gate)
        {
            snapshot = state.Elements;
        }

        for (int i = 0; i < snapshot.Count; i++)
        {
            DrawServerOverlayElement(ui, state, snapshot[i], i);
        }
    }

    private void DrawServerOverlayElement(IOverlayDraw ui, ServerOverlayTabState state, ServerOverlayElementDto el, int index)
    {
        string elId = string.IsNullOrWhiteSpace(el.Id) ? $"el_{index}" : el.Id.Trim();
        string label = string.IsNullOrWhiteSpace(el.Label) ? (el.Text ?? elId) : el.Label;
        string widgetLabel = $"{label}##{elId}";

        switch (el.Kind)
        {
            case 0: // Text
                ui.Text(el.Text ?? string.Empty);
                break;
            case 1: // TextColored
                ui.TextColored(el.ColorAbgr ?? OverlayColors.Text, el.Text ?? string.Empty);
                break;
            case 2: // TextWrapped
                ui.TextWrapped(el.Text ?? string.Empty, el.ColorAbgr);
                break;
            case 3: // TextDisabled
                ui.TextDisabled(el.Text ?? string.Empty);
                break;
            case 4: // BulletText
                ui.BulletText(el.Text ?? string.Empty);
                break;
            case 5: // Separator
                ui.Separator();
                break;
            case 6: // SeparatorText
                ui.SeparatorText(el.Label ?? el.Text ?? string.Empty);
                break;
            case 7: // Spacing
                ui.Spacing();
                break;
            case 8: // SameLine
                ui.SameLine(el.Width, el.Height > 0f ? el.Height : -1f);
                break;
            case 9: // ProgressBar
                ui.ProgressBar(el.FloatValue, el.Width != 0f ? el.Width : -1f, el.Height, el.Text);
                break;
            case 10: // BadgeChip
                ui.BadgeChip(el.Label ?? el.Text ?? string.Empty, el.BackgroundAbgr ?? OverlayColors.ChipBg, el.ColorAbgr ?? OverlayColors.Text);
                break;
            case 11: // Button
                if (ui.Button(widgetLabel, el.Width, el.Height))
                {
                    EmitOverlayWidgetEvent(state.TabId, elId, "Clicked");
                }
                break;
            case 12: // SmallButton
                if (ui.SmallButton(widgetLabel))
                {
                    EmitOverlayWidgetEvent(state.TabId, elId, "Clicked");
                }
                break;
            case 13: // Checkbox
            {
                bool val;
                lock (state.Gate) { val = state.BoolStates.TryGetValue(elId, out bool cur) ? cur : el.BoolValue; }
                if (ui.Checkbox(widgetLabel, ref val))
                {
                    lock (state.Gate) { state.BoolStates[elId] = val; }
                    EmitOverlayWidgetEvent(state.TabId, elId, "Changed", boolValue: val);
                }
                break;
            }
            case 14: // SliderFloat
            {
                float val;
                lock (state.Gate) { val = state.FloatStates.TryGetValue(elId, out float cur) ? cur : el.FloatValue; }
                float max = el.MaxFloat > el.MinFloat ? el.MaxFloat : el.MinFloat + 1f;
                if (ui.SliderFloat(widgetLabel, ref val, el.MinFloat, max))
                {
                    lock (state.Gate) { state.FloatStates[elId] = val; }
                    EmitOverlayWidgetEvent(state.TabId, elId, "Changed", floatValue: val);
                }
                break;
            }
            case 15: // SliderInt
            {
                int val;
                lock (state.Gate) { val = state.IntStates.TryGetValue(elId, out int cur) ? cur : el.IntValue; }
                int max = el.MaxInt > el.MinInt ? el.MaxInt : el.MinInt + 1;
                if (ui.SliderInt(widgetLabel, ref val, el.MinInt, max))
                {
                    lock (state.Gate) { state.IntStates[elId] = val; }
                    EmitOverlayWidgetEvent(state.TabId, elId, "Changed", intValue: val);
                }
                break;
            }
            case 16: // InputText
            {
                string val;
                lock (state.Gate) { val = state.StringStates.TryGetValue(elId, out string? cur) ? cur : (el.Text ?? string.Empty); }
                string? hint = el.Items is { Count: > 0 } ? el.Items[0] : null;
                OverlayInputTextResult res = ui.InputText(widgetLabel, ref val, hint);
                if (res.Submitted || res.Changed)
                {
                    lock (state.Gate) { state.StringStates[elId] = val; }
                    EmitOverlayWidgetEvent(state.TabId, elId, res.Submitted ? "Submitted" : "Changed", stringValue: val);
                }
                break;
            }
            case 17: // Combo
            {
                IReadOnlyList<string> items = el.Items ?? [];
                int idx;
                lock (state.Gate) { idx = state.IntStates.TryGetValue(elId, out int cur) ? cur : el.IntValue; }
                if (items.Count > 0 && ui.Combo(widgetLabel, ref idx, items))
                {
                    lock (state.Gate) { state.IntStates[elId] = idx; }
                    string? selectedStr = idx >= 0 && idx < items.Count ? items[idx] : null;
                    EmitOverlayWidgetEvent(state.TabId, elId, "Selected", intValue: idx, stringValue: selectedStr);
                }
                break;
            }
            case 18: // Selectable
                if (ui.Selectable(widgetLabel, el.BoolValue, OverlaySelectableFlags.None, el.Width, el.Height))
                {
                    EmitOverlayWidgetEvent(state.TabId, elId, "Selected", boolValue: !el.BoolValue);
                }
                break;
            case 19: // CollapsingHeader
                if (ui.BeginCollapsingHeader(widgetLabel, el.BoolValue ? OverlayTreeNodeFlags.DefaultOpen : OverlayTreeNodeFlags.None))
                {
                    if (el.Children is { Count: > 0 })
                    {
                        for (int c = 0; c < el.Children.Count; c++)
                        {
                            DrawServerOverlayElement(ui, state, el.Children[c], c);
                        }
                    }
                }
                ui.EndCollapsingHeader();
                break;
            case 20: // Group
                ui.BeginGroup();
                if (el.Children is { Count: > 0 })
                {
                    for (int c = 0; c < el.Children.Count; c++)
                    {
                        DrawServerOverlayElement(ui, state, el.Children[c], c);
                    }
                }
                ui.EndGroup();
                break;
            case 21: // Table
                if (el.Table is { Columns.Count: > 0 } tbl)
                {
                    ui.BeginTable(string.IsNullOrWhiteSpace(tbl.Id) ? elId : tbl.Id, tbl.Columns.Count, tbl.Flags);
                    foreach (string col in tbl.Columns)
                    {
                        ui.TableSetupColumn(col ?? string.Empty);
                    }
                    ui.TableHeadersRow();
                    if (tbl.Rows is not null)
                    {
                        foreach (string[] row in tbl.Rows)
                        {
                            ui.TableNextRow();
                            for (int colIdx = 0; colIdx < tbl.Columns.Count; colIdx++)
                            {
                                ui.TableNextColumn();
                                ui.Text(row is not null && colIdx < row.Length ? (row[colIdx] ?? string.Empty) : string.Empty);
                            }
                        }
                    }
                    ui.EndTable();
                }
                break;
            case 22: // Plot
                if (el.Plot is { } plot)
                {
                    ui.BeginPlot(
                        plot.Title ?? elId,
                        plot.Width != 0f ? plot.Width : -1f,
                        plot.Height > 0f ? plot.Height : 160f,
                        plot.XLabel,
                        plot.YLabel,
                        plot.AutoFit,
                        plot.YMin,
                        plot.YMax);
                    if (plot.Series is not null)
                    {
                        foreach (ServerOverlayPlotSeriesDto series in plot.Series)
                        {
                            string sLabel = series.Label ?? "Series";
                            uint sColor = series.ColorAbgr != 0 ? series.ColorAbgr : OverlayColors.Accent;
                            if (series.Kind == 3)
                            {
                                ui.PlotHorizontalLine(sLabel, series.YValue, sColor);
                            }
                            else if (series.Xs is { Length: > 0 } && series.Ys is { Length: > 0 })
                            {
                                int len = Math.Min(series.Xs.Length, series.Ys.Length);
                                ui.PlotLineXY(sLabel, series.Xs.AsSpan(0, len), series.Ys.AsSpan(0, len), sColor);
                            }
                            else if (series.Values is { Length: > 0 })
                            {
                                ui.PlotLine(sLabel, series.Values, sColor, series.Shaded, series.XStart, series.XStep != 0f ? series.XStep : 1f);
                            }
                        }
                    }
                    ui.EndPlot();
                }
                break;
            case 23: // Canvas
                if (el.Canvas is { } canvas)
                {
                    ui.BeginCanvas(
                        string.IsNullOrWhiteSpace(canvas.Id) ? elId : canvas.Id,
                        canvas.Width > 0f ? canvas.Width : 320f,
                        canvas.Height > 0f ? canvas.Height : 200f,
                        canvas.BackgroundAbgr != 0 ? canvas.BackgroundAbgr : OverlayColors.CanvasBg);
                    if (canvas.Primitives is not null)
                    {
                        foreach (ServerOverlayDrawPrimitiveDto p in canvas.Primitives)
                        {
                            uint c = p.ColorAbgr != 0 ? p.ColorAbgr : OverlayColors.Text;
                            float thick = p.Thickness > 0f ? p.Thickness : 1f;
                            switch (p.Kind)
                            {
                                case 0: // Line
                                    ui.CanvasLine(p.X0, p.Y0, p.X1, p.Y1, c, thick);
                                    break;
                                case 1: // Rect
                                    ui.CanvasRect(p.X0, p.Y0, p.X1, p.Y1, c, p.Filled, thick);
                                    break;
                                case 2: // Circle
                                    ui.CanvasCircle(p.X0, p.Y0, p.Radius, c, p.Filled, thick);
                                    break;
                                case 3: // Triangle
                                    ui.CanvasTriangle(p.X0, p.Y0, p.X1, p.Y1, p.X2, p.Y2, c, p.Filled);
                                    break;
                                case 4: // Text
                                    ui.CanvasText(p.X0, p.Y0, c, p.Text ?? string.Empty);
                                    break;
                                case 5: // Polyline
                                    if (p.Points is { Count: >= 2 })
                                    {
                                        for (int k = 1; k < p.Points.Count; k++)
                                        {
                                            ui.CanvasLine(p.Points[k - 1].X, p.Points[k - 1].Y, p.Points[k].X, p.Points[k].Y, c, thick);
                                        }
                                    }
                                    break;
                            }
                        }
                    }
                    ui.EndCanvas();
                }
                break;
        }
    }

    private void EmitOverlayWidgetEvent(
        string tabId,
        string elementId,
        string eventKind,
        bool? boolValue = null,
        int? intValue = null,
        float? floatValue = null,
        string? stringValue = null)
    {
        if (!IsDisposed())
        {
            _systemChannel.Send(
                new OverlayWidgetEventDto(tabId, elementId, eventKind, boolValue, intValue, floatValue, stringValue),
                MsgOverlayWidgetEvent);
        }
    }

    private void HandleGetClipboardText(GetClipboardTextDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string? text = _clipboard?.GetText();
            _systemChannel.Send(new ClipboardTextResponseDto(req.RequestId, text), MsgClipboardTextResponse);
        });
    }

    private void HandleSetClipboardText(SetClipboardTextDto cmd)
    {
        if (_clipboard is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _clipboard.SetText(cmd.Text ?? string.Empty);
            }
        });
    }

    private void HandleSendChatLine(SendChatLineDto cmd)
    {
        if (_chat is null || string.IsNullOrWhiteSpace(cmd.Text))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _chat.SendLine(cmd.Text);
            }
        });
    }

    private void HandleRegisterChatFilter(RegisterChatFilterDto cmd)
    {
        if (_chat is null || string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string id = cmd.Id.Trim();
            IDisposable? existing;
            lock (_gate)
            {
                _chatFilters.Remove(id, out existing);
            }

            existing?.Dispose();

            StringComparison cmp = cmd.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Regex? regex = null;
            if (!string.IsNullOrWhiteSpace(cmd.RegexPattern))
            {
                try
                {
                    RegexOptions opts = RegexOptions.CultureInvariant | (cmd.IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
                    regex = new Regex(cmd.RegexPattern, opts, TimeSpan.FromMilliseconds(100));
                }
                catch (ArgumentException ex)
                {
                    _log?.Invoke("WARN", ServerBridgeModOwner, $"Invalid regex in chat filter '{id}': {ex.Message}");
                    return;
                }
            }

            IDisposable reg = _chat.RegisterInterceptor((sender, text) =>
            {
                if (!string.IsNullOrEmpty(cmd.SenderContains) &&
                    (sender is null || !sender.Contains(cmd.SenderContains, cmp)))
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(cmd.TextContains) &&
                    (text is null || !text.Contains(cmd.TextContains, cmp)))
                {
                    return false;
                }

                if (regex is not null)
                {
                    try
                    {
                        if (!regex.IsMatch(text ?? string.Empty))
                        {
                            return false;
                        }
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        return false;
                    }
                }

                if (cmd.ForwardToServer && !IsDisposed())
                {
                    _systemChannel.Send(new ChatMessageMatchedDto(id, sender ?? string.Empty, text ?? string.Empty, cmd.Suppress), MsgChatMessageMatched);
                }

                return cmd.Suppress;
            });

            bool disposeImmediately = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _chatFilters[id] = reg;
                }
            }

            if (disposeImmediately)
            {
                reg.Dispose();
            }
        });
    }

    private void HandleRemoveChatFilter(RemoveChatFilterDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Id))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            IDisposable? existing;
            lock (_gate)
            {
                _chatFilters.Remove(cmd.Id.Trim(), out existing);
            }

            existing?.Dispose();
        });
    }

    private void HandleRegisterVirtualTextFile(RegisterVirtualTextFileDto cmd)
    {
        if (_files is null || string.IsNullOrWhiteSpace(cmd.VirtualPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string key = ClientTextEncoding.NormalizeVirtualPath(cmd.VirtualPath);
            IDisposable? existing;
            lock (_gate)
            {
                _virtualFiles.Remove(key, out existing);
            }

            existing?.Dispose();

            IDisposable reg = _files.RegisterVirtualTextFileForMod(ServerBridgeModOwner, key, cmd.Text ?? string.Empty, cmd.Priority);
            bool disposeImmediately = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _virtualFiles[key] = reg;
                }
            }

            if (disposeImmediately)
            {
                reg.Dispose();
            }
        });
    }

    private void HandleRemoveVirtualFile(RemoveVirtualFileDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.VirtualPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            string key = ClientTextEncoding.NormalizeVirtualPath(cmd.VirtualPath);
            IDisposable? existing;
            lock (_gate)
            {
                _virtualFiles.Remove(key, out existing);
            }

            existing?.Dispose();
        });
    }

    private void HandleReadStockGameFile(ReadStockGameFileDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            string vp = req.VirtualPath ?? string.Empty;
            byte[]? raw = _files?.ReadStockGameFile(vp);
            if (raw is null)
            {
                _systemChannel.Send(new ReadStockGameFileResponseDto(req.RequestId, false, vp, null, null), MsgReadStockGameFileResponse);
                return;
            }

            string? text = req.AsText ? ClientTextEncoding.DecodeText(raw) : null;
            byte[]? bytesOut = req.AsText ? null : raw;
            _systemChannel.Send(new ReadStockGameFileResponseDto(req.RequestId, true, vp, text, bytesOut), MsgReadStockGameFileResponse);
        });
    }

    private void HandleInvalidateAsset(InvalidateAssetDto cmd)
    {
        if (_files is null || string.IsNullOrWhiteSpace(cmd.VirtualPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _files.Invalidate(cmd.VirtualPath);
            }
        });
    }

    private void HandleInvokeGealFunction(InvokeGealFunctionDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (_scripts is null || string.IsNullOrWhiteSpace(req.FunctionName))
            {
                _systemChannel.Send(
                    new InvokeGealFunctionResponseDto(req.RequestId, false, new GealValueDto(GealValueKind.Null), "Script service unavailable."),
                    MsgInvokeGealFunctionResponse);
                return;
            }

            GealValue[] args = req.Arguments is { Count: > 0 }
                ? [.. req.Arguments.Select(MapToGealValue)]
                : [];
            GealInvocationResult res = req.IsEvent
                ? _scripts.InvokeEvent(req.ObjectId, req.FunctionName, args)
                : _scripts.InvokeFunction(req.ObjectId, req.FunctionName, args);

            _systemChannel.Send(
                new InvokeGealFunctionResponseDto(req.RequestId, res.Succeeded, MapFromGealValue(res.ReturnValue), res.Error),
                MsgInvokeGealFunctionResponse);
        });
    }

    private void HandleQueryGealBuiltins(QueryGealBuiltinsDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IReadOnlyList<string> builtins = _scripts is not null ? [.. _scripts.GetRegisteredBuiltins()] : [];
            _systemChannel.Send(new GealBuiltinsResponseDto(req.RequestId, builtins), MsgGealBuiltinsResponse);
        });
    }

    private void HandleCreateControl(CreateControlDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            IUiControl? parent = FindUiControl(cmd.WindowId, cmd.ParentControlPath);
            if (parent is null)
            {
                return;
            }

            IUiControl ctrl = _ui.CreateControl(
                parent,
                cmd.Kind,
                string.IsNullOrWhiteSpace(cmd.ControlId) ? null : cmd.ControlId.Trim());
            bool disposedAfterCreate;
            lock (_gate)
            {
                disposedAfterCreate = _disposed;
                if (!disposedAfterCreate)
                {
                    _ownedControls.Add(ctrl);
                }
            }

            if (disposedAfterCreate)
            {
                try { ctrl.Destroy(); }
                catch { }
                return;
            }
            if (!string.IsNullOrEmpty(cmd.InitialText))
            {
                ctrl.Text = cmd.InitialText;
            }

            if (!string.IsNullOrWhiteSpace(cmd.TexturePath) && ctrl is IPicture pic)
            {
                pic.SetTexture(cmd.TexturePath);
            }
        });
    }

    private void HandleSetControlPosition(SetControlPositionDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is { } ctrl)
            {
                ctrl.SetPosition(cmd.X, cmd.Y);
            }
        });
    }

    private void HandleSetControlSize(SetControlSizeDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is { } ctrl)
            {
                ctrl.SetSize(cmd.Width, cmd.Height);
            }
        });
    }

    private void HandleSetControlEnabled(SetControlEnabledDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is { } ctrl)
            {
                ctrl.IsEnabled = cmd.Enabled;
            }
        });
    }

    private void HandleDestroyControl(DestroyControlDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is { } ctrl)
            {
                lock (_gate)
                {
                    _ownedControls.Remove(ctrl);
                }

                ctrl.Destroy();
            }
        });
    }

    private void HandleAddComboBoxItem(AddComboBoxItemDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is IComboBox combo)
            {
                combo.AddItem(cmd.Text ?? string.Empty, cmd.Enabled, cmd.Tag);
            }
        });
    }

    private void HandleAddTab(AddTabDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is ITabContainer tabs)
            {
                tabs.AddTab(cmd.Title ?? string.Empty, cmd.IconPath, cmd.Hidden);
            }
        });
    }

    private void HandleClearTabs(ClearTabsDto cmd)
    {
        if (_ui is null || string.IsNullOrWhiteSpace(cmd.WindowId) || string.IsNullOrWhiteSpace(cmd.ControlPath))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed() && FindUiControl(cmd.WindowId, cmd.ControlPath) is ITabContainer tabs)
            {
                tabs.ClearTabs();
            }
        });
    }

    private void HandleSetLocalStat(SetLocalStatDto cmd)
    {
        if (_stats is null)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            if (cmd.StatId.HasValue)
            {
                if (_stats is StatsService svc)
                {
                    svc.SetLocalStatForOwner(ServerBridgeModOwner, cmd.EntityId, cmd.StatId.Value, cmd.Value);
                }
                else
                {
                    var key = (cmd.EntityId, cmd.StatId.Value);
                    bool needPrior;
                    lock (_gate)
                    {
                        needPrior = !_ownedNumericStatPrev.ContainsKey(key);
                    }

                    int prior = needPrior ? _stats.ReadStat(cmd.EntityId, cmd.StatId.Value) : 0;
                    _stats.SetLocalStat(cmd.EntityId, cmd.StatId.Value, cmd.Value);
                    if (needPrior)
                    {
                        lock (_gate)
                        {
                            _ownedNumericStatPrev.TryAdd(key, prior);
                        }
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(cmd.StatKey))
            {
                if (_stats is StatsService svc)
                {
                    svc.SetLocalStatForOwner(ServerBridgeModOwner, cmd.StatKey, cmd.Value);
                }
                else
                {
                    bool needPrior;
                    lock (_gate)
                    {
                        needPrior = !_ownedNamedStatPrev.ContainsKey(cmd.StatKey);
                    }

                    int prior = needPrior ? _stats.GetStat(cmd.StatKey) : 0;
                    _stats.SetLocalStat(cmd.StatKey, cmd.Value);
                    if (needPrior)
                    {
                        lock (_gate)
                        {
                            _ownedNamedStatPrev.TryAdd(cmd.StatKey, prior);
                        }
                    }
                }
            }
        });
    }

    private void HandleSetAudioChannelVolume(SetAudioChannelVolumeDto cmd)
    {
        if (_audio is null || cmd.ChannelHandle <= 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _audio.SetChannelVolume(cmd.ChannelHandle, cmd.Volume);
            }
        });
    }

    private void HandleQueryAudioChannelPlaying(QueryAudioChannelPlayingDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            bool isPlaying = _audio is not null && req.ChannelHandle > 0 && _audio.IsChannelPlaying(req.ChannelHandle);
            _systemChannel.Send(new AudioChannelPlayingResponseDto(req.RequestId, isPlaying), MsgAudioChannelPlayingResponse);
        });
    }

    private void HandleShowToastWithId(ShowToastWithIdDto req)
    {
        if (string.IsNullOrWhiteSpace(req.RequestId))
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed())
            {
                return;
            }

            TimeSpan? duration = req.DurationMs > 0 ? TimeSpan.FromMilliseconds(req.DurationMs) : null;
            ulong toastId = _toasts.ShowForMod(ServerBridgeModOwner, req.Title ?? string.Empty, req.Message ?? string.Empty, req.Severity, duration);
            _systemChannel.Send(new ShowToastWithIdResponseDto(req.RequestId, toastId), MsgShowToastWithIdResponse);
        });
    }

    private void HandleDismissToast(DismissToastDto cmd)
    {
        if (cmd.ToastId == 0)
        {
            return;
        }

        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _toasts.Dismiss(cmd.ToastId);
            }
        });
    }

    private void HandleClearToasts(ClearToastsDto _)
    {
        RunOnGameThreadGuarded(() =>
        {
            if (!IsDisposed())
            {
                _toasts.ClearForMod(ServerBridgeModOwner);
            }
        });
    }

    private static GealValue MapToGealValue(GealValueDto dto) => dto.Kind switch
    {
        GealValueKind.Integer => GealValue.FromInt(dto.IntValue),
        GealValueKind.Float => GealValue.FromFloat(dto.FloatValue),
        GealValueKind.Bool => GealValue.FromBool(dto.BoolValue),
        GealValueKind.String => GealValue.FromString(dto.StringValue ?? string.Empty),
        GealValueKind.ObjectId => GealValue.FromObjectId(dto.ObjectIdValue),
        _ => GealValue.Null,
    };

    private static GealValueDto MapFromGealValue(GealValue val) => new(
        val.Kind,
        val.IntValue,
        val.FloatValue,
        val.BoolValue,
        val.StringValue,
        val.ObjectIdValue);

    private IUiControl? FindUiControl(string windowId, string? controlPath)
    {
        if (_ui is null)
        {
            return null;
        }

        IUiWindow? window = !string.IsNullOrWhiteSpace(windowId)
            ? _ui.GetWindow(windowId)
            : _ui.OpenWindows.FirstOrDefault();
        if (window is null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(controlPath) ? window : window.Find(controlPath);
    }

    private IUiItemGrid? ResolveItemGrid(string windowId, string gridPath)
    {
        var key = (windowId.Trim(), gridPath.Trim());
        lock (_gate)
        {
            if (_ownedGrids.TryGetValue(key, out IUiItemGrid? owned))
            {
                return owned;
            }
        }

        return FindUiControl(windowId, gridPath) as IUiItemGrid;
    }

    private void HandleWindowTreeInvalidated(string windowId)
    {
        if (string.IsNullOrWhiteSpace(windowId))
        {
            return;
        }

        Action[] detaches;
        lock (_gate)
        {
            var clickKeys = _gridClickSubs.Keys
                .Where(k => string.Equals(k.WindowId, windowId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            detaches = new Action[clickKeys.Length];
            for (int i = 0; i < clickKeys.Length; i++)
            {
                if (_gridClickSubs.Remove(clickKeys[i], out Action? d))
                {
                    detaches[i] = d;
                }
            }

            var gridKeys = _ownedGrids.Keys
                .Where(k => string.Equals(k.WindowId, windowId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var gk in gridKeys)
            {
                _ownedGrids.Remove(gk);
            }
        }

        foreach (Action? detach in detaches)
        {
            try { detach?.Invoke(); }
            catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Client Event Forwarders (Opt-In Subscriptions)
    // -------------------------------------------------------------------------

    private void OnScreenChanged(ScreenChangedEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        _systemChannel.Send(
            new ScreenChangedDto(CaptureScreenSnapshot(), ChangedPanel: args.Panel, PanelIsOpen: args.IsOpen),
            MsgScreenStateChanged);
    }

    private void OnPreGameScreenChanged(PreGameScreenChangedEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        _systemChannel.Send(
            new ScreenChangedDto(CaptureScreenSnapshot(), PreGameChanged: true),
            MsgScreenStateChanged);
    }

    private void OnActiveStashTabChanged(ActiveStashTabChangedEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        _systemChannel.Send(
            new ScreenChangedDto(CaptureScreenSnapshot(), StashTabChanged: true),
            MsgScreenStateChanged);
    }

    private void OnHoverChanged(HoverChangedEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        HoverStateSnapshotDto snapshot = CaptureHoverSnapshot(args.Control, args.Item, args.CursorItem);
        _systemChannel.Send(snapshot, MsgHoverStateChanged);
    }

    private void OnAreaEntered(AreaEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        AreaInfo? area = args.Area ?? _lifecycle?.CurrentArea;
        IReadOnlyList<uint> rulesets = area?.ActiveRulesetIds is { Count: > 0 } areaRulesets
            ? areaRulesets
            : [.. args.ActiveRulesetIds.Select(static id => (uint)id)];

        _systemChannel.Send(
            new AreaChangedDto(
                Kind: 0,
                AreaId: args.AreaId ?? string.Empty,
                Area: area,
                Seed: args.Seed,
                ActiveRulesetIds: rulesets,
                TransitionType: args.TransitionType != AreaTransitionType.Exit
                    ? args.TransitionType
                    : (area?.TransitionType ?? AreaTransitionType.Exit)),
            MsgAreaChanged);
    }

    private void OnAreaLeft(string areaId)
    {
        if (IsDisposed())
        {
            return;
        }

        _systemChannel.Send(
            new AreaChangedDto(Kind: 1, AreaId: areaId ?? string.Empty, Area: null, Seed: 0u, ActiveRulesetIds: null),
            MsgAreaChanged);
    }

    private void OnFilterReloaded(ItemFilterReloadedEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        _systemChannel.Send(args, MsgFilterReloaded);
    }

    // -------------------------------------------------------------------------
    // Snapshot Mappers & Cleanup
    // -------------------------------------------------------------------------

    private ScreenStateSnapshotDto CaptureScreenSnapshot() =>
        new(_screens.CurrentPreGameScreen, _screens.ActivePanels, _screens.ActiveStashTab);

    private static HoveredItemSnapshotDto? MapHoveredItem(HoveredItemInfo? item) =>
        item is null
            ? null
            : new HoveredItemSnapshotDto(
                item.ItemId,
                item.InventoryId,
                item.GridX,
                item.GridY,
                item.Width,
                item.Height,
                item.MetadataPath,
                item.BaseName,
                item.StackSize,
                item.MaxStackSize,
                item.Rarity,
                item.IsIdentified,
                item.IsCorrupted,
                item.ItemLevel,
                item.ItemClassId,
                unchecked((ulong)item.EntityHandle),
                unchecked((ulong)item.ControlHandle));

    private static WorldEntitySnapshotDto MapWorldEntity(WorldEntitySnapshot entity) =>
        new(
            entity.EntityId,
            unchecked((ulong)entity.EntityHandle),
            entity.Kind,
            entity.MetadataPath,
            entity.GridX,
            entity.GridY,
            entity.Position,
            entity.Hp,
            entity.MaxHp,
            entity.Rarity,
            entity.IsFilterVisible,
            MapHoveredItem(entity.WorldItem));

    private static HoverStateSnapshotDto CaptureHoverSnapshot(IUiControl? control, HoveredItemInfo? item, CursorItemInfo? cursor)
    {
        HoveredItemSnapshotDto? itemDto = MapHoveredItem(item);

        CursorItemSnapshotDto? cursorDto = cursor is null
            ? null
            : new CursorItemSnapshotDto(
                cursor.Mode,
                cursor.ItemId,
                cursor.SourceInventoryId,
                cursor.SourceGridX,
                cursor.SourceGridY,
                cursor.Width,
                cursor.Height,
                cursor.MetadataPath,
                cursor.BaseName,
                cursor.StackSize,
                cursor.MaxStackSize,
                cursor.Rarity,
                cursor.IsIdentified,
                cursor.IsCorrupted,
                cursor.ShiftKeep,
                unchecked((ulong)cursor.EntityHandle));

        return new HoverStateSnapshotDto(
            control?.Id,
            control is not null ? unchecked((ulong)control.NativeHandle) : 0ul,
            itemDto,
            cursorDto);
    }

    private void ClearSessionResourcesCore()
    {
        ISlotAttachment[] slotButtons;
        IDisposable[] hotkeys;
        IDisposable[] tooltipRules;
        IDisposable[] affinityRoutes;
        ServerOverlayTabState[] overlayTabs;
        IDisposable[] chatFilters;
        IDisposable[] virtualFiles;
        Action[] gridClickDetaches;
        IUiItemGrid[] ownedGrids;
        int[] ownedAudioChannels;
        uint[] ownedWorldObjects;
        IUiControl[] ownedControls;
        KeyValuePair<string, int>[] ownedNamedStats;
        KeyValuePair<(uint EntityId, int StatId), int>[] ownedNumericStats;
        bool detachScreen;
        bool detachHover;
        bool detachArea;
        bool detachFilter;
        bool clearCameraZoom;
        lock (_gate)
        {
            slotButtons = [.. _slotButtons.Values];
            _slotButtons.Clear();
            hotkeys = [.. _hotkeys.Values];
            _hotkeys.Clear();
            tooltipRules = [.. _tooltipRules.Values];
            _tooltipRules.Clear();
            affinityRoutes = [.. _affinityRoutes.Values];
            _affinityRoutes.Clear();
            overlayTabs = [.. _overlayTabs.Values];
            _overlayTabs.Clear();
            chatFilters = [.. _chatFilters.Values];
            _chatFilters.Clear();
            virtualFiles = [.. _virtualFiles.Values];
            _virtualFiles.Clear();
            gridClickDetaches = [.. _gridClickSubs.Values];
            _gridClickSubs.Clear();
            ownedGrids = [.. _ownedGrids.Values];
            _ownedGrids.Clear();
            ownedAudioChannels = [.. _ownedAudioChannels];
            _ownedAudioChannels.Clear();
            ownedWorldObjects = [.. _ownedWorldObjects];
            _ownedWorldObjects.Clear();
            ownedControls = [.. _ownedControls];
            _ownedControls.Clear();
            ownedNamedStats = [.. _ownedNamedStatPrev];
            _ownedNamedStatPrev.Clear();
            ownedNumericStats = [.. _ownedNumericStatPrev];
            _ownedNumericStatPrev.Clear();
            detachScreen = _screenSubRefCount > 0;
            _screenSubRefCount = 0;
            detachHover = _hoverSubRefCount > 0;
            _hoverSubRefCount = 0;
            detachArea = _areaSubRefCount > 0;
            _areaSubRefCount = 0;
            detachFilter = _filterSubRefCount > 0;
            _filterSubRefCount = 0;
            clearCameraZoom = _activeCameraZoomOverride.HasValue;
            _activeCameraZoomOverride = null;
        }

        if (detachScreen)
        {
            _screens.ScreenChanged -= OnScreenChanged;
            _screens.PreGameScreenChanged -= OnPreGameScreenChanged;
            _screens.ActiveStashTabChanged -= OnActiveStashTabChanged;
        }

        if (detachHover)
        {
            _hover.HoverChanged -= OnHoverChanged;
        }

        if (detachArea && _lifecycle is not null)
        {
            _lifecycle.AreaEntered -= OnAreaEntered;
            _lifecycle.AreaLeft -= OnAreaLeft;
        }

        if (detachFilter && _itemFilter is not null)
        {
            _itemFilter.FilterReloaded -= OnFilterReloaded;
        }

        if (clearCameraZoom && _camera is not null)
        {
            try
            {
                _camera.ClearZoomOverrideForOwner(ServerBridgeModOwner);
            }
            catch
            {
                // Best-effort camera zoom restore on disconnect/dispose.
            }
        }

        ClearGameState160ResourcesCore();

        foreach (Action detach in gridClickDetaches)
        {
            try { detach(); }
            catch { }
        }

        foreach (IUiItemGrid grid in ownedGrids)
        {
            try { grid.Dispose(); }
            catch { }
        }

        foreach (IUiControl ctrl in ownedControls)
        {
            try { ctrl.Destroy(); }
            catch { }
        }

        if (_stats is StatsService statsSvc)
        {
            try { statsSvc.ClearLocalStatsForOwner(ServerBridgeModOwner); }
            catch { }
        }
        else if (_stats is not null)
        {
            foreach (KeyValuePair<string, int> kv in ownedNamedStats)
            {
                try { _stats.SetLocalStat(kv.Key, kv.Value); }
                catch { }
            }

            foreach (KeyValuePair<(uint EntityId, int StatId), int> kv in ownedNumericStats)
            {
                try { _stats.SetLocalStat(kv.Key.EntityId, kv.Key.StatId, kv.Value); }
                catch { }
            }
        }

        foreach (IDisposable rule in tooltipRules)
        {
            try { rule.Dispose(); }
            catch { }
        }

        try { _tooltips?.HideTooltipForMod(ServerBridgeModOwner); }
        catch { }

        foreach (IDisposable route in affinityRoutes)
        {
            try { route.Dispose(); }
            catch { }
        }

        foreach (ServerOverlayTabState tab in overlayTabs)
        {
            try { tab.Registration?.Dispose(); }
            catch { }
        }

        foreach (IDisposable filter in chatFilters)
        {
            try { filter.Dispose(); }
            catch { }
        }

        foreach (IDisposable vf in virtualFiles)
        {
            try { vf.Dispose(); }
            catch { }
        }

        if (_audio is not null)
        {
            foreach (int ch in ownedAudioChannels)
            {
                try { _audio.StopChannel(ch); }
                catch { }
            }
        }

        if (_world is not null)
        {
            foreach (uint objId in ownedWorldObjects)
            {
                try { _world.RemoveClientObject(objId); }
                catch { }
            }
        }

        try { _stackExtension?.ClearForOwner(ServerBridgeModOwner); }
        catch { }

        try { _ui?.ClearCompactSocketsForOwner(ServerBridgeModOwner); }
        catch { }

        foreach (ISlotAttachment button in slotButtons)
        {
            try
            {
                button.Dispose();
            }
            catch
            {
                // Best-effort cleanup on disconnect/dispose.
            }
        }

        foreach (IDisposable hotkey in hotkeys)
        {
            try
            {
                hotkey.Dispose();
            }
            catch
            {
                // Best-effort cleanup on disconnect/dispose.
            }
        }

        _toasts.ClearForMod(ServerBridgeModOwner);
    }

    private void RunOnGameThreadGuarded(Action action)
    {
        if (_scheduler.IsOnGameThread)
        {
            action();
            return;
        }

        try
        {
            _scheduler.RunOnGameThread(action);
        }
        catch (InvalidOperationException)
        {
            // Fallback if the scheduler queue is already torn down during shutdown.
            action();
        }
    }

    private bool IsDisposed()
    {
        lock (_gate)
        {
            return _disposed;
        }
    }

    // -------------------------------------------------------------------------
    // Wire DTOs (JSON schema matching LocalExile.Client.ServerBridge Tier 1 0.3.0 / 0.4.0)
    // -------------------------------------------------------------------------

    private sealed record RegisterSlotButtonDto(
        ScreenSlot Slot,
        string Id,
        string Text,
        int Order = 0,
        float Width = 0f,
        float Height = 0f,
        float Spacing = 6f,
        string? Tooltip = null);

    private sealed record RemoveSlotButtonDto(ScreenSlot Slot, string Id);

    private sealed record SlotButtonClickDto(ScreenSlot Slot, string Id);

    private sealed record ShowToastDto(
        string Title,
        string Message,
        ToastSeverity Severity = ToastSeverity.Info,
        int DurationMs = 4000);

    private sealed record RegisterHotkeyDto(
        string Id,
        string DisplayName,
        string DefaultChord,
        bool AllowWhenTextInputFocused = false,
        bool SuppressGameInput = false);

    private sealed record UnregisterHotkeyDto(string Id);

    private sealed record HotkeyTriggeredDto(
        string Id,
        string ActiveChord,
        bool IsTextInputFocused = false,
        int MouseX = 0,
        int MouseY = 0);

    private sealed record QueryScreenStateDto(string RequestId);

    private sealed record ScreenStateSnapshotDto(
        PreGameScreen CurrentPreGameScreen,
        GamePanel ActivePanels,
        StashTabInfo? ActiveStashTab = null);

    private sealed record ScreenStateResponseDto(string RequestId, ScreenStateSnapshotDto State);

    private sealed record ScreenChangedDto(
        ScreenStateSnapshotDto State,
        GamePanel? ChangedPanel = null,
        bool? PanelIsOpen = null,
        bool StashTabChanged = false,
        bool PreGameChanged = false);

    private sealed record SetSubscriptionDto(bool Enabled);

    private sealed record QueryHoverStateDto(string RequestId, bool Refresh = true);

    private sealed record HoveredItemSnapshotDto(
        uint ItemId,
        uint InventoryId,
        int GridX,
        int GridY,
        int Width,
        int Height,
        string MetadataPath,
        string BaseName,
        uint StackSize,
        uint MaxStackSize,
        ItemRarity Rarity,
        bool IsIdentified,
        bool IsCorrupted,
        int ItemLevel = 0,
        uint ItemClassId = 0,
        ulong EntityHandle = 0,
        ulong ControlHandle = 0);

    private sealed record CursorItemSnapshotDto(
        CursorMode Mode,
        uint ItemId,
        uint SourceInventoryId,
        int SourceGridX,
        int SourceGridY,
        int Width,
        int Height,
        string MetadataPath,
        string BaseName,
        uint StackSize,
        uint MaxStackSize,
        ItemRarity Rarity,
        bool IsIdentified,
        bool IsCorrupted,
        bool ShiftKeep = false,
        ulong EntityHandle = 0);

    private sealed record HoverStateSnapshotDto(
        string? HoveredControlId = null,
        ulong HoveredControlHandle = 0,
        HoveredItemSnapshotDto? HoveredItem = null,
        CursorItemSnapshotDto? CursorItem = null);

    private sealed record HoverStateResponseDto(string RequestId, HoverStateSnapshotDto State);

    // Phase 2 (0.4.0) Wire DTOs

    private sealed record WorldEntityQueryDto(
        WorldEntityKind RequiredKind = WorldEntityKind.None,
        WorldEntityKind ExcludedKind = WorldEntityKind.None,
        string? MetadataPrefix = null,
        float? MaxDistance = null,
        WorldPosition3D? Origin = null,
        bool FilterVisibleOnly = false,
        int? MaxResults = null);

    private sealed record QueryWorldEntitiesDto(string RequestId, WorldEntityQueryDto? Query = null);

    private sealed record WorldEntitySnapshotDto(
        uint EntityId,
        ulong EntityHandle,
        WorldEntityKind Kind,
        string MetadataPath,
        int GridX,
        int GridY,
        WorldPosition3D Position,
        int Hp = 0,
        int MaxHp = 0,
        ItemRarity Rarity = ItemRarity.Normal,
        bool IsFilterVisible = false,
        HoveredItemSnapshotDto? WorldItem = null);

    private sealed record WorldEntitiesResponseDto(string RequestId, IReadOnlyList<WorldEntitySnapshotDto> Entities);

    private sealed record QueryLocalPlayerDto(string RequestId);

    private sealed record LocalPlayerResponseDto(string RequestId, WorldEntitySnapshotDto? Player);

    private sealed record QueryEntityStatsDto(string RequestId, uint EntityId = 0);

    private sealed record EntityStatsResponseDto(string RequestId, uint EntityId, IReadOnlyDictionary<int, int> Stats);

    private sealed record QueryStatDto(string RequestId, int StatId, uint EntityId = 0);

    private sealed record StatResponseDto(string RequestId, uint EntityId, int StatId, bool Found, int Value);

    private sealed record QueryAreaInfoDto(string RequestId);

    private sealed record AreaInfoResponseDto(string RequestId, AreaInfo? Area);

    private sealed record AreaChangedDto(
        int Kind,
        string AreaId,
        AreaInfo? Area = null,
        uint Seed = 0,
        IReadOnlyList<uint>? ActiveRulesetIds = null,
        AreaTransitionType TransitionType = AreaTransitionType.Exit);

    private sealed record QueryItemFilterStateDto(string RequestId);

    private sealed record ItemFilterStateResponseDto(string RequestId, ItemFilterState State);

    private sealed record ReloadItemFilterDto(string RequestId);

    private sealed record ReloadItemFilterResponseDto(string RequestId, bool Dispatched);

    private sealed record EvaluateWorldItemFilterDto(string RequestId, uint EntityId, bool LiveEvaluate = false);

    private sealed record EvaluateWorldItemFilterResponseDto(string RequestId, ItemFilterResult Result);

    private sealed record QueryCameraStateDto(string RequestId);

    private sealed record CameraStateResponseDto(string RequestId, CameraState State);

    private sealed record SetCameraZoomOverrideDto(float? ZoomOverride);

    // Phase 4 + 5 (1.2.0) Wire DTOs

    private sealed record ShowTooltipDto(TooltipContent Content, float ScreenX, float ScreenY);

    private sealed record HideTooltipDto();

    private sealed record ItemTooltipRuleDto(
        string Id,
        IReadOnlyList<TooltipSection> Sections,
        string? MetadataPrefix = null,
        string? BaseNameContains = null,
        uint? ItemClassId = null,
        ItemRarity? MinRarity = null,
        bool? RequireAltHeld = null,
        int Priority = 0);

    private sealed record RemoveRuleDto(string Id);

    private sealed record StashAffinityRouteRuleDto(
        string Id,
        ushort TargetTabIndex,
        string? MetadataPrefix = null,
        string? BaseNameContains = null,
        uint? ItemClassId = null,
        StashKind? StashKind = null,
        byte AffinityId = 0,
        bool ReplaceStockTargets = false,
        int Priority = 0);

    private sealed record SetPictureTextureDto(string WindowId, string ControlPath, string TexturePath, bool ResizeToImage = false);

    private sealed record SetComboBoxSelectedDto(string WindowId, string ControlPath, int SelectedIndex);

    private sealed record SelectTabDto(string WindowId, string ControlPath, int TabIndex);

    private sealed record CreateItemGridDto(string WindowId, string ParentControlPath, string GridId, UiItemGridOptions Options);

    private sealed record ServerGridItemDto(
        string ItemId,
        int Col,
        int Row,
        int Width = 1,
        int Height = 1,
        string? IconPath = null,
        int StackSize = 1,
        ItemRarity Rarity = ItemRarity.Normal,
        string? Title = null,
        IReadOnlyList<TooltipLine>? TooltipLines = null);

    private sealed record SetGridItemDto(string WindowId, string GridPath, ServerGridItemDto Item);

    private sealed record RemoveGridItemDto(string WindowId, string GridPath, string ItemId);

    private sealed record ClearGridDto(string WindowId, string GridPath);

    private sealed record SetGridClickSubscriptionDto(string WindowId, string GridPath, bool Enabled);

    private sealed record GridCellClickDto(
        string WindowId,
        string GridPath,
        int Col,
        int Row,
        string? ItemId = null,
        MouseButton Button = MouseButton.Left,
        KeyModifiers Modifiers = KeyModifiers.None);

    private sealed record PlayAudioExDto(string RequestId, string PathOrEvent, float Volume = 1.0f, bool Loop = false);

    private sealed record PlaySoundAtPositionDto(
        string RequestId,
        string PathOrEvent,
        float X,
        float Y,
        float Z,
        float Volume = 1.0f,
        float MaxDistance = 1200f,
        bool Loop = false);

    private sealed record PlayAudioExResponseDto(string RequestId, int ChannelHandle);

    private sealed record StopAudioDto(int ChannelHandle);

    private sealed record SetAudioPositionDto(int ChannelHandle, float X, float Y, float Z, float MaxDistance = 1200f);

    private sealed record SpawnClientObjectDto(
        string RequestId,
        string MetadataPath,
        float X,
        float Y,
        float Z = 0f,
        float RotationRadians = 0f,
        float Scale = 1.0f);

    private sealed record SpawnClientObjectResponseDto(string RequestId, uint ObjectId);

    private sealed record RemoveClientObjectDto(uint ObjectId);

    private sealed record SetExtendedU32StacksDto(bool Enabled, bool? FormatMillions = null);

    private sealed record SetEntityStackOverrideDto(uint EntityId, uint StackSize);

    private sealed record SetCompactSocketsDto(bool Enabled);

    // Phase 6 (1.3.0) Wire DTOs

    private sealed record QueryPlayerAllocationKeyDto(string RequestId, uint EntityId = 0);

    private sealed record PlayerAllocationKeyResponseDto(string RequestId, uint AllocationKey);

    private sealed record QueryWorldItemAllocationDto(string RequestId, uint EntityId);

    private sealed record WorldItemAllocationResponseDto(string RequestId, WorldItemAllocationInfo? Allocation);

    private sealed record QueryEntityLifePoolsDto(string RequestId, uint EntityId = 0);

    private sealed record EntityLifePoolsResponseDto(string RequestId, EntityLifePoolsSnapshot? Pools);

    private sealed record QueryPlayerQuestFlagDto(string RequestId, uint FlagId, bool IsLeagueFlag = false, uint EntityId = 0);

    private sealed record PlayerQuestFlagResponseDto(string RequestId, bool HasFlag);

    private sealed record QueryPlayerQuestFlagsDto(string RequestId, bool IsLeagueFlag = false, uint EntityId = 0);

    private sealed record PlayerQuestFlagsResponseDto(string RequestId, IReadOnlyList<uint> FlagIds);

    // LECE 1.6.0 Wire DTOs — Overlay

    private sealed record ServerOverlayPointDto(float X, float Y);

    private sealed record ServerOverlayTableDataDto(
        string Id,
        IReadOnlyList<string> Columns,
        IReadOnlyList<string[]>? Rows = null,
        OverlayTableFlags Flags = OverlayTableFlags.DataTable);

    private sealed record ServerOverlayPlotSeriesDto(
        int Kind,
        string Label,
        uint ColorAbgr = 0,
        float[]? Values = null,
        float[]? Xs = null,
        float[]? Ys = null,
        bool Shaded = false,
        float XStart = 0f,
        float XStep = 1f,
        double YValue = 0.0);

    private sealed record ServerOverlayPlotDataDto(
        string Title,
        IReadOnlyList<ServerOverlayPlotSeriesDto>? Series = null,
        float Width = -1f,
        float Height = 160f,
        string? XLabel = null,
        string? YLabel = null,
        bool AutoFit = true,
        double YMin = 0.0,
        double YMax = 0.0);

    private sealed record ServerOverlayDrawPrimitiveDto(
        int Kind,
        float X0 = 0f,
        float Y0 = 0f,
        float X1 = 0f,
        float Y1 = 0f,
        float X2 = 0f,
        float Y2 = 0f,
        float Radius = 0f,
        uint ColorAbgr = 0,
        bool Filled = false,
        float Thickness = 1f,
        string? Text = null,
        IReadOnlyList<ServerOverlayPointDto>? Points = null);

    private sealed record ServerOverlayCanvasDataDto(
        string Id,
        float Width = 320f,
        float Height = 200f,
        uint BackgroundAbgr = 0,
        IReadOnlyList<ServerOverlayDrawPrimitiveDto>? Primitives = null);

    private sealed record ServerOverlayElementDto(
        int Kind,
        string? Id = null,
        string? Label = null,
        string? Text = null,
        uint? ColorAbgr = null,
        uint? BackgroundAbgr = null,
        float Width = 0f,
        float Height = 0f,
        bool BoolValue = false,
        int IntValue = 0,
        float FloatValue = 0f,
        float MinFloat = 0f,
        float MaxFloat = 1f,
        int MinInt = 0,
        int MaxInt = 100,
        IReadOnlyList<string>? Items = null,
        ServerOverlayTableDataDto? Table = null,
        ServerOverlayPlotDataDto? Plot = null,
        ServerOverlayCanvasDataDto? Canvas = null,
        IReadOnlyList<ServerOverlayElementDto>? Children = null);

    private sealed record RegisterOverlayTabDto(
        string Id,
        string Label,
        string Group = "SERVER",
        int Order = 100,
        string? Summary = null,
        IReadOnlyList<ServerOverlayElementDto>? Elements = null);

    private sealed record UpdateOverlayTabContentDto(string TabId, IReadOnlyList<ServerOverlayElementDto>? Elements = null);

    private sealed record UnregisterOverlayTabDto(string TabId);

    private sealed record OverlayWidgetEventDto(
        string TabId,
        string ElementId,
        string EventKind,
        bool? BoolValue = null,
        int? IntValue = null,
        float? FloatValue = null,
        string? StringValue = null);

    private sealed record SetOverlayVisibleDto(bool Visible);

    private sealed record QueryOverlayStateDto(string RequestId);

    private sealed record OverlayStateResponseDto(string RequestId, OverlayState State);

    private sealed record CaptureScreenshotDto(string RequestId, bool IncludeOverlay = true, int TimeoutMs = 3000);

    private sealed record CaptureScreenshotResponseDto(string RequestId, bool Succeeded, byte[]? PngBytes = null, string? Error = null);

    private sealed record QueryRecentLogsDto(string RequestId, int MaxCount = 500);

    private sealed record RecentLogsResponseDto(string RequestId, IReadOnlyList<OverlayLogEntry> Entries);

    private sealed record InvokeControlActionDto(string RequestId, string ActionName, string? RequestJson = null);

    private sealed record InvokeControlActionResponseDto(string RequestId, bool Found, string ResponseJson, string? Error = null);

    // LECE 1.6.0 Wire DTOs — Phase 5 Gaps

    private sealed record GetClipboardTextDto(string RequestId);

    private sealed record ClipboardTextResponseDto(string RequestId, string? Text);

    private sealed record SetClipboardTextDto(string Text);

    private sealed record SendChatLineDto(string Text);

    private sealed record RegisterChatFilterDto(
        string Id,
        string? SenderContains = null,
        string? TextContains = null,
        string? RegexPattern = null,
        bool Suppress = false,
        bool ForwardToServer = true,
        bool IgnoreCase = true);

    private sealed record RemoveChatFilterDto(string Id);

    private sealed record ChatMessageMatchedDto(string FilterId, string Sender, string Text, bool Suppressed);

    private sealed record RegisterVirtualTextFileDto(string VirtualPath, string Text, int Priority = 100);

    private sealed record RemoveVirtualFileDto(string VirtualPath);

    private sealed record ReadStockGameFileDto(string RequestId, string VirtualPath, bool AsText = false);

    private sealed record ReadStockGameFileResponseDto(string RequestId, bool Found, string VirtualPath, string? Text = null, byte[]? RawBytes = null);

    private sealed record InvalidateAssetDto(string VirtualPath);

    private sealed record GealValueDto(
        GealValueKind Kind,
        long IntValue = 0,
        float FloatValue = 0f,
        bool BoolValue = false,
        string? StringValue = null,
        uint ObjectIdValue = 0);

    private sealed record InvokeGealFunctionDto(
        string RequestId,
        uint ObjectId,
        string FunctionName,
        IReadOnlyList<GealValueDto>? Arguments = null,
        bool IsEvent = false);

    private sealed record InvokeGealFunctionResponseDto(string RequestId, bool Succeeded, GealValueDto ReturnValue, string? Error = null);

    private sealed record QueryGealBuiltinsDto(string RequestId);

    private sealed record GealBuiltinsResponseDto(string RequestId, IReadOnlyList<string> Builtins);

    private sealed record CreateControlDto(
        string WindowId,
        string? ParentControlPath,
        UiControlKind Kind,
        string ControlId,
        string? InitialText = null,
        string? TexturePath = null);

    private sealed record SetControlPositionDto(string WindowId, string? ControlPath, float X, float Y);

    private sealed record SetControlSizeDto(string WindowId, string? ControlPath, float Width, float Height);

    private sealed record SetControlEnabledDto(string WindowId, string? ControlPath, bool Enabled);

    private sealed record DestroyControlDto(string WindowId, string ControlPath);

    private sealed record AddComboBoxItemDto(string WindowId, string ControlPath, string Text, bool Enabled = true, uint Tag = 0);

    private sealed record AddTabDto(string WindowId, string ControlPath, string Title, string? IconPath = null, bool Hidden = false);

    private sealed record ClearTabsDto(string WindowId, string ControlPath);

    private sealed record SetLocalStatDto(uint EntityId, int? StatId = null, string? StatKey = null, int Value = 0);

    private sealed record SetAudioChannelVolumeDto(int ChannelHandle, float Volume);

    private sealed record QueryAudioChannelPlayingDto(string RequestId, int ChannelHandle);

    private sealed record AudioChannelPlayingResponseDto(string RequestId, bool IsPlaying);

    private sealed record ShowToastWithIdDto(
        string RequestId,
        string Title,
        string Message,
        ToastSeverity Severity = ToastSeverity.Info,
        int DurationMs = 4000);

    private sealed record ShowToastWithIdResponseDto(string RequestId, ulong ToastId);

    private sealed record DismissToastDto(ulong ToastId);

    private sealed record ClearToastsDto();
}
