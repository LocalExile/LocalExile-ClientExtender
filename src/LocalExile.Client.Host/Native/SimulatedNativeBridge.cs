using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// Full in-memory deterministic 3.29 client simulation implementing <see cref="INativeBridge"/>.
/// Supports address verification, simulated memory allocation, inline/vtable hook tracking,
/// frame ticking, file overlay resolution, GEAL script/event invocation, audio/stats/world state,
/// and bidirectional packet/chat loopback for automated tests without a Windows client process.
/// </summary>
public sealed partial class SimulatedNativeBridge : INativeBridge
{
    private const int MaxQueueCapacity = 4096;

    private sealed record SimulatedChainHookEntry(
        ulong Handle,
        string TargetKey,
        HookPhase Phase,
        int Priority,
        Action<HookContext> Callback);

    private sealed record SimulatedGroupHandlerEntry(
        ushort MinOpcode,
        ushort MaxOpcode,
        Action<ushort, ReadOnlyMemory<byte>>? ByteHandler,
        Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool>? StreamHandler);

    private sealed class SimulatedPacketStream(ReadOnlyMemory<byte> payload) : INativePacketStream
    {
        private int _cursor;

        public bool TryRead(Span<byte> destination)
        {
            if (_cursor + destination.Length > payload.Length)
            {
                return false;
            }

            payload.Span.Slice(_cursor, destination.Length).CopyTo(destination);
            _cursor += destination.Length;
            return true;
        }

        public byte[] ReadBytes(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            byte[] buf = new byte[count];
            if (!TryRead(buf))
            {
                throw new EndOfStreamException($"Failed to read {count} byte(s) from simulated packet stream.");
            }

            return buf;
        }

        public T Read<T>() where T : unmanaged
        {
            Span<byte> buf = stackalloc byte[Unsafe.SizeOf<T>()];
            if (!TryRead(buf))
            {
                throw new EndOfStreamException($"Failed to read {typeof(T).Name} from simulated packet stream.");
            }

            return MemoryMarshal.Read<T>(buf);
        }
    }

    private readonly struct GameThreadScope(bool prev) : IDisposable
    {
        public void Dispose() => s_inNativeGameFrame = prev;
    }

    [ThreadStatic]
    private static bool s_inNativeGameFrame;

    private readonly Dictionary<string, AddressEntry> _symbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<ReadOnlySpan<nint>, nint>> _nativeCallStubs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, Func<ReadOnlySpan<NativeCallArgument>, bool, NativeCallResult>> _nativeExCallStubs = [];
    private readonly Dictionary<ulong, (string Symbol, nint Detour)> _activeHooks = [];
    // Address hooks inside the simulated image patch it like the shim does; the saved bytes back ReadOriginalCode.
    private readonly Dictionary<nint, byte[]> _imagePatches = [];
    private readonly Dictionary<ulong, nint> _imagePatchByHandle = [];
    private readonly List<SimulatedChainHookEntry> _chainHooks = [];
    private readonly List<Action<float>> _frameCallbacks = [];
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new();
    private int _queuedCount;
    private readonly List<Func<string, byte[]?>> _overlayResolvers = [];
    private readonly Dictionary<string, byte[]> _stockFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _invalidatedPaths = [];
    private HashSet<string> _knownOverlayPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<byte, List<Action<ReadOnlyMemory<byte>>>> _rulesetReceivers = [];
    private readonly List<Func<string, string, bool>> _chatInterceptors = [];
    private readonly Dictionary<ushort, List<Action<ReadOnlyMemory<byte>>>> _rawOpcodeReceivers = [];
    private readonly List<SimulatedGroupHandlerEntry> _rawOpcodeGroups = [];
    private readonly Dictionary<int, (string PathOrEvent, bool IsFmod, float Volume, bool Loop, bool Active)> _audioChannels = [];
    private readonly Dictionary<string, int> _stats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, WorldObjectInfo> _worldObjects = [];
    private readonly Dictionary<uint, (float RotationRadians, float Scale)> _clientObjectTransforms = [];
    private readonly List<(uint ObjectId, string EffectPath)> _playedEffects = [];
    private readonly Dictionary<uint, uint> _simulatedEntityStackOverrides = [];
    private bool _simulatedExtendedU32StacksEnabled;
    private bool _simulatedFormatMillionsEnabled;
    private bool _simulatedCompactSocketsEnabled;
    private readonly Dictionary<(uint ObjectId, string EntryName, bool IsEvent), Func<GealArguments, GealValue>> _gealObjectHandlers = [];
    private readonly List<nint> _allocatedBuffers = [];
    private readonly List<(nint Base, int Size)> _allocatedBufferRanges = [];
    private readonly Dictionary<string, nint> _nativeUiWindowsByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<(nint Parent, string Key), nint> _nativeUiChildren = [];
    private readonly Dictionary<nint, SimulatedNativeUiControl> _nativeUiControls = [];
    private readonly List<nint> _destroyedNativeUiHandles = [];
    private readonly Dictionary<GamePanel, nint> _simulatedPanelHandles = [];
    private readonly Dictionary<ScreenSlot, nint> _simulatedSlotParentHandles = [];
    private readonly List<Action<nint, IReadOnlyList<LeagueCardInfo>>> _leagueFillCallbacks = [];
    private readonly List<Func<KeyEventArgs, bool>> _keyCallbacks = [];
    private readonly List<Func<CharEventArgs, bool>> _charCallbacks = [];
    private readonly List<Func<MouseEventArgs, bool>> _mouseCallbacks = [];
    private readonly List<Func<string, string, string, string?>> _charCreatingCallbacks = [];
    private readonly List<Action<string, string, ushort>> _charCreatedCallbacks = [];
    private readonly Dictionary<uint, WorldEntitySnapshot> _simulatedEntities = [];
    private readonly Dictionary<uint, Dictionary<int, int>> _simulatedEntityStats = [];
    private readonly Dictionary<uint, uint> _simulatedPlayerAllocationKeys = [];
    private readonly Dictionary<uint, WorldItemAllocationInfo> _simulatedWorldItemAllocations = [];
    private readonly Dictionary<uint, EntityLifePoolsSnapshot> _simulatedEntityLifePools = [];
    private readonly Dictionary<uint, SortedSet<uint>> _simulatedPlayerQuestFlags = [];
    private readonly Dictionary<uint, SortedSet<uint>> _simulatedPlayerLeagueQuestFlags = [];
    private readonly List<(Action<AreaInfo> OnEntered, Action<string> OnLeft)> _areaLifecycleCallbacks = [];
    private readonly Dictionary<uint, ItemFilterResult> _simulatedWorldItemFilterResults = [];
    private readonly Dictionary<uint, ItemFilterResult> _simulatedEvaluatedFilterResults = [];
    private readonly List<Action<bool, string, ItemFilterState?>> _filterReloadCallbacks = [];
    private readonly List<float> _simulatedZoomOverrideHistory = [];
    private readonly List<Func<ItemTooltipContext, IReadOnlyList<TooltipSection>>> _tooltipAugmentCallbacks = [];
    private readonly List<Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>>> _affinityRouteCallbacks = [];
    private readonly List<Func<StashAffinityItemContext, uint>> _affinityBitsetCallbacks = [];
    private readonly Dictionary<string, (bool HasReturnValue, Func<uint, GealArguments, GealValue> Handler)> _nativeGealBuiltins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<byte, (Action<AreaEventArgs> OnEntered, Action<ReadOnlyMemory<byte>> OnUpdate, Action<float> OnFrame, Action OnLeft)> _nativeRulesets = [];
    private sealed record CustomUiKind(
        Action<nint> OnCreated, Action<nint, string, string> OnProperty, Action<nint> OnDestroyed)
    {
        // Instance records must not keep retired callbacks alive.
        public object Identity { get; } = new();
    }
    private readonly Dictionary<string, CustomUiKind> _nativeCustomUiKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (string Name, object Identity)> _nativeCustomUiInstanceKinds = [];
    private readonly nint _simulatedUiRootHandle = 0x0F00;
    private readonly Lock _gate = new();

    private PreGameScreen _simulatedPreGameScreen = PreGameScreen.Unknown;
    private nint _simulatedInGameUiHandle;
    private GamePanel _simulatedActivePanels = GamePanel.None;
    private StashTabInfo? _simulatedActiveStashTab;
    private bool _simulatedMinimapVisible;
    private bool _simulatedRightSidePanelOpen;
    private bool _simulatedTextInputFocused;
    private nint _simulatedHoveredControlHandle;
    private HoveredItemInfo? _simulatedHoveredItem;
    private int _hoveredTooltipInvalidationCount;
    private IReadOnlyList<TooltipSection>? _lastInvalidatedTooltipSections;
    private CursorItemInfo? _simulatedCursorItem;
    private uint _simulatedLocalPlayerId;
    private AreaInfo? _simulatedArea;
    private ItemFilterState _simulatedItemFilterState = ItemFilterState.Empty;
    private int _simulatedFilterReloadCount;
    private CameraState _simulatedCameraState = CameraState.Invalid;
    private float _simulatedZoomOverride = -1.0f;
    private string? _clipboardText;
    private int _gameThreadId;
    private ulong _nextHookHandle = 1;
    private readonly Dictionary<int, long> _audioChannelTokens = [];
    private long _nextAudioChannelToken = 1;
    private int _nextAudioChannel = 1;
    private uint _nextClientObjectId = 0x8000_0001u;
    private long _nextNativeUiHandle = 0x1000;
    private bool _disposed;

    /// <summary>Snapshot of simulated native 3.29 UI control state (when <see cref="EnableSimulatedNativeUi"/> is <c>true</c>).</summary>
    public sealed class SimulatedNativeUiControl
    {
        public required nint Handle { get; init; }
        public nint ParentHandle { get; set; }
        public required string Key { get; init; }
        public ulong VtableAddress { get; set; }
        public uint Tag { get; set; }
        public bool IsStockControl { get; set; }
        public bool AutoWidth { get; set; }
        public bool AutoHeight { get; set; }
        public int SetAutoSizeCallCount { get; set; }
        public byte XAnchor { get; set; }
        public float XAnchorOffset { get; set; }
        public byte YAnchor { get; set; }
        public float YAnchorOffset { get; set; }
        public int LayoutUpdateCount { get; set; }
        public bool Visible { get; set; } = true;
        public bool Enabled { get; set; } = true;
        public UiRect Rect { get; set; }
        public string Text { get; set; } = string.Empty;
        public bool IsChecked { get; set; }
        public bool? LastSetTextIsButton { get; set; }
        public int SetTextCallCount { get; set; }
        public int SetVisibleCallCount { get; set; }
        public int NativeSubscribeCount { get; set; }
        public Action? ActiveClickHandler { get; set; }
        public Action? ActiveTextChangedHandler { get; set; }
        public Action? ActiveSubmittedHandler { get; set; }
        public Action? ActiveCheckedChangedHandler { get; set; }
        public UiControlKind? ControlKind { get; set; }
        public string? ControlTypeName { get; set; }
        public string? TexturePath { get; set; }
        public float ScrollOffset { get; set; }
        public float MaxScrollOffset { get; set; }
        public List<(string Title, nint PageHandle, bool Hidden)> Tabs { get; } = [];
        public Dictionary<int, uint> TabBackgroundColors { get; } = [];
        public Dictionary<int, uint> TabForegroundColors { get; } = [];
        public int ActiveTabIndex { get; set; } = -1;
        public Action<int>? ActiveTabChangedHandler { get; set; }
        public List<(string Text, bool Enabled, uint Tag)> ComboItems { get; } = [];
        public int SelectedIndex { get; set; } = -1;
        public Action<int>? ActiveComboSelectionChangedHandler { get; set; }
        public bool ComboDropDownOpen { get; set; }
        public int ComboDropHeight { get; set; } = 100;
        public List<(nint ChildHandle, ulong UserData)> ListBoxItems { get; } = [];
        public Action<int>? ActiveListBoxSelectionChangedHandler { get; set; }
        public uint? LabelColorRgba { get; set; }
        public string? FontId { get; set; }
        public uint FontSize { get; set; }
        public int SetFontCallCount { get; set; }
        public uint? BackgroundColorRgba { get; set; }
        public uint? BorderColorRgba { get; set; }
        public uint? ForegroundColorRgba { get; set; }
        public uint? OutlineColorRgba { get; set; }
        public uint? GlowColorRgba { get; set; }
        public string? BackgroundTexture { get; set; }
        public List<string>? BorderSprites { get; set; }
        public string? EmptyText { get; set; }
        public int SetEmptyTextCallCount { get; set; }
        public LocalExile.Client.Sdk.Engine.UiTextAlign? TextAlign { get; set; }
        public int SetTextAlignCallCount { get; set; }
        public string? NormalImage { get; set; }
        public string? HoverImage { get; set; }
        public string? PressedImage { get; set; }
        public int SetButtonImageCallCount { get; set; }
        public bool Destroyed { get; set; }
    }

    /// <summary>
    /// Enables deterministic simulation of the native 3.29 UI window/child/visibility/text/click bridge
    /// (window caching by normalized path, per-button click slot replacement, ancestor visibility checks).
    /// </summary>
    public bool EnableSimulatedNativeUi { get; set; }

    /// <summary>The top-level ids passed with the last native window mount (null: unknown).</summary>
    public string? LastNativeUiRootIds { get; private set; }

    /// <inheritdoc/>
    public ClientBuildId DetectedBuild { get; }

    /// <inheritdoc/>
    public string BuildVersion { get; }

    /// <inheritdoc/>
    public string? ExecutableSha256 { get; }

    /// <inheritdoc/>
    public nint ImageBase { get; }

    /// <inheritdoc/>
    public bool IsOnGameThread =>
        s_inNativeGameFrame ||
        (Volatile.Read(ref _gameThreadId) is int tid && tid != 0 && Environment.CurrentManagedThreadId == tid);

    private GameThreadScope EnterSimulatedGameThreadScope(bool captureGameThreadId)
    {
        if (captureGameThreadId && Volatile.Read(ref _gameThreadId) == 0)
        {
            Interlocked.CompareExchange(ref _gameThreadId, Environment.CurrentManagedThreadId, 0);
        }

        bool prev = s_inNativeGameFrame;
        s_inNativeGameFrame = true;
        return new GameThreadScope(prev);
    }

    /// <summary>Callback invoked whenever the client sends a C→S <c>0x2ca</c> ruleset packet.</summary>
    public Action<byte, ReadOnlyMemory<byte>>? OnOutgoingRulesetPacket { get; set; }

    /// <summary>Callback invoked whenever the client sends a C→S <c>0x15</c> chat command line.</summary>
    public Action<string>? OnOutgoingChatLine { get; set; }

    /// <summary>Callback invoked whenever the client sends a raw packet.</summary>
    public Action<ushort, ReadOnlyMemory<byte>>? OnOutgoingRawPacket { get; set; }

    /// <summary>Callback invoked with the pointer at each non-null <see cref="GameFree"/>, before the block is released (including pointers the simulator then rejects).</summary>
    public Action<nint>? OnGameFree { get; set; }

    /// <summary>Recorded virtual paths passed to <see cref="InvalidateCachedAsset"/>.</summary>
    public IReadOnlyList<string> InvalidatedPaths
    {
        get { lock (_gate) { return [.. _invalidatedPaths]; } }
    }

    /// <summary>Recorded effects played via <see cref="PlayEffect"/>.</summary>
    public IReadOnlyList<(uint ObjectId, string EffectPath)> PlayedEffects
    {
        get { lock (_gate) { return [.. _playedEffects]; } }
    }

    /// <summary>Gets whether extended 32-bit stack deserialization is currently enabled on the simulated bridge.</summary>
    public bool SimulatedExtendedU32StacksEnabled
    {
        get { lock (_gate) { return _simulatedExtendedU32StacksEnabled; } }
    }

    /// <summary>Gets whether millions stack formatting is currently enabled on the simulated bridge.</summary>
    public bool SimulatedFormatMillionsEnabled
    {
        get { lock (_gate) { return _simulatedFormatMillionsEnabled; } }
    }

    /// <summary>Gets whether 6-socket compact icon layout is currently enabled on the simulated bridge.</summary>
    public bool SimulatedCompactSocketsEnabled
    {
        get { lock (_gate) { return _simulatedCompactSocketsEnabled; } }
    }

    /// <summary>Snapshot of sideband per-entity stack size overrides applied via <see cref="SetEntityStackOverride"/>.</summary>
    public IReadOnlyDictionary<uint, uint> SimulatedEntityStackOverrides
    {
        get { lock (_gate) { return new Dictionary<uint, uint>(_simulatedEntityStackOverrides); } }
    }

    /// <summary>Snapshot of yaw rotation and scale transforms for spawned client objects.</summary>
    public IReadOnlyDictionary<uint, (float RotationRadians, float Scale)> SimulatedClientObjectTransforms
    {
        get { lock (_gate) { return new Dictionary<uint, (float RotationRadians, float Scale)>(_clientObjectTransforms); } }
    }

    /// <summary>Recorded outgoing chat lines sent by the client.</summary>
    public List<string> SentChatLines { get; } = [];

    /// <summary>Strictly local client-side chat messages appended via <see cref="AddLocalChatMessage"/> (never sent over C→S 0x15).</summary>
    public List<(string Text, string? Sender, uint ArgbColor)> LocalChatMessages { get; } = [];

    /// <summary>Enables simulated instance-connection token tracking in <see cref="ClientHostRuntime"/>.</summary>
    public bool SimulateConnectionLifecycle { get; set; }

    /// <summary>Active simulated instance connection token (<c>0</c> = disconnected).</summary>
    public ulong ActiveConnectionToken { get; set; }

    /// <inheritdoc/>
    public bool SupportsConnectionToken => SimulateConnectionLifecycle || ActiveConnectionToken != 0;

    /// <inheritdoc/>
    public ulong GetActiveConnectionToken() => ActiveConnectionToken;

    /// <summary>Latest normalized overlay paths pushed by <see cref="Services.FileOverlayService"/>.</summary>
    public IReadOnlyCollection<string> KnownOverlayPaths
    {
        get { lock (_gate) { return [.. _knownOverlayPaths]; } }
    }

    /// <summary>Number of times <see cref="SetFileOverlayKnownPaths"/> was called in simulation.</summary>
    public int KnownOverlayPathsPublishCount
    {
        get { lock (_gate) { return _knownOverlayPathsPublishCount; } }
    }

    private int _knownOverlayPathsPublishCount;

    /// <inheritdoc/>
    public void SetFileOverlayKnownPaths(IReadOnlyCollection<string> normalizedPaths)
    {
        ArgumentNullException.ThrowIfNull(normalizedPaths);
        lock (_gate)
        {
            _knownOverlayPaths = new HashSet<string>(normalizedPaths, StringComparer.Ordinal);
            _knownOverlayPathsPublishCount++;
        }
    }

    /// <summary>Creates a simulated 3.29 client bridge with verified default 3.29.3d symbols.</summary>
    public SimulatedNativeBridge(
        ClientBuildId build = ClientBuildId.Build3293d,
        string? buildVersion = null,
        string? executableSha256 = null,
        nint? imageBase = null,
        IEnumerable<AddressEntry>? symbols = null)
    {
        DetectedBuild = build;
        BuildVersion = buildVersion ?? build switch
        {
            ClientBuildId.Build3293d => "3.29.3d",
            ClientBuildId.Build3293c => "3.29.3c",
            _ => "unknown",
        };
        ExecutableSha256 = executableSha256 ?? (build == ClientBuildId.Build3293d
            ? "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d"
            : build == ClientBuildId.Build3293c
                ? "cc8aa38345be2a837575215d2ce142ebecf7b007345843265b335ebb8ac5964c"
                : null);
        ImageBase = imageBase ?? unchecked((nint)NativeShimConstants.NominalImageBase);
        Volatile.Write(ref _gameThreadId, Environment.CurrentManagedThreadId);
        _nativeUiControls[_simulatedUiRootHandle] = new SimulatedNativeUiControl
        {
            Handle = _simulatedUiRootHandle,
            ParentHandle = nint.Zero,
            Key = "__root__",
            Visible = true,
        };

        foreach (AddressEntry entry in symbols ?? CreateDefaultSymbols(build))
        {
            _symbols[entry.Name] = entry;
        }
    }

