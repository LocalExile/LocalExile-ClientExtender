using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Assets;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Managed host implementation of <see cref="IOverlayService"/> bridging game-thread client mods
/// onto the native Dear ImGui + ImPlot <c>LOV1</c> binary command stream and event ring.
/// </summary>
public sealed class OverlayService : IOverlayService, IDisposable
{
    internal const uint CmdMagic = 0x31564F4Cu; // 'LOV1'
    internal const int MaxFrameBytes = 16 * 1024 * 1024;
    internal const int MaxFontBytes = 64 * 1024 * 1024;
    internal const int FontChunkSizeBytes = 1 * 1024 * 1024;
    internal const int FontFrameBudgetBytes = 2 * 1024 * 1024;
    internal const int MaxTextureDim = 4096;
    internal const int MaxDndPayloadBytes = 65535;
    private const long OverflowLogCooldownMs = 5000;
    private const int MaxLogEntries = 4096;

    private sealed class FrameOverflowException(long requestedBytes) : Exception
    {
        public long RequestedBytes { get; } = requestedBytes;
    }

    private readonly record struct WriterCheckpoint(
        int Pos,
        uint CmdCount,
        int SkipDepth,
        int IdDepth,
        int TableIdDepth,
        int PlotIdDepth,
        int GroupDepth,
        int DisabledDepth,
        int ColorDepth,
        int VarDepth,
        int FontDepth,
        int ClipperDepth,
        int PassthroughCount,
        uint LastItemId,
        int PopupLatchLogCount,
        int FocusLatchLogCount,
        int EmittedFocusLogCount,
        bool PrevLatchedHotkeyCaptureActive,
        bool PrevSawHotkeyCaptureTrueThisFrame,
        int PrevMinSkip,
        int PrevMinId,
        int PrevMinTableId,
        int PrevMinPlotId,
        int PrevMinGroup,
        int PrevMinDisabled,
        int PrevMinColor,
        int PrevMinVar,
        int PrevMinFont,
        int PrevMinClipper,
        bool PrevScopeFault);

    internal static void MarkDrawFaulted(IOverlayDraw draw)
    {
        if (draw is OverlayDrawWriter w)
        {
            w.MarkFaulted();
        }
    }

    private enum CmdOp : byte
    {
        SetPassthroughHotkeys = 0x01,
        SetHotkeyCapture = 0x02,
        SetNextWindowPos = 0x03,
        SetNextWindowSize = 0x04,
        SetNextWindowConstraints = 0x05,
        SetNextWindowBgAlpha = 0x06,
        SetNextItemWidth = 0x07,
        SetKeyboardFocusHere = 0x08,
        SetScrollHereY = 0x09,

        BeginWindow = 0x10,
        EndWindow = 0x11,
        BeginChild = 0x12,
        EndChild = 0x13,
        BeginTabBar = 0x14,
        EndTabBar = 0x15,
        BeginTabItem = 0x16,
        EndTabItem = 0x17,
        BeginTable = 0x18,
        EndTable = 0x19,
        TableSetupColumn = 0x1A,
        TableSetupScrollFreeze = 0x1B,
        TableHeadersRow = 0x1C,
        TableNextRow = 0x1D,
        TableNextColumn = 0x1E,
        TableSetColumnIndex = 0x1F,
        BeginCollapsingHeader = 0x20,
        EndCollapsingHeader = 0x21,
        BeginGroup = 0x22,
        EndGroup = 0x23,
        BeginPopupModal = 0x24,
        EndPopup = 0x25,
        CloseCurrentPopup = 0x26,
        BeginItemTooltip = 0x27,
        EndTooltip = 0x28,
        BeginDisabled = 0x29,
        EndDisabled = 0x2A,
        BeginMenuBar = 0x2B,
        EndMenuBar = 0x2C,
        BeginMainMenuBar = 0x2D,
        EndMainMenuBar = 0x2E,
        BeginMenu = 0x2F,

        SameLine = 0x30,
        Separator = 0x31,
        SeparatorText = 0x32,
        Spacing = 0x33,
        Dummy = 0x34,
        Indent = 0x35,
        Unindent = 0x36,
        PushId = 0x37,
        PopId = 0x38,
        PushStyleColor = 0x39,
        PopStyleColor = 0x3A,
        PushStyleVarFloat = 0x3B,
        PushStyleVarVec2 = 0x3C,
        PopStyleVar = 0x3D,
        SetCursorPosX = 0x3E,
        SetCursorPosY = 0x3F,

        Text = 0x40,
        TextColored = 0x41,
        TextWrapped = 0x42,
        TextDisabled = 0x43,
        BulletText = 0x44,
        ProgressBar = 0x45,
        BadgeChip = 0x46,

        Button = 0x50,
        SmallButton = 0x51,
        Checkbox = 0x52,
        Selectable = 0x53,
        InputText = 0x54,
        SliderFloat = 0x55,
        SliderInt = 0x56,
        InputInt = 0x57,
        Combo = 0x58,
        CopyButton = 0x59,
        RadioButton = 0x5A,
        InputFloat = 0x5B,
        InputDouble = 0x5C,
        InputTextMultiline = 0x5D,
        DragFloat = 0x5E,
        DragInt = 0x5F,

        Image = 0x60,
        BeginCanvas = 0x61,
        CanvasImage = 0x62,
        CanvasLine = 0x63,
        CanvasRect = 0x64,
        CanvasCircle = 0x65,
        CanvasTriangle = 0x66,
        CanvasText = 0x67,
        EndCanvas = 0x68,
        BeginScreenDraw = 0x69,
        EndScreenDraw = 0x6A,
        DrawRectEx = 0x6B,
        DrawCircleEx = 0x6C,
        DrawTriangleEx = 0x6D,
        DrawPolyline = 0x6E,
        DrawConvexPolyFilled = 0x6F,

        BeginPlot = 0x70,
        PlotLine = 0x71,
        PlotLineXY = 0x72,
        PlotHLine = 0x73,
        EndPlot = 0x74,
        BeginPlotEx = 0x75,
        PlotSetupAxis = 0x76,
        PlotSetupAxisLimits = 0x77,
        PlotSetAxis = 0x78,
        PlotLineEx = 0x79,
        PlotBars = 0x7A,
        PlotBarsXY = 0x7B,
        PlotScatter = 0x7C,
        PlotHistogram = 0x7D,
        PlotHeatmap = 0x7E,
        PlotStairs = 0x7F,

        RegisterFontChunk = 0x80,
        CommitFont = 0x81,
        RegisterFontFile = 0x82,
        DestroyFont = 0x83,
        PushFont = 0x84,
        PopFont = 0x85,
        SetWindowFontScale = 0x86,
        DrawBezierCubic = 0x87,
        DrawTextScaled = 0x88,

        EndMenu = 0x8A,
        MenuItem = 0x8B,
        BeginTreeNode = 0x8C,
        EndTreeNode = 0x8D,
        OpenPopup = 0x8E,
        BeginPopup = 0x8F,
        BeginPopupContextItem = 0x90,
        BeginPopupContextWindow = 0x91,
        BeginTooltip = 0x92,
        BeginDragDropSource = 0x93,
        SetDragDropPayload = 0x94,
        EndDragDropSource = 0x95,
        BeginDragDropTarget = 0x96,
        AcceptDragDropPayload = 0x97,
        EndDragDropTarget = 0x98,
        BeginListClipper = 0x99,
        EndListClipper = 0x9A,
        TableSetupColumnEx = 0x9B,
        TableGetSortSpecs = 0x9C,
        TableSetBgColor = 0x9D,

        DragFloat2 = 0xA0,
        DragFloat3 = 0xA1,
        SliderFloat2 = 0xA2,
        SliderFloat3 = 0xA3,
        ColorEdit3 = 0xA4,
        ColorEdit4 = 0xA5,
        ColorPicker4 = 0xA6,
        ColorButton = 0xA7,
        ImageButton = 0xA8,
        ArrowButton = 0xA9,
        ImageTinted = 0xAA,
        ProbeItemState = 0xAB,
        QueryLayout = 0xAC,
        QueryTextSize = 0xAD,

        PlotShaded = 0xB0,
        PlotShadedRef = 0xB1,
        PlotVLine = 0xB2,
        PlotText = 0xB3,
        PlotAnnotation = 0xB4,
        QueryPlotState = 0xB5,
    }

    private enum EvtKind : byte
    {
        Click = 0x01,
        Bool = 0x02,
        Int = 0x03,
        Float = 0x04,
        TextChanged = 0x05,
        TextSubmit = 0x06,
        TextTab = 0x07,
        TextHistory = 0x08,
        WindowClosed = 0x09,
        TabSelected = 0x0A,
        CanvasInput = 0x0B,
        VisibilityChanged = 0x0C,
        SnapshotRequested = 0x0D,
        Shortcut = 0x0E,
        PassthroughHotkey = 0x0F,
        CapturedHotkey = 0x10,
        CollapsingState = 0x11,
        Double = 0x12,
        Vec2 = 0x13,
        Vec3 = 0x14,
        Vec4 = 0x15,
        ItemState = 0x16,
        LayoutVec2 = 0x17,
        TableSortSpecs = 0x18,
        ListClipperRange = 0x19,
        DragDropPayload = 0x1A,
        PlotMouseState = 0x1B,
        TextureFailed = 0x1C,
        TexturesInvalidated = 0x1D,
        FontFailed = 0x1E,
    }

    private enum PendingFontOpKind : byte
    {
        Chunk = 0,
        Commit = 1,
        File = 2,
        Destroy = 3,
    }

    private sealed record PendingFontOp(
        PendingFontOpKind Kind,
        uint FontId,
        uint TotalBytes = 0,
        uint Offset = 0,
        byte[]? ChunkBytes = null,
        float SizePixels = 16f,
        OverlayFontGlyphRange GlyphRange = OverlayFontGlyphRange.Default,
        bool MergeMode = false,
        uint CustomMin = 0,
        uint CustomMax = 0,
        string? FilePath = null);

    private sealed record RendererEntry(long Token, string Id, int Priority, bool DrawWhenHidden, Action<IOverlayDraw> OnDraw);
    private sealed record TabEntry(long Token, OverlayRegisteredTab Tab);

    private readonly INativeBridge _bridge;
    private readonly Action<string, string, string> _log;
    private readonly Func<IReadOnlyList<string>> _loadedModsProvider;
    private IFileOverlayService? _files;
    private string? _defaultIniPath;
    private readonly Lock _gate = new();
    private readonly Lock _logGate = new();
    private readonly List<RendererEntry> _renderers = [];
    private readonly List<TabEntry> _tabs = [];
    private readonly Dictionary<string, Func<string?, string>> _controlActions = new(StringComparer.OrdinalIgnoreCase);
    private const string HostOwnerKey = "<host>";
    private const string GameCacheOwnerKey = "<game-cache>";

    private readonly Dictionary<uint, (uint Width, uint Height)> _textureSizes = [];
    private readonly Dictionary<uint, string> _textureOwners = [];
    private readonly Dictionary<uint, long> _textureUploadGen = [];
    private long _invalidationEpoch;
    private long _nextUploadGen;
    private readonly Dictionary<string, OverlayTextureHandle> _gameTextureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _gameCacheHolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _fontOwners = [];
    private readonly Queue<PendingFontOp> _pendingFontOps = new();
    private bool _textureLimitWarned;
    private bool _fontLimitWarned;
    private readonly Queue<OverlayLogEntry> _logRing = new(256);
    private readonly OverlayDrawWriter _writer = new();
    private readonly FrameEventMap _events = new();
    private readonly List<ushort> _framePassthroughVks = [];
    private readonly HashSet<ushort> _framePassthroughSet = [];
    private readonly List<ushort> _latchedPassthroughVks = [];
    private byte[] _pollScratch = new byte[16384];
    private OverlayRegisteredTab[] _sortedTabs = [];
    private long _nextToken;
    private uint _nextTextureId;
    private uint _nextFontId;
    private ulong _frameSeq;
    private ulong _lastObservedRenderedFrames;
    private bool _hasObservedRenderedFrame;
    private bool _latchedHotkeyCapture;
    private int _latchesDirty;
    private ulong _nativeLogCursor;
    private long _logSeq;
    private int _controlPort;
    private bool _lastSubmittedNonEmpty;
    private bool _hadActivePassthroughHotkeys;
    private long _lastOverflowLogTickMs;
    private bool _hasLoggedOverflow;
    private bool _disposed;

    private void LogOverflowRateLimited(string message)
    {
        long now = Environment.TickCount64;
        if (!_hasLoggedOverflow || now - _lastOverflowLogTickMs >= OverflowLogCooldownMs)
        {
            _hasLoggedOverflow = true;
            _lastOverflowLogTickMs = now;
            _log("ERROR", "overlay", message);
        }
    }

    /// <summary>Creates a new <see cref="OverlayService"/> bound to <paramref name="bridge"/>.</summary>
    public OverlayService(
        INativeBridge bridge,
        Action<string, string, string> log,
        Func<IReadOnlyList<string>> loadedModsProvider,
        IFileOverlayService? files = null,
        string? defaultIniPath = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _loadedModsProvider = loadedModsProvider ?? throw new ArgumentNullException(nameof(loadedModsProvider));
        _files = files;
        _defaultIniPath = ResolveDefaultIniPath(defaultIniPath);
        if (!string.IsNullOrWhiteSpace(_defaultIniPath))
        {
            Config = Config with { IniPath = _defaultIniPath };
            _bridge.OverlaySetConfig(Config);
        }
    }

    internal void AttachFileOverlay(IFileOverlayService files)
    {
        ArgumentNullException.ThrowIfNull(files);
        Volatile.Write(ref _files, files);
    }

    internal void SetDefaultIniPath(string? iniPath)
    {
        _defaultIniPath = string.IsNullOrWhiteSpace(iniPath) ? null : iniPath.Trim();
        if (!string.IsNullOrWhiteSpace(_defaultIniPath) && Config.IniPath is null)
        {
            Config = Config with { IniPath = _defaultIniPath };
            _bridge.OverlaySetConfig(Config);
        }
    }

