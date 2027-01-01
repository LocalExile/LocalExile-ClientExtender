using System.Runtime.InteropServices;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Host.Tests;

public sealed class CrucibleForgeServiceTests : IDisposable
{
    private readonly SimulatedNativeBridge _bridge;
    private readonly CrucibleForgeService _service;
    private readonly List<string> _log = [];
    private readonly List<string> _calls = [];
    private readonly List<string> _picks = [];
    private readonly nint _rules;

    public CrucibleForgeServiceTests()
    {
        _bridge = new SimulatedNativeBridge(symbols: Symbols("3.29.3d.json"));
        _service = new CrucibleForgeService(_bridge, new GameThreadScheduler(_bridge), (_, _, message) =>
        {
            _log.Add(message);
            // A log sink may wait for another thread that uses the service, so the service holds no lock here.
            Assert.True(Task.Run(() => Subscribe().Dispose()).Wait(TimeSpan.FromSeconds(10)));
        });

        nint instance = Memory(0xd000);
        _rules = Ruleset(0x89);
        WriteVector(instance + 0xcfd8, Ruleset(0x2b), 0x10, _rules); // 0x10 is not readable
        _bridge.RegisterNativeStub(CrucibleForgeService.InstanceClient, _ => instance);
    }

    public void Dispose()
    {
        _service.Dispose();
        _bridge.Dispose();
    }

    [Theory]
    [InlineData("3.29.3d.json")]
    [InlineData("3.29.3c.json")]
    [InlineData("3.29.3c-328126.json")]
    public void EverySupportedBuildHasTheService(string file)
    {
        using var bridge = new SimulatedNativeBridge(symbols: Symbols(file));
        using var service = new CrucibleForgeService(bridge, new GameThreadScheduler(bridge), (_, _, _) => { });
        Assert.True(service.IsAvailable);
    }

    [Fact]
    public void WithoutTheAddressesItDoesNothing()
    {
        using var bridge = new SimulatedNativeBridge();
        using var service = new CrucibleForgeService(bridge, new GameThreadScheduler(bridge), (_, _, _) => { });

        Assert.False(service.IsAvailable);
        service.ShowItem(1, 2);
        service.Subscribe((_, _) => { }, (_, _) => { }).Dispose();
        Assert.Equal(0, bridge.ActiveHookCount);
    }

    [Fact]
    public void EachCallReachesEveryListener()
    {
        WriteVector(_rules + 0xb8, Listener("page"), 0); // the client nulls an entry it removes
        WriteVector(_rules + 0x20, Handle(Listener("tree")), 0x10);

        _service.ShowItem(1, 0x80000002);
        _service.ShowExperience(1234);
        _service.ShowExperience(-5);
        _service.ShowCompleted(3, 4);

        Assert.Equal(
        [
            "page 1 180000002", "tree 1 180000002",
            "page 4 4d2", "tree 4 4d2",
            "page 4 0", "tree 4 0",
            "page 6 300000004", "tree 6 300000004",
        ], _calls);
        Assert.True(_service.IsAvailable);
    }

    [Fact]
    public void AListenerRemovedByAnEarlierOneIsNotCalled()
    {
        nint second = Listener("second");
        nint first = Listener("first", () => WriteVector(_rules + 0xb8, second));
        nint gone = Listener("gone");
        WriteVector(_rules + 0xb8, first, gone, second);

        _service.ShowItem(1, 2);

        Assert.Equal(["first 1 100000002", "second 1 100000002"], _calls);
    }

    [Fact]
    public void WithoutTheRulesetNothingIsCalled()
    {
        WriteVector(_rules + 0xb8, Listener("page"));
        Marshal.WriteInt32(_rules + 8, 0x2b);
        _service.ShowItem(1, 2);

        _bridge.RegisterNativeStub(CrucibleForgeService.InstanceClient, _ => 0);
        _service.ShowItem(1, 2);

        Assert.Empty(_calls);
        Assert.True(_service.IsAvailable);
    }

