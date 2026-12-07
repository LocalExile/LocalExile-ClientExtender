using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using DualMod.OverlayWorkbench.Shared;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace DualMod.OverlayWorkbench.Client;

/// <summary>
/// Official LECE 1.6.0 Dear ImGui + ImPlot showcase client mod demonstrating:
/// <list type="bullet">
///   <item>Mod-Tab Hub registration (<see cref="IOverlayService.RegisterTab"/>) with window menu bar;</item>
///   <item>Click-through <c>BackgroundDrawList</c> world-space entity &amp; pin markers via <see cref="ICameraService.TryWorldToScreen"/>;</item>
///   <item>Interactive always-on HUD window (<c>drawWhenHidden: true</c>) and per-renderer pass-through hotkeys;</item>
///   <item>Multi-axis ImPlot live frame-time line + secondary Y2 DPS bar + histogram charts;</item>
///   <item>Pure-C# game <c>.dds</c> icon loading (<see cref="IOverlayService.LoadGameTexture"/> + procedural DDS fallback);</item>
///   <item>Sortable, virtualized (<see cref="IOverlayDraw.BeginListClipper"/>) marker table with <see cref="IOverlayDraw.SelectableEx"/>, context menus, and drag-and-drop reordering;</item>
///   <item>Mod-namespaced loopback control action (<c>overlayworkbench/status</c>).</item>
/// </list>
/// </summary>
public sealed class OverlayWorkbenchClientMod : IClientMod
{
    private const int TelemetryCapacity = 64;

    private IClientContext? _context;
    private bool _unloading;

    // UI toggles & styling controls
    private bool _showWorldMarkers = true;
    private bool _showMiniHud = true;
    private bool _pauseCharts;
    private int _chartMode; // 0 = Line+DPS Bars, 1 = Frame-Time Histogram
    private float _markerRadius = 11f;
    private float _tintR = 0.85f;
    private float _tintG = 0.70f;
    private float _tintB = 0.41f;
    private float _tintA = 0.95f;
    private string _filterQuery = string.Empty;
    private uint _selectedPinId;
    private string _lastContextAction = "None";

    // Telemetry buffers (fixed ring arrays to avoid per-frame allocations)
    private readonly float[] _frameMsRing = new float[TelemetryCapacity];
    private readonly float[] _dpsRing = new float[TelemetryCapacity];
    private int _sampleCount;
    private float _lastFrameMs = 8.3f;
    private float _lastDps = 2400f;

    // Pinned world markers (seeded with sample POIs + merged with server pins)
    private readonly List<WorkbenchWorldPin> _pins = [];
    private int _activeSortColumn = 3; // ThreatScore
    private OverlaySortDirection _activeSortDir = OverlaySortDirection.Descending;

    // Loaded DDS icon texture
    private OverlayTextureHandle _iconTexture;
    private bool _iconLoadedFromGameArchive;
    private uint _iconWidth;
    private uint _iconHeight;

    // Event hook cleanup handles
    private Action<ushort>? _passthroughHandler;
    private Action<LocalExile.Client.Sdk.Protocol.ServerHandshake>? _handshakeHandler;
    private Action<AreaEventArgs>? _areaEnteredHandler;

    /// <summary>Gets whether click-through world-space markers are enabled.</summary>
    public bool ShowWorldMarkers => _showWorldMarkers;

    /// <summary>Gets whether the interactive always-on mini HUD is enabled.</summary>
    public bool ShowMiniHud => _showMiniHud;

    /// <summary>Gets the active icon texture handle.</summary>
    public OverlayTextureHandle IconTexture => _iconTexture;

    /// <summary>Gets the number of world pins currently tracked.</summary>
    public int PinCount => _pins.Count;

    /// <summary>Gets the currently selected pin identifier.</summary>
    public uint SelectedPinId => _selectedPinId;

    /// <summary>Gets the most recent context-menu or drag-drop action description.</summary>
    public string LastContextAction => _lastContextAction;

