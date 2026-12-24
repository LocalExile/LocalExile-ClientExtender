using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>Lifecycle of the Atlas ascendancy wheel over simulated client memory (3.29.3d offsets).</summary>
public sealed unsafe class AtlasAscendancyServiceTests : IDisposable
{
    private const string AscendancyId = "ModAsc";
    private const int StartNode = 9001;
    private const int OtherNode = 9002;

    private const string VtableGraphControl = "ui.vtable_passive_graph_control";
    private const string VtableAscendancyControl = "ui.vtable_passive_ascendancy_control";
    private const string VtableAtlasAllocation = "world.vtable_passive_atlas_allocation";
    private const string VtableAtlasPanel = "ui.vtable_atlas_passive_panel";
    private const uint IsAllocatedSlot = 11;
    private const int ImageSize = 0x3a70000; // past ui.dat_ref_state, the last symbol the wheels use
    private const int PassiveRowSize = 0x162;

    private readonly nint _image = (nint)NativeMemory.AllocZeroed(ImageSize);
    private readonly JsonAddressLibrary _addresses;
    private readonly SimulatedNativeBridge _bridge;
    private readonly AtlasAscendancyService _service;
    private readonly nint _view;
    private readonly List<nint> _builtFrom = []; // the Ascendancy row each wheel was constructed with
    private readonly List<AtlasAscendancyDetachReason> _detached = [];
    private readonly List<string> _log = [];
    private readonly AtlasAscendancyNative _native;
    private nint _chooserWindow;
    private nint _chooserEntry;
    private nint _chooserPreview;
    private nint _passives;
    private nint _ascendancy;
    private bool _failAddChild;

    public AtlasAscendancyServiceTests()
    {
        _bridge = new SimulatedNativeBridge(imageBase: _image) { SimulatedImageSize = ImageSize };
        _addresses = JsonAddressLibrary.LoadFromFile(AddressFile("3.29.3d.json"), _image);
        foreach (string symbol in AtlasAscendancyNative.Symbols)
        {
            if (_addresses.TryGetEntry(symbol, out AddressEntry? entry) && entry?.ExpectedBytes is { } bytes)
            {
                byte[] code = [.. PatternScanner.Parse(bytes).Select(b => b ?? 0)];
                Marshal.Copy(code, 0, Address(symbol), code.Length);
            }
        }

        nint graph = Memory(0x10);
        Marshal.WriteInt32(graph, 1);
        nint panel = Memory(0x500);
        Write(panel, Address(VtableAtlasPanel));
        nint allocation = Memory(0x10);
        Write(allocation, Address(VtableAtlasAllocation));

        _view = Memory(0x1a00);
        Write(_view, Address(VtableGraphControl));
        Write(_view + 0x1e0, panel);
        Write(_view + 0x640, Memory(0x10));
        Write(_view + 0x648, graph);
        Marshal.WriteInt32(_view + 0x7d4, 1);
        LoadTables();

        // View and wheel virtual functions the attach calls.
        Write(Address(VtableGraphControl) + 0x378, Stub(_ => allocation));
        Write(Address(VtableAscendancyControl) + 0x58, Stub(_ => 0));
        Write(Address(VtableAscendancyControl) + 0x2a8, Stub(_ => 0));

        nint pool = Memory(0x10);
        nint poolVtable = Memory(0x10);
        Write(pool, poolVtable);
        Write(poolVtable + 8, Stub(args => Memory((int)args[1])));
        nint poolHolder = Memory(0x10);
        Write(poolHolder, pool);
        On("ui.control_pool", _ => poolHolder);
        On("ui.control_pool_for_size", _ => pool);
        On("world.passive_graph_find_node", _ => 1);
        On("ui.passive_graph_find_ascendancy_start", args =>
        {
            Write(args[0], _passives);
            return args[0];
        });
        On("ui.passive_ascendancy_control_ctor", args =>
        {
            Write(args[0], Address(VtableAscendancyControl));
            _builtFrom.Add(Marshal.ReadIntPtr(args[2]));
            return args[0];
        });
        On("ui.add_child", args =>
        {
            if (_failAddChild)
            {
                throw new InvalidOperationException("add_child failed");
            }

            Write(args[2] + 0x1e0, _view);
            return 0;
        });
        On("ui.passive_graph_bind_allocation", args =>
        {
            Write(args[0] + 0x728, args[1]);
            return 0;
        });
        On("ui.passive_graph_remove_ascendancy_wheel", args =>
        {
            Write(args[0] + 0x1650, 0);
            return 0;
        });

        _native = new AtlasAscendancyNative(_bridge, _addresses, (_, _, message) => _log.Add(message));
        _service = new AtlasAscendancyService(_native, (_, _, _) => { });
    }

    public void Dispose()
    {
        _service.Dispose();
        _bridge.Dispose();
        NativeMemory.Free((void*)_image);
    }

    [Fact]
    public void EverySymbol_IsVerifiedOn3293dAndItsCodeIsPinned()
    {
        Assert.Equal(AtlasAscendancyNative.Symbols.Count, AtlasAscendancyNative.Symbols.Distinct().Count());
        Assert.All(AtlasAscendancyNative.Symbols, symbol =>
        {
            Assert.True(_addresses.TryResolveAddress(symbol, out _), symbol);
            Assert.True(_addresses.TryGetEntry(symbol, out AddressEntry? entry));
            Assert.Equal(entry!.Kind == "code", entry.ExpectedBytes is { Length: > 0 });
        });
    }

