using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Managed host implementation of <see cref="IOverlayService"/> bridging game-thread client mods
/// onto the native Dear ImGui + ImPlot <c>LOV1</c> binary command stream and event ring.
/// </summary>
public sealed class OverlayService : IOverlayService, IDisposable
{
    internal const uint CmdMagic = 0x31564F4Cu; // 'LOV1'
    internal const int MaxFrameBytes = 4 * 1024 * 1024;
    internal const int MaxFontBytes = 64 * 1024 * 1024;
    internal const int FontChunkSizeBytes = 1 * 1024 * 1024;
    internal const int FontFrameBudgetBytes = 2 * 1024 * 1024;
    internal const int MaxTextureDim = 4096;
    internal const int MaxDndPayloadBytes = 4096;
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
    private readonly Dictionary<uint, (uint Width, uint Height)> _textureSizes = [];
    private readonly Dictionary<string, OverlayTextureHandle> _gameTextureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<PendingFontOp> _pendingFontOps = new();
    private readonly Queue<OverlayLogEntry> _logRing = new(256);
    private readonly OverlayDrawWriter _writer = new();
    private readonly FrameEventMap _events = new();
    private readonly List<ushort> _framePassthroughVks = [];
    private readonly HashSet<ushort> _framePassthroughSet = [];
    private byte[] _pollScratch = new byte[16384];
    private OverlayRegisteredTab[] _sortedTabs = [];
    private long _nextToken;
    private uint _nextTextureId;
    private uint _nextFontId;
    private ulong _frameSeq;
    private ulong _nativeLogCursor;
    private long _logSeq;
    private int _controlPort;
    private bool _lastSubmittedNonEmpty;
    private bool _hadActivePassthroughHotkeys;
    private bool _loggedOverflow;
    private bool _disposed;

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
                _renderers.RemoveAll(r => r.Token == token);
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
                    if (!_loggedOverflow)
                    {
                        _loggedOverflow = true;
                        _log("ERROR", "overlay", $"Overlay frame exceeded {MaxFrameBytes} bytes; rolling back tab '{normalized.Id}'.");
                    }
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
    public OverlayTextureHandle CreateOrUpdateTexture(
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
            throw new ArgumentException($"Expected at least {expectedBytes} RGBA32 bytes, got {rgba32.Length}.", nameof(rgba32));
        }

        uint id = existing.IsValid ? existing.Id : Interlocked.Increment(ref _nextTextureId);
        if (id == 0)
        {
            id = Interlocked.Increment(ref _nextTextureId);
        }

        if (!_bridge.OverlayUploadTexture(id, width, height, rgba32))
        {
            return default;
        }

        lock (_gate)
        {
            _textureSizes[id] = (width, height);
        }