    /// <summary>Gets the current ordered pin identifiers (reflecting live table sort specs).</summary>
    public IReadOnlyList<uint> GetOrderedPinIds() => [.. _pins.Select(static p => p.PinId)];

    /// <inheritdoc/>
    public void Load(IClientContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _unloading = false;
        _sampleCount = 0;
        _pins.Clear();

        SeedInitialData();
        EnsureIconLoaded(context.Game.Overlay);

        // 1. Register showcase tab in the shared Mod-Tab Hub.
        context.TrackDisposable(context.Game.Overlay.RegisterTab(
            new OverlayTabDescriptor(
                Id: WorkbenchProtocol.HubTabId,
                Label: "Overlay Workbench",
                Group: "MODS",
                Order: 40,
                Summary: "LECE 1.6.0 ImGui/ImPlot showcase: world markers, always-on HUD, DDS icons, sortable tables, charts.",
                OwnerModId: WorkbenchProtocol.ModId),
            DrawWorkbenchTab));

        // 2. Register click-through BackgroundDrawList world-space marker renderer (active even while hidden!).
        context.TrackDisposable(context.Game.Overlay.RegisterRenderer(
            "overlayworkbench.world_markers",
            DrawWorldMarkers,
            priority: 10,
            drawWhenHidden: true));

        // 3. Register compact interactive always-on HUD window (drawWhenHidden: true, receives mouse when hovered!).
        context.TrackDisposable(context.Game.Overlay.RegisterRenderer(
            "overlayworkbench.mini_hud",
            DrawMiniHud,
            priority: 20,
            drawWhenHidden: true));

        // 4. Listen for per-renderer pass-through hotkey (F9 toggles world markers).
        _passthroughHandler = vk =>
        {
            if (!_unloading && vk == WorkbenchProtocol.ToggleMarkersVirtualKey)
            {
                _showWorldMarkers = !_showWorldMarkers;
                _lastContextAction = _showWorldMarkers ? "Markers ON (F9)" : "Markers OFF (F9)";
            }
        };
        context.Game.Overlay.PassthroughHotkeyPressed += _passthroughHandler;

        // 5. Subscribe to server telemetry snapshots on channel "overlayworkbench".
        context.TrackDisposable(context.Net.On<WorkbenchSyncResponse>(OnServerSync));

        // 6. Register mod-namespaced loopback control action: POST /action/overlayworkbench/status
        context.TrackDisposable(context.Game.Overlay.RegisterControlAction(
            WorkbenchProtocol.ModId,
            "status",
            HandleStatusControlAction));

        // 7. Defer server snapshot sync until handshake / area entry when live connection is ready
        //    (avoids SendRulesetPacket failures while mods load on the pre-game Login screen).
        _handshakeHandler = _ => TryRequestServerSync();
        context.Net.HandshakeCompleted += _handshakeHandler;
        _areaEnteredHandler = _ => TryRequestServerSync();
        context.Game.Lifecycle.AreaEntered += _areaEnteredHandler;
        if (context.Net.IsHandshakeComplete)
        {
            TryRequestServerSync();
        }

        context.Logger.Info("Overlay Workbench 1.6.0 loaded (BackgroundDrawList markers, always-on HUD, ImPlot charts, DDS icon loader).");
    }

    /// <inheritdoc/>
    public void OnFrame(float deltaSeconds)
    {
        if (_unloading || _context is null)
        {
            return;
        }

        if (_pauseCharts)
        {
            return;
        }

        OverlayState st = _context.Game.Overlay.GetState();
        float ms = st.FrameMs > 0.05f ? st.FrameMs : Math.Clamp(deltaSeconds * 1000f, 1f, 66.7f);
        _lastFrameMs = ms;
        PushPairedSample(ms, _lastDps);
    }

