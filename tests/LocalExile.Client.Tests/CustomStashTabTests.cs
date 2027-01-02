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

        public IDisposable RegisterDirectory(string rootDirectory, int priority = 0) => Noop();
        public IDisposable RegisterVirtualTextFile(string virtualPath, string text, int priority = 100) => Noop();
        public IDisposable RegisterBundle(string bundlePath, string manifestPath, int priority = -10) => Noop();
        public bool Exists(string virtualPath) => Files.ContainsKey(virtualPath);
        public byte[]? ReadAllBytes(string virtualPath) => Files.TryGetValue(virtualPath, out byte[]? b) ? b : null;
        public string? ReadAllText(string virtualPath) => null;
        public void Invalidate(string virtualPath) { }
        public IReadOnlyList<FileOverlayEntry> GetRegisteredOverlays() => [];

        public IDisposable RegisterVirtualFile(string virtualPath, ReadOnlyMemory<byte> rawBytes, int priority = 100)
        {
            Files[virtualPath] = rawBytes.ToArray();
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
    public void Planner_OrdersDeterministicallyByGroupOrderKey_AndAssignsUniqueCells()
    {
        var decls = new[]
        {
            new CustomStashTabSlotDeclaration("modB.orb2", "OrbB2", Group: "Secondary", Order: 2),
            new CustomStashTabSlotDeclaration("modA.orb1", "OrbA1", Group: "Primary", Order: 1),
            new CustomStashTabSlotDeclaration("modB.orb1", "OrbB1", Group: "Primary", Order: 1),
            new CustomStashTabSlotDeclaration("modA.orb0", "OrbA0", Group: "Primary", Order: 0),
        };

        var plan = CustomStashTabLayoutPlanner.Plan(decls, 648f, 648f, isQuad: false, new CustomStashTabOptions("Anima Orbs"));

        Assert.Equal(["modA.orb0", "modA.orb1", "modB.orb1", "modB.orb2"], plan.Select(p => p.Key).ToArray());
        Assert.Equal(4, plan.Select(p => (p.Col, p.Row)).Distinct().Count());
        Assert.All(plan, p =>
        {
            Assert.InRange(p.Col, 0, 11);
            Assert.InRange(p.Row, 0, 11);
            Assert.True(p.X >= 0f && p.Y >= 0f && p.CellSizePx > 0f);
        });
        // Secondary group sits strictly below Primary group.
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

        // Fits cleanly on a 24x24 Quad tab.
        var quadPlan = CustomStashTabLayoutPlanner.Plan(decls, 648f, 648f, isQuad: true, new CustomStashTabOptions("Quad"));
        Assert.Equal(145, quadPlan.Count);
        Assert.Equal(145, quadPlan.Select(p => (p.Col, p.Row)).Distinct().Count());
    }

    [Fact]
    public void RenderBackdrop_ProducesRecessedDarkSockets_AndValidPoeDds()
    {
        var slots = new[]
        {
            new CustomStashTabSlotLayout("orb.0", "Orb0", "Core", 0, 0, 0, 1, 1, 100f, 100f, 50f),
        };
        byte[] rgba = CustomStashTabLayoutPlanner.RenderBackdropRgba32(256, 256, slots, drawSlotSockets: true);
        Assert.Equal(256 * 256 * 4, rgba.Length);

        // Interior of socket (125, 125) should be strictly darker than open stone (20, 20).
        int sockIdx = ((125 * 256) + 125) * 4;
        int stoneIdx = ((20 * 256) + 20) * 4;
        Assert.True(rgba[sockIdx + 1] < rgba[stoneIdx + 1]);

        CustomStashTabLayoutPlanner.EncodeBackdropDds(rgba, 256, 256, out byte[] dds, out byte[] header);
        Assert.NotEmpty(dds);
        Assert.NotEmpty(header);
    }

    [Fact]
    public void Service_AppliesIdempotently_RevertsOnTabSwitch_AndCleansUpOnDispose()
    {
        using var bridge = new SimulatedNativeBridge();
        var files = new FakeFileOverlayService();
        using var service = new CustomStashTabService(bridge, files);

        bridge.SetSimulatedStashTabs(StashMode.Personal,
        [
            new StashTabInfo(0, 1, StashTabType.Currency, "Main", Color: 0xFFFFFFFFu),
            new StashTabInfo(1, 2, StashTabType.Normal, "Anima Orbs", Color: 0xFFFFFFFFu),
        ]);

        var page1 = new CustomStashTabPageInfo(0x1001, 0x2001, TabIndex: 1, StashKind.Personal, InventoryId: 42, IsQuad: false, IsCustom: false, ActiveSlots: 0, PageWidth: 648f, PageHeight: 648f);
        bridge.SetSimulatedActiveCustomStashPage(page1);

        var decls = Enumerable.Range(0, 10)
            .Select(i => new CustomStashTabSlotDeclaration($"anima.orb.{i}", $"Metadata/Items/Currency/AnimaOrb{i}", Group: "Beasts", Order: i))
            .ToList();

        using (var reg = service.RegisterSlots("Anima Orbs", decls))
        {
            service.SyncActiveTab();
            Assert.True(bridge.TryGetSimulatedCustomStashLayout(page1.PageHandle, out string? backdropPath, out var appliedSlots));
            Assert.Equal(10, appliedSlots.Count);
            Assert.NotNull(backdropPath);
            Assert.True(files.Files.ContainsKey(backdropPath!));
            Assert.True(files.Files.ContainsKey(backdropPath + ".header"));

            // Second sync is a no-op (keeps exact same virtual overlay registrations).
            int prevDisposed = files.DisposedHandles;
            service.SyncActiveTab();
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
        }

        // Disposing the registration clears the applied layout and removes virtual DDS files.
        Assert.False(bridge.TryGetSimulatedCustomStashLayout(page1.PageHandle, out _, out _));
        Assert.Empty(files.Files);
    }
}
