using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class CustomStashTabTests
{
    private sealed class FakeFileOverlayService : IFileOverlayService
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int DisposedHandles { get; private set; }
        public int RegisteredHandles { get; private set; }

        public IDisposable RegisterDirectory(string rootDirectory, int priority = 0) => Noop();
        public IDisposable RegisterVirtualTextFile(string virtualPath, string text, int priority = 100) => Noop();
        public IDisposable RegisterBundle(string bundlePath, string manifestPath, int priority = -10) => Noop();
        public bool Exists(string virtualPath) => Files.ContainsKey(virtualPath);
        public byte[]? ReadAllBytes(string virtualPath) => Files.TryGetValue(virtualPath, out byte[]? b) ? b : null;
        public string? ReadAllText(string virtualPath) => null;
        public void Invalidate(string virtualPath) { }
        public IReadOnlyList<FileOverlayEntry> GetRegisteredOverlays() => [];

        public IDisposable RegisterVirtualFile(
            string virtualPath,
            ReadOnlyMemory<byte> rawBytes,
            int priority = 100)
        {
            Files[virtualPath] = rawBytes.ToArray();
            RegisteredHandles++;
            return new ActionDisposable(() =>
            {
                Files.Remove(virtualPath);
                DisposedHandles++;
            });
        }

        private static ActionDisposable Noop() => new(() => { });

        private sealed class ActionDisposable(Action action) : IDisposable
        {
            private Action? _action = action;
            public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
        }
    }

    [Fact]
    public void Planner_OrdersDeterministicallyByGroupOrderKey_AndAllocatesColumnMajor()
    {
        var decls = new[]
        {
            new CustomStashTabSlotDeclaration("modB.orb2", "OrbB2", Group: "Secondary", Order: 2),
            new CustomStashTabSlotDeclaration("modA.orb1", "OrbA1", Group: "Primary", Order: 1),
            new CustomStashTabSlotDeclaration("modB.orb1", "OrbB1", Group: "Primary", Order: 1),
            new CustomStashTabSlotDeclaration("modA.orb0", "OrbA0", Group: "Primary", Order: 0),
        };

        var opts = new CustomStashTabOptions("Anima Orbs");
        var plan = CustomStashTabLayoutPlanner.Plan(decls, 648f, 648f, isQuad: false, opts);

        Assert.Equal(["modA.orb0", "modA.orb1", "modB.orb1", "modB.orb2"], plan.Select(p => p.Key).ToArray());
        // Column-major order matches LocalExile's FreeCellIn ((0,0), (0,1), (0,2), (0,3)).
        Assert.Equal([(0, 0), (0, 1), (0, 2), (0, 3)], plan.Select(p => (p.Col, p.Row)).ToArray());
        Assert.All(plan, p =>
        {
            Assert.InRange(p.Col, 0, 11);
            Assert.InRange(p.Row, 0, 11);
            Assert.True(p.X >= 0f && p.Y >= 0f && p.CellSizePx > 0f);
        });
        Assert.True(plan[3].Y > plan[0].Y);
    }

    [Fact]
    public void Planner_ThrowsWhenExceedingNormalGridCapacity()
    {
        var decls = Enumerable.Range(0, 145)
            .Select(i => new CustomStashTabSlotDeclaration($"orb.{i:000}", $"Orb{i}", Group: "All", Order: i))
            .ToList();

        Assert.Throws<InvalidOperationException>(() =>
            CustomStashTabLayoutPlanner.Plan(decls, 648f, 648f, isQuad: false, new CustomStashTabOptions("Overflow")));

        var quadPlan = CustomStashTabLayoutPlanner.Plan(
            decls, 648f, 648f, isQuad: true, new CustomStashTabOptions("Quad"));
        Assert.Equal(145, quadPlan.Count);
        Assert.Equal(145, quadPlan.Select(p => (p.Col, p.Row)).Distinct().Count());
    }

    [Fact]
    public void Planner_RejectsNonFiniteFloatsNullsAndDuplicateKeys()
    {
        var valid = new[] { new CustomStashTabSlotDeclaration("k1", "Item1") };
        var opts = new CustomStashTabOptions("Test");

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(valid, float.NaN, 648f, false, opts));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(valid, 648f, float.PositiveInfinity, false, opts));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(
                valid, 648f, 648f, false, opts with { CellSizePx = float.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(
                valid, 648f, 648f, false, opts with { PaddingPx = -1f }));
        Assert.Throws<ArgumentException>(() =>
            CustomStashTabLayoutPlanner.Plan(
                [new CustomStashTabSlotDeclaration("dup", "A"), new CustomStashTabSlotDeclaration("dup", "B")],
                648f, 648f, false, opts));
        Assert.Throws<ArgumentNullException>(() =>
            CustomStashTabLayoutPlanner.Plan([null!], 648f, 648f, false, opts));
    }

    [Fact]
    public void RenderBackdrop_ProducesRecessedDarkSockets_HandlesExtremeCoords_AndValidPoeDds()
    {
        var slots = new[]
        {
            new CustomStashTabSlotLayout("orb.0", "Orb0", "Core", 0, 0, 0, 1, 1, 100f, 100f, 50f),
            new CustomStashTabSlotLayout("orb.inf", "Orb1", "Core", 1, 1, 0, 1, 1, float.NaN, 0f, 50f),
            new CustomStashTabSlotLayout("orb.huge", "Orb2", "Core", 2, 2, 0, 1, 1, 1e9f, -1e9f, 50f),
        };
        byte[] rgba = CustomStashTabLayoutPlanner.RenderBackdropRgba32(256, 256, slots, drawSlotSockets: true);
        Assert.Equal(256 * 256 * 4, rgba.Length);

        int sockIdx = ((125 * 256) + 125) * 4;
        int stoneIdx = ((20 * 256) + 20) * 4;
        Assert.True(rgba[sockIdx + 1] < rgba[stoneIdx + 1]);

        CustomStashTabLayoutPlanner.EncodeBackdropDds(rgba, 256, 256, out byte[] dds, out byte[] header);
        Assert.NotEmpty(dds);
        Assert.NotEmpty(header);
    }

    [Fact]
    public void Service_ValidatesRegisterSlotsUpFront()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        Assert.Throws<ArgumentNullException>(() => service.RegisterSlots("Tab", [null!]));
        Assert.Throws<ArgumentException>(() =>
            service.RegisterSlots("Tab", [new CustomStashTabSlotDeclaration(" ", "Item")]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterSlots("Tab", [new CustomStashTabSlotDeclaration("k", "Item", WidthCells: 0)]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterSlots(
                "Tab",
                [new CustomStashTabSlotDeclaration("k", "Item")],
                new CustomStashTabOptions("Tab", CellSizePx: float.PositiveInfinity)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterSlots(
                "Tab",
                [new CustomStashTabSlotDeclaration("k", "Item")],
                new CustomStashTabOptions("Tab", StashKind: (StashKind)99)));

        using var reg = service.RegisterSlot("Tab", new CustomStashTabSlotDeclaration("dup", "ItemA"));
        Assert.Throws<ArgumentException>(() =>
            service.RegisterSlot("Tab", new CustomStashTabSlotDeclaration("dup", "ItemB")));
    }

    [Fact]
    public async Task Service_AppliesIdempotently_RevertsOnSwitch_AndDefersClearToFrameThread()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(0, 1, StashTabType.Currency, "Main", Color: 0xFFFFFFFFu),
            new StashTabInfo(1, 2, StashTabType.Normal, "Anima Orbs", Color: 0xFFFFFFFFu),
        ]);

        var page1 = new CustomStashTabPageInfo(
            0x1001, 0x2001, TabIndex: 1, StashKind.Personal, InventoryId: 42,
            IsQuad: false, IsCustom: false, ActiveSlots: 0, PageWidth: 648f, PageHeight: 648f);
        bridge.SetSimulatedActiveCustomStashPage(page1);

        var decls = Enumerable.Range(0, 10)
            .Select(i => new CustomStashTabSlotDeclaration(
                $"anima.orb.{i}", $"Metadata/Items/Currency/AnimaOrb{i}", Group: "Beasts", Order: i))
            .ToList();

        var reg = service.RegisterSlots("Anima Orbs", decls);
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page1.PageHandle, out string? bp, out var applied));
        Assert.Equal(10, applied.Count);
        Assert.NotNull(bp);
        Assert.True(files.Files.ContainsKey(bp!));
        Assert.True(files.Files.ContainsKey(bp + ".header"));

        // Second sync is a no-op.
        int callsAfterFirst = bridge.SimulatedCustomStashApplyCalls;
        int prevDisposed = files.DisposedHandles;
        service.SyncActiveTab();
        Assert.Equal(callsAfterFirst, bridge.SimulatedCustomStashApplyCalls);
        Assert.Equal(prevDisposed, files.DisposedHandles);

        // Switch away to a non-custom tab sharing the same handle -> reverts.
        var mainTab = page1 with { TabIndex = 0, IsCustom = true };
        bridge.SetSimulatedActiveCustomStashPage(mainTab);
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page1.PageHandle, out _, out _));

        // Switch back -> re-applies.
        bridge.SetSimulatedActiveCustomStashPage(page1);
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page1.PageHandle, out _, out var reapplied));
        Assert.Equal(10, reapplied.Count);

        // Off-thread unregister MUST defer native clear to SyncActiveTab().
        int clearBefore = bridge.SimulatedCustomStashClearCalls;
        await Task.Run(() => reg.Dispose());
        Assert.Equal(clearBefore, bridge.SimulatedCustomStashClearCalls);

        int syncThread = Environment.CurrentManagedThreadId;
        service.SyncActiveTab();
        Assert.Equal(clearBefore + 1, bridge.SimulatedCustomStashClearCalls);
        Assert.Equal(syncThread, bridge.SimulatedLastCustomStashClearThreadId);
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page1.PageHandle, out _, out _));
        Assert.Empty(files.Files);
    }

    [Fact]
    public void Service_CommitLastPreservesLiveOverlayOnFailure_AndBacksOff()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "Anima Orbs", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0x1002, 0x2002, 1, StashKind.Personal, 50, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        using var r1 = service.RegisterSlot("Anima Orbs", new CustomStashTabSlotDeclaration("a", "OrbA"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out string? firstBp, out _));
        Assert.NotNull(firstBp);
        Assert.True(files.Files.ContainsKey(firstBp!));

        // Force native apply failure, then add a second slot to trigger re-apply.
        bridge.SetSimulatedCustomStashApplyResult(NmStatus.ErrGameException);
        using var r2 = service.RegisterSlot("Anima Orbs", new CustomStashTabSlotDeclaration("b", "OrbB"));
        int regBefore = files.RegisteredHandles;
        service.SyncActiveTab();
        Assert.Equal(regBefore + 2, files.RegisteredHandles);
        // Existing live overlay MUST remain mounted because new apply failed.
        Assert.True(files.Files.ContainsKey(firstBp!));

        // Subsequent SyncActiveTab must back off (no DDS regen storm).
        int regAfterFail = files.RegisteredHandles;
        int callsAfterFail = bridge.SimulatedCustomStashApplyCalls;
        service.SyncActiveTab();
        Assert.Equal(regAfterFail, files.RegisteredHandles);
        Assert.Equal(callsAfterFail, bridge.SimulatedCustomStashApplyCalls);
    }

    [Fact]
    public void Service_SupportsGuildTabs_AndPartialUnregisterPreservesOtherTab()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(0, 1, StashTabType.Normal, "PersonalCustom", Color: 0xFFFFFFFFu),
        ]);
        bridge.SetSimulatedStashTabs(StashMode.Guild,
        [
            new StashTabInfo(2, 9, StashTabType.Normal, "GuildCustom", Color: 0xFFFFFFFFu),
        ]);

        var guildPage = new CustomStashTabPageInfo(
            0x3001, 0x4001, 2, StashKind.Guild, 99, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(guildPage);

        using var personalReg = service.RegisterSlot(
            "PersonalCustom",
            new CustomStashTabSlotDeclaration("p0", "P0"),
            new CustomStashTabOptions("PersonalCustom", StashKind.Personal));
        var guildReg = service.RegisterSlot(
            "GuildCustom",
            new CustomStashTabSlotDeclaration("g0", "G0"),
            new CustomStashTabOptions("GuildCustom", StashKind.Guild));

        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(guildPage.PageHandle, out string? guildBp, out var gSlots));
        Assert.Single(gSlots);
        Assert.True(files.Files.ContainsKey(guildBp!));

        // Unregister only GuildCustom while PersonalCustom stays registered -> GuildCustom reverts.
        guildReg.Dispose();
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(guildPage.PageHandle, out _, out _));
        Assert.False(files.Files.ContainsKey(guildBp!));
    }

    [Fact]
    public void SimulatedBridge_MirrorsNativeValidationChecks()
    {
        using var bridge = new SimulatedNativeBridge();
        var page = new CustomStashTabPageInfo(
            0x5001, 0x6001, 0, StashKind.Personal, 1, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        var badNan = new[] { new CustomStashTabSlotLayout("a", "A", "G", 0, 0, 0, 1, 1, float.NaN, 0f, 50f) };
        var badNeg = new[] { new CustomStashTabSlotLayout("a", "A", "G", 0, -1, 0, 1, 1, 0f, 0f, 50f) };
        var badOob = new[] { new CustomStashTabSlotLayout("a", "A", "G", 0, 12, 0, 1, 1, 0f, 0f, 50f) };
        var badWrap = new[]
        {
            new CustomStashTabSlotLayout("a", "A", "G", 0, int.MaxValue, 0, 10, 1, 0f, 0f, 50f)
        };

        Assert.Equal(NmStatus.ErrInvalidArg, bridge.ApplyCustomStashLayout(0, null, []));
        Assert.Equal(NmStatus.ErrInvalidArg, bridge.ApplyCustomStashLayout(page.PageHandle, null, badNan));
        Assert.Equal(NmStatus.ErrInvalidArg, bridge.ApplyCustomStashLayout(page.PageHandle, null, badNeg));
        Assert.Equal(NmStatus.ErrInvalidArg, bridge.ApplyCustomStashLayout(page.PageHandle, null, badOob));
        Assert.Equal(NmStatus.ErrInvalidArg, bridge.ApplyCustomStashLayout(page.PageHandle, null, badWrap));
        Assert.False(bridge.TryGetActiveCustomStashPage((StashKind)2, out _));

        bridge.SetSimulatedActiveCustomStashPage(page with { PageWidth = float.NaN });
        Assert.False(bridge.TryGetActiveCustomStashPage(StashKind.Personal, out _));
        bridge.SetSimulatedActiveCustomStashPage(page with { PageHeight = float.PositiveInfinity });
        Assert.False(bridge.TryGetActiveCustomStashPage(StashKind.Personal, out _));
    }

    [Fact]
    public void Service_RevertsLayoutWhenOnlyOptionsStackRemains_AndReleasesOverlaysOnDispose()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "OptionsOnly", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0x7001, 0x8001, 1, StashKind.Personal, 10, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        using var optsReg = service.ConfigureTab("OptionsOnly", new CustomStashTabOptions("OptionsOnly"));
        var slotReg = service.RegisterSlot("OptionsOnly", new CustomStashTabSlotDeclaration("o0", "Orb0"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out string? bp, out _));
        Assert.True(files.Files.ContainsKey(bp!));

        // Disposing only the slot registration must still clear the custom layout even though OptionsStack remains.
        slotReg.Dispose();
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));
        Assert.False(files.Files.ContainsKey(bp!));

        // Re-apply and verify Dispose() releases managed overlays immediately while deferring native clear.
        using var slotReg2 = service.RegisterSlot("OptionsOnly", new CustomStashTabSlotDeclaration("o1", "Orb1"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out string? bp2, out _));
        Assert.True(files.Files.ContainsKey(bp2!));
        int clearsBefore = bridge.SimulatedCustomStashClearCalls;

        service.Dispose();
        Assert.Empty(files.Files);
        Assert.Equal(clearsBefore, bridge.SimulatedCustomStashClearCalls);
    }

    [Fact]
    public void Service_PlanLayoutDisambiguatesPersonalAndGuild_AndRejectsUndefinedKind()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        using var pReg = service.RegisterSlot(
            "SharedName",
            new CustomStashTabSlotDeclaration("personal.orb", "POrb"),
            new CustomStashTabOptions("SharedName", StashKind.Personal));
        using var gReg = service.RegisterSlot(
            "SharedName",
            new CustomStashTabSlotDeclaration("guild.orb", "GOrb"),
            new CustomStashTabOptions("SharedName", StashKind.Guild));

        var pPlan = service.PlanLayout("SharedName", StashKind.Personal, 648f, 648f, isQuad: false);
        var gPlan = service.PlanLayout("SharedName", StashKind.Guild, 648f, 648f, isQuad: false);
        var badPlan = service.PlanLayout("SharedName", (StashKind)2, 648f, 648f, isQuad: false);

        Assert.Equal(["personal.orb"], pPlan.Select(s => s.Key).ToArray());
        Assert.Equal(["guild.orb"], gPlan.Select(s => s.Key).ToArray());
        Assert.Empty(badPlan);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.RegisterSlot(
                "BadKind",
                new CustomStashTabSlotDeclaration("bad", "Bad"),
                new CustomStashTabOptions("BadKind", StashKind: (StashKind)2)));
    }

    [Fact]
    public void Planner_RejectsExtremeFloatOptions_AndBackdropClampsExtremeCoords()
    {
        var valid = new[] { new CustomStashTabSlotDeclaration("k1", "Item1") };
        var opts = new CustomStashTabOptions("Test");

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(valid, 648f, 648f, false, opts with { CellSizePx = float.MaxValue }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(valid, 648f, 648f, false, opts with { PaddingPx = float.MaxValue }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CustomStashTabLayoutPlanner.Plan(valid, 648f, 648f, false, opts with { GroupGapPx = 16385f }));

        var extremeSlots = new[]
        {
            new CustomStashTabSlotLayout("orb.max", "Orb", "G", 0, 0, 0, 1, 1, 1e30f, -1e30f, 1e30f),
        };
        byte[] rgba = CustomStashTabLayoutPlanner.RenderBackdropRgba32(64, 64, extremeSlots, drawSlotSockets: true);
        Assert.Equal(64 * 64 * 4, rgba.Length);
    }

    [Fact]
    public async Task Service_RetriesAfterTransientNullTabMatch()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        var page = new CustomStashTabPageInfo(
            0x9001, 0xA001, 1, StashKind.Personal, 77, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);
        using var reg = service.RegisterSlot("LateTab", new CustomStashTabSlotDeclaration("l0", "LateOrb"));

        // First sync sees empty GetStashTabs -> must NOT permanently cache null match.
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));

        // Now populate tabs and wait past the 500 ms transient retry backoff.
        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "LateTab", Color: 0xFFFFFFFFu),
        ]);
        await Task.Delay(550);
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out var slots));
        Assert.Single(slots);
    }

    [Fact]
    public void Service_NullMatchBackoffIsPerPage_DoesNotSuppressValidTabSwitch()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(2, 3, StashTabType.Normal, "ValidTab", Color: 0xFFFFFFFFu),
        ]);
        using var reg = service.RegisterSlot("ValidTab", new CustomStashTabSlotDeclaration("v0", "ValidOrb"));

        // Tab index 1 has no GetStashTabs entry -> enters per-page backoff.
        var missingPage = new CustomStashTabPageInfo(
            0xB001, 0xC001, 1, StashKind.Personal, 80, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(missingPage);
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(missingPage.PageHandle, out _, out _));

        // Immediately switching to valid tab index 2 must apply on the very next call.
        var validPage = missingPage with { TabIndex = 2, InventoryId = 81 };
        bridge.SetSimulatedActiveCustomStashPage(validPage);
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(validPage.PageHandle, out _, out var slots));
        Assert.Single(slots);
    }

    [Fact]
    public void Service_RequeuesPendingClearOnErrInvalidArg_AndClearsCustomBackdropTab()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "CustomBg", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0xD001, 0xE001, 1, StashKind.Personal, 90, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        // BackdropVfsPath-only tab has zero generated _pageOverlays entries.
        var reg = service.RegisterSlot(
            "CustomBg",
            new CustomStashTabSlotDeclaration("c0", "Orb0"),
            new CustomStashTabOptions("CustomBg", BackdropVfsPath: "Art/Custom/Static.dds"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));
        Assert.Empty(files.Files);

        // Unregister queues clear via _pageTabKeys even with zero overlays.
        reg.Dispose();
        bridge.SetSimulatedCustomStashClearResult(NmStatus.ErrInvalidArg);
        service.SyncActiveTab();
        // Clear failed with ErrInvalidArg (off-thread) -> layout must remain pending, NOT dropped.
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));

        bridge.SetSimulatedCustomStashClearResult(NmStatus.Ok);
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));
    }

    [Fact]
    public void Service_RequeuesTransientClearErrors_AndPreservesOverlaysOnNonCustomTab()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(0, 1, StashTabType.Normal, "PlainTab", Color: 0xFFFFFFFFu),
            new StashTabInfo(1, 2, StashTabType.Normal, "CustomTab", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0xF001, 0x10001, 1, StashKind.Personal, 100, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        using var reg = service.RegisterSlot("CustomTab", new CustomStashTabSlotDeclaration("k0", "Orb0"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out string? bp, out _));
        Assert.True(files.Files.ContainsKey(bp!));

        // Switch to non-custom tab while ClearCustomStashLayout returns ErrGameException -> keep overlays & enqueue.
        bridge.SetSimulatedActiveCustomStashPage(page with { TabIndex = 0, IsCustom = true });
        bridge.SetSimulatedCustomStashClearResult(NmStatus.ErrGameException);
        service.SyncActiveTab();
        Assert.True(files.Files.ContainsKey(bp!));
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));

        // Switch away to another tab before retrying -> queued _pendingClearPages must still clear old page!
        var otherPage = new CustomStashTabPageInfo(
            0xF002, 0x10002, 0, StashKind.Personal, 101, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(otherPage);
        bridge.SetSimulatedCustomStashClearResult(NmStatus.Ok);
        service.SyncActiveTab();
        Assert.False(files.Files.ContainsKey(bp!));
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));
    }

    [Fact]
    public void Service_NullMatchKeyIncludesInventoryId_NoBackoffBleedOnAddressReuse()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        var page = new CustomStashTabPageInfo(
            0xF101, 0x10101, 1, StashKind.Personal, 110, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);
        using var reg = service.RegisterSlot("ReusedTab", new CustomStashTabSlotDeclaration("r0", "Orb0"));

        // Inventory 110 sees empty GetStashTabs -> enters backoff.
        service.SyncActiveTab();
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));

        // Same PageHandle/TabIndex reused for Inventory 111 with populated tabs -> must apply immediately.
        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "ReusedTab", Color: 0xFFFFFFFFu),
        ]);
        bridge.SetSimulatedActiveCustomStashPage(page with { InventoryId = 111 });
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out var slots));
        Assert.Single(slots);
    }

    [Fact]
    public async Task Service_ClearAllClearsPendingPages_AndNonCustomBranchRespectsClearBackoff()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(0, 1, StashTabType.Normal, "PlainTab", Color: 0xFFFFFFFFu),
            new StashTabInfo(1, 2, StashTabType.Normal, "TabA", Color: 0xFFFFFFFFu),
            new StashTabInfo(2, 3, StashTabType.Normal, "TabB", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0xF201, 0x10201, 1, StashKind.Personal, 120, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        var regA = service.RegisterSlot("TabA", new CustomStashTabSlotDeclaration("a0", "OrbA"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));

        // Transiently fail clear on non-custom switch -> enters _pendingClearPages & backoff.
        bridge.SetSimulatedActiveCustomStashPage(page with { TabIndex = 0, IsCustom = true });
        bridge.SetSimulatedCustomStashClearResult(NmStatus.ErrGameException);
        service.SyncActiveTab(); // attempt 0 -> 1 (immediate next retry allowed)
        int callsAfter1 = bridge.SimulatedCustomStashClearCalls;
        service.SyncActiveTab(); // attempt 1 -> 2 (backoff 0.5s, must NOT double-call on same tick!)
        Assert.Equal(callsAfter1 + 1, bridge.SimulatedCustomStashClearCalls);

        int callsAfter2 = bridge.SimulatedCustomStashClearCalls;
        service.SyncActiveTab(); // inside 0.5s backoff -> skipped completely
        Assert.Equal(callsAfter2, bridge.SimulatedCustomStashClearCalls);

        // Now unregister TabA (triggers _pendingClearAll) and register TabB on same page handle.
        regA.Dispose();
        using var regB = service.RegisterSlot("TabB", new CustomStashTabSlotDeclaration("b0", "OrbB"));
        bridge.SetSimulatedActiveCustomStashPage(page with { TabIndex = 2, InventoryId = 121 });
        bridge.SetSimulatedCustomStashClearResult(NmStatus.Ok);
        service.SyncActiveTab(); // clearAll succeeds, clears _pendingClearPages, applies TabB
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out string? bpB, out var bSlots));
        Assert.Single(bSlots);
        Assert.True(files.Files.ContainsKey(bpB!));

        // Wait past the 0.5s backoff window so any stale _pendingClearPages entry would fire.
        int callsAfterClearAll = bridge.SimulatedCustomStashClearCalls;
        await Task.Delay(550);
        service.SyncActiveTab();
        Assert.Equal(callsAfterClearAll, bridge.SimulatedCustomStashClearCalls);
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out var bSlots2));
        Assert.Single(bSlots2);
        Assert.True(files.Files.ContainsKey(bpB!));
    }

    [Fact]
    public void Service_ClearPagesAttemptZeroErrGameException_DoesNotDoubleClearSameTick()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "TabA", Color: 0xFFFFFFFFu),
            new StashTabInfo(2, 3, StashTabType.Normal, "TabB", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0xF301, 0x10301, 1, StashKind.Personal, 130, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        var regA = service.RegisterSlot("TabA", new CustomStashTabSlotDeclaration("a0", "OrbA"));
        using var regB = service.RegisterSlot("TabB", new CustomStashTabSlotDeclaration("b0", "OrbB"));
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out _));

        // Unregister TabA while TabB stays registered -> queues page (attempts == 0) in _pendingClearPages.
        regA.Dispose();
        bridge.SetSimulatedCustomStashClearResult(NmStatus.ErrGameException);
        int clearsBefore = bridge.SimulatedCustomStashClearCalls;
        service.SyncActiveTab();
        // Must invoke ClearCustomStashLayout exactly ONCE on tick 1 (no same-tick double-clear).
        Assert.Equal(clearsBefore + 1, bridge.SimulatedCustomStashClearCalls);
    }

    [Fact]
    public async Task Service_PendingClearAllUnderBackoff_BlocksNewLayoutUntilDrained()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(1, 2, StashTabType.Normal, "TabA", Color: 0xFFFFFFFFu),
            new StashTabInfo(2, 3, StashTabType.Normal, "TabB", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0xF401, 0x10401, 1, StashKind.Personal, 140, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        var regA = service.RegisterSlot("TabA", new CustomStashTabSlotDeclaration("a0", "OrbA"));
        service.SyncActiveTab();

        // Trigger _pendingClearAll and fail twice -> enters 0.5s backoff.
        regA.Dispose();
        bridge.SetSimulatedCustomStashClearResult(NmStatus.ErrGameException);
        service.SyncActiveTab(); // attempt 0 -> 1
        service.SyncActiveTab(); // attempt 1 -> 2 (0.5s backoff)

        // Register TabB while _pendingClearAll is backed off -> must NOT apply before clearAll drains.
        using var regB = service.RegisterSlot("TabB", new CustomStashTabSlotDeclaration("b0", "OrbB"));
        bridge.SetSimulatedActiveCustomStashPage(page with { TabIndex = 2, InventoryId = 141 });
        int appliesBefore = bridge.SimulatedCustomStashApplyCalls;
        service.SyncActiveTab();
        Assert.Equal(appliesBefore, bridge.SimulatedCustomStashApplyCalls);

        // Once backoff expires and ClearCustomStashLayout succeeds, clearAll drains and TabB applies.
        bridge.SetSimulatedCustomStashClearResult(NmStatus.Ok);
        await Task.Delay(550);
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out var bSlots));
        Assert.Single(bSlots);
    }

    [Fact]
    public async Task Service_NormalApplyClearsStalePendingPage_DoesNotWipeLiveTabAfterBackoff()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(0, 1, StashTabType.Normal, "PlainTab", Color: 0xFFFFFFFFu),
            new StashTabInfo(1, 2, StashTabType.Normal, "TabA", Color: 0xFFFFFFFFu),
            new StashTabInfo(2, 3, StashTabType.Normal, "TabB", Color: 0xFFFFFFFFu),
        ]);
        var page = new CustomStashTabPageInfo(
            0xF501, 0x10501, 1, StashKind.Personal, 150, false, false, 0, 648f, 648f);
        bridge.SetSimulatedActiveCustomStashPage(page);

        using var regA = service.RegisterSlot("TabA", new CustomStashTabSlotDeclaration("a0", "OrbA"));
        using var regB = service.RegisterSlot("TabB", new CustomStashTabSlotDeclaration("b0", "OrbB"));
        service.SyncActiveTab();

        // Fail clearing on PlainTab twice -> page enters 0.5s backoff in _pendingClearPages.
        bridge.SetSimulatedActiveCustomStashPage(page with { TabIndex = 0, IsCustom = true });
        bridge.SetSimulatedCustomStashClearResult(NmStatus.ErrGameException);
        service.SyncActiveTab();
        service.SyncActiveTab();

        // Switch to TabB inside the 0.5s backoff -> ApplyCustomStashLayout clears stale pending entry.
        bridge.SetSimulatedActiveCustomStashPage(page with { TabIndex = 2, InventoryId = 151 });
        bridge.SetSimulatedCustomStashClearResult(NmStatus.Ok);
        service.SyncActiveTab();
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out string? bpB, out var bSlots));
        Assert.Single(bSlots);

        // Wait past 0.5s backoff -> TabB must NOT be wiped by a stale _pendingClearPages entry.
        int clearsAfterApply = bridge.SimulatedCustomStashClearCalls;
        await Task.Delay(550);
        service.SyncActiveTab();
        Assert.Equal(clearsAfterApply, bridge.SimulatedCustomStashClearCalls);
        Assert.True(bridge.TryGetSimulatedCustomStashLayout(page.PageHandle, out _, out var bSlots2));
        Assert.Single(bSlots2);
        Assert.True(files.Files.ContainsKey(bpB!));
    }
}