    /// <inheritdoc/>
    public void Unload()
    {
        _unloading = true;
        if (_context is not null)
        {
            if (_passthroughHandler is not null)
            {
                _context.Game.Overlay.PassthroughHotkeyPressed -= _passthroughHandler;
                _passthroughHandler = null;
            }

            if (_handshakeHandler is not null)
            {
                _context.Net.HandshakeCompleted -= _handshakeHandler;
                _handshakeHandler = null;
            }

            if (_areaEnteredHandler is not null)
            {
                _context.Game.Lifecycle.AreaEntered -= _areaEnteredHandler;
                _areaEnteredHandler = null;
            }

            if (_iconTexture.IsValid && !_iconLoadedFromGameArchive)
            {
                _context.Game.Overlay.DestroyTexture(_iconTexture);
            }
        }

        _iconTexture = default;
        _iconLoadedFromGameArchive = false;
        _pins.Clear();
        _context = null;
    }

    private void TryRequestServerSync()
    {
        IClientContext? ctx = _context;
        if (_unloading || ctx is null || !ctx.Net.Transport.IsConnected)
        {
            return;
        }

        try
        {
            ctx.Net.Send(new WorkbenchSyncRequest(32));
        }
        catch (InvalidOperationException ex)
        {
            ctx.Logger.Warn($"Overlay Workbench skipped server sync while socket was not ready: {ex.Message}");
        }
    }

    private void SeedInitialData()
    {
        for (int i = 0; i < 16; i++)
        {
            float ms = 7.5f + ((i % 4) * 1.15f);
            float dps = 1800f + (i * 175f);
            _frameMsRing[i] = ms;
            _dpsRing[i] = dps;
        }

        _sampleCount = 16;
        _lastFrameMs = _frameMsRing[15];
        _lastDps = _dpsRing[15];

        _pins.Add(new WorkbenchWorldPin(1001u, "Shrine Beacon", 120f, 140f, 0f, 45f));
        _pins.Add(new WorkbenchWorldPin(1002u, "Rare Rogue Exile", 240f, 195f, 0f, 92f));
        _pins.Add(new WorkbenchWorldPin(1003u, "Essence Monolith", 180f, 260f, 0f, 78f));
        _pins.Add(new WorkbenchWorldPin(1004u, "Expedition Chest", 310f, 110f, 0f, 30f));
        ApplySort();
    }

    private void EnsureIconLoaded(IOverlayService overlay)
    {
        // Try loading stock PoE .dds buff icon first (cached automatically by OverlayService).
        OverlayTextureHandle gameIcon = overlay.LoadGameTexture(WorkbenchProtocol.DefaultBuffIconPath);
        if (gameIcon.IsValid)
        {
            _iconTexture = gameIcon;
            _iconLoadedFromGameArchive = true;
            overlay.TryGetTextureSize(gameIcon, out _iconWidth, out _iconHeight);
            return;
        }

        // Offline / test fallback: synthesize a crisp 16x16 gold-diamond RGBA8 DDS and decode via CreateTextureFromDds.
        byte[] fallbackDds = BuildProceduralIconDds(16, 16);
        OverlayTextureHandle localIcon = overlay.CreateTextureFromDds(fallbackDds);
        if (!localIcon.IsValid)
        {
            // Fallback when running behind a pre-1.6.0 IOverlayService wrapper whose DIM returns default.
            localIcon = overlay.CreateOrUpdateTexture(16, 16, fallbackDds.AsSpan(148));
        }

        if (localIcon.IsValid)
        {
            _iconTexture = localIcon;
            _iconLoadedFromGameArchive = false;
            if (!overlay.TryGetTextureSize(localIcon, out _iconWidth, out _iconHeight))
            {
                _iconWidth = 16;
                _iconHeight = 16;
            }
        }
    }

    private void OnServerSync(WorkbenchSyncResponse response)
    {
        if (_unloading || response is null)
        {
            return;
        }

        foreach (WorkbenchDpsSample sample in response.Samples)
        {
            _lastDps = sample.Dps;
            PushPairedSample(_lastFrameMs, sample.Dps);
        }

        if (response.Pins.Count > 0)
        {
            foreach (WorkbenchWorldPin pin in response.Pins)
            {
                _pins.RemoveAll(p => p.PinId == pin.PinId);
                _pins.Add(pin);
            }

            ApplySort();
        }
    }