    [Fact]
    public void AListenerIsNotCalledAfterAnEarlierOneEndsTheRuleset()
    {
        WriteVector(_rules + 0xb8, Listener("first", () => Marshal.WriteInt32(_rules + 8, 0x2b)), Listener("second"));

        _service.ShowItem(1, 2);

        Assert.Equal(["first 1 100000002"], _calls);
    }

    [Fact]
    public void AVectorWithImpossiblePointersIsNotRead()
    {
        WriteVector(_rules + 0xb8, Listener("page"), Listener("past the end"));
        nint begin = Marshal.ReadIntPtr(_rules + 0xb8);

        foreach ((nint from, nint to) in new[]
        {
            (begin, begin + 9), (begin, begin - 8), (begin, begin + 257 * 8),
            (begin, nint.MinValue), (nint.MinValue, 0x100),
        })
        {
            Marshal.WriteIntPtr(_rules + 0xb8, from);
            Marshal.WriteIntPtr(_rules + 0xc0, to);
            _service.ShowItem(1, 2);
        }

        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData(-2048, 0, 0)] // the size wraps past zero to 256 items
    [InlineData(-8, 8, 0)]
    [InlineData(-2048, -2040, 1)]
    public void AVectorThatEndsBeforeItBeginsIsEmpty(long begin, long end, int items)
    {
        nint vector = Memory(16);
        Marshal.WriteInt64(vector, begin);
        Marshal.WriteInt64(vector + 8, end);

        Assert.Equal(items, _service.ReadVector(vector, out _));
    }

    [Fact]
    public void AFailedCallTurnsTheServiceOff()
    {
        Subscribe();
        WriteVector(_rules + 0xb8, Listener("page", () => throw new InvalidOperationException("access violation")));

        _service.ShowItem(1, 2);
        _service.ShowItem(1, 2);

        Assert.Single(_calls);
        Assert.False(_service.IsAvailable);
        Assert.Contains("access violation", Assert.Single(_log));

        ClickWeapon(1, 2);
        Assert.Empty(_picks);
    }

    [Fact]
    public void ASubscriptionEndedDuringAClickIsNotCalled()
    {
        IDisposable? second = null;
        _service.Subscribe((_, _) => second!.Dispose(), (_, _) => { });
        second = Subscribe();

        ClickWeapon(1, 2);

        Assert.Empty(_picks);
    }

    [Fact]
    public void AHookThatStaysTurnsTheServiceOff()
    {
        IDisposable subscription = Subscribe();
        for (ulong hook = 0; _bridge.ActiveHookCount > 0; hook++)
        {
            _bridge.RemoveHook(hook); // the service's own removal now fails
        }

        subscription.Dispose();
        subscription.Dispose();
        Subscribe();
        _service.Dispose();

        Assert.False(_service.IsAvailable);
        Assert.Equal(0, _bridge.ActiveHookCount);
        Assert.Contains("not removed", Assert.Single(_log));
    }

    [Fact]
    public void TheHooksLastAsLongAsASubscription()
    {
        IDisposable first = Subscribe();
        IDisposable second = Subscribe();
        Assert.Equal(3, _bridge.ActiveHookCount);

        first.Dispose();
        first.Dispose();
        Assert.Equal(3, _bridge.ActiveHookCount);
        ClickWeapon(1, 2);
        Assert.Equal(["item 1 2"], _picks);

        second.Dispose();
        Assert.Equal(0, _bridge.ActiveHookCount);

        Subscribe();
        _service.Dispose();
        Assert.Equal(0, _bridge.ActiveHookCount);
        Assert.False(_service.IsAvailable);
    }

    [Fact]
    public void ItemClicksAreReported()
    {
        Subscribe();
        ClickWeapon(1, 2);
        ClickWeapon(1, 0);
        ClickWeapon(0, 2);
        ClickBack(visible: false);
        ClickBack(visible: true);

        Assert.Equal(["item 1 2", "item 0 0"], _picks);
    }

