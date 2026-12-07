using System.Buffers.Binary;
using System.IO.Compression;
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
        int GroupDepth,
        int DisabledDepth,
        int ColorDepth,
        int VarDepth,
        int PrevMinSkip,
        int PrevMinId,
        int PrevMinGroup,
        int PrevMinDisabled,
        int PrevMinColor,
        int PrevMinVar,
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

        Image = 0x60,
        BeginCanvas = 0x61,
        CanvasImage = 0x62,
        CanvasLine = 0x63,
        CanvasRect = 0x64,
        CanvasCircle = 0x65,
        CanvasTriangle = 0x66,
        CanvasText = 0x67,
        EndCanvas = 0x68,

        BeginPlot = 0x70,
        PlotLine = 0x71,
        PlotLineXY = 0x72,
        PlotHLine = 0x73,
        EndPlot = 0x74,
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
    }

    private sealed record RendererEntry(long Token, string Id, int Priority, bool DrawWhenHidden, Action<IOverlayDraw> OnDraw);
    private sealed record TabEntry(long Token, OverlayRegisteredTab Tab);

    private readonly INativeBridge _bridge;
    private readonly Action<string, string, string> _log;
    private readonly Func<IReadOnlyList<string>> _loadedModsProvider;
    private readonly Lock _gate = new();
    private readonly Lock _logGate = new();
    private readonly List<RendererEntry> _renderers = [];
    private readonly List<TabEntry> _tabs = [];
    private readonly Dictionary<string, Func<string?, string>> _controlActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<OverlayLogEntry> _logRing = new(256);
    private readonly OverlayDrawWriter _writer = new();
    private readonly FrameEventMap _events = new();
    private byte[] _pollScratch = new byte[16384];
    private OverlayRegisteredTab[] _sortedTabs = [];
    private long _nextToken;
    private uint _nextTextureId;
    private ulong _frameSeq;
    private ulong _nativeLogCursor;
    private long _logSeq;
    private int _controlPort;
    private bool _lastSubmittedNonEmpty;
    private bool _loggedOverflow;
    private bool _disposed;

    /// <summary>Creates a new <see cref="OverlayService"/> bound to <paramref name="bridge"/>.</summary>
    public OverlayService(
        INativeBridge bridge,
        Action<string, string, string> log,
        Func<IReadOnlyList<string>> loadedModsProvider)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _loadedModsProvider = loadedModsProvider ?? throw new ArgumentNullException(nameof(loadedModsProvider));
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
        Config = config;
        _bridge.OverlaySetConfig(config);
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
        if (width == 0 || height == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Texture dimensions must be positive.");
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

        return new OverlayTextureHandle(id);
    }

    /// <inheritdoc/>
    public void DestroyTexture(OverlayTextureHandle handle)
    {
        if (handle.IsValid)
        {
            _bridge.OverlayDestroyTexture(handle.Id);
        }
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
        lock (_gate)
        {
            snapshot = _renderers.Count == 0 ? [] : [.. _renderers];
        }

        PollAndDispatchEvents();

        if (snapshot.Length == 0)
        {
            if (_lastSubmittedNonEmpty && _bridge.OverlaySubmitFrame([], ++_frameSeq))
            {
                _lastSubmittedNonEmpty = false;
            }

            return;
        }

        OverlayState state = _bridge.OverlayGetState();
        bool visible = state.IsVisible || state.HasModalAlerts;

        _writer.BeginFrame(state, _events);
        bool drewAny = false;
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
        }
    }

    private void PollAndDispatchEvents()
    {
        _events.Clear();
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
                    _events.CollapsingStates[widgetId] = p[0] != 0;
                    break;
                case EvtKind.CanvasInput when plen >= 32:
                {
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
                        IsDragging: p[31] != 0);
                    if (_events.CanvasInputs.TryGetValue(widgetId, out OverlayCanvasInput prev))
                    {
                        bool prevClicked = prev.LeftClicked || prev.RightClicked;
                        bool curClicked = incoming.LeftClicked || incoming.RightClicked;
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
        lock (_gate)
        {
            _renderers.Clear();
            _tabs.Clear();
            _sortedTabs = [];
            _controlActions.Clear();
        }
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
        public readonly Dictionary<uint, string> TextChanged = [];
        public readonly Dictionary<uint, string> TextSubmitted = [];
        public readonly Dictionary<uint, string> TextTab = [];
        public readonly Dictionary<uint, int> TextHistory = [];
        public readonly HashSet<uint> ClosedWindows = [];
        public readonly HashSet<uint> SelectedTabs = [];
        public readonly Dictionary<uint, bool> CollapsingStates = [];
        public readonly Dictionary<uint, OverlayCanvasInput> CanvasInputs = [];

        public void Clear()
        {
            Clicks.Clear();
            Bools.Clear();
            Ints.Clear();
            Floats.Clear();
            TextChanged.Clear();
            TextSubmitted.Clear();
            TextTab.Clear();
            TextHistory.Clear();
            ClosedWindows.Clear();
            SelectedTabs.Clear();
            CollapsingStates.Clear();
            CanvasInputs.Clear();
        }
    }

    private sealed class OverlayDrawWriter : IOverlayDraw
    {
        private byte[] _buf = new byte[65536];
        private int _pos;
        private uint _cmdCount;
        private readonly Stack<int> _skipPatchStack = new(32);
        private readonly Stack<uint> _idStack = new(32);
        private int _groupDepth;
        private int _disabledDepth;
        private int _colorDepth;
        private int _varDepth;
        private int _minSkipDepth;
        private int _minIdDepth = 1;
        private int _minGroupDepth;
        private int _minDisabledDepth;
        private int _minColorDepth;
        private int _minVarDepth;
        private bool _scopeFault;
        private FrameEventMap _events = new();
        private OverlayState _state = OverlayState.Empty;

        public OverlayState State => _state;
        public float Scale => _state.EffectiveScale > 0.01f ? _state.EffectiveScale : 1.0f;
        public uint CmdCount => _cmdCount;
        public bool Overflowed { get; private set; }

        public void MarkFaulted() => _scopeFault = true;

        public WriterCheckpoint EnterGuardedScope()
        {
            var cp = new WriterCheckpoint(
                _pos, _cmdCount,
                _skipPatchStack.Count, _idStack.Count, _groupDepth, _disabledDepth, _colorDepth, _varDepth,
                _minSkipDepth, _minIdDepth, _minGroupDepth, _minDisabledDepth, _minColorDepth, _minVarDepth,
                _scopeFault);
            _minSkipDepth = _skipPatchStack.Count;
            _minIdDepth = _idStack.Count;
            _minGroupDepth = _groupDepth;
            _minDisabledDepth = _disabledDepth;
            _minColorDepth = _colorDepth;
            _minVarDepth = _varDepth;
            _scopeFault = false;
            return cp;
        }

        public bool HasScopeMismatch(WriterCheckpoint cp) =>
            _scopeFault ||
            _skipPatchStack.Count != cp.SkipDepth ||
            _idStack.Count != cp.IdDepth ||
            _groupDepth != cp.GroupDepth ||
            _disabledDepth != cp.DisabledDepth ||
            _colorDepth != cp.ColorDepth ||
            _varDepth != cp.VarDepth;

        public void LeaveGuardedScope(WriterCheckpoint cp)
        {
            _minSkipDepth = cp.PrevMinSkip;
            _minIdDepth = cp.PrevMinId;
            _minGroupDepth = cp.PrevMinGroup;
            _minDisabledDepth = cp.PrevMinDisabled;
            _minColorDepth = cp.PrevMinColor;
            _minVarDepth = cp.PrevMinVar;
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

            _groupDepth = cp.GroupDepth;
            _disabledDepth = cp.DisabledDepth;
            _colorDepth = cp.ColorDepth;
            _varDepth = cp.VarDepth;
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
            _groupDepth = 0;
            _disabledDepth = 0;
            _colorDepth = 0;
            _varDepth = 0;
            _minSkipDepth = 0;
            _minIdDepth = 1;
            _minGroupDepth = 0;
            _minDisabledDepth = 0;
            _minColorDepth = 0;
            _minVarDepth = 0;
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
                // Clamp UTF-8 safely without breaking the binary length prefix.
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

        public void SetPassthroughHotkeys(ReadOnlySpan<ushort> virtualKeys)
        {
            int count = Math.Min(virtualKeys.Length, 255);
            WriteHdr(CmdOp.SetPassthroughHotkeys);
            WriteU8((byte)count);
            for (int i = 0; i < count; i++)
            {
                WriteU16(virtualKeys[i]);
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
        }

        public void TableSetupColumn(string label, OverlayTableColumnFlags flags = OverlayTableColumnFlags.None, float initWidthOrWeight = 0f)
        {
            WriteHdr(CmdOp.TableSetupColumn);
            WriteU32((uint)flags);
            WriteF32(initWidthOrWeight);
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

        public void EndTable()
        {
            if (_skipPatchStack.Count <= _minSkipDepth || _idStack.Count <= _minIdDepth) { _scopeFault = true; return; }
            _idStack.Pop();
            WriteHdr(CmdOp.EndTable);
            PopAndPatchSkip();
        }

        public bool BeginCollapsingHeader(string label, OverlayTreeNodeFlags flags = OverlayTreeNodeFlags.None, bool? forceOpen = null)
        {
            uint hid = HashId(label);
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

        public void BeginGroup() { _groupDepth++; WriteHdr(CmdOp.BeginGroup); }
        public void EndGroup()
        {
            if (_groupDepth <= _minGroupDepth) { _scopeFault = true; return; }
            _groupDepth--;
            WriteHdr(CmdOp.EndGroup);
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

        public void EndTooltip()
        {
            WriteHdr(CmdOp.EndTooltip);
            PopAndPatchSkip();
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

        public void PopStyleVar(int count = 1)
        {
            if (count < 0 || _varDepth - count < _minVarDepth) { _scopeFault = true; return; }
            _varDepth -= count;
            WriteHdr(CmdOp.PopStyleVar);
            WriteI32(count);
        }

        public void SetCursorPosX(float x) { WriteHdr(CmdOp.SetCursorPosX); WriteF32(x); }
        public void SetCursorPosY(float y) { WriteHdr(CmdOp.SetCursorPosY); WriteF32(y); }

        public void Text(string text) { WriteHdr(CmdOp.Text); WriteStr(text); }

        public void TextColored(uint abgr, string text)
        {
            WriteHdr(CmdOp.TextColored);
            WriteU32(abgr);
            WriteStr(text);
        }

        public void TextWrapped(string text, uint? abgr = null)
        {
            WriteHdr(CmdOp.TextWrapped);
            WriteU32(abgr ?? 0xFFFFFFFFu);
            WriteU8(abgr.HasValue ? (byte)1 : (byte)0);
            WriteStr(text);
        }

        public void TextDisabled(string text) { WriteHdr(CmdOp.TextDisabled); WriteStr(text); }
        public void BulletText(string text) { WriteHdr(CmdOp.BulletText); WriteStr(text); }

        public void ProgressBar(float fraction, float width = -1f, float height = 0f, string? overlay = null)
        {
            WriteHdr(CmdOp.ProgressBar);
            WriteF32(fraction);
            WriteF32(width);
            WriteF32(height);
            WriteStr(overlay);
        }

        public void BadgeChip(string label, uint backgroundAbgr, uint foregroundAbgr)
        {
            WriteHdr(CmdOp.BadgeChip);
            WriteU32(backgroundAbgr);
            WriteU32(foregroundAbgr);
            WriteStr(label);
        }

        public bool Button(string label, float width = 0f, float height = 0f)
        {
            uint id = HashId(label);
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
            WriteHdr(CmdOp.SmallButton);
            WriteU32(id);
            WriteStr(label);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool CopyButton(string label, string textToCopy)
        {
            uint id = HashId(label);
            WriteHdr(CmdOp.CopyButton);
            WriteU32(id);
            WriteStr(label);
            WriteStr(textToCopy);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
        }

        public bool Checkbox(string label, ref bool value)
        {
            uint id = HashId(label);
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

        public bool Selectable(string label, bool selected = false, OverlaySelectableFlags flags = OverlaySelectableFlags.None, float width = 0f, float height = 0f)
        {
            uint id = HashId(label);
            WriteHdr(CmdOp.Selectable);
            WriteU32(id);
            WriteU8(selected ? (byte)1 : (byte)0);
            WriteU32((uint)flags);
            WriteF32(width);
            WriteF32(height);
            WriteStr(label);
            return _events.Clicks.TryGetValue(id, out byte f) && (f & 1) != 0;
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

            WriteHdr(CmdOp.InputText);
            WriteU32(id);
            WriteU32((uint)flags);
            WriteU16((ushort)Math.Clamp(maxLength, 16, 16384));
            WriteU8(forceSetBuffer ? (byte)1 : (byte)0);
            WriteStr(label);
            WriteStr(hint);
            WriteStr(value);
            return new OverlayInputTextResult(changed, submitted, tabPressed, histDelta);
        }

        public bool SliderFloat(string label, ref float value, float min, float max, string format = "%.2f")
        {
            uint id = HashId(label);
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

        public bool Combo(string label, ref int selectedIndex, IReadOnlyList<string> items)
        {
            uint id = HashId(label);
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
            WriteHdr(CmdOp.Image);
            WriteU32(texture.Id);
            WriteF32(width); WriteF32(height);
            WriteF32(uv0X); WriteF32(uv0Y); WriteF32(uv1X); WriteF32(uv1Y);
        }

        public OverlayCanvasInput BeginCanvas(string id, float width, float height, uint backgroundAbgr)
        {
            uint hid = HashId(id);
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

        public void BeginPlot(string title, float width = -1f, float height = 160f, string? xLabel = null, string? yLabel = null, bool autoFit = true, double yMin = 0.0, double yMax = 0.0, uint plotFlags = 0)
        {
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
            Ensure(count * 4);
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos, 4), values[i]);
                _pos += 4;
            }

            WriteStr(label);
        }

        public void PlotLineXY(string label, ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr)
        {
            int count = Math.Min(Math.Min(xs.Length, ys.Length), 100_000);
            WriteHdr(CmdOp.PlotLineXY);
            WriteU32(abgr);
            WriteU32((uint)count);
            Ensure(count * 8);
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos, 4), xs[i]);
                _pos += 4;
            }

            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos, 4), ys[i]);
                _pos += 4;
            }

            WriteStr(label);
        }

        public void PlotHorizontalLine(string label, double yValue, uint abgr)
        {
            WriteHdr(CmdOp.PlotHLine);
            WriteU32(abgr);
            WriteF64(yValue);
            WriteStr(label);
        }

        public void EndPlot()
        {
            WriteHdr(CmdOp.EndPlot);
            PopAndPatchSkip();
        }
    }
}