    private void DrawWorldMarkers(IOverlayDraw ui)
    {
        if (_unloading || _context is null)
        {
            return;
        }

        // Always register F9 passthrough toggle (even when markers are OFF) so F9 can toggle back ON!
        ui.SetPassthroughHotkeys([WorkbenchProtocol.ToggleMarkersVirtualKey]);

        if (!_showWorldMarkers)
        {
            return;
        }

        ICameraService camera = _context.Game.Camera;
        uint tintAbgr = PackColor(_tintR, _tintG, _tintB, _tintA);

        ui.BeginScreenDraw(OverlayDrawLayer.Background);

        // 1. Project pinned workbench markers to screen coordinates.
        foreach (WorkbenchWorldPin pin in _pins)
        {
            if (!camera.TryWorldToScreen(pin.WorldX, pin.WorldY, pin.WorldZ, out float sx, out float sy))
            {
                continue;
            }

            bool selected = pin.PinId == _selectedPinId;
            uint ringColor = selected ? OverlayColors.Accent : (pin.ThreatScore >= 75f ? OverlayColors.Bad : tintAbgr);
            ui.DrawCircle(sx, sy, _markerRadius, ringColor, filled: false, thickness: selected ? 2.5f : 1.75f, segments: 24);
            ui.DrawLine(sx, sy - _markerRadius, sx, sy - _markerRadius - 14f, ringColor, 1.5f);
            ui.DrawRect(sx - 44f, sy - _markerRadius - 34f, sx + 74f, sy - _markerRadius - 14f, OverlayColors.Rgba(15, 18, 24, 210), filled: true, rounding: 4f);
            if (_iconTexture.IsValid)
            {
                ui.DrawImage(_iconTexture, sx - 41f, sy - _markerRadius - 32f, sx - 25f, sy - _markerRadius - 16f, tintAbgr);
            }

            ui.DrawText(sx - 21f, sy - _markerRadius - 31f, OverlayColors.Text, pin.Label, fontScale: 0.95f);
        }

        // 2. Also project live world entities nearby (hostile/unique monsters or chests).
        IReadOnlyList<WorldEntitySnapshot> entities = _context.Game.World.GetEntities(new WorldEntityQuery(MaxResults: 16));
        foreach (WorldEntitySnapshot e in entities)
        {
            if (!camera.TryWorldToScreen(e.Position, out float ex, out float ey))
            {
                continue;
            }

            uint col = e.Kind == WorldEntityKind.Monster ? OverlayColors.Warn : OverlayColors.Ok;
            ui.DrawTriangle(ex, ey - 10f, ex - 6f, ey + 4f, ex + 6f, ey + 4f, col, filled: true);
        }

        ui.EndScreenDraw();
    }

    private void DrawMiniHud(IOverlayDraw ui)
    {
        if (_unloading || !_showMiniHud)
        {
            return;
        }

        // Interactive always-on HUD (DrawWhenHidden = true, NO NoMouseInputs so buttons remain clickable!).
        ui.SetNextWindowPos(18f, 18f, OverlayCond.FirstUseEver);
        ui.SetNextWindowBgAlpha(0.92f);
        ui.BeginWindow(
            "Overlay Workbench HUD###workbench_mini_hud",
            OverlayWindowFlags.AlwaysAutoResize | OverlayWindowFlags.NoCollapse);

        if (_iconTexture.IsValid)
        {
            ui.Image(_iconTexture, 20f, 20f, PackColor(_tintR, _tintG, _tintB, 1f));
            ui.SameLine();
        }

        ui.TextColored(OverlayColors.Gold, $"FPS {ui.State.Fps:F0}  |  {_lastFrameMs:F1} ms");
        ui.SameLine();
        if (ui.SmallButton(_showWorldMarkers ? "Markers: ON" : "Markers: OFF"))
        {
            _showWorldMarkers = !_showWorldMarkers;
        }

        ui.SameLine();
        if (ui.SmallButton(_pauseCharts ? "Resume" : "Pause"))
        {
            _pauseCharts = !_pauseCharts;
        }

        ui.EndWindow();
    }