    [Theory]
    [InlineData(2, 3, 1, true)]
    [InlineData(3, 3, 3, true)]
    [InlineData(5, 4, 0, true)]
    [InlineData(1, 3, 1, false)]  // out of reach
    [InlineData(4, 3, 1, false)]
    [InlineData(6, 3, 1, false)]  // allocated: the client's own Orb of Scouring dialog
    [InlineData(2, 1, 0, false)]  // the column has an allocated node
    [InlineData(2, 3, 4, false)]  // no such row
    [InlineData(2, 5, 0, false)]  // no such column
    [InlineData(2, -1, 0, false)]
    [InlineData(2, 3, 1, false, 0)]
    [InlineData(2, 3, 1, false, 1, 0)]
    [InlineData(2, 3, 1, false, 1, 1, long.MinValue)] // no such end of the columns
    public void OnlyAChoosableNodeIsReported(
        byte state, int column, int row, bool reported, byte interactive = 1, byte revealed = 1, long columnsEnd = 0)
    {
        Subscribe();
        nint tree = Memory(0x800);
        nint node = Memory(0x300);
        nint columns = Memory(5 * 8);
        Marshal.WriteByte(columns + 1 * 8 + 4, 1);
        Marshal.WriteIntPtr(tree + 0x6c0, columns);
        Marshal.WriteIntPtr(tree + 0x6c8, columnsEnd == 0 ? columns + 5 * 8 : (nint)columnsEnd);
        Marshal.WriteByte(tree + 0x2b5, interactive);
        Marshal.WriteByte(tree + 0x780, revealed);
        Marshal.WriteByte(node + 0x2ec, state);
        Marshal.WriteInt32(node + 0x2b0, column);
        Marshal.WriteInt32(node + 0x2b4, row);

        Click(CrucibleForgeService.NodePressed, tree, node);

        Assert.Equal(reported ? [$"node {column} {row}"] : Array.Empty<string>(), _picks);
    }

    [Fact]
    public async Task TheHostEndsTheSubscriptionOfAnUnloadedMod()
    {
        using var host = new ClientHostRuntime(_bridge);
        host.Start();
        int before = _bridge.ActiveHookCount;
        LoadedClientMod mod = host.Loader.LoadInProcessMod(
            new ClientModManifest("forgemod", "Forge mod", "1.0.0"), new ForgeMod(_picks));
        Assert.Equal(before + 3, _bridge.ActiveHookCount);

        ClickWeapon(1, 2); // the first handler throws, which the host keeps from the game
        Assert.Equal(["item 1 2"], _picks);

        await host.Loader.UnloadModAsync(mod.Manifest.Id);
        Assert.Equal(before, _bridge.ActiveHookCount);
    }

    [Fact]
    public async Task OnlyLiveSubscriptionsOfALoadedModAreTracked()
    {
        using var host = new ClientHostRuntime(_bridge);
        host.Start();
        LoadedClientMod mod = host.Loader.LoadInProcessMod(
            new ClientModManifest("forgemod", "Forge mod", "1.0.0"), new ForgeMod(_picks));
        var inner = new CountingForgeService(_service);
        var scoped = new ScopedGameServices.TrackedCrucibleForgeService(inner, host.Loader, mod);
        int before = mod.TrackedDisposables.Count;

        IDisposable handle = scoped.Subscribe((_, _) => { }, (_, _) => { });
        Assert.Equal(before + 1, mod.TrackedDisposables.Count);
        handle.Dispose();
        handle.Dispose();
        Assert.Equal(before, mod.TrackedDisposables.Count);

        _service.Dispose();
        scoped.Subscribe((_, _) => { }, (_, _) => { }); // the service is off
        Assert.Equal(before, mod.TrackedDisposables.Count);
        Assert.Equal(2, inner.Subscriptions);

        await host.Loader.UnloadModAsync(mod.Manifest.Id);
        scoped.Subscribe((_, _) => { }, (_, _) => { }); // a late call of the unloaded mod
        Assert.Equal(2, inner.Subscriptions);
        Assert.Empty(mod.TrackedDisposables);
    }

    private sealed class CountingForgeService(ICrucibleForgeService inner) : ICrucibleForgeService
    {
        public int Subscriptions { get; private set; }
        public bool IsAvailable => inner.IsAvailable;

