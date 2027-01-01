using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class Overlay160Tests
{
    private static byte[] MakeEvt(byte kind, byte flags, uint widgetId, ReadOnlySpan<byte> payload)
    {
        byte[] buf = new byte[8 + payload.Length];
        buf[0] = kind;
        buf[1] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), (ushort)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), widgetId);
        payload.CopyTo(buf.AsSpan(8));
        return buf;
    }

    private static uint HashChain(params string[] parts)
    {
        uint h = 2166136261u;
        foreach (string part in parts)
        {
            int triple = part.LastIndexOf("###", StringComparison.Ordinal);
            ReadOnlySpan<char> slice = triple >= 0 ? part.AsSpan(triple) : part.AsSpan();
            byte[] utf8 = Encoding.UTF8.GetBytes(slice.ToArray());
            foreach (byte b in utf8)
            {
                h ^= b;
                h *= 16777619u;
            }

            if (h == 0) h = 1u;
        }

        return h;
    }

    private static uint HashMix(uint seed, uint a, uint b = 0u)
    {
        uint h = seed ^ a;
        h *= 16777619u;
        h ^= b;
        h *= 16777619u;
        return h == 0 ? 1u : h;
    }

    private static byte[] BuildDdsHeader(
        uint width,
        uint height,
        uint pfFlags,
        uint fourCc,
        uint rgbBits = 0,
        uint rMask = 0,
        uint gMask = 0,
        uint bMask = 0,
        uint aMask = 0,
        uint? dxgiFormat = null)
    {
        byte[] hdr = new byte[dxgiFormat.HasValue ? 148 : 128];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), 0x20534444u); // "DDS "
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), 0x00001007u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(28, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(80, 4), pfFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(84, 4), fourCc);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(88, 4), rgbBits);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(92, 4), rMask);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(96, 4), gMask);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(100, 4), bMask);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(104, 4), aMask);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(108, 4), 0x1000u);
        if (dxgiFormat.HasValue)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(128, 4), dxgiFormat.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(132, 4), 3u); // TEXTURE2D
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(140, 4), 1u);
        }

        return hdr;
    }

    [Fact]
    public void ScreenDrawListAndPrimitivesEncodeAndRollBackUnbalancedScopes()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        runtime.Overlay.IsVisible = false;

        OverlayTextureHandle icon = runtime.Overlay.CreateOrUpdateTexture(1, 1, [255, 200, 100, 255]);
        Assert.True(icon.IsValid);

        using IDisposable good = runtime.Overlay.RegisterRenderer("hud-world", ui =>
        {
            ui.BeginScreenDraw(OverlayDrawLayer.Background);
            ui.DrawLine(10f, 20f, 100f, 120f, OverlayColors.Ok, 2f);
            ui.DrawRect(5f, 5f, 80f, 40f, OverlayColors.Accent, filled: true, thickness: 1f, rounding: 6f);
            ui.DrawCircle(40f, 40f, 12f, OverlayColors.Gold, filled: false, thickness: 1.5f, segments: 24);
            ui.DrawTriangle(0f, 0f, 10f, 0f, 5f, 10f, OverlayColors.Warn, filled: false, thickness: 2f);
            ui.DrawPolyline([0f, 10f, 20f], [0f, 5f, 0f], OverlayColors.Ok, thickness: 1.5f, closed: true);
            ui.DrawConvexPolyFilled([0f, 10f, 10f, 0f], [0f, 0f, 10f, 10f], OverlayColors.ChipBg);
            ui.DrawBezierCubic(0f, 0f, 10f, 20f, 30f, 20f, 40f, 0f, OverlayColors.Accent, 2f, 16);
            ui.DrawText(12f, 14f, OverlayColors.Text, "Boss Marker", fontScale: 1.25f);
            ui.DrawImage(icon, 20f, 20f, 52f, 52f, tintAbgr: OverlayColors.Gold);
            ui.EndScreenDraw();
        }, priority: 1, drawWhenHidden: true);

        using IDisposable bad = runtime.Overlay.RegisterRenderer("hud-broken", ui =>
        {
            ui.BeginScreenDraw(OverlayDrawLayer.Foreground);
            ui.DrawLine(0f, 0f, 1f, 1f, OverlayColors.Bad);
            // Missing EndScreenDraw -> must roll back!
        }, priority: 2, drawWhenHidden: true);

        runtime.TickFrame();

        byte[] frame = bridge.LastSubmittedOverlayFrame;
        Assert.Equal(OverlayService.CmdMagic, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4)));
        // PushId + BeginScreenDraw + 9 draw primitives + EndScreenDraw + PopId = 13 commands (bad rolled back)
        Assert.Equal(13u, BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(4, 4)));
        // After 8-byte header + 8-byte PushId, BeginScreenDraw opcode is 0x69
        Assert.Equal(0x69, frame[16]);
        Assert.Equal(0, frame[24]); // OverlayDrawLayer.Background
    }

    [Fact]
    public void PassthroughHotkeysAggregatePerRendererAndDiscardFaultedRenderers()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        runtime.Overlay.IsVisible = true;

        bool includeB = true;
        using IDisposable rA = runtime.Overlay.RegisterRenderer("modA", ui =>
        {
            ui.SetPassthroughHotkeys([0x75, 0x76]);
            ui.BeginWindow("A");
            ui.Text("a");
            ui.EndWindow();
        }, priority: 1);

        using IDisposable rB = runtime.Overlay.RegisterRenderer("modB", ui =>
        {
            if (includeB)
            {
                ui.SetPassthroughHotkeys([0x76, 0x77]); // overlaps 0x76
            }
        }, priority: 2);

        using IDisposable rBad = runtime.Overlay.RegisterRenderer("modBad", ui =>
        {
            ui.SetPassthroughHotkeys([0x78]);
            throw new InvalidOperationException("fault after registering hotkey");
        }, priority: 3);

        runtime.TickFrame();
        byte[] frame1 = bridge.LastSubmittedOverlayFrame;
        // Last command in frame1 is consolidated SetPassthroughHotkeys: [0x01,0,0,0, count=3, 0x75, 0x76, 0x77]
        int ptLen = 4 + 1 + 3 * 2;
        ReadOnlySpan<byte> tail1 = frame1.AsSpan(frame1.Length - ptLen, ptLen);
        Assert.Equal(0x01, tail1[0]);
        Assert.Equal(3, tail1[4]);
        Assert.Equal((ushort)0x75, BinaryPrimitives.ReadUInt16LittleEndian(tail1.Slice(5, 2)));
        Assert.Equal((ushort)0x76, BinaryPrimitives.ReadUInt16LittleEndian(tail1.Slice(7, 2)));
        Assert.Equal((ushort)0x77, BinaryPrimitives.ReadUInt16LittleEndian(tail1.Slice(9, 2)));

        // Dispose A & stop B from setting hotkeys -> emits one clearing SetPassthroughHotkeys(count=0)
        rA.Dispose();
        includeB = false;
        runtime.TickFrame();
        byte[] frame2 = bridge.LastSubmittedOverlayFrame;
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(frame2.AsSpan(4, 4)));
        Assert.Equal(0x01, frame2[8]);
        Assert.Equal(0, frame2[12]);

        // Next frame has no renderers drawing and no hotkeys -> submits empty clear frame
        runtime.TickFrame();
        Assert.Empty(bridge.LastSubmittedOverlayFrame);
    }

    [Fact]
    public void FontsUploadInBudgetedChunksLoadFromFileAndGuardPushPopScope()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        // Invalid magic / too short rejected
        Assert.False(runtime.Overlay.LoadFontFromBytes([1, 2, 3, 4]).IsValid);
        Assert.False(runtime.Overlay.LoadFontFromBytes(new byte[512]).IsValid);

        // Multi-chunk 2.5 MiB fake TTF streams cleanly across 2 frames without blowing 4 MiB frame cap
        byte[] bigTtf = new byte[2_500_000];
        bigTtf[0] = 0x00; bigTtf[1] = 0x01; bigTtf[2] = 0x00; bigTtf[3] = 0x00;
        OverlayFontHandle bigFont = runtime.Overlay.LoadFontFromBytes(
            bigTtf,
            sizePixels: 18f,
            glyphRange: OverlayFontGlyphRange.Japanese,
            mergeIntoPrevious: false);
        Assert.True(bigFont.IsValid);

        runtime.TickFrame();
        byte[] f1 = bridge.LastSubmittedOverlayFrame;
        Assert.True(f1.Length > 1_000_000 && f1.Length < OverlayService.MaxFrameBytes);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(f1.AsSpan(4, 4))); // chunk 0 (1 MiB)
        Assert.Equal(0x80, f1[8]); // RegisterFontChunk

        runtime.TickFrame();
        byte[] f2 = bridge.LastSubmittedOverlayFrame;
        Assert.True(f2.Length > 1_400_000 && f2.Length < OverlayService.MaxFrameBytes);
        // Chunk 1 (1 MiB) + Chunk 2 (~393 KiB) + CommitFont (0x81) = 3 commands
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(f2.AsSpan(4, 4)));
        Assert.Equal(0x81, f2[f2.Length - (4 + 4 + 4 + 1 + 1 + 4 + 4)]); // CommitFont opcode at tail

        // Disk file load emits RegisterFontFile (0x82)
        string tmpFont = Path.Combine(Path.GetTempPath(), "lece-font-test-" + Guid.NewGuid().ToString("N") + ".otf");
        try
        {
            byte[] otf = new byte[256];
            otf[0] = (byte)'O'; otf[1] = (byte)'T'; otf[2] = (byte)'T'; otf[3] = (byte)'O';
            File.WriteAllBytes(tmpFont, otf);

            OverlayFontHandle fileFont = runtime.Overlay.LoadFontFromFile(tmpFont, 15f, OverlayFontGlyphRange.Cyrillic);
            Assert.True(fileFont.IsValid);
            runtime.TickFrame();
            byte[] f3 = bridge.LastSubmittedOverlayFrame;
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(f3.AsSpan(4, 4)));
            Assert.Equal(0x82, f3[8]); // RegisterFontFile

            // Unbalanced PushFont rolls back while healthy PushFont/PopFont + SetWindowFontScale succeeds
            runtime.Overlay.IsVisible = true;
            using IDisposable good = runtime.Overlay.RegisterRenderer("font-good", ui =>
            {
                ui.BeginWindow("FontWin");
                ui.PushFont(fileFont, 18f);
                ui.SetWindowFontScale(1.2f);
                ui.Text("Привет 日本語");
                ui.PopFont();
                ui.EndWindow();
            }, priority: 1);
            using IDisposable bad = runtime.Overlay.RegisterRenderer("font-bad", ui =>
            {
                ui.BeginWindow("BadFontWin");
                ui.PushFont(fileFont);
                ui.Text("leak");
                ui.EndWindow(); // Missing PopFont!
            }, priority: 2);

            runtime.TickFrame();
            byte[] f4 = bridge.LastSubmittedOverlayFrame;
            // PushId + BeginWindow + PushFont + SetWindowFontScale + Text + PopFont + EndWindow + PopId = 8
            Assert.Equal(8u, BinaryPrimitives.ReadUInt32LittleEndian(f4.AsSpan(4, 4)));

            runtime.Overlay.DestroyFont(fileFont);
            good.Dispose();
            bad.Dispose();
            runtime.TickFrame();
            byte[] f5 = bridge.LastSubmittedOverlayFrame;
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(f5.AsSpan(4, 4)));
            Assert.Equal(0x83, f5[8]); // DestroyFont
        }
        finally
        {
            if (File.Exists(tmpFont)) File.Delete(tmpFont);
        }
    }

    [Fact]
    public void DefaultIniPathPersistsAcrossNullConfigsAndAllowsExplicitDisable()
    {
        var bridge = new SimulatedNativeBridge();
        string defaultIni = "/tmp/lece-mods/overlay.ini";
        using var svc = new OverlayService(bridge, (_, _, _) => { }, static () => [], defaultIniPath: defaultIni);

        Assert.Equal(defaultIni, svc.Config.IniPath);
        Assert.Equal(defaultIni, bridge.SimulatedOverlayConfig.IniPath);

        // Passing IniPath == null preserves default overlay.ini
        svc.SetConfig(new OverlayConfig(ScaleOverride: 1.5f, IniPath: null));
        Assert.Equal(defaultIni, svc.Config.IniPath);
        Assert.Equal(defaultIni, bridge.SimulatedOverlayConfig.IniPath);

        // Passing explicit empty string disables .ini persistence
        svc.SetConfig(new OverlayConfig(IniPath: ""));
        Assert.Equal("", svc.Config.IniPath);
        Assert.Equal("", bridge.SimulatedOverlayConfig.IniPath);

        // Passing explicit custom path overrides default
        svc.SetConfig(new OverlayConfig(IniPath: "/tmp/custom.ini"));
        Assert.Equal("/tmp/custom.ini", svc.Config.IniPath);
    }

    [Fact]
    public void WidgetsMenusTreesClipperSortSpecsDragDropQueriesAndPlotsRoundTripEvents()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        runtime.Overlay.IsVisible = true;

        OverlaySelectableResult selRes = default;
        bool radioPicked = false;
        int radioVal = 0;
        float inputF = 1.0f;
        double inputD = 2.0;
        string notes = "line1";
        OverlayInputTextResult multiRes = default;
        float dragF = 0f;
        int dragI = 0;
        float dx = 0f, dy = 0f, dz = 0f;
        float sx = 0f, sy = 0f, sz = 0f;
        float r3 = 0f, g3 = 0f, b3 = 0f;
        float r4 = 0f, g4 = 0f, b4 = 0f, a4 = 1f;
        bool menuClicked = false;
        bool colorBtnClicked = false;
        bool imgBtnClicked = false;
        bool arrowClicked = false;
        bool treeOpen = false;
        bool itemHovered = false, itemActive = false, itemEdited = false, itemRightClicked = false;
        OverlayVec2 avail = default, winPos = default, winSize = default, textSz = default;
        OverlayTableSortSpecs sortSpecs = OverlayTableSortSpecs.Empty;
        OverlayListClipperRange clipRange = default;
        byte[]? dndPayload = null;
        bool dndAccepted = false;
        OverlayCanvasInput canvasIn = default;
        bool plotHovered = false;
        OverlayPlotPoint plotPos = default;
        int clippedRowsEmitted = 0;

        OverlayTextureHandle tex = runtime.Overlay.CreateOrUpdateTexture(2, 2, new byte[16]);

        // Precompute exact IDs matching OverlayDrawWriter's FNV-1a chain!
        uint idWin = HashChain("w160", "W160");
        uint idMenu = HashChain("w160", "W160", "File");
        uint idMenuItem = HashChain("w160", "W160", "File", "Save");
        uint idSel = HashChain("w160", "W160", "Row 1");
        uint idRadio = HashChain("w160", "W160", "Opt B");
        uint idInF = HashChain("w160", "W160", "InF");
        uint idInD = HashChain("w160", "W160", "InD");
        uint idMulti = HashChain("w160", "W160", "Notes");
        uint idDragF = HashChain("w160", "W160", "DragF");
        uint idDragI = HashChain("w160", "W160", "DragI");
        uint idDrag2 = HashChain("w160", "W160", "Drag2");
        uint idDrag3 = HashChain("w160", "W160", "Drag3");
        uint idSlider2 = HashChain("w160", "W160", "Slider2");
        uint idSlider3 = HashChain("w160", "W160", "Slider3");
        uint idCol3 = HashChain("w160", "W160", "Col3");
        uint idCol4 = HashChain("w160", "W160", "Col4");
        uint idColBtn = HashChain("w160", "W160", "Swatch");
        uint idImgBtn = HashChain("w160", "W160", "IconBtn");
        uint idArrow = HashChain("w160", "W160", "ArrowR");
        uint idTree = HashChain("w160", "W160", "TreeRoot");
        uint idTable = HashChain("w160", "W160", "SortTbl");
        uint idClipper = HashChain("w160", "W160", "SortTbl", "BigClip");
        uint idDnd = HashChain("w160", "W160", "##dnd:ITEM_ID");
        uint idCanvas = HashChain("w160", "W160", "Cv160");
        uint idPlot = HashChain("w160", "W160", "Plot160");
        uint idProbe = HashMix(idWin, idArrow, (uint)OverlayHoveredFlags.None ^ 0x50524F42u);
        uint idAvail = HashMix(idWin, 0x4C415954u, 0u);
        uint idWPos = HashMix(idWin, 0x4C415954u, 1u);
        uint idWSz = HashMix(idWin, 0x4C415954u, 2u);
        uint idCalcText = HashMix(HashChain("w160", "W160", "Hello"), 0x54585453u, 0u);
        uint idPlotQ = HashMix(idPlot, 0x504C4F54u, ((uint)OverlayPlotAxis.X1 << 8) | (uint)OverlayPlotAxis.Y1);
        uint idPlotQ2 = HashMix(idPlot, 0x504C4F54u, ((uint)OverlayPlotAxis.X1 << 8) | (uint)OverlayPlotAxis.Y2);
        _ = idMenu;

        using IDisposable reg = runtime.Overlay.RegisterRenderer("w160", ui =>
        {
            ui.BeginWindow("W160", OverlayWindowFlags.MenuBar);
            ui.PushStyleColor(OverlayStyleColor.Header, OverlayColors.Accent);
            ui.PushStyleVar(OverlayStyleVar.FrameRounding, 4f);
            ui.PushStyleVar(OverlayStyleVar.CellPadding, 6f, 3f);

            ui.BeginMenuBar();
            ui.BeginMenu("File");
            menuClicked = ui.MenuItem("Save", "Ctrl+S");
            ui.EndMenu();
            ui.EndMenuBar();

            selRes = ui.SelectableEx("Row 1", selected: true, OverlaySelectableFlags.AllowDoubleClick);
            ui.BeginPopupContextItem("RowCtx");
            ui.MenuItem("Inspect");
            ui.EndPopup();

            radioPicked = ui.RadioButton("Opt B", ref radioVal, 2);
            ui.InputFloat("InF", ref inputF, 0.1f, 1.0f);
            ui.InputDouble("InD", ref inputD, 0.5, 5.0);
            multiRes = ui.InputTextMultiline("Notes", ref notes, 300f, 80f);
            ui.DragFloat("DragF", ref dragF, 0.25f, 0f, 100f);
            ui.DragInt("DragI", ref dragI, 1f, 0, 1000);
            ui.DragFloat2("Drag2", ref dx, ref dy, 0.5f);
            ui.DragFloat3("Drag3", ref dx, ref dy, ref dz, 0.5f);
            ui.SliderFloat2("Slider2", ref sx, ref sy, 0f, 10f);
            ui.SliderFloat3("Slider3", ref sx, ref sy, ref sz, 0f, 10f);
            ui.ColorEdit3("Col3", ref r3, ref g3, ref b3);
            ui.ColorEdit4("Col4", ref r4, ref g4, ref b4, ref a4);
            ui.ColorPicker4("Pick4", ref r4, ref g4, ref b4, ref a4);
            colorBtnClicked = ui.ColorButton("Swatch", r4, g4, b4, a4);
            ui.Image(tex, 24f, 24f, OverlayColors.Gold, OverlayColors.CanvasBg);
            imgBtnClicked = ui.ImageButton("IconBtn", tex, 24f, 24f);
            arrowClicked = ui.ArrowButton("ArrowR", OverlayDir.Right);

            itemHovered = ui.IsItemHovered();
            itemActive = ui.IsItemActive();
            itemEdited = ui.IsItemEdited();
            itemRightClicked = ui.IsItemClicked(OverlayMouseButton.Right);

            avail = ui.GetContentRegionAvail();
            winPos = ui.GetWindowPos();
            winSize = ui.GetWindowSize();
            textSz = ui.CalcTextSize("Hello");

            treeOpen = ui.BeginTreeNode("TreeRoot");
            ui.Text("Leaf");
            ui.EndTreeNode();

            ui.BeginDragDropSource();
            ui.SetDragDropPayload("ITEM_ID", [1, 2, 3, 4]);
            ui.Text("Dragging...");
            ui.EndDragDropSource();

            ui.BeginDragDropTarget();
            dndAccepted = ui.AcceptDragDropPayload("ITEM_ID", out dndPayload);
            ui.EndDragDropTarget();

            ui.OpenPopup("MyPop");
            ui.BeginPopup("MyPop");
            ui.Text("Non-modal popup");
            ui.EndPopup();

            ui.BeginTooltip();
            ui.Text("Standalone tooltip");
            ui.EndTooltip();

            ui.BeginTable("SortTbl", 2, OverlayTableFlags.DataTable | OverlayTableFlags.Sortable | OverlayTableFlags.SortMulti | OverlayTableFlags.Hideable);
            ui.TableSetupColumn("Name", OverlayTableColumnFlags.DefaultSort, 0f, userId: 101u);
            ui.TableSetupColumn("Value", OverlayTableColumnFlags.None, 0f, userId: 202u);
            ui.TableHeadersRow();
            sortSpecs = ui.TableGetSortSpecs();

            clippedRowsEmitted = 0;
            clipRange = ui.BeginListClipper("BigClip", 100_000, itemHeight: 20f);
            for (int row = clipRange.DisplayStart; row < clipRange.DisplayEnd; row++)
            {
                clippedRowsEmitted++;
                ui.TableNextRow();
                if (row % 2 == 0) ui.TableSetBgColor(OverlayTableBgTarget.RowBg0, OverlayColors.ChipBg);
                ui.TableNextColumn();
                ui.Text($"Item {row}");
                ui.TableNextColumn();
                ui.Text($"{row * 10}");
            }

            ui.EndListClipper();
            ui.EndTable();

            canvasIn = ui.BeginCanvas("Cv160", 200f, 150f, OverlayColors.CanvasBg);
            ui.DrawRect(2f, 2f, 40f, 30f, OverlayColors.Ok, rounding: 4f);
            ui.EndCanvas();

            ui.BeginPlot(
                "Plot160", -1f, 140f, OverlayPlotFlags.Crosshairs,
                xLabel: "t", yLabel: "ms", autoFit: false,
                xMin: 0, xMax: 100, yMin: 0, yMax: 50,
                xScale: OverlayPlotAxisScale.Time, yScale: OverlayPlotAxisScale.Log10,
                y2Label: "DPS", y2Min: 0, y2Max: 10000);
            ui.PlotSetupAxis(OverlayPlotAxis.Y2, "DPS", OverlayPlotAxisFlags.AuxDefault, OverlayPlotAxisScale.Linear);
            ui.PlotSetupAxisLimits(OverlayPlotAxis.Y2, 0, 10000);
            ui.PlotLine("frame", [8f, 12f, 10f], OverlayColors.Ok, shaded: true, fillAlpha: 0.35f, marker: OverlayPlotMarker.Circle);
            ui.PlotSetAxis(OverlayPlotAxis.Y2);
            ui.PlotBars("dps", [1200f, 3400f, 2800f], OverlayColors.Gold);
            ui.PlotBarsXY("dpsxy", [1f, 2f], [500f, 900f], OverlayColors.Accent);
            ui.PlotScatter("pts", [1f, 2f], [10f, 20f], OverlayColors.Warn, OverlayPlotMarker.Diamond, 5f);
            ui.PlotHistogram("hist", [1f, 2f, 2f, 3f, 5f], OverlayColors.Accent, bins: 4);
            ui.PlotHeatmap("heat", [1f, 2f, 3f, 4f], rows: 2, cols: 2);
            ui.PlotStairs("stairs", [1f, 3f, 2f], OverlayColors.Ok, shaded: true, preStep: true);
            ui.PlotShaded("band", [0f, 1f], [1f, 2f], [3f, 4f], OverlayColors.Accent, 0.2f);
            ui.PlotShaded("refband", [4f, 6f], yRef: 2.0, abgr: OverlayColors.Warn, fillAlpha: 0.25f);
            ui.PlotVerticalLine("spike", 50.0, OverlayColors.Bad);
            ui.PlotText("peak", 50.0, 25.0, abgr: OverlayColors.Warn);
            ui.PlotAnnotation(50.0, 25.0, OverlayColors.Bad, "Lag spike");
            plotHovered = ui.IsPlotHovered();
            plotPos = ui.GetPlotMousePos(OverlayPlotAxis.X1, OverlayPlotAxis.Y2);
            ui.EndPlot();

            ui.PopStyleVar(2);
            ui.PopStyleColor();
            ui.EndWindow();
        });

        // Frame 1: initial render — 100k row clipper bounded to 64 rows; CalcTextSize returns instant fallback > 0!
        runtime.TickFrame();
        Assert.Equal(64, clippedRowsEmitted);
        Assert.True(bridge.LastSubmittedOverlayFrame.Length < 128 * 1024);
        Assert.True(textSz.X > 0f && textSz.Y > 0f);

        // Build synthetic native 1.6.0 events for Frame 2
        using var evBuf = new MemoryStream();
        void Push(byte kind, byte flags, uint id, ReadOnlySpan<byte> payload) => evBuf.Write(MakeEvt(kind, flags, id, payload));

        Push(0x01, 1, idMenuItem, []);
        Push(0x01, 1 | 2 | 4, idSel, []); // Left + Right + Double click!
        Push(0x01, 1, idRadio, []);
        Push(0x01, 1, idColBtn, []);
        Push(0x01, 1, idImgBtn, []);
        Push(0x01, 1, idArrow, []);

        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf8 = stackalloc byte[8];
        Span<byte> buf12 = stackalloc byte[12];
        Span<byte> buf16 = stackalloc byte[16];

        BinaryPrimitives.WriteSingleLittleEndian(buf4, 3.5f); Push(0x04, 0, idInF, buf4);
        BinaryPrimitives.WriteDoubleLittleEndian(buf8, 9.25); Push(0x12, 0, idInD, buf8);
        Push(0x05, 0, idMulti, "line1\nline2"u8);
        BinaryPrimitives.WriteSingleLittleEndian(buf4, 42.5f); Push(0x04, 0, idDragF, buf4);
        BinaryPrimitives.WriteInt32LittleEndian(buf4, 777); Push(0x03, 0, idDragI, buf4);

        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(0, 4), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(4, 4), 2.5f);
        Push(0x13, 0, idDrag2, buf8);
        Push(0x13, 0, idSlider2, buf8);

        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(0, 4), 3.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(4, 4), 4.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(8, 4), 5.5f);
        Push(0x14, 0, idDrag3, buf12);
        Push(0x14, 0, idSlider3, buf12);

        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(0, 4), 0.2f);
        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(4, 4), 0.4f);
        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(8, 4), 0.6f);
        Push(0x14, 0, idCol3, buf12);

        BinaryPrimitives.WriteSingleLittleEndian(buf16.Slice(0, 4), 0.1f);
        BinaryPrimitives.WriteSingleLittleEndian(buf16.Slice(4, 4), 0.3f);
        BinaryPrimitives.WriteSingleLittleEndian(buf16.Slice(8, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf16.Slice(12, 4), 0.8f);
        Push(0x15, 0, idCol4, buf16);

        // ItemState: hovered(0) | active(1) | edited(2) | rightClick(4)
        Push(0x16, 0, idProbe, [0b0001_0111]);
        // LayoutVec2: avail, winPos, winSize, exact CalcTextSize
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(0, 4), 640f);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(4, 4), 480f);
        Push(0x17, 0, idAvail, buf8);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(0, 4), 100f);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(4, 4), 50f);
        Push(0x17, 0, idWPos, buf8);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(0, 4), 800f);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(4, 4), 600f);
        Push(0x17, 0, idWSz, buf8);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(0, 4), 37.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf8.Slice(4, 4), 18.0f);
        Push(0x17, 0, idCalcText, buf8);

        // TreeNode open state
        Push(0x11, 0, idTree, [1]);

        // DragDropPayload delivery
        Push(0x1A, 1, idDnd, [9, 8, 7]);

        // TableSortSpecs: 1 spec (col=1, order=0, dir=Descending(2), userId=202)
        byte[] sortPayload = new byte[1 + 9];
        sortPayload[0] = 1;
        BinaryPrimitives.WriteInt16LittleEndian(sortPayload.AsSpan(1, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(sortPayload.AsSpan(3, 2), 0);
        sortPayload[5] = (byte)OverlaySortDirection.Descending;
        BinaryPrimitives.WriteUInt32LittleEndian(sortPayload.AsSpan(6, 4), 202u);
        Push(0x18, 0, idTable, sortPayload);

        // ListClipperRange: [50000, 50030) height 20
        BinaryPrimitives.WriteInt32LittleEndian(buf12.Slice(0, 4), 50_000);
        BinaryPrimitives.WriteInt32LittleEndian(buf12.Slice(4, 4), 50_030);
        BinaryPrimitives.WriteSingleLittleEndian(buf12.Slice(8, 4), 20f);
        Push(0x19, 0, idClipper, buf12);

        // 53-byte extended CanvasInput
        byte[] cv53 = new byte[53];
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(0, 4), 50f);
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(4, 4), 60f);
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(20, 4), 200f);
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(24, 4), 150f);
        cv53[28] = 1; // hovered
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(32, 4), -4.5f); // rdx
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(36, 4), 2.5f);  // rdy
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(40, 4), 1.0f);  // mdx
        BinaryPrimitives.WriteSingleLittleEndian(cv53.AsSpan(44, 4), -3.0f); // mdy
        cv53[48] = 1; // middleClicked
        cv53[49] = 1; // doubleClicked
        cv53[50] = 1; // isRightDragging
        cv53[51] = 1; // isMiddleDragging
        cv53[52] = (byte)(OverlayKeyModifiers.Ctrl | OverlayKeyModifiers.Shift);
        Push(0x0B, 0, idCanvas, cv53);

        // PlotMouseState
        byte[] pm = new byte[17];
        pm[0] = 1;
        BinaryPrimitives.WriteDoubleLittleEndian(pm.AsSpan(1, 8), 42.5);
        BinaryPrimitives.WriteDoubleLittleEndian(pm.AsSpan(9, 8), 7500.25);
        Push(0x1B, 0, idPlotQ, pm);
        Push(0x1B, 0, idPlotQ2, pm);

        bridge.EnqueueSimulatedOverlayEvents(evBuf.ToArray());
        runtime.TickFrame();

        Assert.True(menuClicked);
        Assert.True(selRes.Clicked);
        Assert.True(selRes.RightClicked);
        Assert.True(selRes.DoubleClicked);
        Assert.True(radioPicked);
        Assert.Equal(2, radioVal);
        Assert.Equal(3.5f, inputF, 3);
        Assert.Equal(9.25, inputD, 6);
        Assert.True(multiRes.Changed);
        Assert.Equal("line1\nline2", notes);
        Assert.Equal(42.5f, dragF, 3);
        Assert.Equal(777, dragI);
        Assert.Equal(3.5f, dx, 3);
        Assert.Equal(4.5f, dy, 3);
        Assert.Equal(5.5f, dz, 3);
        Assert.Equal(3.5f, sx, 3);
        Assert.Equal(4.5f, sy, 3);
        Assert.Equal(5.5f, sz, 3);
        Assert.Equal(0.2f, r3, 3);
        Assert.Equal(0.8f, a4, 3);
        Assert.True(colorBtnClicked);
        Assert.True(imgBtnClicked);
        Assert.True(arrowClicked);
        Assert.True(itemHovered);
        Assert.True(itemActive);
        Assert.True(itemEdited);
        Assert.True(itemRightClicked);
        Assert.Equal(new OverlayVec2(640f, 480f), avail);
        Assert.Equal(new OverlayVec2(100f, 50f), winPos);
        Assert.Equal(new OverlayVec2(800f, 600f), winSize);
        Assert.Equal(new OverlayVec2(37.5f, 18.0f), textSz);
        Assert.True(treeOpen);
        Assert.True(dndAccepted);
        Assert.Equal([9, 8, 7], dndPayload);

        Assert.True(sortSpecs.IsDirty);
        Assert.Single(sortSpecs.Specs);
        Assert.Equal(1, sortSpecs.Specs[0].ColumnIndex);
        Assert.Equal(202u, sortSpecs.Specs[0].ColumnUserId);
        Assert.Equal(OverlaySortDirection.Descending, sortSpecs.Specs[0].Direction);

        Assert.Equal(50_000, clipRange.DisplayStart);
        Assert.Equal(50_030, clipRange.DisplayEnd);
        Assert.Equal(30, clippedRowsEmitted);

        Assert.True(canvasIn.MiddleClicked);
        Assert.True(canvasIn.DoubleClicked);
        Assert.True(canvasIn.IsRightDragging);
        Assert.True(canvasIn.IsMiddleDragging);
        Assert.Equal(-4.5f, canvasIn.RightDragDeltaX, 3);
        Assert.Equal(2.5f, canvasIn.RightDragDeltaY, 3);
        Assert.Equal(1.0f, canvasIn.MiddleDragDeltaX, 3);
        Assert.Equal(-3.0f, canvasIn.MiddleDragDeltaY, 3);
        Assert.Equal(OverlayKeyModifiers.Ctrl | OverlayKeyModifiers.Shift, canvasIn.KeyModifiers);

        Assert.True(plotHovered);
        Assert.Equal(42.5, plotPos.X, 4);
        Assert.Equal(7500.25, plotPos.Y, 4);

        // Frame 3 (no new events): persistent layout, tree state, clipper range stay cached, while sortSpecs.IsDirty clears!
        runtime.TickFrame();
        Assert.False(sortSpecs.IsDirty);
        Assert.Single(sortSpecs.Specs);
        Assert.Equal(new OverlayVec2(640f, 480f), avail);
        Assert.True(treeOpen);
        Assert.Equal(30, clippedRowsEmitted);
    }

    [Fact]
    public void PngDecoderRoundTripsRgbaAndHandlesAllFiltersPaletteAndInterlace()
    {
        // 1. Round-trip with OverlayService.EncodePngRgba32
        byte[] src =
        [
            255, 0, 0, 255,     0, 255, 0, 128,     0, 0, 255, 64,
            10, 20, 30, 255,    200, 150, 100, 255, 1, 2, 3, 0,
        ];
        byte[] png = OverlayService.EncodePngRgba32(3, 2, src);
        Assert.True(OverlayService.TryDecodePngRgba32(png, out uint w, out uint h, out byte[]? decoded));
        Assert.Equal(3u, w);
        Assert.Equal(2u, h);
        Assert.Equal(src, decoded);

        // 2. Test all 5 scanline filters (None, Sub, Up, Average, Paeth) on a 4x5 RGBA PNG
        static byte[] BuildCustomPng(int width, int height, byte bitDepth, byte colorType, byte interlace, byte[] rawScanlines, byte[]? plte = null, byte[]? trns = null)
        {
            static void WriteChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
            {
                Span<byte> len = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
                s.Write(len);
                s.Write(type);
                s.Write(data);
                s.Write([0, 0, 0, 0]); // CRC ignored by decoder
            }

            using var idat = new MemoryStream();
            using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawScanlines);
            }

            using var ms = new MemoryStream();
            ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(0, 4), (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
            ihdr[8] = bitDepth;
            ihdr[9] = colorType;
            ihdr[12] = interlace;
            WriteChunk(ms, "IHDR"u8, ihdr);
            if (plte is not null) WriteChunk(ms, "PLTE"u8, plte);
            if (trns is not null) WriteChunk(ms, "tRNS"u8, trns);
            byte[] idatBytes = idat.ToArray();
            // Split into 2 IDAT chunks to verify multi-IDAT concatenation
            int mid = idatBytes.Length / 2;
            WriteChunk(ms, "IDAT"u8, idatBytes.AsSpan(0, mid));
            WriteChunk(ms, "IDAT"u8, idatBytes.AsSpan(mid));
            WriteChunk(ms, "IEND"u8, []);
            return ms.ToArray();
        }

        // Build 4x5 RGBA image and encode each row with filter 0, 1, 2, 3, 4 respectively
        const int fw = 4, fh = 5;
        byte[] expected = new byte[fw * fh * 4];
        for (int i = 0; i < expected.Length; i++) expected[i] = (byte)((i * 37 + 13) & 0xFF);
        int stride = fw * 4;
        byte[] rawFiltered = new byte[fh * (stride + 1)];
        for (int y = 0; y < fh; y++)
        {
            byte ft = (byte)y;
            int outOff = y * (stride + 1);
            rawFiltered[outOff] = ft;
            for (int x = 0; x < stride; x++)
            {
                byte cur = expected[y * stride + x];
                byte a = x >= 4 ? expected[y * stride + x - 4] : (byte)0;
                byte b = y > 0 ? expected[(y - 1) * stride + x] : (byte)0;
                byte c = (x >= 4 && y > 0) ? expected[(y - 1) * stride + x - 4] : (byte)0;
                int pred = ft switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    _ => Paeth(a, b, c),
                };
                rawFiltered[outOff + 1 + x] = unchecked((byte)(cur - pred));
            }
        }

        static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
        }

        byte[] filteredPng = BuildCustomPng(fw, fh, 8, 6, 0, rawFiltered);
        Assert.True(OverlayService.TryDecodePngRgba32(filteredPng, out uint dw, out uint dh, out byte[]? decFiltered));
        Assert.Equal((uint)fw, dw);
        Assert.Equal((uint)fh, dh);
        Assert.Equal(expected, decFiltered);

        // 3. Indexed palette (PLTE + tRNS) 2x1
        byte[] pal = [255, 0, 0, 0, 255, 0];
        byte[] trns = [255, 80];
        byte[] palPng = BuildCustomPng(2, 1, 8, 3, 0, [0, 0, 1], plte: pal, trns: trns);
        Assert.True(OverlayService.TryDecodePngRgba32(palPng, out uint pw, out uint ph, out byte[]? decPal));
        Assert.Equal((2u, 1u), (pw, ph));
        Assert.Equal([255, 0, 0, 255, 0, 255, 0, 80], decPal);

        // 4. Malformed inputs rejected cleanly
        Assert.False(OverlayService.TryDecodePngRgba32([1, 2, 3], out _, out _, out _));
        Assert.False(OverlayService.TryDecodePngRgba32(png.AsSpan(0, 20), out _, out _, out _));
    }

    [Fact]
    public void DdsDecoderSupportsRgbaBgraBc1Bc2Bc3Bc4Bc5AndBitExactBc7Modes0To7()
    {
        // 1. Uncompressed BGRA8 DX10 (DXGI 87)
        byte[] bgraHdr = BuildDdsHeader(2, 1, 0x4u, 0x30315844u, dxgiFormat: 87u);
        byte[] bgraDds = [.. bgraHdr, 10, 20, 30, 255, 40, 50, 60, 128];
        Assert.True(OverlayService.TryDecodeDdsRgba32(bgraDds, out uint w1, out uint h1, out byte[]? r1));
        Assert.Equal((2u, 1u), (w1, h1));
        Assert.Equal([30, 20, 10, 255, 60, 50, 40, 128], r1);

        // 2. BC1 (DXT1) opaque + punchthrough alpha + non-multiple-of-4 size (5x3 -> 2x1 blocks)
        byte[] bc1Hdr = BuildDdsHeader(5, 3, 0x4u, 0x31545844u); // DXT1
        // Block 0: c0=0xF800 (red, 63488) > c1=0x001F (blue, 31), indices all 0 -> solid red
        // Block 1: c0=0x0000 <= c1=0xFFFF (punchthrough mode), indices all 3 -> transparent black (0,0,0,0)
        byte[] bc1Data =
        [
            0x00, 0xF8, 0x1F, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
        ];
        Assert.True(OverlayService.TryDecodeDdsRgba32([.. bc1Hdr, .. bc1Data], out uint w2, out uint h2, out byte[]? r2));
        Assert.Equal((5u, 3u), (w2, h2));
        Assert.Equal(5 * 3 * 4, r2!.Length);
        // Pixel (0,0) red opaque
        Assert.Equal([255, 0, 0, 255], r2[0..4]);
        // Pixel (4,0) from block 1 -> transparent black
        Assert.Equal([0, 0, 0, 0], r2[(4 * 4)..(5 * 4)]);

        // 3. BC2 (DXT3) 4x4 with explicit 4-bit alpha = 0x8 (136) and solid green color
        byte[] bc2Hdr = BuildDdsHeader(4, 4, 0x4u, 0x33545844u);
        byte[] bc2Blk =
        [
            0x88, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88, 0x88, // 16x 4-bit alpha 8 -> 8*17 = 136
            0xE0, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // c0=green, all idx=0
        ];
        Assert.True(OverlayService.TryDecodeDdsRgba32([.. bc2Hdr, .. bc2Blk], out _, out _, out byte[]? rBc2));
        Assert.Equal([0, 255, 0, 136], rBc2![0..4]);

        // 4. BC3 (DXT5) 4x4 with alpha endpoints (200, 100), all idx=0 -> alpha 200
        byte[] bc3Hdr = BuildDdsHeader(4, 4, 0x4u, 0x35545844u);
        byte[] bc3Blk =
        [
            200, 100, 0, 0, 0, 0, 0, 0,
            0x1F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // c0=blue
        ];
        Assert.True(OverlayService.TryDecodeDdsRgba32([.. bc3Hdr, .. bc3Blk], out _, out _, out byte[]? rBc3));
        Assert.Equal([0, 0, 255, 200], rBc3![0..4]);

        // 5. BC4 (ATI1) & BC5 (ATI2) 4x4
        byte[] bc4Hdr = BuildDdsHeader(4, 4, 0x4u, 0x31495441u);
        byte[] bc4Blk = [180, 20, 0, 0, 0, 0, 0, 0];
        Assert.True(OverlayService.TryDecodeDdsRgba32([.. bc4Hdr, .. bc4Blk], out _, out _, out byte[]? rBc4));
        Assert.Equal([180, 180, 180, 255], rBc4![0..4]);

        byte[] bc5Hdr = BuildDdsHeader(4, 4, 0x4u, 0x32495441u);
        byte[] bc5Blk = [180, 20, 0, 0, 0, 0, 0, 0, 90, 10, 0, 0, 0, 0, 0, 0];
        Assert.True(OverlayService.TryDecodeDdsRgba32([.. bc5Hdr, .. bc5Blk], out _, out _, out byte[]? rBc5));
        Assert.Equal([180, 90, 0, 255], rBc5![0..4]);

        // 6. BC7 (DXGI 98): 10 blocks covering ALL modes 0..7 + Mode4(isb=1,rot=2) + Mode5(rot=3), 40x4
        //    Verified pixel-for-pixel against Pillow 13's independent reference BPTC/BC7 decoder via SHA-256!
        byte[] bc7Blocks =
        [
            0xDB, 0x8C, 0x8A, 0x29, 0xEC, 0x33, 0x89, 0x9D, 0x85, 0x7F, 0xC3, 0x7F, 0x4F, 0x5B, 0x1F, 0x77, // mode 0
            0x02, 0x5C, 0x91, 0xF3, 0x51, 0x52, 0x27, 0x35, 0xAF, 0x68, 0x71, 0xFE, 0x48, 0x97, 0x95, 0xFC, // mode 1
            0x9C, 0x01, 0x8A, 0x31, 0x54, 0xA4, 0x9E, 0x87, 0x27, 0x6A, 0x3D, 0x12, 0x48, 0x3B, 0x69, 0xEA, // mode 2
            0xF8, 0x61, 0x18, 0x56, 0x95, 0x3C, 0xEE, 0x47, 0x55, 0x55, 0xBD, 0x09, 0x86, 0xAD, 0xA0, 0x32, // mode 3
            0x30, 0x6F, 0x02, 0x6F, 0x94, 0xB9, 0x0E, 0x4D, 0xB9, 0x99, 0xF3, 0xA6, 0xDD, 0x84, 0x7D, 0x99, // mode 4
            0xA0, 0x4F, 0xFF, 0x36, 0x82, 0x1B, 0x36, 0xF7, 0xEA, 0x30, 0x72, 0xC8, 0x4B, 0xEB, 0x77, 0xE8, // mode 5
            0x40, 0x94, 0xBB, 0x73, 0x52, 0x5D, 0xFE, 0x5B, 0xC3, 0x04, 0x28, 0x61, 0x36, 0x33, 0x27, 0x41, // mode 6
            0x80, 0x6E, 0x82, 0xFE, 0xCA, 0x2B, 0x89, 0xE4, 0x54, 0x91, 0xE8, 0x94, 0xFD, 0x9C, 0x4E, 0x64, // mode 7
            0xD0, 0x8C, 0x0E, 0xB6, 0x35, 0x6B, 0x05, 0xAB, 0x8D, 0xF5, 0x98, 0x28, 0x76, 0xEC, 0x22, 0xD1, // mode 4 isb=1 rot=2
            0xE0, 0xBF, 0x6C, 0x1E, 0x6E, 0x3E, 0xA0, 0xB7, 0x35, 0xDF, 0x7B, 0x47, 0xD1, 0x74, 0x7E, 0xF7, // mode 5 rot=3
        ];
        byte[] bc7Hdr = BuildDdsHeader(40, 4, 0x4u, 0x30315844u, dxgiFormat: 98u);
        Assert.True(OverlayService.TryDecodeDdsRgba32([.. bc7Hdr, .. bc7Blocks], out uint w7, out uint h7, out byte[]? rBc7));
        Assert.Equal((40u, 4u), (w7, h7));
        string actualHash = Convert.ToHexStringLower(SHA256.HashData(rBc7!));
        Assert.Equal("95349fed2954e3f5a08133a8c091faa27cd7816396cdf34ff7be292250690553", actualHash);

        // 7. Malformed DDS rejected
        Assert.False(OverlayService.TryDecodeDdsRgba32([0, 1, 2, 3], out _, out _, out _));
        Assert.False(OverlayService.TryDecodeDdsRgba32(bc7Hdr, out _, out _, out _)); // truncated payload
    }

    [Fact]
    public void LoadGameTextureCachesDecodesDdsAndPngAndSupportsHighTextureBudget()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        runtime.Overlay.AttachFileOverlay(runtime.FileOverlayService);

        byte[] ddsHdr = BuildDdsHeader(2, 2, 0x4u, 0x30315844u, dxgiFormat: 28u); // RGBA8
        byte[] ddsBytes = [.. ddsHdr, 255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];
        byte[] pngBytes = OverlayService.EncodePngRgba32(2, 2, ddsBytes.AsSpan(148));
        byte[] ddsHeaderAsset = [.. new byte[28], .. ddsBytes]; // PoE .dds.header with embedded DDS at +28

        using IDisposable v1 = runtime.FileOverlayService.RegisterVirtualFile("Art/2DArt/BuffIcons/TestBuff.dds", ddsBytes);
        using IDisposable v2 = runtime.FileOverlayService.RegisterVirtualFile("Art/2DArt/Custom/Badge.png", pngBytes);
        using IDisposable v3 = runtime.FileOverlayService.RegisterVirtualFile("Art/2DArt/BuffIcons/MipTail.dds.header", ddsHeaderAsset);

        OverlayTextureHandle hDds = runtime.Overlay.LoadGameTexture("Art\\2DArt\\BuffIcons\\TestBuff.dds");
        Assert.True(hDds.IsValid);
        Assert.Equal(hDds, runtime.Overlay.LoadGameTexture("Art/2DArt/BuffIcons/TestBuff.dds")); // cache hit!
        Assert.True(runtime.Overlay.TryGetTextureSize(hDds, out uint tw, out uint th));
        Assert.Equal((2u, 2u), (tw, th));

        OverlayTextureHandle hPng = runtime.Overlay.LoadGameTexture("Art/2DArt/Custom/Badge.png");
        Assert.True(hPng.IsValid);
        Assert.NotEqual(hDds, hPng);

        OverlayTextureHandle hHdr = runtime.Overlay.LoadGameTexture("Art/2DArt/BuffIcons/MipTail.dds.header");
        Assert.True(hHdr.IsValid);

        // Invalidate single cached entry -> reloads with new handle
        runtime.Overlay.InvalidateGameTextureCache("Art/2DArt/BuffIcons/TestBuff.dds");
        OverlayTextureHandle hDds2 = runtime.Overlay.LoadGameTexture("Art/2DArt/BuffIcons/TestBuff.dds");
        Assert.True(hDds2.IsValid);
        Assert.NotEqual(hDds, hDds2);

        // DestroyTexture evicts from cache too
        runtime.Overlay.DestroyTexture(hPng);
        Assert.False(runtime.Overlay.TryGetTextureSize(hPng, out _, out _));

        // High texture budget (> 512 textures — up to 2048)
        byte[] px = [10, 20, 30, 255];
        for (int i = 0; i < 600; i++)
        {
            OverlayTextureHandle t = runtime.Overlay.CreateOrUpdateTexture(1, 1, px);
            Assert.True(t.IsValid);
        }

        Assert.True(runtime.Overlay.GetState().TextureCount >= 600u);
    }

    [Fact]
    public void OverlayTextureLimit_EnforcesSynchronousBudgetLogsOnceAndIsolatesMods()
    {
        var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedOverlayTextureLimit(4);
        bridge.SetSimulatedOverlayFontLimit(2);
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        byte[] px = [255, 0, 0, 255];
        byte[] pxUpdated = [0, 255, 0, 255];

        // Fill limit across two owners
        OverlayTextureHandle a1 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, px);
        OverlayTextureHandle a2 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, px);
        OverlayTextureHandle a3 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, px);
        OverlayTextureHandle b1 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-b", 1, 1, px);
        Assert.True(a1.IsValid && a2.IsValid && a3.IsValid && b1.IsValid);

        OverlayTextureBudget budgetA = runtime.Overlay.GetTextureBudgetForOwner("mod-a");
        Assert.Equal(4, budgetA.Used);
        Assert.Equal(3, budgetA.UsedByThisMod);
        Assert.Equal(4, budgetA.Limit);

        // Creating past limit returns invalid handle and logs exactly one warning with per-mod breakdown
        OverlayTextureHandle refused1 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-b", 1, 1, px);
        OverlayTextureHandle refused2 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-b", 1, 1, px);
        Assert.False(refused1.IsValid);
        Assert.False(refused2.IsValid);

        var limitWarnings = runtime.Overlay.GetRecentLogs(500)
            .Where(l => l.Level == "WARN" && l.Message.Contains("Texture limit reached (4).", StringComparison.Ordinal))
            .ToList();
        Assert.Single(limitWarnings);
        Assert.Contains("mod-a 3", limitWarnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("mod-b 1", limitWarnings[0].Message, StringComparison.Ordinal);

        // Updating an existing texture at the limit succeeds
        OverlayTextureHandle updated = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, pxUpdated, a1);
        Assert.Equal(a1, updated);

        // Cross-mod destroy refused
        Assert.False(runtime.Overlay.DestroyTextureForOwner("mod-b", a1, enforceOwnership: true));
        Assert.True(runtime.Overlay.TryGetTextureSize(a1, out _, out _));

        // Destroying one and creating one in the same frame succeeds; hitting limit again logs once more
        Assert.True(runtime.Overlay.DestroyTextureForOwner("mod-a", a3, enforceOwnership: true));
        OverlayTextureHandle b2 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-b", 1, 1, px);
        Assert.True(b2.IsValid);
        OverlayTextureHandle refused3 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-b", 1, 1, px);
        Assert.False(refused3.IsValid);
        limitWarnings = runtime.Overlay.GetRecentLogs(500)
            .Where(l => l.Level == "WARN" && l.Message.Contains("Texture limit reached (4).", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, limitWarnings.Count);

        // Game texture cache is refcounted across mods: releasing mod-a does not destroy mod-b's texture
        runtime.Overlay.AttachFileOverlay(runtime.FileOverlayService);
        byte[] sharedHdr = BuildDdsHeader(1, 1, 0x4u, 0x30315844u, dxgiFormat: 28u);
        byte[] sharedDds = [.. sharedHdr, 10, 20, 30, 255];
        using IDisposable vShared = runtime.FileOverlayService.RegisterVirtualFile(
            "Art/2DArt/SharedIcon.dds", sharedDds);
        Assert.True(runtime.Overlay.DestroyTextureForOwner("mod-b", b2, enforceOwnership: true));
        OverlayTextureHandle gA = runtime.Overlay.LoadGameTextureForOwner("mod-a", "Art/2DArt/SharedIcon.dds");
        OverlayTextureHandle gB = runtime.Overlay.LoadGameTextureForOwner("mod-b", "Art/2DArt/SharedIcon.dds");
        Assert.True(gA.IsValid);
        Assert.Equal(gA, gB);
        Assert.Equal(3, runtime.Overlay.GetTextureBudgetForOwner("mod-a").UsedByThisMod);
        runtime.Overlay.ReleaseGameTexturesForOwner("mod-a", null);
        Assert.True(runtime.Overlay.TryGetTextureSize(gB, out uint gw, out uint gh));
        Assert.Equal(1u, gw);
        Assert.Equal(1u, gh);
        runtime.Overlay.ReleaseGameTexturesForOwner("mod-b", null);
        Assert.False(runtime.Overlay.TryGetTextureSize(gB, out _, out _));

        // Present-thread TextureFailed removes size entry and frees slot
        bridge.InjectSimulatedOverlayEvent(0x1C, 2, a2.Id);
        runtime.Overlay.Tick();
        Assert.False(runtime.Overlay.TryGetTextureSize(a2, out _, out _));
        Assert.Equal(2, runtime.Overlay.GetTextureBudgetForOwner("mod-a").Used);

        // TexturesInvalidated clears remaining sizes and fires event
        bool invalidatedFired = false;
        runtime.Overlay.TexturesInvalidated += () => invalidatedFired = true;
        bridge.InjectSimulatedOverlayEvent(0x1D, 0, 0);
        runtime.Overlay.Tick();
        Assert.True(invalidatedFired);
        Assert.False(runtime.Overlay.TryGetTextureSize(a1, out _, out _));
        Assert.Equal(0, runtime.Overlay.GetTextureBudgetForOwner("mod-a").Used);

        // Font limit enforcement + per-mod budget + FontFailed event
        byte[] fakeTtf = new byte[128];
        fakeTtf[1] = 0x01; // 0x00010000 TrueType magic
        OverlayFontHandle f1 = runtime.Overlay.LoadFontFromBytesForOwner("mod-a", fakeTtf);
        OverlayFontHandle f2 = runtime.Overlay.LoadFontFromBytesForOwner("mod-b", fakeTtf);
        OverlayFontHandle f3 = runtime.Overlay.LoadFontFromBytesForOwner("mod-b", fakeTtf);
        Assert.True(f1.IsValid && f2.IsValid);
        Assert.False(f3.IsValid);
        OverlayFontBudget fb = runtime.Overlay.GetFontBudgetForOwner("mod-a");
        Assert.Equal(2, fb.Used);
        Assert.Equal(1, fb.UsedByThisMod);
        Assert.Equal(2, fb.Limit);
        bridge.InjectSimulatedOverlayEvent(0x1E, 2, f1.Id);
        runtime.Overlay.Tick();
        Assert.Equal(1, runtime.Overlay.GetFontBudgetForOwner("mod-a").Used);
    }

    private sealed class EmptyOverlayMod : LocalExile.Client.Sdk.IClientMod
    {
        public IOverlayService? Overlay { get; private set; }
        public void Load(LocalExile.Client.Sdk.IClientContext context) => Overlay = context.Game.Overlay;
        public void Unload() { }
    }

    [Fact]
    public async Task TrackedOverlayService_IsolatesOwnershipRefcountsGameCacheAndFreesOnUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedOverlayTextureLimit(10);
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        host.Overlay.AttachFileOverlay(host.FileOverlayService);

        byte[] ddsHdr = BuildDdsHeader(1, 1, 0x4u, 0x30315844u, dxgiFormat: 28u);
        byte[] ddsBytes = [.. ddsHdr, 40, 50, 60, 255];
        using IDisposable vShared = host.FileOverlayService.RegisterVirtualFile("Art/2DArt/TwoModIcon.dds", ddsBytes);

        var modA = new EmptyOverlayMod();
        var modB = new EmptyOverlayMod();
        host.Loader.LoadInProcessMod(new LocalExile.Client.Sdk.ClientModManifest("mod-alpha", "Alpha", "1.0.0"), modA);
        host.Loader.LoadInProcessMod(new LocalExile.Client.Sdk.ClientModManifest("mod-beta", "Beta", "1.0.0"), modB);
        IOverlayService ovA = modA.Overlay!;
        IOverlayService ovB = modB.Overlay!;

        byte[] px = [255, 10, 20, 255];
        OverlayTextureHandle aTex = ovA.CreateOrUpdateTexture(1, 1, px);
        OverlayTextureHandle bTex = ovB.CreateOrUpdateTexture(1, 1, px);
        Assert.True(aTex.IsValid && bTex.IsValid);

        // Both mods share the same cached game texture via LoadGameTexture
        OverlayTextureHandle sharedA = ovA.LoadGameTexture("Art/2DArt/TwoModIcon.dds");
        OverlayTextureHandle sharedB = ovB.LoadGameTexture("Art/2DArt/TwoModIcon.dds");
        Assert.True(sharedA.IsValid);
        Assert.Equal(sharedA, sharedB);

        // Each mod sees accurate Used / UsedByThisMod / Limit
        Assert.Equal(new OverlayTextureBudget(Used: 3, UsedByThisMod: 2, Limit: 10), ovA.GetTextureBudget());
        Assert.Equal(new OverlayTextureBudget(Used: 3, UsedByThisMod: 2, Limit: 10), ovB.GetTextureBudget());

        // Mod B cannot update or destroy Mod A's explicit texture handle
        Assert.False(ovB.CreateOrUpdateTexture(1, 1, px, aTex).IsValid);
        ovB.DestroyTexture(aTex);
        Assert.True(ovA.TryGetTextureSize(aTex, out _, out _));

        // Mod A invalidating its game cache does NOT destroy Mod B's live shared texture
        ovA.InvalidateGameTextureCache(null);
        Assert.True(ovB.TryGetTextureSize(sharedB, out _, out _));
        Assert.Equal(new OverlayTextureBudget(Used: 3, UsedByThisMod: 1, Limit: 10), ovA.GetTextureBudget());

        // Unloading Mod A frees Mod A's explicit texture while keeping Mod B's textures alive
        await host.Loader.UnloadModAsync("mod-alpha");
        Assert.False(host.Overlay.TryGetTextureSize(aTex, out _, out _));
        Assert.True(ovB.TryGetTextureSize(bTex, out _, out _));
        Assert.True(ovB.TryGetTextureSize(sharedB, out _, out _));
        Assert.Equal(new OverlayTextureBudget(Used: 2, UsedByThisMod: 2, Limit: 10), ovB.GetTextureBudget());

        // Unloading Mod B frees both its explicit texture and the refcounted shared game texture
        await host.Loader.UnloadModAsync("mod-beta");
        Assert.False(host.Overlay.TryGetTextureSize(bTex, out _, out _));
        Assert.False(host.Overlay.TryGetTextureSize(sharedB, out _, out _));
        Assert.Equal(0, host.Overlay.GetTextureBudget().Used);
    }

    [Fact]
    public void OverlayService_TextureFailedWithRetainedLiveFlag_KeepsOwnershipAndAllowsDestroy()
    {
        using var bridge = new SimulatedNativeBridge();
        var logs = new List<string>();
        using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
        {
            LogSink = (_, _, msg) => logs.Add(msg),
        });
        byte[] px = [255, 0, 0, 255];
        OverlayTextureHandle h = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, px);
        Assert.True(h.IsValid);

        // 0x80 | 3 (UploadFailed, retained_live=true): managed must keep ownership/size.
        bridge.InjectSimulatedOverlayEvent(0x1C, 0x83, h.Id);
        runtime.Overlay.Tick();

        Assert.True(runtime.Overlay.TryGetTextureSize(h, out uint w, out uint ht));
        Assert.Equal(1u, w);
        Assert.Equal(1u, ht);
        Assert.True(runtime.Overlay.DestroyTextureForOwner("mod-a", h, enforceOwnership: true));
        Assert.False(runtime.Overlay.TryGetTextureSize(h, out _, out _));
        Assert.Contains(logs, m => m.Contains("retained", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OverlayService_TexturesInvalidated_DestroysClearedIdsForInFlightUploads()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        byte[] px = [1, 2, 3, 255];
        OverlayTextureHandle h1 = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, px);
        Assert.True(h1.IsValid);
        Assert.Equal(1, bridge.SimulatedOverlayTextureCount);

        bridge.InjectSimulatedOverlayEvent(0x1D, 0x00, 0u);
        runtime.Overlay.Tick();

        Assert.False(runtime.Overlay.TryGetTextureSize(h1, out _, out _));
        Assert.Equal(0, bridge.SimulatedOverlayTextureCount);
        Assert.True(bridge.SimulatedOverlayDestroyCalls >= 1);
    }

    [Fact]
    public void OverlayService_DestroyMidUpload_DoesNotResurrectAndDestroysOrphan()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        bridge.OnSimulatedOverlayUpload = id =>
            runtime.Overlay.DestroyTextureForOwner("mod-a", new OverlayTextureHandle(id), true);

        byte[] px = [9, 8, 7, 255];
        OverlayTextureHandle h = runtime.Overlay.CreateOrUpdateTextureForOwner("mod-a", 1, 1, px);
        Assert.False(h.IsValid);
        Assert.Equal(0, runtime.Overlay.GetTextureBudgetForOwner("mod-a").Used);
        Assert.Equal(0, bridge.SimulatedOverlayTextureCount);
        Assert.True(bridge.SimulatedOverlayDestroyCalls >= 2);
    }

    [Fact]
    public void TrackedOverlayService_LoadGameTexture_ReleasesIfDisposedDuringLoad()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        byte[] hdr = BuildDdsHeader(1, 1, 0x4u, 0x30315844u, dxgiFormat: 28u);
        byte[] dds = [.. hdr, 10, 20, 30, 255];
        using IDisposable vFile = host.FileOverlayService.RegisterVirtualFile(
            "Art/2DArt/DisposedRace.dds", dds);

        var mod = new EmptyOverlayMod();
        host.Loader.LoadInProcessMod(new LocalExile.Client.Sdk.ClientModManifest("race-mod", "Race", "1.0.0"), mod);
        IOverlayService ov = mod.Overlay!;

        bool uploadTriggered = false;
        int destroyCallsBefore = bridge.SimulatedOverlayDestroyCalls;
        bridge.OnSimulatedOverlayUpload = _ =>
        {
            if (!uploadTriggered)
            {
                uploadTriggered = true;
                ((IDisposable)ov).Dispose();
            }
        };

        OverlayTextureHandle h = ov.LoadGameTexture("Art/2DArt/DisposedRace.dds");
        Assert.True(uploadTriggered);
        Assert.False(h.IsValid);
        Assert.Equal(0, host.Overlay.GetTextureBudget().Used);
        Assert.Equal(0, bridge.SimulatedOverlayTextureCount);
        Assert.True(bridge.SimulatedOverlayDestroyCalls > destroyCallsBefore);
    }

    [Fact]
    public void OverlayService_DisposeDuringUploadAndInvalidateGameCache_CleanUpUploadGen()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        byte[] hdr = BuildDdsHeader(1, 1, 0x4u, 0x30315844u, dxgiFormat: 28u);
        byte[] dds = [.. hdr, 10, 20, 30, 255];
        using IDisposable vFile = host.FileOverlayService.RegisterVirtualFile(
            "Art/2DArt/GenCleanup.dds", dds);

        var uploadGen = (Dictionary<uint, long>)typeof(OverlayService)
            .GetField(
                "_textureUploadGen",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(host.Overlay)!;

        OverlayTextureHandle cached = host.Overlay.LoadGameTextureForOwner("mod-a", "Art/2DArt/GenCleanup.dds");
        Assert.True(cached.IsValid);
        Assert.True(uploadGen.ContainsKey(cached.Id));

        host.Overlay.InvalidateGameTextureCache("Art/2DArt/GenCleanup.dds");
        Assert.False(uploadGen.ContainsKey(cached.Id));

        bool uploadTriggered = false;
        int destroyCallsBefore = bridge.SimulatedOverlayDestroyCalls;
        bridge.OnSimulatedOverlayUpload = _ =>
        {
            if (!uploadTriggered)
            {
                uploadTriggered = true;
                host.Overlay.Dispose();
            }
        };

        byte[] px = [255, 0, 0, 255];
        OverlayTextureHandle orphan = host.Overlay.CreateOrUpdateTextureForOwner("mod-b", 1, 1, px);
        Assert.True(uploadTriggered);
        Assert.False(orphan.IsValid);
        Assert.Equal(0, host.Overlay.GetTextureBudget().Used);
        Assert.Equal(0, bridge.SimulatedOverlayTextureCount);
        Assert.True(bridge.SimulatedOverlayDestroyCalls > destroyCallsBefore);
        Assert.Empty(uploadGen);
    }

    [Fact]
    public void OverlayService_RaisedFrameCap_AcceptsOver4MiBAndMatchesProtocol()
    {
        Assert.Equal(16 * 1024 * 1024, OverlayService.MaxFrameBytes);
        Assert.Equal(65535, OverlayService.MaxDndPayloadBytes);

        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Overlay.IsVisible = true;
        string chunk = new('x', 60_000);
        // ~4.8 MiB valid LOV1 frame via registered renderer (above old 4 MiB cap).
        using IDisposable regLarge = runtime.Overlay.RegisterRenderer("large_ok", ui =>
        {
            ui.BeginWindow("LargeOk");
            for (int i = 0; i < 84; i++)
            {
                ui.Text(chunk);
            }

            ui.EndWindow();
        });
        runtime.Overlay.Tick();
        Assert.True(bridge.LastSubmittedOverlayFrame.Length > 4 * 1024 * 1024);
        Assert.True(bridge.LastSubmittedOverlayFrame.Length < OverlayService.MaxFrameBytes);
        regLarge.Dispose();

        // Renderer exceeding 16 MiB rolls back instead of crashing.
        using IDisposable regHuge = runtime.Overlay.RegisterRenderer("too_big", ui =>
        {
            ui.BeginWindow("TooBig");
            for (int i = 0; i < 300; i++)
            {
                ui.Text(chunk);
            }

            ui.EndWindow();
        });
        runtime.Overlay.Tick();
        Assert.True(bridge.LastSubmittedOverlayFrame.Length < OverlayService.MaxFrameBytes);
    }

    [Fact]
    public void BoundedLruMap_EvictsOnlyOldestEntryAtCapacity()
    {
        var map = new OverlayService.BoundedLruMap<int>(OverlayService.FrameEventMap.MaxPersistentCacheEntries);
        for (uint i = 0; i < OverlayService.FrameEventMap.MaxPersistentCacheEntries; i++)
        {
            map.Set(i, (int)i);
        }

        // Adding one more entry must evict only key 0, keeping all other 16,383 entries.
        map.Set(OverlayService.FrameEventMap.MaxPersistentCacheEntries, 999999);
        Assert.Equal(OverlayService.FrameEventMap.MaxPersistentCacheEntries, map.Count);
        Assert.False(map.TryGetValue(0u, out _));
        Assert.True(map.TryGetValue(1u, out int v1) && v1 == 1); // promotes key 1 past key 2
        Assert.True(map.TryGetValue(OverlayService.FrameEventMap.MaxPersistentCacheEntries, out int vLast) &&
            vLast == 999999);

        // Next insert must evict key 2 (not key 1, which TryGetValue promoted).
        map.Set(OverlayService.FrameEventMap.MaxPersistentCacheEntries + 1, 1000000);
        Assert.False(map.TryGetValue(2u, out _));
        Assert.Equal(1, map.GetValueOrDefault(1u));

        // GetValueOrDefault(3u) promotes key 3 past key 4.
        Assert.Equal(3, map.GetValueOrDefault(3u));
        map.Set(OverlayService.FrameEventMap.MaxPersistentCacheEntries + 2, 1000001);
        Assert.False(map.TryGetValue(4u, out _));
        Assert.Equal(3, map.GetValueOrDefault(3u));
    }

    [Fact]
    public async Task ControlServerListsActionsAndRoutesNamespacedModActions()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        using var pumpCts = new CancellationTokenSource();
        Task pump = Task.Run(async () =>
        {
            while (!pumpCts.IsCancellationRequested)
            {
                runtime.TickFrame();
                await Task.Delay(5).ConfigureAwait(false);
            }
        });

        try
        {
            using var ctl = OverlayControlServer.Start(runtime, port: 0);
            using IDisposable a1 = runtime.Overlay.RegisterControlAction("mod-alpha", "ping", _ => """{"mod":"alpha"}""");
            using IDisposable a2 = runtime.Overlay.RegisterControlAction("mod-beta", "ping", _ => """{"mod":"beta"}""");

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);

            // GET /actions lists sorted registered actions (including built-in MCM actions + mod-namespaced actions)
            string actionsJson = await http.GetStringAsync("/actions");
            using (JsonDocument doc = JsonDocument.Parse(actionsJson))
            {
                string[] names = doc.RootElement.GetProperty("actions").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(names.Length, doc.RootElement.GetProperty("count").GetInt32());
                Assert.Equal(names.OrderBy(static n => n, StringComparer.Ordinal).ToArray(), names);
                Assert.Contains("mcm.open", names);
                Assert.Contains("mod-alpha/ping", names);
                Assert.Contains("mod-beta/ping", names);
            }

            // POST /action/mod-alpha/ping vs /action/mod-beta/ping stay isolated
            using HttpResponseMessage rA = await http.PostAsync("/action/mod-alpha/ping", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, rA.StatusCode);
            Assert.Contains("alpha", await rA.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            using HttpResponseMessage rB = await http.PostAsync("/action/mod-beta/ping", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, rB.StatusCode);
            Assert.Contains("beta", await rB.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            // Path traversal / extra slashes rejected with 400
            using HttpResponseMessage rBad = await http.PostAsync("/action/a/b/c", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, rBad.StatusCode);
        }
        finally
        {
            pumpCts.Cancel();
            await pump;
        }
    }

    [Fact]
    public async Task CaptureScreenshotPngAsync_ReturnsNullWhenDisposedAndPropagatesCancellation()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        var shotSeqField = typeof(SimulatedNativeBridge).GetField(
            "_simShotSeq",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.Overlay.CaptureScreenshotPngAsync(timeoutMs: 1000, cancellationToken: cts.Token));
        Assert.Equal(0UL, (ulong)shotSeqField.GetValue(bridge)!);

        host.Overlay.Dispose();
        byte[]? result = await host.Overlay.CaptureScreenshotPngAsync(timeoutMs: 1000);
        Assert.Null(result);
        Assert.Equal(0UL, (ulong)shotSeqField.GetValue(bridge)!);

        // Pre-cancelled token must still throw OperationCanceledException even after Dispose().
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => host.Overlay.CaptureScreenshotPngAsync(timeoutMs: 1000, cancellationToken: cts.Token));
        Assert.Equal(0UL, (ulong)shotSeqField.GetValue(bridge)!);
    }
}