    private void DrawWorkbenchTab(IOverlayDraw ui)
    {
        if (_unloading)
        {
            return;
        }

        // Child window with MenuBar demonstrating LECE 1.6.0 MenuBar + BeginMenu + MenuItem!
        OverlayVec2 avail = ui.GetContentRegionAvail();
        float childH = avail.Y > 200f ? avail.Y : 520f;
        ui.BeginChild("workbench_root", 0f, childH, OverlayChildFlags.Borders, OverlayWindowFlags.MenuBar);

        ui.BeginMenuBar();
        ui.BeginMenu("View");
        ui.MenuItem("World Markers (F9)", "F9", ref _showWorldMarkers);
        ui.MenuItem("Always-On Mini HUD", null, ref _showMiniHud);
        ui.MenuItem("Pause Live Charts", null, ref _pauseCharts);
        ui.EndMenu();
        ui.BeginMenu("Actions");
        if (ui.MenuItem("Sync From Server"))
        {
            TryRequestServerSync();
            _lastContextAction = "Requested Server Sync";
        }

        if (ui.MenuItem("Reset Sample Pins"))
        {
            _pins.Clear();
            SeedInitialData();
            _lastContextAction = "Reset Pins";
        }

        ui.EndMenu();
        ui.EndMenuBar();

        // Header bar with DDS icon + style controls
        if (_iconTexture.IsValid)
        {
            if (ui.ImageButton("wb_icon_btn", _iconTexture, 28f, 28f, OverlayColors.CanvasBg, PackColor(_tintR, _tintG, _tintB, 1f)))
            {
                _showWorldMarkers = !_showWorldMarkers;
            }

            if (ui.IsItemHovered())
            {
                ui.BeginTooltip();
                ui.Text($"Icon: {(_iconLoadedFromGameArchive ? WorkbenchProtocol.DefaultBuffIconPath : "Procedural DDS fallback")} ({_iconWidth}x{_iconHeight})");
                ui.EndTooltip();
            }

            ui.SameLine();
        }

        ui.BeginGroup();
        ui.TextColored(OverlayColors.Gold, "LECE 1.6.0 Overlay Workbench");
        ui.TextDisabled($"Last action: {_lastContextAction} | Pins: {_pins.Count} | Samples: {_sampleCount}");
        ui.EndGroup();

        ui.Separator();

        // Styling & chart mode tree node
        if (ui.BeginTreeNode("Marker & Chart Configuration", OverlayTreeNodeFlags.DefaultOpen))
        {
            ui.DragFloat("Marker Radius", ref _markerRadius, speed: 0.25f, min: 4f, max: 40f, format: "%.1f px");
            ui.ColorEdit4("Marker Tint", ref _tintR, ref _tintG, ref _tintB, ref _tintA, OverlayColorEditFlags.AlphaBar);
            ui.RadioButton("Frame-Time + DPS Bars (Y2)", ref _chartMode, 0);
            ui.SameLine();
            ui.RadioButton("Frame-Time Histogram", ref _chartMode, 1);
            ui.EndTreeNode();
        }
        else
        {
            ui.EndTreeNode();
        }

        // ImPlot 1.6.0 telemetry charts
        ReadOnlySpan<float> msSpan = _frameMsRing.AsSpan(0, _sampleCount);
        ReadOnlySpan<float> dpsSpan = _dpsRing.AsSpan(0, _sampleCount);
        if (_chartMode == 0)
        {
            ui.BeginPlot(
                "Live Telemetry (Frame ms + DPS)",
                width: -1f,
                height: 170f,
                flags: OverlayPlotFlags.Crosshairs,
                xLabel: "Sample",
                yLabel: "Frame (ms)",
                autoFit: true,
                yMin: 0.0,
                yMax: 35.0,
                y2Label: "DPS",
                y2Min: 0.0,
                y2Max: 8000.0);
            ui.PlotLine("Frame ms", msSpan, OverlayColors.Ok, shaded: true, fillAlpha: 0.28f, marker: OverlayPlotMarker.Circle, markerSize: 3f);
            ui.PlotHorizontalLine("60 FPS (16.67ms)", 16.67, OverlayColors.Warn);
            ui.PlotSetAxis(OverlayPlotAxis.Y2);
            ui.PlotBars("DPS", dpsSpan, OverlayColors.Gold, barSize: 0.55, fillAlpha: 0.45f);
            if (_sampleCount > 0)
            {
                ui.PlotAnnotation(_sampleCount - 1, _lastDps, OverlayColors.Gold, $"{_lastDps:F0} DPS");
            }

            if (ui.IsPlotHovered())
            {
                OverlayPlotPoint mp = ui.GetPlotMousePos(OverlayPlotAxis.X1, OverlayPlotAxis.Y2);
                ui.PlotText($"@{mp.X:F1}", mp.X, mp.Y, pixelOffsetX: 6f, pixelOffsetY: -6f, abgr: OverlayColors.Accent);
            }

            ui.EndPlot();
        }
        else
        {
            ui.BeginPlot(
                "Frame-Time Distribution",
                width: -1f,
                height: 170f,
                flags: OverlayPlotFlags.None,
                xLabel: "ms",
                yLabel: "Count");
            ui.PlotHistogram("Frame ms bins", msSpan, OverlayColors.Accent, bins: 8, fillAlpha: 0.75f);
            ui.PlotVerticalLine("16.67ms", 16.67, OverlayColors.Warn);
            ui.EndPlot();
        }

        ui.SeparatorText("World Markers (Sortable + Virtualized + Context Menu)");
        ui.InputText("##pin_filter", ref _filterQuery, hint: "Filter pins by label...");

        List<WorkbenchWorldPin> visiblePins = string.IsNullOrWhiteSpace(_filterQuery)
            ? [.. _pins]
            : [.. _pins.Where(p => p.Label.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase))];