    /// <summary>Returns all registered symbol names in the simulated address table.</summary>
    public IReadOnlyCollection<string> GetRegisteredSymbolNames()
    {
        lock (_gate)
        {
            return [.. _symbols.Keys];
        }
    }

    /// <summary>Binds the current managed thread as the simulated game thread.</summary>
    public void BindCurrentThreadAsGameThread() => Volatile.Write(ref _gameThreadId, Environment.CurrentManagedThreadId);

    /// <summary>Clears the captured simulated game thread ID (for testing off-thread bootstrap behavior).</summary>
    public void ClearGameThreadBinding() => Volatile.Write(ref _gameThreadId, 0);

    /// <summary>Adds or replaces a symbol entry in the simulated address table.</summary>
    public void RegisterSymbol(AddressEntry entry)
    {
        lock (_gate)
        {
            _symbols[entry.Name] = entry;
        }
    }

    /// <summary>Registers a stub handler invoked when <see cref="InvokeNative"/> is called for <paramref name="symbolName"/>.</summary>
    public void RegisterNativeStub(string symbolName, Func<ReadOnlySpan<nint>, nint> stub)
    {
        lock (_gate)
        {
            _nativeCallStubs[symbolName] = stub;
        }
    }

    /// <summary>Registers a stub handler invoked when <see cref="InvokeNativeEx"/> is called for <paramref name="targetAddress"/>.</summary>
    public void RegisterNativeExStub(nint targetAddress, Func<ReadOnlySpan<NativeCallArgument>, bool, NativeCallResult> stub)
    {
        lock (_gate)
        {
            _nativeExCallStubs[targetAddress] = stub;
        }
    }

    /// <summary>Allocates a real unmanaged memory buffer tracked and freed on disposal (for safe <c>IRawMemory</c> tests).</summary>
    public unsafe nint AllocateSimulatedMemory(int byteCount)
    {
        int actualSize = Math.Max(1, byteCount);
        void* ptr = NativeMemory.AllocZeroed((nuint)actualSize);
        nint addr = (nint)ptr;
        lock (_gate)
        {
            _allocatedBuffers.Add(addr);
            _allocatedBufferRanges.Add((addr, actualSize));
        }

        return addr;
    }