        public IDisposable Subscribe(Action<uint, uint> itemPicked, Action<int, int> nodePicked)
        {
            Subscriptions++;
            return inner.Subscribe(itemPicked, nodePicked);
        }

        public void ShowItem(uint inventoryId, uint itemId) { }
        public void ShowExperience(int experience) { }
        public void ShowCompleted(uint inventoryId, uint itemId) { }
    }

    private sealed class ForgeMod(List<string> picks) : IClientMod
    {
        public void Load(IClientContext context)
        {
            context.Game.CrucibleForge.Subscribe((_, _) => throw new InvalidOperationException("mod"), (_, _) => { });
            context.Game.CrucibleForge.Subscribe(
                (inventoryId, itemId) => picks.Add($"item {inventoryId} {itemId}"), (_, _) => { });
        }
    }

    private IDisposable Subscribe() => _service.Subscribe(
        (inventoryId, itemId) => _picks.Add($"item {inventoryId} {itemId}"),
        (column, row) => _picks.Add($"node {column} {row}"));

    private void ClickWeapon(int inventoryId, int itemId)
    {
        nint slot = Memory(0x670);
        Marshal.WriteInt32(slot + 0x668, inventoryId);
        Marshal.WriteInt32(slot + 0x66c, itemId);
        Click(CrucibleForgeService.WeaponClicked, Memory(8), slot);
    }

    private void ClickBack(bool visible)
    {
        nint page = Memory(0x2f0);
        nint button = Memory(0x1f0);
        Marshal.WriteInt32(button + 0x1e8, visible ? 1 << 11 : ~(1 << 11));
        Marshal.WriteIntPtr(page + 0x2e8, button);
        Click(CrucibleForgeService.BackClicked, page, 0);
    }

    private void Click(string handler, nint self, nint argument)
    {
        Assert.True(_bridge.ResolveSymbol(handler, out _, out nint address));
        var call = new HookContext(address);
        call.Args[0] = (ulong)self;
        call.Args[1] = (ulong)argument;
        _bridge.SimulateHookChainCall(address, call);
        Assert.False(call.SkipOriginal);
    }

    private nint Ruleset(int id)
    {
        nint ruleset = Memory(0x200);
        Marshal.WriteInt32(ruleset + 8, id);
        return ruleset;
    }

    private nint Listener(string name, Action? body = null)
    {
        nint listener = Memory(8);
        nint vtable = Memory(8 * 8);
        Marshal.WriteIntPtr(listener, vtable);
        for (int slot = 0; slot < 8; slot++)
        {
            int called = slot;
            nint method = Memory(8);
            Marshal.WriteIntPtr(vtable + slot * 8, method);
            _bridge.RegisterNativeExStub(method, (args, _) =>
            {
                Assert.Equal((ulong)listener, args[0].RawBits);
                Assert.Equal((ulong)_rules, args[1].RawBits);
                _calls.Add($"{name} {called} {args[2].RawBits:x}");
                body?.Invoke();
                return default;
            });
        }

        return listener;
    }

    private nint Handle(nint listener)
    {
        nint handle = Memory(8);
        Marshal.WriteIntPtr(handle, listener);
        return handle;
    }

    private void WriteVector(nint address, params nint[] items)
    {
        nint buffer = Memory(items.Length * 8);
        Marshal.Copy(items, 0, buffer, items.Length);
        Marshal.WriteIntPtr(address, buffer);
        Marshal.WriteIntPtr(address + 8, buffer + items.Length * 8);
    }

    private nint Memory(int size) => _bridge.AllocateSimulatedMemory(size);

    private static IReadOnlyList<AddressEntry> Symbols(string file) =>
        [.. JsonAddressLibrary.LoadFromFile(AddressFile(file), unchecked((nint)0x140000000)).Entries];

    private static string AddressFile(string name)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "data", "addresses", name)))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return Path.Combine(directory ?? throw new FileNotFoundException(name), "data", "addresses", name);
    }
}