        ui.BeginTable(
            "wb_pins_table",
            4,
            OverlayTableFlags.DataTable | OverlayTableFlags.Sortable | OverlayTableFlags.SortMulti | OverlayTableFlags.Hideable,
            outerWidth: 0f,
            outerHeight: 160f);
        ui.TableSetupScrollFreeze(0, 1);
        ui.TableSetupColumn("ID", OverlayTableColumnFlags.WidthFixed, 64f, userId: 1u);
        ui.TableSetupColumn("Marker", OverlayTableColumnFlags.WidthStretch, 0f, userId: 2u);
        ui.TableSetupColumn("World Pos", OverlayTableColumnFlags.WidthFixed, 120f, userId: 3u);
        ui.TableSetupColumn("Threat", OverlayTableColumnFlags.WidthFixed | OverlayTableColumnFlags.DefaultSort, 72f, userId: 4u);
        ui.TableHeadersRow();

        OverlayTableSortSpecs sortSpecs = ui.TableGetSortSpecs();
        if (sortSpecs.IsDirty && sortSpecs.Specs.Count > 0)
        {
            _activeSortColumn = sortSpecs.Specs[0].ColumnIndex;
            _activeSortDir = sortSpecs.Specs[0].Direction;
            ApplySort();
            visiblePins = string.IsNullOrWhiteSpace(_filterQuery)
                ? [.. _pins]
                : [.. _pins.Where(p => p.Label.Contains(_filterQuery, StringComparison.OrdinalIgnoreCase))];
        }

        uint? pendingRemovePinId = null;
        string? pendingRemoveLabel = null;
        (uint SrcId, uint DstId)? pendingReorder = null;