    [Fact]
    public void PinnedBytes_AreCheckedUnderAHookOfTheShim()
    {
        // The shim's Atlas cluster hooks patch this function before the host looks at it.
        const string symbol = "ui.passive_graph_bind_allocation";
        Assert.True(_addresses.TryGetEntry(symbol, out AddressEntry? entry));
        byte before = Marshal.ReadByte(Address(symbol));
        _bridge.InstallInlineHookChainAt(Address(symbol), entry!.ExpectedBytes!, HookPhase.Pre, 0, _ => { });

        Assert.NotEqual(before, Marshal.ReadByte(Address(symbol)));
        Assert.Null(_native.FirstBytesProblem([symbol]));

        const string changed = "ui.passive_graph_refresh_nodes";
        Marshal.WriteByte(Address(changed), 0xcc);
        Assert.StartsWith(changed, _native.FirstBytesProblem([symbol, changed]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("3.29.3c.json")]
    [InlineData("3.29.3c-328126.json")]
    public void OlderBuild_HasNoVerifiedWheel(string file)
    {
        JsonAddressLibrary older = JsonAddressLibrary.LoadFromFile(AddressFile(file), _image);

        Assert.Contains(AtlasAscendancyNative.Symbols, symbol => !older.TryResolveAddress(symbol, out _));
        Assert.Throws<InvalidOperationException>(() => new AtlasAscendancyNative(_bridge, older, (_, _, _) => { }));
    }

    [Theory]
    [InlineData(0)] // the first delegate
    [InlineData(5)] // the last one that fits the inline buffer: 0x68 bytes with the null terminator
    [InlineData(6)] // needs a grown list
    public void AppendDelegate_KeepsTheEarlierEntriesAndTheTerminator(int earlier)
    {
        nint list = EventList(earlier, grownBytes: 0x100);

        Assert.Equal(earlier, _native.AppendDelegate(list, ModDelegate));
        Assert.Equal(-1, _native.AppendDelegate(list, ModDelegate)); // already there

        nint start = Marshal.ReadIntPtr(list + 8);
        Assert.Equal(earlier == 6, start != list + 0x10);
        for (int i = 0; i < earlier; i++)
        {
            Assert.Equal(StockDelegate, Marshal.ReadIntPtr(start + i * 0x10));
        }

        Assert.Equal(ModDelegate, Marshal.ReadIntPtr(start + earlier * 0x10));
        Assert.Equal(0, Marshal.ReadIntPtr(start + (earlier + 1) * 0x10));
    }

    [Theory]
    [InlineData(6, 0, "did not grow")]     // the growth left the list as it was
    [InlineData(6, 0x70, "did not grow")]  // or gave too little room
    [InlineData(6, -1, "has no buffer")]   // or left no buffer at all
    [InlineData(7, 0x100, "has no end")]   // entries up to the end of the buffer, no terminator
    [InlineData(-1, 0x100, "has no buffer")]
    public void AppendDelegate_RefusesABadListBeforeItWrites(int earlier, int grownBytes, string expected)
    {
        nint list = EventList(earlier, grownBytes);
        nint inline = list + 0x10;
        byte[] before = new byte[0x80];
        Marshal.Copy(inline, before, 0, before.Length);

        var error = Assert.Throws<InvalidOperationException>(() => _native.AppendDelegate(list, ModDelegate));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        byte[] after = new byte[before.Length];
        Marshal.Copy(inline, after, 0, after.Length);
        Assert.Equal(before[8..], after[8..]); // the first word is the capacity of a grown list
        nint grown = Marshal.ReadIntPtr(list + 8);
        if (grown != 0 && grown != inline)
        {
            Assert.Equal(0, Marshal.ReadIntPtr(grown + earlier * 0x10));
        }
    }

    [Fact]
    public void UnreadableHookArguments_LeaveTheCallToTheGame()
    {
        const ulong unmapped = 0x12340;
        IAtlasAscendancyWheel wheel = Attach();

        HookContext query = new(0);
        query.Args[1] = unmapped;
        HookContext highlight = new(0);
        highlight.Args[0] = (ulong)_view;
        highlight.Args[2] = unmapped;
        HookContext click = new(0);
        click.Args[0] = (ulong)_view;
        click.Args[1] = unmapped;

        Assert.False(_bridge.SimulateVtableHookChainCall(Address(VtableAtlasAllocation), IsAllocatedSlot, query).SkipOriginal);
        Assert.False(_bridge.SimulateHookChainCall(Address("ui.passive_graph_can_allocate_highlight"), highlight).SkipOriginal);
        Assert.False(_bridge.SimulateHookChainCall(Address("ui.passive_graph_on_node_clicked"), click).SkipOriginal);
        _service.Tick();
        Assert.True(wheel.IsAttached);
        Assert.Equal(AtlasAscendancyUnavailable.None, _service.Reason);
    }

    [Theory]
    [InlineData(StartNode, 0, true, 1UL)]
    [InlineData(OtherNode, 0, true, 0UL)]
    [InlineData(StartNode, 1, false, 0UL)] // a cluster jewel node can reuse the id
    [InlineData(1, 0, false, 0UL)]         // a stock Atlas node
    public void StateQuery_AnswersOnlyForWheelNodes(int graphId, byte cluster, bool answered, ulong allocated)
    {
        Attach();
        nint nodeRef = Memory(0x18);
        Marshal.WriteInt16(nodeRef + 0x10, (short)graphId);
        Marshal.WriteByte(nodeRef + 0x12, cluster);
        HookContext query = new(0);
        query.Args[1] = (ulong)nodeRef;

        HookContext result = _bridge.SimulateVtableHookChainCall(Address(VtableAtlasAllocation), IsAllocatedSlot, query);

        Assert.Equal(answered, result.SkipOriginal);
        Assert.Equal(allocated, result.ReturnValue);
    }

    [Theory]
    [InlineData(65536L * PassiveRowSize)]     // more rows than graph ids
    [InlineData(2L * PassiveRowSize + 1)]     // not a whole number of rows
    [InlineData(-1L * PassiveRowSize)]        // ends before it begins
    public void BadPassiveSkillsTable_IsRefusedBeforeItsRowsAreRead(long size)
    {
        nint table = Marshal.ReadIntPtr(Marshal.ReadIntPtr(_view + 0x670) + 8);
        Write(Marshal.ReadIntPtr(table + 0x28) + 8, _passives + (nint)size);

        IAtlasAscendancyWheel wheel = ShowWheel();
        _service.Tick(); // installs the tracking hooks
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();

        Assert.False(wheel.IsAttached);
        Assert.Contains("unexpected layout", wheel.LastError, StringComparison.Ordinal);
        Assert.Equal([AtlasAscendancyDetachReason.InvalidDefinition], _detached);
    }

    [Fact]
    public void PassiveSkillsRowsThatCannotBeRead_AreRefused()
    {
        nint table = Marshal.ReadIntPtr(Marshal.ReadIntPtr(_view + 0x670) + 8);
        Write(Marshal.ReadIntPtr(table + 0x28) + 8, _passives + 3 * PassiveRowSize); // a valid header, one row too many

        IAtlasAscendancyWheel wheel = ShowWheel();
        _service.Tick(); // installs the tracking hooks
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();

        Assert.False(wheel.IsAttached);
        Assert.Contains("unexpected layout", wheel.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void AscendancyKeyThatCannotBeRead_IsSkipped()
    {
        Write(_passives + 0x66, 0x1000); // the start row names a row in memory that is not readable

        IAtlasAscendancyWheel wheel = ShowWheel();
        _service.Tick(); // installs the tracking hooks
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();

        Assert.False(wheel.IsAttached);
        Assert.Contains("no PassiveSkills row", wheel.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void AscendancyRowsThatCannotBeRead_KeepTheChoiceWindowClosed()
    {
        nint table = Marshal.ReadIntPtr(_passives + 0x6e);
        Write(Marshal.ReadIntPtr(table + 0x28) + 8, _ascendancy + 2 * 0x8d); // a valid header, one row too many

        IAtlasAscendancyChooser chooser = OpenChooser();

        Assert.False(chooser.IsOpen);
        Assert.Contains("the Ascendancy table", chooser.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionEndBeforeTheFirstRegistration_DoesNotClearTheFirstShow()
    {
        _service.HandleDisconnected();
        _service.Tick();

        IAtlasAscendancyWheel wheel = ShowWheel();
        _service.Tick();

        Assert.True(wheel.IsShown);
        Assert.Empty(_detached);
    }

    [Fact]
    public void SessionEnd_ClearsTheShownWheel()
    {
        IAtlasAscendancyWheel wheel = Attach();

        _service.HandleDisconnected();
        _service.Tick();

        Assert.False(wheel.IsShown);
        Assert.False(wheel.IsAttached);
        Assert.Equal([AtlasAscendancyDetachReason.SessionEnded], _detached);
    }

    [Fact]
    public void NextSession_ResolvesTheRowsAgain_WhenTheViewKeepsItsAddress()
    {
        IAtlasAscendancyWheel wheel = Attach();
        nint before = _ascendancy;

        _service.HandleDisconnected();
        LoadTables();
        _service.Tick();
        Assert.True(wheel.Show(State()));
        _service.Tick();

        Assert.True(wheel.IsAttached);
        Assert.NotEqual(before, _ascendancy);
        Assert.Equal([before, _ascendancy], _builtFrom);
    }

    [Fact]
    public void DestroyedWheel_AttachesAgainFromFreshRows()
    {
        IAtlasAscendancyWheel wheel = Attach();
        nint before = _ascendancy;

        HookContext dtor = new(0);
        dtor.Args[0] = (ulong)Marshal.ReadIntPtr(_view + 0x1650);
        _bridge.SimulateVtableHookChainCall(Address(VtableAscendancyControl), 8, dtor);
        Write(_view + 0x1650, 0);
        LoadTables();
        _service.Tick();

        Assert.True(wheel.IsAttached);
        Assert.Equal([AtlasAscendancyDetachReason.ViewDestroyed], _detached);
        Assert.Equal([before, _ascendancy], _builtFrom);
    }

    [Fact]
    public void ViewRebuiltBetweenTwoFrames_ResolvesAHiddenWheelAgain()
    {
        IAtlasAscendancyWheel wheel = Attach();
        nint before = _ascendancy;
        wheel.Hide();
        _service.Tick();

        // The view destructor resets the vtable and clears the session; the next view gets the same address.
        Write(_view, 0x1234);
        SeeView("ui.passive_graph_set_session");
        Write(_view, Address(VtableGraphControl));
        SeeView("ui.passive_graph_set_session");
        LoadTables();
        Assert.True(wheel.Show(State()));
        _service.Tick();

        Assert.Equal([before, _ascendancy], _builtFrom);
    }

    [Fact]
    public void FailedFirstAttach_StillKeepsTheClicksFromTheStockAtlas()
    {
        _failAddChild = true;
        IAtlasAscendancyWheel wheel = ShowWheel();
        _service.Tick();
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();

        Assert.Equal(AtlasAscendancyUnavailable.Faulted, _service.Reason);
        Assert.False(wheel.IsAttached);
        Assert.True(Click(_view, OtherNode).SkipOriginal);
        Assert.False(Click(_view, 1).SkipOriginal); // a stock Atlas node
    }

    [Theory]
    [InlineData(1, true)]  // Atlas graph: a preview in the choice window
    [InlineData(0, false)] // the character's ascendancy
    public void ClickOnAWheelOutsideTheAtlasView_IsSwallowedOnlyOverTheAtlasGraph(int graphKind, bool swallowed)
    {
        Attach();
        nint graph = Memory(0x10);
        Marshal.WriteInt32(graph, graphKind);
        nint preview = Memory(0x1970);
        Write(preview, Address(VtableAscendancyControl));
        Write(preview + 0x648, graph);

        Assert.Equal(swallowed, Click(preview, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ClickOnTheAtlasView_IsSwallowedOnlyForWheelNodes()
    {
        Attach();
        nint characterTree = Memory(0x1970);
        Write(characterTree, Address(VtableGraphControl));
        Write(characterTree + 0x648, Memory(0x10)); // graph kind 0

        Assert.True(Click(_view, OtherNode).SkipOriginal);
        Assert.True(Click(_view, OtherNode, function: "ui.passive_graph_on_node_clicked").SkipOriginal);
        Assert.False(Click(_view, OtherNode, cluster: 0).SkipOriginal); // a cluster jewel node can reuse the id
        Assert.False(Click(characterTree, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownThatCannotHideTheWindow_KeepsItsClicksAndConfirmFromTheGame()
    {
        OpenChooser();
        Thread other = new(_service.Dispose); // not the game thread, so the window stays open
        other.Start();
        other.Join();

        HookContext confirm = new(0);
        confirm.Args[0] = (ulong)_chooserWindow;
        confirm.Args[1] = (ulong)_chooserEntry;
        Assert.True(_bridge.SimulateHookChainCall(Address("ui.ascendancy_selector_confirm"), confirm).SkipOriginal);
        Assert.True(Click(_chooserPreview, OtherNode).SkipOriginal);
    }

    [Theory]
    [InlineData(true, false)]  // the wheel is removed, so the click hooks go too
    [InlineData(false, true)]  // off the game thread the wheel stays in the view
    public void Shutdown_KeepsTheClicksOnlyWhileTheWheelStays(bool gameThread, bool swallowed)
    {
        Attach();
        if (gameThread)
        {
            _service.Dispose();
        }
        else
        {
            Thread other = new(_service.Dispose);
            other.Start();
            other.Join();
        }

        Assert.Equal(swallowed, Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterForget_KeepsTheClicksWhileTheWheelMayRemain()
    {
        Attach();
        _native.Forget();

        _service.Dispose();

        Assert.True(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterForgetAndWheelDtor_RemovesTheClicks()
    {
        Attach();
        nint liveWheel = Marshal.ReadIntPtr(_view + 0x1650);
        _native.Forget();

        HookContext dtor = new(0);
        dtor.Args[0] = (ulong)liveWheel;
        _bridge.SimulateVtableHookChainCall(Address(VtableAscendancyControl), 8, dtor);
        _service.Dispose();

        Assert.False(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterRemoveLeftToTheGame_KeepsClicksWhileTheWheelMayRemain()
    {
        Attach();
        nint liveWheel = Marshal.ReadIntPtr(_view + 0x1650);
        Write(_view + 0x1650, 0); // Remove cannot confirm ownership and logs "left to the game"
        _native.Remove(_view, liveWheel);

        _service.Dispose();

        Assert.True(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterAddChildThrow_KeepsClicksWhileTheWheelMayRemain()
    {
        _failAddChild = true;
        IAtlasAscendancyWheel wheel = ShowWheel();
        _service.Tick(); // installs the tracking hooks
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();

        Assert.False(wheel.IsAttached);
        _service.Dispose();

        Assert.True(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterForgetAndSecondWheelRemoved_KeepsClicksForFirstWheel()
    {
        IAtlasAscendancyWheel wheel = Attach();
        nint wheelA = Marshal.ReadIntPtr(_view + 0x1650);
        _native.Forget();
        Write(_view + 0x1650, 0);

        TickUntilAttached(wheel); // re-attaches wheel B while wheel A has not seen OnWheelDtorPre
        nint wheelB = Marshal.ReadIntPtr(_view + 0x1650);
        Assert.NotEqual(wheelA, wheelB);

        _native.Remove(_view, wheelB);
        _service.Dispose();

        Assert.True(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterRemoveLeavesWheelInView_KeepsClicksForThatWheel()
    {
        Attach();
        nint liveWheel = Marshal.ReadIntPtr(_view + 0x1650);
        On("ui.passive_graph_remove_ascendancy_wheel", _ => 0); // leaves view + 0x1650 pointing at liveWheel

        _native.Remove(_view, liveWheel);
        _service.Dispose();

        Assert.True(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ShutdownAfterRemoveWheelThrows_KeepsClicksForThatWheel()
    {
        Attach();
        nint liveWheel = Marshal.ReadIntPtr(_view + 0x1650);
        On("ui.passive_graph_remove_ascendancy_wheel", _ => throw new InvalidOperationException("remove failed"));

        Assert.Throws<InvalidOperationException>(() => _native.Remove(_view, liveWheel));
        _service.Dispose();

        Assert.True(Click(_view, OtherNode).SkipOriginal);
    }

    [Fact]
    public void EnterFault_DoesNotOverwriteDisposedReason()
    {
        _service.Dispose();
        System.Reflection.MethodInfo enterFault = typeof(AtlasAscendancyService).GetMethod(
            "EnterFault",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        enterFault.Invoke(_service, [_native, "late fault after dispose"]);

        Assert.Equal(AtlasAscendancyUnavailable.Disposed, _service.Reason);
    }

    [Fact]
    public void FirstChoice_ClicksOnAPreviewNeverReachTheStockAtlas()
    {
        IAtlasAscendancyChooser chooser = OpenChooser(); // no wheel was registered or attached before

        Assert.True(chooser.IsOpen, $"{_service.Reason}: {_service.Detail} {chooser.LastError}");
        Assert.True(Click(_chooserPreview, OtherNode).SkipOriginal);
        Assert.False(Click(_view, 1).SkipOriginal); // a stock Atlas node
    }

    [Fact]
    public void ChooserConfirm_GoesToTheModInsteadOfTheStockPacket()
    {
        IAtlasAscendancyChooser chooser = OpenChooser();
        List<string> confirmed = [];
        List<AtlasAscendancyChooserCloseReason> closed = [];
        chooser.Confirmed += choice => confirmed.Add(choice.AscendancyId);
        chooser.Closed += closed.Add;

        HookContext confirm = new(0);
        confirm.Args[0] = (ulong)_chooserWindow;
        confirm.Args[1] = (ulong)_chooserEntry;
        Assert.True(_bridge.SimulateHookChainCall(Address("ui.ascendancy_selector_confirm"), confirm).SkipOriginal);
        _service.Tick();

        Assert.Equal([AscendancyId], confirmed);
        Assert.Equal([AtlasAscendancyChooserCloseReason.Confirmed], closed);
        Assert.False(chooser.IsActive);
    }

    [Fact]
    public void ChooserRequest_DoesNotKeepTheListOfTheMod()
    {
        _native.ChooserOn = true;
        List<string> ids = [AscendancyId];
        IAtlasAscendancyChooser chooser = _service.ShowChooser(new AtlasAscendancyChooserRequest(ids));
        ids.Clear();

        Assert.Equal([AscendancyId], chooser.Request.AscendancyIds);
        Assert.NotSame(ids, chooser.Request.AscendancyIds);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)] // the in-game UI was rebuilt: the old window can be freed memory now
    public void EndedRequest_HidesOnlyTheWindowOfTheCurrentUi(bool replaced, bool visible)
    {
        IAtlasAscendancyChooser chooser = OpenChooser();
        Assert.True(chooser.IsOpen);
        _bridge.EnableSimulatedNativeUi = true;
        _bridge.SimulatedActiveUiRoot = _chooserWindow; // makes the window a control of the simulated UI
        if (replaced)
        {
            Write(_bridge.SimulatedInGameUiHandle + 0x7f0, Memory(0x300));
        }

        chooser.Dispose();
        _service.Tick();

        Assert.False(chooser.IsOpen);
        Assert.True(_bridge.TryGetNativeUiVisible(_chooserWindow, out bool shown));
        Assert.Equal(visible, shown);
    }

    [Fact]
    public void FailedButton_AlsoRemovesThePointsBoxOfTheWheelBefore()
    {
        List<nint> removed = [];
        nint box = AttachWithPointsBox(removed, out IAtlasAscendancyWheel first);

        // No stub for the button constructor, so the button of the next wheel fails.
        first.Dispose();
        IAtlasAscendancyWheel second = _service.Register(new AtlasAscendancyDefinition(AscendancyId) { ShowButton = true });
        Assert.True(second.Show(State() with { PointsLeft = 3 }));
        TickUntilAttached(second);

        Assert.False(_native.NativeUi);
        Assert.Equal([box], removed);
    }

    [Fact]
    public void FaultBeforeTheNextWheelIsAttached_RemovesThePointsBox()
    {
        List<nint> removed = [];
        nint box = AttachWithPointsBox(removed, out IAtlasAscendancyWheel first);

        first.Dispose();
        On("ui.passive_ascendancy_control_ctor", _ => 0);
        ShowWheel();
        _service.Tick(); // removes the first wheel, then the second one fails

        Assert.Equal(AtlasAscendancyUnavailable.Faulted, _service.Reason);
        Assert.Equal([box], removed);
    }

    // Attaches a wheel with three points left under a stand-in for the Atlas header; returns the points box in it.
    private nint AttachWithPointsBox(List<nint> removed, out IAtlasAscendancyWheel wheel)
    {
        nint panel = Marshal.ReadIntPtr(_view + 0x1e0);
        nint row = Memory(0x300);
        nint box = HeaderElement(row);
        nint label = HeaderElement(box);
        Write(panel + 0x4c8, _view);
        Write(panel + 0x400, row);
        Write(panel + 0x408, box);
        Write(panel + 0x410, label);
        On("ui.add_child", args =>
        {
            nint parent = args[0] - 0xb8;
            nint begin = Marshal.ReadIntPtr(parent + 0xc0);
            nint count = begin == 0 ? 0 : (Marshal.ReadIntPtr(parent + 0xc8) - begin) / 8;
            nint children = Memory((int)(count + 1) * 8);
            for (int i = 0; i < count; i++)
            {
                Write(children + i * 8, Marshal.ReadIntPtr(begin + i * 8));
            }

            Write(children + count * 8, args[2]);
            Write(parent + 0xc0, children);
            Write(parent + 0xc8, children + (count + 1) * 8);
            Write(args[2] + 0x1e0, parent);
            return 0;
        });
        On("ui.remove_child", args =>
        {
            Assert.Equal(row + 0xb8, args[0]);
            removed.Add(args[1]);
            return 0;
        });
        On("ui.element_centre_vertically", _ => 0);

        _native.NativeUi = true;
        wheel = _service.Register(new AtlasAscendancyDefinition(AscendancyId));
        Assert.True(wheel.Show(State() with { PointsLeft = 3 }));
        TickUntilAttached(wheel);
        Assert.True(_native.NativeUi);
        Assert.Empty(removed);
        return Marshal.ReadIntPtr(Marshal.ReadIntPtr(row + 0xc0));
    }

    // An element of the Atlas header; its clone slot makes an empty element with the same vtable.
    private nint HeaderElement(nint parent)
    {
        nint vtable = Memory(0x300);
        nint element = Memory(0x300);
        Write(vtable + 0xc0, Stub(_ =>
        {
            nint clone = Memory(0x300);
            Write(clone, vtable);
            return clone;
        }));
        Write(vtable + 0x2a8, Stub(_ => 0));
        Write(element, vtable);
        Write(element + 0x1e0, parent);
        return element;
    }

    [Fact]
    public void WaitingWheelAndChooser_LogTheirReasonOnce()
    {
        _native.ChooserOn = true;
        _bridge.SimulatedActivePanels = GamePanel.AtlasPassiveTree;
        ShowWheel();
        _service.ShowChooser(new AtlasAscendancyChooserRequest([AscendancyId]));
        for (int i = 0; i < 5; i++)
        {
            _service.Tick();
        }

        Assert.Equal(2, _log.Count(message => message.Contains(" waits: ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0, AtlasTreeClickMode.Allocate)]
    [InlineData(1, AtlasTreeClickMode.Refund)]
    [InlineData(2, AtlasTreeClickMode.GoldRespec)]
    [InlineData(7, (AtlasTreeClickMode)7)]
    public void NodeClick_PassesTheModeOfTheView(byte mode, AtlasTreeClickMode expected)
    {
        IAtlasAscendancyWheel wheel = Attach();
        List<AtlasAscendancyNodeClick> clicks = [];
        wheel.NodeClicked += clicks.Add;
        Marshal.WriteByte(_view + 0x17b8, mode);

        Assert.True(Click(_view, OtherNode).SkipOriginal);
        _service.Tick();

        AtlasAscendancyNodeClick click = Assert.Single(clicks);
        Assert.Equal(OtherNode, click.Node.GraphId);
        Assert.Equal(expected, click.Mode);
    }

    [Fact]
    public void UnloadingMod_IsNotKeptAliveByItsAttachedWheel()
    {
        LoadedClientMod mod = new(new ClientModManifest("wheelmod", "Wheel mod", "1.0.0"), "", "", null, 1, null!, null!);
        List<IDisposable> tracked = [];
        using ScopedGameServices.TrackedAtlasAscendancyService scoped = new(_service, null!, mod, tracked.Add);
        WeakReference handler = AttachWithHandler(scoped);
        Assert.True(handler.IsAlive);

        mod.IsUnloading = true;
        Assert.Single(tracked).Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(handler.IsAlive); // before the next frame removes the wheel
        GC.KeepAlive(tracked);
    }

    [Fact]
    public void DisposedWheel_LeavesTheServiceAfterItsLastEvent()
    {
        using ClientHostRuntime host = StartHost(out LoadedClientMod mod);
        FakeService service = new();
        using ScopedGameServices.TrackedAtlasAscendancyService scoped = new(service, host.Loader, mod, _ => { });
        IAtlasAscendancyWheel wheel = scoped.Register(new AtlasAscendancyDefinition(AscendancyId));
        List<string> events = [];
        Subscribe();
        service.Wheel.RaiseAll(AtlasAscendancyDetachReason.ViewDestroyed);
        Assert.Equal(["click", "attached", "visible", "ViewDestroyed"], events);
        events.Clear();

        wheel.Dispose();
        Assert.Equal(1, service.Wheel.Subscribers); // Detached waits for its last event
        Subscribe(); // too late: ignored
        service.Wheel.RaiseAll(AtlasAscendancyDetachReason.Hidden);
        service.Wheel.RaiseAll(AtlasAscendancyDetachReason.Hidden);

        Assert.Equal(["Hidden"], events);
        Assert.Equal(0, service.Wheel.Subscribers);

        void Subscribe()
        {
            wheel.NodeClicked += _ => events.Add("click");
            wheel.Attached += () => events.Add("attached");
            wheel.VisibleChanged += _ => events.Add("visible");
            wheel.Detached += reason => events.Add(reason.ToString());
        }
    }

    [Fact]
    public void DisposedChooser_LeavesTheServiceAfterItsLastEvent()
    {
        using ClientHostRuntime host = StartHost(out LoadedClientMod mod);
        FakeService service = new();
        using ScopedGameServices.TrackedAtlasAscendancyService scoped = new(service, host.Loader, mod, _ => { });
        IAtlasAscendancyChooser chooser = scoped.ShowChooser(new AtlasAscendancyChooserRequest([AscendancyId]));
        List<string> events = [];
        chooser.Confirmed += _ => events.Add("confirmed");
        chooser.Closed += reason => events.Add(reason.ToString());

        chooser.Dispose();
        Assert.Equal(1, service.Chooser.Subscribers); // Closed waits for its last event
        chooser.Confirmed += _ => events.Add("late");
        service.Chooser.RaiseAll(AtlasAscendancyChooserCloseReason.Hidden);
        service.Chooser.RaiseAll(AtlasAscendancyChooserCloseReason.Hidden);

        Assert.Equal(["Hidden"], events);
        Assert.Equal(0, service.Chooser.Subscribers);
    }

    [Fact]
    public void WheelDisposedByAnUnload_LeavesTheServiceAtOnce()
    {
        LoadedClientMod mod = new(new ClientModManifest("wheelmod", "Wheel mod", "1.0.0"), "", "", null, 1, null!, null!) { IsUnloading = true };
        FakeService service = new();
        using ScopedGameServices.TrackedAtlasAscendancyService scoped = new(service, null!, mod, _ => { });

        scoped.Register(new AtlasAscendancyDefinition(AscendancyId)).Dispose();
        scoped.ShowChooser(new AtlasAscendancyChooserRequest([AscendancyId])).Dispose();

        Assert.Equal(0, service.Wheel.Subscribers);
        Assert.Equal(0, service.Chooser.Subscribers);
    }

    private static ClientHostRuntime StartHost(out LoadedClientMod mod)
    {
        ClientHostRuntime host = new(new SimulatedNativeBridge());
        host.Start();
        mod = host.Loader.LoadInProcessMod(new ClientModManifest("wheelmod", "Wheel mod", "1.0.0"), new EmptyMod());
        return host;
    }

    private sealed class EmptyMod : IClientMod
    {
        public void Load(IClientContext context) { }
    }

    private sealed class FakeService : IAtlasAscendancyService
    {
        public FakeWheel Wheel { get; } = new();
        public FakeChooser Chooser { get; } = new();
        public bool IsAvailable => true;
        public AtlasAscendancyUnavailable Reason => AtlasAscendancyUnavailable.None;
        public bool SupportsNativeUi => true;
        public bool SupportsNativeChooser => true;
        public event Action? AvailabilityChanged { add { } remove { } }
        public IAtlasAscendancyWheel Register(AtlasAscendancyDefinition definition) => Wheel;
        public IAtlasAscendancyChooser ShowChooser(AtlasAscendancyChooserRequest request) => Chooser;
    }

    private sealed class FakeWheel : IAtlasAscendancyWheel
    {
        public event Action<AtlasAscendancyNodeClick>? NodeClicked;
        public event Action? Attached;
        public event Action<AtlasAscendancyDetachReason>? Detached;
        public event Action<bool>? VisibleChanged;
        public AtlasAscendancyDefinition Definition { get; } = new(AscendancyId);
        public bool IsShown => false;
        public bool IsAttached => false;
        public string? LastError => null;
        public IReadOnlyList<AtlasAscendancyNode> Nodes => [];
        public bool Visible { get; set; }
        public int Subscribers => Count(NodeClicked) + Count(Attached) + Count(Detached) + Count(VisibleChanged);
        public bool Show(AtlasAscendancyWheelState state) => true;
        public void Hide() { }
        public void Dispose() { }

        public void RaiseAll(AtlasAscendancyDetachReason reason)
        {
            NodeClicked?.Invoke(new AtlasAscendancyNodeClick(new AtlasAscendancyNode(OtherNode, "node", false), false, AtlasTreeClickMode.Allocate, 0));
            Attached?.Invoke();
            VisibleChanged?.Invoke(true);
            Detached?.Invoke(reason);
        }
    }

    private sealed class FakeChooser : IAtlasAscendancyChooser
    {
        public event Action<AtlasAscendancyChoice>? Confirmed;
        public event Action<AtlasAscendancyChooserCloseReason>? Closed;
        public AtlasAscendancyChooserRequest Request { get; } = new([AscendancyId]);
        public bool IsActive => false;
        public bool IsOpen => false;
        public string? LastError => null;
        public int Subscribers => Count(Confirmed) + Count(Closed);
        public void Dispose() { }

        public void RaiseAll(AtlasAscendancyChooserCloseReason reason)
        {
            Confirmed?.Invoke(new AtlasAscendancyChoice(AscendancyId, AtlasTreeClickMode.Allocate));
            Closed?.Invoke(reason);
        }
    }

    private static int Count(Delegate? handlers) => handlers?.GetInvocationList().Length ?? 0;

    private nint StockDelegate => field != 0 ? field : field = DelegateVtable();

    private nint ModDelegate => field != 0 ? field : field = DelegateVtable();

    // Slot 1 of a delegate returns the size of its entry.
    private nint DelegateVtable()
    {
        nint vtable = Memory(0x10);
        Write(vtable + 8, Stub(_ => 0x10));
        return vtable;
    }

    /// <summary>
    /// An event list with this many stock delegates in its inline buffer (-1: no buffer) and the stock grow function: a new
    /// buffer of <paramref name="grownBytes"/> bytes (0: nothing happens, -1: the buffer is lost).
    /// </summary>
    private nint EventList(int entries, int grownBytes)
    {
        const int inlineBytes = 0x68;
        nint list = Memory(0x100);
        Write(list + 8, entries < 0 ? 0 : list + 0x10);
        for (int i = 0; i < entries; i++)
        {
            Write(list + 0x10 + i * 0x10, StockDelegate);
        }

        On("ui.element_event_map_get", args =>
        {
            Write(args[1], args[0]);
            return args[1];
        });
        On("ui.event_list_grow", args =>
        {
            if (grownBytes != 0)
            {
                nint grown = 0;
                if (grownBytes > 0)
                {
                    grown = Memory(0x200);
                    Buffer.MemoryCopy((void*)(args[0] + 0x10), (void*)grown, 0x200, inlineBytes);
                    Write(args[0] + 0x10, grownBytes);
                }

                Write(args[0] + 8, grown);
            }

            return 0;
        });
        return list;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference AttachWithHandler(ScopedGameServices.TrackedAtlasAscendancyService service)
    {
        List<AtlasAscendancyNodeClick> target = [];
        IAtlasAscendancyWheel wheel = service.Register(new AtlasAscendancyDefinition(AscendancyId));
        wheel.NodeClicked += target.Add;
        Assert.True(wheel.Show(State()));
        TickUntilAttached(wheel);
        return new WeakReference(target);
    }

    private IAtlasAscendancyWheel ShowWheel()
    {
        IAtlasAscendancyWheel wheel = _service.Register(new AtlasAscendancyDefinition(AscendancyId));
        wheel.Detached += _detached.Add;
        Assert.True(wheel.Show(State()));
        return wheel;
    }

    private IAtlasAscendancyWheel Attach()
    {
        IAtlasAscendancyWheel wheel = ShowWheel();
        TickUntilAttached(wheel);
        return wheel;
    }

    private void TickUntilAttached(IAtlasAscendancyWheel wheel)
    {
        _service.Tick(); // installs the tracking hooks
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();
        Assert.True(wheel.IsAttached, $"{_service.Reason}: {_service.Detail} {wheel.LastError}");
    }

    // The stock ascendancy window with one entry; populate runs the two scoped hooks as the game does.
    private IAtlasAscendancyChooser OpenChooser()
    {
        _native.ChooserOn = true;
        nint game = Memory(0xc280);
        Write(game + 0xc278, Memory(0x10));
        _chooserWindow = Memory(0x300);
        Write(_chooserWindow + 0x2b8, game);
        nint ui = Memory(0x800);
        Write(ui + 0x7f0, _chooserWindow);
        Write(ui + 0x2c8, game);
        _bridge.SimulatedInGameUiHandle = ui;
        _bridge.SimulatedActivePanels = GamePanel.AtlasPassiveTree;

        nint trees = Memory(3 * 0x4b);
        Write(trees + 2 * 0x4b, Text("Atlas"));
        Write(trees + 2 * 0x4b + 0x43, Text("Metadata/AtlasSkillGraphs/AtlasSkillGraph"));
        nint treeTable = Table(trees, 3 * 0x4b);
        On("world.passive_tree_of_session", args =>
        {
            Write(args[1], trees);
            Write(args[1] + 8, treeTable);
            return args[1];
        });
        On("ui.set_visible", args =>
        {
            Marshal.WriteInt32(args[0] + 0x1e8, args[1] == 0 ? 0 : 1 << 11);
            return 0;
        });
        On("ui.ascendancy_selector_populate", args =>
        {
            nint tree = Memory(0x10);
            Write(tree, trees);
            Write(tree + 8, treeTable);
            HookContext treeRef = new(0);
            treeRef.Args[1] = (ulong)tree;
            _bridge.SimulateHookChainCall(Address("world.passive_tree_of_session"), treeRef);
            Assert.Equal(trees + 2 * 0x4b, Marshal.ReadIntPtr(tree));

            nint graph = Memory(0x10);
            Marshal.WriteInt32(graph, 1);
            _chooserEntry = Memory(0x620);
            _chooserPreview = Memory(0x1970);
            Write(_chooserPreview, Address(VtableAscendancyControl));
            Write(_chooserPreview + 0x1e0, _chooserEntry);
            Write(_chooserPreview + 0x648, graph);
            Write(_chooserEntry + 0x578, _ascendancy);
            Write(_chooserEntry + 0x600, _chooserPreview);
            HookContext buttons = new(0);
            buttons.Args[0] = (ulong)_chooserEntry;
            _bridge.SimulateHookChainCall(Address("ui.ascendancy_selector_entry_buttons"), buttons);

            nint entries = Memory(8);
            Write(entries, _chooserEntry);
            Write(args[0] + 0x2d8, entries);
            Write(args[0] + 0x2e0, entries + 8);
            Marshal.WriteInt32(args[0] + 0x1e8, 1 << 11);
            return 0;
        });

        IAtlasAscendancyChooser chooser = _service.ShowChooser(new AtlasAscendancyChooserRequest([AscendancyId]));
        _service.Tick(); // installs the tracking hooks
        SeeView("ui.passive_graph_update_ascendancy_wheel");
        _service.Tick();
        return chooser;
    }

    private static AtlasAscendancyWheelState State() => new([StartNode], [OtherNode], []);

    // Runs a hooked view function, as the game does when it builds or rebinds the view.
    private void SeeView(string function)
    {
        HookContext ctx = new(0);
        ctx.Args[0] = (ulong)_view;
        _bridge.SimulateHookChainCall(Address(function), ctx);
    }

    private HookContext Click(nint control, int graphId, int cluster = -1, string function = "ui.passive_graph_on_node_clicked_virtual")
    {
        nint row = Memory(PassiveRowSize);
        Marshal.WriteInt32(row + 0x30, graphId);
        nint node = Memory(0xa0);
        Write(node + 0x08, row);
        Marshal.WriteInt32(node + 0x90, cluster);
        nint widget = Memory(0x300);
        Write(widget + 0x298, node);
        HookContext ctx = new(0);
        ctx.Args[0] = (ulong)control;
        ctx.Args[1] = (ulong)widget;
        return _bridge.SimulateHookChainCall(Address(function), ctx);
    }

    // New Ascendancy and PassiveSkills tables, as after a reload of the client data.
    private void LoadTables()
    {
        _ascendancy = Memory(0x8d);
        Write(_ascendancy, Text(AscendancyId));
        nint ascendancyTable = Table(_ascendancy, 0x8d);
        _passives = Memory(2 * PassiveRowSize);
        for (int i = 0; i < 2; i++)
        {
            nint row = _passives + i * PassiveRowSize;
            Write(row, Text($"{AscendancyId}_{i}"));
            Marshal.WriteInt32(row + 0x30, StartNode + i);
            Write(row + 0x66, _ascendancy);
            Write(row + 0x6e, ascendancyTable);
            Marshal.WriteByte(row + 0x76, (byte)(i == 0 ? 1 : 0));
        }

        nint nodeRows = Memory(0x10);
        Write(nodeRows, _passives);
        Write(nodeRows + 8, Table(_passives, 2 * PassiveRowSize));
        Write(_view + 0x670, nodeRows);
        Write(_view + 0x678, nodeRows + 0x10);
    }

    private nint Table(nint rows, int size)
    {
        nint vector = Memory(0x10);
        Write(vector, rows);
        Write(vector + 8, rows + size);
        nint table = Memory(0x40);
        Write(table + 0x28, vector);
        return table;
    }

    private nint Address(string symbol) => _addresses.ResolveAddress(symbol);

    private static string AddressFile(string name)
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "data", "addresses", name)))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return Path.Combine(directory ?? throw new FileNotFoundException(name), "data", "addresses", name);
    }

    private void On(string function, Func<nint[], nint> body) => Register(Address(function), body);

    private nint Stub(Func<nint[], nint> body)
    {
        nint address = Memory(0x10);
        Register(address, body);
        return address;
    }

    private void Register(nint address, Func<nint[], nint> body) =>
        _bridge.RegisterNativeExStub(address, (args, _) =>
        {
            nint[] values = new nint[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                values[i] = (nint)args[i].RawBits;
            }

            return new NativeCallResult((ulong)body(values), 0);
        });

    private nint Memory(int size) => _bridge.AllocateSimulatedMemory(size);

    private nint Text(string value)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value + '\0');
        nint memory = Memory(bytes.Length); // nothing is readable after the terminator
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return memory;
    }

    private static void Write(nint address, nint value) => Marshal.WriteIntPtr(address, value);
}