        return new OverlayTextureHandle(id);
    }

    /// <inheritdoc/>
    public void DestroyTexture(OverlayTextureHandle handle)
    {
        if (!handle.IsValid)
        {
            return;
        }

        lock (_gate)
        {
            _textureSizes.Remove(handle.Id);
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
            }
        }

        _bridge.OverlayDestroyTexture(handle.Id);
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
    public OverlayTextureHandle CreateTextureFromDds(ReadOnlySpan<byte> ddsBytes, OverlayTextureHandle existing = default)
    {
        if (!TryDecodeDdsRgba32(ddsBytes, out uint width, out uint height, out byte[]? rgba) || rgba is null)
        {
            return default;
        }

        return CreateOrUpdateTexture(width, height, rgba, existing);
    }

    /// <inheritdoc/>
    public OverlayTextureHandle CreateTextureFromPng(ReadOnlySpan<byte> pngBytes, OverlayTextureHandle existing = default)
    {
        if (!TryDecodePngRgba32(pngBytes, out uint width, out uint height, out byte[]? rgba) || rgba is null)
        {
            return default;
        }

        return CreateOrUpdateTexture(width, height, rgba, existing);
    }

    /// <inheritdoc/>
    public OverlayTextureHandle LoadGameTexture(string virtualPath)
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
                return cached;
            }
        }

        byte[]? bytes = ReadVirtualAssetBytes(norm);
        if (bytes is null || bytes.Length < 8)
        {
            return default;
        }

        OverlayTextureHandle handle = DecodeAndUploadAuto(bytes);
        if (!handle.IsValid)
        {
            return default;
        }

        OverlayTextureHandle? superseded = null;
        lock (_gate)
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
        }

        if (superseded.HasValue)
        {
            DestroyTexture(superseded.Value);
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
                    }
                }

                _gameTextureCache.Clear();
            }
            else
            {
                string norm = NormalizeVirtualPath(virtualPath);
                if (_gameTextureCache.Remove(norm, out OverlayTextureHandle h) && h.IsValid)
                {
                    toDestroy.Add(h);
                    _textureSizes.Remove(h.Id);
                }
            }
        }

        foreach (OverlayTextureHandle h in toDestroy)
        {
            _bridge.OverlayDestroyTexture(h.Id);
        }
    }

    private OverlayTextureHandle DecodeAndUploadAuto(ReadOnlySpan<byte> bytes)
    {
        if (IsPngSignature(bytes))
        {
            return CreateTextureFromPng(bytes);
        }

        if (bytes.Length >= 128 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x20534444u)
        {
            return CreateTextureFromDds(bytes);
        }

        // PoE .dds.header embeds a legacy DDS mip-tail starting at byte offset 28.
        if (bytes.Length >= 28 + 128 && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4)) == 0x20534444u)
        {
            return CreateTextureFromDds(bytes.Slice(28));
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
        uint customRangeMax = 0)
    {
        if (fontBytes.Length <= 100 || fontBytes.Length > MaxFontBytes || !IsValidFontMagic(fontBytes))
        {
            return default;
        }

        float clampedSize = float.IsFinite(sizePixels) ? Math.Clamp(sizePixels, 4f, 128f) : 16f;
        uint id = Interlocked.Increment(ref _nextFontId);
        if (id == 0)
        {
            id = Interlocked.Increment(ref _nextFontId);
        }

        uint total = (uint)fontBytes.Length;
        lock (_gate)
        {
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

        return new OverlayFontHandle(id);
    }

    /// <inheritdoc/>
    public OverlayFontHandle LoadFontFromFile(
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
            uint id = Interlocked.Increment(ref _nextFontId);
            if (id == 0)
            {
                id = Interlocked.Increment(ref _nextFontId);
            }

            lock (_gate)
            {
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

            return new OverlayFontHandle(id);
        }

        byte[]? virtualBytes = ReadVirtualAssetBytes(NormalizeVirtualPath(trimmed));
        if (virtualBytes is null)
        {
            return default;
        }

        return LoadFontFromBytes(virtualBytes, sizePixels, glyphRange, mergeIntoPrevious, customRangeMin, customRangeMax);
    }

    /// <inheritdoc/>
    public void DestroyFont(OverlayFontHandle handle)
    {
        if (!handle.IsValid)
        {
            return;
        }

        lock (_gate)
        {
            _pendingFontOps.Enqueue(new PendingFontOp(PendingFontOpKind.Destroy, handle.Id));
        }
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
        if (!_bridge.OverlayRequestScreenshot(includeOverlay, out ulong requestId) || requestId == 0)
        {
            return null;
        }

        long deadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 100, 30_000);
        while (Environment.TickCount64 <= deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_bridge.OverlayTryReadScreenshot(requestId, out uint w, out uint h, out byte[]? rgba))
            {
                if (rgba is null || w == 0 || h == 0)
                {
                    return null;
                }

                return EncodePngRgba32(w, h, rgba);
            }

            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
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
            if (_lastSubmittedNonEmpty && _bridge.OverlaySubmitFrame([], ++_frameSeq))
            {
                _lastSubmittedNonEmpty = false;
                _hadActivePassthroughHotkeys = false;
            }

            return;
        }

        OverlayState state = _bridge.OverlayGetState();
        bool visible = state.IsVisible || state.HasModalAlerts;

        _writer.BeginFrame(state, _events);
        bool drewAny = false;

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
                        if (!_loggedOverflow)
                        {
                            _loggedOverflow = true;
                            _log("ERROR", "overlay", $"Overlay frame exceeded {MaxFrameBytes} bytes; dropping renderer '{entry.Id}'.");
                        }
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
                    _writer.CopyPassthroughRange(ptStart, ptEnd, _framePassthroughVks, _framePassthroughSet);
                }

                _writer.LeaveGuardedScope(innerCp);
                _writer.PopId();
                if (_writer.CmdCount > cp.CmdCount + 2)
                {
                    _writer.LeaveGuardedScope(cp);
                    drewAny = true;
                }
                else
                {
                    _writer.Rollback(cp);
                }
            }
            catch (FrameOverflowException ex)
            {
                _writer.Rollback(cp);
                if (!_loggedOverflow)
                {
                    _loggedOverflow = true;
                    _log("ERROR", "overlay", $"Overlay frame exceeded {MaxFrameBytes} bytes ({ex.RequestedBytes}); dropping renderer '{entry.Id}'.");
                }
            }
            catch (Exception ex)
            {
                _log("ERROR", "overlay", $"Renderer '{entry.Id}' threw {ex.GetType().Name}: {ex.Message}");
                _writer.Rollback(cp);
            }
        }

        if (sawPassthrough)
        {
            _writer.EmitConsolidatedPassthroughHotkeys(CollectionsMarshal.AsSpan(_framePassthroughVks));
            _hadActivePassthroughHotkeys = _framePassthroughVks.Count > 0;
            drewAny = true;
        }
        else if (_hadActivePassthroughHotkeys)
        {
            _writer.EmitConsolidatedPassthroughHotkeys([]);
            _hadActivePassthroughHotkeys = false;
            drewAny = true;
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
                if (!_loggedOverflow)
                {
                    _loggedOverflow = true;
                    _log("ERROR", "overlay", $"Native overlay rejected frame ({payload.Length} bytes); clearing display.");
                }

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
                    _events.PersistentLayout[widgetId] = new OverlayVec2(
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(0, 4)),
                        BinaryPrimitives.ReadSingleLittleEndian(p.Slice(4, 4)));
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

                    _events.PersistentTableSortSpecs[widgetId] = new OverlayTableSortSpecs(list, false);
                    _events.DirtySortTables.Add(widgetId);
                    break;
                }
                case EvtKind.ListClipperRange when plen >= 12:
                {
                    int st = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(0, 4));
                    int en = BinaryPrimitives.ReadInt32LittleEndian(p.Slice(4, 4));
                    float rh = BinaryPrimitives.ReadSingleLittleEndian(p.Slice(8, 4));
                    _events.PersistentClipperRanges[widgetId] = new OverlayListClipperRange(st, en, 0, rh);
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
                    _events.PersistentTreeStates[widgetId] = open;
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
    public static bool TryDecodeDdsRgba32(ReadOnlySpan<byte> dds, out uint width, out uint height, out byte[]? rgba) =>
        DdsDecoder.TryDecodeRgba32(dds, out width, out height, out rgba);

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
        List<OverlayTextureHandle> cachedHandles = [];
        lock (_gate)
        {
            _renderers.Clear();
            _tabs.Clear();
            _sortedTabs = [];
            _controlActions.Clear();
            _pendingFontOps.Clear();
            foreach (OverlayTextureHandle h in _gameTextureCache.Values)
            {
                if (h.IsValid)
                {
                    cachedHandles.Add(h);
                }
            }

            _gameTextureCache.Clear();
            _textureSizes.Clear();
        }

        foreach (OverlayTextureHandle h in cachedHandles)
        {
            _bridge.OverlayDestroyTexture(h.Id);
        }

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

    private sealed class FrameEventMap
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
        public readonly Dictionary<uint, OverlayVec2> PersistentLayout = [];
        public readonly Dictionary<uint, OverlayTableSortSpecs> PersistentTableSortSpecs = [];
        public readonly Dictionary<uint, OverlayListClipperRange> PersistentClipperRanges = [];
        public readonly Dictionary<uint, bool> PersistentTreeStates = [];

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

            _groupDepth = cp.GroupDepth;
            _disabledDepth = cp.DisabledDepth;
            _colorDepth = cp.ColorDepth;
            _varDepth = cp.VarDepth;
            _fontDepth = cp.FontDepth;
            _clipperDepth = cp.ClipperDepth;
            _lastItemId = cp.LastItemId;
            LeaveGuardedScope(cp);
        }

        public void BeginFrame(OverlayState state, FrameEventMap events)
        {
            _state = state;
            _events = events;
            _pos = 0;
            _cmdCount = 0;
            Overflowed = false;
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
            WriteHdr(CmdOp.SetHotkeyCapture);
            WriteU8(capturing ? (byte)1 : (byte)0);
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
            uint hid = HashId(label);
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
            uint hid = HashId(label);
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
            uint hid = HashId(label);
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
            uint hid = HashId(label);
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
            uint id = HashId(label);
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
            WriteHdr(CmdOp.BeginPopupModal);
            ReserveSkip();
            WriteU32(hid);
            WriteU32((uint)flags);
            WriteU8(openNow ? (byte)1 : (byte)0);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.SmallButton);
            WriteU32(id);
            WriteStr(label);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool CopyButton(string label, string textToCopy)
        {
            uint id = HashId(label);
            _lastItemId = id;
            WriteHdr(CmdOp.CopyButton);
            WriteU32(id);
            WriteStr(label);
            WriteStr(textToCopy);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool Checkbox(string label, ref bool value)
        {
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
            _lastItemId = id;
            OverlayInputTextResult res = ReadInputTextEvents(id, ref value);
            WriteHdr(CmdOp.InputText);
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU16((ushort)Math.Clamp(maxLength, 16, 16384));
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
            uint id = HashId(label);
            _lastItemId = id;
            OverlayInputTextResult res = ReadInputTextEvents(id, ref value);
            WriteHdr(CmdOp.InputTextMultiline);
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU16((ushort)Math.Clamp(maxLength, 16, 16384));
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint id = HashId(label);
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
            uint hid = HashId(id);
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
            uint id = HashId(label);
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
            uint hid = HashId(id);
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
            uint hid = HashId(id);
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

    // ── Pure-C# DDS Decoder (Uncompressed RGBA8/BGRA8/masks, BC1/BC2/BC3/BC4/BC5/BC7) ─────────

    private static class DdsDecoder
    {
        private const uint MagicDds = 0x20534444u; // "DDS "
        private const uint FourCcDx10 = 0x30315844u; // "DX10"
        private const uint FourCcDxt1 = 0x31545844u;
        private const uint FourCcDxt2 = 0x32545844u;
        private const uint FourCcDxt3 = 0x33545844u;
        private const uint FourCcDxt4 = 0x34545844u;
        private const uint FourCcDxt5 = 0x35545844u;
        private const uint FourCcAti1 = 0x31495441u;
        private const uint FourCcBc4U = 0x55344342u;
        private const uint FourCcBc4S = 0x53344342u;
        private const uint FourCcAti2 = 0x32495441u;
        private const uint FourCcBc5U = 0x55354342u;
        private const uint FourCcBc5S = 0x53354342u;

        private const uint DdpfAlphaPixels = 0x1u;
        private const uint DdpfAlpha = 0x2u;
        private const uint DdpfFourCc = 0x4u;
        private const uint DdpfRgb = 0x40u;
        private const uint DdpfLuminance = 0x20000u;

        private enum DdsFormat
        {
            Unknown,
            Rgba8,
            Bgra8,
            Bgrx8,
            R8,
            A8,
            Bitmask,
            Bc1,
            Bc2,
            Bc3,
            Bc4Unorm,
            Bc4Snorm,
            Bc5Unorm,
            Bc5Snorm,
            Bc7,
        }

        public static bool TryDecodeRgba32(ReadOnlySpan<byte> dds, out uint width, out uint height, out byte[]? rgba)
        {
            width = 0;
            height = 0;
            rgba = null;
            if (dds.Length < 128)
            {
                return false;
            }

            if (BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(0, 4)) != MagicDds)
            {
                return false;
            }

            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(4, 4));
            uint h = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(12, 4));
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(16, 4));
            uint pfSize = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(76, 4));
            uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(80, 4));
            uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(84, 4));
            uint rgbBitCount = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(88, 4));
            uint rMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(92, 4));
            uint gMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(96, 4));
            uint bMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(100, 4));
            uint aMask = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(104, 4));

            if (headerSize != 124 || pfSize != 32 || w == 0 || h == 0 || w > MaxTextureDim || h > MaxTextureDim)
            {
                return false;
            }

            int dataOffset = 128;
            DdsFormat format = DdsFormat.Unknown;

            if ((pfFlags & DdpfFourCc) != 0)
            {
                if (fourCc == FourCcDx10)
                {
                    if (dds.Length < 148)
                    {
                        return false;
                    }

                    uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(128, 4));
                    dataOffset = 148;
                    format = dxgi switch
                    {
                        28 or 29 => DdsFormat.Rgba8,
                        87 or 91 => DdsFormat.Bgra8,
                        88 or 93 => DdsFormat.Bgrx8,
                        61 => DdsFormat.R8,
                        65 => DdsFormat.A8,
                        71 or 72 => DdsFormat.Bc1,
                        74 or 75 => DdsFormat.Bc2,
                        77 or 78 => DdsFormat.Bc3,
                        80 => DdsFormat.Bc4Unorm,
                        81 => DdsFormat.Bc4Snorm,
                        83 => DdsFormat.Bc5Unorm,
                        84 => DdsFormat.Bc5Snorm,
                        98 or 99 => DdsFormat.Bc7,
                        _ => DdsFormat.Unknown,
                    };
                }
                else
                {
                    format = fourCc switch
                    {
                        FourCcDxt1 => DdsFormat.Bc1,
                        FourCcDxt2 or FourCcDxt3 => DdsFormat.Bc2,
                        FourCcDxt4 or FourCcDxt5 => DdsFormat.Bc3,
                        FourCcAti1 or FourCcBc4U => DdsFormat.Bc4Unorm,
                        FourCcBc4S => DdsFormat.Bc4Snorm,
                        FourCcAti2 or FourCcBc5U => DdsFormat.Bc5Unorm,
                        FourCcBc5S => DdsFormat.Bc5Snorm,
                        _ => DdsFormat.Unknown,
                    };
                }
            }
            else if ((pfFlags & (DdpfRgb | DdpfLuminance | DdpfAlpha)) != 0)
            {
                if (rgbBitCount == 32 && rMask == 0x000000FFu && gMask == 0x0000FF00u && bMask == 0x00FF0000u && aMask == 0xFF000000u)
                {
                    format = DdsFormat.Rgba8;
                }
                else if (rgbBitCount == 32 && rMask == 0x00FF0000u && gMask == 0x0000FF00u && bMask == 0x000000FFu && aMask == 0xFF000000u)
                {
                    format = DdsFormat.Bgra8;
                }
                else if (rgbBitCount == 32 && rMask == 0x00FF0000u && gMask == 0x0000FF00u && bMask == 0x000000FFu && aMask == 0u)
                {
                    format = DdsFormat.Bgrx8;
                }
                else if (rgbBitCount is 8 or 16 or 24 or 32)
                {
                    format = DdsFormat.Bitmask;
                }
            }

            if (format == DdsFormat.Unknown)
            {
                return false;
            }

            ReadOnlySpan<byte> payload = dds.Slice(dataOffset);
            int iw = (int)w;
            int ih = (int)h;
            byte[] outRgba = new byte[checked(iw * ih * 4)];

            bool ok = format switch
            {
                DdsFormat.Rgba8 => DecodeRgba8(payload, iw, ih, outRgba),
                DdsFormat.Bgra8 => DecodeBgra8(payload, iw, ih, outRgba, opaqueAlpha: false),
                DdsFormat.Bgrx8 => DecodeBgra8(payload, iw, ih, outRgba, opaqueAlpha: true),
                DdsFormat.R8 => DecodeR8(payload, iw, ih, outRgba),
                DdsFormat.A8 => DecodeA8(payload, iw, ih, outRgba),
                DdsFormat.Bitmask => DecodeBitmask(payload, iw, ih, (int)(rgbBitCount / 8), rMask, gMask, bMask, aMask, (pfFlags & DdpfLuminance) != 0, (pfFlags & DdpfAlphaPixels) != 0 || (pfFlags & DdpfAlpha) != 0, outRgba),
                DdsFormat.Bc1 => DecodeBc1(payload, iw, ih, outRgba),
                DdsFormat.Bc2 => DecodeBc2(payload, iw, ih, outRgba),
                DdsFormat.Bc3 => DecodeBc3(payload, iw, ih, outRgba),
                DdsFormat.Bc4Unorm => DecodeBc4(payload, iw, ih, signed: false, outRgba),
                DdsFormat.Bc4Snorm => DecodeBc4(payload, iw, ih, signed: true, outRgba),
                DdsFormat.Bc5Unorm => DecodeBc5(payload, iw, ih, signed: false, outRgba),
                DdsFormat.Bc5Snorm => DecodeBc5(payload, iw, ih, signed: true, outRgba),
                DdsFormat.Bc7 => DecodeBc7(payload, iw, ih, outRgba),
                _ => false,
            };

            if (!ok)
            {
                return false;
            }

            width = w;
            height = h;
            rgba = outRgba;
            return true;
        }

        private static bool DecodeRgba8(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int needed = checked(w * h * 4);
            if (src.Length < needed) return false;
            src.Slice(0, needed).CopyTo(dst);
            return true;
        }

        private static bool DecodeBgra8(ReadOnlySpan<byte> src, int w, int h, byte[] dst, bool opaqueAlpha)
        {
            int needed = checked(w * h * 4);
            if (src.Length < needed) return false;
            for (int i = 0; i < needed; i += 4)
            {
                dst[i] = src[i + 2];
                dst[i + 1] = src[i + 1];
                dst[i + 2] = src[i];
                dst[i + 3] = opaqueAlpha ? (byte)255 : src[i + 3];
            }

            return true;
        }

        private static bool DecodeR8(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int pixels = checked(w * h);
            if (src.Length < pixels) return false;
            for (int i = 0; i < pixels; i++)
            {
                byte v = src[i];
                int o = i * 4;
                dst[o] = v; dst[o + 1] = v; dst[o + 2] = v; dst[o + 3] = 255;
            }

            return true;
        }

        private static bool DecodeA8(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int pixels = checked(w * h);
            if (src.Length < pixels) return false;
            for (int i = 0; i < pixels; i++)
            {
                int o = i * 4;
                dst[o] = 255; dst[o + 1] = 255; dst[o + 2] = 255; dst[o + 3] = src[i];
            }

            return true;
        }

        private static bool DecodeBitmask(
            ReadOnlySpan<byte> src, int w, int h, int bpp,
            uint rMask, uint gMask, uint bMask, uint aMask,
            bool isLum, bool hasAlpha, byte[] dst)
        {
            int pixels = checked(w * h);
            long needed = (long)pixels * bpp;
            if (src.Length < needed) return false;

            static byte ExtractChannel(uint px, uint mask)
            {
                if (mask == 0) return 0;
                int shift = BitOperations.TrailingZeroCount(mask);
                uint max = mask >> shift;
                uint val = (px & mask) >> shift;
                return max == 255 ? (byte)val : (byte)((val * 255u + (max >> 1)) / max);
            }

            for (int i = 0; i < pixels; i++)
            {
                int s = i * bpp;
                uint px = bpp switch
                {
                    1 => src[s],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2)),
                    3 => (uint)(src[s] | (src[s + 1] << 8) | (src[s + 2] << 16)),
                    _ => BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(s, 4)),
                };
                int o = i * 4;
                if (isLum)
                {
                    byte l = ExtractChannel(px, rMask != 0 ? rMask : 0xFFu);
                    dst[o] = l; dst[o + 1] = l; dst[o + 2] = l;
                    dst[o + 3] = hasAlpha && aMask != 0 ? ExtractChannel(px, aMask) : (byte)255;
                }
                else
                {
                    dst[o] = ExtractChannel(px, rMask);
                    dst[o + 1] = ExtractChannel(px, gMask);
                    dst[o + 2] = ExtractChannel(px, bMask);
                    dst[o + 3] = hasAlpha && aMask != 0 ? ExtractChannel(px, aMask) : (byte)255;
                }
            }

            return true;
        }

        private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
        {
            int r5 = (c >> 11) & 0x1F;
            int g6 = (c >> 5) & 0x3F;
            int b5 = c & 0x1F;
            r = (byte)((r5 << 3) | (r5 >> 2));
            g = (byte)((g6 << 2) | (g6 >> 4));
            b = (byte)((b5 << 3) | (b5 >> 2));
        }

        private static void DecodeBc1ColorBlock(ReadOnlySpan<byte> blk, bool allowTransparent, Span<byte> rgba16)
        {
            ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(blk.Slice(0, 2));
            ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(blk.Slice(2, 2));
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(blk.Slice(4, 4));

            Span<byte> pal = stackalloc byte[16];
            UnpackRgb565(c0, out pal[0], out pal[1], out pal[2]);
            pal[3] = 255;
            UnpackRgb565(c1, out pal[4], out pal[5], out pal[6]);
            pal[7] = 255;

            if (!allowTransparent || c0 > c1)
            {
                pal[8] = (byte)((2 * pal[0] + pal[4] + 1) / 3);
                pal[9] = (byte)((2 * pal[1] + pal[5] + 1) / 3);
                pal[10] = (byte)((2 * pal[2] + pal[6] + 1) / 3);
                pal[11] = 255;
                pal[12] = (byte)((pal[0] + 2 * pal[4] + 1) / 3);
                pal[13] = (byte)((pal[1] + 2 * pal[5] + 1) / 3);
                pal[14] = (byte)((pal[2] + 2 * pal[6] + 1) / 3);
                pal[15] = 255;
            }
            else
            {
                pal[8] = (byte)((pal[0] + pal[4]) >> 1);
                pal[9] = (byte)((pal[1] + pal[5]) >> 1);
                pal[10] = (byte)((pal[2] + pal[6]) >> 1);
                pal[11] = 255;
                pal[12] = 0; pal[13] = 0; pal[14] = 0; pal[15] = 0;
            }

            for (int i = 0; i < 16; i++)
            {
                int idx = (int)((bits >> (2 * i)) & 3u) * 4;
                int o = i * 4;
                rgba16[o] = pal[idx];
                rgba16[o + 1] = pal[idx + 1];
                rgba16[o + 2] = pal[idx + 2];
                rgba16[o + 3] = pal[idx + 3];
            }
        }

        private static void DecodeBc4ChannelBlock(ReadOnlySpan<byte> blk, bool signed, Span<byte> ch16)
        {
            Span<byte> lut = stackalloc byte[8];
            if (!signed)
            {
                byte a0 = blk[0];
                byte a1 = blk[1];
                lut[0] = a0;
                lut[1] = a1;
                if (a0 > a1)
                {
                    for (int i = 1; i <= 6; i++)
                    {
                        lut[i + 1] = (byte)(((7 - i) * a0 + i * a1 + 3) / 7);
                    }
                }
                else
                {
                    for (int i = 1; i <= 4; i++)
                    {
                        lut[i + 1] = (byte)(((5 - i) * a0 + i * a1 + 2) / 5);
                    }

                    lut[6] = 0;
                    lut[7] = 255;
                }
            }
            else
            {
                sbyte s0 = unchecked((sbyte)blk[0]);
                sbyte s1 = unchecked((sbyte)blk[1]);
                static byte SnormToByte(int sv) => (byte)Math.Clamp((int)MathF.Round((Math.Clamp(sv / 127f, -1f, 1f) * 0.5f + 0.5f) * 255f), 0, 255);
                lut[0] = SnormToByte(s0);
                lut[1] = SnormToByte(s1);
                if (s0 > s1)
                {
                    for (int i = 1; i <= 6; i++)
                    {
                        lut[i + 1] = SnormToByte(((7 - i) * s0 + i * s1) / 7);
                    }
                }
                else
                {
                    for (int i = 1; i <= 4; i++)
                    {
                        lut[i + 1] = SnormToByte(((5 - i) * s0 + i * s1) / 5);
                    }

                    lut[6] = 0;
                    lut[7] = 255;
                }
            }

            ulong bits = (ulong)blk[2]
                | ((ulong)blk[3] << 8)
                | ((ulong)blk[4] << 16)
                | ((ulong)blk[5] << 24)
                | ((ulong)blk[6] << 32)
                | ((ulong)blk[7] << 40);
            for (int i = 0; i < 16; i++)
            {
                ch16[i] = lut[(int)((bits >> (3 * i)) & 7ul)];
            }
        }

        private static void BlitBlock4x4(ReadOnlySpan<byte> blkRgba, int bx, int by, int w, int h, byte[] dst)
        {
            int px = bx * 4;
            int py = by * 4;
            int maxY = Math.Min(4, h - py);
            int maxX = Math.Min(4, w - px);
            for (int y = 0; y < maxY; y++)
            {
                int dstRow = ((py + y) * w + px) * 4;
                blkRgba.Slice(y * 16, maxX * 4).CopyTo(dst.AsSpan(dstRow));
            }
        }

        private static bool DecodeBc1(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int bw = (w + 3) / 4;
            int bh = (h + 3) / 4;
            if (src.Length < (long)bw * bh * 8L) return false;
            Span<byte> blkRgba = stackalloc byte[64];
            int off = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    DecodeBc1ColorBlock(src.Slice(off, 8), allowTransparent: true, blkRgba);
                    BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                    off += 8;
                }
            }

            return true;
        }

        private static bool DecodeBc2(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int bw = (w + 3) / 4;
            int bh = (h + 3) / 4;
            if (src.Length < (long)bw * bh * 16L) return false;
            Span<byte> blkRgba = stackalloc byte[64];
            int off = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    ulong alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(off, 8));
                    DecodeBc1ColorBlock(src.Slice(off + 8, 8), allowTransparent: false, blkRgba);
                    for (int i = 0; i < 16; i++)
                    {
                        blkRgba[i * 4 + 3] = (byte)(((alphaBits >> (4 * i)) & 0xFul) * 17ul);
                    }

                    BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                    off += 16;
                }
            }

            return true;
        }

        private static bool DecodeBc3(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int bw = (w + 3) / 4;
            int bh = (h + 3) / 4;
            if (src.Length < (long)bw * bh * 16L) return false;
            Span<byte> blkRgba = stackalloc byte[64];
            Span<byte> alphas = stackalloc byte[16];
            int off = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    DecodeBc4ChannelBlock(src.Slice(off, 8), signed: false, alphas);
                    DecodeBc1ColorBlock(src.Slice(off + 8, 8), allowTransparent: false, blkRgba);
                    for (int i = 0; i < 16; i++)
                    {
                        blkRgba[i * 4 + 3] = alphas[i];
                    }

                    BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                    off += 16;
                }
            }

            return true;
        }

        private static bool DecodeBc4(ReadOnlySpan<byte> src, int w, int h, bool signed, byte[] dst)
        {
            int bw = (w + 3) / 4;
            int bh = (h + 3) / 4;
            if (src.Length < (long)bw * bh * 8L) return false;
            Span<byte> blkRgba = stackalloc byte[64];
            Span<byte> red = stackalloc byte[16];
            int off = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    DecodeBc4ChannelBlock(src.Slice(off, 8), signed, red);
                    for (int i = 0; i < 16; i++)
                    {
                        byte v = red[i];
                        int o = i * 4;
                        blkRgba[o] = v; blkRgba[o + 1] = v; blkRgba[o + 2] = v; blkRgba[o + 3] = 255;
                    }

                    BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                    off += 8;
                }
            }

            return true;
        }

        private static bool DecodeBc5(ReadOnlySpan<byte> src, int w, int h, bool signed, byte[] dst)
        {
            int bw = (w + 3) / 4;
            int bh = (h + 3) / 4;
            if (src.Length < (long)bw * bh * 16L) return false;
            Span<byte> blkRgba = stackalloc byte[64];
            Span<byte> red = stackalloc byte[16];
            Span<byte> green = stackalloc byte[16];
            int off = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    DecodeBc4ChannelBlock(src.Slice(off, 8), signed, red);
                    DecodeBc4ChannelBlock(src.Slice(off + 8, 8), signed, green);
                    for (int i = 0; i < 16; i++)
                    {
                        int o = i * 4;
                        blkRgba[o] = red[i]; blkRgba[o + 1] = green[i]; blkRgba[o + 2] = 0; blkRgba[o + 3] = 255;
                    }

                    BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                    off += 16;
                }
            }

            return true;
        }

        // ── Spec-exact BC7 (BPTC) Modes 0..7 Decoder ──

        private readonly record struct Bc7ModeInfo(
            byte Subsets, byte PartBits, byte RotBits, byte IdxSelBits,
            byte ColorBits, byte AlphaBits, byte EndpointPBits, byte SharedPBits,
            byte IndexBits, byte AlphaIndexBits);

        private static readonly Bc7ModeInfo[] Bc7Modes =
        [
            new(3, 4, 0, 0, 4, 0, 1, 0, 3, 0), // Mode 0
            new(2, 6, 0, 0, 6, 0, 0, 1, 3, 0), // Mode 1
            new(3, 6, 0, 0, 5, 0, 0, 0, 2, 0), // Mode 2
            new(2, 6, 0, 0, 7, 0, 1, 0, 2, 0), // Mode 3
            new(1, 0, 2, 1, 5, 6, 0, 0, 2, 3), // Mode 4
            new(1, 0, 2, 0, 7, 8, 0, 0, 2, 2), // Mode 5
            new(1, 0, 0, 0, 7, 7, 1, 0, 4, 0), // Mode 6
            new(2, 6, 0, 0, 5, 5, 1, 0, 2, 0), // Mode 7
        ];

        private static readonly byte[] Bc7Weights2 = [0, 21, 43, 64];
        private static readonly byte[] Bc7Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
        private static readonly byte[] Bc7Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

        private static readonly ushort[] Bc7Part2 =
        [
            0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80,
            0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
            0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE,
            0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
            0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A,
            0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
            0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C,
            0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
        ];

        private static readonly uint[] Bc7Part3 =
        [
            0xAA685050u, 0x6A5A5040u, 0x5A5A4200u, 0x5450A0A8u, 0xA5A50000u, 0xA0A05050u, 0x5555A0A0u, 0x5A5A5050u,
            0xAA550000u, 0xAA555500u, 0xAAAA5500u, 0x90909090u, 0x94949494u, 0xA4A4A4A4u, 0xA9A59450u, 0x2A0A4250u,
            0xA5945040u, 0x0A425054u, 0xA5A5A500u, 0x55A0A0A0u, 0xA8A85454u, 0x6A6A4040u, 0xA4A45000u, 0x1A1A0500u,
            0x0050A4A4u, 0xAAA59090u, 0x14696914u, 0x69691400u, 0xA08585A0u, 0xAA821414u, 0x50A4A450u, 0x6A5A0200u,
            0xA9A58000u, 0x5090A0A8u, 0xA8A09050u, 0x24242424u, 0x00AA5500u, 0x24924924u, 0x24499224u, 0x50A50A50u,
            0x500AA550u, 0xAAAA4444u, 0x66660000u, 0xA5A0A5A0u, 0x50A050A0u, 0x69286928u, 0x44AAAA44u, 0x66666600u,
            0xAA444444u, 0x54A854A8u, 0x95809580u, 0x96969600u, 0xA85454A8u, 0x80959580u, 0xAA141414u, 0x96960000u,
            0xAAAA1414u, 0xA05050A0u, 0xA0A5A5A0u, 0x96000000u, 0x40804080u, 0xA9A8A9A8u, 0xAAAAAA44u, 0x2A4A5254u,
        ];

        private static readonly byte[] Bc7Anchor2 =
        [
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
            15,  2,  8,  2,  2,  8,  8, 15,  2,  8,  2,  2,  8,  8,  2,  2,
            15, 15,  6,  8,  2,  8, 15, 15,  2,  8,  2,  2,  2, 15, 15,  6,
             6,  2,  6,  8, 15, 15,  2,  2, 15, 15, 15, 15, 15,  2,  2, 15,
        ];

        private static readonly byte[] Bc7Anchor3Subset2 =
        [
             3,  3, 15, 15,  8,  3, 15, 15,  8,  8,  6,  6,  6,  5,  3,  3,
             3,  3,  8, 15,  3,  3,  6, 10,  5,  8,  8,  6,  8,  5, 15, 15,
             8, 15,  3,  5,  6, 10,  8, 15, 15,  3, 15,  5, 15, 15, 15, 15,
             3, 15,  5,  5,  5,  8,  5, 10,  5, 10,  8, 13, 15, 12,  3,  3,
        ];

        private static readonly byte[] Bc7Anchor3Subset3 =
        [
            15,  8,  8,  3, 15, 15,  3,  8, 15, 15, 15, 15, 15, 15, 15,  8,
            15,  8, 15,  3, 15,  8, 15,  8,  3, 15,  6, 10, 15, 15, 10,  8,
            15,  3, 15, 10, 10,  8,  9, 10,  6, 15,  8, 15,  3,  6,  6,  8,
            15,  3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,  3, 15, 15,  8,
        ];

        private ref struct BitReader128
        {
            private readonly ulong _lo;
            private readonly ulong _hi;
            private int _bitPos;

            public BitReader128(ReadOnlySpan<byte> blk16)
            {
                _lo = BinaryPrimitives.ReadUInt64LittleEndian(blk16.Slice(0, 8));
                _hi = BinaryPrimitives.ReadUInt64LittleEndian(blk16.Slice(8, 8));
                _bitPos = 0;
            }

            public int Read(int count)
            {
                if (count <= 0) return 0;
                ulong val;
                if (_bitPos + count <= 64)
                {
                    val = (_lo >> _bitPos) & ((1ul << count) - 1ul);
                }
                else if (_bitPos >= 64)
                {
                    val = (_hi >> (_bitPos - 64)) & ((1ul << count) - 1ul);
                }
                else
                {
                    int loBits = 64 - _bitPos;
                    int hiBits = count - loBits;
                    val = (_lo >> _bitPos) | ((_hi & ((1ul << hiBits) - 1ul)) << loBits);
                }

                _bitPos += count;
                return (int)val;
            }
        }

        private static byte ExpandBits(int value, int bits) =>
            (byte)((value << (8 - bits)) | (value >> (2 * bits - 8)));

        private static byte InterpolateBc7(byte e0, byte e1, int idx, int idxBits)
        {
            int w = idxBits switch
            {
                2 => Bc7Weights2[idx],
                3 => Bc7Weights3[idx],
                _ => Bc7Weights4[idx],
            };
            return (byte)(((64 - w) * e0 + w * e1 + 32) >> 6);
        }

        private static bool DecodeBc7(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
        {
            int bw = (w + 3) / 4;
            int bh = (h + 3) / 4;
            if (src.Length < (long)bw * bh * 16L) return false;
            Span<byte> blkRgba = stackalloc byte[64];
            int off = 0;
            for (int by = 0; by < bh; by++)
            {
                for (int bx = 0; bx < bw; bx++)
                {
                    DecodeBc7Block(src.Slice(off, 16), blkRgba);
                    BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                    off += 16;
                }
            }

            return true;
        }

        private static void DecodeBc7Block(ReadOnlySpan<byte> blk, Span<byte> rgba16)
        {
            byte first = blk[0];
            if (first == 0)
            {
                rgba16.Clear();
                return;
            }

            int mode = BitOperations.TrailingZeroCount((uint)first);
            if (mode > 7)
            {
                rgba16.Clear();
                return;
            }

            Bc7ModeInfo mi = Bc7Modes[mode];
            var br = new BitReader128(blk);
            _ = br.Read(mode + 1);

            int part = br.Read(mi.PartBits);
            int rot = br.Read(mi.RotBits);
            int idxSel = br.Read(mi.IdxSelBits);

            int epCount = mi.Subsets * 2;
            Span<int> epR = stackalloc int[6];
            Span<int> epG = stackalloc int[6];
            Span<int> epB = stackalloc int[6];
            Span<int> epA = stackalloc int[6];

            for (int i = 0; i < epCount; i++) epR[i] = br.Read(mi.ColorBits);
            for (int i = 0; i < epCount; i++) epG[i] = br.Read(mi.ColorBits);
            for (int i = 0; i < epCount; i++) epB[i] = br.Read(mi.ColorBits);
            if (mi.AlphaBits > 0)
            {
                for (int i = 0; i < epCount; i++) epA[i] = br.Read(mi.AlphaBits);
            }
            else
            {
                for (int i = 0; i < epCount; i++) epA[i] = 255;
            }

            int colorTotalBits = mi.ColorBits;
            int alphaTotalBits = mi.AlphaBits;
            if (mi.EndpointPBits != 0)
            {
                for (int i = 0; i < epCount; i++)
                {
                    int p = br.Read(1);
                    epR[i] = (epR[i] << 1) | p;
                    epG[i] = (epG[i] << 1) | p;
                    epB[i] = (epB[i] << 1) | p;
                    if (mi.AlphaBits > 0) epA[i] = (epA[i] << 1) | p;
                }

                colorTotalBits++;
                if (mi.AlphaBits > 0) alphaTotalBits++;
            }
            else if (mi.SharedPBits != 0)
            {
                for (int s = 0; s < mi.Subsets; s++)
                {
                    int p = br.Read(1);
                    int e0 = s * 2;
                    int e1 = e0 + 1;
                    epR[e0] = (epR[e0] << 1) | p; epR[e1] = (epR[e1] << 1) | p;
                    epG[e0] = (epG[e0] << 1) | p; epG[e1] = (epG[e1] << 1) | p;
                    epB[e0] = (epB[e0] << 1) | p; epB[e1] = (epB[e1] << 1) | p;
                }

                colorTotalBits++;
            }

            Span<byte> r8 = stackalloc byte[6];
            Span<byte> g8 = stackalloc byte[6];
            Span<byte> b8 = stackalloc byte[6];
            Span<byte> a8 = stackalloc byte[6];
            for (int i = 0; i < epCount; i++)
            {
                r8[i] = ExpandBits(epR[i], colorTotalBits);
                g8[i] = ExpandBits(epG[i], colorTotalBits);
                b8[i] = ExpandBits(epB[i], colorTotalBits);
                a8[i] = alphaTotalBits > 0 ? ExpandBits(epA[i], alphaTotalBits) : (byte)255;
            }

            int anchor1 = mi.Subsets == 2 ? Bc7Anchor2[part] : (mi.Subsets == 3 ? Bc7Anchor3Subset2[part] : -1);
            int anchor2 = mi.Subsets == 3 ? Bc7Anchor3Subset3[part] : -1;

            Span<byte> idx1 = stackalloc byte[16];
            Span<byte> idx2 = stackalloc byte[16];
            for (int i = 0; i < 16; i++)
            {
                bool isAnchor = i == 0 || i == anchor1 || i == anchor2;
                idx1[i] = (byte)br.Read(isAnchor ? mi.IndexBits - 1 : mi.IndexBits);
            }

            if (mi.AlphaIndexBits > 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    idx2[i] = (byte)br.Read(i == 0 ? mi.AlphaIndexBits - 1 : mi.AlphaIndexBits);
                }
            }

            for (int i = 0; i < 16; i++)
            {
                int sub = mi.Subsets switch
                {
                    2 => (Bc7Part2[part] >> i) & 1,
                    3 => (int)((Bc7Part3[part] >> (2 * i)) & 3u),
                    _ => 0,
                };
                int e0 = sub * 2;
                int e1 = e0 + 1;

                int cIdx;
                int cBits;
                int aIdx;
                int aBits;
                if (mi.AlphaIndexBits == 0)
                {
                    cIdx = idx1[i];
                    cBits = mi.IndexBits;
                    aIdx = idx1[i];
                    aBits = mi.IndexBits;
                }
                else if (idxSel == 0)
                {
                    cIdx = idx1[i];
                    cBits = mi.IndexBits;
                    aIdx = idx2[i];
                    aBits = mi.AlphaIndexBits;
                }
                else
                {
                    cIdx = idx2[i];
                    cBits = mi.AlphaIndexBits;
                    aIdx = idx1[i];
                    aBits = mi.IndexBits;
                }

                byte r = InterpolateBc7(r8[e0], r8[e1], cIdx, cBits);
                byte g = InterpolateBc7(g8[e0], g8[e1], cIdx, cBits);
                byte b = InterpolateBc7(b8[e0], b8[e1], cIdx, cBits);
                byte a = mi.AlphaBits > 0 ? InterpolateBc7(a8[e0], a8[e1], aIdx, aBits) : (byte)255;

                switch (rot)
                {
                    case 1: (r, a) = (a, r); break;
                    case 2: (g, a) = (a, g); break;
                    case 3: (b, a) = (a, b); break;
                }

                int o = i * 4;
                rgba16[o] = r;
                rgba16[o + 1] = g;
                rgba16[o + 2] = b;
                rgba16[o + 3] = a;
            }
        }
    }
}