        OverlayListClipperRange range = ui.BeginListClipper("wb_pins_clip", visiblePins.Count, itemHeight: 22f);
        Span<byte> dndBytes = stackalloc byte[4];
        for (int i = range.DisplayStart; i < range.DisplayEnd; i++)
        {
            WorkbenchWorldPin pin = visiblePins[i];
            ui.PushId((int)pin.PinId);
            ui.TableNextRow();
            if (pin.ThreatScore >= 75f)
            {
                ui.TableSetBgColor(OverlayTableBgTarget.RowBg0, OverlayColors.Rgba(70, 24, 24, 90));
            }

            ui.TableNextColumn();
            OverlaySelectableResult rowRes = ui.SelectableEx(
                $"{pin.PinId}",
                selected: pin.PinId == _selectedPinId,
                flags: OverlaySelectableFlags.SpanAllColumns | OverlaySelectableFlags.AllowDoubleClick);
            if (rowRes.Clicked)
            {
                _selectedPinId = pin.PinId;
            }

            if (rowRes.DoubleClicked)
            {
                _selectedPinId = pin.PinId;
                _lastContextAction = $"Focused #{pin.PinId} ({pin.Label})";
            }

            // Drag-and-drop pin reordering (deferred until after iteration so visiblePins/_pins stay intact)
            ui.BeginDragDropSource();
            BinaryPrimitives.WriteUInt32LittleEndian(dndBytes, pin.PinId);
            ui.SetDragDropPayload("WB_PIN", dndBytes);
            ui.Text($"Move {pin.Label}");
            ui.EndDragDropSource();

            ui.BeginDragDropTarget();
            if (ui.AcceptDragDropPayload("WB_PIN", out byte[]? dropped) && dropped is { Length: >= 4 })
            {
                uint srcId = BinaryPrimitives.ReadUInt32LittleEndian(dropped);
                pendingReorder = (srcId, pin.PinId);
            }

            ui.EndDragDropTarget();

            // Right-click row context menu (deferred removal until after clipped loop)
            ui.BeginPopupContextItem("pin_ctx");
            if (ui.MenuItem($"Select {pin.Label}"))
            {
                _selectedPinId = pin.PinId;
                _lastContextAction = $"Selected {pin.Label}";
            }

            if (ui.MenuItem("Remove Pin"))
            {
                pendingRemovePinId = pin.PinId;
                pendingRemoveLabel = pin.Label;
            }

            ui.EndPopup();

            ui.TableNextColumn();
            ui.Text(pin.Label);
            ui.TableNextColumn();
            ui.TextDisabled($"({pin.WorldX:F0}, {pin.WorldY:F0})");
            ui.TableNextColumn();
            ui.TextColored(pin.ThreatScore >= 75f ? OverlayColors.Bad : OverlayColors.Ok, $"{pin.ThreatScore:F0}");
            ui.PopId();
        }

        ui.EndListClipper();
        ui.EndTable();

        if (pendingReorder.HasValue)
        {
            ReorderPinBefore(pendingReorder.Value.SrcId, pendingReorder.Value.DstId);
        }

        if (pendingRemovePinId.HasValue)
        {
            _pins.RemoveAll(p => p.PinId == pendingRemovePinId.Value);
            _lastContextAction = $"Removed {pendingRemoveLabel}";
        }

        // Window-level context menu
        ui.BeginPopupContextWindow("wb_win_ctx");
        if (ui.MenuItem("Toggle World Markers"))
        {
            _showWorldMarkers = !_showWorldMarkers;
        }

        ui.EndPopup();