    /// <summary>Adds a simulated stock archive file served when no overlay matches.</summary>
    public void AddStockFile(string virtualPath, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            _stockFiles[ClientTextEncoding.NormalizeVirtualPath(virtualPath)] = bytes.ToArray();
        }
    }

    /// <summary>Adds a simulated stock text file (encoded per PoE 3.29 client rules: UTF-16LE BOM/no-BOM CRLF or UTF-8).</summary>
    public void AddStockTextFile(string virtualPath, string text) =>
        AddStockFile(virtualPath, ClientTextEncoding.EncodeTextForPath(virtualPath, text));

    /// <summary>Adds a simulated server-replicated world object.</summary>
    public void AddServerWorldObject(WorldObjectInfo obj)
    {
        lock (_gate)
        {
            _worldObjects[obj.ObjectId] = obj;
        }
    }

    /// <summary>Registers a simulated GEAL <c>Functions</c> entry or <c>on_xxx</c> event handler on an object.</summary>
    public void RegisterObjectGealHandler(uint objectId, string entryName, bool isEvent, Func<GealArguments, GealValue> handler)
    {
        lock (_gate)
        {
            _gealObjectHandlers[(objectId, entryName.ToLowerInvariant(), isEvent)] = handler;
        }
    }

    /// <summary>Resolves a virtual path through registered overlays first, then simulated stock files.</summary>
    public byte[]? ResolveFileThroughOverlays(string virtualPath)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        Func<string, byte[]?>[] resolvers;
        lock (_gate)
        {
            resolvers = [.. _overlayResolvers];
        }

        foreach (Func<string, byte[]?> resolver in resolvers)
        {
            byte[]? result = resolver(normalized);
            if (result is not null)
            {
                return result;
            }
        }

        return ReadStockGameFile(normalized);
    }

    /// <summary>Advances the simulated client by one frame, draining queued work and invoking frame callbacks.</summary>
    public void SimulateFrame(float deltaSeconds = 1f / 60f)
    {
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        DrainGameThreadQueue(deltaSeconds);

        Action<float>[] callbacks;
        lock (_gate)
        {
            callbacks = [.. _frameCallbacks];
        }

        foreach (Action<float> cb in callbacks)
        {
            cb(deltaSeconds);
        }
    }

    /// <summary>Delivers a simulated S→C <c>0x2c9</c> ruleset payload into registered receivers and native rulesets.</summary>
    public bool SimulateIncomingRulesetPacket(byte rulesetId, ReadOnlyMemory<byte> payload)
    {
        Action<ReadOnlyMemory<byte>>[] receivers;
        Action<ReadOnlyMemory<byte>>? nativeRulesetUpdate = null;
        lock (_gate)
        {
            receivers = _rulesetReceivers.TryGetValue(rulesetId, out List<Action<ReadOnlyMemory<byte>>>? list) && list.Count > 0
                ? [.. list]
                : [];
            if (_nativeRulesets.TryGetValue(rulesetId, out var nativeEntry))
            {
                nativeRulesetUpdate = nativeEntry.OnUpdate;
            }
        }

        if (receivers.Length == 0 && nativeRulesetUpdate is null)
        {
            return false;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<ReadOnlyMemory<byte>> rx in receivers)
        {
            rx(payload);
        }

        nativeRulesetUpdate?.Invoke(payload);
        return true;
    }

    /// <summary>Delivers a simulated S→C <c>0x17</c> chat line to registered interceptors. Returns <c>true</c> if suppressed.</summary>
    public bool SimulateIncomingChat(string sender, string text)
    {
        Func<string, string, bool>[] interceptors;
        lock (_gate)
        {
            interceptors = [.. _chatInterceptors];
        }

        bool suppress = false;
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<string, string, bool> interceptor in interceptors)
        {
            try
            {
                if (interceptor(sender, text))
                {
                    suppress = true;
                }
            }
            catch (Exception ex)
            {
                // Exception wall: fail-open (do not suppress stock chat or abort subsequent interceptors).
                System.Diagnostics.Trace.TraceWarning($"[SimulatedNativeBridge] Chat interceptor faulted and failed open: {ex.Message}");
            }
        }

        return suppress;
    }

    /// <summary>Delivers a simulated incoming raw opcode payload.</summary>
    public bool SimulateIncomingRawPacket(ushort opcode, ReadOnlyMemory<byte> payload)
    {
        Action<ReadOnlyMemory<byte>>[] receivers;
        SimulatedGroupHandlerEntry[] groups;
        lock (_gate)
        {
            receivers = _rawOpcodeReceivers.TryGetValue(opcode, out List<Action<ReadOnlyMemory<byte>>>? list) && list.Count > 0
                ? [.. list]
                : [];
            groups = [.. _rawOpcodeGroups.Where(g => opcode >= g.MinOpcode && opcode <= g.MaxOpcode)];
        }

        if (receivers.Length == 0 && groups.Length == 0)
        {
            return false;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<ReadOnlyMemory<byte>> rx in receivers)
        {
            rx(payload);
        }

        bool anyHandled = receivers.Length > 0;
        foreach (SimulatedGroupHandlerEntry g in groups)
        {
            if (g.StreamHandler is not null)
            {
                if (g.StreamHandler(opcode, new SimulatedPacketStream(payload), payload))
                {
                    anyHandled = true;
                }
            }
            else if (g.ByteHandler is not null)
            {
                g.ByteHandler(opcode, payload);
                anyHandled = true;
            }
        }

        return anyHandled;
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<AddressEntry> EnumerateSymbols()
    {
        lock (_gate)
        {
            return [.. _symbols.Values];
        }
    }

    /// <inheritdoc/>
    public bool ResolveSymbol(string name, out ulong rva, out nint address)
    {
        rva = 0;
        address = nint.Zero;
        lock (_gate)
        {
            if (!_symbols.TryGetValue(name, out AddressEntry? entry) || !entry.IsVerified || !entry.Rva.HasValue)
            {
                return false;
            }

            rva = entry.Rva.Value;
            address = unchecked((nint)((ulong)ImageBase + rva));
            return true;
        }
    }

    /// <inheritdoc/>
    public bool VerifyExpectedBytes(nint address, string expectedBytesHex)
    {
        if (string.IsNullOrEmpty(expectedBytesHex))
        {
            return false;
        }

        // Like the shim's verify_memory_bytes: compact hex only, so callers must strip whitespace themselves.
        string cleaned = expectedBytesHex;
        if ((cleaned.Length & 1) != 0 || cleaned.Any(char.IsWhiteSpace))
        {
            return false;
        }

        // If the address points into one of our real simulated allocations, compare actual bytes.
        int byteCount = cleaned.Length / 2;
        lock (_gate)
        {
            if (TryMatchAllocatedBytesLocked(address, cleaned, byteCount, out bool matched))
            {
                return matched;
            }

            foreach (AddressEntry sym in _symbols.Values)
            {
                if (sym.IsVerified && sym.Rva.HasValue && unchecked((nint)((ulong)ImageBase + sym.Rva.Value)) == address)
                {
                    if (sym.ExpectedBytes is null)
                    {
                        return false;
                    }

                    return MatchesWildcardHex(sym.ExpectedBytes, cleaned);
                }
            }
        }

        // Inside a test-provided image buffer the real bytes are readable.
        if (SimulatedImageSize > 0 &&
            (ulong)address >= (ulong)ImageBase &&
            (ulong)address + (ulong)byteCount <= (ulong)ImageBase + (ulong)SimulatedImageSize)
        {
            // Like the shim, a second hook on a patched target is checked against the saved original bytes.
            byte[] actual = new byte[byteCount];
            ReadOriginalCode(address, actual);
            return MatchesWildcardHex(Convert.ToHexString(actual), cleaned);
        }

        return false;
    }

    /// <summary>Bytes of real memory at <see cref="ImageBase"/> (a test-owned buffer) that byte verification may read; <c>0</c> = none.</summary>
    public int SimulatedImageSize { get; set; }

    // FF 25 00 00 00 00 <u64 target>, as the shim writes. The shim saves stolen_len (>= 14, whole instructions)
    // bytes, so expected bytes past byte 14 under a hook split between saved and live bytes slightly differently here.
    private const int SimulatedPatchSize = 14;

    // Caller holds _gate.
    private void PatchSimulatedImage(nint address, ulong handle)
    {
        if (SimulatedImageSize <= 0 ||
            (ulong)address < (ulong)ImageBase ||
            (ulong)address + SimulatedPatchSize > (ulong)ImageBase + (ulong)SimulatedImageSize)
        {
            return;
        }

        if (!_imagePatches.ContainsKey(address))
        {
            byte[] original = new byte[SimulatedPatchSize];
            ReadMemory(address, original);
            _imagePatches[address] = original;
            byte[] jump = new byte[SimulatedPatchSize];
            jump[0] = 0xFF;
            jump[1] = 0x25;
            BitConverter.TryWriteBytes(jump.AsSpan(6), 0x00007FF0_DEAD0000UL + handle);
            WriteMemory(address, jump);
        }

        _imagePatchByHandle[handle] = address;
    }

    // Caller holds _gate. Restores the original bytes when the last hook on a patched address goes.
    private void UnpatchSimulatedImage(ulong handle)
    {
        if (_imagePatchByHandle.Remove(handle, out nint address) &&
            !_imagePatchByHandle.ContainsValue(address) &&
            _imagePatches.Remove(address, out byte[]? original))
        {
            WriteMemory(address, original);
        }
    }

    /// <summary>Number of <see cref="ReadOriginalCode"/> calls (pattern scans read code through it).</summary>
    public int ReadOriginalCodeCallCount => Volatile.Read(ref _readOriginalCodeCalls);

    private int _readOriginalCodeCalls;

    /// <inheritdoc/>
    public void ReadOriginalCode(nint address, Span<byte> destination)
    {
        Interlocked.Increment(ref _readOriginalCodeCalls);
        ReadMemory(address, destination);
        lock (_gate)
        {
            foreach ((nint start, byte[] original) in _imagePatches)
            {
                long from = Math.Max((long)address, (long)start);
                long to = Math.Min((long)address + destination.Length, (long)start + original.Length);
                if (from < to)
                {
                    original.AsSpan((int)(from - start), (int)(to - from)).CopyTo(destination[(int)(from - address)..]);
                }
            }
        }
    }

    /// <summary>Number of live blocks from <see cref="GameAlloc"/>.</summary>
    public int LiveGameAllocCount
    {
        get { lock (_gate) { return _simGameAllocs.Count; } }
    }

    private unsafe bool TryMatchAllocatedBytesLocked(nint address, string cleanedHex, int byteCount, out bool matched)
    {
        matched = false;
        if (!IsAllocatedRangeLocked(address, byteCount))
        {
            return false;
        }

        byte* p = (byte*)address;
        for (int i = 0; i < byteCount; i++)
        {
            char hi = cleanedHex[i * 2];
            char lo = cleanedHex[i * 2 + 1];
            if (hi == '?' && lo == '?')
            {
                continue;
            }

            if (!TryParseHexNibble(hi, out int h) || !TryParseHexNibble(lo, out int l))
            {
                matched = false;
                return true;
            }

            if (p[i] != (byte)((h << 4) | l))
            {
                matched = false;
                return true;
            }
        }

        matched = true;
        return true;
    }

    // Whether address..+byteCount lies inside one buffer from AllocateSimulatedMemory or one simulated game allocation.
    private bool IsAllocatedRangeLocked(nint address, int byteCount)
    {
        ulong target = unchecked((ulong)address);
        foreach ((nint basePtr, int size) in _allocatedBufferRanges)
        {
            ulong start = unchecked((ulong)basePtr);
            if (target >= start && target - start + (ulong)byteCount <= (ulong)size)
            {
                return true;
            }
        }

        foreach ((nint basePtr, (nuint Size, nuint Alignment, ushort Tag) info) in _simGameAllocs)
        {
            ulong start = unchecked((ulong)basePtr);
            if (target >= start && target - start + (ulong)byteCount <= info.Size)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseHexNibble(char c, out int value)
    {
        if (c is >= '0' and <= '9') { value = c - '0'; return true; }
        if (c is >= 'a' and <= 'f') { value = c - 'a' + 10; return true; }
        if (c is >= 'A' and <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    /// <inheritdoc/>
    public ulong InstallInlineHook(string symbolName, nint detourTarget, out nint trampoline)
    {
        if (!ResolveSymbol(symbolName, out _, out nint addr))
        {
            throw new KeyNotFoundException($"Cannot install hook: symbol '{symbolName}' is missing or unverified.");
        }

        // Like the shim: publish the original into the caller's storage first, then make the detour live.
        trampoline = addr;
        ulong handle;
        lock (_gate)
        {
            handle = _nextHookHandle++;
            _activeHooks[handle] = (symbolName, detourTarget);
        }

        OnRawHookLive?.Invoke(handle, detourTarget);
        return handle;
    }

    /// <inheritdoc/>
    public ulong InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot)
    {
        originalSlot = vtableAddress + (nint)(slotIndex * 8);
        ulong handle;
        lock (_gate)
        {
            handle = _nextHookHandle++;
            _activeHooks[handle] = ($"vtable:0x{(ulong)vtableAddress:X}[{slotIndex}]", detourTarget);
        }

        OnRawHookLive?.Invoke(handle, detourTarget);
        return handle;
    }

    /// <summary>
    /// Test hook: runs inside <see cref="InstallInlineHook"/> / <see cref="InstallInlineHookAt"/> /
    /// <see cref="InstallVtableHook"/> right after the raw detour goes live and before the install returns,
    /// modelling a game thread that enters the detour at once.
    /// </summary>
    public Action<ulong, nint>? OnRawHookLive { get; set; }

    /// <inheritdoc/>
    public ulong InstallInlineHookChain(string symbolName, HookPhase phase, int priority, Action<HookContext> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!ResolveSymbol(symbolName, out _, out nint addr))
        {
            throw new KeyNotFoundException($"Cannot install hook chain: symbol '{symbolName}' is missing or unverified.");
        }

        lock (_gate)
        {
            ulong handle = _nextHookHandle++;
            string targetKey = $"addr:0x{(ulong)addr:X}";
            _activeHooks[handle] = ($"chain:{symbolName}", addr);
            _chainHooks.Add(new SimulatedChainHookEntry(handle, targetKey, phase, priority, callback));
            return handle;
        }
    }

    /// <inheritdoc/>
    public ulong InstallInlineHookChainAt(nint address, string? expectedBytesHex, HookPhase phase, int priority, Action<HookContext> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot install hook chain at null address.", nameof(address));
        }

        if (!string.IsNullOrWhiteSpace(expectedBytesHex) && !VerifyExpectedBytes(address, expectedBytesHex))
        {
            throw new InvalidOperationException($"Byte verification failed at 0x{(ulong)address:X}.");
        }

        lock (_gate)
        {
            ulong handle = _nextHookHandle++;
            string targetKey = $"addr:0x{(ulong)address:X}";
            _activeHooks[handle] = ($"chain:{targetKey}", address);
            _chainHooks.Add(new SimulatedChainHookEntry(handle, targetKey, phase, priority, callback));
            PatchSimulatedImage(address, handle);
            return handle;
        }
    }

    /// <inheritdoc/>
    public ulong InstallVtableHookChain(nint vtableAddress, uint slotIndex, HookPhase phase, int priority, Action<HookContext> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (vtableAddress == nint.Zero)
        {
            throw new ArgumentException("Cannot install vtable hook chain at null vtable.", nameof(vtableAddress));
        }

        lock (_gate)
        {
            ulong handle = _nextHookHandle++;
            string targetKey = $"vtable:0x{(ulong)vtableAddress:X}[{slotIndex}]";
            _activeHooks[handle] = ($"chain:{targetKey}", vtableAddress + (nint)(slotIndex * 8));
            _chainHooks.Add(new SimulatedChainHookEntry(handle, targetKey, phase, priority, callback));
            return handle;
        }
    }

    /// <summary>Executes simulated pre/post hook chain callbacks for <paramref name="targetAddress"/> in deterministic priority order.</summary>
    public HookContext SimulateHookChainCall(nint targetAddress, HookContext context, Func<HookContext, ulong>? originalFunc = null)
    {
        return SimulateHookChainCallByKey($"addr:0x{(ulong)targetAddress:X}", context, originalFunc);
    }

    /// <summary>Executes simulated pre/post vtable hook chain callbacks in deterministic priority order.</summary>
    public HookContext SimulateVtableHookChainCall(nint vtableAddress, uint slotIndex, HookContext context, Func<HookContext, ulong>? originalFunc = null)
    {
        return SimulateHookChainCallByKey($"vtable:0x{(ulong)vtableAddress:X}[{slotIndex}]", context, originalFunc);
    }

    private HookContext SimulateHookChainCallByKey(string targetKey, HookContext context, Func<HookContext, ulong>? originalFunc)
    {
        SimulatedChainHookEntry[] preHooks;
        SimulatedChainHookEntry[] postHooks;
        lock (_gate)
        {
            preHooks =
            [
                .. _chainHooks
                    .Where(h => h.TargetKey == targetKey && h.Phase == HookPhase.Pre)
                    .OrderBy(h => h.Priority)
                    .ThenBy(h => h.Handle),
            ];
            postHooks =
            [
                .. _chainHooks
                    .Where(h => h.TargetKey == targetKey && h.Phase == HookPhase.Post)
                    .OrderBy(h => h.Priority)
                    .ThenBy(h => h.Handle),
            ];
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: false);
        foreach (SimulatedChainHookEntry entry in preHooks)
        {
            entry.Callback(context);
        }

        if (!context.SkipOriginal && originalFunc is not null)
        {
            context.ReturnValue = originalFunc(context);
        }

        foreach (SimulatedChainHookEntry entry in postHooks)
        {
            entry.Callback(context);
        }

        return context;
    }

    /// <inheritdoc/>
    public bool RemoveHook(ulong hookHandle)
    {
        lock (_gate)
        {
            _chainHooks.RemoveAll(h => h.Handle == hookHandle);
            UnpatchSimulatedImage(hookHandle);
            return _activeHooks.Remove(hookHandle);
        }
    }

    /// <summary>Gets the count of currently active simulated hooks.</summary>
    public int ActiveHookCount
    {
        get { lock (_gate) { return _activeHooks.Count; } }
    }

    /// <inheritdoc/>
    public unsafe void ReadMemory(nint address, Span<byte> destination)
    {
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot read from null address.", nameof(address));
        }

        new ReadOnlySpan<byte>((void*)address, destination.Length).CopyTo(destination);
    }

    /// <summary>
    /// Reads only when the whole range lies inside one buffer from <see cref="AllocateSimulatedMemory"/>, a simulated
    /// game allocation or the test-owned image (<see cref="SimulatedImageSize"/>); any other address counts as unmapped.
    /// </summary>
    public unsafe bool TryReadMemory(nint address, Span<byte> destination)
    {
        lock (_gate)
        {
            if (!IsMappedLocked(address, destination.Length))
            {
                return false;
            }

            new ReadOnlySpan<byte>((void*)address, destination.Length).CopyTo(destination);
            return true;
        }
    }

    /// <summary>Writes under the same rule as <see cref="TryReadMemory"/>; refuses empty data like the native bridge.</summary>
    public unsafe bool TryWriteMemory(nint address, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (data.IsEmpty || !IsMappedLocked(address, data.Length))
            {
                return false;
            }

            data.CopyTo(new Span<byte>((void*)address, data.Length));
            return true;
        }
    }

    private bool IsMappedLocked(nint address, int length)
    {
        bool inImage = SimulatedImageSize > 0 &&
            (ulong)address >= (ulong)ImageBase &&
            (ulong)address - (ulong)ImageBase + (ulong)length <= (ulong)SimulatedImageSize;
        return address != nint.Zero && (inImage || IsAllocatedRangeLocked(address, length));
    }

    /// <inheritdoc/>
    public unsafe void WriteMemory(nint address, ReadOnlySpan<byte> data)
    {
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot write to null address.", nameof(address));
        }

        data.CopyTo(new Span<byte>((void*)address, data.Length));
    }

    /// <inheritdoc/>
    public nint InvokeNative(string symbolName, ReadOnlySpan<nint> args)
    {
        Func<ReadOnlySpan<nint>, nint>? stub;
        lock (_gate)
        {
            _nativeCallStubs.TryGetValue(symbolName, out stub);
        }

        if (stub is not null)
        {
            return stub(args);
        }

        if (!ResolveSymbol(symbolName, out _, out _))
        {
            throw new KeyNotFoundException($"Verified symbol '{symbolName}' not found.");
        }

        return nint.Zero;
    }

    /// <inheritdoc/>
    public NativeCallResult InvokeNativeEx(nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false)
    {
        if (targetAddress == nint.Zero)
        {
            throw new ArgumentException("Cannot invoke null target address.", nameof(targetAddress));
        }

        if (args.Length > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(args), "Win64 guarded native calls support at most 8 arguments.");
        }

        Func<ReadOnlySpan<NativeCallArgument>, bool, NativeCallResult>? stub;
        lock (_gate)
        {
            _nativeExCallStubs.TryGetValue(targetAddress, out stub);
        }

        if (stub is not null)
        {
            return stub(args, returnIsFloat);
        }

        return default;
    }

    /// <inheritdoc/>
    public IDisposable RegisterFrameCallback(Action<float> onFrame)
    {
        lock (_gate)
        {
            _frameCallbacks.Add(onFrame);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _frameCallbacks.Remove(onFrame);
            }
        });
    }

    /// <inheritdoc/>
    public bool EnqueueGameThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        while (true)
        {
            int current = Volatile.Read(ref _queuedCount);
            if (current >= MaxQueueCapacity)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _queuedCount, current + 1, current) == current)
            {
                break;
            }
        }

        _mainThreadQueue.Enqueue(action);
        return true;
    }

    /// <inheritdoc/>
    public int DrainGameThreadQueue(float deltaSeconds = 0f, int maxItems = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxItems);
        if (maxItems == 0)
        {
            return 0;
        }

        int count = 0;
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        while (count < maxItems && _mainThreadQueue.TryDequeue(out Action? work))
        {
            Interlocked.Decrement(ref _queuedCount);
            work();
            count++;
        }

        return count;
    }

    /// <inheritdoc/>
    public IDisposable RegisterFileOverlayResolver(Func<string, byte[]?> resolver)
    {
        lock (_gate)
        {
            _overlayResolvers.Add(resolver);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _overlayResolvers.Remove(resolver);
            }
        });
    }

    /// <inheritdoc/>
    public bool HasStockGameFile(string virtualPath)
    {
        string normalized = NativeShimBridge.NormalizeAndValidateVirtualPath(virtualPath);
        lock (_gate)
        {
            return _stockFiles.ContainsKey(normalized);
        }
    }

    /// <inheritdoc/>
    public byte[]? ReadStockGameFile(string virtualPath)
    {
        string normalized = NativeShimBridge.NormalizeAndValidateVirtualPath(virtualPath);
        lock (_gate)
        {
            return _stockFiles.TryGetValue(normalized, out byte[]? data) ? (byte[])data.Clone() : null;
        }
    }

    /// <summary>Number of times <see cref="HotReloadAllAssets"/> was invoked in simulation.</summary>
    public int HotReloadAllCallCount { get { lock (_gate) return _hotReloadAllCallCount; } }

    /// <summary>Status returned by <see cref="HotReloadAllAssets"/> in simulation (defaults to <see cref="NmStatus.Ok"/>).</summary>
    public NmStatus HotReloadAllStatus { get { lock (_gate) return _hotReloadAllStatus; } set { lock (_gate) _hotReloadAllStatus = value; } }

    /// <summary>Optional per-path status resolver for <see cref="InvalidateCachedAssetWithStatus"/> in simulation.</summary>
    public Func<string, NmStatus>? InvalidateAssetStatusResolver { get { lock (_gate) return _invalidateAssetStatusResolver; } set { lock (_gate) _invalidateAssetStatusResolver = value; } }

    private int _hotReloadAllCallCount;
    private NmStatus _hotReloadAllStatus = NmStatus.Ok;
    private Func<string, NmStatus>? _invalidateAssetStatusResolver;

    /// <inheritdoc/>
    public void InvalidateCachedAsset(string virtualPath) => _ = InvalidateCachedAssetWithStatus(virtualPath);

    /// <inheritdoc/>
    public NmStatus InvalidateCachedAssetWithStatus(string virtualPath)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        Func<string, NmStatus>? resolver;
        lock (_gate)
        {
            resolver = _invalidateAssetStatusResolver;
        }

        NmStatus status = resolver is not null ? resolver(normalized) : NmStatus.Ok;
        if (status == NmStatus.Ok)
        {
            lock (_gate)
            {
                _invalidatedPaths.Add(normalized);
            }
        }

        return status;
    }

    /// <inheritdoc/>
    public NmStatus HotReloadAllAssets()
    {
        lock (_gate)
        {
            _hotReloadAllCallCount++;
            return _hotReloadAllStatus;
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterRulesetReceiver(byte rulesetId, Action<ReadOnlyMemory<byte>> onPayload)
    {
        lock (_gate)
        {
            if (!_rulesetReceivers.TryGetValue(rulesetId, out List<Action<ReadOnlyMemory<byte>>>? list))
            {
                list = [];
                _rulesetReceivers[rulesetId] = list;
            }

            list.Add(onPayload);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_rulesetReceivers.TryGetValue(rulesetId, out List<Action<ReadOnlyMemory<byte>>>? list))
                {
                    list.Remove(onPayload);
                }
            }
        });
    }

    /// <inheritdoc/>
    public void SendRulesetPacket(byte rulesetId, ReadOnlySpan<byte> payload)
    {
        byte[] copy = payload.ToArray();
        OnOutgoingRulesetPacket?.Invoke(rulesetId, copy);
    }

    /// <inheritdoc/>
    public IDisposable RegisterChatInterceptor(Func<string, string, bool> onIncomingChat)
    {
        lock (_gate)
        {
            _chatInterceptors.Add(onIncomingChat);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _chatInterceptors.Remove(onIncomingChat);
            }
        });
    }

    /// <inheritdoc/>
    public void SendChatLine(string text)
    {
        lock (_gate)
        {
            SentChatLines.Add(text);
        }

        OnOutgoingChatLine?.Invoke(text);
    }

    /// <inheritdoc/>
    public void AddLocalChatMessage(string text, string? sender = null, uint argbColor = 0)
    {
        lock (_gate)
        {
            LocalChatMessages.Add((text, sender, argbColor));
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterRawOpcodeReceiver(ushort opcode, Action<ReadOnlyMemory<byte>> onPayload)
    {
        lock (_gate)
        {
            if (!_rawOpcodeReceivers.TryGetValue(opcode, out List<Action<ReadOnlyMemory<byte>>>? list))
            {
                list = [];
                _rawOpcodeReceivers[opcode] = list;
            }

            list.Add(onPayload);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_rawOpcodeReceivers.TryGetValue(opcode, out List<Action<ReadOnlyMemory<byte>>>? list))
                {
                    list.Remove(onPayload);
                }
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterRawOpcodeGroup(ushort minOpcode, ushort maxOpcode, Action<ushort, ReadOnlyMemory<byte>> onPayload)
    {
        ArgumentNullException.ThrowIfNull(onPayload);
        var entry = new SimulatedGroupHandlerEntry(minOpcode, maxOpcode, onPayload, null);
        lock (_gate)
        {
            _rawOpcodeGroups.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _rawOpcodeGroups.Remove(entry);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterRawOpcodeStreamHandler(ushort minOpcode, ushort maxOpcode, Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool> onStream)
    {
        ArgumentNullException.ThrowIfNull(onStream);
        var entry = new SimulatedGroupHandlerEntry(minOpcode, maxOpcode, null, onStream);
        lock (_gate)
        {
            _rawOpcodeGroups.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _rawOpcodeGroups.Remove(entry);
            }
        });
    }

    /// <inheritdoc/>
    public bool StreamRead(nint streamHandle, Span<byte> destination) => false;

    /// <inheritdoc/>
    public void SendRawPacket(ushort opcode, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "Raw packet payload exceeds 65536 bytes.");
        }

        OnOutgoingRawPacket?.Invoke(opcode, payload.ToArray());
    }

    /// <inheritdoc/>
    public GealInvocationResult InvokeGeal(uint objectId, string entryName, bool isEvent, ReadOnlySpan<GealValue> args)
    {
        Func<GealArguments, GealValue>? handler;
        lock (_gate)
        {
            _gealObjectHandlers.TryGetValue((objectId, entryName.ToLowerInvariant(), isEvent), out handler);
        }

        if (handler is null)
        {
            return new GealInvocationResult(false, GealValue.Null, $"No GEAL {(isEvent ? "event" : "function")} '{entryName}' bound on object 0x{objectId:X}.");
        }

        GealValue ret = handler(new GealArguments(args.ToArray()));
        return new GealInvocationResult(true, ret);
    }

    /// <inheritdoc/>
    public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume) =>
        PlayAudio(pathOrEvent, isFmodEvent, volume, loop: false);

    /// <inheritdoc/>
    public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume, bool loop) =>
        PlayAudioWithToken(pathOrEvent, isFmodEvent, volume, loop, out _);

    /// <inheritdoc/>
    public int PlayAudioWithToken(string pathOrEvent, bool isFmodEvent, float volume, bool loop, out long channelToken)
    {
        channelToken = 0;
        lock (_gate)
        {
            if (_disposed || FailPlayAudio) return 0;
            int handle = _nextAudioChannel++;
            long token = _nextAudioChannelToken++;
            _audioChannels[handle] = (pathOrEvent, isFmodEvent, volume, loop, true);
            _audioChannelTokens[handle] = token;
            _simAudio3d.Remove(handle);
            channelToken = token;
            return handle;
        }
    }

    /// <inheritdoc/>
    public void SetAudioVolume(int channelHandle, float volume) =>
        _ = TrySetAudioVolume(channelHandle, volume);

    /// <inheritdoc/>
    public bool TrySetAudioVolume(int channelHandle, float volume) =>
        TrySetAudioVolume(channelHandle, volume, 0);

    /// <inheritdoc/>
    public bool TrySetAudioVolume(int channelHandle, float volume, long expectedToken)
    {
        if (Volatile.Read(ref _disposed) || channelHandle <= 0)
        {
            return false;
        }

        float clamped = Services.AudioService.ClampVolume(volume);
        OnBeforeSetAudioVolume?.Invoke(channelHandle, clamped);
        if (OnTrySetAudioVolume is { } hook && !hook(channelHandle, clamped))
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || !_audioChannels.TryGetValue(channelHandle, out var entry) || !entry.Active ||
                (expectedToken != 0 && _audioChannelTokens.GetValueOrDefault(channelHandle) != expectedToken))
            {
                return false;
            }

            if (_simAudio3d.TryGetValue(channelHandle, out var s3d))
            {
                _simAudio3d[channelHandle] = s3d with { BaseVolume = clamped };
                float effVol = ComputeSimulated3dAttenuationLocked(clamped, s3d.X, s3d.Y, s3d.Z, s3d.MinDist, s3d.MaxDist);
                _audioChannels[channelHandle] = entry with { Volume = effVol };
            }
            else
            {
                _audioChannels[channelHandle] = entry with { Volume = clamped };
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public bool SupportsAudioPlayingQuery => !Volatile.Read(ref _disposed);

    /// <inheritdoc/>
    public bool TryQueryAudioPlaying(int channelHandle, out bool isPlaying)
    {
        isPlaying = false;
        lock (_gate)
        {
            if (_disposed || channelHandle <= 0) return false;
            isPlaying = _audioChannels.TryGetValue(channelHandle, out var entry) && entry.Active;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool TryStopAudio(int channelHandle) => TryStopAudio(channelHandle, 0);

    /// <inheritdoc/>
    public bool TryStopAudio(int channelHandle, long expectedToken)
    {
        if (channelHandle <= 0 || Volatile.Read(ref _disposed))
        {
            return false;
        }

        // Capture the current instance token BEFORE invoking OnBeforeStopAudio so even a repeated
        // unowned stop (expectedToken == 0) cannot deactivate a handle recycled during the hook.
        long tokenToStop = expectedToken;
        if (tokenToStop == 0)
        {
            lock (_gate)
            {
                if (!_audioChannelTokens.TryGetValue(channelHandle, out tokenToStop))
                {
                    return true;
                }
            }
        }

        OnBeforeStopAudio?.Invoke(channelHandle);
        lock (_gate)
        {
            if (_disposed) return false;
            if (tokenToStop != 0 &&
                _audioChannelTokens.TryGetValue(channelHandle, out long currentToken) &&
                currentToken != tokenToStop)
            {
                return true;
            }

            if (_audioChannels.TryGetValue(channelHandle, out var entry))
            {
                _audioChannels[channelHandle] = entry with { Active = false };
            }

            _simAudio3d.Remove(channelHandle);
        }

        return true;
    }

    /// <inheritdoc/>
    public bool IsAudioPlaying(int channelHandle)
    {
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        lock (_gate)
        {
            return _audioChannels.TryGetValue(channelHandle, out var entry) && entry.Active;
        }
    }

    /// <summary>Gets recorded audio channel metadata for test assertions.</summary>
    public bool TryGetSimulatedAudioChannel(int channelHandle, out string pathOrEvent, out bool isFmod, out float volume, out bool loop, out bool active)
    {
        lock (_gate)
        {
            if (_audioChannels.TryGetValue(channelHandle, out var entry))
            {
                pathOrEvent = entry.PathOrEvent;
                isFmod = entry.IsFmod;
                volume = entry.Volume;
                loop = entry.Loop;
                active = entry.Active;
                return true;
            }
        }

        pathOrEvent = string.Empty;
        isFmod = false;
        volume = 0f;
        loop = false;
        active = false;
        return false;
    }

    /// <inheritdoc/>
    public void StopAudio(int channelHandle) => _ = TryStopAudio(channelHandle, 0);

    /// <inheritdoc/>
    public nint GetNativeUiRoot() => !EnableSimulatedNativeUi ? nint.Zero : SimulatedActiveUiRoot != nint.Zero ? SimulatedActiveUiRoot : _simulatedUiRootHandle;

    /// <summary>
    /// Overrides the root <see cref="GetNativeUiRoot"/> reports, to simulate a screen change; zero keeps the default.
    /// A new value is registered as a native root control.
    /// </summary>
    public nint SimulatedActiveUiRoot
    {
        get;
        set
        {
            field = value;
            lock (_gate)
            {
                if (value != nint.Zero && !_nativeUiControls.ContainsKey(value))
                {
                    _nativeUiControls[value] = new SimulatedNativeUiControl { Handle = value, ParentHandle = nint.Zero, Key = "__root__", Visible = true };
                }
            }
        }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiWindow(string virtualPath) => CreateNativeUiWindow(virtualPath, null);

    /// <inheritdoc/>
    public nint CreateNativeUiWindow(string virtualPath, string? rootIds)
    {
        LastNativeUiRootIds = rootIds;
        if (!EnableSimulatedNativeUi || string.IsNullOrWhiteSpace(virtualPath))
        {
            return nint.Zero;
        }

        string norm = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        lock (_gate)
        {
            if (_nativeUiWindowsByPath.TryGetValue(norm, out nint existing))
            {
                if (_nativeUiControls.TryGetValue(existing, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
                {
                    ctrl.Visible = true;
                    ctrl.SetVisibleCallCount++;
                    return existing;
                }
            }

            nint handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            _nativeUiWindowsByPath[norm] = handle;
            _nativeUiControls[handle] = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = nint.Zero,
                Key = norm,
                Visible = true,
            };
            return handle;
        }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiWindowInto(nint parentControl, string virtualPath) => CreateNativeUiWindowInto(parentControl, virtualPath, null);

    /// <inheritdoc/>
    public nint CreateNativeUiWindowInto(nint parentControl, string virtualPath, string? rootIds)
    {
        LastNativeUiRootIds = rootIds;
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero || string.IsNullOrWhiteSpace(virtualPath))
        {
            return nint.Zero;
        }

        string norm = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        lock (_gate)
        {
            if (!_nativeUiControls.ContainsKey(parentControl))
            {
                return nint.Zero;
            }

            nint handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            _nativeUiControls[handle] = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = parentControl,
                Key = norm,
                Visible = true,
            };
            return handle;
        }
    }

    /// <inheritdoc/>
    public nint FindNativeUiChild(nint parentControl, string dotPath)
    {
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero || string.IsNullOrWhiteSpace(dotPath))
        {
            return nint.Zero;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.ContainsKey(parentControl))
            {
                return nint.Zero;
            }

            var key = (parentControl, dotPath.Trim());
            if (_nativeUiChildren.TryGetValue(key, out nint existing) &&
                _nativeUiControls.TryGetValue(existing, out SimulatedNativeUiControl? existingCtrl) &&
                !existingCtrl.Destroyed)
            {
                return existing;
            }

            // Walk dotted segments across existing native stock children first.
            string[] segments = key.Item2.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length > 0)
            {
                nint cur = parentControl;
                bool matchedAll = true;
                foreach (string seg in segments)
                {
                    SimulatedNativeUiControl? nextCtrl = _nativeUiControls.Values
                        .FirstOrDefault(c => !c.Destroyed && c.ParentHandle == cur && string.Equals(c.Key, seg, StringComparison.OrdinalIgnoreCase));
                    if (nextCtrl is null)
                    {
                        matchedAll = false;
                        break;
                    }

                    cur = nextCtrl.Handle;
                }

                if (matchedAll)
                {
                    return cur;
                }
            }

            // Stock controls (and root) do not hallucinate missing children.
            if (parentControl == _simulatedUiRootHandle ||
                (_nativeUiControls.TryGetValue(parentControl, out SimulatedNativeUiControl? parentCtrl) && parentCtrl.IsStockControl))
            {
                return nint.Zero;
            }

            nint handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            _nativeUiChildren[key] = handle;
            _nativeUiControls[handle] = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = parentControl,
                Key = key.Item2,
                Visible = true,
            };
            return handle;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiVisible(nint control, bool visible)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.Visible = visible;
                ctrl.SetVisibleCallCount++;
            }
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiText(nint control, string text, bool isButton)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.Text = text ?? string.Empty;
                ctrl.LastSetTextIsButton = isButton;
                ctrl.SetTextCallCount++;
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiRect(nint control, out UiRect rect)
    {
        rect = default;
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return false;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                rect = ctrl.Rect;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Test hook: where <see cref="SetNativeUiPosition"/> puts a control, given its current rect and the position asked
    /// for. The game takes a root window's position as an offset from where it centres the window, not as its top-left.
    /// </summary>
    internal Func<UiRect, float, float, (float X, float Y)>? SimulatedPositionMapping { get; set; }

    /// <summary>
    /// Test hook: like the game, a control's rect only moves to a new position at the next
    /// <see cref="UpdateNativeUiLayout"/>.
    /// </summary>
    internal bool SimulatedRectFollowsLayout { get; set; }

    private readonly Dictionary<nint, (float X, float Y)> _pendingPositions = [];

    /// <inheritdoc/>
    public void SetNativeUiPosition(nint control, float x, float y)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                (x, y) = SimulatedPositionMapping?.Invoke(ctrl.Rect, x, y) ?? (x, y);
                if (SimulatedRectFollowsLayout)
                {
                    _pendingPositions[control] = (x, y);
                }
                else
                {
                    ctrl.Rect = ctrl.Rect with { X = x, Y = y };
                }
            }
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiSize(nint control, float width, float height)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.Rect = ctrl.Rect with { Width = width, Height = height };
            }
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiFont(nint control, string fontId, uint fontSize)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero || (string.IsNullOrWhiteSpace(fontId) && fontSize == 0u))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(fontId))
            {
                ctrl.FontId = fontId.Trim();
            }

            ctrl.FontSize = fontSize;
            ctrl.SetFontCallCount++;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiBackgroundColor(nint control, uint rgba)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.BackgroundColorRgba = rgba;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiBorderColor(nint control, uint rgba)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.BorderColorRgba = rgba;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiForegroundColor(nint control, uint rgba)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.ForegroundColorRgba = rgba;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiOutlineColor(nint control, uint rgba)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.OutlineColorRgba = rgba;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiGlowColor(nint control, uint rgba)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.GlowColorRgba = rgba;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiBackgroundTexture(nint control, string texturePath)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            string normalized = (texturePath ?? string.Empty).Trim();
            ctrl.BackgroundTexture = normalized.Length == 0 ? null : normalized;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiBorderSprites(nint control, IReadOnlyList<string> texturePaths)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero || texturePaths is null) return false;
        int count = texturePaths.Count;
        if (count is not (0 or 1 or 8)) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            if (count == 0)
            {
                ctrl.BorderSprites = null;
                return true;
            }
            var normalized = new List<string>(8);
            for (int i = 0; i < 8; i++)
            {
                string raw = count == 1 ? texturePaths[0] ?? string.Empty : texturePaths[i] ?? string.Empty;
                normalized.Add(raw.Trim());
            }
            ctrl.BorderSprites = normalized;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiAutoSize(nint control, bool autoWidth, bool autoHeight)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.AutoWidth = autoWidth;
            ctrl.AutoHeight = autoHeight;
            ctrl.SetAutoSizeCallCount++;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiTextBoxEmptyText(nint control, string text)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            if (ctrl.ControlKind is not (null or LocalExile.Client.Sdk.Engine.UiControlKind.TextBox))
            {
                return false;
            }
            string normalized = text ?? string.Empty;
            ctrl.EmptyText = normalized.Length == 0 ? null : normalized;
            ctrl.SetEmptyTextCallCount++;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiTextAlign(nint control, LocalExile.Client.Sdk.Engine.UiTextAlign align)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            ctrl.TextAlign = align;
            ctrl.SetTextAlignCallCount++;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiButtonImage(nint control, LocalExile.Client.Sdk.Engine.UiButtonImageState state, string texturePath)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            string normalized = (texturePath ?? string.Empty).Trim();
            string? stored = normalized.Length == 0 ? null : normalized;
            switch (state)
            {
                case LocalExile.Client.Sdk.Engine.UiButtonImageState.Normal: ctrl.NormalImage = stored; break;
                case LocalExile.Client.Sdk.Engine.UiButtonImageState.Hover: ctrl.HoverImage = stored; break;
                case LocalExile.Client.Sdk.Engine.UiButtonImageState.Pressed: ctrl.PressedImage = stored; break;
                default: return false;
            }
            ctrl.SetButtonImageCallCount++;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool TryMeasureNativeUiText(nint control, string text, out float width, out float height)
    {
        width = 0f;
        height = 0f;
        if (!EnableSimulatedNativeUi || control == nint.Zero) return false;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed) return false;
            width = (text ?? string.Empty).Length * 8f;
            height = ctrl.FontSize > 0u ? ctrl.FontSize : 20f;
            return true;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiEnabled(nint control, bool enabled)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.Enabled = enabled;
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiEnabled(nint control, out bool enabled)
    {
        enabled = false;
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return false;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                enabled = ctrl.Enabled;
                return true;
            }

            return false;
        }
    }

    /// <inheritdoc/>
    public bool RemoveNativeUiChild(nint parentControl, nint childControl)
    {
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero || childControl == nint.Zero)
        {
            return false;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(childControl, out SimulatedNativeUiControl? ctrl) && ctrl.ParentHandle == parentControl)
            {
                ctrl.ParentHandle = nint.Zero;
                return true;
            }

            return false;
        }
    }

    /// <summary>Handles passed to <see cref="DestroyNativeUiControl"/> (for leak / double-free verification tests).</summary>
    public IReadOnlyList<nint> DestroyedNativeUiHandles
    {
        get { lock (_gate) { return [.. _destroyedNativeUiHandles]; } }
    }

    /// <inheritdoc/>
    public void DestroyNativeUiControl(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            _destroyedNativeUiHandles.Add(control);
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.Destroyed = true;
                ctrl.Visible = false;
                ctrl.ParentHandle = nint.Zero;
                ctrl.ActiveClickHandler = null;
                ctrl.ActiveTextChangedHandler = null;
                ctrl.ActiveSubmittedHandler = null;
                ctrl.ActiveCheckedChangedHandler = null;
                _nativeUiControls.Remove(control);

                foreach (string k in _nativeUiWindowsByPath.Where(kv => kv.Value == control).Select(kv => kv.Key).ToArray())
                {
                    _nativeUiWindowsByPath.Remove(k);
                }

                foreach ((nint Parent, string Key) ck in _nativeUiChildren.Where(kv => kv.Value == control).Select(kv => kv.Key).ToArray())
                {
                    _nativeUiChildren.Remove(ck);
                }
            }
        }
    }

    /// <inheritdoc/>
    public string? GetNativeUiTextBoxText(nint textboxControl)
    {
        if (!EnableSimulatedNativeUi || textboxControl == nint.Zero)
        {
            return null;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(textboxControl, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.Text
                : null;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiTextBoxText(nint textboxControl, string text)
    {
        if (!EnableSimulatedNativeUi || textboxControl == nint.Zero)
        {
            return;
        }

        Action? changed = null;
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(textboxControl, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                string next = text ?? string.Empty;
                if (!string.Equals(ctrl.Text, next, StringComparison.Ordinal))
                {
                    ctrl.Text = next;
                    changed = ctrl.ActiveTextChangedHandler;
                }
            }
        }

        changed?.Invoke();
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiTextBoxChanged(nint textboxControl, Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        if (!EnableSimulatedNativeUi || textboxControl == nint.Zero)
        {
            return NoopDisposable.Instance;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(textboxControl, out SimulatedNativeUiControl? ctrl))
            {
                return NoopDisposable.Instance;
            }

            ctrl.NativeSubscribeCount++;
            ctrl.ActiveTextChangedHandler = onChanged;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(textboxControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveTextChangedHandler, onChanged))
                {
                    ctrl.ActiveTextChangedHandler = null;
                }
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiTextBoxSubmitted(nint textboxControl, Action onSubmitted)
    {
        ArgumentNullException.ThrowIfNull(onSubmitted);
        if (!EnableSimulatedNativeUi || textboxControl == nint.Zero)
        {
            return NoopDisposable.Instance;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(textboxControl, out SimulatedNativeUiControl? ctrl))
            {
                return NoopDisposable.Instance;
            }

            ctrl.NativeSubscribeCount++;
            ctrl.ActiveSubmittedHandler = onSubmitted;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(textboxControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveSubmittedHandler, onSubmitted))
                {
                    ctrl.ActiveSubmittedHandler = null;
                }
            }
        });
    }

    /// <inheritdoc/>
    public bool? GetNativeUiCheckBoxChecked(nint checkboxControl)
    {
        if (!EnableSimulatedNativeUi || checkboxControl == nint.Zero)
        {
            return null;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(checkboxControl, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.IsChecked
                : null;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiCheckBoxChecked(nint checkboxControl, bool isChecked)
    {
        if (!EnableSimulatedNativeUi || checkboxControl == nint.Zero)
        {
            return;
        }

        Action? changed = null;
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(checkboxControl, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                if (ctrl.IsChecked != isChecked)
                {
                    ctrl.IsChecked = isChecked;
                    changed = ctrl.ActiveCheckedChangedHandler;
                }
            }
        }

        changed?.Invoke();
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiCheckBoxChanged(nint checkboxControl, Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        if (!EnableSimulatedNativeUi || checkboxControl == nint.Zero)
        {
            return NoopDisposable.Instance;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(checkboxControl, out SimulatedNativeUiControl? ctrl))
            {
                return NoopDisposable.Instance;
            }

            ctrl.NativeSubscribeCount++;
            ctrl.ActiveCheckedChangedHandler = onChanged;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(checkboxControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveCheckedChangedHandler, onChanged))
                {
                    ctrl.ActiveCheckedChangedHandler = null;
                }
            }
        });
    }

    /// <inheritdoc/>
    public string? GetClipboardText()
    {
        lock (_gate)
        {
            return _clipboardText;
        }
    }

    /// <inheritdoc/>
    public void SetClipboardText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (_gate)
        {
            _clipboardText = text;
        }
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiClick(nint buttonControl, Action onClicked)
    {
        ArgumentNullException.ThrowIfNull(onClicked);
        if (!EnableSimulatedNativeUi || buttonControl == nint.Zero)
        {
            return NoopDisposable.Instance;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(buttonControl, out SimulatedNativeUiControl? ctrl))
            {
                return NoopDisposable.Instance;
            }

            ctrl.NativeSubscribeCount++;
            ctrl.ActiveClickHandler = onClicked;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(buttonControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveClickHandler, onClicked))
                {
                    ctrl.ActiveClickHandler = null;
                }
            }
        });
    }

    /// <summary>Registers a simulated stock native UI control under <paramref name="parentHandle"/> (defaults to UI root).</summary>
    public SimulatedNativeUiControl RegisterSimulatedStockControl(
        string id,
        nint parentHandle = 0,
        ulong vtableAddress = 0,
        uint tag = 0,
        UiRect rect = default,
        bool visible = true)
    {
        lock (_gate)
        {
            nint parent = parentHandle != nint.Zero ? parentHandle : _simulatedUiRootHandle;
            nint handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            var ctrl = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = parent,
                Key = id ?? string.Empty,
                VtableAddress = vtableAddress,
                Tag = tag,
                Rect = rect,
                Visible = visible,
                IsStockControl = true,
            };
            _nativeUiControls[handle] = ctrl;
            return ctrl;
        }
    }

    /// <summary>Gets a simulated native UI control directly by handle, or <c>null</c>.</summary>
    public SimulatedNativeUiControl? GetSimulatedNativeUiControlByHandle(nint handle)
    {
        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(handle, out SimulatedNativeUiControl? ctrl) ? ctrl : null;
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiVisible(nint control, out bool visible)
    {
        visible = false;
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return false;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed)
            {
                return false;
            }

            nint cur = control;
            int steps = 0;
            while (cur != nint.Zero && steps++ < 256 && _nativeUiControls.TryGetValue(cur, out SimulatedNativeUiControl? node))
            {
                if (node.Destroyed || !node.Visible)
                {
                    visible = false;
                    return true;
                }

                cur = node.ParentHandle;
            }

            visible = true;
            return true;
        }
    }

    /// <inheritdoc/>
    public string? GetNativeUiId(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return null;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.Key
                : null;
        }
    }

    /// <inheritdoc/>
    public ulong GetNativeUiVtable(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return 0;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.VtableAddress
                : 0;
        }
    }

    /// <inheritdoc/>
    public uint GetNativeUiTag(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return 0;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.Tag
                : 0;
        }
    }

    /// <inheritdoc/>
    public nint GetNativeUiParent(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return nint.Zero;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.ParentHandle
                : nint.Zero;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<nint> GetNativeUiChildren(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return [];
        }

        lock (_gate)
        {
            return [.. _nativeUiControls.Values
                .Where(c => !c.Destroyed && c.ParentHandle == control)
                .OrderBy(c => c.Handle)
                .Select(c => c.Handle)];
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiWidth(nint control, float width)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.Rect = ctrl.Rect with { Width = width };
            }
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiHeight(nint control, float height)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.Rect = ctrl.Rect with { Height = height };
            }
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiAnchor(nint control, byte xAnchor, float xOffset, byte yAnchor, float yOffset)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.XAnchor = xAnchor;
                ctrl.XAnchorOffset = xOffset;
                ctrl.YAnchor = yAnchor;
                ctrl.YAnchorOffset = yOffset;
            }
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiAutoWidth(nint control, bool enabled)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.AutoWidth = enabled;
            }
        }
    }

    /// <inheritdoc/>
    public void UpdateNativeUiLayout(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.LayoutUpdateCount++;
                if (_pendingPositions.Remove(control, out (float X, float Y) pending))
                {
                    ctrl.Rect = ctrl.Rect with { X = pending.X, Y = pending.Y };
                }
            }
        }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiCheckBoxChild(nint parentControl, string caption, bool initialChecked)
    {
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero)
        {
            return nint.Zero;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.ContainsKey(parentControl))
            {
                return nint.Zero;
            }

            nint handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            _nativeUiControls[handle] = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = parentControl,
                Key = $"cb_{handle}",
                Text = caption ?? string.Empty,
                IsChecked = initialChecked,
                Visible = true,
                Rect = new UiRect(0f, 0f, Math.Max(140f, (caption?.Length ?? 0) * 11f + 44f), 59f),
                IsStockControl = true,
            };
            return handle;
        }
    }

    /// <summary>Gets or sets the simulated active <see cref="PreGameScreen"/>.</summary>
    public PreGameScreen SimulatedPreGameScreen
    {
        get { lock (_gate) { return _simulatedPreGameScreen; } }
        set { lock (_gate) { _simulatedPreGameScreen = value; } }
    }

    /// <summary>Gets or sets the simulated <c>InGameUI*</c> pointer (change to simulate zone transition rebuild).</summary>
    public nint SimulatedInGameUiHandle
    {
        get { lock (_gate) { return _simulatedInGameUiHandle; } }
        set { lock (_gate) { _simulatedInGameUiHandle = value; } }
    }

    /// <summary>Gets or sets the simulated visible in-game panels bitmask.</summary>
    public GamePanel SimulatedActivePanels
    {
        get { lock (_gate) { return _simulatedActivePanels; } }
        set { lock (_gate) { _simulatedActivePanels = value; } }
    }

    /// <summary>Gets or sets the simulated active stash tab metadata.</summary>
    public StashTabInfo? SimulatedActiveStashTab
    {
        get { lock (_gate) { return _simulatedActiveStashTab; } }
        set { lock (_gate) { _simulatedActiveStashTab = value; } }
    }

    /// <summary>Gets or sets whether the simulated corner minimap is visible.</summary>
    public bool SimulatedMinimapVisible
    {
        get { lock (_gate) { return _simulatedMinimapVisible; } }
        set { lock (_gate) { _simulatedMinimapVisible = value; } }
    }

    /// <summary>Gets or sets whether a simulated right side panel is open.</summary>
    public bool SimulatedRightSidePanelOpen
    {
        get { lock (_gate) { return _simulatedRightSidePanelOpen; } }
        set { lock (_gate) { _simulatedRightSidePanelOpen = value; } }
    }

    /// <summary>Gets or sets whether a simulated PoE <c>TextBox</c>/chat input has keyboard focus.</summary>
    public bool SimulatedTextInputFocused
    {
        get { lock (_gate) { return _simulatedTextInputFocused; } }
        set { lock (_gate) { _simulatedTextInputFocused = value; } }
    }

    /// <summary>Gets or sets the simulated hovered control handle.</summary>
    public nint SimulatedHoveredControlHandle
    {
        get { lock (_gate) { return _simulatedHoveredControlHandle; } }
        set { lock (_gate) { _simulatedHoveredControlHandle = value; } }
    }

    /// <summary>Gets or sets the simulated hovered inventory/stash item.</summary>
    public HoveredItemInfo? SimulatedHoveredItem
    {
        get { lock (_gate) { return _simulatedHoveredItem; } }
        set { lock (_gate) { _simulatedHoveredItem = value; } }
    }

    /// <summary>Gets or sets the simulated cursor-held or use-mode item.</summary>
    public CursorItemInfo? SimulatedCursorItem
    {
        get { lock (_gate) { return _simulatedCursorItem; } }
        set { lock (_gate) { _simulatedCursorItem = value; } }
    }

    /// <summary>Associates a simulated stock panel with a control handle.</summary>
    public void SetSimulatedPanelHandle(GamePanel panel, nint handle)
    {
        lock (_gate)
        {
            if (handle == nint.Zero)
            {
                _simulatedPanelHandles.Remove(panel);
            }
            else
            {
                _simulatedPanelHandles[panel] = handle;
            }
        }
    }

    /// <summary>Associates a managed <see cref="ScreenSlot"/> with a direct simulated parent handle.</summary>
    public void SetSimulatedSlotParentHandle(ScreenSlot slot, nint handle)
    {
        lock (_gate)
        {
            if (handle == nint.Zero)
            {
                _simulatedSlotParentHandles.Remove(slot);
            }
            else
            {
                _simulatedSlotParentHandles[slot] = handle;
            }
        }
    }

    /// <inheritdoc/>
    public PreGameScreen GetPreGameScreen() { lock (_gate) { return _simulatedPreGameScreen; } }

    /// <inheritdoc/>
    public nint GetInGameUiHandle() { lock (_gate) { return _simulatedInGameUiHandle; } }

    /// <inheritdoc/>
    public GamePanel GetActivePanels() { lock (_gate) { return _simulatedActivePanels; } }

    /// <inheritdoc/>
    public nint GetPanelControlHandle(GamePanel panel)
    {
        lock (_gate)
        {
            return _simulatedPanelHandles.TryGetValue(panel, out nint handle) ? handle : nint.Zero;
        }
    }

    /// <inheritdoc/>
    public nint GetSlotParentHandle(ScreenSlot slot)
    {
        lock (_gate)
        {
            if (_simulatedSlotParentHandles.TryGetValue(slot, out nint handle))
            {
                return handle;
            }

            return slot == ScreenSlot.MercenaryEncounterActions && _simulatedActivePanels.HasFlag(GamePanel.MercenaryEncounter)
                ? _simulatedPanelHandles.GetValueOrDefault(GamePanel.MercenaryEncounter)
                : nint.Zero;
        }
    }

    /// <inheritdoc/>
    public StashTabInfo? GetActiveStashTab() { lock (_gate) { return _simulatedActiveStashTab; } }

    /// <inheritdoc/>
    public bool IsMinimapVisible() { lock (_gate) { return _simulatedMinimapVisible; } }

    /// <inheritdoc/>
    public bool IsRightSidePanelOpen() { lock (_gate) { return _simulatedRightSidePanelOpen; } }

    /// <inheritdoc/>
    public IDisposable RegisterLeagueOverlayFilledCallback(Action<nint, IReadOnlyList<LeagueCardInfo>> onFilled)
    {
        ArgumentNullException.ThrowIfNull(onFilled);
        lock (_gate) { _leagueFillCallbacks.Add(onFilled); }
        return new ActionDisposable(() => { lock (_gate) { _leagueFillCallbacks.Remove(onFilled); } });
    }

    /// <summary>Simulates a native <c>LeagueOverlay::Fill</c> pass firing registered callbacks on the game thread.</summary>
    public void SimulateLeagueOverlayFilled(nint overlayHandle, IReadOnlyList<LeagueCardInfo> cards)
    {
        Action<nint, IReadOnlyList<LeagueCardInfo>>[] callbacks;
        lock (_gate)
        {
            _simulatedPreGameScreen = PreGameScreen.LeagueOverlay;
            callbacks = [.. _leagueFillCallbacks];
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<nint, IReadOnlyList<LeagueCardInfo>> cb in callbacks)
        {
            cb(overlayHandle, cards);
        }
    }

    /// <inheritdoc/>
    public bool IsTextInputFocused() { lock (_gate) { return _simulatedTextInputFocused; } }

    /// <inheritdoc/>
    public IDisposable RegisterKeyCallback(Func<KeyEventArgs, bool> onKey)
    {
        ArgumentNullException.ThrowIfNull(onKey);
        lock (_gate) { _keyCallbacks.Add(onKey); }
        return new ActionDisposable(() => { lock (_gate) { _keyCallbacks.Remove(onKey); } });
    }

    /// <inheritdoc/>
    public IDisposable RegisterMouseCallback(Func<MouseEventArgs, bool> onMouse)
    {
        ArgumentNullException.ThrowIfNull(onMouse);
        lock (_gate) { _mouseCallbacks.Add(onMouse); }
        return new ActionDisposable(() => { lock (_gate) { _mouseCallbacks.Remove(onMouse); } });
    }

    /// <inheritdoc/>
    public IDisposable RegisterCharCallback(Func<CharEventArgs, bool> onChar)
    {
        ArgumentNullException.ThrowIfNull(onChar);
        lock (_gate) { _charCallbacks.Add(onChar); }
        return new ActionDisposable(() => { lock (_gate) { _charCallbacks.Remove(onChar); } });
    }

    /// <summary>Simulates a native character (<c>WM_CHAR</c>) event. Returns <c>true</c> if suppressed.</summary>
    public bool SimulateCharEvent(char character, KeyModifiers modifiers = KeyModifiers.None)
    {
        Func<CharEventArgs, bool>[] handlers;
        bool textFocused;
        lock (_gate)
        {
            handlers = [.. _charCallbacks];
            textFocused = _simulatedTextInputFocused;
        }

        var args = new CharEventArgs(character, modifiers, textFocused);
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<CharEventArgs, bool> h in handlers)
        {
            if (h(args))
            {
                args.Handled = true;
            }
        }

        return args.Handled;
    }

    /// <summary>Simulates a native key event through <c>StateStack::OnWindowMessage</c>. Returns <c>true</c> if suppressed.</summary>
    public bool SimulateKeyEvent(int virtualKey, KeyModifiers modifiers, bool isDown, bool isRepeat = false)
    {
        Func<KeyEventArgs, bool>[] handlers;
        bool textFocused;
        lock (_gate)
        {
            handlers = [.. _keyCallbacks];
            textFocused = _simulatedTextInputFocused;
        }

        var args = new KeyEventArgs(virtualKey, modifiers, isDown, isRepeat, textFocused);
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<KeyEventArgs, bool> h in handlers)
        {
            if (h(args))
            {
                args.Handled = true;
            }
        }

        return args.Handled;
    }

    /// <summary>Simulates a native mouse event through <c>StateStack::OnWindowMessage</c>. Returns <c>true</c> if suppressed.</summary>
    public bool SimulateMouseEvent(
        MouseButton button,
        InputEventKind kind,
        int x,
        int y,
        KeyModifiers modifiers = KeyModifiers.None,
        int wheelDelta = 0)
    {
        Func<MouseEventArgs, bool>[] handlers;
        bool textFocused;
        lock (_gate)
        {
            handlers = [.. _mouseCallbacks];
            textFocused = _simulatedTextInputFocused;
        }

        var args = new MouseEventArgs(button, kind, x, y, modifiers, wheelDelta, textFocused);
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<MouseEventArgs, bool> h in handlers)
        {
            if (h(args))
            {
                args.Handled = true;
            }
        }

        return args.Handled;
    }

    /// <inheritdoc/>
    public nint GetHoveredControlHandle() { lock (_gate) { return _simulatedHoveredControlHandle; } }

    /// <inheritdoc/>
    public HoveredItemInfo? GetHoveredItem() { lock (_gate) { return _simulatedHoveredItem; } }

    /// <inheritdoc/>
    public CursorItemInfo? GetCursorItem() { lock (_gate) { return _simulatedCursorItem; } }

    /// <inheritdoc/>
    public IDisposable RegisterCharacterCreatingCallback(Func<string, string, string, string?> onCreating)
    {
        ArgumentNullException.ThrowIfNull(onCreating);
        lock (_gate) { _charCreatingCallbacks.Add(onCreating); }
        return new ActionDisposable(() => { lock (_gate) { _charCreatingCallbacks.Remove(onCreating); } });
    }

    /// <inheritdoc/>
    public IDisposable RegisterCharacterCreatedCallback(Action<string, string, ushort> onCreated)
    {
        ArgumentNullException.ThrowIfNull(onCreated);
        lock (_gate) { _charCreatedCallbacks.Add(onCreated); }
        return new ActionDisposable(() => { lock (_gate) { _charCreatedCallbacks.Remove(onCreated); } });
    }

    /// <summary>Simulates an outgoing <c>C→S 0x12</c> (<c>WriteCreateCharacter_0x12</c>) and returns the final wire <c>S78</c> string.</summary>
    public string SimulateCharacterCreating(string name, string league, string baseStartState)
    {
        Func<string, string, string, string?>[] handlers;
        lock (_gate)
        {
            handlers = [.. _charCreatingCallbacks];
        }

        string current = baseStartState;
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<string, string, string, string?> h in handlers)
        {
            string? next = h(name, league, current);
            if (!string.IsNullOrEmpty(next))
            {
                current = next;
            }
        }

        return current;
    }

    /// <summary>Simulates an incoming <c>S→C 0x13</c> (<c>CreateCharacterState::OnCreateResult</c>).</summary>
    public void SimulateCharacterCreated(string name, string league, ushort resultCode)
    {
        Action<string, string, ushort>[] handlers;
        lock (_gate)
        {
            handlers = [.. _charCreatedCallbacks];
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<string, string, ushort> h in handlers)
        {
            h(name, league, resultCode);
        }
    }

    /// <summary>Gets the simulated native UI control state for a control id under the given window path, or <c>null</c>.</summary>
    public SimulatedNativeUiControl? GetSimulatedNativeUiControl(string virtualPath, string? childId = null)
    {
        string norm = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        lock (_gate)
        {
            if (!_nativeUiWindowsByPath.TryGetValue(norm, out nint root))
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(childId))
            {
                return _nativeUiControls.TryGetValue(root, out var rootCtrl) ? rootCtrl : null;
            }

            foreach (SimulatedNativeUiControl ctrl in _nativeUiControls.Values)
            {
                if (string.Equals(ctrl.Key, childId, StringComparison.OrdinalIgnoreCase) &&
                    IsDescendantOf(ctrl.Handle, root))
                {
                    return ctrl;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Simulates a native PoE 3.29 mouse click on a native button control.
    /// Respects native ancestor visibility (<c>Control::SetVisible</c> clears hit-testing on hidden subtrees).
    /// Returns <c>true</c> if a live click handler was invoked.
    /// </summary>
    public bool SimulateNativeUiClick(nint buttonHandle)
    {
        Action? handler = null;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(buttonHandle, out SimulatedNativeUiControl? ctrl) ||
                ctrl.Destroyed ||
                !ctrl.Enabled ||
                ctrl.ActiveClickHandler is null)
            {
                return false;
            }

            // Native Control::SetVisible blocks clicks on hidden controls and all descendants.
            nint cur = buttonHandle;
            while (cur != nint.Zero && _nativeUiControls.TryGetValue(cur, out SimulatedNativeUiControl? node))
            {
                if (!node.Visible)
                {
                    return false;
                }

                cur = node.ParentHandle;
            }

            handler = ctrl.ActiveClickHandler;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        handler.Invoke();
        return true;
    }

    /// <summary>Simulates native text editing inside a <c>TextBox</c>, firing <c>TextChanged</c>.</summary>
    public bool SimulateNativeUiTextBoxChanged(nint textboxHandle, string newText)
    {
        Action? handler;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(textboxHandle, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed)
            {
                return false;
            }

            ctrl.Text = newText ?? string.Empty;
            handler = ctrl.ActiveTextChangedHandler;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        handler?.Invoke();
        return handler is not null;
    }

    /// <summary>Simulates pressing Enter inside a <c>TextBox</c>, firing <c>Submitted</c>.</summary>
    public bool SimulateNativeUiTextBoxSubmitted(nint textboxHandle)
    {
        Action? handler;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(textboxHandle, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed)
            {
                return false;
            }

            handler = ctrl.ActiveSubmittedHandler;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        handler?.Invoke();
        return handler is not null;
    }

    /// <summary>Simulates toggling a <c>CheckBox</c> natively, firing <c>CheckedChanged</c>.</summary>
    public bool SimulateNativeUiCheckBoxChanged(nint checkboxHandle, bool isChecked)
    {
        Action? handler;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(checkboxHandle, out SimulatedNativeUiControl? ctrl) || ctrl.Destroyed)
            {
                return false;
            }

            ctrl.IsChecked = isChecked;
            handler = ctrl.ActiveCheckedChangedHandler;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        handler?.Invoke();
        return handler is not null;
    }

    private bool IsDescendantOf(nint handle, nint ancestor)
    {
        nint cur = handle;
        while (cur != nint.Zero)
        {
            if (cur == ancestor)
            {
                return true;
            }

            if (!_nativeUiControls.TryGetValue(cur, out SimulatedNativeUiControl? node))
            {
                break;
            }

            cur = node.ParentHandle;
        }

        return false;
    }

    /// <inheritdoc/>
    public int ReadStat(string statKey, int defaultValue)
    {
        lock (_gate)
        {
            return _stats.TryGetValue(statKey, out int val) ? val : defaultValue;
        }
    }

    /// <inheritdoc/>
    public void WriteLocalStat(string statKey, int value)
    {
        lock (_gate)
        {
            _stats[statKey] = value;
        }
    }

    /// <inheritdoc/>
    public void RemoveLocalStat(string statKey)
    {
        lock (_gate)
        {
            _stats.Remove(statKey);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<WorldObjectInfo> GetWorldObjects()
    {
        lock (_gate)
        {
            return [.. _worldObjects.Values];
        }
    }

    /// <inheritdoc/>
    public uint SpawnClientObject(string metadataPath, float x, float y, float z) =>
        SpawnClientObject(metadataPath, x, y, z, rotationRadians: 0f, scale: 1f);

    /// <inheritdoc/>
    public uint SpawnClientObject(string metadataPath, float x, float y, float z, float rotationRadians, float scale)
    {
        lock (_gate)
        {
            uint id = _nextClientObjectId++;
            var components = new Dictionary<string, string>
            {
                ["rotationRadians"] = rotationRadians.ToString(CultureInfo.InvariantCulture),
                ["scale"] = scale.ToString(CultureInfo.InvariantCulture),
            };
            _worldObjects[id] = new WorldObjectInfo(id, metadataPath, x, y, z, true, components);
            _clientObjectTransforms[id] = (rotationRadians, scale);
            _simulatedEntities[id] = new WorldEntitySnapshot(
                EntityId: id,
                EntityHandle: unchecked((nint)(0x7000_0000L + id)),
                Kind: WorldEntityKind.ClientOnly,
                MetadataPath: metadataPath,
                GridX: (int)MathF.Round(x / 10.869565f),
                GridY: (int)MathF.Round(y / 10.869565f),
                Position: new WorldPosition3D(x, y, z));
            return id;
        }
    }

    /// <inheritdoc/>
    public bool RemoveClientObject(uint objectId)
    {
        lock (_gate)
        {
            bool removed = _worldObjects.TryGetValue(objectId, out WorldObjectInfo? info) && info.IsClientOnly && _worldObjects.Remove(objectId);
            if (removed)
            {
                _simulatedEntities.Remove(objectId);
                _clientObjectTransforms.Remove(objectId);
            }

            return removed;
        }
    }

    /// <inheritdoc/>
    public void PlayEffect(uint targetObjectId, string effectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectPath);
        if (effectPath.Trim().EndsWith(".epk", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Effect path '{effectPath}' is not supported: .epk cannot be played directly.", nameof(effectPath));
        }

        lock (_gate)
        {
            _playedEffects.Add((targetObjectId, effectPath));
        }
    }

    private ulong _nextSimulatedEffectHandle = 1;
    private readonly Dictionary<
        ulong,
        (string Path, EffectPlacement Placement,
            Dictionary<string, (float X, float Y, float Z, float W)> Params)>
        _simulatedLiveEffects = [];
    private readonly HashSet<string> _preloadedEffects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(uint EntityId, string BoneName), WorldPosition3D> _simulatedBones = [];
    private Action<uint, uint, string>? _shaderDiagCallback;

    // Same rule as the native shim's Phase5Services::normalize_effect_path + is_effect_asset_path.
    private static bool IsEffectAssetPath(string effectPath)
    {
        string[] segments = effectPath.Trim(' ', '\t', '\r', '\n').Replace('\\', '/').TrimStart('/').Split('/');
        return segments.All(s => s is not ("" or "." or "..")) &&
            segments[^1].Length > ".ao".Length &&
            segments[^1].EndsWith(".ao", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Configures a simulated bone world position for unit tests.</summary>
    public void SetSimulatedBoneWorldPosition(uint entityId, string boneName, WorldPosition3D position)
    {
        lock (_gate) { _simulatedBones[(entityId, boneName)] = position; }
    }

    /// <summary>Returns the count of currently active simulated effect handles.</summary>
    public int ActiveSimulatedEffectCount { get { lock (_gate) { return _simulatedLiveEffects.Count; } } }

    /// <summary>Returns whether <paramref name="effectPath"/> was preloaded.</summary>
    public bool IsEffectPreloaded(string effectPath) { lock (_gate) { return _preloadedEffects.Contains(effectPath); } }

    /// <summary>Triggers the simulated shader diagnostic callback for unit tests.</summary>
    public void SimulateShaderDiagnostic(uint categoryHash, uint level, string message)
    {
        Action<uint, uint, string>? cb;
        lock (_gate) { cb = _shaderDiagCallback; }
        cb?.Invoke(categoryHash, level, message);
    }

    /// <inheritdoc/>
    public EffectHandle PlayEffect(string effectPath, EffectPlacement placement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectPath);
        WorldPosition3D pos = placement.WorldPosition ?? placement.Offset;
        if (!IsEffectAssetPath(effectPath) ||
            !float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z) ||
            !float.IsFinite(placement.RotationRadians) || !float.IsFinite(placement.Scale))
        {
            return EffectHandle.Invalid;
        }

        EffectPlacement normalized = placement.Scale > 0f ? placement : placement with { Scale = 1f };
        lock (_gate)
        {
            ulong h = _nextSimulatedEffectHandle++;
            var p = new Dictionary<string, (float, float, float, float)>(StringComparer.Ordinal);
            _simulatedLiveEffects[h] = (effectPath, normalized, p);
            return new EffectHandle(h);
        }
    }

    /// <inheritdoc/>
    public bool SetEffectTransform(
        EffectHandle effect, WorldPosition3D position, float rotationRadians, float scale = 1f)
    {
        if (!effect.IsValid || !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
            !float.IsFinite(position.Z) || !float.IsFinite(rotationRadians) || !float.IsFinite(scale))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_simulatedLiveEffects.TryGetValue(effect.Value, out var entry)) return false;
            entry.Placement = entry.Placement with
            {
                WorldPosition = position,
                RotationRadians = rotationRadians,
                Scale = scale > 0f ? scale : 1f,
            };
            _simulatedLiveEffects[effect.Value] = entry;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetEffectParameter(
        EffectHandle effect, string name, float x, float y = 0f, float z = 0f, float w = 0f)
    {
        if (!effect.IsValid || string.IsNullOrWhiteSpace(name) ||
            !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_simulatedLiveEffects.TryGetValue(effect.Value, out var entry)) return false;
            entry.Params[name] = (x, y, z, w);
            return true;
        }
    }

    /// <inheritdoc/>
    public void StopEffect(EffectHandle effect, bool letParticlesFinish = true)
    {
        if (!effect.IsValid) return;
        lock (_gate) { _simulatedLiveEffects.Remove(effect.Value); }
    }

    /// <inheritdoc/>
    public bool PreloadEffect(string effectPath)
    {
        if (string.IsNullOrWhiteSpace(effectPath) || !IsEffectAssetPath(effectPath)) return false;
        lock (_gate) { _preloadedEffects.Add(effectPath); return true; }
    }

    /// <inheritdoc/>
    public void SetShaderDiagCallback(Action<uint, uint, string>? callback)
    {
        lock (_gate) { _shaderDiagCallback = callback; }
    }

    private Func<LoadingScreenContext, string?>? _loadingScreenResolver;

    internal Action<Func<LoadingScreenContext, string?>?>? OnSetLoadingScreenResolverForTests { get; set; }

    internal Func<LoadingScreenContext, string?>? CurrentLoadingScreenResolver
    {
        get { lock (_gate) { return _loadingScreenResolver; } }
    }

    /// <inheritdoc/>
    public void SetLoadingScreenResolver(Func<LoadingScreenContext, string?>? resolver)
    {
        OnSetLoadingScreenResolverForTests?.Invoke(resolver);
        lock (_gate) { _loadingScreenResolver = resolver; }
    }

    /// <summary>Simulates a native <c>AreaLoadingState::PickImage</c> callback for unit tests.</summary>
    public string? SimulateLoadingScreenPick(LoadingScreenContext context)
    {
        Func<LoadingScreenContext, string?>? resolver;
        lock (_gate) { resolver = _loadingScreenResolver; }
        return resolver?.Invoke(context);
    }

    /// <inheritdoc/>
    public bool TryGetBoneWorldPosition(uint entityId, string boneName, out WorldPosition3D position)
    {
        lock (_gate) { return _simulatedBones.TryGetValue((entityId, boneName), out position); }
    }

    /// <inheritdoc/>
    public void SetExtendedU32StacksEnabled(bool enabled)
    {
        lock (_gate)
        {
            _simulatedExtendedU32StacksEnabled = enabled;
        }
    }

    /// <inheritdoc/>
    public void SetFormatMillionsEnabled(bool enabled)
    {
        lock (_gate)
        {
            _simulatedFormatMillionsEnabled = enabled;
        }
    }

    /// <inheritdoc/>
    public bool SetEntityStackOverride(uint entityId, uint stackSize)
    {
        if (entityId == 0)
        {
            return false;
        }

        lock (_gate)
        {
            _simulatedEntityStackOverrides[entityId] = stackSize;
            return true;
        }
    }

    /// <inheritdoc/>
    public void SetCompactSocketsEnabled(bool enabled)
    {
        lock (_gate)
        {
            _simulatedCompactSocketsEnabled = enabled;
        }
    }

    // --- Phase 2 (0.4.0) Simulation Helpers & Bridge Implementation ---

    /// <summary>Gets or sets the current simulated area metadata snapshot.</summary>
    public AreaInfo? SimulatedArea
    {
        get { lock (_gate) { return _simulatedArea; } }
        set { lock (_gate) { _simulatedArea = value; } }
    }

    /// <summary>Gets or sets the simulated active item-filter state.</summary>
    public ItemFilterState SimulatedItemFilterState
    {
        get { lock (_gate) { return _simulatedItemFilterState; } }
        set { lock (_gate) { _simulatedItemFilterState = value ?? ItemFilterState.Empty; } }
    }

    /// <summary>Gets the number of times <see cref="ReloadItemFilter"/> was invoked.</summary>
    public int SimulatedFilterReloadCount
    {
        get { lock (_gate) { return _simulatedFilterReloadCount; } }
    }

    /// <summary>Gets or sets the simulated in-game camera state snapshot.</summary>
    public CameraState SimulatedCameraState
    {
        get { lock (_gate) { return _simulatedCameraState; } }
        set
        {
            lock (_gate)
            {
                _simulatedCameraState = value ?? CameraState.Invalid;
                _simulatedZoomOverride = _simulatedCameraState.ZoomOverride;
            }
        }
    }

    /// <summary>Gets the most recent zoom override written to the simulated camera (<c>-1.0f</c> = stock).</summary>
    public float SimulatedZoomOverride
    {
        get { lock (_gate) { return _simulatedZoomOverride; } }
    }

    /// <summary>Gets the chronological history of zoom override values applied to the simulated camera.</summary>
    public IReadOnlyList<float> SimulatedZoomOverrideHistory
    {
        get { lock (_gate) { return [.. _simulatedZoomOverrideHistory]; } }
    }

    /// <summary>Sets (or clears) the simulated local player entity.</summary>
    public void SetSimulatedLocalPlayer(WorldEntitySnapshot? player)
    {
        lock (_gate)
        {
            if (_simulatedLocalPlayerId != 0 && (player is null || player.EntityId != _simulatedLocalPlayerId))
            {
                _simulatedEntities.Remove(_simulatedLocalPlayerId);
            }

            if (player is null)
            {
                _simulatedLocalPlayerId = 0;
                return;
            }

            WorldEntitySnapshot normalized = (player.Kind & WorldEntityKind.Player) != 0
                ? player
                : player with { Kind = player.Kind | WorldEntityKind.Player };
            _simulatedLocalPlayerId = normalized.EntityId;
            _simulatedEntities[normalized.EntityId] = normalized;
        }
    }

    /// <summary>Adds or updates a simulated live world entity.</summary>
    public void AddSimulatedEntity(WorldEntitySnapshot entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        lock (_gate)
        {
            _simulatedEntities[entity.EntityId] = entity;
        }
    }

    /// <summary>Removes a simulated live world entity by id.</summary>
    public bool RemoveSimulatedEntity(uint entityId)
    {
        lock (_gate)
        {
            if (_simulatedLocalPlayerId == entityId)
            {
                _simulatedLocalPlayerId = 0;
            }

            return _simulatedEntities.Remove(entityId);
        }
    }

    /// <summary>Clears all simulated live world entities and entity stats.</summary>
    public void ClearSimulatedEntities()
    {
        lock (_gate)
        {
            _simulatedEntities.Clear();
            _simulatedEntityStats.Clear();
            _simulatedPlayerAllocationKeys.Clear();
            _simulatedWorldItemAllocations.Clear();
            _simulatedEntityLifePools.Clear();
            _simulatedPlayerQuestFlags.Clear();
            _simulatedPlayerLeagueQuestFlags.Clear();
            _simulatedLocalPlayerId = 0;
        }
    }

    /// <summary>Sets a simulated loot allocation key (<c>Player+0x188</c>) for a player entity (<c>entityId == 0</c> targets the local player).</summary>
    public void SetSimulatedPlayerAllocationKey(uint allocationKey, uint entityId = 0)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            _simulatedPlayerAllocationKeys[resolvedId] = allocationKey;
        }
    }

    /// <summary>Sets an explicit simulated <see cref="WorldItemAllocationInfo"/> snapshot for a ground <c>WorldItem</c> entity.</summary>
    public void SetSimulatedWorldItemAllocation(WorldItemAllocationInfo allocation)
    {
        ArgumentNullException.ThrowIfNull(allocation);
        lock (_gate)
        {
            _simulatedWorldItemAllocations[allocation.EntityId] = allocation;
        }
    }

    /// <summary>
    /// Computes and stores a simulated <see cref="WorldItemAllocationInfo"/> snapshot for a ground <c>WorldItem</c>
    /// using retail ownership semantics against the current simulated local player allocation key.
    /// </summary>
    public void SetSimulatedWorldItemAllocation(
        uint entityId,
        uint ownerAllocationKey,
        uint durationMs = 0,
        uint expireTickMs = 0,
        int remainingMs = 0,
        bool isPermanentlyAllocated = false,
        bool isDroppedFresh = false)
    {
        lock (_gate)
        {
            uint localEntityId = ResolveSimulatedStatEntityIdLocked(0);
            uint localKey = _simulatedPlayerAllocationKeys.TryGetValue(localEntityId, out uint k) ? k : 0u;
            int clampedRemaining = ownerAllocationKey != 0 && !isPermanentlyAllocated && remainingMs > 0 ? remainingMs : 0;
            bool active = ownerAllocationKey != 0 && (isPermanentlyAllocated || clampedRemaining > 0);
            bool isToOther = active && localKey != ownerAllocationKey;
            bool isToLocal = active && localKey == ownerAllocationKey;

            _simulatedWorldItemAllocations[entityId] = new WorldItemAllocationInfo(
                EntityId: entityId,
                OwnerAllocationKey: ownerAllocationKey,
                LocalPlayerAllocationKey: localKey,
                DurationMs: durationMs & 0x7FFF_FFFFu,
                ExpireTickMs: expireTickMs,
                RemainingMs: clampedRemaining,
                IsPermanentlyAllocated: isPermanentlyAllocated,
                IsAllocatedToOther: isToOther,
                IsAllocatedToLocal: isToLocal,
                IsDroppedFresh: isDroppedFresh);
        }
    }

    /// <summary>Sets simulated <see cref="EntityLifePoolsSnapshot"/> data for an entity (<c>EntityId == 0</c> targets the local player).</summary>
    public void SetSimulatedEntityLifePools(EntityLifePoolsSnapshot pools)
    {
        ArgumentNullException.ThrowIfNull(pools);
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(pools.EntityId);
            _simulatedEntityLifePools[resolvedId] = resolvedId != pools.EntityId
                ? pools with { EntityId = resolvedId }
                : pools;
        }
    }

    /// <summary>
    /// Builds a <see cref="LifePoolSnapshot"/> whose <see cref="LifePoolSnapshot.TotalReserved"/> and
    /// <see cref="LifePoolSnapshot.UnreservedMax"/> match retail <c>LifePool::GetTotalReserved</c> (<c>0x1401f2340</c>).
    /// </summary>
    public static LifePoolSnapshot CreateSimulatedLifePool(
        int current,
        int maximum,
        int flatReserved = 0,
        int reservedPermyriad = 0,
        float rechargeDelaySeconds = 0f)
    {
        float pctScaled = (float)maximum * (float)reservedPermyriad * 0.0001f;
        int pctReserved = pctScaled > 0f ? (int)MathF.Ceiling(pctScaled) : (int)MathF.Truncate(pctScaled);
        int totalReserved = flatReserved + pctReserved;
        int unreservedMax = Math.Max(0, maximum - totalReserved);
        return new LifePoolSnapshot(
            Current: current,
            Maximum: maximum,
            FlatReserved: flatReserved,
            ReservedPermyriad: reservedPermyriad,
            TotalReserved: totalReserved,
            UnreservedMax: unreservedMax,
            RechargeDelaySeconds: rechargeDelaySeconds);
    }

    /// <summary>Sets or clears a simulated quest flag (<c>Player+0x1b8</c>) or league quest flag (<c>Player+0x1d0</c>).</summary>
    public void SetSimulatedPlayerQuestFlag(uint flagId, bool isSet = true, bool isLeagueFlag = false, uint entityId = 0)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            Dictionary<uint, SortedSet<uint>> map = isLeagueFlag ? _simulatedPlayerLeagueQuestFlags : _simulatedPlayerQuestFlags;
            if (!map.TryGetValue(resolvedId, out SortedSet<uint>? flags))
            {
                if (!isSet)
                {
                    return;
                }

                flags = [];
                map[resolvedId] = flags;
            }

            if (isSet)
            {
                flags.Add(flagId);
            }
            else
            {
                flags.Remove(flagId);
            }
        }
    }

    /// <summary>Replaces all simulated quest flags or league quest flags for a player entity (<c>entityId == 0</c> targets the local player).</summary>
    public void SetSimulatedPlayerQuestFlags(IEnumerable<uint> flagIds, bool isLeagueFlag = false, uint entityId = 0)
    {
        ArgumentNullException.ThrowIfNull(flagIds);
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            Dictionary<uint, SortedSet<uint>> map = isLeagueFlag ? _simulatedPlayerLeagueQuestFlags : _simulatedPlayerQuestFlags;
            map[resolvedId] = [.. flagIds];
        }
    }

    /// <summary>Sets a simulated numeric stat for an entity (<c>entityId == 0</c> targets the local player).</summary>
    public void SetSimulatedEntityStat(uint entityId, int statId, int value) => SetLocalEntityStat(entityId, statId, value);

    /// <summary>Sets the cached simulated item-filter result for a ground world item.</summary>
    public void SetSimulatedWorldItemFilterResult(uint entityId, ItemFilterResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            _simulatedWorldItemFilterResults[entityId] = result;
        }
    }

    /// <summary>Sets the on-demand <see cref="EvaluateItemFilter"/> result for an entity.</summary>
    public void SetSimulatedEvaluatedFilterResult(uint entityId, ItemFilterResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_gate)
        {
            _simulatedEvaluatedFilterResults[entityId] = result;
        }
    }

    /// <summary>Simulates the native area-entered hook firing on the game thread.</summary>
    public void SimulateAreaEntered(AreaInfo area)
    {
        ArgumentNullException.ThrowIfNull(area);
        Action<AreaInfo>[] callbacks;
        lock (_gate)
        {
            _simulatedArea = area;
            callbacks = [.. _areaLifecycleCallbacks.Select(c => c.OnEntered)];
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<AreaInfo> cb in callbacks)
        {
            cb(area);
        }
    }

    /// <summary>Simulates the native area-left hook firing on the game thread.</summary>
    public void SimulateAreaLeft(string? areaId = null)
    {
        string leavingId;
        Action<string>[] callbacks;
        lock (_gate)
        {
            leavingId = areaId ?? _simulatedArea?.AreaId ?? string.Empty;
            if (_simulatedArea is not null &&
                (string.IsNullOrEmpty(leavingId) || string.Equals(_simulatedArea.AreaId, leavingId, StringComparison.Ordinal)))
            {
                _simulatedArea = null;
            }

            callbacks = [.. _areaLifecycleCallbacks.Select(c => c.OnLeft)];
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<string> cb in callbacks)
        {
            cb(leavingId);
        }
    }

    /// <summary>Simulates <c>ItemFilterManager::NotifyLoaded</c> completing on the game thread.</summary>
    public void SimulateItemFilterReloaded(bool succeeded, string statusMessage = "Item Filter loaded successfully.")
    {
        Action<bool, string, ItemFilterState?>[] callbacks;
        ItemFilterState state;
        lock (_gate)
        {
            callbacks = [.. _filterReloadCallbacks];
            state = _simulatedItemFilterState;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<bool, string, ItemFilterState?> cb in callbacks)
        {
            cb(succeeded, statusMessage, state);
        }
    }

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetLocalPlayerEntity()
    {
        lock (_gate)
        {
            return _simulatedLocalPlayerId != 0 && _simulatedEntities.TryGetValue(_simulatedLocalPlayerId, out WorldEntitySnapshot? player)
                ? player
                : null;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<WorldEntitySnapshot> GetWorldEntities(WorldEntityQuery? query = null)
    {
        lock (_gate)
        {
            return [.. _simulatedEntities.Values.OrderBy(e => e.EntityId)];
        }
    }

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetWorldEntity(uint entityId)
    {
        lock (_gate)
        {
            if (entityId == 0 && _simulatedLocalPlayerId != 0)
            {
                entityId = _simulatedLocalPlayerId;
            }

            return _simulatedEntities.TryGetValue(entityId, out WorldEntitySnapshot? entity) ? entity : null;
        }
    }

    /// <inheritdoc/>
    public uint GetPlayerAllocationKey(uint entityId = 0)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            return _simulatedPlayerAllocationKeys.TryGetValue(resolvedId, out uint key) ? key : 0u;
        }
    }

    /// <inheritdoc/>
    public WorldItemAllocationInfo? GetWorldItemAllocation(uint entityId)
    {
        if (entityId == 0)
        {
            return null;
        }

        lock (_gate)
        {
            return _simulatedWorldItemAllocations.TryGetValue(entityId, out WorldItemAllocationInfo? alloc)
                ? alloc
                : null;
        }
    }

    /// <inheritdoc/>
    public EntityLifePoolsSnapshot? GetEntityLifePools(uint entityId = 0)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            return _simulatedEntityLifePools.TryGetValue(resolvedId, out EntityLifePoolsSnapshot? pools)
                ? pools
                : null;
        }
    }

    /// <inheritdoc/>
    public bool HasPlayerQuestFlag(uint flagId, bool isLeagueFlag = false, uint entityId = 0)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            Dictionary<uint, SortedSet<uint>> map = isLeagueFlag ? _simulatedPlayerLeagueQuestFlags : _simulatedPlayerQuestFlags;
            return map.TryGetValue(resolvedId, out SortedSet<uint>? flags) && flags.Contains(flagId);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<uint> GetPlayerQuestFlags(bool isLeagueFlag = false, uint entityId = 0)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            Dictionary<uint, SortedSet<uint>> map = isLeagueFlag ? _simulatedPlayerLeagueQuestFlags : _simulatedPlayerQuestFlags;
            return map.TryGetValue(resolvedId, out SortedSet<uint>? flags) && flags.Count > 0
                ? [.. flags]
                : [];
        }
    }

    /// <inheritdoc/>
    public bool TryReadEntityStat(uint entityId, int statId, out int value)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            if (_simulatedEntityStats.TryGetValue(resolvedId, out Dictionary<int, int>? map) &&
                map.TryGetValue(statId, out value))
            {
                return true;
            }

            value = 0;
            return false;
        }
    }

    /// <inheritdoc/>
    public void SetLocalEntityStat(uint entityId, int statId, int value)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            if (!_simulatedEntityStats.TryGetValue(resolvedId, out Dictionary<int, int>? map))
            {
                map = [];
                _simulatedEntityStats[resolvedId] = map;
            }

            map[statId] = value;
        }
    }

    /// <inheritdoc/>
    public bool TryRemoveLocalEntityStat(uint entityId, int statId)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            if (_simulatedEntityStats.TryGetValue(resolvedId, out Dictionary<int, int>? map))
            {
                map.Remove(statId);
                if (map.Count == 0)
                {
                    _simulatedEntityStats.Remove(resolvedId);
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<int, int> GetAllEntityStats(uint entityId)
    {
        lock (_gate)
        {
            uint resolvedId = ResolveSimulatedStatEntityIdLocked(entityId);
            return _simulatedEntityStats.TryGetValue(resolvedId, out Dictionary<int, int>? map)
                ? new Dictionary<int, int>(map)
                : new Dictionary<int, int>();
        }
    }

    private uint ResolveSimulatedStatEntityIdLocked(uint entityId) =>
        entityId == 0 && _simulatedLocalPlayerId != 0 ? _simulatedLocalPlayerId : entityId;

    /// <inheritdoc/>
    public AreaInfo? GetAreaInfo()
    {
        lock (_gate)
        {
            return _simulatedArea;
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterAreaLifecycleCallback(Action<AreaInfo> onAreaEntered, Action<string> onAreaLeft)
    {
        ArgumentNullException.ThrowIfNull(onAreaEntered);
        ArgumentNullException.ThrowIfNull(onAreaLeft);
        var entry = (onAreaEntered, onAreaLeft);
        lock (_gate)
        {
            _areaLifecycleCallbacks.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _areaLifecycleCallbacks.Remove(entry);
            }
        });
    }

    /// <inheritdoc/>
    public ItemFilterState GetItemFilterState()
    {
        lock (_gate)
        {
            return _simulatedItemFilterState;
        }
    }

    /// <inheritdoc/>
    public bool ReloadItemFilter()
    {
        lock (_gate)
        {
            _simulatedFilterReloadCount++;
            return true;
        }
    }

    /// <inheritdoc/>
    public ItemFilterResult GetWorldItemFilterResult(uint entityId)
    {
        lock (_gate)
        {
            if (_simulatedWorldItemFilterResults.TryGetValue(entityId, out ItemFilterResult? explicitResult))
            {
                return explicitResult;
            }

            if (_simulatedEntities.TryGetValue(entityId, out WorldEntitySnapshot? entity) && entity.IsWorldItem)
            {
                return new ItemFilterResult(
                    Evaluated: true,
                    IsVisible: entity.IsFilterVisible,
                    FontSize: 32,
                    TextRgba: 0xFFFFFFFFu,
                    BorderRgba: 0xFFFFFFFFu,
                    BackgroundRgba: 0xC0000000u,
                    AlertSoundId: -1,
                    MinimapIconShape: -1,
                    MinimapIconColor: -1,
                    MinimapIconSize: -1,
                    BeamColor: -1,
                    BeamTemporary: false);
            }

            return ItemFilterResult.Unevaluated;
        }
    }

    /// <inheritdoc/>
    public ItemFilterResult EvaluateItemFilter(uint entityId)
    {
        lock (_gate)
        {
            if (_simulatedEvaluatedFilterResults.TryGetValue(entityId, out ItemFilterResult? evaluated))
            {
                return evaluated;
            }

            if (_simulatedWorldItemFilterResults.TryGetValue(entityId, out ItemFilterResult? cached))
            {
                return cached;
            }

            return ItemFilterResult.Unevaluated;
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterItemFilterReloadCallback(Action<bool, string, ItemFilterState?> onReloaded)
    {
        ArgumentNullException.ThrowIfNull(onReloaded);
        lock (_gate)
        {
            _filterReloadCallbacks.Add(onReloaded);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _filterReloadCallbacks.Remove(onReloaded);
            }
        });
    }

    /// <inheritdoc/>
    public CameraState GetCameraState()
    {
        Interlocked.Increment(ref _getCameraStateCalls);
        OnBeforeGetCameraState?.Invoke();
        lock (_gate)
        {
            return _simulatedCameraState;
        }
    }

    /// <inheritdoc/>
    public bool TryCameraWorldToScreen(float worldX, float worldY, float worldZ, out float screenX, out float screenY)
    {
        CameraState cam;
        lock (_gate)
        {
            cam = _simulatedCameraState;
        }

        return cam.TryProjectWorldToScreen(worldX, worldY, worldZ, out screenX, out screenY);
    }

    /// <inheritdoc/>
    public void SetCameraZoomOverride(float zoomOverride)
    {
        float normalized = float.IsNaN(zoomOverride) || float.IsInfinity(zoomOverride) || zoomOverride < 0f
            ? -1.0f
            : zoomOverride;
        lock (_gate)
        {
            _simulatedZoomOverride = normalized;
            _simulatedZoomOverrideHistory.Add(normalized);
            _simulatedCameraState = _simulatedCameraState with { ZoomOverride = normalized };
        }
    }

    // ── Phase 4 (ABI 0.5.0): Rich UI Controls, Tooltips, Stash Affinity & Native Extend Simulation ──

    /// <summary>Names of custom GEAL built-ins currently registered on the simulated native bridge.</summary>
    public IReadOnlyCollection<string> RegisteredNativeGealBuiltins
    {
        get { lock (_gate) { return [.. _nativeGealBuiltins.Keys]; } }
    }

    /// <summary>Slot IDs of native rulesets currently registered in simulated <c>rulesets.creator_table</c>.</summary>
    public IReadOnlyCollection<byte> RegisteredNativeRulesetIds
    {
        get { lock (_gate) { return [.. _nativeRulesets.Keys]; } }
    }

    /// <summary>Custom UI control type names currently registered in simulated <c>g_uiControlFactoryMap</c>.</summary>
    public IReadOnlyCollection<string> RegisteredNativeCustomUiControlKinds
    {
        get { lock (_gate) { return [.. _nativeCustomUiKinds.Keys]; } }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiControl(nint parentControl, UiControlKind kind, string? id = null)
    {
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero)
        {
            return nint.Zero;
        }

        lock (_gate)
        {
            if (!_nativeUiControls.ContainsKey(parentControl))
            {
                return nint.Zero;
            }

            nint handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            string key = !string.IsNullOrWhiteSpace(id) ? id.Trim() : $"{kind}_{handle:X}";
            var ctrl = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = parentControl,
                Key = key,
                ControlKind = kind,
                ControlTypeName = kind == UiControlKind.ListBox ? "ControlListBox" : kind.ToString(),
                Visible = true,
                Enabled = true,
            };
            _nativeUiControls[handle] = ctrl;
            _nativeUiChildren[(parentControl, key)] = handle;
            return handle;
        }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiControlByName(nint parentControl, string controlTypeName, string? id = null)
    {
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero || string.IsNullOrWhiteSpace(controlTypeName))
        {
            return nint.Zero;
        }

        string requested = controlTypeName.Trim();
        string shortName = requested;
        int ns = requested.LastIndexOf("::", StringComparison.Ordinal);
        if (ns >= 0)
        {
            shortName = requested[(ns + 2)..];
        }

        bool knownStock = TryMapSimulatedControlKind(shortName, out UiControlKind? kind);
        CustomUiKind? custom = null;
        string typeName = shortName;
        nint handle;
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(parentControl, out SimulatedNativeUiControl? parent) || parent.Destroyed)
            {
                return nint.Zero;
            }

            if (!knownStock)
            {
                if (_nativeCustomUiKinds.TryGetValue(requested, out custom))
                {
                    typeName = requested;
                }
                else if (!_nativeCustomUiKinds.TryGetValue(shortName, out custom))
                {
                    return nint.Zero;
                }
            }

            handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            string key = !string.IsNullOrWhiteSpace(id) ? id.Trim() : $"{typeName}_{handle:X}";
            var ctrl = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = parentControl,
                Key = key,
                ControlKind = knownStock ? kind : null,
                ControlTypeName = typeName,
                Visible = true,
                Enabled = true,
            };
            _nativeUiControls[handle] = ctrl;
            _nativeUiChildren[(parentControl, key)] = handle;
            if (custom is not null)
            {
                _nativeCustomUiInstanceKinds[handle] = (typeName, custom.Identity);
            }
        }

        if (custom is not null)
        {
            using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
            custom.OnCreated(handle);
        }

        return handle;
    }

    private static bool TryMapSimulatedControlKind(string shortName, out UiControlKind? kind)
    {
        switch (shortName.ToLowerInvariant())
        {
            case "frame":
                kind = UiControlKind.Frame;
                return true;
            case "label":
            case "scalabletextlabel":
                kind = UiControlKind.Label;
                return true;
            case "button":
            case "basicbutton":
            case "greenbutton":
            case "imagebutton":
            case "iconlabelbutton":
                kind = UiControlKind.Button;
                return true;
            case "textbox":
                kind = UiControlKind.TextBox;
                return true;
            case "checkbox":
                kind = UiControlKind.CheckBox;
                return true;
            case "picture":
            case "creditspicture":
                kind = UiControlKind.Picture;
                return true;
            case "stacklayout":
                kind = UiControlKind.StackLayout;
                return true;
            case "flowlayout":
                kind = UiControlKind.FlowLayout;
                return true;
            case "scrollableframe":
                kind = UiControlKind.ScrollableFrame;
                return true;
            case "tabcontainer":
                kind = UiControlKind.TabContainer;
                return true;
            case "combobox":
                kind = UiControlKind.ComboBox;
                return true;
            case "controllistbox":
            case "listbox":
                kind = UiControlKind.ListBox;
                return true;
            case "scrollbar":
                kind = UiControlKind.ScrollBar;
                return true;
            case "itempopup":
                kind = UiControlKind.ItemPopup;
                return true;
            case "tooltipbubble":
                kind = UiControlKind.TooltipBubble;
                return true;
            case "worlditemlabel":
                kind = UiControlKind.WorldItemLabel;
                return true;
            case "collapsableframe":
            case "table":
            case "progressbar":
            case "contextmenu":
            case "popup":
            case "videodisplay":
            case "buffdisplay":
            case "clock":
            case "exertedattackdisplay":
            case "experiencebar":
            case "flaskbar":
            case "flaskbar_console":
            case "mapview":
            case "microtransactioncontextmenu":
            case "miniondisplay":
            case "motddisplay":
            case "orb":
            case "pbrpanel":
            case "playershield":
            case "sigildisplay":
            case "skillbinder_console":
            case "skillsbar":
            case "skillsbar_console":
            case "skillslist":
            case "trinitysupporthuddisplay":
            case "tutorialarticle":
            case "unholytrinitysupporthuddisplay":
            case "ancestraltrialrespawntotemhealthdisplay":
            case "skillicon":
                kind = null;
                return true;
            default:
                kind = null;
                return false;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiPictureTexture(nint pictureControl, string texturePath, bool resizeToImage = false)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(pictureControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.TexturePath = texturePath;
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiScrollState(nint scrollableControl, out float offset, out float maxOffset)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(scrollableControl, out SimulatedNativeUiControl? ctrl))
            {
                offset = ctrl.ScrollOffset;
                maxOffset = ctrl.MaxScrollOffset;
                return true;
            }
        }

        offset = 0f;
        maxOffset = 0f;
        return false;
    }

    /// <inheritdoc/>
    public void SetNativeUiScrollOffset(nint scrollableControl, float offset)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(scrollableControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ScrollOffset = ctrl.MaxScrollOffset > 0f
                    ? Math.Clamp(offset, 0f, ctrl.MaxScrollOffset)
                    : Math.Max(0f, offset);
            }
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiScrollRange(nint scrollableControl, float minOffset, float maxOffset)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(scrollableControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.MaxScrollOffset = Math.Max(0f, maxOffset);
                ctrl.ScrollOffset = Math.Clamp(ctrl.ScrollOffset, 0f, ctrl.MaxScrollOffset);
            }
        }
    }

    /// <inheritdoc/>
    public void UpdateNativeUiScrollContentBounds(nint scrollableControl)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(scrollableControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.LayoutUpdateCount++;
            }
        }
    }

    /// <inheritdoc/>
    public nint AddNativeUiTab(nint tabContainerControl, string title, string? iconPath = null, bool hidden = false)
    {
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl))
            {
                return nint.Zero;
            }

            nint pageHandle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            string key = $"tab_page_{ctrl.Tabs.Count}";
            _nativeUiControls[pageHandle] = new SimulatedNativeUiControl
            {
                Handle = pageHandle,
                ParentHandle = tabContainerControl,
                Key = key,
                ControlKind = UiControlKind.Frame,
                Visible = !hidden && ctrl.Tabs.Count == 0,
            };
            ctrl.Tabs.Add((title, pageHandle, hidden));
            if (ctrl.ActiveTabIndex < 0 && !hidden)
            {
                ctrl.ActiveTabIndex = ctrl.Tabs.Count - 1;
            }

            return pageHandle;
        }
    }

    /// <inheritdoc/>
    public void SelectNativeUiTab(nint tabContainerControl, int index)
    {
        Action<int>? handler = null;
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl) &&
                index >= 0 && index < ctrl.Tabs.Count)
            {
                ctrl.ActiveTabIndex = index;
                handler = ctrl.ActiveTabChangedHandler;
            }
        }

        if (handler is not null)
        {
            using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
            handler(index);
        }
    }

    /// <inheritdoc/>
    public void ClearNativeUiTabs(nint tabContainerControl)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.Tabs.Clear();
                ctrl.TabBackgroundColors.Clear();
                ctrl.TabForegroundColors.Clear();
                ctrl.ActiveTabIndex = -1;
            }
        }
    }

    /// <inheritdoc/>
    public bool TrySetNativeUiTabColors(nint tabContainerControl, int index, uint? backgroundColor, uint? foregroundColor)
    {
        lock (_gate)
        {
            if (!_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl) ||
                index < 0 || index >= ctrl.Tabs.Count || (!backgroundColor.HasValue && !foregroundColor.HasValue))
            {
                return false;
            }

            if (backgroundColor.HasValue)
            {
                ctrl.TabBackgroundColors[index] = backgroundColor.Value;
            }

            if (foregroundColor.HasValue)
            {
                ctrl.TabForegroundColors[index] = foregroundColor.Value;
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiTabState(nint tabContainerControl, out int count, out int activeIndex)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl))
            {
                count = ctrl.Tabs.Count;
                activeIndex = ctrl.ActiveTabIndex;
                return true;
            }
        }

        count = 0;
        activeIndex = -1;
        return false;
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiTabChanged(nint tabContainerControl, Action<int> onChanged)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ActiveTabChangedHandler = onChanged;
                ctrl.NativeSubscribeCount++;
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(tabContainerControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveTabChangedHandler, onChanged))
                {
                    ctrl.ActiveTabChangedHandler = null;
                }
            }
        });
    }

    /// <inheritdoc/>
    public int AddNativeUiComboBoxItem(nint comboBoxControl, string text, bool enabled = true, uint tag = 0)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                int idx = ctrl.ComboItems.Count;
                ctrl.ComboItems.Add((text, enabled, tag));
                return idx;
            }
        }

        return -1;
    }

    /// <inheritdoc/>
    public void ClearNativeUiComboBoxItems(nint comboBoxControl)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ComboItems.Clear();
                ctrl.SelectedIndex = -1;
            }
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiComboBoxSelectedIndex(nint comboBoxControl, int index)
    {
        Action<int>? handler = null;
        bool updated = false;
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl) &&
                index >= 0 && index < ctrl.ComboItems.Count)
            {
                ctrl.SelectedIndex = index;
                handler = ctrl.ActiveComboSelectionChangedHandler;
                updated = true;
            }
        }

        if (updated && handler is not null)
        {
            using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
            handler(index);
        }

        return updated;
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiComboBoxState(nint comboBoxControl, out int count, out int selectedIndex, out string? selectedText)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                count = ctrl.ComboItems.Count;
                selectedIndex = ctrl.SelectedIndex;
                selectedText = selectedIndex >= 0 && selectedIndex < ctrl.ComboItems.Count
                    ? ctrl.ComboItems[selectedIndex].Text
                    : null;
                return true;
            }
        }

        count = 0;
        selectedIndex = -1;
        selectedText = null;
        return false;
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiComboBoxOpen(nint comboBoxControl, out bool open)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                open = ctrl.ComboDropDownOpen;
                return true;
            }
        }

        open = false;
        return false;
    }

    /// <inheritdoc/>
    public bool TryCloseNativeUiComboBoxDropDown(nint comboBoxControl)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl) && ctrl.ComboDropDownOpen)
            {
                ctrl.ComboDropDownOpen = false;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiComboBoxDropHeight(nint comboBoxControl, out int height)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                height = ctrl.ComboDropHeight;
                return true;
            }
        }

        height = 0;
        return false;
    }

    /// <inheritdoc/>
    public bool TrySetNativeUiComboBoxDropHeight(nint comboBoxControl, int height)
    {
        lock (_gate)
        {
            if (height > 0 && _nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ComboDropHeight = height;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiComboBoxSelectionChanged(nint comboBoxControl, Action<int> onChanged)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ActiveComboSelectionChangedHandler = onChanged;
                ctrl.NativeSubscribeCount++;
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(comboBoxControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveComboSelectionChangedHandler, onChanged))
                {
                    ctrl.ActiveComboSelectionChangedHandler = null;
                }
            }
        });
    }

    /// <inheritdoc/>
    public bool InsertNativeUiListBoxItem(nint listBoxControl, int index, nint childControl, ulong userData = 0)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                int clamped = Math.Clamp(index, 0, ctrl.ListBoxItems.Count);
                ctrl.ListBoxItems.Insert(clamped, (childControl, userData));
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public void ClearNativeUiListBoxItems(nint listBoxControl)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ListBoxItems.Clear();
                ctrl.SelectedIndex = -1;
            }
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiListBoxSelectedIndex(nint listBoxControl, int index)
    {
        Action<int>? handler = null;
        bool updated = false;
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl) &&
                index >= 0 && index < ctrl.ListBoxItems.Count)
            {
                ctrl.SelectedIndex = index;
                handler = ctrl.ActiveListBoxSelectionChangedHandler;
                updated = true;
            }
        }

        if (updated && handler is not null)
        {
            using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
            handler(index);
        }

        return updated;
    }

    /// <inheritdoc/>
    public void ClearNativeUiListBoxSelection(nint listBoxControl)
    {
        Action<int>? handler = null;
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.SelectedIndex = -1;
                handler = ctrl.ActiveListBoxSelectionChangedHandler;
            }
        }

        if (handler is not null)
        {
            using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
            handler(-1);
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiListBoxState(nint listBoxControl, out int count, out int selectedIndex)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                count = ctrl.ListBoxItems.Count;
                selectedIndex = ctrl.SelectedIndex;
                return true;
            }
        }

        count = 0;
        selectedIndex = -1;
        return false;
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiListBoxSelectionChanged(nint listBoxControl, Action<int> onChanged)
    {
        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.ActiveListBoxSelectionChangedHandler = onChanged;
                ctrl.NativeSubscribeCount++;
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_nativeUiControls.TryGetValue(listBoxControl, out SimulatedNativeUiControl? ctrl) &&
                    ReferenceEquals(ctrl.ActiveListBoxSelectionChangedHandler, onChanged))
                {
                    ctrl.ActiveListBoxSelectionChangedHandler = null;
                }
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterItemTooltipBuildCallback(Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            _tooltipAugmentCallbacks.Add(callback);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _tooltipAugmentCallbacks.Remove(callback);
            }
        });
    }

    /// <summary>Simulates native <c>ui.item_popup_rebuild</c> firing on the game thread and returns all augmented sections.</summary>
    public IReadOnlyList<TooltipSection> SimulateItemTooltipBuild(HoveredItemInfo item, bool isAltHeld = false, nint popupHandle = 0)
    {
        ArgumentNullException.ThrowIfNull(item);
        Func<ItemTooltipContext, IReadOnlyList<TooltipSection>>[] callbacks;
        lock (_gate)
        {
            callbacks = [.. _tooltipAugmentCallbacks];
        }

        var ctx = new ItemTooltipContext(item, isAltHeld, popupHandle);
        var sections = new List<TooltipSection>();
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> cb in callbacks)
        {
            IReadOnlyList<TooltipSection>? result = cb(ctx);
            if (result is not null)
            {
                sections.AddRange(result);
            }
        }

        return sections;
    }

    /// <summary>Number of times <see cref="InvalidateHoveredItemTooltip"/> triggered a simulated rebuild.</summary>
    public int HoveredTooltipInvalidationCount
    {
        get { lock (_gate) { return _hoveredTooltipInvalidationCount; } }
    }

    /// <summary>Most recent sections produced when <see cref="InvalidateHoveredItemTooltip"/> rebuilt the simulated hovered item.</summary>
    public IReadOnlyList<TooltipSection>? LastInvalidatedTooltipSections
    {
        get { lock (_gate) { return _lastInvalidatedTooltipSections; } }
    }

    /// <inheritdoc/>
    public bool InvalidateHoveredItemTooltip()
    {
        HoveredItemInfo? hovered;
        lock (_gate)
        {
            hovered = _simulatedHoveredItem;
            if (hovered is null)
            {
                return false;
            }

            _hoveredTooltipInvalidationCount++;
        }

        IReadOnlyList<TooltipSection> rebuilt = SimulateItemTooltipBuild(hovered);
        lock (_gate)
        {
            _lastInvalidatedTooltipSections = rebuilt;
        }

        return true;
    }

    /// <inheritdoc/>
    public IDisposable RegisterStashAffinityRouteCallback(Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            _affinityRouteCallbacks.Add(callback);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _affinityRouteCallbacks.Remove(callback);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterStashAffinityBitsetCallback(Func<StashAffinityItemContext, uint> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            _affinityBitsetCallbacks.Add(callback);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _affinityBitsetCallbacks.Remove(callback);
            }
        });
    }

    /// <summary>Simulates native <c>ui.stash_get_affinity_targets</c> (<c>0xa83460</c>) firing on the game thread.</summary>
    public IReadOnlyList<StashAffinityRoute> SimulateStashAffinityRoute(StashAffinityItemContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>>[] callbacks;
        lock (_gate)
        {
            callbacks = [.. _affinityRouteCallbacks];
        }

        var routes = new List<StashAffinityRoute>();
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>> cb in callbacks)
        {
            IReadOnlyList<StashAffinityRoute>? matched = cb(context);
            if (matched is not null)
            {
                routes.AddRange(matched);
            }
        }

        return routes;
    }

    /// <summary>Simulates native <c>items.compute_affinity_bitset</c> (<c>0x1589b20</c>) firing on the game thread.</summary>
    public uint SimulateStashAffinityBitset(StashAffinityItemContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Func<StashAffinityItemContext, uint>[] callbacks;
        lock (_gate)
        {
            callbacks = [.. _affinityBitsetCallbacks];
        }

        uint mask = 0u;
        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Func<StashAffinityItemContext, uint> cb in callbacks)
        {
            mask |= cb(context);
        }

        return mask & 0x003FFFFFu;
    }

    /// <inheritdoc/>
    public IDisposable RegisterNativeGealBuiltin(string name, bool hasReturnValue, Func<uint, GealArguments, GealValue> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        string trimmed = name.Trim();
        lock (_gate)
        {
            _nativeGealBuiltins[trimmed] = (hasReturnValue, handler);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _nativeGealBuiltins.Remove(trimmed);
            }
        });
    }

    /// <summary>Simulates a <c>.ot</c> script invoking a natively registered custom GEAL built-in on the game thread.</summary>
    public GealInvocationResult SimulateNativeGealBuiltinCall(string name, uint objectId, params GealValue[] args)
    {
        (bool HasReturnValue, Func<uint, GealArguments, GealValue> Handler) entry;
        lock (_gate)
        {
            if (!_nativeGealBuiltins.TryGetValue(name, out entry))
            {
                return new GealInvocationResult(false, GealValue.Null, $"Native GEAL built-in '{name}' is not registered.");
            }
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        GealValue val = entry.Handler(objectId, new GealArguments(args));
        return new GealInvocationResult(true, entry.HasReturnValue ? val : GealValue.Null);
    }

    /// <inheritdoc/>
    public IDisposable RegisterNativeRuleset(
        byte rulesetId,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft)
    {
        if (!IRulesetRegistry.IsNativeSlotFree(rulesetId))
        {
            throw new InvalidOperationException($"Simulated native ruleset slot 0x{rulesetId:X2} is occupied by a stock 3.29.3d ruleset.");
        }

        lock (_gate)
        {
            if (_nativeRulesets.ContainsKey(rulesetId))
            {
                throw new InvalidOperationException($"Simulated native ruleset slot 0x{rulesetId:X2} is already registered.");
            }

            _nativeRulesets[rulesetId] = (onAreaEntered, onRulesetUpdate, onFrame, onAreaLeft);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _nativeRulesets.Remove(rulesetId);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterNativeCustomUiControlKind(
        string controlTypeName,
        Action<nint> onCreated,
        Action<nint, string, string> onPropertyChanged,
        Action<nint> onDestroyed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controlTypeName);
        string trimmed = controlTypeName.Trim();
        var registration = new CustomUiKind(onCreated, onPropertyChanged, onDestroyed);
        lock (_gate)
        {
            _nativeCustomUiKinds[trimmed] = registration;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                // An earlier runtime may release its subscription after its successor registers.
                if (ReferenceEquals(_nativeCustomUiKinds.GetValueOrDefault(trimmed), registration))
                    _nativeCustomUiKinds.Remove(trimmed);
            }
        });
    }

    /// <summary>Simulates native <c>ui.parser_create_control</c> creating a custom control kind instance.</summary>
    public nint SimulateNativeCustomControlCreated(string controlTypeName, string? id = null)
    {
        Action<nint>? onCreated;
        nint handle;
        lock (_gate)
        {
            if (!_nativeCustomUiKinds.TryGetValue(controlTypeName, out var entry))
            {
                return nint.Zero;
            }

            onCreated = entry.OnCreated;
            handle = (nint)Interlocked.Increment(ref _nextNativeUiHandle);
            _nativeUiControls[handle] = new SimulatedNativeUiControl
            {
                Handle = handle,
                ParentHandle = _simulatedUiRootHandle,
                Key = id ?? $"{controlTypeName}_{handle:X}",
                Visible = true,
            };
            _nativeCustomUiInstanceKinds[handle] = (controlTypeName, entry.Identity);
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        onCreated(handle);
        return handle;
    }

    /// <summary>Simulates native <c>ui.parser_parse_property</c> dispatching a custom property assignment.</summary>
    public bool SimulateNativeCustomControlProperty(nint handle, string key, string value)
    {
        Action<nint, string, string>? onProp = null;
        lock (_gate)
        {
            if (_nativeCustomUiInstanceKinds.TryGetValue(handle, out var kind) &&
                _nativeCustomUiKinds.TryGetValue(kind.Name, out var entry) && entry.Identity == kind.Identity)
            {
                onProp = entry.OnProperty;
            }
        }

        if (onProp is null)
        {
            return false;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        onProp(handle, key, value);
        return true;
    }

    /// <summary>Simulates native <c>ui.control_release_or_destroy</c> destroying a custom control instance.</summary>
    public bool SimulateNativeCustomControlDestroyed(nint handle)
    {
        Action<nint>? onDestroyed = null;
        lock (_gate)
        {
            if (_nativeCustomUiInstanceKinds.Remove(handle, out var kind) &&
                _nativeCustomUiKinds.TryGetValue(kind.Name, out var entry) && entry.Identity == kind.Identity)
            {
                onDestroyed = entry.OnDestroyed;
            }

            if (_nativeUiControls.TryGetValue(handle, out SimulatedNativeUiControl? ctrl))
            {
                ctrl.Destroyed = true;
            }
        }

        if (onDestroyed is null)
        {
            return false;
        }

        using var _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        onDestroyed(handle);
        return true;
    }

    /// <inheritdoc/>
    public unsafe void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
        }
        StopActionEvents();
        lock (_actionGate) { _aliases.Clear(); _adapters.Clear(); _projectiles.Clear(); _animations.Clear(); }
        lock (_gate)
        {
            ClearSimAtlasClusterStateLocked();
            foreach (nint ptr in _allocatedBuffers)
            {
                if (ptr != nint.Zero)
                {
                    NativeMemory.Free((void*)ptr);
                }
            }

            _allocatedBuffers.Clear();
            _allocatedBufferRanges.Clear();
            foreach (nint ptr in _simGameAllocs.Keys)
            {
                if (ptr != nint.Zero)
                {
                    NativeMemory.AlignedFree((void*)ptr);
                }
            }

            _simGameAllocs.Clear();
            _simAtlasWidgets.Clear();
            _simAtlasWidgetClickCallback = null;
            _loadingScreenResolver = null;
        }
    }

    private static bool MatchesWildcardHex(string actualHex, string expectedHex)
    {
        string a = actualHex.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        string e = expectedHex.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (a.Length < e.Length)
        {
            return false;
        }

        for (int i = 0; i < e.Length; i += 2)
        {
            if (e[i] == '?' && e[i + 1] == '?')
            {
                continue;
            }

            if (a[i] != e[i] || a[i + 1] != e[i + 1])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Built-in ground-truth verified 3.29 symbol subset matching <c>3.29.3d.json</c> (build 328228)
    /// and <c>3.29.3c.json</c> (build 327984).
    /// </summary>
    public static IReadOnlyList<AddressEntry> CreateDefaultSymbols(ClientBuildId build)
    {
        bool is3c = build == ClientBuildId.Build3293c;
        string liveStatus = is3c ? "static_verified" : "live_verified";
        const string staticStatus = "static_verified";

        return
        [
            new("frame.state_stack_pass_a_hook", 0x1528FBFul, "frame", liveStatus, "488b5d284883eb10", SourceDoc: "spikes/agent.js"),
            new("ui.control_load", 0x18B08D0ul, "ui", liveStatus, "48895c240848897c241055488dac24b0feffff", SourceDoc: "spikes/agent.js"),
            new("ui.set_visible", 0x18B0A30ul, "ui", liveStatus, "40534883ec20488b", SourceDoc: "spikes/agent.js"),
            new("ui.find_child", 0x18B6420ul, "ui", liveStatus, "48896c2418488974", SourceDoc: "spikes/agent.js"),
            new("ui.vtable_frame", is3c ? 0x30335B8ul : 0x3033598ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.vtable_label", is3c ? 0x34AE3A0ul : 0x34AE300ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.vtable_button", is3c ? 0x34B0F28ul : 0x34B0E88ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.vtable_textbox", is3c ? 0x30321C0ul : 0x30321A0ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.vtable_checkbox", is3c ? 0x34AFF38ul : 0x34AFE98ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.vtable_stack_layout", is3c ? 0x3051FA0ul : 0x3051F80ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.vtable_picture", is3c ? 0x30418D0ul : 0x30418B0ul, "ui", liveStatus, SourceDoc: "07-spike-results.md", Kind: "vtable"),
            new("ui.control_set_position", 0x18B1080ul, "ui", staticStatus, "48895c240848896c2410488974241857", SourceDoc: "Game.exe 3.29.3d"),
            new("ui.control_set_size", 0x1906A30ul, "ui", staticStatus, "4883ec380f2e89680200004c8bc97509", SourceDoc: "Game.exe 3.29.3d"),
            new("ui.control_get_abs_pos", 0x18B1250ul, "ui", staticStatus, "405356574883ec20488bb9e001000048", SourceDoc: "Game.exe 3.29.3d"),
            new("ui.control_detach", 0x18B5A00ul, "ui", staticStatus, "4883ec384885c90f84cf0000004c8b89", SourceDoc: "Game.exe 3.29.3d"),
            new("ui.children_remove_at", 0x18B6720ul, "ui", staticStatus, "48895c240848896c2410488974241857", SourceDoc: "Game.exe 3.29.3d"),
            new("ui.event_list_get_ctrl", 0x055AE30ul, "ui", staticStatus, "48895c24184889742420488954241055", SourceDoc: "Game.exe 3.29.3d"),
            new("files.read_whole_file", 0x0E564D0ul, "files", staticStatus, "48895c241848895424105556574156", SourceDoc: "08-deep-analysis.md §1"),
            new("files.text_stream_open", 0x21D5B50ul, "files", liveStatus, "48895c241048896c", SourceDoc: "spikes/agent.js"),
            new("files.hot_reload_invalidate_ext", 0x1010560ul, "files", staticStatus, "488bc44889581048", SourceDoc: "10-verification.md §2"),
            new("files.hot_reload_all", 0x1011270ul, "files", staticStatus, "48895c2410488974", SourceDoc: "10-verification.md §2"),
            new("files.hash_to_wstring_view", 0x0E40AF0ul, "files", staticStatus, "48895c24184889742420574883ec30", SourceDoc: "Game.exe 3.29.3d"),
            new("files.hash_and_register_path", 0x0E40A90ul, "files", staticStatus, "48895c2408574883ec3048837a0800", SourceDoc: "Game.exe 3.29.3d"),
            new("files.filesystem_holder_get", 0x0E571D0ul, "files", staticStatus, "48895c2410574883ec3033db65488b04", SourceDoc: "Game.exe 3.29.3d"),
            new("files.hot_reload_singleton", 0x10062A0ul, "files", staticStatus, "4883ec2865488b042558000000b91000", SourceDoc: "Game.exe 3.29.3d"),
            new("geal.interpreter", 0x1DF0D70ul, "geal", staticStatus, "488bc44c8948204c", SourceDoc: "08-deep-analysis.md §4"),
            new("rulesets.create", 0x15A6800ul, "rulesets", staticStatus, "48895c2408555657", SourceDoc: "10-verification.md §3"),
            new("rulesets.s2c_0x2c9_filter", 0x15A6B50ul, "rulesets", staticStatus, "48895c24085556574154415541564157", SourceDoc: "10-verification.md §3"),
            new("rulesets.c2s_0x2ca_writer", 0x1FA7C10ul, "rulesets", staticStatus, "48895c2410574883", SourceDoc: "10-verification.md §3"),
            new("rulesets.creator_table", 0x475DC70ul, "rulesets", staticStatus, SourceDoc: "10-verification.md §3", Kind: "data"),
            new("geal.builtin_factory_table", 0x45C50F8ul, "geal", staticStatus, SourceDoc: "12-ceiling.md §4", Kind: "data"),
            new("allocator.alloc", 0x2C8CF60ul, "allocator", liveStatus, "48895c2408488974", SourceDoc: "08-deep-analysis.md §6"),
            new("allocator.free", 0x2C8CA30ul, "allocator", staticStatus, "4c8bd14c8d49ff49", SourceDoc: "08-deep-analysis.md §6"),
            new("runtime.wstring_assign", 0x0144010ul, "runtime", liveStatus, "48895c241048896c", SourceDoc: "spikes/agent.js"),
            new("runtime.wstring_destroy", 0x0134500ul, "runtime", staticStatus, "40534883ec20488b5118488bd94883fa", SourceDoc: "Game.exe 3.29.3c and 3.29.3d"),
            new("runtime.string_destroy", 0x0134810ul, "runtime", staticStatus, "40534883ec20488b5118488bd94883fa", SourceDoc: "Game.exe 3.29.3d"),
            new("runtime.deadlock_detector", 0x0E3ED10ul, "runtime", staticStatus, "4055535657415441", SourceDoc: "10-verification.md §6"),
            new("runtime.cxx_throw_exception", 0x2CE6A40ul, "runtime", liveStatus, "48895c2418488974", SourceDoc: "spikes/agent.js"),
            new("network.chat_panel_listener", 0x017A270ul, "network", liveStatus, "48895c2408488974241855574156", SourceDoc: "spikes/agent.js"),
            new("network.register_handler_group", 0x29A7710ul, "network", staticStatus, "48895c2410574883", SourceDoc: "08-deep-analysis.md §2"),
            new("network.stream_reader", 0x0DF9ED0ul, "network", staticStatus, "48895c240848896c2410488974241857", SourceDoc: "Game.exe 3.29.3d"),
            new("audio.submit_request", 0x0FF86E0ul, "audio", staticStatus, "48895c2410555657", SourceDoc: "08-deep-analysis.md §6"),
            new("stats.set_local", 0x24D65C0ul, "stats", staticStatus, "48895c241848896c", SourceDoc: "08-deep-analysis.md §6"),
            new("stats.read", 0x24D6510ul, "stats", staticStatus, "4c8b99f800000044", SourceDoc: "08-deep-analysis.md §6"),
            new("world.create_client_object", 0x1EC47E0ul, "world", staticStatus, "48895c241848894c", SourceDoc: "08-deep-analysis.md §5"),
        ];
    }

    internal static bool TryParseHexUInt64(string? hex, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        string trimmed = hex.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..];
        }

        return ulong.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    // ── Phase 7 (ABI 0.8.0 / SDK 1.5.0): Simulated Dear ImGui overlay backend ──────────────────
    private OverlayState _simOverlayState = new(
        OverlayBackend.Dx12, IsInitialized: true, IsVisible: false,
        WantCaptureMouse: false, WantCaptureKeyboard: false, WantTextInput: false,
        HasFailed: false, HasModalAlerts: false, DisplayWidth: 1600, DisplayHeight: 900,
        EffectiveScale: 1.0f, Fps: 60.0f, FrameMs: 16.67f, TextureCount: 0,
        RenderedFrames: 0, WindowHandle: 0x1000, DroppedEvents: 0);
    private OverlayConfig _simOverlayConfig = new();
    private byte[] _simLastOverlayFrame = [];
    private readonly List<byte> _simOverlayEvents = [];
    private readonly Dictionary<uint, (uint Width, uint Height, byte[] Rgba)> _simOverlayTextures = [];
    private int _simMaxTextureCount = 2048;
    private int _simMaxFontCount = 256;
    private readonly List<(ulong Seq, string Line)> _simNativeLogs = [];
    private ulong _simShotSeq;
    private (uint W, uint H, byte[] Rgba)? _simNextShot;

    /// <summary>Last <c>LOV1</c> binary frame submitted by <see cref="Services.OverlayService"/>.</summary>
    public byte[] LastSubmittedOverlayFrame { get { lock (_gate) return [.. _simLastOverlayFrame]; } }

    /// <summary>Active simulated overlay configuration.</summary>
    public OverlayConfig SimulatedOverlayConfig { get { lock (_gate) return _simOverlayConfig; } }

    /// <summary>Count of uploaded simulated overlay textures.</summary>
    public int SimulatedOverlayTextureCount { get { lock (_gate) return _simOverlayTextures.Count; } }

    /// <summary>Last synthetic input recorded via <see cref="OverlaySendInput"/>.</summary>
    public (OverlaySyntheticInputKind Kind, uint Code, int X, int Y, int Delta)? LastSimulatedOverlayInput { get; private set; }

    /// <summary>Last window mode recorded via <see cref="OverlaySetWindowMode"/>.</summary>
    public (OverlayWindowMode Mode, int Width, int Height)? LastSimulatedWindowMode { get; private set; }

    /// <summary>Result <see cref="OverlaySetWindowMode"/> returns (default true).</summary>
    public bool SimulatedWindowModeResult { get; set; } = true;

    /// <summary>Enqueues raw binary event record(s) to be returned by the next <see cref="OverlayPollEvents"/>.</summary>
    public void EnqueueSimulatedOverlayEvents(ReadOnlySpan<byte> eventBytes)
    {
        lock (_gate) { _simOverlayEvents.AddRange(eventBytes); }
    }

    /// <summary>Configures the RGBA32 buffer returned by the next simulated screenshot capture.</summary>
    public void SetSimulatedOverlayScreenshot(uint width, uint height, byte[] rgba)
    {
        lock (_gate) { _simNextShot = (width, height, rgba); }
    }

    /// <summary>Appends a simulated native shim log line returned by <see cref="OverlayReadLogs"/>.</summary>
    public void AppendSimulatedNativeLog(string line)
    {
        lock (_gate) { _simNativeLogs.Add(((ulong)_simNativeLogs.Count + 1ul, line)); }
    }

    /// <inheritdoc/>
    public OverlayState OverlayGetState() { lock (_gate) return _simOverlayState; }

    /// <summary>Updates the simulated overlay state snapshot (used by tests).</summary>
    public void SetSimulatedOverlayState(OverlayState state) { lock (_gate) _simOverlayState = state; }

    /// <inheritdoc/>
    public void OverlaySetVisible(bool visible)
    {
        lock (_gate)
        {
            if (_simOverlayState.IsVisible != visible)
            {
                _simOverlayState = _simOverlayState with { IsVisible = visible };
                // Emit VisibilityChanged (0x0C), payload len 1, widget 0, value.
                _simOverlayEvents.AddRange([0x0C, 0, 1, 0, 0, 0, 0, 0, visible ? (byte)1 : (byte)0]);
            }
        }
    }

    /// <inheritdoc/>
    public void OverlaySetConfig(OverlayConfig config)
    {
        lock (_gate)
        {
            _simOverlayConfig = config;
            float eff = config.ScaleOverride > 0f ? Math.Clamp(config.ScaleOverride, 0.5f, 4.0f) : 1.0f;
            _simOverlayState = _simOverlayState with { EffectiveScale = eff, HasModalAlerts = config.HasModalAlerts };
        }
    }

    /// <inheritdoc/>
    public bool OverlaySubmitFrame(ReadOnlySpan<byte> commandBytes, ulong frameSequence)
    {
        if (commandBytes.Length > 16 * 1024 * 1024)
        {
            return false;
        }

        lock (_gate)
        {
            _simLastOverlayFrame = commandBytes.ToArray();
            _simOverlayState = _simOverlayState with { RenderedFrames = _simOverlayState.RenderedFrames + 1ul };
        }

        return true;
    }

    /// <inheritdoc/>
    public int OverlayPollEvents(ref byte[] buffer)
    {
        lock (_gate)
        {
            int count = _simOverlayEvents.Count;
            if (count == 0) return 0;
            if (buffer.Length < count) buffer = new byte[count];
            _simOverlayEvents.CopyTo(buffer);
            _simOverlayEvents.Clear();
            return count;
        }
    }

    /// <inheritdoc/>
    public int OverlayMaxTextureCount { get { lock (_gate) return _simMaxTextureCount; } }

    /// <inheritdoc/>
    public int OverlayMaxFontCount { get { lock (_gate) return _simMaxFontCount; } }

    /// <summary>Overrides the simulated overlay dynamic texture limit (used by tests).</summary>
    public void SetSimulatedOverlayTextureLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate) { _simMaxTextureCount = limit; }
    }

    /// <summary>Overrides the simulated overlay custom font limit (used by tests).</summary>
    public void SetSimulatedOverlayFontLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        lock (_gate) { _simMaxFontCount = limit; }
    }

    /// <summary>Queues a structured <c>LOV1</c> inbound overlay event record for tests.</summary>
    public void InjectSimulatedOverlayEvent(byte kind, byte flags, uint widgetId, ReadOnlySpan<byte> payload = default)
    {
        byte[] rec = new byte[8 + payload.Length];
        rec[0] = kind;
        rec[1] = flags;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(2, 2), (ushort)payload.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(4, 4), widgetId);
        payload.CopyTo(rec.AsSpan(8));
        lock (_gate) { _simOverlayEvents.AddRange(rec); }
    }

    internal Action<uint>? OnSimulatedOverlayUpload { get; set; }
    internal int SimulatedOverlayDestroyCalls { get; private set; }

    /// <inheritdoc/>
    public bool OverlayUploadTexture(uint textureId, uint width, uint height, ReadOnlySpan<byte> rgba32)
    {
        OnSimulatedOverlayUpload?.Invoke(textureId);
        lock (_gate)
        {
            if (!_simOverlayTextures.ContainsKey(textureId) && _simOverlayTextures.Count >= _simMaxTextureCount)
            {
                return false;
            }

            _simOverlayTextures[textureId] = (width, height, rgba32.ToArray());
            _simOverlayState = _simOverlayState with { TextureCount = (uint)_simOverlayTextures.Count };
            return true;
        }
    }

    /// <inheritdoc/>
    public void OverlayDestroyTexture(uint textureId)
    {
        lock (_gate)
        {
            SimulatedOverlayDestroyCalls++;
            _simOverlayTextures.Remove(textureId);
            _simOverlayState = _simOverlayState with { TextureCount = (uint)_simOverlayTextures.Count };
        }
    }

    /// <inheritdoc/>
    public bool OverlayRequestScreenshot(bool includeOverlay, out ulong requestId)
    {
        lock (_gate)
        {
            requestId = ++_simShotSeq;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool OverlayTryReadScreenshot(ulong requestId, out uint width, out uint height, out byte[]? rgba)
    {
        lock (_gate)
        {
            if (_simNextShot is { } s)
            {
                width = s.W; height = s.H; rgba = s.Rgba;
                return true;
            }
            width = 0; height = 0; rgba = null;
            return true;
        }
    }

    /// <inheritdoc/>
    public string? OverlayReadLogs(ref ulong sinceSeq)
    {
        lock (_gate)
        {
            var sb = new System.Text.StringBuilder();
            ulong max = sinceSeq;
            foreach ((ulong seq, string line) in _simNativeLogs)
            {
                if (seq <= sinceSeq) continue;
                sb.AppendLine(line);
                max = seq;
            }
            sinceSeq = max;
            return sb.Length > 0 ? sb.ToString() : null;
        }
    }

    /// <inheritdoc/>
    public bool OverlaySetWindowMode(OverlayWindowMode mode, int width, int height)
    {
        LastSimulatedWindowMode = (mode, width, height);
        return SimulatedWindowModeResult;
    }

    /// <inheritdoc/>
    public bool OverlaySendInput(OverlaySyntheticInputKind kind, uint code, int x, int y, int delta)
    {
        LastSimulatedOverlayInput = (kind, code, x, y, delta);
        return true;
    }
}