    private static string? ResolveDefaultIniPath(string? explicitDefaultIniPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitDefaultIniPath))
        {
            return explicitDefaultIniPath.Trim();
        }

        string? envDir = Environment.GetEnvironmentVariable("LECE_MODS_DIR");
        if (string.IsNullOrWhiteSpace(envDir))
        {
            envDir = Environment.GetEnvironmentVariable("NATIVEMODS_MODS_DIR");
        }

        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.Combine(envDir.Trim(), "overlay.ini");
        }

        string fallbackModsDir = Path.Combine(AppContext.BaseDirectory, "mods");
        if (Directory.Exists(fallbackModsDir))
        {
            return Path.Combine(fallbackModsDir, "overlay.ini");
        }

        return null;
    }

    /// <inheritdoc/>
    public bool IsAvailable => _bridge.OverlayGetState().IsInitialized;

    /// <inheritdoc/>
    public bool IsVisible
    {
        get => _bridge.OverlayGetState().IsVisible;
        set => _bridge.OverlaySetVisible(value);
    }

    /// <inheritdoc/>
    public OverlayConfig Config { get; private set; } = new();

    /// <inheritdoc/>
    public IReadOnlyList<OverlayRegisteredTab> RegisteredTabs
    {
        get
        {
            lock (_gate)
            {
                return _sortedTabs;
            }
        }
    }

    /// <inheritdoc/>
    public int ControlPort => Volatile.Read(ref _controlPort);

    internal void SetControlPort(int port) => Volatile.Write(ref _controlPort, port);

    /// <inheritdoc/>
    public event Action<bool>? VisibilityChanged;

    /// <inheritdoc/>
    public event Action? SnapshotRequested;

    /// <inheritdoc/>
    public event Action<OverlayShortcut>? ShortcutPressed;

    /// <inheritdoc/>
    public event Action<ushort>? PassthroughHotkeyPressed;

    /// <inheritdoc/>
    public event Action<ushort>? HotkeyCaptured;

    /// <inheritdoc/>
    public event Action? TexturesInvalidated;

    /// <inheritdoc/>
    public OverlayState GetState() => _bridge.OverlayGetState();

    /// <inheritdoc/>
    public void SetConfig(OverlayConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        OverlayConfig effective = config;
        if (effective.IniPath is null && !string.IsNullOrWhiteSpace(_defaultIniPath))
        {
            effective = effective with { IniPath = _defaultIniPath };
        }

        Config = effective;
        _bridge.OverlaySetConfig(effective);
    }

    /// <inheritdoc/>
    public IDisposable RegisterRenderer(string id, Action<IOverlayDraw> onDraw, int priority = 0, bool drawWhenHidden = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(onDraw);
        long token = Interlocked.Increment(ref _nextToken);
        lock (_gate)
        {
            _renderers.Add(new RendererEntry(token, id.Trim(), priority, drawWhenHidden, onDraw));
            _renderers.Sort(static (a, b) =>
            {
                int cmp = a.Priority.CompareTo(b.Priority);
                return cmp != 0 ? cmp : a.Token.CompareTo(b.Token);
            });
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_renderers.RemoveAll(r => r.Token == token) > 0)
                {
                    Interlocked.Exchange(ref _latchesDirty, 1);
                }
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterTab(OverlayTabDescriptor descriptor, Action<IOverlayDraw> onDraw)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Label);
        ArgumentNullException.ThrowIfNull(onDraw);

        long token = Interlocked.Increment(ref _nextToken);
        var normalized = descriptor with
        {
            Id = descriptor.Id.Trim(),
            Label = descriptor.Label.Trim(),
            Group = string.IsNullOrWhiteSpace(descriptor.Group) ? "MODS" : descriptor.Group.Trim().ToUpperInvariant(),
        };

        Action<IOverlayDraw> guarded = ui =>
        {
            if (ui is not OverlayDrawWriter w)
            {
                onDraw(ui);
                return;
            }

            WriterCheckpoint cp = w.EnterGuardedScope();
            try
            {
                onDraw(ui);
                if (w.Overflowed)
                {
                    w.Rollback(cp);
                    LogOverflowRateLimited(
                        $"Overlay frame exceeded {MaxFrameBytes} bytes; rolling back tab '{normalized.Id}'.");
                }
                else if (w.HasScopeMismatch(cp))
                {
                    _log("WARN", "overlay", $"Tab '{normalized.Id}' faulted or left unbalanced scopes; rolling back tab.");
                    w.Rollback(cp);
                }
                else
                {
                    w.LeaveGuardedScope(cp);
                }
            }
            catch (FrameOverflowException)
            {
                w.Rollback(cp);
                throw;
            }
            catch (Exception ex)
            {
                _log("ERROR", "overlay", $"Tab '{normalized.Id}' threw {ex.GetType().Name}: {ex.Message}");
                w.Rollback(cp);
            }
        };

        lock (_gate)
        {
            _tabs.RemoveAll(t => string.Equals(t.Tab.Descriptor.Id, normalized.Id, StringComparison.OrdinalIgnoreCase));
            _tabs.Add(new TabEntry(token, new OverlayRegisteredTab(normalized, guarded)));
            RebuildSortedTabsLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_tabs.RemoveAll(t => t.Token == token) > 0)
                {
                    RebuildSortedTabsLocked();
                    Interlocked.Exchange(ref _latchesDirty, 1);
                }
            }
        });
    }

    private void RebuildSortedTabsLocked()
    {
        _sortedTabs =
        [
            .. _tabs
                .Select(static t => t.Tab)
                .OrderBy(static t => t.Descriptor.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static t => t.Descriptor.Order)
                .ThenBy(static t => t.Descriptor.Label, StringComparer.OrdinalIgnoreCase),
        ];
    }

    /// <inheritdoc/>
    public OverlayTextureBudget GetTextureBudget() => GetTextureBudgetForOwner(HostOwnerKey);

    internal OverlayTextureBudget GetTextureBudgetForOwner(string owner)
    {
        int limit = _bridge.OverlayMaxTextureCount;
        lock (_gate)
        {
            int used = _textureSizes.Count;
            int mine = CountTexturesForOwnerLocked(owner);
            return new OverlayTextureBudget(used, mine, limit);
        }
    }

    /// <inheritdoc/>
    public OverlayFontBudget GetFontBudget() => GetFontBudgetForOwner(HostOwnerKey);

    internal OverlayFontBudget GetFontBudgetForOwner(string owner)
    {
        int limit = _bridge.OverlayMaxFontCount;
        lock (_gate)
        {
            int used = _fontOwners.Count;
            int mine = 0;
            foreach (string o in _fontOwners.Values)
            {
                if (string.Equals(o, owner, StringComparison.Ordinal))
                {
                    mine++;
                }
            }

            return new OverlayFontBudget(used, mine, limit);
        }
    }

    private int CountTexturesForOwnerLocked(string owner)
    {
        int count = 0;
        foreach (string o in _textureOwners.Values)
        {
            if (string.Equals(o, owner, StringComparison.Ordinal))
            {
                count++;
            }
        }

        foreach (HashSet<string> holders in _gameCacheHolders.Values)
        {
            if (holders.Contains(owner))
            {
                count++;
            }
        }

        return count;
    }

    private string? TryBuildTextureLimitWarningLocked(int limit)
    {
        if (_textureLimitWarned)
        {
            return null;
        }

        _textureLimitWarned = true;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string owner in _textureOwners.Values)
        {
            counts[owner] = counts.GetValueOrDefault(owner) + 1;
        }

        string breakdown = counts.Count == 0
            ? "none"
            : string.Join(", ", counts
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                .Select(static kv => $"{kv.Key} {kv.Value}"));
        return $"Texture limit reached ({limit}). Held by: {breakdown}. New textures are refused.";
    }

    private string? TryBuildFontLimitWarningLocked(int limit)
    {
        if (_fontLimitWarned)
        {
            return null;
        }

        _fontLimitWarned = true;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string owner in _fontOwners.Values)
        {
            counts[owner] = counts.GetValueOrDefault(owner) + 1;
        }

        string breakdown = counts.Count == 0
            ? "none"
            : string.Join(", ", counts
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                .Select(static kv => $"{kv.Key} {kv.Value}"));
        return $"Font limit reached ({limit}). Held by: {breakdown}. New fonts are refused.";
    }

    /// <inheritdoc/>
    public OverlayTextureHandle CreateOrUpdateTexture(
        uint width,
        uint height,
        ReadOnlySpan<byte> rgba32,
        OverlayTextureHandle existing = default) =>
        CreateOrUpdateTextureForOwner(HostOwnerKey, width, height, rgba32, existing);

    internal OverlayTextureHandle CreateOrUpdateTextureForOwner(
        string owner,
        uint width,
        uint height,
        ReadOnlySpan<byte> rgba32,
        OverlayTextureHandle existing = default)
    {
        if (width == 0 || height == 0 || width > MaxTextureDim || height > MaxTextureDim)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"Texture dimensions must be in 1..{MaxTextureDim}.");
        }

        long expectedBytes = (long)width * height * 4L;
        if (rgba32.Length < expectedBytes)
        {
            throw new ArgumentException(
                $"Expected at least {expectedBytes} RGBA32 bytes, got {rgba32.Length}.", nameof(rgba32));
        }

        int limit = _bridge.OverlayMaxTextureCount;
        uint id;
        bool isUpdate;
        long epoch = 0;
        long gen = 0;
        string? limitWarning = null;
        lock (_gate)
        {
            isUpdate = existing.IsValid && _textureSizes.ContainsKey(existing.Id);
            if (isUpdate)
            {
                id = existing.Id;
            }
            else
            {
                if (_textureSizes.Count >= limit)
                {
                    limitWarning = TryBuildTextureLimitWarningLocked(limit);
                    id = 0;
                    epoch = 0;
                    gen = 0;
                }
                else
                {
                    id = existing.IsValid ? existing.Id : Interlocked.Increment(ref _nextTextureId);
                    if (id == 0)
                    {
                        id = Interlocked.Increment(ref _nextTextureId);
                    }

                    // Reserve slot atomically before calling into the native bridge so concurrent calls
                    // in the same frame cannot overshoot the limit.
                    _textureSizes[id] = (width, height);
                    _textureOwners[id] = owner;
                    epoch = _invalidationEpoch;
                    gen = ++_nextUploadGen;
                    _textureUploadGen[id] = gen;
                }
            }

            if (isUpdate)
            {
                epoch = _invalidationEpoch;
                gen = ++_nextUploadGen;
                _textureUploadGen[id] = gen;
            }
        }

        if (id == 0)
        {
            if (limitWarning is not null)
            {
                _log("WARN", "overlay", limitWarning);
            }

            return default;
        }

        if (!_bridge.OverlayUploadTexture(id, width, height, rgba32))
        {
            bool atLimit = !isUpdate && _bridge.OverlayGetState().TextureCount >= (uint)limit;
            lock (_gate)
            {
                if (!isUpdate &&
                    _invalidationEpoch == epoch &&
                    _textureUploadGen.TryGetValue(id, out long curGen) &&
                    curGen == gen)
                {
                    _textureSizes.Remove(id);
                    _textureOwners.Remove(id);
                    _textureUploadGen.Remove(id);
                }

                if (atLimit)
                {
                    limitWarning = TryBuildTextureLimitWarningLocked(limit);
                }
            }

            if (atLimit)
            {
                if (limitWarning is not null)
                {
                    _log("WARN", "overlay", limitWarning);
                }
            }
            else
            {
                _log("WARN", "overlay",
                    $"Failed to upload overlay texture {id} ({width}x{height}) for '{owner}'.");
            }

            return default;
        }

        bool destroyOrphan = false;
        lock (_gate)
        {
            bool stillValid = _invalidationEpoch == epoch &&
                _textureUploadGen.TryGetValue(id, out long curGen);
            if (!stillValid)
            {
                destroyOrphan = true;
            }
            else if (_textureUploadGen[id] == gen)
            {
                _textureSizes[id] = (width, height);
                if (!isUpdate || !_textureOwners.ContainsKey(id))
                {
                    _textureOwners[id] = owner;
                }
            }
        }

        if (destroyOrphan)
        {
            _bridge.OverlayDestroyTexture(id);
            return default;
        }

        return new OverlayTextureHandle(id);
    }

    /// <inheritdoc/>
    public void DestroyTexture(OverlayTextureHandle handle) =>
        DestroyTextureForOwner(HostOwnerKey, handle, enforceOwnership: false);

    internal bool DestroyTextureForOwner(string owner, OverlayTextureHandle handle, bool enforceOwnership)
    {
        if (!handle.IsValid)
        {
            return false;
        }

        lock (_gate)
        {
            if (enforceOwnership)
            {
                if (!_textureOwners.TryGetValue(handle.Id, out string? actual) ||
                    !string.Equals(actual, owner, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            _textureSizes.Remove(handle.Id);
            _textureOwners.Remove(handle.Id);
            _textureUploadGen.Remove(handle.Id);
            if (_textureSizes.Count < _bridge.OverlayMaxTextureCount)
            {
                _textureLimitWarned = false;
            }

            string? cachedKey = null;
            foreach (KeyValuePair<string, OverlayTextureHandle> kv in _gameTextureCache)
            {
                if (kv.Value.Id == handle.Id)
                {
                    cachedKey = kv.Key;
                    break;
                }
            }

            if (cachedKey is not null)
            {
                _gameTextureCache.Remove(cachedKey);
                _gameCacheHolders.Remove(cachedKey);
            }
        }

        _bridge.OverlayDestroyTexture(handle.Id);
        return true;
    }

    /// <inheritdoc/>
    public bool TryGetTextureSize(OverlayTextureHandle handle, out uint width, out uint height)
    {
        if (!handle.IsValid)
        {
            width = 0;
            height = 0;
            return false;
        }

        lock (_gate)
        {
            if (_textureSizes.TryGetValue(handle.Id, out (uint Width, uint Height) dims))
            {
                width = dims.Width;
                height = dims.Height;
                return true;
            }
        }

        width = 0;
        height = 0;
        return false;
    }

    /// <inheritdoc/>
    public OverlayTextureHandle CreateTextureFromDds(
        ReadOnlySpan<byte> ddsBytes, OverlayTextureHandle existing = default) =>
        CreateTextureFromDdsForOwner(HostOwnerKey, ddsBytes, existing);

    internal OverlayTextureHandle CreateTextureFromDdsForOwner(
        string owner, ReadOnlySpan<byte> ddsBytes, OverlayTextureHandle existing = default)
    {
        if (!TryDecodeDdsRgba32(ddsBytes, out uint width, out uint height, out byte[]? rgba) || rgba is null)
        {
            return default;
        }

        return CreateOrUpdateTextureForOwner(owner, width, height, rgba, existing);
    }

    /// <inheritdoc/>
    public OverlayTextureHandle CreateTextureFromPng(
        ReadOnlySpan<byte> pngBytes, OverlayTextureHandle existing = default) =>
        CreateTextureFromPngForOwner(HostOwnerKey, pngBytes, existing);

    internal OverlayTextureHandle CreateTextureFromPngForOwner(
        string owner, ReadOnlySpan<byte> pngBytes, OverlayTextureHandle existing = default)
    {
        if (!TryDecodePngRgba32(pngBytes, out uint width, out uint height, out byte[]? rgba) || rgba is null)
        {
            return default;
        }

        return CreateOrUpdateTextureForOwner(owner, width, height, rgba, existing);
    }

    /// <inheritdoc/>
    public OverlayTextureHandle LoadGameTexture(string virtualPath) =>
        LoadGameTextureForOwner(HostOwnerKey, virtualPath);

    internal OverlayTextureHandle LoadGameTextureForOwner(string owner, string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return default;
        }

        string norm = NormalizeVirtualPath(virtualPath);
        if (norm.Length == 0)
        {
            return default;
        }

        lock (_gate)
        {
            if (_gameTextureCache.TryGetValue(norm, out OverlayTextureHandle cached) && cached.IsValid)
            {
                if (!_gameCacheHolders.TryGetValue(norm, out HashSet<string>? holders))
                {
                    holders = new HashSet<string>(StringComparer.Ordinal);
                    _gameCacheHolders[norm] = holders;
                }

                holders.Add(owner);
                return cached;
            }
        }

        byte[]? bytes = ReadVirtualAssetBytes(norm);
        if (bytes is null || bytes.Length < 8)
        {
            return default;
        }

        OverlayTextureHandle handle = DecodeAndUploadAuto(bytes, GameCacheOwnerKey);
        if (!handle.IsValid)
        {
            return default;
        }

        OverlayTextureHandle? superseded = null;
        bool invalidatedMidUpload = false;
        lock (_gate)
        {
            if (!_textureSizes.ContainsKey(handle.Id))
            {
                invalidatedMidUpload = true;
            }
            else
            {
                if (_gameTextureCache.TryGetValue(norm, out OverlayTextureHandle existing) && existing.IsValid)
                {
                    superseded = handle;
                    handle = existing;
                }
                else
                {
                    _gameTextureCache[norm] = handle;
                }

                if (!_gameCacheHolders.TryGetValue(norm, out HashSet<string>? holders))
                {
                    holders = new HashSet<string>(StringComparer.Ordinal);
                    _gameCacheHolders[norm] = holders;
                }

                holders.Add(owner);
            }
        }

        if (invalidatedMidUpload)
        {
            return default;
        }

        if (superseded.HasValue)
        {
            DestroyTextureForOwner(GameCacheOwnerKey, superseded.Value, enforceOwnership: false);
        }

        return handle;
    }

    /// <inheritdoc/>
    public void InvalidateGameTextureCache(string? virtualPath = null)
    {
        List<OverlayTextureHandle> toDestroy = [];
        lock (_gate)
        {
            if (virtualPath is null)
            {
                foreach (OverlayTextureHandle h in _gameTextureCache.Values)
                {
                    if (h.IsValid)
                    {
                        toDestroy.Add(h);
                        _textureSizes.Remove(h.Id);
                        _textureOwners.Remove(h.Id);
                        _textureUploadGen.Remove(h.Id);
                    }
                }

                _gameTextureCache.Clear();
                _gameCacheHolders.Clear();
            }
            else
            {
                string norm = NormalizeVirtualPath(virtualPath);
                if (_gameTextureCache.Remove(norm, out OverlayTextureHandle h) && h.IsValid)
                {
                    toDestroy.Add(h);
                    _textureSizes.Remove(h.Id);
                    _textureOwners.Remove(h.Id);
                    _textureUploadGen.Remove(h.Id);
                }

                _gameCacheHolders.Remove(norm);
            }

            if (_textureSizes.Count < _bridge.OverlayMaxTextureCount)
            {
                _textureLimitWarned = false;
            }
        }

        foreach (OverlayTextureHandle h in toDestroy)
        {
            _bridge.OverlayDestroyTexture(h.Id);
        }
    }

    internal void ReleaseGameTexturesForOwner(string owner, string? virtualPath = null)
    {
        List<OverlayTextureHandle> toDestroy = [];
        lock (_gate)
        {
            if (virtualPath is null)
            {
                List<string> emptyPaths = [];
                foreach (KeyValuePair<string, HashSet<string>> kv in _gameCacheHolders)
                {
                    if (kv.Value.Remove(owner) && kv.Value.Count == 0)
                    {
                        emptyPaths.Add(kv.Key);
                    }
                }

                foreach (string path in emptyPaths)
                {
                    _gameCacheHolders.Remove(path);
                    if (_gameTextureCache.Remove(path, out OverlayTextureHandle h) && h.IsValid)
                    {
                        toDestroy.Add(h);
                        _textureSizes.Remove(h.Id);
                        _textureOwners.Remove(h.Id);
                        _textureUploadGen.Remove(h.Id);
                    }
                }
            }
            else
            {
                string norm = NormalizeVirtualPath(virtualPath);
                if (_gameCacheHolders.TryGetValue(norm, out HashSet<string>? holders))
                {
                    holders.Remove(owner);
                    if (holders.Count == 0)
                    {
                        _gameCacheHolders.Remove(norm);
                        if (_gameTextureCache.Remove(norm, out OverlayTextureHandle h) && h.IsValid)
                        {
                            toDestroy.Add(h);
                            _textureSizes.Remove(h.Id);
                            _textureOwners.Remove(h.Id);
                            _textureUploadGen.Remove(h.Id);
                        }
                    }
                }
            }

            if (_textureSizes.Count < _bridge.OverlayMaxTextureCount)
            {
                _textureLimitWarned = false;
            }
        }

        foreach (OverlayTextureHandle h in toDestroy)
        {
            _bridge.OverlayDestroyTexture(h.Id);
        }
    }

    private OverlayTextureHandle DecodeAndUploadAuto(ReadOnlySpan<byte> bytes, string owner = HostOwnerKey)
    {
        if (IsPngSignature(bytes))
        {
            return CreateTextureFromPngForOwner(owner, bytes);
        }

        if (bytes.Length >= 128 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x20534444u)
        {
            return CreateTextureFromDdsForOwner(owner, bytes);
        }

        // PoE .dds.header embeds a legacy DDS mip-tail starting at byte offset 28.
        if (bytes.Length >= 28 + 128 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)) == 0x20534444u)
        {
            return CreateTextureFromDdsForOwner(owner, bytes.Slice(28));
        }

        return default;
    }

    private byte[]? ReadVirtualAssetBytes(string normalizedVirtualPath)
    {
        IFileOverlayService? files = Volatile.Read(ref _files);
        if (files is not null)
        {
            byte[]? fromOverlay = files.ReadAllBytes(normalizedVirtualPath);
            if (fromOverlay is not null)
            {
                return fromOverlay;
            }
        }

        return _bridge.ReadStockGameFile(normalizedVirtualPath);
    }

    private static string NormalizeVirtualPath(string path) =>
        path.Trim().Replace('\\', '/').TrimStart('/');

    /// <inheritdoc/>
    public OverlayFontHandle LoadFontFromBytes(
        ReadOnlySpan<byte> fontBytes,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0) =>
        LoadFontFromBytesForOwner(
            HostOwnerKey, fontBytes, sizePixels, glyphRange, mergeIntoPrevious, customRangeMin, customRangeMax);

    internal OverlayFontHandle LoadFontFromBytesForOwner(
        string owner,
        ReadOnlySpan<byte> fontBytes,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0)
    {
        if (fontBytes.Length <= 100 || fontBytes.Length > MaxFontBytes || !IsValidFontMagic(fontBytes))
        {
            return default;
        }

        float clampedSize = float.IsFinite(sizePixels) ? Math.Clamp(sizePixels, 4f, 128f) : 16f;
        uint id;
        uint total = (uint)fontBytes.Length;
        int fontLimit = _bridge.OverlayMaxFontCount;
        string? fontLimitWarning = null;
        lock (_gate)
        {
            if (_fontOwners.Count >= fontLimit)
            {
                fontLimitWarning = TryBuildFontLimitWarningLocked(fontLimit);
                id = 0;
            }
            else
            {
                id = Interlocked.Increment(ref _nextFontId);
                if (id == 0)
                {
                    id = Interlocked.Increment(ref _nextFontId);
                }

                _fontOwners[id] = owner;
                int off = 0;
                while (off < fontBytes.Length)
                {
                    int clen = Math.Min(FontChunkSizeBytes, fontBytes.Length - off);
                    byte[] copy = fontBytes.Slice(off, clen).ToArray();
                    _pendingFontOps.Enqueue(new PendingFontOp(
                        PendingFontOpKind.Chunk,
                        id,
                        TotalBytes: total,
                        Offset: (uint)off,
                        ChunkBytes: copy));
                    off += clen;
                }

                _pendingFontOps.Enqueue(new PendingFontOp(
                    PendingFontOpKind.Commit,
                    id,
                    SizePixels: clampedSize,
                    GlyphRange: glyphRange,
                    MergeMode: mergeIntoPrevious,
                    CustomMin: customRangeMin,
                    CustomMax: customRangeMax));
            }
        }

        if (id == 0)
        {
            if (fontLimitWarning is not null)
            {
                _log("WARN", "overlay", fontLimitWarning);
            }

            return default;
        }

        return new OverlayFontHandle(id);
    }

    /// <inheritdoc/>
    public OverlayFontHandle LoadFontFromFile(
        string path,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0) =>
        LoadFontFromFileForOwner(
            HostOwnerKey, path, sizePixels, glyphRange, mergeIntoPrevious, customRangeMin, customRangeMax);

    internal OverlayFontHandle LoadFontFromFileForOwner(
        string owner,
        string path,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return default;
        }

        string trimmed = path.Trim();
        if (File.Exists(trimmed))
        {
            string fullPath = Path.GetFullPath(trimmed);
            try
            {
                var info = new FileInfo(fullPath);
                if (info.Length <= 100 || info.Length > MaxFontBytes)
                {
                    return default;
                }

                Span<byte> hdr = stackalloc byte[4];
                using (FileStream fs = File.OpenRead(fullPath))
                {
                    if (fs.Read(hdr) < 4 || !IsValidFontMagic(hdr))
                    {
                        return default;
                    }
                }
            }
            catch
            {
                return default;
            }

            float clampedSize = float.IsFinite(sizePixels) ? Math.Clamp(sizePixels, 4f, 128f) : 16f;
            int fontLimit = _bridge.OverlayMaxFontCount;
            uint id;
            string? fontLimitWarning = null;
            lock (_gate)
            {
                if (_fontOwners.Count >= fontLimit)
                {
                    fontLimitWarning = TryBuildFontLimitWarningLocked(fontLimit);
                    id = 0;
                }
                else
                {
                    id = Interlocked.Increment(ref _nextFontId);
                    if (id == 0)
                    {
                        id = Interlocked.Increment(ref _nextFontId);
                    }

                    _fontOwners[id] = owner;
                    _pendingFontOps.Enqueue(new PendingFontOp(
                        PendingFontOpKind.File,
                        id,
                        SizePixels: clampedSize,
                        GlyphRange: glyphRange,
                        MergeMode: mergeIntoPrevious,
                        CustomMin: customRangeMin,
                        CustomMax: customRangeMax,
                        FilePath: fullPath));
                }
            }

            if (id == 0)
            {
                if (fontLimitWarning is not null)
                {
                    _log("WARN", "overlay", fontLimitWarning);
                }

                return default;
            }

            return new OverlayFontHandle(id);
        }

        byte[]? virtualBytes = ReadVirtualAssetBytes(NormalizeVirtualPath(trimmed));
        if (virtualBytes is null)
        {
            return default;
        }

        return LoadFontFromBytesForOwner(
            owner, virtualBytes, sizePixels, glyphRange, mergeIntoPrevious, customRangeMin, customRangeMax);
    }

    /// <inheritdoc/>
    public void DestroyFont(OverlayFontHandle handle) =>
        DestroyFontForOwner(HostOwnerKey, handle, enforceOwnership: false);

    internal bool DestroyFontForOwner(string owner, OverlayFontHandle handle, bool enforceOwnership)
    {
        if (!handle.IsValid)
        {
            return false;
        }

        lock (_gate)
        {
            if (enforceOwnership)
            {
                if (!_fontOwners.TryGetValue(handle.Id, out string? actual) ||
                    !string.Equals(actual, owner, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            _fontOwners.Remove(handle.Id);
            if (_fontOwners.Count < _bridge.OverlayMaxFontCount)
            {
                _fontLimitWarned = false;
            }

            _pendingFontOps.Enqueue(new PendingFontOp(PendingFontOpKind.Destroy, handle.Id));
        }

        return true;
    }

    private static bool IsValidFontMagic(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4)
        {
            return false;
        }

        // TrueType 0x00010000, OpenType 'OTTO', Apple TrueType 'true', TrueType Collection 'ttcf'
        return (bytes[0] == 0x00 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) ||
               (bytes[0] == 'O' && bytes[1] == 'T' && bytes[2] == 'T' && bytes[3] == 'O') ||
               (bytes[0] == 't' && bytes[1] == 'r' && bytes[2] == 'u' && bytes[3] == 'e') ||
               (bytes[0] == 't' && bytes[1] == 't' && bytes[2] == 'c' && bytes[3] == 'f');
    }

    /// <inheritdoc/>
    public async Task<byte[]?> CaptureScreenshotPngAsync(
        bool includeOverlay = true,
        int timeoutMs = 3000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed))
        {
            return null;
        }

        if (!_bridge.OverlayRequestScreenshot(includeOverlay, out ulong requestId) || requestId == 0)
        {
            return null;
        }

        // Abandoned captures on cancel/timeout are evicted by native's bounded queue
        // (8 entries / 128 MiB / 60 s TTL) so we never allocate up to 256 MiB or mask cancellation.
        long deadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 100, 30_000);
        while (Environment.TickCount64 <= deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed))
            {
                return null;
            }

            if (_bridge.OverlayTryReadScreenshot(requestId, out uint w, out uint h, out byte[]? rgba))
            {
                if (rgba is null || w == 0 || h == 0)
                {
                    return null;
                }

                return EncodePngRgba32(w, h, rgba);
            }

            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed))
            {
                return null;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public IReadOnlyList<OverlayLogEntry> GetRecentLogs(int maxCount = 500)
    {
        DrainNativeLogs();
        int cap = Math.Clamp(maxCount, 1, MaxLogEntries);
        lock (_logGate)
        {
            int count = _logRing.Count;
            if (count == 0)
            {
                return [];
            }

            int skip = Math.Max(0, count - cap);
            var result = new List<OverlayLogEntry>(count - skip);
            int i = 0;
            foreach (OverlayLogEntry entry in _logRing)
            {
                if (i++ >= skip)
                {
                    result.Add(entry);
                }
            }

            return result;
        }
    }

    /// <summary>Appends a managed host/mod log line into the unified overlay ring buffer.</summary>
    public void RecordManagedLog(string level, string source, string message)
    {
        lock (_logGate)
        {
            if (_logRing.Count >= MaxLogEntries)
            {
                _logRing.Dequeue();
            }

            _logRing.Enqueue(new OverlayLogEntry(++_logSeq, source, level, message));
        }
    }

    private void DrainNativeLogs()
    {
        lock (_logGate)
        {
            string? chunk = _bridge.OverlayReadLogs(ref _nativeLogCursor);
            if (string.IsNullOrEmpty(chunk))
            {
                return;
            }

            string[] lines = chunk.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in lines)
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                string level = line.Contains("[ERROR]", StringComparison.Ordinal) ? "ERROR"
                    : line.Contains("[WARN]", StringComparison.Ordinal) ? "WARN"
                    : "INFO";
                if (_logRing.Count >= MaxLogEntries)
                {
                    _logRing.Dequeue();
                }

                _logRing.Enqueue(new OverlayLogEntry(++_logSeq, "native", level, line));
            }
        }
    }

    /// <inheritdoc/>
    public bool SetWindowMode(OverlayWindowMode mode, int width = 0, int height = 0) =>
        _bridge.OverlaySetWindowMode(mode, width, height);

    /// <inheritdoc/>
    public bool SendSyntheticInput(OverlaySyntheticInputKind kind, uint code = 0, int x = 0, int y = 0, int delta = 0) =>
        _bridge.OverlaySendInput(kind, code, x, y, delta);

    /// <inheritdoc/>
    public IDisposable RegisterControlAction(string name, Func<string?, string> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        string key = name.Trim();
        lock (_gate)
        {
            _controlActions[key] = handler;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_controlActions.TryGetValue(key, out Func<string?, string>? existing) && ReferenceEquals(existing, handler))
                {
                    _controlActions.Remove(key);
                }
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterControlAction(string modId, string name, Func<string?, string> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        string trimmedName = name.Trim().TrimStart('/');
        string prefix = modId.Trim() + "/";
        string full = trimmedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmedName
            : prefix + trimmedName;
        return RegisterControlAction(full, handler);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetRegisteredControlActions()
    {
        lock (_gate)
        {
            if (_controlActions.Count == 0)
            {
                return [];
            }

            string[] names = [.. _controlActions.Keys];
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            return names;
        }
    }

    /// <inheritdoc/>
    public bool TryInvokeControlAction(string name, string? requestJson, out string responseJson)
    {
        Func<string?, string>? handler;
        lock (_gate)
        {
            _controlActions.TryGetValue(name.Trim(), out handler);
        }

        if (handler is null)
        {
            responseJson = string.Empty;
            return false;
        }

        responseJson = handler(requestJson) ?? "{}";
        return true;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetLoadedModSummaries() => _loadedModsProvider();

    /// <summary>Polls native ImGui events and emits the next <c>LOV1</c> command stream on the game thread.</summary>
    public void Tick()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        RendererEntry[] snapshot;
        List<PendingFontOp>? fontBatch = null;
        lock (_gate)
        {
            snapshot = _renderers.Count == 0 ? [] : [.. _renderers];
            if (_pendingFontOps.Count > 0)
            {
                fontBatch = [];
                int budget = 0;
                while (_pendingFontOps.Count > 0)
                {
                    PendingFontOp next = _pendingFontOps.Peek();
                    int estBytes = next.ChunkBytes is not null ? next.ChunkBytes.Length + 32 : 256;
                    if (fontBatch.Count > 0 && budget + estBytes > FontFrameBudgetBytes)
                    {
                        break;
                    }

                    fontBatch.Add(_pendingFontOps.Dequeue());
                    budget += estBytes;
                }
            }
        }

        PollAndDispatchEvents();

        if (snapshot.Length == 0 && (fontBatch is null || fontBatch.Count == 0))
        {
            _latchedPassthroughVks.Clear();
            _latchedHotkeyCapture = false;
            _writer.ClearOneShotLatches();
            Interlocked.Exchange(ref _latchesDirty, 0);
            if (_lastSubmittedNonEmpty && _bridge.OverlaySubmitFrame([], ++_frameSeq))
            {
                _lastSubmittedNonEmpty = false;
                _hadActivePassthroughHotkeys = false;
            }

            return;
        }

        OverlayState state = _bridge.OverlayGetState();
        bool latchesDirty = Interlocked.Exchange(ref _latchesDirty, 0) != 0;
        if (!_hasObservedRenderedFrame || state.RenderedFrames != _lastObservedRenderedFrames || latchesDirty)
        {
            _hasObservedRenderedFrame = true;
            _lastObservedRenderedFrames = state.RenderedFrames;
            _latchedPassthroughVks.Clear();
            _latchedHotkeyCapture = false;
            _writer.ClearOneShotLatches();
        }

        bool visible = state.IsVisible || state.HasModalAlerts;

        _writer.BeginFrame(state, _events);
        bool drewAny = false;
        bool rendererDrew = false;

        if (fontBatch is not null)
        {
            foreach (PendingFontOp op in fontBatch)
            {
                _writer.WritePendingFontOp(op);
            }

            drewAny = true;
        }

        _framePassthroughVks.Clear();
        _framePassthroughSet.Clear();
        bool sawPassthrough = false;

        foreach (RendererEntry entry in snapshot)
        {
            if (!visible && !entry.DrawWhenHidden)
            {
                continue;
            }

            WriterCheckpoint cp = _writer.EnterGuardedScope();
            try
            {
                _writer.PushId(entry.Id);
                WriterCheckpoint innerCp = _writer.EnterGuardedScope();
                entry.OnDraw(_writer);
                bool innerBad = _writer.Overflowed || _writer.HasScopeMismatch(innerCp);
                if (innerBad)
                {
                    bool wasOverflow = _writer.Overflowed;
                    _writer.Rollback(cp);
                    if (wasOverflow)
                    {
                        LogOverflowRateLimited(
                            $"Overlay frame exceeded {MaxFrameBytes} bytes; dropping renderer '{entry.Id}'.");
                    }
                    else
                    {
                        _log("WARN", "overlay", $"Renderer '{entry.Id}' faulted or left unbalanced scopes; rolling back.");
                    }

                    continue;
                }

                int ptStart = innerCp.PassthroughCount;
                int ptEnd = _writer.PassthroughCount;
                if (ptEnd > ptStart)
                {
                    sawPassthrough = true;
                    rendererDrew = true;
                    _writer.CopyPassthroughRange(ptStart, ptEnd, _framePassthroughVks, _framePassthroughSet);
                }

                _writer.LeaveGuardedScope(innerCp);
                _writer.PopId();
                if (_writer.CmdCount > cp.CmdCount + 2)
                {
                    _writer.LeaveGuardedScope(cp);
                    drewAny = true;
                    rendererDrew = true;
                }
                else
                {
                    _writer.Rollback(cp);
                }
            }
            catch (FrameOverflowException ex)
            {
                _writer.Rollback(cp);
                LogOverflowRateLimited(
                    $"Overlay frame exceeded {MaxFrameBytes} bytes ({ex.RequestedBytes}); " +
                    $"dropping renderer '{entry.Id}'.");
            }
            catch (Exception ex)
            {
                _log("ERROR", "overlay", $"Renderer '{entry.Id}' threw {ex.GetType().Name}: {ex.Message}");
                _writer.Rollback(cp);
            }
        }

        if (_writer.SawHotkeyCaptureTrueThisFrame)
        {
            _latchedHotkeyCapture = true;
        }
        else if (_latchedHotkeyCapture && rendererDrew)
        {
            _writer.EmitLatchedHotkeyCapture();
        }

        if (sawPassthrough)
        {
            for (int i = 0; i < _latchedPassthroughVks.Count; i++)
            {
                ushort vk = _latchedPassthroughVks[i];
                if (vk != 0 && _framePassthroughSet.Add(vk) && _framePassthroughVks.Count < 255)
                {
                    _framePassthroughVks.Add(vk);
                }
            }

            _latchedPassthroughVks.Clear();
            _latchedPassthroughVks.AddRange(_framePassthroughVks);
            _writer.EmitConsolidatedPassthroughHotkeys(CollectionsMarshal.AsSpan(_framePassthroughVks));
            _hadActivePassthroughHotkeys = _framePassthroughVks.Count > 0;
            drewAny = true;
        }
        else if (rendererDrew && _latchedPassthroughVks.Count > 0)
        {
            _writer.EmitConsolidatedPassthroughHotkeys(CollectionsMarshal.AsSpan(_latchedPassthroughVks));
            _hadActivePassthroughHotkeys = true;
        }
        else if (_hadActivePassthroughHotkeys)
        {
            // Emit one explicit empty SetPassthroughHotkeys clear frame before returning to empty frames
            // so native clears active passthrough bindings immediately when the last hotkey producer stops.
            _writer.EmitConsolidatedPassthroughHotkeys([]);
            _hadActivePassthroughHotkeys = false;
            drewAny = true;
        }

        if (!rendererDrew)
        {
            _latchedHotkeyCapture = false;
            _latchedPassthroughVks.Clear();
            _writer.ClearOneShotLatches();
        }

        if (drewAny)
        {
            ReadOnlySpan<byte> payload = _writer.FinishFrame();
            if (_bridge.OverlaySubmitFrame(payload, ++_frameSeq))
            {
                _lastSubmittedNonEmpty = true;
            }
            else
            {
                LogOverflowRateLimited($"Native overlay rejected frame ({payload.Length} bytes); clearing display.");

                if (_lastSubmittedNonEmpty && _bridge.OverlaySubmitFrame([], ++_frameSeq))
                {
                    _lastSubmittedNonEmpty = false;
                }
            }
        }
        else if (_lastSubmittedNonEmpty && _bridge.OverlaySubmitFrame([], ++_frameSeq))
        {
            _lastSubmittedNonEmpty = false;
            _hadActivePassthroughHotkeys = false;
        }
    }

    private void PollAndDispatchEvents()
    {
        _events.ClearTransient();
        int len = _bridge.OverlayPollEvents(ref _pollScratch);
        if (len <= 0)
        {
            return;
        }

        int pos = 0;
        ReadOnlySpan<byte> span = _pollScratch.AsSpan(0, len);
        while (pos + 8 <= span.Length)
        {
            var kind = (EvtKind)span[pos];
            byte flags = span[pos + 1];
            ushort plen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos + 2, 2));
            uint widgetId = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos + 4, 4));
            pos += 8;
            if (pos + plen > span.Length)
            {
                break;
            }

            ReadOnlySpan<byte> p = span.Slice(pos, plen);
            pos += plen;

            switch (kind)
            {
                case EvtKind.Click:
                    _events.Clicks[widgetId] = (byte)(_events.Clicks.GetValueOrDefault(widgetId) | flags);
                    break;
                case EvtKind.Bool when plen >= 1:
                    _events.Bools[widgetId] = p[0] != 0;
                    break;
                case EvtKind.Int when plen >= 4:
                    _events.Ints[widgetId] = BinaryPrimitives.ReadInt32LittleEndian(p);
                    break;
                case EvtKind.Float when plen >= 4:
                    _events.Floats[widgetId] = BinaryPrimitives.ReadSingleLittleEndian(p);
                    break;
                case EvtKind.Double when plen >= 8:
                    _events.Doubles[widgetId] = BinaryPrimitives.ReadDoubleLittleEndian(p);
                    break;
                case EvtKind.Vec2 when plen >= 8:
                    _events.Vec2s[widgetId] = (
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)));
                    break;
                case EvtKind.Vec3 when plen >= 12:
                    _events.Vec3s[widgetId] = (
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4)));
                    break;
                case EvtKind.Vec4 when plen >= 16:
                    _events.Vec4s[widgetId] = (
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(12, 4)));
                    break;
                case EvtKind.ItemState when plen >= 1:
                    _events.ItemStates[widgetId] = (byte)(_events.ItemStates.GetValueOrDefault(widgetId) | p[0]);
                    break;
                case EvtKind.LayoutVec2 when plen >= 8:
                    _events.PersistentLayout.Set(widgetId, new OverlayVec2(
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4))));
                    break;
                case EvtKind.TableSortSpecs when plen >= 1:
                {
                    int cnt = Math.Min((int)p[0], (plen - 1) / 9);
                    var list = new OverlayTableColumnSortSpec[cnt];
                    for (int i = 0; i < cnt; i++)
                    {
                        int off = 1 + i * 9;
                        short ci = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off, 2));
                        short so = BinaryPrimitives.ReadInt16LittleEndian(p.Slice(off + 2, 2));
                        var dir = (OverlaySortDirection)p[off + 4];
                        uint uid = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(off + 5, 4));
                        list[i] = new OverlayTableColumnSortSpec(ci, uid, so, dir);
                    }

                    _events.PersistentTableSortSpecs.Set(widgetId, new OverlayTableSortSpecs(list, false));
                    _events.DirtySortTables.Add(widgetId);
                    break;
                }
                case EvtKind.ListClipperRange when plen >= 12:
                {
                    int st = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(0, 4));
                    int en = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(4, 4));
                    float rh = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4));
                    _events.PersistentClipperRanges.Set(widgetId, new OverlayListClipperRange(st, en, 0, rh));
                    break;
                }
                case EvtKind.DragDropPayload:
                    _events.DragDropPayloads[widgetId] = (flags, p.ToArray());
                    break;
                case EvtKind.PlotMouseState when plen >= 17:
                    _events.PlotMouseStates[widgetId] = (
                        p[0] != 0,
                        BinaryPrimitives.ReadDoubleLittleEndian(p.Slice(1, 8)),
                        BinaryPrimitives.ReadDoubleLittleEndian(p.Slice(9, 8)));
                    break;
                case EvtKind.TextChanged:
                    _events.TextChanged[widgetId] = Encoding.UTF8.GetString(p);
                    break;
                case EvtKind.TextSubmit:
                    _events.TextSubmitted[widgetId] = Encoding.UTF8.GetString(p);
                    break;
                case EvtKind.TextTab:
                    _events.TextTab[widgetId] = Encoding.UTF8.GetString(p);
                    break;
                case EvtKind.TextHistory when plen >= 1:
                    _events.TextHistory[widgetId] = unchecked((sbyte)p[0]);
                    break;
                case EvtKind.WindowClosed:
                    _events.ClosedWindows.Add(widgetId);
                    break;
                case EvtKind.TabSelected:
                    _events.SelectedTabs.Add(widgetId);
                    break;
                case EvtKind.CollapsingState when plen >= 1:
                {
                    bool open = p[0] != 0;
                    _events.CollapsingStates[widgetId] = open;
                    _events.PersistentTreeStates.Set(widgetId, open);
                    break;
                }
                case EvtKind.CanvasInput when plen >= 32:
                {
                    bool hasV16 = plen >= 53;
                    var incoming = new OverlayCanvasInput(
                        MouseX: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                        MouseY: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)),
                        DragDeltaX: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4)),
                        DragDeltaY: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(12, 4)),
                        Wheel: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(16, 4)),
                        Width: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(20, 4)),
                        Height: BinaryPrimitives.ReadSingleLittleEndian(p.Slice(24, 4)),
                        IsHovered: p[28] != 0,
                        LeftClicked: p[29] != 0,
                        RightClicked: p[30] != 0,
                        IsDragging: p[31] != 0,
                        MiddleClicked: hasV16 && p[48] != 0,
                        DoubleClicked: hasV16 && p[49] != 0,
                        IsRightDragging: hasV16 && p[50] != 0,
                        IsMiddleDragging: hasV16 && p[51] != 0,
                        RightDragDeltaX: hasV16 ? BinaryPrimitives.ReadSingleLittleEndian(p.Slice(32, 4)) : 0f,
                        RightDragDeltaY: hasV16 ? BinaryPrimitives.ReadSingleLittleEndian(p.Slice(36, 4)) : 0f,
                        MiddleDragDeltaX: hasV16 ? BinaryPrimitives.ReadSingleLittleEndian(p.Slice(40, 4)) : 0f,
                        MiddleDragDeltaY: hasV16 ? BinaryPrimitives.ReadSingleLittleEndian(p.Slice(44, 4)) : 0f,
                        KeyModifiers: hasV16 ? (OverlayKeyModifiers)p[52] : OverlayKeyModifiers.None);
                    if (_events.CanvasInputs.TryGetValue(widgetId, out OverlayCanvasInput prev))
                    {
                        bool prevClicked = prev.LeftClicked || prev.RightClicked || prev.MiddleClicked || prev.DoubleClicked;
                        bool curClicked = incoming.LeftClicked || incoming.RightClicked || incoming.MiddleClicked || incoming.DoubleClicked;
                        incoming = incoming with
                        {
                            // Keep exact click coordinates when the pointer moves on a later Present() before Tick().
                            MouseX = prevClicked && !curClicked ? prev.MouseX : incoming.MouseX,
                            MouseY = prevClicked && !curClicked ? prev.MouseY : incoming.MouseY,
                            DragDeltaX = prev.DragDeltaX + incoming.DragDeltaX,
                            DragDeltaY = prev.DragDeltaY + incoming.DragDeltaY,
                            Wheel = prev.Wheel + incoming.Wheel,
                            LeftClicked = prev.LeftClicked || incoming.LeftClicked,
                            RightClicked = prev.RightClicked || incoming.RightClicked,
                            IsDragging = prev.IsDragging || incoming.IsDragging,
                            MiddleClicked = prev.MiddleClicked || incoming.MiddleClicked,
                            DoubleClicked = prev.DoubleClicked || incoming.DoubleClicked,
                            IsRightDragging = prev.IsRightDragging || incoming.IsRightDragging,
                            IsMiddleDragging = prev.IsMiddleDragging || incoming.IsMiddleDragging,
                            RightDragDeltaX = prev.RightDragDeltaX + incoming.RightDragDeltaX,
                            RightDragDeltaY = prev.RightDragDeltaY + incoming.RightDragDeltaY,
                            MiddleDragDeltaX = prev.MiddleDragDeltaX + incoming.MiddleDragDeltaX,
                            MiddleDragDeltaY = prev.MiddleDragDeltaY + incoming.MiddleDragDeltaY,
                            KeyModifiers = prev.KeyModifiers | incoming.KeyModifiers,
                        };
                    }

                    _events.CanvasInputs[widgetId] = incoming;
                    break;
                }
                case EvtKind.VisibilityChanged when plen >= 1:
                    bool vis = p[0] != 0;
                    SafeInvoke(() => VisibilityChanged?.Invoke(vis));
                    break;
                case EvtKind.SnapshotRequested:
                    SafeInvoke(() => SnapshotRequested?.Invoke());
                    break;
                case EvtKind.Shortcut when plen >= 2:
                    var sc = (OverlayShortcut)BinaryPrimitives.ReadUInt16LittleEndian(p);
                    SafeInvoke(() => ShortcutPressed?.Invoke(sc));
                    break;
                case EvtKind.PassthroughHotkey when plen >= 2:
                    ushort pvk = BinaryPrimitives.ReadUInt16LittleEndian(p);
                    SafeInvoke(() => PassthroughHotkeyPressed?.Invoke(pvk));
                    break;
                case EvtKind.CapturedHotkey when plen >= 2:
                    ushort cvk = BinaryPrimitives.ReadUInt16LittleEndian(p);
                    SafeInvoke(() => HotkeyCaptured?.Invoke(cvk));
                    break;
                case EvtKind.TextureFailed:
                {
                    byte reasonCode = (byte)(flags & 0x7F);
                    bool retainedLive = (flags & 0x80) != 0;
                    string reason = reasonCode switch
                    {
                        1 => "limit reached",
                        2 => "GPU allocation failed",
                        3 => "upload failed",
                        _ => $"code {reasonCode}",
                    };
                    string? owner = null;
                    lock (_gate)
                    {
                        if (retainedLive)
                        {
                            _textureOwners.TryGetValue(widgetId, out owner);
                        }
                        else
                        {
                            _textureOwners.Remove(widgetId, out owner);
                            _textureSizes.Remove(widgetId);
                            _textureUploadGen.Remove(widgetId);
                            string? cachedKey = null;
                            foreach (KeyValuePair<string, OverlayTextureHandle> kv in _gameTextureCache)
                            {
                                if (kv.Value.Id == widgetId)
                                {
                                    cachedKey = kv.Key;
                                    break;
                                }
                            }

                            if (cachedKey is not null)
                            {
                                _gameTextureCache.Remove(cachedKey);
                                _gameCacheHolders.Remove(cachedKey);
                            }

                            if (_textureSizes.Count < _bridge.OverlayMaxTextureCount)
                            {
                                _textureLimitWarned = false;
                            }
                        }
                    }

                    if (!retainedLive)
                    {
                        _bridge.OverlayDestroyTexture(widgetId);
                    }

                    string suffix = retainedLive ? " (previous/newer texture retained)" : string.Empty;
                    _log("WARN", "overlay",
                        $"Overlay texture {widgetId} (owner '{owner ?? "unknown"}') " +
                        $"failed on GPU thread: {reason}{suffix}.");
                    break;
                }
                case EvtKind.TexturesInvalidated:
                {
                    uint[] clearedIds;
                    lock (_gate)
                    {
                        _invalidationEpoch++;
                        clearedIds = [.. _textureSizes.Keys];
                        _textureSizes.Clear();
                        _textureOwners.Clear();
                        _textureUploadGen.Clear();
                        _gameTextureCache.Clear();
                        _gameCacheHolders.Clear();
                        _textureLimitWarned = false;
                    }

                    foreach (uint clearedId in clearedIds)
                    {
                        _bridge.OverlayDestroyTexture(clearedId);
                    }

                    if (clearedIds.Length > 0)
                    {
                        _log("WARN", "overlay",
                            $"Graphics backend reset invalidated {clearedIds.Length} " +
                            "dynamic overlay texture(s); mods should re-upload.");
                    }

                    SafeInvoke(() => TexturesInvalidated?.Invoke());
                    break;
                }
                case EvtKind.FontFailed:
                {
                    string reason = flags switch
                    {
                        1 => "limit reached",
                        2 => "invalid TTF/OTF",
                        3 => "file read failed",
                        _ => $"code {flags}",
                    };
                    string? owner = null;
                    lock (_gate)
                    {
                        _fontOwners.Remove(widgetId, out owner);
                        if (_fontOwners.Count < _bridge.OverlayMaxFontCount)
                        {
                            _fontLimitWarned = false;
                        }
                    }

                    _log("WARN", "overlay",
                        $"Overlay font {widgetId} (owner '{owner ?? "unknown"}') failed: {reason}.");
                    break;
                }
            }
        }
    }

    private void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _log("ERROR", "overlay", $"Overlay event listener threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Zero-dependency standard RGBA32 PNG encoder backed by <see cref="ZLibStream"/>.</summary>
    public static byte[] EncodePngRgba32(uint width, uint height, ReadOnlySpan<byte> rgba)
    {
        if (width == 0 || height == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        int stride = checked((int)width * 4);
        int expected = checked(stride * (int)height);
        if (rgba.Length < expected)
        {
            throw new ArgumentException($"Expected {expected} RGBA bytes, got {rgba.Length}.", nameof(rgba));
        }

        using var idat = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] rowBuf = new byte[stride + 1];
            rowBuf[0] = 0; // PNG filter type: None
            for (int y = 0; y < (int)height; y++)
            {
                rgba.Slice(y * stride, stride).CopyTo(rowBuf.AsSpan(1));
                zlib.Write(rowBuf, 0, rowBuf.Length);
            }
        }

        using var png = new MemoryStream((int)idat.Length + 64);
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(0, 4), width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(png, "IHDR"u8, ihdr);
        WritePngChunk(png, "IDAT"u8, idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WritePngChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    /// <summary>Zero-dependency pure-C# PNG decoder producing tightly packed RGBA32 pixels.</summary>
    public static bool TryDecodePngRgba32(ReadOnlySpan<byte> png, out uint width, out uint height, out byte[]? rgba) =>
        PngDecoder.TryDecodeRgba32(png, out width, out height, out rgba);

    /// <summary>
    /// Zero-dependency pure-C# DDS decoder (RGBA8, BGRA8, RGB/Luminance bitmasks, BC1, BC2, BC3, BC4, BC5, BC7)
    /// producing tightly packed RGBA32 pixels.
    /// </summary>
    public static bool TryDecodeDdsRgba32(ReadOnlySpan<byte> dds, out uint width, out uint height, out byte[]? rgba)
    {
        if (DdsCodec.TryDecodeRgba32(dds, out int w, out int h, out byte[]? decoded, MaxTextureDim))
        {
            width = (uint)w;
            height = (uint)h;
            rgba = decoded;
            return true;
        }

        width = 0;
        height = 0;
        rgba = null;
        return false;
    }

    private static bool IsPngSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 8 &&
        data[0] == 137 && data[1] == 80 && data[2] == 78 && data[3] == 71 &&
        data[4] == 13 && data[5] == 10 && data[6] == 26 && data[7] == 10;

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
        stream.Write(lenBytes);
        stream.Write(type);
        stream.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, crc);
        stream.Write(lenBytes);
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }

        return crc;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        List<uint> textureIdsToDestroy = [];
        List<uint> fontIdsToDestroy = [];
        lock (_gate)
        {
            _renderers.Clear();
            _tabs.Clear();
            _sortedTabs = [];
            _controlActions.Clear();
            _pendingFontOps.Clear();
            foreach (uint tid in _textureSizes.Keys)
            {
                if (tid != 0)
                {
                    textureIdsToDestroy.Add(tid);
                }
            }

            foreach (OverlayTextureHandle h in _gameTextureCache.Values)
            {
                if (h.IsValid && !textureIdsToDestroy.Contains(h.Id))
                {
                    textureIdsToDestroy.Add(h.Id);
                }
            }

            foreach (uint fid in _fontOwners.Keys)
            {
                if (fid != 0)
                {
                    fontIdsToDestroy.Add(fid);
                }
            }

            _invalidationEpoch++;
            _gameTextureCache.Clear();
            _gameCacheHolders.Clear();
            _textureSizes.Clear();
            _textureOwners.Clear();
            _textureUploadGen.Clear();
            _fontOwners.Clear();
            _textureLimitWarned = false;
            _fontLimitWarned = false;
        }

        foreach (uint tid in textureIdsToDestroy)
        {
            _bridge.OverlayDestroyTexture(tid);
        }

        if (fontIdsToDestroy.Count > 0)
        {
            _writer.BeginFrame(OverlayState.Empty, _events);
            foreach (uint fid in fontIdsToDestroy)
            {
                _writer.WritePendingFontOp(new PendingFontOp(PendingFontOpKind.Destroy, fid));
            }

            ReadOnlySpan<byte> destroyFrame = _writer.FinishFrame();
            _bridge.OverlaySubmitFrame(destroyFrame, ++_frameSeq);
        }

        _latchedPassthroughVks.Clear();
        _latchedHotkeyCapture = false;
        _writer.ClearOneShotLatches();
        Interlocked.Exchange(ref _latchesDirty, 0);
        _events.ClearAll();
    }

    internal static byte[] BuildSingleWindowFrameForTest(string title, string text)
    {
        var w = new OverlayDrawWriter();
        w.BeginFrame(OverlayState.Empty, new FrameEventMap());
        w.BeginWindow(title);
        w.Text(text);
        w.EndWindow();
        return w.FinishFrame().ToArray();
    }

    internal static uint ComputeWidgetIdForTest(string label)
    {
        var w = new OverlayDrawWriter();
        w.BeginFrame(OverlayState.Empty, new FrameEventMap());
        return w.HashId(label);
    }

    internal sealed class BoundedLruMap<T>(int maxEntries)
    {
        private readonly Dictionary<uint, (T Value, LinkedListNode<uint> Node)> _map = [];
        private readonly LinkedList<uint> _lru = [];

        public int Count => _map.Count;

        public T this[uint key]
        {
            set => Set(key, value);
        }

        public bool TryGetValue(uint key, out T value)
        {
            if (_map.TryGetValue(key, out (T Value, LinkedListNode<uint> Node) entry))
            {
                if (!ReferenceEquals(_lru.First, entry.Node))
                {
                    _lru.Remove(entry.Node);
                    _lru.AddFirst(entry.Node);
                }

                value = entry.Value;
                return true;
            }

            value = default!;
            return false;
        }

        public T GetValueOrDefault(uint key) =>
            TryGetValue(key, out T value) ? value : default!;

        public void Set(uint key, T value)
        {
            if (_map.TryGetValue(key, out (T Value, LinkedListNode<uint> Node) existing))
            {
                _lru.Remove(existing.Node);
                _lru.AddFirst(existing.Node);
                _map[key] = (value, existing.Node);
                return;
            }

            if (_map.Count >= maxEntries && _lru.Last is { } oldest)
            {
                _map.Remove(oldest.Value);
                _lru.RemoveLast();
            }

            LinkedListNode<uint> node = _lru.AddFirst(key);
            _map[key] = (value, node);
        }

        public void Clear()
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    internal sealed class FrameEventMap
    {
        public readonly Dictionary<uint, byte> Clicks = [];
        public readonly Dictionary<uint, bool> Bools = [];
        public readonly Dictionary<uint, int> Ints = [];
        public readonly Dictionary<uint, float> Floats = [];
        public readonly Dictionary<uint, double> Doubles = [];
        public readonly Dictionary<uint, (float X, float Y)> Vec2s = [];
        public readonly Dictionary<uint, (float X, float Y, float Z)> Vec3s = [];
        public readonly Dictionary<uint, (float X, float Y, float Z, float W)> Vec4s = [];
        public readonly Dictionary<uint, byte> ItemStates = [];
        public readonly Dictionary<uint, (byte Flags, byte[] Data)> DragDropPayloads = [];
        public readonly Dictionary<uint, (bool Hovered, double X, double Y)> PlotMouseStates = [];
        public readonly HashSet<uint> DirtySortTables = [];
        public readonly Dictionary<uint, string> TextChanged = [];
        public readonly Dictionary<uint, string> TextSubmitted = [];
        public readonly Dictionary<uint, string> TextTab = [];
        public readonly Dictionary<uint, int> TextHistory = [];
        public readonly HashSet<uint> ClosedWindows = [];
        public readonly HashSet<uint> SelectedTabs = [];
        public readonly Dictionary<uint, bool> CollapsingStates = [];
        public readonly Dictionary<uint, OverlayCanvasInput> CanvasInputs = [];

        // Persistent caches updated on change by native replay.
        internal const int MaxPersistentCacheEntries = 16384;
        public readonly BoundedLruMap<OverlayVec2> PersistentLayout = new(MaxPersistentCacheEntries);
        public readonly BoundedLruMap<OverlayTableSortSpecs> PersistentTableSortSpecs = new(MaxPersistentCacheEntries);
        public readonly BoundedLruMap<OverlayListClipperRange> PersistentClipperRanges = new(MaxPersistentCacheEntries);
        public readonly BoundedLruMap<bool> PersistentTreeStates = new(MaxPersistentCacheEntries);

        public void ClearTransient()
        {
            Clicks.Clear();
            Bools.Clear();
            Ints.Clear();
            Floats.Clear();
            Doubles.Clear();
            Vec2s.Clear();
            Vec3s.Clear();
            Vec4s.Clear();
            ItemStates.Clear();
            DragDropPayloads.Clear();
            PlotMouseStates.Clear();
            DirtySortTables.Clear();
            TextChanged.Clear();
            TextSubmitted.Clear();
            TextTab.Clear();
            TextHistory.Clear();
            ClosedWindows.Clear();
            SelectedTabs.Clear();
            CollapsingStates.Clear();
            CanvasInputs.Clear();
        }

        public void ClearAll()
        {
            ClearTransient();
            PersistentLayout.Clear();
            PersistentTableSortSpecs.Clear();
            PersistentClipperRanges.Clear();
            PersistentTreeStates.Clear();
        }
    }

    private sealed class OverlayDrawWriter : IOverlayDraw
    {
        private byte[] _buf = new byte[65536];
        private int _pos;
        private uint _cmdCount;
        private readonly Stack<int> _skipPatchStack = new(32);
        private readonly Stack<uint> _idStack = new(32);
        private readonly Stack<uint> _tableIdStack = new(8);
        private readonly Stack<uint> _plotIdStack = new(8);
        private readonly List<ushort> _passthroughScratch = new(16);
        private readonly HashSet<uint> _latchedPopupModalOpens = [];
        private readonly Dictionary<uint, int> _latchedKeyboardFocusByItem = [];
        private readonly HashSet<uint> _emittedKeyboardFocusItemsThisFrame = [];
        private readonly List<uint> _popupLatchLog = [];
        private readonly List<(uint Id, bool HadPrev, int PrevOffset)> _focusLatchLog = [];
        private readonly List<uint> _emittedFocusLog = [];
        private int? _pendingKeyboardFocusOffset;
        private bool _latchedHotkeyCaptureActive;
        private int _groupDepth;
        private int _disabledDepth;
        private int _colorDepth;
        private int _varDepth;
        private int _fontDepth;
        private int _clipperDepth;
        private uint _lastItemId;
        private int _minSkipDepth;
        private int _minIdDepth = 1;
        private int _minTableIdDepth;
        private int _minPlotIdDepth;
        private int _minGroupDepth;
        private int _minDisabledDepth;
        private int _minColorDepth;
        private int _minVarDepth;
        private int _minFontDepth;
        private int _minClipperDepth;
        private bool _scopeFault;
        private FrameEventMap _events = new();
        private OverlayState _state = OverlayState.Empty;

        public OverlayState State => _state;
        public float Scale => _state.EffectiveScale > 0.01f ? _state.EffectiveScale : 1.0f;
        public uint CmdCount => _cmdCount;
        public int PassthroughCount => _passthroughScratch.Count;
        public bool Overflowed { get; private set; }
        public bool SawHotkeyCaptureTrueThisFrame { get; private set; }

        public void ClearOneShotLatches()
        {
            _latchedPopupModalOpens.Clear();
            _latchedKeyboardFocusByItem.Clear();
            _emittedKeyboardFocusItemsThisFrame.Clear();
            _popupLatchLog.Clear();
            _focusLatchLog.Clear();
            _emittedFocusLog.Clear();
            _pendingKeyboardFocusOffset = null;
            _latchedHotkeyCaptureActive = false;
        }

        public void EmitLatchedHotkeyCapture()
        {
            WriteHdr(CmdOp.SetHotkeyCapture);
            WriteU8(1);
            SawHotkeyCaptureTrueThisFrame = true;
        }

        public void MarkFaulted() => _scopeFault = true;

        public void CopyPassthroughRange(int start, int end, List<ushort> dst, HashSet<ushort> seen)
        {
            for (int i = start; i < end && i < _passthroughScratch.Count; i++)
            {
                ushort vk = _passthroughScratch[i];
                if (vk != 0 && seen.Add(vk) && dst.Count < 255)
                {
                    dst.Add(vk);
                }
            }
        }

        public void EmitConsolidatedPassthroughHotkeys(ReadOnlySpan<ushort> virtualKeys)
        {
            int count = Math.Min(virtualKeys.Length, 255);
            WriteHdr(CmdOp.SetPassthroughHotkeys);
            WriteU8((byte)count);
            for (int i = 0; i < count; i++)
            {
                WriteU16(virtualKeys[i]);
            }
        }

        public void WritePendingFontOp(PendingFontOp op)
        {
            switch (op.Kind)
            {
                case PendingFontOpKind.Chunk:
                {
                    byte[] data = op.ChunkBytes ?? [];
                    WriteHdr(CmdOp.RegisterFontChunk);
                    WriteU32(op.FontId);
                    WriteU32(op.TotalBytes);
                    WriteU32(op.Offset);
                    WriteU32((uint)data.Length);
                    if (data.Length > 0)
                    {
                        Ensure(data.Length);
                        data.CopyTo(_buf.AsSpan(_pos));
                        _pos += data.Length;
                    }

                    break;
                }
                case PendingFontOpKind.Commit:
                    WriteHdr(CmdOp.CommitFont);
                    WriteU32(op.FontId);
                    WriteF32(op.SizePixels);
                    WriteU8((byte)op.GlyphRange);
                    WriteU8(op.MergeMode ? (byte)1 : (byte)0);
                    WriteU32(op.CustomMin);
                    WriteU32(op.CustomMax);
                    break;
                case PendingFontOpKind.File:
                    WriteHdr(CmdOp.RegisterFontFile);
                    WriteU32(op.FontId);
                    WriteF32(op.SizePixels);
                    WriteU8((byte)op.GlyphRange);
                    WriteU8(op.MergeMode ? (byte)1 : (byte)0);
                    WriteU32(op.CustomMin);
                    WriteU32(op.CustomMax);
                    WriteStr(op.FilePath);
                    break;
                case PendingFontOpKind.Destroy:
                    WriteHdr(CmdOp.DestroyFont);
                    WriteU32(op.FontId);
                    break;
            }
        }

        public WriterCheckpoint EnterGuardedScope()
        {
            var cp = new WriterCheckpoint(
                _pos, _cmdCount,
                _skipPatchStack.Count, _idStack.Count, _tableIdStack.Count, _plotIdStack.Count,
                _groupDepth, _disabledDepth, _colorDepth, _varDepth, _fontDepth, _clipperDepth,
                _passthroughScratch.Count, _lastItemId,
                _popupLatchLog.Count, _focusLatchLog.Count, _emittedFocusLog.Count,
                _latchedHotkeyCaptureActive, SawHotkeyCaptureTrueThisFrame,
                _minSkipDepth, _minIdDepth, _minTableIdDepth, _minPlotIdDepth,
                _minGroupDepth, _minDisabledDepth, _minColorDepth, _minVarDepth, _minFontDepth, _minClipperDepth,
                _scopeFault);
            _minSkipDepth = _skipPatchStack.Count;
            _minIdDepth = _idStack.Count;
            _minTableIdDepth = _tableIdStack.Count;
            _minPlotIdDepth = _plotIdStack.Count;
            _minGroupDepth = _groupDepth;
            _minDisabledDepth = _disabledDepth;
            _minColorDepth = _colorDepth;
            _minVarDepth = _varDepth;
            _minFontDepth = _fontDepth;
            _minClipperDepth = _clipperDepth;
            _scopeFault = false;
            return cp;
        }

        public bool HasScopeMismatch(WriterCheckpoint cp) =>
            _scopeFault ||
            _skipPatchStack.Count != cp.SkipDepth ||
            _idStack.Count != cp.IdDepth ||
            _tableIdStack.Count != cp.TableIdDepth ||
            _plotIdStack.Count != cp.PlotIdDepth ||
            _groupDepth != cp.GroupDepth ||
            _disabledDepth != cp.DisabledDepth ||
            _colorDepth != cp.ColorDepth ||
            _varDepth != cp.VarDepth ||
            _fontDepth != cp.FontDepth ||
            _clipperDepth != cp.ClipperDepth;

        public void LeaveGuardedScope(WriterCheckpoint cp)
        {
            _minSkipDepth = cp.PrevMinSkip;
            _minIdDepth = cp.PrevMinId;
            _minTableIdDepth = cp.PrevMinTableId;
            _minPlotIdDepth = cp.PrevMinPlotId;
            _minGroupDepth = cp.PrevMinGroup;
            _minDisabledDepth = cp.PrevMinDisabled;
            _minColorDepth = cp.PrevMinColor;
            _minVarDepth = cp.PrevMinVar;
            _minFontDepth = cp.PrevMinFont;
            _minClipperDepth = cp.PrevMinClipper;
            _scopeFault = cp.PrevScopeFault;
            _pendingKeyboardFocusOffset = null;
        }

        public void Rollback(WriterCheckpoint cp)
        {
            _pos = cp.Pos;
            _cmdCount = cp.CmdCount;
            Overflowed = false;
            while (_skipPatchStack.Count > cp.SkipDepth)
            {
                _skipPatchStack.Pop();
            }

            while (_idStack.Count > cp.IdDepth)
            {
                _idStack.Pop();
            }

            while (_tableIdStack.Count > cp.TableIdDepth)
            {
                _tableIdStack.Pop();
            }

            while (_plotIdStack.Count > cp.PlotIdDepth)
            {
                _plotIdStack.Pop();
            }

            if (_passthroughScratch.Count > cp.PassthroughCount)
            {
                _passthroughScratch.RemoveRange(cp.PassthroughCount, _passthroughScratch.Count - cp.PassthroughCount);
            }

            for (int i = _popupLatchLog.Count - 1; i >= cp.PopupLatchLogCount; i--)
            {
                _latchedPopupModalOpens.Remove(_popupLatchLog[i]);
            }

            if (_popupLatchLog.Count > cp.PopupLatchLogCount)
            {
                _popupLatchLog.RemoveRange(cp.PopupLatchLogCount, _popupLatchLog.Count - cp.PopupLatchLogCount);
            }

            for (int i = _focusLatchLog.Count - 1; i >= cp.FocusLatchLogCount; i--)
            {
                (uint id, bool hadPrev, int prevOffset) = _focusLatchLog[i];
                if (hadPrev)
                {
                    _latchedKeyboardFocusByItem[id] = prevOffset;
                }
                else
                {
                    _latchedKeyboardFocusByItem.Remove(id);
                }
            }

            if (_focusLatchLog.Count > cp.FocusLatchLogCount)
            {
                _focusLatchLog.RemoveRange(cp.FocusLatchLogCount, _focusLatchLog.Count - cp.FocusLatchLogCount);
            }

            for (int i = _emittedFocusLog.Count - 1; i >= cp.EmittedFocusLogCount; i--)
            {
                _emittedKeyboardFocusItemsThisFrame.Remove(_emittedFocusLog[i]);
            }

            if (_emittedFocusLog.Count > cp.EmittedFocusLogCount)
            {
                _emittedFocusLog.RemoveRange(cp.EmittedFocusLogCount, _emittedFocusLog.Count - cp.EmittedFocusLogCount);
            }

            _latchedHotkeyCaptureActive = cp.PrevLatchedHotkeyCaptureActive;
            SawHotkeyCaptureTrueThisFrame = cp.PrevSawHotkeyCaptureTrueThisFrame;

            _groupDepth = cp.GroupDepth;
            _disabledDepth = cp.DisabledDepth;
            _colorDepth = cp.ColorDepth;
            _varDepth = cp.VarDepth;
            _fontDepth = cp.FontDepth;
            _clipperDepth = cp.ClipperDepth;
            _lastItemId = cp.LastItemId;
            _pendingKeyboardFocusOffset = null;
            LeaveGuardedScope(cp);
        }

        public void BeginFrame(OverlayState state, FrameEventMap events)
        {
            _state = state;
            _events = events;
            _pos = 0;
            _cmdCount = 0;
            Overflowed = false;
            SawHotkeyCaptureTrueThisFrame = false;
            _emittedKeyboardFocusItemsThisFrame.Clear();
            _popupLatchLog.Clear();
            _focusLatchLog.Clear();
            _emittedFocusLog.Clear();
            _pendingKeyboardFocusOffset = null;
            _skipPatchStack.Clear();
            _idStack.Clear();
            _idStack.Push(2166136261u); // FNV-1a offset basis
            _tableIdStack.Clear();
            _plotIdStack.Clear();
            _passthroughScratch.Clear();
            _groupDepth = 0;
            _disabledDepth = 0;
            _colorDepth = 0;
            _varDepth = 0;
            _fontDepth = 0;
            _clipperDepth = 0;
            _lastItemId = 0;
            _minSkipDepth = 0;
            _minIdDepth = 1;
            _minTableIdDepth = 0;
            _minPlotIdDepth = 0;
            _minGroupDepth = 0;
            _minDisabledDepth = 0;
            _minColorDepth = 0;
            _minVarDepth = 0;
            _minFontDepth = 0;
            _minClipperDepth = 0;
            _scopeFault = false;
            WriteU32(CmdMagic);
            WriteU32(0); // patched in FinishFrame
        }

        public void UnwindToRoot()
        {
            while (_skipPatchStack.Count > 0)
            {
                PatchSkip(_skipPatchStack.Pop());
            }

            while (_idStack.Count > 1)
            {
                _idStack.Pop();
            }

            _tableIdStack.Clear();
            _plotIdStack.Clear();
        }

        public ReadOnlySpan<byte> FinishFrame()
        {
            UnwindToRoot();
            BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(4, 4), _cmdCount);
            return _buf.AsSpan(0, _pos);
        }

        private void Ensure(int extra)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(extra);
            long needed = (long)_pos + extra;
            if (needed <= _buf.Length)
            {
                return;
            }

            if (needed > MaxFrameBytes)
            {
                Overflowed = true;
                throw new FrameOverflowException(needed);
            }

            long next = _buf.Length;
            while (next < needed)
            {
                next *= 2;
            }

            if (next > MaxFrameBytes)
            {
                next = MaxFrameBytes;
            }

            Array.Resize(ref _buf, (int)next);
        }

        private void WriteHdr(CmdOp op)
        {
            Ensure(4);
            _buf[_pos++] = (byte)op;
            _buf[_pos++] = 0;
            _buf[_pos++] = 0;
            _buf[_pos++] = 0;
            _cmdCount++;
        }

        private void WriteU8(byte v) { Ensure(1); _buf[_pos++] = v; }
        private void WriteI8(sbyte v) { Ensure(1); _buf[_pos++] = unchecked((byte)v); }
        private void WriteU16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_pos, 2), v); _pos += 2; }
        private void WriteU32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_pos, 4), v); _pos += 4; }
        private void WriteI32(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos, 4), v); _pos += 4; }
        private void WriteF32(float v) { Ensure(4); BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos, 4), v); _pos += 4; }
        private void WriteF64(double v) { Ensure(8); BinaryPrimitives.WriteDoubleLittleEndian(_buf.AsSpan(_pos, 8), v); _pos += 8; }

        private void WriteFloatSpan(ReadOnlySpan<float> values, int count)
        {
            if (count <= 0)
            {
                return;
            }

            Ensure(count * 4);
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos, 4), values[i]);
                _pos += 4;
            }
        }

        private void WriteStr(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                WriteU16(0);
                return;
            }

            int byteCount = Encoding.UTF8.GetByteCount(text);
            if (byteCount > ushort.MaxValue)
            {
                byte[] full = Encoding.UTF8.GetBytes(text);
                int clamp = ushort.MaxValue;
                while (clamp > 0 && (full[clamp] & 0xC0) == 0x80)
                {
                    clamp--;
                }

                WriteU16((ushort)clamp);
                Ensure(clamp);
                full.AsSpan(0, clamp).CopyTo(_buf.AsSpan(_pos));
                _pos += clamp;
                return;
            }

            WriteU16((ushort)byteCount);
            Ensure(byteCount);
            Encoding.UTF8.GetBytes(text, _buf.AsSpan(_pos, byteCount));
            _pos += byteCount;
        }

        private int ReserveSkip()
        {
            int off = _pos;
            WriteU32(0);
            _skipPatchStack.Push(off);
            return off;
        }

        private void PatchSkip(int off)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(off, 4), (uint)_pos);
        }

        private bool TryPopId()
        {
            if (_idStack.Count > _minIdDepth)
            {
                _idStack.Pop();
                return true;
            }

            _scopeFault = true;
            return false;
        }

        private bool TryPopAndPatchSkip()
        {
            if (_skipPatchStack.Count > _minSkipDepth)
            {
                PatchSkip(_skipPatchStack.Pop());
                return true;
            }

            _scopeFault = true;
            return false;
        }

        private void PopAndPatchSkip() => _ = TryPopAndPatchSkip();

        internal uint HashId(string label)
        {
            uint h = _idStack.Count > 0 ? _idStack.Peek() : 2166136261u;
            if (string.IsNullOrEmpty(label))
            {
                return h;
            }

            int triple = label.LastIndexOf("###", StringComparison.Ordinal);
            ReadOnlySpan<char> slice = triple >= 0 ? label.AsSpan(triple) : label.AsSpan();
            int byteCount = Encoding.UTF8.GetByteCount(slice);
            Span<byte> utf8 = byteCount <= 256 ? stackalloc byte[byteCount] : new byte[byteCount];
            Encoding.UTF8.GetBytes(slice, utf8);
            foreach (byte b in utf8)
            {
                h ^= b;
                h *= 16777619u;
            }

            return h == 0 ? 1u : h;
        }

        private uint HashWidgetId(string label)
        {
            uint id = HashId(label);
            if (string.IsNullOrEmpty(label))
            {
                _pendingKeyboardFocusOffset = null;
                return id;
            }

            if (_pendingKeyboardFocusOffset is int pendingOffset)
            {
                bool hadPrev = _latchedKeyboardFocusByItem.TryGetValue(id, out int prevOffset);
                _focusLatchLog.Add((id, hadPrev, prevOffset));
                _latchedKeyboardFocusByItem[id] = pendingOffset;
                if (_emittedKeyboardFocusItemsThisFrame.Add(id))
                {
                    _emittedFocusLog.Add(id);
                }

                _pendingKeyboardFocusOffset = null;
            }
            else if (_latchedKeyboardFocusByItem.TryGetValue(id, out int latchedOffset)
                && _emittedKeyboardFocusItemsThisFrame.Add(id))
            {
                _emittedFocusLog.Add(id);
                WriteHdr(CmdOp.SetKeyboardFocusHere);
                WriteI32(latchedOffset);
            }

            return id;
        }

        private uint HashInt(int val)
        {
            uint h = _idStack.Count > 0 ? _idStack.Peek() : 2166136261u;
            h ^= unchecked((uint)val);
            h *= 16777619u;
            return h == 0 ? 1u : h;
        }

        private static uint HashMix(uint seed, uint a, uint b = 0u)
        {
            uint h = seed ^ a;
            h *= 16777619u;
            h ^= b;
            h *= 16777619u;
            return h == 0 ? 1u : h;
        }

        public void SetPassthroughHotkeys(ReadOnlySpan<ushort> virtualKeys)
        {
            int count = Math.Min(virtualKeys.Length, 255);
            for (int i = 0; i < count; i++)
            {
                if (virtualKeys[i] != 0)
                {
                    _passthroughScratch.Add(virtualKeys[i]);
                }
            }
        }

        public void SetHotkeyCapture(bool capturing)
        {
            if (capturing)
            {
                SawHotkeyCaptureTrueThisFrame = true;
                _latchedHotkeyCaptureActive = true;
            }

            bool effective = capturing || _latchedHotkeyCaptureActive;
            WriteHdr(CmdOp.SetHotkeyCapture);
            WriteU8(effective ? (byte)1 : (byte)0);
        }

        public void SetNextWindowPos(float x, float y, OverlayCond cond = OverlayCond.FirstUseEver, float pivotX = 0f, float pivotY = 0f)
        {
            WriteHdr(CmdOp.SetNextWindowPos);
            WriteF32(x); WriteF32(y); WriteU8((byte)cond); WriteF32(pivotX); WriteF32(pivotY);
        }

        public void SetNextWindowSize(float width, float height, OverlayCond cond = OverlayCond.FirstUseEver)
        {
            WriteHdr(CmdOp.SetNextWindowSize);
            WriteF32(width); WriteF32(height); WriteU8((byte)cond);
        }

        public void SetNextWindowSizeConstraints(float minW, float minH, float maxW, float maxH)
        {
            WriteHdr(CmdOp.SetNextWindowConstraints);
            WriteF32(minW); WriteF32(minH); WriteF32(maxW); WriteF32(maxH);
        }

        public void SetNextWindowBgAlpha(float alpha)
        {
            WriteHdr(CmdOp.SetNextWindowBgAlpha);
            WriteF32(alpha);
        }

        public void SetNextItemWidth(float width)
        {
            WriteHdr(CmdOp.SetNextItemWidth);
            WriteF32(width);
        }

        public void SetKeyboardFocusHere(int offset = 0)
        {
            _pendingKeyboardFocusOffset = offset;
            WriteHdr(CmdOp.SetKeyboardFocusHere);
            WriteI32(offset);
        }

        public void SetScrollHereY(float centerYRatio = 1.0f)
        {
            WriteHdr(CmdOp.SetScrollHereY);
            WriteF32(centerYRatio);
        }

        public bool BeginWindow(string title, ref bool open, OverlayWindowFlags flags = OverlayWindowFlags.None)
        {
            uint id = HashId(title);
            if (_events.ClosedWindows.Contains(id))
            {
                open = false;
            }

            WriteHdr(CmdOp.BeginWindow);
            ReserveSkip();
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU8(1);
            WriteStr(title);
            _idStack.Push(id);
            return open;
        }

        public void BeginWindow(string title, OverlayWindowFlags flags = OverlayWindowFlags.None)
        {
            uint id = HashId(title);
            WriteHdr(CmdOp.BeginWindow);
            ReserveSkip();
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU8(0);
            WriteStr(title);
            _idStack.Push(id);
        }

        public void EndWindow()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndWindow);
            PopAndPatchSkip();
        }

        public void BeginChild(string id, float width = 0f, float height = 0f, OverlayChildFlags childFlags = OverlayChildFlags.None, OverlayWindowFlags windowFlags = OverlayWindowFlags.None)
        {
            uint hid = HashId(id);
            WriteHdr(CmdOp.BeginChild);
            ReserveSkip();
            WriteU32(hid);
            WriteF32(width);
            WriteF32(height);
            WriteU32((uint)childFlags);
            WriteU32((uint)windowFlags);
            WriteStr(id);
            _idStack.Push(hid);
        }

        public void EndChild()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndChild);
            PopAndPatchSkip();
        }

        public void BeginTabBar(string id, uint flags = 0)
        {
            uint hid = HashId(id);
            WriteHdr(CmdOp.BeginTabBar);
            ReserveSkip();
            WriteU32(flags);
            WriteStr(id);
            _idStack.Push(hid);
        }

        public void EndTabBar()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndTabBar);
            PopAndPatchSkip();
        }

        public bool BeginTabItem(string label, OverlayTabItemFlags flags = OverlayTabItemFlags.None)
        {
            uint hid = HashWidgetId(label);
            _lastItemId = hid;
            WriteHdr(CmdOp.BeginTabItem);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteStr(label);
            _idStack.Push(hid);
            return _events.SelectedTabs.Contains(hid);
        }

        public void EndTabItem()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndTabItem);
            PopAndPatchSkip();
        }

        public void BeginTable(string id, int columns, OverlayTableFlags flags = OverlayTableFlags.DataTable, float outerWidth = 0f, float outerHeight = 0f)
        {
            uint hid = HashId(id);
            WriteHdr(CmdOp.BeginTable);
            ReserveSkip();
            WriteU32(hid);
            WriteI32(columns);
            WriteU32((uint)flags);
            WriteF32(outerWidth);
            WriteF32(outerHeight);
            WriteStr(id);
            _idStack.Push(hid);
            _tableIdStack.Push(hid);
        }

        public void TableSetupColumn(string label, OverlayTableColumnFlags flags = OverlayTableColumnFlags.None, float initWidthOrWeight = 0f)
        {
            WriteHdr(CmdOp.TableSetupColumn);
            WriteU32((uint)flags);
            WriteF32(initWidthOrWeight);
            WriteStr(label);
        }

        public void TableSetupColumn(string label, OverlayTableColumnFlags flags, float initWidthOrWeight, uint userId)
        {
            WriteHdr(CmdOp.TableSetupColumnEx);
            WriteU32((uint)flags);
            WriteF32(initWidthOrWeight);
            WriteU32(userId);
            WriteStr(label);
        }

        public void TableSetupScrollFreeze(int cols, int rows)
        {
            WriteHdr(CmdOp.TableSetupScrollFreeze);
            WriteI32(cols);
            WriteI32(rows);
        }

        public void TableHeadersRow() => WriteHdr(CmdOp.TableHeadersRow);

        public void TableNextRow(uint rowFlags = 0, float minRowHeight = 0f)
        {
            WriteHdr(CmdOp.TableNextRow);
            WriteU32(rowFlags);
            WriteF32(minRowHeight);
        }

        public void TableNextColumn() => WriteHdr(CmdOp.TableNextColumn);

        public void TableSetColumnIndex(int columnIndex)
        {
            WriteHdr(CmdOp.TableSetColumnIndex);
            WriteI32(columnIndex);
        }

        public OverlayTableSortSpecs TableGetSortSpecs()
        {
            uint tid = _tableIdStack.Count > 0 ? _tableIdStack.Peek() : 0u;
            WriteHdr(CmdOp.TableGetSortSpecs);
            WriteU32(tid);
            if (_events.PersistentTableSortSpecs.TryGetValue(tid, out OverlayTableSortSpecs? specs))
            {
                return _events.DirtySortTables.Contains(tid) ? specs with { IsDirty = true } : specs;
            }

            return OverlayTableSortSpecs.Empty;
        }

        public void TableSetBgColor(OverlayTableBgTarget target, uint abgr, int columnIndex = -1)
        {
            WriteHdr(CmdOp.TableSetBgColor);
            WriteI32((int)target);
            WriteU32(abgr);
            WriteI32(columnIndex);
        }

        public void EndTable()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth || _tableIdStack.Count <= _minTableIdDepth)
            {
                _scopeFault = true;
                return;
            }

            _tableIdStack.Pop();
            _idStack.Pop();
            WriteHdr(CmdOp.EndTable);
            PopAndPatchSkip();
        }

        public bool BeginCollapsingHeader(string label, OverlayTreeNodeFlags flags = OverlayTreeNodeFlags.None, bool? forceOpen = null)
        {
            uint hid = HashWidgetId(label);
            _lastItemId = hid;
            WriteHdr(CmdOp.BeginCollapsingHeader);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteI8(forceOpen.HasValue ? (forceOpen.Value ? (sbyte)1 : (sbyte)0) : (sbyte)-1);
            WriteStr(label);
            return _events.CollapsingStates.TryGetValue(hid, out bool toggled) && toggled;
        }

        public void EndCollapsingHeader()
        {
            WriteHdr(CmdOp.EndCollapsingHeader);
            PopAndPatchSkip();
        }

        public bool BeginTreeNode(string label, OverlayTreeNodeFlags flags = OverlayTreeNodeFlags.None, bool? forceOpen = null)
        {
            uint hid = HashWidgetId(label);
            _lastItemId = hid;
            WriteHdr(CmdOp.BeginTreeNode);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteI8(forceOpen.HasValue ? (forceOpen.Value ? (sbyte)1 : (sbyte)0) : (sbyte)-1);
            WriteStr(label);
            _idStack.Push(hid);
            if (forceOpen.HasValue)
            {
                _events.PersistentTreeStates[hid] = forceOpen.Value;
                return forceOpen.Value;
            }

            if (_events.PersistentTreeStates.TryGetValue(hid, out bool isOpen))
            {
                return isOpen;
            }

            return (flags & OverlayTreeNodeFlags.DefaultOpen) != 0;
        }

        public void EndTreeNode()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndTreeNode);
            PopAndPatchSkip();
        }

        public void BeginGroup() { _groupDepth++; WriteHdr(CmdOp.BeginGroup); }
        public void EndGroup()
        {
            if (_groupDepth <= _minGroupDepth) { _scopeFault = true; return; }
            _groupDepth--;
            WriteHdr(CmdOp.EndGroup);
        }

        public void BeginMenuBar()
        {
            WriteHdr(CmdOp.BeginMenuBar);
            ReserveSkip();
        }

        public void EndMenuBar()
        {
            WriteHdr(CmdOp.EndMenuBar);
            PopAndPatchSkip();
        }

        public void BeginMainMenuBar()
        {
            WriteHdr(CmdOp.BeginMainMenuBar);
            ReserveSkip();
        }

        public void EndMainMenuBar()
        {
            WriteHdr(CmdOp.EndMainMenuBar);
            PopAndPatchSkip();
        }

        public void BeginMenu(string label, bool enabled = true)
        {
            uint hid = HashWidgetId(label);
            _lastItemId = hid;
            WriteHdr(CmdOp.BeginMenu);
            ReserveSkip();
            WriteU8(enabled ? (byte)1 : (byte)0);
            WriteStr(label);
            _idStack.Push(hid);
        }

        public void EndMenu()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndMenu);
            PopAndPatchSkip();
        }

        public bool MenuItem(string label, string? shortcut = null, bool selected = false, bool enabled = true)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.MenuItem);
            WriteU32(id);
            WriteU8(selected ? (byte)1 : (byte)0);
            WriteU8(enabled ? (byte)1 : (byte)0);
            WriteStr(label);
            WriteStr(shortcut);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool MenuItem(string label, string? shortcut, ref bool selected, bool enabled = true)
        {
            if (!MenuItem(label, shortcut, selected, enabled))
            {
                return false;
            }

            selected = !selected;
            return true;
        }

        public bool BeginPopupModal(string title, bool openNow = false, OverlayWindowFlags flags = OverlayWindowFlags.AlwaysAutoResize)
        {
            uint hid = HashId(title);
            if (openNow && _latchedPopupModalOpens.Add(hid))
            {
                _popupLatchLog.Add(hid);
            }

            bool effectiveOpen = openNow || _latchedPopupModalOpens.Contains(hid);
            WriteHdr(CmdOp.BeginPopupModal);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteU8(effectiveOpen ? (byte)1 : (byte)0);
            WriteStr(title);
            _idStack.Push(hid);
            return _events.ClosedWindows.Contains(hid);
        }

        public void OpenPopup(string id, OverlayPopupFlags flags = OverlayPopupFlags.None)
        {
            WriteHdr(CmdOp.OpenPopup);
            WriteU32((uint)flags);
            WriteStr(id);
        }

        public void BeginPopup(string id, OverlayWindowFlags flags = OverlayWindowFlags.None)
        {
            uint hid = HashId(id);
            WriteHdr(CmdOp.BeginPopup);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteStr(id);
            _idStack.Push(hid);
        }

        public void BeginPopupContextItem(string? id = null, OverlayPopupFlags flags = OverlayPopupFlags.None)
        {
            uint hid = HashId(string.IsNullOrEmpty(id) ? "##ctx_item" : id);
            WriteHdr(CmdOp.BeginPopupContextItem);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteStr(id);
            _idStack.Push(hid);
        }

        public void BeginPopupContextWindow(string? id = null, OverlayPopupFlags flags = OverlayPopupFlags.None)
        {
            uint hid = HashId(string.IsNullOrEmpty(id) ? "##ctx_win" : id);
            WriteHdr(CmdOp.BeginPopupContextWindow);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteStr(id);
            _idStack.Push(hid);
        }

        public void CloseCurrentPopup() => WriteHdr(CmdOp.CloseCurrentPopup);

        public void EndPopup()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndPopup);
            PopAndPatchSkip();
        }

        public void BeginItemTooltip()
        {
            WriteHdr(CmdOp.BeginItemTooltip);
            ReserveSkip();
        }

        public void BeginTooltip()
        {
            WriteHdr(CmdOp.BeginTooltip);
            ReserveSkip();
        }

        public void EndTooltip()
        {
            WriteHdr(CmdOp.EndTooltip);
            PopAndPatchSkip();
        }

        public void BeginDragDropSource(OverlayDragDropFlags flags = OverlayDragDropFlags.None)
        {
            WriteHdr(CmdOp.BeginDragDropSource);
            ReserveSkip();
            WriteU32((uint)flags);
        }

        public void SetDragDropPayload(string type, ReadOnlySpan<byte> payload)
        {
            int len = Math.Min(payload.Length, MaxDndPayloadBytes);
            WriteHdr(CmdOp.SetDragDropPayload);
            WriteStr(type);
            WriteU16((ushort)len);
            if (len > 0)
            {
                Ensure(len);
                payload.Slice(0, len).CopyTo(_buf.AsSpan(_pos));
                _pos += len;
            }
        }

        public void EndDragDropSource()
        {
            WriteHdr(CmdOp.EndDragDropSource);
            PopAndPatchSkip();
        }

        public void BeginDragDropTarget()
        {
            WriteHdr(CmdOp.BeginDragDropTarget);
            ReserveSkip();
        }

        public bool AcceptDragDropPayload(string type, out byte[]? payload, OverlayDragDropFlags flags = OverlayDragDropFlags.None)
        {
            uint id = HashId("##dnd:" + type);
            WriteHdr(CmdOp.AcceptDragDropPayload);
            WriteU32(id);
            WriteU32((uint)flags);
            WriteStr(type);
            if (_events.DragDropPayloads.TryGetValue(id, out (byte Flags, byte[] Data) hit))
            {
                bool allowPreview = (flags & OverlayDragDropFlags.AcceptBeforeDelivery) != 0;
                if ((hit.Flags & 1) != 0 || (allowPreview && (hit.Flags & 2) != 0))
                {
                    payload = hit.Data;
                    return true;
                }
            }

            payload = null;
            return false;
        }

        public void EndDragDropTarget()
        {
            WriteHdr(CmdOp.EndDragDropTarget);
            PopAndPatchSkip();
        }

        public OverlayListClipperRange BeginListClipper(string id, int itemCount, float itemHeight = 0f)
        {
            int count = Math.Max(0, itemCount);
            uint hid = HashId(id);
            int start;
            int end;
            float resolvedHeight;
            if (_events.PersistentClipperRanges.TryGetValue(hid, out OverlayListClipperRange cached))
            {
                start = Math.Clamp(cached.DisplayStart, 0, count);
                end = Math.Clamp(cached.DisplayEnd, start, count);
                resolvedHeight = itemHeight > 0f ? itemHeight : (cached.ItemHeight > 0f ? cached.ItemHeight : 20f * Scale);
            }
            else
            {
                start = 0;
                end = Math.Min(count, 64);
                resolvedHeight = itemHeight > 0f ? itemHeight : 20f * Scale;
            }

            _clipperDepth++;
            WriteHdr(CmdOp.BeginListClipper);
            WriteU32(hid);
            WriteI32(count);
            WriteI32(start);
            WriteI32(end);
            WriteF32(itemHeight);
            return new OverlayListClipperRange(start, end, count, resolvedHeight);
        }

        public void EndListClipper()
        {
            if (_clipperDepth <= _minClipperDepth) { _scopeFault = true; return; }
            _clipperDepth--;
            WriteHdr(CmdOp.EndListClipper);
        }

        public void BeginDisabled(bool disabled = true)
        {
            _disabledDepth++;
            WriteHdr(CmdOp.BeginDisabled);
            WriteU8(disabled ? (byte)1 : (byte)0);
        }

        public void EndDisabled()
        {
            if (_disabledDepth <= _minDisabledDepth) { _scopeFault = true; return; }
            _disabledDepth--;
            WriteHdr(CmdOp.EndDisabled);
        }

        public void SameLine(float offsetFromStartX = 0f, float spacing = -1f)
        {
            WriteHdr(CmdOp.SameLine);
            WriteF32(offsetFromStartX);
            WriteF32(spacing);
        }

        public void Separator() => WriteHdr(CmdOp.Separator);

        public void SeparatorText(string label)
        {
            WriteHdr(CmdOp.SeparatorText);
            WriteStr(label);
        }

        public void Spacing() => WriteHdr(CmdOp.Spacing);

        public void Dummy(float width, float height)
        {
            WriteHdr(CmdOp.Dummy);
            WriteF32(width);
            WriteF32(height);
        }

        public void Indent(float width = 0f)
        {
            WriteHdr(CmdOp.Indent);
            WriteF32(width);
        }

        public void Unindent(float width = 0f)
        {
            WriteHdr(CmdOp.Unindent);
            WriteF32(width);
        }

        public void PushId(int id)
        {
            uint h = HashInt(id);
            _idStack.Push(h);
            WriteHdr(CmdOp.PushId);
            WriteU32(h);
        }

        public void PushId(string id)
        {
            uint h = HashId(id);
            _idStack.Push(h);
            WriteHdr(CmdOp.PushId);
            WriteU32(h);
        }

        public void PopId()
        {
            if (!TryPopId()) return;
            WriteHdr(CmdOp.PopId);
        }

        public void PushStyleColor(int imguiColIndex, uint abgr)
        {
            _colorDepth++;
            WriteHdr(CmdOp.PushStyleColor);
            WriteI32(imguiColIndex);
            WriteU32(abgr);
        }

        public void PushStyleColor(OverlayStyleColor color, uint abgr) => PushStyleColor((int)color, abgr);

        public void PopStyleColor(int count = 1)
        {
            if (count < 0 || _colorDepth - count < _minColorDepth) { _scopeFault = true; return; }
            _colorDepth -= count;
            WriteHdr(CmdOp.PopStyleColor);
            WriteI32(count);
        }

        public void PushStyleVar(int imguiStyleVarIndex, float value)
        {
            _varDepth++;
            WriteHdr(CmdOp.PushStyleVarFloat);
            WriteI32(imguiStyleVarIndex);
            WriteF32(value);
        }

        public void PushStyleVar(int imguiStyleVarIndex, float x, float y)
        {
            _varDepth++;
            WriteHdr(CmdOp.PushStyleVarVec2);
            WriteI32(imguiStyleVarIndex);
            WriteF32(x);
            WriteF32(y);
        }

        public void PushStyleVar(OverlayStyleVar styleVar, float value) => PushStyleVar((int)styleVar, value);
        public void PushStyleVar(OverlayStyleVar styleVar, float x, float y) => PushStyleVar((int)styleVar, x, y);

        public void PopStyleVar(int count = 1)
        {
            if (count < 0 || _varDepth - count < _minVarDepth) { _scopeFault = true; return; }
            _varDepth -= count;
            WriteHdr(CmdOp.PopStyleVar);
            WriteI32(count);
        }

        public void PushFont(OverlayFontHandle font, float fontSizePixels = 0f)
        {
            _fontDepth++;
            WriteHdr(CmdOp.PushFont);
            WriteU32(font.Id);
            WriteF32(fontSizePixels);
        }

        public void PopFont()
        {
            if (_fontDepth <= _minFontDepth) { _scopeFault = true; return; }
            _fontDepth--;
            WriteHdr(CmdOp.PopFont);
        }

        public void SetWindowFontScale(float scale)
        {
            WriteHdr(CmdOp.SetWindowFontScale);
            WriteF32(scale);
        }

        public void SetCursorPosX(float x) { WriteHdr(CmdOp.SetCursorPosX); WriteF32(x); }
        public void SetCursorPosY(float y) { WriteHdr(CmdOp.SetCursorPosY); WriteF32(y); }

        public void Text(string text)
        {
            _lastItemId = HashId(text);
            WriteHdr(CmdOp.Text);
            WriteStr(text);
        }

        public void TextColored(uint abgr, string text)
        {
            _lastItemId = HashId(text);
            WriteHdr(CmdOp.TextColored);
            WriteU32(abgr);
            WriteStr(text);
        }

        public void TextWrapped(string text, uint? abgr = null)
        {
            _lastItemId = HashId(text);
            WriteHdr(CmdOp.TextWrapped);
            WriteU32(abgr ?? 0xFFFFFFFFu);
            WriteU8(abgr.HasValue ? (byte)1 : (byte)0);
            WriteStr(text);
        }

        public void TextDisabled(string text)
        {
            _lastItemId = HashId(text);
            WriteHdr(CmdOp.TextDisabled);
            WriteStr(text);
        }

        public void BulletText(string text)
        {
            _lastItemId = HashId(text);
            WriteHdr(CmdOp.BulletText);
            WriteStr(text);
        }

        public void ProgressBar(float fraction, float width = -1f, float height = 0f, string? overlay = null)
        {
            _lastItemId = HashId(overlay ?? "##progress");
            WriteHdr(CmdOp.ProgressBar);
            WriteF32(fraction);
            WriteF32(width);
            WriteF32(height);
            WriteStr(overlay);
        }

        public void BadgeChip(string label, uint backgroundAbgr, uint foregroundAbgr)
        {
            _lastItemId = HashId(label);
            WriteHdr(CmdOp.BadgeChip);
            WriteU32(backgroundAbgr);
            WriteU32(foregroundAbgr);
            WriteStr(label);
        }

        public bool Button(string label, float width = 0f, float height = 0f)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.Button);
            WriteU32(id);
            WriteF32(width);
            WriteF32(height);
            WriteStr(label);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool SmallButton(string label)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.SmallButton);
            WriteU32(id);
            WriteStr(label);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool CopyButton(string label, string textToCopy)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.CopyButton);
            WriteU32(id);
            WriteStr(label);
            WriteStr(textToCopy);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool Checkbox(string label, ref bool value)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Bools.TryGetValue(id, out bool next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.Checkbox);
            WriteU32(id);
            WriteU8(value ? (byte)1 : (byte)0);
            WriteStr(label);
            return changed;
        }

        public bool Selectable(string label, bool selected = false, OverlaySelectableFlags flags = OverlaySelectableFlags.None, float width = 0f, float height = 0f) =>
            SelectableEx(label, selected, flags, width, height).Clicked;

        public OverlaySelectableResult SelectableEx(
            string label,
            bool selected = false,
            OverlaySelectableFlags flags = OverlaySelectableFlags.None,
            float width = 0f,
            float height = 0f)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.Selectable);
            WriteU32(id);
            WriteU8(selected ? (byte)1 : (byte)0);
            WriteU32((uint)flags);
            WriteF32(width);
            WriteF32(height);
            WriteStr(label);
            byte f = _events.Clicks.GetValueOrDefault(id);
            return new OverlaySelectableResult((f & 1) != 0, (f & 2) != 0, (f & 4) != 0);
        }

        public bool RadioButton(string label, bool active)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.RadioButton);
            WriteU32(id);
            WriteU8(active ? (byte)1 : (byte)0);
            WriteStr(label);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool RadioButton(string label, ref int currentValue, int buttonValue)
        {
            if (!RadioButton(label, currentValue == buttonValue))
            {
                return false;
            }

            currentValue = buttonValue;
            return true;
        }

        public OverlayInputTextResult InputText(
            string label,
            ref string value,
            string? hint = null,
            int maxLength = 512,
            OverlayInputTextFlags flags = OverlayInputTextFlags.None,
            bool forceSetBuffer = false)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            OverlayInputTextResult res = ReadInputTextEvents(id, ref value);
            WriteHdr(CmdOp.InputText);
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU16((ushort)Math.Clamp(maxLength, 16, 65535));
            WriteU8(forceSetBuffer ? (byte)1 : (byte)0);
            WriteStr(label);
            WriteStr(hint);
            WriteStr(value);
            return res;
        }

        public OverlayInputTextResult InputTextMultiline(
            string label,
            ref string value,
            float width = 0f,
            float height = 0f,
            int maxLength = 4096,
            OverlayInputTextFlags flags = OverlayInputTextFlags.None,
            bool forceSetBuffer = false)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            OverlayInputTextResult res = ReadInputTextEvents(id, ref value);
            WriteHdr(CmdOp.InputTextMultiline);
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU16((ushort)Math.Clamp(maxLength, 16, 65535));
            WriteU8(forceSetBuffer ? (byte)1 : (byte)0);
            WriteF32(width);
            WriteF32(height);
            WriteStr(label);
            WriteStr(value);
            return res;
        }

        private OverlayInputTextResult ReadInputTextEvents(uint id, ref string value)
        {
            bool changed = false;
            bool submitted = false;
            bool tabPressed = false;
            int histDelta = 0;

            if (_events.TextSubmitted.TryGetValue(id, out string? sub))
            {
                value = sub;
                submitted = true;
            }
            else if (_events.TextChanged.TryGetValue(id, out string? edited))
            {
                value = edited;
                changed = true;
            }

            if (_events.TextTab.TryGetValue(id, out string? tabText))
            {
                value = tabText;
                tabPressed = true;
            }

            if (_events.TextHistory.TryGetValue(id, out int hd))
            {
                histDelta = hd;
            }

            return new OverlayInputTextResult(changed, submitted, tabPressed, histDelta);
        }

        public bool SliderFloat(string label, ref float value, float min, float max, string format = "%.2f")
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Floats.TryGetValue(id, out float next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.SliderFloat);
            WriteU32(id);
            WriteF32(value);
            WriteF32(min);
            WriteF32(max);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool SliderInt(string label, ref int value, int min, int max, string format = "%d")
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Ints.TryGetValue(id, out int next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.SliderInt);
            WriteU32(id);
            WriteI32(value);
            WriteI32(min);
            WriteI32(max);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool InputInt(string label, ref int value, int step = 1)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Ints.TryGetValue(id, out int next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.InputInt);
            WriteU32(id);
            WriteI32(value);
            WriteI32(step);
            WriteStr(label);
            return changed;
        }

        public bool InputFloat(
            string label,
            ref float value,
            float step = 0f,
            float stepFast = 0f,
            string format = "%.3f",
            OverlayInputTextFlags flags = OverlayInputTextFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Floats.TryGetValue(id, out float next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.InputFloat);
            WriteU32(id);
            WriteF32(value);
            WriteF32(step);
            WriteF32(stepFast);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool InputDouble(
            string label,
            ref double value,
            double step = 0.0,
            double stepFast = 0.0,
            string format = "%.6f",
            OverlayInputTextFlags flags = OverlayInputTextFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Doubles.TryGetValue(id, out double next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.InputDouble);
            WriteU32(id);
            WriteF64(value);
            WriteF64(step);
            WriteF64(stepFast);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool DragFloat(
            string label,
            ref float value,
            float speed = 1f,
            float min = 0f,
            float max = 0f,
            string format = "%.3f",
            OverlaySliderFlags flags = OverlaySliderFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Floats.TryGetValue(id, out float next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.DragFloat);
            WriteU32(id);
            WriteF32(value);
            WriteF32(speed);
            WriteF32(min);
            WriteF32(max);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool DragInt(
            string label,
            ref int value,
            float speed = 1f,
            int min = 0,
            int max = 0,
            string format = "%d",
            OverlaySliderFlags flags = OverlaySliderFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Ints.TryGetValue(id, out int next))
            {
                value = next;
                changed = true;
            }

            WriteHdr(CmdOp.DragInt);
            WriteU32(id);
            WriteI32(value);
            WriteF32(speed);
            WriteI32(min);
            WriteI32(max);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool DragFloat2(
            string label,
            ref float x,
            ref float y,
            float speed = 1f,
            float min = 0f,
            float max = 0f,
            string format = "%.3f",
            OverlaySliderFlags flags = OverlaySliderFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec2s.TryGetValue(id, out (float X, float Y) next))
            {
                x = next.X;
                y = next.Y;
                changed = true;
            }

            WriteHdr(CmdOp.DragFloat2);
            WriteU32(id);
            WriteF32(x); WriteF32(y);
            WriteF32(speed); WriteF32(min); WriteF32(max);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool DragFloat3(
            string label,
            ref float x,
            ref float y,
            ref float z,
            float speed = 1f,
            float min = 0f,
            float max = 0f,
            string format = "%.3f",
            OverlaySliderFlags flags = OverlaySliderFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec3s.TryGetValue(id, out (float X, float Y, float Z) next))
            {
                x = next.X;
                y = next.Y;
                z = next.Z;
                changed = true;
            }

            WriteHdr(CmdOp.DragFloat3);
            WriteU32(id);
            WriteF32(x); WriteF32(y); WriteF32(z);
            WriteF32(speed); WriteF32(min); WriteF32(max);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool SliderFloat2(
            string label,
            ref float x,
            ref float y,
            float min,
            float max,
            string format = "%.2f",
            OverlaySliderFlags flags = OverlaySliderFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec2s.TryGetValue(id, out (float X, float Y) next))
            {
                x = next.X;
                y = next.Y;
                changed = true;
            }

            WriteHdr(CmdOp.SliderFloat2);
            WriteU32(id);
            WriteF32(x); WriteF32(y);
            WriteF32(min); WriteF32(max);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool SliderFloat3(
            string label,
            ref float x,
            ref float y,
            ref float z,
            float min,
            float max,
            string format = "%.2f",
            OverlaySliderFlags flags = OverlaySliderFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec3s.TryGetValue(id, out (float X, float Y, float Z) next))
            {
                x = next.X;
                y = next.Y;
                z = next.Z;
                changed = true;
            }

            WriteHdr(CmdOp.SliderFloat3);
            WriteU32(id);
            WriteF32(x); WriteF32(y); WriteF32(z);
            WriteF32(min); WriteF32(max);
            WriteU32((uint)flags);
            WriteStr(label);
            WriteStr(format);
            return changed;
        }

        public bool ColorEdit3(
            string label,
            ref float r,
            ref float g,
            ref float b,
            OverlayColorEditFlags flags = OverlayColorEditFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec3s.TryGetValue(id, out (float X, float Y, float Z) next))
            {
                r = next.X;
                g = next.Y;
                b = next.Z;
                changed = true;
            }

            WriteHdr(CmdOp.ColorEdit3);
            WriteU32(id);
            WriteF32(r); WriteF32(g); WriteF32(b);
            WriteU32((uint)flags);
            WriteStr(label);
            return changed;
        }

        public bool ColorEdit4(
            string label,
            ref float r,
            ref float g,
            ref float b,
            ref float a,
            OverlayColorEditFlags flags = OverlayColorEditFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec4s.TryGetValue(id, out (float X, float Y, float Z, float W) next))
            {
                r = next.X;
                g = next.Y;
                b = next.Z;
                a = next.W;
                changed = true;
            }

            WriteHdr(CmdOp.ColorEdit4);
            WriteU32(id);
            WriteF32(r); WriteF32(g); WriteF32(b); WriteF32(a);
            WriteU32((uint)flags);
            WriteStr(label);
            return changed;
        }

        public bool ColorPicker4(
            string label,
            ref float r,
            ref float g,
            ref float b,
            ref float a,
            OverlayColorEditFlags flags = OverlayColorEditFlags.None)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Vec4s.TryGetValue(id, out (float X, float Y, float Z, float W) next))
            {
                r = next.X;
                g = next.Y;
                b = next.Z;
                a = next.W;
                changed = true;
            }

            WriteHdr(CmdOp.ColorPicker4);
            WriteU32(id);
            WriteF32(r); WriteF32(g); WriteF32(b); WriteF32(a);
            WriteU32((uint)flags);
            WriteStr(label);
            return changed;
        }

        public bool ColorButton(
            string id,
            float r,
            float g,
            float b,
            float a = 1f,
            OverlayColorEditFlags flags = OverlayColorEditFlags.None,
            float width = 0f,
            float height = 0f)
        {
            uint hid = HashWidgetId(id);
            _lastItemId = hid;
            WriteHdr(CmdOp.ColorButton);
            WriteU32(hid);
            WriteF32(r); WriteF32(g); WriteF32(b); WriteF32(a);
            WriteU32((uint)flags);
            WriteF32(width); WriteF32(height);
            WriteStr(id);
            return _events.Clicks.TryGetValue(hid, out byte f) && (f & 1) != 0;
        }

        public bool Combo(string label, ref int selectedIndex, IReadOnlyList<string> items)
        {
            uint id = HashWidgetId(label);
            _lastItemId = id;
            bool changed = false;
            if (_events.Ints.TryGetValue(id, out int next) && next >= 0 && next < items.Count)
            {
                selectedIndex = next;
                changed = true;
            }

            int count = Math.Min(items.Count, ushort.MaxValue);
            WriteHdr(CmdOp.Combo);
            WriteU32(id);
            WriteI32(selectedIndex);
            WriteStr(label);
            WriteU16((ushort)count);
            for (int i = 0; i < count; i++)
            {
                WriteStr(items[i]);
            }

            return changed;
        }

        public void Image(OverlayTextureHandle texture, float width, float height, float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f)
        {
            _lastItemId = HashInt(unchecked((int)texture.Id));
            WriteHdr(CmdOp.Image);
            WriteU32(texture.Id);
            WriteF32(width); WriteF32(height);
            WriteF32(uv0X); WriteF32(uv0Y); WriteF32(uv1X); WriteF32(uv1Y);
        }

        public void Image(
            OverlayTextureHandle texture,
            float width,
            float height,
            uint tintAbgr,
            uint bgAbgr = 0u,
            float uv0X = 0f,
            float uv0Y = 0f,
            float uv1X = 1f,
            float uv1Y = 1f)
        {
            _lastItemId = HashInt(unchecked((int)texture.Id));
            WriteHdr(CmdOp.ImageTinted);
            WriteU32(texture.Id);
            WriteF32(width); WriteF32(height);
            WriteF32(uv0X); WriteF32(uv0Y); WriteF32(uv1X); WriteF32(uv1Y);
            WriteU32(bgAbgr);
            WriteU32(tintAbgr);
        }

        public bool ImageButton(
            string id,
            OverlayTextureHandle texture,
            float width,
            float height,
            uint bgAbgr = 0u,
            uint tintAbgr = 0xFFFFFFFFu,
            float uv0X = 0f,
            float uv0Y = 0f,
            float uv1X = 1f,
            float uv1Y = 1f)
        {
            uint hid = HashWidgetId(id);
            _lastItemId = hid;
            WriteHdr(CmdOp.ImageButton);
            WriteU32(hid);
            WriteU32(texture.Id);
            WriteF32(width); WriteF32(height);
            WriteF32(uv0X); WriteF32(uv0Y); WriteF32(uv1X); WriteF32(uv1Y);
            WriteU32(bgAbgr);
            WriteU32(tintAbgr);
            WriteStr(id);
            return _events.Clicks.TryGetValue(hid, out byte f) && (f & 1) != 0;
        }

        public bool ArrowButton(string id, OverlayDir direction)
        {
            uint hid = HashWidgetId(id);
            _lastItemId = hid;
            WriteHdr(CmdOp.ArrowButton);
            WriteU32(hid);
            WriteI32((int)direction);
            WriteStr(id);
            return _events.Clicks.TryGetValue(hid, out byte f) && (f & 1) != 0;
        }

        private byte ProbeItem(OverlayHoveredFlags hoveredFlags)
        {
            uint seed = _idStack.Count > 0 ? _idStack.Peek() : 2166136261u;
            uint pid = HashMix(seed, _lastItemId, (uint)hoveredFlags ^ 0x50524F42u);
            WriteHdr(CmdOp.ProbeItemState);
            WriteU32(pid);
            WriteU32((uint)hoveredFlags);
            return _events.ItemStates.GetValueOrDefault(pid);
        }

        public bool IsItemHovered(OverlayHoveredFlags flags = OverlayHoveredFlags.None) =>
            (ProbeItem(flags) & (1 << 0)) != 0;

        public bool IsItemActive() =>
            (ProbeItem(OverlayHoveredFlags.None) & (1 << 1)) != 0;

        public bool IsItemEdited() =>
            (ProbeItem(OverlayHoveredFlags.None) & (1 << 2)) != 0;

        public bool IsItemClicked(OverlayMouseButton button = OverlayMouseButton.Left)
        {
            byte bits = ProbeItem(OverlayHoveredFlags.None);
            return button switch
            {
                OverlayMouseButton.Left => (bits & (1 << 3)) != 0,
                OverlayMouseButton.Right => (bits & (1 << 4)) != 0,
                OverlayMouseButton.Middle => (bits & (1 << 5)) != 0,
                _ => false,
            };
        }

        private OverlayVec2 QueryLayoutKind(byte kind)
        {
            uint seed = _idStack.Count > 0 ? _idStack.Peek() : 2166136261u;
            uint qid = HashMix(seed, 0x4C415954u, kind);
            WriteHdr(CmdOp.QueryLayout);
            WriteU32(qid);
            WriteU8(kind);
            return _events.PersistentLayout.GetValueOrDefault(qid);
        }

        public OverlayVec2 GetContentRegionAvail() => QueryLayoutKind(0);
        public OverlayVec2 GetWindowPos() => QueryLayoutKind(1);
        public OverlayVec2 GetWindowSize() => QueryLayoutKind(2);

        public OverlayVec2 CalcTextSize(string text, float wrapWidth = 0f)
        {
            uint qid = HashMix(HashId(text ?? string.Empty), 0x54585453u, (uint)BitConverter.SingleToInt32Bits(wrapWidth));
            WriteHdr(CmdOp.QueryTextSize);
            WriteU32(qid);
            WriteF32(wrapWidth);
            WriteStr(text);
            if (_events.PersistentLayout.TryGetValue(qid, out OverlayVec2 cached))
            {
                return cached;
            }

            return EstimateTextSize(text, wrapWidth, Scale);
        }

        private static OverlayVec2 EstimateTextSize(string? text, float wrapWidth, float scale)
        {
            if (string.IsNullOrEmpty(text))
            {
                return new OverlayVec2(0f, 16f * scale);
            }

            float charW = 7.5f * scale;
            float lineH = 17f * scale;
            int maxCols = 0;
            int lines = 1;
            int curCols = 0;
            int wrapCols = wrapWidth > charW ? (int)(wrapWidth / charW) : 0;
            foreach (char ch in text)
            {
                if (ch == '\n')
                {
                    if (curCols > maxCols) maxCols = curCols;
                    curCols = 0;
                    lines++;
                }
                else
                {
                    curCols++;
                    if (wrapCols > 0 && curCols > wrapCols)
                    {
                        if (curCols > maxCols) maxCols = curCols;
                        curCols = 1;
                        lines++;
                    }
                }
            }

            if (curCols > maxCols) maxCols = curCols;
            return new OverlayVec2(maxCols * charW, lines * lineH);
        }

        public OverlayCanvasInput BeginCanvas(string id, float width, float height, uint backgroundAbgr)
        {
            uint hid = HashId(id);
            _lastItemId = hid;
            WriteHdr(CmdOp.BeginCanvas);
            ReserveSkip();
            WriteU32(hid);
            WriteF32(width);
            WriteF32(height);
            WriteU32(backgroundAbgr);
            return _events.CanvasInputs.TryGetValue(hid, out OverlayCanvasInput ci) ? ci : default;
        }

        public void CanvasImage(OverlayTextureHandle texture, float x0, float y0, float x1, float y1, uint tintAbgr = 0xFFFFFFFFu, float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f)
        {
            WriteHdr(CmdOp.CanvasImage);
            WriteU32(texture.Id);
            WriteF32(x0); WriteF32(y0); WriteF32(x1); WriteF32(y1);
            WriteF32(uv0X); WriteF32(uv0Y); WriteF32(uv1X); WriteF32(uv1Y);
            WriteU32(tintAbgr);
        }

        public void CanvasLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f)
        {
            WriteHdr(CmdOp.CanvasLine);
            WriteF32(x0); WriteF32(y0); WriteF32(x1); WriteF32(y1); WriteU32(abgr); WriteF32(thickness);
        }

        public void CanvasRect(float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f)
        {
            WriteHdr(CmdOp.CanvasRect);
            WriteF32(x0); WriteF32(y0); WriteF32(x1); WriteF32(y1); WriteU32(abgr); WriteU8(filled ? (byte)1 : (byte)0); WriteF32(thickness);
        }

        public void CanvasCircle(float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f)
        {
            WriteHdr(CmdOp.CanvasCircle);
            WriteF32(cx); WriteF32(cy); WriteF32(radius); WriteU32(abgr); WriteU8(filled ? (byte)1 : (byte)0); WriteF32(thickness);
        }

        public void CanvasTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true)
        {
            WriteHdr(CmdOp.CanvasTriangle);
            WriteF32(x0); WriteF32(y0); WriteF32(x1); WriteF32(y1); WriteF32(x2); WriteF32(y2); WriteU32(abgr); WriteU8(filled ? (byte)1 : (byte)0);
        }

        public void CanvasText(float x, float y, uint abgr, string text)
        {
            WriteHdr(CmdOp.CanvasText);
            WriteF32(x); WriteF32(y); WriteU32(abgr); WriteStr(text);
        }

        public void EndCanvas()
        {
            WriteHdr(CmdOp.EndCanvas);
            PopAndPatchSkip();
        }

        public void BeginScreenDraw(OverlayDrawLayer layer = OverlayDrawLayer.Background)
        {
            WriteHdr(CmdOp.BeginScreenDraw);
            ReserveSkip();
            WriteU8((byte)layer);
        }

        public void EndScreenDraw()
        {
            WriteHdr(CmdOp.EndScreenDraw);
            PopAndPatchSkip();
        }

        public void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f) =>
            CanvasLine(x0, y0, x1, y1, abgr, thickness);

        public void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f, float rounding = 0f)
        {
            WriteHdr(CmdOp.DrawRectEx);
            WriteF32(x0); WriteF32(y0); WriteF32(x1); WriteF32(y1);
            WriteU32(abgr);
            WriteU8(filled ? (byte)1 : (byte)0);
            WriteF32(thickness);
            WriteF32(rounding);
        }

        public void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f, int segments = 0)
        {
            WriteHdr(CmdOp.DrawCircleEx);
            WriteF32(cx); WriteF32(cy); WriteF32(radius);
            WriteU32(abgr);
            WriteU8(filled ? (byte)1 : (byte)0);
            WriteF32(thickness);
            WriteI32(segments);
        }

        public void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true, float thickness = 1.5f)
        {
            WriteHdr(CmdOp.DrawTriangleEx);
            WriteF32(x0); WriteF32(y0); WriteF32(x1); WriteF32(y1); WriteF32(x2); WriteF32(y2);
            WriteU32(abgr);
            WriteU8(filled ? (byte)1 : (byte)0);
            WriteF32(thickness);
        }

        public void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness = 1f, bool closed = false)
        {
            int count = Math.Min(Math.Min(xs.Length, ys.Length), 16384);
            WriteHdr(CmdOp.DrawPolyline);
            WriteU32((uint)count);
            WriteU32(abgr);
            WriteF32(thickness);
            WriteU8(closed ? (byte)1 : (byte)0);
            WriteFloatSpan(xs, count);
            WriteFloatSpan(ys, count);
        }

        public void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr)
        {
            int count = Math.Min(Math.Min(xs.Length, ys.Length), 16384);
            WriteHdr(CmdOp.DrawConvexPolyFilled);
            WriteU32((uint)count);
            WriteU32(abgr);
            WriteFloatSpan(xs, count);
            WriteFloatSpan(ys, count);
        }

        public void DrawBezierCubic(
            float x0, float y0,
            float x1, float y1,
            float x2, float y2,
            float x3, float y3,
            uint abgr,
            float thickness = 1f,
            int numSegments = 0)
        {
            WriteHdr(CmdOp.DrawBezierCubic);
            WriteF32(x0); WriteF32(y0);
            WriteF32(x1); WriteF32(y1);
            WriteF32(x2); WriteF32(y2);
            WriteF32(x3); WriteF32(y3);
            WriteU32(abgr);
            WriteF32(thickness);
            WriteI32(numSegments);
        }

        public void DrawText(float x, float y, uint abgr, string text, float fontScale = 1f)
        {
            WriteHdr(CmdOp.DrawTextScaled);
            WriteF32(x); WriteF32(y);
            WriteU32(abgr);
            WriteF32(fontScale);
            WriteStr(text);
        }

        public void DrawImage(
            OverlayTextureHandle texture,
            float x0, float y0,
            float x1, float y1,
            uint tintAbgr = 0xFFFFFFFFu,
            float uv0X = 0f, float uv0Y = 0f,
            float uv1X = 1f, float uv1Y = 1f) =>
            CanvasImage(texture, x0, y0, x1, y1, tintAbgr, uv0X, uv0Y, uv1X, uv1Y);

        public void BeginPlot(string title, float width = -1f, float height = 160f, string? xLabel = null, string? yLabel = null, bool autoFit = true, double yMin = 0.0, double yMax = 0.0, uint plotFlags = 0)
        {
            uint pid = HashId(title);
            WriteHdr(CmdOp.BeginPlot);
            ReserveSkip();
            WriteF32(width);
            WriteF32(height);
            WriteU32(plotFlags);
            WriteU8(autoFit ? (byte)1 : (byte)0);
            WriteF64(yMin);
            WriteF64(yMax);
            WriteStr(title);
            WriteStr(xLabel);
            WriteStr(yLabel);
            _plotIdStack.Push(pid);
        }

        public void BeginPlot(
            string title,
            float width,
            float height,
            OverlayPlotFlags flags,
            string? xLabel = null,
            string? yLabel = null,
            bool autoFit = true,
            double xMin = 0.0,
            double xMax = 0.0,
            double yMin = 0.0,
            double yMax = 0.0,
            OverlayPlotAxisScale xScale = OverlayPlotAxisScale.Linear,
            OverlayPlotAxisScale yScale = OverlayPlotAxisScale.Linear,
            string? y2Label = null,
            double y2Min = 0.0,
            double y2Max = 0.0,
            OverlayPlotAxisScale y2Scale = OverlayPlotAxisScale.Linear)
        {
            uint pid = HashId(title);
            bool hasY2 = !string.IsNullOrEmpty(y2Label) || y2Max > y2Min || y2Scale != OverlayPlotAxisScale.Linear;
            WriteHdr(CmdOp.BeginPlotEx);
            ReserveSkip();
            WriteU32(pid);
            WriteF32(width);
            WriteF32(height);
            WriteU32((uint)flags);
            WriteU8(autoFit ? (byte)1 : (byte)0);
            WriteF64(xMin);
            WriteF64(xMax);
            WriteF64(yMin);
            WriteF64(yMax);
            WriteU8((byte)xScale);
            WriteU8((byte)yScale);
            WriteU8(hasY2 ? (byte)1 : (byte)0);
            WriteF64(y2Min);
            WriteF64(y2Max);
            WriteU8((byte)y2Scale);
            WriteStr(title);
            WriteStr(xLabel);
            WriteStr(yLabel);
            WriteStr(y2Label);
            _plotIdStack.Push(pid);
        }

        public void PlotSetupAxis(
            OverlayPlotAxis axis,
            string? label = null,
            OverlayPlotAxisFlags flags = OverlayPlotAxisFlags.None,
            OverlayPlotAxisScale scale = OverlayPlotAxisScale.Linear)
        {
            WriteHdr(CmdOp.PlotSetupAxis);
            WriteU8((byte)axis);
            WriteU32((uint)flags);
            WriteU8((byte)scale);
            WriteStr(label);
        }

        public void PlotSetupAxisLimits(OverlayPlotAxis axis, double min, double max, OverlayCond cond = OverlayCond.Once)
        {
            WriteHdr(CmdOp.PlotSetupAxisLimits);
            WriteU8((byte)axis);
            WriteF64(min);
            WriteF64(max);
            WriteU8((byte)cond);
        }

        public void PlotSetAxis(OverlayPlotAxis axis)
        {
            WriteHdr(CmdOp.PlotSetAxis);
            WriteU8((byte)axis);
        }

        public void PlotLine(string label, ReadOnlySpan<float> values, uint abgr, bool shaded = false, float xStart = 0f, float xStep = 1f)
        {
            int count = Math.Min(values.Length, 100_000);
            WriteHdr(CmdOp.PlotLine);
            WriteU32(abgr);
            WriteU8(shaded ? (byte)1 : (byte)0);
            WriteU32((uint)count);
            WriteF32(xStart);
            WriteF32(xStep);
            WriteFloatSpan(values, count);
            WriteStr(label);
        }

        public void PlotLine(
            string label,
            ReadOnlySpan<float> values,
            uint abgr,
            bool shaded,
            float fillAlpha,
            float xStart = 0f,
            float xStep = 1f,
            float lineWeight = 1f,
            OverlayPlotMarker marker = OverlayPlotMarker.None,
            float markerSize = 4f)
        {
            int count = Math.Min(values.Length, 100_000);
            WriteHdr(CmdOp.PlotLineEx);
            WriteU32(abgr);
            WriteU8(shaded ? (byte)1 : (byte)0);
            WriteF32(fillAlpha);
            WriteF32(lineWeight);
            WriteI8((sbyte)marker);
            WriteF32(markerSize);
            WriteU32((uint)count);
            WriteF32(xStart);
            WriteF32(xStep);
            WriteFloatSpan(values, count);
            WriteStr(label);
        }

        public void PlotLineXY(string label, ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr)
        {
            int count = Math.Min(Math.Min(xs.Length, ys.Length), 100_000);
            WriteHdr(CmdOp.PlotLineXY);
            WriteU32(abgr);
            WriteU32((uint)count);
            WriteFloatSpan(xs, count);
            WriteFloatSpan(ys, count);
            WriteStr(label);
        }

        public void PlotBars(
            string label,
            ReadOnlySpan<float> values,
            uint abgr,
            double barSize = 0.67,
            double shift = 0.0,
            bool horizontal = false,
            float fillAlpha = 0.85f)
        {
            int count = Math.Min(values.Length, 100_000);
            WriteHdr(CmdOp.PlotBars);
            WriteU32(abgr);
            WriteF32(fillAlpha);
            WriteU8(horizontal ? (byte)1 : (byte)0);
            WriteF64(barSize);
            WriteF64(shift);
            WriteU32((uint)count);
            WriteFloatSpan(values, count);
            WriteStr(label);
        }

        public void PlotBarsXY(
            string label,
            ReadOnlySpan<float> xs,
            ReadOnlySpan<float> ys,
            uint abgr,
            double barSize = 0.67,
            bool horizontal = false,
            float fillAlpha = 0.85f)
        {
            int count = Math.Min(Math.Min(xs.Length, ys.Length), 100_000);
            WriteHdr(CmdOp.PlotBarsXY);
            WriteU32(abgr);
            WriteF32(fillAlpha);
            WriteU8(horizontal ? (byte)1 : (byte)0);
            WriteF64(barSize);
            WriteU32((uint)count);
            WriteFloatSpan(xs, count);
            WriteFloatSpan(ys, count);
            WriteStr(label);
        }

        public void PlotScatter(
            string label,
            ReadOnlySpan<float> xs,
            ReadOnlySpan<float> ys,
            uint abgr,
            OverlayPlotMarker marker = OverlayPlotMarker.Circle,
            float markerSize = 4f,
            float fillAlpha = 1f)
        {
            int count = Math.Min(Math.Min(xs.Length, ys.Length), 100_000);
            WriteHdr(CmdOp.PlotScatter);
            WriteU32(abgr);
            WriteF32(fillAlpha);
            WriteI8((sbyte)marker);
            WriteF32(markerSize);
            WriteU32((uint)count);
            WriteFloatSpan(xs, count);
            WriteFloatSpan(ys, count);
            WriteStr(label);
        }

        public void PlotHistogram(
            string label,
            ReadOnlySpan<float> values,
            uint abgr,
            int bins = -2,
            double barScale = 1.0,
            double rangeMin = 0.0,
            double rangeMax = 0.0,
            OverlayPlotHistogramFlags flags = OverlayPlotHistogramFlags.None,
            float fillAlpha = 0.75f)
        {
            int count = Math.Min(values.Length, 100_000);
            WriteHdr(CmdOp.PlotHistogram);
            WriteU32(abgr);
            WriteF32(fillAlpha);
            WriteI32(bins);
            WriteF64(barScale);
            WriteF64(rangeMin);
            WriteF64(rangeMax);
            WriteU32((uint)flags);
            WriteU32((uint)count);
            WriteFloatSpan(values, count);
            WriteStr(label);
        }

        public void PlotHeatmap(
            string label,
            ReadOnlySpan<float> values,
            int rows,
            int cols,
            double scaleMin = 0.0,
            double scaleMax = 0.0,
            string? labelFormat = "%.1f",
            double boundsMinX = 0.0,
            double boundsMinY = 0.0,
            double boundsMaxX = 1.0,
            double boundsMaxY = 1.0,
            OverlayPlotColormap colormap = OverlayPlotColormap.Viridis)
        {
            long expected = (rows > 0 && cols > 0) ? (long)rows * cols : 0;
            int count = expected > 0 && expected <= 100_000 && expected <= values.Length ? (int)expected : 0;
            WriteHdr(CmdOp.PlotHeatmap);
            WriteI32(rows);
            WriteI32(cols);
            WriteF64(scaleMin);
            WriteF64(scaleMax);
            WriteF64(boundsMinX);
            WriteF64(boundsMinY);
            WriteF64(boundsMaxX);
            WriteF64(boundsMaxY);
            WriteI32((int)colormap);
            WriteU32((uint)count);
            WriteFloatSpan(values, count);
            WriteStr(label);
            WriteStr(labelFormat);
        }

        public void PlotStairs(
            string label,
            ReadOnlySpan<float> values,
            uint abgr,
            bool shaded = false,
            bool preStep = false,
            float xStart = 0f,
            float xStep = 1f,
            float fillAlpha = 0.25f)
        {
            int count = Math.Min(values.Length, 100_000);
            WriteHdr(CmdOp.PlotStairs);
            WriteU32(abgr);
            WriteU8(shaded ? (byte)1 : (byte)0);
            WriteU8(preStep ? (byte)1 : (byte)0);
            WriteF32(fillAlpha);
            WriteU32((uint)count);
            WriteF32(xStart);
            WriteF32(xStep);
            WriteFloatSpan(values, count);
            WriteStr(label);
        }

        public void PlotShaded(
            string label,
            ReadOnlySpan<float> xs,
            ReadOnlySpan<float> ys1,
            ReadOnlySpan<float> ys2,
            uint abgr,
            float fillAlpha = 0.25f)
        {
            int count = Math.Min(Math.Min(xs.Length, Math.Min(ys1.Length, ys2.Length)), 100_000);
            WriteHdr(CmdOp.PlotShaded);
            WriteU32(abgr);
            WriteF32(fillAlpha);
            WriteU32((uint)count);
            WriteFloatSpan(xs, count);
            WriteFloatSpan(ys1, count);
            WriteFloatSpan(ys2, count);
            WriteStr(label);
        }

        public void PlotShaded(
            string label,
            ReadOnlySpan<float> values,
            double yRef,
            uint abgr,
            float xStart = 0f,
            float xStep = 1f,
            float fillAlpha = 0.25f)
        {
            int count = Math.Min(values.Length, 100_000);
            WriteHdr(CmdOp.PlotShadedRef);
            WriteU32(abgr);
            WriteF32(fillAlpha);
            WriteF64(yRef);
            WriteF32(xStart);
            WriteF32(xStep);
            WriteU32((uint)count);
            WriteFloatSpan(values, count);
            WriteStr(label);
        }

        public void PlotHorizontalLine(string label, double yValue, uint abgr)
        {
            WriteHdr(CmdOp.PlotHLine);
            WriteU32(abgr);
            WriteF64(yValue);
            WriteStr(label);
        }

        public void PlotVerticalLine(string label, double xValue, uint abgr)
        {
            WriteHdr(CmdOp.PlotVLine);
            WriteU32(abgr);
            WriteF64(xValue);
            WriteStr(label);
        }

        public void PlotText(
            string text,
            double x,
            double y,
            float pixelOffsetX = 0f,
            float pixelOffsetY = 0f,
            bool vertical = false,
            uint? abgr = null)
        {
            WriteHdr(CmdOp.PlotText);
            WriteF64(x);
            WriteF64(y);
            WriteF32(pixelOffsetX);
            WriteF32(pixelOffsetY);
            WriteU8(vertical ? (byte)1 : (byte)0);
            WriteU8(abgr.HasValue ? (byte)1 : (byte)0);
            WriteU32(abgr ?? 0xFFFFFFFFu);
            WriteStr(text);
        }

        public void PlotAnnotation(
            double x,
            double y,
            uint abgr,
            string text,
            float pixelOffsetX = 0f,
            float pixelOffsetY = 0f,
            bool clamp = true)
        {
            WriteHdr(CmdOp.PlotAnnotation);
            WriteF64(x);
            WriteF64(y);
            WriteU32(abgr);
            WriteF32(pixelOffsetX);
            WriteF32(pixelOffsetY);
            WriteU8(clamp ? (byte)1 : (byte)0);
            WriteStr(text);
        }

        private (bool Hovered, double X, double Y) QueryPlot(OverlayPlotAxis xAxis, OverlayPlotAxis yAxis)
        {
            uint pid = _plotIdStack.Count > 0 ? _plotIdStack.Peek() : 0u;
            uint qid = HashMix(pid, 0x504C4F54u, ((uint)xAxis << 8) | (uint)yAxis);
            WriteHdr(CmdOp.QueryPlotState);
            WriteU32(qid);
            WriteU8((byte)xAxis);
            WriteU8((byte)yAxis);
            return _events.PlotMouseStates.GetValueOrDefault(qid);
        }

        public bool IsPlotHovered() => QueryPlot(OverlayPlotAxis.X1, OverlayPlotAxis.Y1).Hovered;

        public OverlayPlotPoint GetPlotMousePos(
            OverlayPlotAxis xAxis = OverlayPlotAxis.X1,
            OverlayPlotAxis yAxis = OverlayPlotAxis.Y1)
        {
            (bool _, double x, double y) = QueryPlot(xAxis, yAxis);
            return new OverlayPlotPoint(x, y);
        }

        public void EndPlot()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _plotIdStack.Count <= _minPlotIdDepth)
            {
                _scopeFault = true;
                return;
            }

            _plotIdStack.Pop();
            WriteHdr(CmdOp.EndPlot);
            PopAndPatchSkip();
        }
    }

    // ── Pure-C# PNG Decoder (IHDR/PLTE/tRNS/IDAT/IEND, 1/2/4/8/16-bit, all 5 filters, Adam7) ───

    private static class PngDecoder
    {
        private static readonly int[] Adam7StartX = [0, 4, 0, 2, 0, 1, 0];
        private static readonly int[] Adam7StartY = [0, 0, 4, 0, 2, 0, 1];
        private static readonly int[] Adam7StepX = [8, 8, 4, 4, 2, 2, 1];
        private static readonly int[] Adam7StepY = [8, 8, 8, 4, 4, 2, 2];

        public static bool TryDecodeRgba32(ReadOnlySpan<byte> data, out uint width, out uint height, out byte[]? rgba)
        {
            width = 0;
            height = 0;
            rgba = null;
            if (!IsPngSignature(data))
            {
                return false;
            }

            int pos = 8;
            bool sawIhdr = false;
            bool sawIend = false;
            int w = 0, h = 0;
            byte bitDepth = 0, colorType = 0, interlace = 0;
            byte[]? palette = null;
            byte[]? trns = null;
            using var idat = new MemoryStream();

            while (pos + 12 <= data.Length)
            {
                uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                ReadOnlySpan<byte> type = data.Slice(pos + 4, 4);
                pos += 8;
                if (chunkLen > int.MaxValue || (long)pos + chunkLen + 4L > data.Length)
                {
                    return false;
                }

                ReadOnlySpan<byte> payload = data.Slice(pos, (int)chunkLen);
                pos += (int)chunkLen + 4; // skip CRC

                if (type.SequenceEqual("IHDR"u8))
                {
                    if (sawIhdr || chunkLen != 13)
                    {
                        return false;
                    }

                    uint uw = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4));
                    uint uh = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
                    if (uw == 0 || uh == 0 || uw > MaxTextureDim || uh > MaxTextureDim)
                    {
                        return false;
                    }

                    w = (int)uw;
                    h = (int)uh;
                    bitDepth = payload[8];
                    colorType = payload[9];
                    byte comp = payload[10];
                    byte filt = payload[11];
                    interlace = payload[12];
                    if (comp != 0 || filt != 0 || interlace > 1 || !IsValidColorAndDepth(colorType, bitDepth))
                    {
                        return false;
                    }

                    sawIhdr = true;
                }
                else if (type.SequenceEqual("PLTE"u8))
                {
                    if (!sawIhdr || chunkLen == 0 || chunkLen % 3 != 0 || chunkLen > 768)
                    {
                        return false;
                    }

                    palette = payload.ToArray();
                }
                else if (type.SequenceEqual("tRNS"u8))
                {
                    if (!sawIhdr)
                    {
                        return false;
                    }

                    trns = payload.ToArray();
                }
                else if (type.SequenceEqual("IDAT"u8))
                {
                    if (!sawIhdr)
                    {
                        return false;
                    }

                    idat.Write(payload);
                }
                else if (type.SequenceEqual("IEND"u8))
                {
                    sawIend = true;
                    break;
                }
            }

            if (!sawIhdr || !sawIend || idat.Length == 0)
            {
                return false;
            }

            if (colorType == 3 && palette is null)
            {
                return false;
            }

            int channels = colorType switch
            {
                0 => 1,
                2 => 3,
                3 => 1,
                4 => 2,
                6 => 4,
                _ => 0,
            };
            int bitsPerPixel = channels * bitDepth;
            int filterBpp = Math.Max(1, (bitsPerPixel + 7) / 8);

            long expectedRaw = ComputeExpectedRawBytes(w, h, bitsPerPixel, interlace);
            if (expectedRaw <= 0 || expectedRaw > 128L * 1024 * 1024)
            {
                return false;
            }

            byte[] raw = new byte[expectedRaw];
            try
            {
                idat.Position = 0;
                using var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true);
                int totalRead = 0;
                while (totalRead < raw.Length)
                {
                    int n = zlib.Read(raw, totalRead, raw.Length - totalRead);
                    if (n == 0)
                    {
                        break;
                    }

                    totalRead += n;
                }

                if (totalRead < raw.Length)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            byte[] outRgba = new byte[checked(w * h * 4)];
            int rawPos = 0;

            if (interlace == 0)
            {
                int rowBytes = (w * bitsPerPixel + 7) / 8;
                byte[] prev = new byte[rowBytes];
                byte[] cur = new byte[rowBytes];
                for (int y = 0; y < h; y++)
                {
                    byte ftype = raw[rawPos++];
                    if (!UnfilterScanline(ftype, raw.AsSpan(rawPos, rowBytes), prev, cur, filterBpp))
                    {
                        return false;
                    }

                    rawPos += rowBytes;
                    DecodeScanlineToRgba(cur, w, colorType, bitDepth, palette, trns, outRgba, y, w, 0, 1);
                    (prev, cur) = (cur, prev);
                }
            }
            else
            {
                for (int pass = 0; pass < 7; pass++)
                {
                    int sx = Adam7StartX[pass];
                    int sy = Adam7StartY[pass];
                    int dx = Adam7StepX[pass];
                    int dy = Adam7StepY[pass];
                    int pw = (w - sx + dx - 1) / dx;
                    int ph = (h - sy + dy - 1) / dy;
                    if (pw <= 0 || ph <= 0)
                    {
                        continue;
                    }

                    int rowBytes = (pw * bitsPerPixel + 7) / 8;
                    byte[] prev = new byte[rowBytes];
                    byte[] cur = new byte[rowBytes];
                    for (int py = 0; py < ph; py++)
                    {
                        byte ftype = raw[rawPos++];
                        if (!UnfilterScanline(ftype, raw.AsSpan(rawPos, rowBytes), prev, cur, filterBpp))
                        {
                            return false;
                        }

                        rawPos += rowBytes;
                        DecodeScanlineToRgba(cur, pw, colorType, bitDepth, palette, trns, outRgba, sy + py * dy, w, sx, dx);
                        (prev, cur) = (cur, prev);
                    }
                }
            }

            width = (uint)w;
            height = (uint)h;
            rgba = outRgba;
            return true;
        }

        private static bool IsValidColorAndDepth(byte colorType, byte bitDepth) => colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false,
        };

        private static long ComputeExpectedRawBytes(int w, int h, int bpp, byte interlace)
        {
            if (interlace == 0)
            {
                return (long)h * (1L + ((long)w * bpp + 7L) / 8L);
            }

            long total = 0;
            for (int pass = 0; pass < 7; pass++)
            {
                int pw = (w - Adam7StartX[pass] + Adam7StepX[pass] - 1) / Adam7StepX[pass];
                int ph = (h - Adam7StartY[pass] + Adam7StepY[pass] - 1) / Adam7StepY[pass];
                if (pw > 0 && ph > 0)
                {
                    total += (long)ph * (1L + ((long)pw * bpp + 7L) / 8L);
                }
            }

            return total;
        }

        private static bool UnfilterScanline(byte filterType, ReadOnlySpan<byte> src, byte[] prev, byte[] dst, int bpp)
        {
            switch (filterType)
            {
                case 0: // None
                    src.CopyTo(dst);
                    return true;
                case 1: // Sub
                    for (int i = 0; i < src.Length; i++)
                    {
                        byte a = i >= bpp ? dst[i - bpp] : (byte)0;
                        dst[i] = unchecked((byte)(src[i] + a));
                    }

                    return true;
                case 2: // Up
                    for (int i = 0; i < src.Length; i++)
                    {
                        dst[i] = unchecked((byte)(src[i] + prev[i]));
                    }

                    return true;
                case 3: // Average
                    for (int i = 0; i < src.Length; i++)
                    {
                        int a = i >= bpp ? dst[i - bpp] : 0;
                        int b = prev[i];
                        dst[i] = unchecked((byte)(src[i] + ((a + b) >> 1)));
                    }

                    return true;
                case 4: // Paeth
                    for (int i = 0; i < src.Length; i++)
                    {
                        int a = i >= bpp ? dst[i - bpp] : 0;
                        int b = prev[i];
                        int c = i >= bpp ? prev[i - bpp] : 0;
                        dst[i] = unchecked((byte)(src[i] + PaethPredictor(a, b, c)));
                    }

                    return true;
                default:
                    return false;
            }
        }

        private static int PaethPredictor(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            if (pa <= pb && pa <= pc) return a;
            return pb <= pc ? b : c;
        }

        private static int ReadSubByteSample(byte[] row, int pixelIndex, int bitDepth)
        {
            int bitPos = pixelIndex * bitDepth;
            int byteIdx = bitPos >> 3;
            int shift = 8 - bitDepth - (bitPos & 7);
            int mask = (1 << bitDepth) - 1;
            return (row[byteIdx] >> shift) & mask;
        }

        private static byte ScaleToByte(int sample, int bitDepth) => bitDepth switch
        {
            1 => sample != 0 ? (byte)255 : (byte)0,
            2 => (byte)(sample * 85),
            4 => (byte)(sample * 17),
            8 => (byte)sample,
            _ => (byte)(sample >> 8),
        };

        private static void DecodeScanlineToRgba(
            byte[] row,
            int count,
            byte colorType,
            byte bitDepth,
            byte[]? palette,
            byte[]? trns,
            byte[] outRgba,
            int dstY,
            int fullW,
            int startX,
            int stepX)
        {
            int trnsGray = colorType == 0 && trns is { Length: >= 2 } ? BinaryPrimitives.ReadUInt16BigEndian(trns) : -1;
            int trnsR = colorType == 2 && trns is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(0, 2)) : -1;
            int trnsG = colorType == 2 && trns is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(2, 2)) : -1;
            int trnsB = colorType == 2 && trns is { Length: >= 6 } ? BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(4, 2)) : -1;

            for (int i = 0; i < count; i++)
            {
                int dstOff = (dstY * fullW + startX + i * stepX) * 4;
                byte r = 0, g = 0, b = 0, a = 255;

                switch (colorType)
                {
                    case 0: // Grayscale
                    {
                        int sample = bitDepth < 8 ? ReadSubByteSample(row, i, bitDepth)
                            : bitDepth == 8 ? row[i]
                            : BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(i * 2, 2));
                        byte v = ScaleToByte(sample, bitDepth);
                        r = g = b = v;
                        if (trnsGray >= 0 && sample == trnsGray) a = 0;
                        break;
                    }
                    case 2: // RGB
                    {
                        if (bitDepth == 8)
                        {
                            int s = i * 3;
                            r = row[s]; g = row[s + 1]; b = row[s + 2];
                            if (trnsR >= 0 && r == trnsR && g == trnsG && b == trnsB) a = 0;
                        }
                        else
                        {
                            int s = i * 6;
                            int r16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s, 2));
                            int g16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s + 2, 2));
                            int b16 = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(s + 4, 2));
                            r = (byte)(r16 >> 8); g = (byte)(g16 >> 8); b = (byte)(b16 >> 8);
                            if (trnsR >= 0 && r16 == trnsR && g16 == trnsG && b16 == trnsB) a = 0;
                        }

                        break;
                    }
                    case 3: // Indexed palette
                    {
                        int idx = bitDepth < 8 ? ReadSubByteSample(row, i, bitDepth) : row[i];
                        if (palette is not null && idx * 3 + 2 < palette.Length)
                        {
                            r = palette[idx * 3];
                            g = palette[idx * 3 + 1];
                            b = palette[idx * 3 + 2];
                        }

                        if (trns is not null && idx < trns.Length)
                        {
                            a = trns[idx];
                        }

                        break;
                    }
                    case 4: // Grayscale + Alpha
                    {
                        if (bitDepth == 8)
                        {
                            r = g = b = row[i * 2];
                            a = row[i * 2 + 1];
                        }
                        else
                        {
                            r = g = b = row[i * 4];
                            a = row[i * 4 + 2];
                        }

                        break;
                    }
                    case 6: // RGBA
                    {
                        if (bitDepth == 8)
                        {
                            int s = i * 4;
                            r = row[s]; g = row[s + 1]; b = row[s + 2]; a = row[s + 3];
                        }
                        else
                        {
                            int s = i * 8;
                            r = row[s]; g = row[s + 2]; b = row[s + 4]; a = row[s + 6];
                        }

                        break;
                    }
                }

                outRgba[dstOff] = r;
                outRgba[dstOff + 1] = g;
                outRgba[dstOff + 2] = b;
                outRgba[dstOff + 3] = a;
            }
        }
    }
}