        ui.EndChild();
    }

    private void ApplySort()
    {
        bool desc = _activeSortDir == OverlaySortDirection.Descending;
        _pins.Sort((a, b) =>
        {
            int cmp = _activeSortColumn switch
            {
                0 => a.PinId.CompareTo(b.PinId),
                1 => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase),
                2 => a.WorldX.CompareTo(b.WorldX),
                _ => a.ThreatScore.CompareTo(b.ThreatScore),
            };
            return desc ? -cmp : cmp;
        });
    }

    private void ReorderPinBefore(uint sourcePinId, uint targetPinId)
    {
        if (sourcePinId == targetPinId)
        {
            return;
        }

        int srcIdx = _pins.FindIndex(p => p.PinId == sourcePinId);
        int dstIdx = _pins.FindIndex(p => p.PinId == targetPinId);
        if (srcIdx < 0 || dstIdx < 0)
        {
            return;
        }

        WorkbenchWorldPin moving = _pins[srcIdx];
        _pins.RemoveAt(srcIdx);
        if (srcIdx < dstIdx)
        {
            dstIdx--;
        }

        _pins.Insert(dstIdx, moving);
        _lastContextAction = $"Reordered #{sourcePinId} before #{targetPinId}";
    }

    private string HandleStatusControlAction(string? requestJson)
    {
        if (!string.IsNullOrWhiteSpace(requestJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(requestJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("showWorldMarkers", out JsonElement sw) &&
                    (sw.ValueKind == JsonValueKind.True || sw.ValueKind == JsonValueKind.False))
                {
                    _showWorldMarkers = sw.GetBoolean();
                }
            }
            catch (JsonException)
            {
            }
        }

        using var ms = new MemoryStream(256);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("modId", WorkbenchProtocol.ModId);
            w.WriteBoolean("showWorldMarkers", _showWorldMarkers);
            w.WriteBoolean("showMiniHud", _showMiniHud);
            w.WriteNumber("pinCount", _pins.Count);
            w.WriteNumber("sampleCount", _sampleCount);
            w.WriteNumber("iconWidth", _iconWidth);
            w.WriteNumber("iconHeight", _iconHeight);
            w.WriteBoolean("iconFromGameArchive", _iconLoadedFromGameArchive);
            w.WriteNumber("lastFrameMs", _lastFrameMs);
            w.WriteNumber("lastDps", _lastDps);
            w.WriteString("lastAction", _lastContextAction);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private void PushPairedSample(float frameMs, float dps)
    {
        if (_sampleCount < TelemetryCapacity)
        {
            _frameMsRing[_sampleCount] = frameMs;
            _dpsRing[_sampleCount] = dps;
            _sampleCount++;
        }
        else
        {
            Array.Copy(_frameMsRing, 1, _frameMsRing, 0, TelemetryCapacity - 1);
            Array.Copy(_dpsRing, 1, _dpsRing, 0, TelemetryCapacity - 1);
            _frameMsRing[^1] = frameMs;
            _dpsRing[^1] = dps;
        }
    }

    private static uint PackColor(float r, float g, float b, float a) =>
        OverlayColors.Rgba(
            (byte)Math.Clamp((int)MathF.Round(r * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(g * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(b * 255f), 0, 255),
            (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255));

    private static byte[] BuildProceduralIconDds(uint width, uint height)
    {
        byte[] dds = new byte[148 + width * height * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), 0x20534444u); // "DDS "
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x00001007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(28, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x4u);       // DDPF_FOURCC
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(84, 4), 0x30315844u); // "DX10"
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(108, 4), 0x1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(128, 4), 28u);      // DXGI_FORMAT_R8G8B8A8_UNORM
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(132, 4), 3u);       // TEXTURE2D
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(140, 4), 1u);

        float cx = (width - 1) * 0.5f;
        float cy = (height - 1) * 0.5f;
        for (uint y = 0; y < height; y++)
        {
            for (uint x = 0; x < width; x++)
            {
                float d = MathF.Abs(x - cx) + MathF.Abs(y - cy);
                int o = 148 + (int)((y * width + x) * 4);
                if (d <= cx * 0.9f)
                {
                    dds[o] = 232;
                    dds[o + 1] = 188;
                    dds[o + 2] = 96;
                    dds[o + 3] = 255;
                }
                else
                {
                    dds[o] = 24;
                    dds[o + 1] = 28;
                    dds[o + 2] = 36;
                    dds[o + 3] = 200;
                }
            }
        }

        return dds;
    }
}
