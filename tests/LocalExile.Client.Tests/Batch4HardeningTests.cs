using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.Sdk.Raw;
using LocalExile.Client.ServerBridge;
using LocalExile.Client.ServerBridge.Lite;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class Batch4HardeningTests
{
    private sealed class CapturingRawMemory : IRawMemory
    {
        private nint _nextAddr = 0x10000;
        public List<(nint Ptr, nuint Alignment)> Freed { get; } = [];

        public nint GetAddress(string symbolName) => nint.Zero;
        public T Read<T>(nint address) where T : unmanaged => default;
        public bool TryRead<T>(nint address, out T value) where T : unmanaged { value = default; return false; }
        public void Write<T>(nint address, T value) where T : unmanaged { }
        public byte[] ReadBytes(nint address, int count) => [];
        public void WriteBytes(nint address, ReadOnlySpan<byte> data) { }
        public nint Call(string symbolName, params nint[] args) => nint.Zero;
        public NativeCallResult CallEx(
            string symbolName, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false) => default;
        public NativeCallResult CallEx(
            nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false) => default;

        public nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = 0x0500)
        {
            nint ptr = _nextAddr;
            _nextAddr += 0x100;
            return ptr;
        }

        public void GameFree(nint ptr, nuint alignment = 16) => Freed.Add((ptr, alignment));

        public IDisposable InstallHookAt(
            nint address, string? expectedBytesHex, nint detourTarget, out nint originalTrampoline)
        {
            originalTrampoline = nint.Zero;
            return NoopDisposable.Instance;
        }
        public IDisposable InstallHookAt(
            nint address, string? expectedBytesHex, nint detourTarget, HookOriginal original) =>
            NoopDisposable.Instance;
        public IDisposable InstallHook(
            string symbolName, nint detourTarget, out nint originalTrampoline,
            HookType type = HookType.InlineDetour)
        {
            originalTrampoline = nint.Zero;
            return NoopDisposable.Instance;
        }
        public IDisposable InstallHook(
            string symbolName, nint detourTarget, out nint originalTrampoline, HookType type, uint vtableSlot)
        {
            originalTrampoline = nint.Zero;
            return NoopDisposable.Instance;
        }
        public IDisposable InstallVtableHook(
            nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalTrampoline)
        {
            originalTrampoline = nint.Zero;
            return NoopDisposable.Instance;
        }
        public IDisposable InstallHookChain(
            string symbolName, HookPhase phase, Action<HookContext> callback, int priority = 0) =>
            NoopDisposable.Instance;
        public IDisposable InstallHookChain(
            nint address, string? expectedBytesHex, HookPhase phase, Action<HookContext> callback, int priority = 0) =>
            NoopDisposable.Instance;
        public IDisposable InstallVtableHookChain(
            nint vtableAddress, uint slotIndex, HookPhase phase, Action<HookContext> callback, int priority = 0) =>
            NoopDisposable.Instance;

        private sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class Batch4TestMod(Action<IClientContext> onLoad) : IClientMod
    {
        public void Load(IClientContext context) => onLoad(context);
    }

    private sealed class CyclicNode
    {
        public CyclicNode? Next { get; set; }
    }

    [Fact]
    public void ScopedRawMemory_TracksAllocFreesOnDisposeAndRejectsForeignFree()
    {
        var inner = new CapturingRawMemory();
        var tracked = new List<IDisposable>();
        var scoped = new ScopedRawMemory(inner, tracked.Add);

        nint a1 = scoped.GameAlloc(64, 32);
        nint a2 = scoped.GameAlloc(128, 16);
        scoped.GameFree(nint.Zero); // no-op
        Assert.Throws<InvalidOperationException>(() => scoped.GameFree(0xDEAD));
        scoped.GameFree(a1, 32);
        Assert.Single(inner.Freed);
        Assert.Equal((a1, (nuint)32), inner.Freed[0]);

        // Unfreed allocation is freed when disposed on unload.
        scoped.Dispose();
        Assert.Equal(2, inner.Freed.Count);
        Assert.Equal((a2, (nuint)16), inner.Freed[1]);
    }

    [Fact]
    public async Task ModUnload_RevertsStats_DetachesModRegistry_AndClearsDatLanguageOverride()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        host.Stats.SetLocalStat("test_named", 10);
        host.Stats.SetLocalStat(77u, 12, 20);

        int loadedEvents = 0;
        var mod = new Batch4TestMod(ctx =>
        {
            ctx.Game.Stats.SetLocalStat("test_named", 99);
            ctx.Game.Stats.SetLocalStat(77u, 12, 88);
            ctx.Game.Mods.ModLoaded += _ => loadedEvents++;
            ctx.Game.DatTables.SetLanguageOverride("Korean");
        });

        host.Loader.LoadInProcessMod(new ClientModManifest("b4-mod", "B4", "1.0.0"), mod);
        Assert.Equal(99, host.Stats.GetStat("test_named"));
        Assert.Equal(88, host.Stats.ReadStat(77u, 12));
        Assert.Equal("Korean", host.DatTables.ActiveLanguage);

        await host.Loader.UnloadModAsync("b4-mod");
        Assert.Equal(10, host.Stats.GetStat("test_named"));
        Assert.Equal(20, host.Stats.ReadStat(77u, 12));
        Assert.Equal("English", host.DatTables.ActiveLanguage);

        // Loading another mod must NOT invoke the unloaded mod's ModLoaded handler.
        int before = loadedEvents;
        host.Loader.LoadInProcessMod(new ClientModManifest("b4-mod2", "B4-2", "1.0.0"), new Batch4TestMod(_ => { }));
        Assert.Equal(before, loadedEvents);
    }

    [Fact]
    public void ModEventBus_RecursionGuardStopsReentrantPublishCleanly()
    {
        var bus = new ModEventBus();
        int count = 0;
        using IDisposable sub = bus.SubscribeJson("loop", _ =>
        {
            count++;
            bus.PublishJson("loop", "{}");
        });

        bus.PublishJson("loop", "{}");
        Assert.Equal(16, count);
    }

    [Fact]
    public void ScreensService_SanitizeControlId_AppendsHashOnTruncation()
    {
        MethodInfo mi = typeof(ScreensService).GetMethod(
            "SanitizeControlId", BindingFlags.Static | BindingFlags.NonPublic)!;
        string prefix = new('a', 48);
        string id1 = (string)mi.Invoke(null, [prefix + "_alpha"])!;
        string id2 = (string)mi.Invoke(null, [prefix + "_beta"])!;
        Assert.NotEqual(id1, id2);
        Assert.Equal(48, id1.Length);
        Assert.Equal(48, id2.Length);
    }

    [Fact]
    public unsafe void NativeShimBridge_BuildNativeWorldQuery_TrimsOnUtf8CodepointBoundary()
    {
        MethodInfo mi = typeof(NativeShimBridge).GetMethod(
            "BuildNativeWorldQuery", BindingFlags.Static | BindingFlags.NonPublic)!;
        // 126 ASCII bytes + 3-byte euro sign '€' = 129 bytes; must trim to 126 bytes (never splitting '€').
        string prefix = new string('a', 126) + "€";
        var query = new WorldEntityQuery(MetadataPrefix: prefix);
        var native = (NmWorldEntityQuery)mi.Invoke(null, [query])!;
        int len = 0;
        while (len < 128 && native.MetadataPrefix[len] != 0) len++;
        Assert.Equal(126, len);
        byte[] bytes = new byte[len];
        for (int i = 0; i < len; i++) bytes[i] = native.MetadataPrefix[i];
        Assert.Equal(new string('a', 126), Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void UiRichTextWidget_DisposeClearsEntriesAndInteractions()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Batch4/Rich.ui", """
            begin Frame
                id = rich_win;
                size = 300, 100;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Batch4/Rich.ui", "rich_win");
        IUiRichTextWidget rich = host.Ui.CreateRichText(win, new UiRichTextOptions { Width = 280f }, "rich_test");
        rich.SetRuns(new UiTextRun("Clickable") { OnClick = () => { } });
        rich.Dispose();

        FieldInfo entriesField = rich.GetType().GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var entries = (System.Collections.ICollection)entriesField.GetValue(rich)!;
        Assert.Empty(entries);
    }

    [Fact]
    public void LiteJsonCodec_RejectsCyclicGraphWithInvalidOperationException()
    {
        var node = new CyclicNode();
        node.Next = node;
        Assert.Throws<InvalidOperationException>(() => LiteJsonCodec.Serialize(node));
    }

    [Fact]
    public void ChunkReassemblers_UseRaisedDefaults()
    {
        Assert.Equal(64L * 1024 * 1024, EnvelopeChunkReassembler.DefaultMaxTotalBufferedBytes);
        Assert.Equal(128, ServerBridgeChunkReassembler.DefaultMaxPendingTransfers);
        Assert.Equal(128, LiteChunkReassembler.DefaultMaxPendingTransfers);

        var opts = new ClientBridgeOptions();
        Assert.Equal(128, opts.MaxPendingTransfers);
        Assert.Equal(ServerBridgeChunkReassembler.DefaultTransferTimeout, opts.TransferTimeout);
        var liteOpts = new LiteBridgeOptions { Channel = "test" };
        Assert.Equal(128, liteOpts.MaxPendingTransfers);
        Assert.Equal(LiteChunkReassembler.DefaultTransferTimeout, liteOpts.TransferTimeout);
    }

    [Fact]
    public void ServerBridgeChunkReassembler_EnforcesBoundsValidationDupExpiryAndAggregateCap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeChunkReassembler(maxReassembledBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeChunkReassembler(maxPendingTransfers: 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ServerBridgeChunkReassembler(transferTimeout: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ServerBridgeChunkReassembler(transferTimeout: TimeSpan.FromSeconds(-1)));

        byte[] badMeta = ServerBridgeChunkCodec.EncodeChunkFrame(1u, 0, totalChunks: 5, totalBytes: 4, [1]);
        Assert.False(ServerBridgeChunkCodec.TryDecodeChunkFrame(badMeta, out _));

        long nowTicks = TimeSpan.FromSeconds(100).Ticks;
        var dupReassembler = new ServerBridgeChunkReassembler(
            maxReassembledBytes: 1024,
            maxPendingTransfers: 4,
            transferTimeout: TimeSpan.FromSeconds(30),
            utcTicksProvider: () => nowTicks);
        byte[] first = ServerBridgeChunkCodec.EncodeChunkFrame(10u, 0, totalChunks: 2, totalBytes: 2, [1]);
        Assert.True(dupReassembler.TryFeedChunk(first, out byte[]? done1));
        Assert.Null(done1);

        nowTicks = TimeSpan.FromSeconds(120).Ticks;
        Assert.True(dupReassembler.TryFeedChunk(first, out byte[]? done2));
        Assert.Null(done2);

        nowTicks = TimeSpan.FromSeconds(131).Ticks;
        Assert.Equal(1, dupReassembler.PruneExpired());
        Assert.Equal(0, dupReassembler.PendingTransferCount);

        // Aggregate 64 MiB cap rejects a second 35 MiB incomplete transfer.
        const int partBytes = 35 * 1024 * 1024;
        var reassembler = new ServerBridgeChunkReassembler(
            maxReassembledBytes: 40 * 1024 * 1024,
            maxPendingTransfers: 4);
        byte[] big = new byte[partBytes];
        byte[] t1 = ServerBridgeChunkCodec.EncodeChunkFrame(20u, 0, totalChunks: 2, totalBytes: partBytes + 1, big);
        byte[] t2 = ServerBridgeChunkCodec.EncodeChunkFrame(21u, 0, totalChunks: 2, totalBytes: partBytes + 1, big);
        Assert.True(reassembler.TryFeedChunk(t1, out _));
        Assert.False(reassembler.TryFeedChunk(t2, out _));
        Assert.Equal(1, reassembler.PendingTransferCount);
    }

    [Fact]
    public void LiteChunkReassembler_EnforcesBoundsValidationAndAggregateCap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiteChunkReassembler(maxReassembledBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiteChunkReassembler(0, 10, TimeSpan.FromSeconds(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiteChunkReassembler(1024, 0, TimeSpan.FromSeconds(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiteChunkReassembler(1024, 10, TimeSpan.Zero));

        byte[] badMeta = ServerBridgeChunkCodec.EncodeChunkFrame(1u, 0, totalChunks: 5, totalBytes: 4, [1]);
        Assert.False(LiteWireCodec.TryDecodeChunkFrame(badMeta, 1024, out _, out _, out _, out _, out _));

        const int partBytes = 35 * 1024 * 1024;
        var reassembler = new LiteChunkReassembler(40 * 1024 * 1024, 4, TimeSpan.FromSeconds(30));
        byte[] big = new byte[partBytes];
        byte[] t1 = ServerBridgeChunkCodec.EncodeChunkFrame(30u, 0, totalChunks: 2, totalBytes: partBytes + 1, big);
        byte[] t2 = ServerBridgeChunkCodec.EncodeChunkFrame(31u, 0, totalChunks: 2, totalBytes: partBytes + 1, big);
        Assert.True(reassembler.TryFeedChunk(t1, out _));
        Assert.False(reassembler.TryFeedChunk(t2, out _));
        var transfers = (IDictionary)typeof(LiteChunkReassembler)
            .GetField("_transfers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reassembler)!;
        Assert.Single(transfers);
    }

    [Fact]
    public async Task ScopedRawMemory_ValidatesAlignmentUsesRecordedAlignmentAndRejectsPostDisposeAlloc()
    {
        var inner = new CapturingRawMemory();
        var tracked = new List<IDisposable>();
        var scoped = new ScopedRawMemory(inner, tracked.Add);

        Assert.Throws<ArgumentOutOfRangeException>(() => scoped.GameAlloc(16, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => scoped.GameAlloc(16, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => scoped.GameAlloc(16, 8192));

        nint ptr = scoped.GameAlloc(64, 64);
        scoped.GameFree(ptr, 16); // must free using recorded alignment (64)
        Assert.Single(inner.Freed);
        Assert.Equal((ptr, (nuint)64), inner.Freed[0]);

        scoped.Dispose();
        Assert.Throws<ObjectDisposedException>(() => scoped.GameAlloc(16, 16));

        // Direct dispose with zero prior allocations also blocks future allocations.
        var emptyScoped = new ScopedRawMemory(inner, _ => { });
        emptyScoped.Dispose();
        Assert.Throws<ObjectDisposedException>(() => emptyScoped.GameAlloc(16, 16));

        // Unloading a mod that never called GameAlloc must still dispose its ScopedRawMemory.
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        IRawMemory? savedRaw = null;
        var manifest = ClientModManifest.Parse(
            """{"id":"raw-unload","name":"Raw","version":"1.0.0","nativeClient":{"rawAccess":true}}""");
        host.Loader.LoadInProcessMod(manifest, new Batch4TestMod(ctx => savedRaw = ctx.Raw));
        Assert.NotNull(savedRaw);
        await host.Loader.UnloadModAsync("raw-unload");
        Assert.Throws<ObjectDisposedException>(() => savedRaw.GameAlloc(16, 16));
    }

    [Fact]
    public async Task ClientModLoader_ExecuteFaultIsolated_ReturnsFalseAfterUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();

        host.Loader.LoadInProcessMod(new ClientModManifest("exec-mod", "Exec", "1.0.0"), new Batch4TestMod(_ => { }));
        int runs = 0;
        Assert.True(host.Loader.ExecuteFaultIsolated("exec-mod", () => runs++));
        Assert.Equal(1, runs);

        await host.Loader.UnloadModAsync("exec-mod");
        Assert.False(host.Loader.ExecuteFaultIsolated("exec-mod", () => runs++));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task MultiMod_TrackedStatsAndDatLanguage_DoNotClobberOnUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        host.Stats.SetLocalStat(77u, 12, 20);

        host.Loader.LoadInProcessMod(new ClientModManifest("mod-a", "A", "1.0.0"), new Batch4TestMod(ctx =>
        {
            ctx.Game.Stats.SetLocalStat("multi_stat", 11);
            ctx.Game.Stats.SetLocalStat(77u, 12, 111);
            ctx.Game.DatTables.SetLanguageOverride("Korean");
        }));

        host.Loader.LoadInProcessMod(new ClientModManifest("mod-b", "B", "1.0.0"), new Batch4TestMod(ctx =>
        {
            ctx.Game.Stats.SetLocalStat("multi_stat", 22);
            ctx.Game.Stats.SetLocalStat(77u, 12, 222);
            ctx.Game.DatTables.SetLanguageOverride("Japanese");
        }));

        Assert.Equal(22, host.Stats.GetStat("multi_stat", -1));
        Assert.Equal(222, host.Stats.ReadStat(77u, 12));
        Assert.Equal("Japanese", host.DatTables.ActiveLanguage);

        await host.Loader.UnloadModAsync("mod-a");
        Assert.Equal(22, host.Stats.GetStat("multi_stat", -1));
        Assert.Equal(222, host.Stats.ReadStat(77u, 12));
        Assert.Equal("Japanese", host.DatTables.ActiveLanguage);

        await host.Loader.UnloadModAsync("mod-b");
        Assert.Equal(-1, host.Stats.GetStat("multi_stat", -1));
        Assert.Equal(20, host.Stats.ReadStat(77u, 12));
        Assert.Equal("English", host.DatTables.ActiveLanguage);
    }

    [Fact]
    public void ModConfigMenuService_HandleModsChanged_PreservesDirtyDraftWhileReloading()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        using var mcm = new ModConfigMenuService(runtime, new McmServiceOptions
        {
            InjectEscapeMenuButton = false,
        });

        Type draftType = typeof(ModConfigMenuService).GetNestedType("ModDraftState", BindingFlags.NonPublic)!;
        object draft = Activator.CreateInstance(draftType)!;
        draftType.GetProperty("Schema")!.SetValue(draft, new McmSettingsSchema("reload-mod", "Reload", []));
        draftType.GetProperty("IsDirty")!.SetValue(draft, true);

        var drafts = (IDictionary)typeof(ModConfigMenuService)
            .GetField("_drafts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(mcm)!;
        drafts["reload-mod"] = draft;

        var reloading = (HashSet<string>)typeof(ClientModLoader)
            .GetField("_reloadingModIds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime.Loader)!;
        MethodInfo handleModsChanged = typeof(ModConfigMenuService)
            .GetMethod("HandleModsChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;

        reloading.Add("reload-mod");
        handleModsChanged.Invoke(mcm, null);
        Assert.True(drafts.Contains("reload-mod"));

        reloading.Remove("reload-mod");
        handleModsChanged.Invoke(mcm, null);
        Assert.False(drafts.Contains("reload-mod"));
    }

    [Fact]
    public void ServerBridgeTier1Handler_HandleDestroyControl_RemovesFromOwnedControls()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Batch4/Destroy.ui", """
            begin Frame
                id = destroy_win;
                size = 300, 100;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Batch4/Destroy.ui", "destroy_win");
        host.TickFrame(0.016f);

        Type handlerType = typeof(ServerBridgeTier1Handler);
        Type createDtoType = handlerType.GetNestedType("CreateControlDto", BindingFlags.NonPublic)!;
        Type destroyDtoType = handlerType.GetNestedType("DestroyControlDto", BindingFlags.NonPublic)!;
        object createDto = Activator.CreateInstance(
            createDtoType, ["destroy_win", null, UiControlKind.Button, "btn_del", "Delete", null])!;
        object destroyDto = Activator.CreateInstance(destroyDtoType, ["destroy_win", "btn_del"])!;

        handlerType.GetMethod("HandleCreateControl", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host.Tier1Handler, [createDto]);
        host.TickFrame(0.016f);

        var owned = (HashSet<IUiControl>)handlerType
            .GetField("_ownedControls", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(host.Tier1Handler)!;
        Assert.Single(owned);

        handlerType.GetMethod("HandleDestroyControl", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host.Tier1Handler, [destroyDto]);
        host.TickFrame(0.016f);

        Assert.Empty(owned);
    }

    private sealed class NullPacketSink : IGatewayPacketSink
    {
        public Task SendPacketAsync(
            string connectionId, ushort opcode, ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendChatReplyAsync(
            string connectionId, string message,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task StatsService_UnloadRemovesAbsentNumericStatAndIsolatesThrowingListeners()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        host.Stats.SetLocalStat("keep_named", 5);
        host.Stats.SetLocalStat(77u, 12, 20);

        using IDisposable badNamed = host.Stats.OnStatChanged(
            "keep_named", _ => throw new InvalidOperationException("boom named"));
        using IDisposable badNum = host.Stats.OnStatChanged(
            77u, 12, _ => throw new InvalidOperationException("boom numeric"));

        host.Loader.LoadInProcessMod(new ClientModManifest("stat-iso", "StatIso", "1.0.0"), new Batch4TestMod(ctx =>
        {
            ctx.Game.Stats.SetLocalStat("keep_named", 55);
            ctx.Game.Stats.SetLocalStat(77u, 12, 222);
            ctx.Game.Stats.SetLocalStat(99u, 42, 777);
        }));

        Assert.True(host.Stats.TryReadStat(99u, 42, out int before));
        Assert.Equal(777, before);

        await host.Loader.UnloadModAsync("stat-iso");
        Assert.Equal(5, host.Stats.GetStat("keep_named", -1));
        Assert.Equal(20, host.Stats.ReadStat(77u, 12));
        Assert.False(host.Stats.TryReadStat(99u, 42, out _));
    }

    [Fact]
    public void ServerBridgeCtors_ValidateTransferOptionsEagerly()
    {
        var sink = new NullPacketSink();
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ClientBridgeHost(sink, new ClientBridgeOptions { MaxPendingTransfers = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ClientBridgeHost(sink, new ClientBridgeOptions { TransferTimeout = TimeSpan.Zero }));

        static Task SendNoop(object _, byte[] __, string ___) => Task.CompletedTask;
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<object>(
            new LiteBridgeOptions { Channel = "test", MaxPendingTransfers = 0 }, SendNoop));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<object>(
            new LiteBridgeOptions { Channel = "test", TransferTimeout = TimeSpan.Zero }, SendNoop));
    }

    [Fact]
    public void ClientModLoader_LoadModAfterDispose_ThrowsObjectDisposedException()
    {
        using var bridge = new SimulatedNativeBridge();
        var host = new ClientHostRuntime(bridge);
        host.Start();
        host.Dispose();

        var manifest = new ClientModManifest("after-dispose", "AfterDispose", "1.0.0");
        Assert.Throws<ObjectDisposedException>(
            () => host.Loader.LoadInProcessMod(manifest, new Batch4TestMod(_ => { })));
        Assert.Throws<ObjectDisposedException>(
            () => host.Loader.LoadMod(manifest, Path.GetTempPath(), assemblyPath: null));
    }

    private static int s_mockUiSubCalls;
    private static int s_mockUiReturnOk;
    private static ulong s_mockUiReturnToken;
    private static ulong s_mockUiUnsubToken;
    private static ManualResetEventSlim? s_mockUiEntered;
    private static ManualResetEventSlim? s_mockUiRelease;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiSubscribeClick(
        void* control,
        delegate* unmanaged[Cdecl]<void*, void*, void> cb,
        void* userData,
        ulong* outToken)
    {
        int call = Interlocked.Increment(ref s_mockUiSubCalls);
        if (call == 1)
        {
            s_mockUiEntered?.Set();
            s_mockUiRelease?.Wait(TimeSpan.FromSeconds(5));
        }

        if (Volatile.Read(ref s_mockUiReturnOk) != 0)
        {
            *outToken = Volatile.Read(ref s_mockUiReturnToken);
            return NmStatus.Ok;
        }

        *outToken = 0;
        return NmStatus.ErrNotInitialized;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockUiUnsubscribe(ulong token)
    {
        Volatile.Write(ref s_mockUiUnsubToken, token);
        return NmStatus.Ok;
    }

    private static unsafe nint AllocMockUiBridgeTable()
    {
        var table = (NmAbiTable*)NativeMemory.AllocZeroed((nuint)sizeof(NmAbiTable));
        table->StructSize = (uint)sizeof(NmAbiTable);
        table->AbiVersion = NativeShimConstants.AbiVersion;
        table->UiSubscribeClick = &MockUiSubscribeClick;
        table->UiUnsubscribe = &MockUiUnsubscribe;
        return (nint)table;
    }

    private static unsafe void FreeMockUiBridgeTable(nint tablePtr) =>
        NativeMemory.Free((void*)tablePtr);

    [Fact]
    public async Task NativeShimBridge_SubscribeNativeUiClick_ConcurrentFailureAndDisposeDoNotOrphanOrLeak()
    {
        FieldInfo slotsField = typeof(NativeShimBridge)
            .GetField("_uiEventSlots", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo pinnedField = typeof(NativeShimBridge)
            .GetField("_pinnedCallbacks", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Case A: First subscribe fails while second waits; second retries and no slot is orphaned.
        {
            Volatile.Write(ref s_mockUiSubCalls, 0);
            Volatile.Write(ref s_mockUiReturnOk, 0);
            Volatile.Write(ref s_mockUiReturnToken, 0);
            Volatile.Write(ref s_mockUiUnsubToken, 0);
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            s_mockUiEntered = entered;
            s_mockUiRelease = release;
            nint tablePtr = AllocMockUiBridgeTable();
            var bridge = new NativeShimBridge(tablePtr);
            try
            {
                nint ctrl = 0x1234;
                Task<IDisposable> t1 = Task.Run(() => bridge.SubscribeNativeUiClick(ctrl, () => { }));
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                Task<IDisposable> t2 = Task.Run(() => bridge.SubscribeNativeUiClick(ctrl, () => { }));
                await Task.Delay(50, CancellationToken.None);
                release.Set();

                IDisposable d1 = await t1;
                IDisposable d2 = await t2;
                d1.Dispose();
                d2.Dispose();

                Assert.Equal(2, Volatile.Read(ref s_mockUiSubCalls));
                var slots = (IDictionary)slotsField.GetValue(bridge)!;
                Assert.Empty(slots);
                bridge.Dispose();
            }
            finally
            {
                s_mockUiEntered = null;
                s_mockUiRelease = null;
                bridge.Dispose();
                FreeMockUiBridgeTable(tablePtr);
            }
        }

        // Case B: Dispose runs while subscribeFn is in-flight; orphan token is unsubscribed and no leak remains.
        {
            Volatile.Write(ref s_mockUiSubCalls, 0);
            Volatile.Write(ref s_mockUiReturnOk, 1);
            Volatile.Write(ref s_mockUiReturnToken, 99);
            Volatile.Write(ref s_mockUiUnsubToken, 0);
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            s_mockUiEntered = entered;
            s_mockUiRelease = release;
            nint tablePtr = AllocMockUiBridgeTable();
            var bridge = new NativeShimBridge(tablePtr);
            try
            {
                nint ctrl = 0x5678;
                Task<IDisposable> t1 = Task.Run(() => bridge.SubscribeNativeUiClick(ctrl, () => { }));
                Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                bridge.Dispose();
                release.Set();

                using IDisposable d1 = await t1;
                Assert.Equal(99UL, Volatile.Read(ref s_mockUiUnsubToken));
                Assert.Empty((IDictionary)slotsField.GetValue(bridge)!);
                Assert.Empty((IDictionary)pinnedField.GetValue(bridge)!);
            }
            finally
            {
                s_mockUiEntered = null;
                s_mockUiRelease = null;
                bridge.Dispose();
                FreeMockUiBridgeTable(tablePtr);
            }
        }
    }

    private sealed class DisposeDuringLoadMod(Action<IClientContext> onLoad) : IClientMod, IDisposable
    {
        public bool UnloadCalled { get; private set; }
        public bool DisposeCalled { get; private set; }

        public void Load(IClientContext context) => onLoad(context);
        public void Unload() => UnloadCalled = true;
        public void Dispose() => DisposeCalled = true;
    }

    [Fact]
    public void ClientModLoader_LoadInProcessMod_DisposedDuringLoad_UnwindsAndThrows()
    {
        using var bridge = new SimulatedNativeBridge();
        var host = new ClientHostRuntime(bridge);
        host.Start();

        var manifest = new ClientModManifest("mid-dispose", "MidDispose", "1.0.0");
        bool trackedDisposed = false;
        using var mod = new DisposeDuringLoadMod(ctx =>
        {
            ctx.Events.Subscribe<string>(_ => { });
            host.Dispose();
            trackedDisposed = true;
        });

        Assert.Throws<ObjectDisposedException>(() => host.Loader.LoadInProcessMod(manifest, mod));
        Assert.True(trackedDisposed);
        Assert.True(mod.UnloadCalled);
        Assert.True(mod.DisposeCalled);
        Assert.Null(host.Loader.GetMod(manifest.Id));

        var reloadStates = (IDictionary)typeof(ClientModLoader)
            .GetField("_reloadStates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(host.Loader)!;
        Assert.False(reloadStates.Contains(manifest.Id));
    }

    [Fact]
    public async Task ClientModLoader_ReloadModAsync_DrainsCascadedDependentPendingReloads()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lece-r4-{Guid.NewGuid():N}");
        string baseDir = Path.Combine(root, "base-r4");
        string depDir = Path.Combine(root, "dep-r4");
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(depDir);
        try
        {
            using var bridge = new SimulatedNativeBridge();
            using var host = new ClientHostRuntime(bridge);
            host.Start();

            var baseManifest = new ClientModManifest("base-r4", "BaseR4", "1.0.0");
            var depManifest = new ClientModManifest("dep-r4", "DepR4", "1.0.0", Depends: ["base-r4"]);
            host.Loader.LoadMod(baseManifest, baseDir, assemblyPath: null);
            host.Loader.LoadMod(depManifest, depDir, assemblyPath: null);

            object gate = typeof(ClientModLoader)
                .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(host.Loader)!;
            var pending = (HashSet<string>)typeof(ClientModLoader)
                .GetField("_pendingReloads", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(host.Loader)!;
            var debounces = (IDictionary)typeof(ClientModLoader)
                .GetField("_reloadDebounces", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(host.Loader)!;

            bool injected = false;
            host.Loader.ModUnloaded += res =>
            {
                if (!injected && string.Equals(res.ModId, "dep-r4", StringComparison.OrdinalIgnoreCase))
                {
                    injected = true;
                    lock (gate)
                    {
                        pending.Add("dep-r4");
                    }
                }
            };

            await host.Loader.ReloadModAsync("base-r4");
            Assert.True(injected);
            lock (gate)
            {
                Assert.DoesNotContain("dep-r4", pending);
                Assert.True(debounces.Contains("dep-r4"));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
}
