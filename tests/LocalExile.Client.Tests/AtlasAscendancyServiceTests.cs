using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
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

    private const int VtableGraphControl = 0x3183b50;
    private const int VtableAscendancyControl = 0x3180f20;
    private const int VtableAtlasAllocation = 0x35c1670;
    private const int VtableAtlasPanel = 0x3154e38;
    private const int ImageSize = 0x35c2000;
    private const int PassiveRowSize = 0x162;

    private static readonly AtlasAscendancyNative.Fn[] Functions = [.. AtlasAscendancyNative.RequiredFunctions, .. AtlasAscendancyNative.ChooserFunctions];

    private readonly nint _image = (nint)NativeMemory.AllocZeroed(ImageSize);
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
        foreach (AtlasAscendancyNative.Fn fn in Functions)
        {
            byte[] code = Convert.FromHexString(fn.Bytes);
            Marshal.Copy(code, 0, _image + (nint)fn.Rva, code.Length);
        }

        nint graph = Memory(0x10);
        Marshal.WriteInt32(graph, 1);
        nint panel = Memory(0x300);
        Write(panel, _image + VtableAtlasPanel);
        nint allocation = Memory(0x10);
        Write(allocation, _image + VtableAtlasAllocation);

        _view = Memory(0x1a00);
        Write(_view, _image + VtableGraphControl);
        Write(_view + 0x1e0, panel);
        Write(_view + 0x640, Memory(0x10));
        Write(_view + 0x648, graph);
        Marshal.WriteInt32(_view + 0x7d4, 1);
        LoadTables();

        // View and wheel virtual functions the attach calls.
        Write(_image + VtableGraphControl + 0x378, Stub(_ => allocation));
        Write(_image + VtableAscendancyControl + 0x58, Stub(_ => 0));
        Write(_image + VtableAscendancyControl + 0x2a8, Stub(_ => 0));

        nint pool = Memory(0x10);
        nint poolVtable = Memory(0x10);
        Write(pool, poolVtable);
        Write(poolVtable + 8, Stub(args => Memory((int)args[1])));
        nint poolHolder = Memory(0x10);
        Write(poolHolder, pool);
        On("ui.control_pool", _ => poolHolder);
        On("UiPool::ForSize", _ => pool);
        On("PassiveSkillGraph::FindNode", _ => 1);
        On("FindAscendancyStartRow", args =>
        {
            Write(args[0], _passives);
            return args[0];
        });
        On("PassiveSkillGraphControlAscendancy::ctor", args =>
        {
            Write(args[0], _image + VtableAscendancyControl);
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
        On("PassiveSkillGraphView::BindAllocation", args =>
        {
            Write(args[0] + 0x728, args[1]);
            return 0;
        });
        On("PassiveSkillGraphView::RemoveAscendancyWheel", args =>
        {
            Write(args[0] + 0x1650, 0);
            return 0;
        });

        _native = new AtlasAscendancyNative(_bridge, _image, (_, _, message) => _log.Add(message));
        _service = new AtlasAscendancyService(_native, (_, _, _) => { });
    }

    public void Dispose()
    {
        _service.Dispose();
        _bridge.Dispose();
        NativeMemory.Free((void*)_image);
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
        _bridge.SimulateVtableHookChainCall(_image + VtableAscendancyControl, 8, dtor);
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
        SeeView("PassiveSkillGraphView::SetClientInstanceSession");
        Write(_view, _image + VtableGraphControl);
        SeeView("PassiveSkillGraphView::SetClientInstanceSession");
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
        SeeView("PassiveSkillGraphView::UpdateAscendancyWheel");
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
        Write(preview, _image + VtableAscendancyControl);
        Write(preview + 0x648, graph);

        Assert.Equal(swallowed, Click(preview, OtherNode).SkipOriginal);
    }

    [Fact]
    public void ClickOnTheAtlasView_IsSwallowedOnlyForWheelNodes()
    {
        Attach();
        nint characterTree = Memory(0x1970);
        Write(characterTree, _image + VtableGraphControl);
        Write(characterTree + 0x648, Memory(0x10)); // graph kind 0

        Assert.True(Click(_view, OtherNode).SkipOriginal);
        Assert.True(Click(_view, OtherNode, function: "PassiveSkillGraphView::OnNodeClicked").SkipOriginal);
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
        Assert.True(_bridge.SimulateHookChainCall(Address("AscendancyClassSelectorWindow::OnAscend"), confirm).SkipOriginal);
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
        Assert.True(_bridge.SimulateHookChainCall(Address("AscendancyClassSelectorWindow::OnAscend"), confirm).SkipOriginal);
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
        SeeView("PassiveSkillGraphView::UpdateAscendancyWheel");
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
        On("PassiveSkillTreeOfSession", args =>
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
        On("AscendancyClassSelectorWindow::Populate", args =>
        {
            nint tree = Memory(0x10);
            Write(tree, trees);
            Write(tree + 8, treeTable);
            HookContext treeRef = new(0);
            treeRef.Args[1] = (ulong)tree;
            _bridge.SimulateHookChainCall(Address("PassiveSkillTreeOfSession"), treeRef);
            Assert.Equal(trees + 2 * 0x4b, Marshal.ReadIntPtr(tree));

            nint graph = Memory(0x10);
            Marshal.WriteInt32(graph, 1);
            _chooserEntry = Memory(0x620);
            _chooserPreview = Memory(0x1970);
            Write(_chooserPreview, _image + VtableAscendancyControl);
            Write(_chooserPreview + 0x1e0, _chooserEntry);
            Write(_chooserPreview + 0x648, graph);
            Write(_chooserEntry + 0x578, _ascendancy);
            Write(_chooserEntry + 0x600, _chooserPreview);
            HookContext buttons = new(0);
            buttons.Args[0] = (ulong)_chooserEntry;
            _bridge.SimulateHookChainCall(Address("AscendancyClassSelectorEntry::BuildButtons"), buttons);

            nint entries = Memory(8);
            Write(entries, _chooserEntry);
            Write(args[0] + 0x2d8, entries);
            Write(args[0] + 0x2e0, entries + 8);
            Marshal.WriteInt32(args[0] + 0x1e8, 1 << 11);
            return 0;
        });

        IAtlasAscendancyChooser chooser = _service.ShowChooser(new AtlasAscendancyChooserRequest([AscendancyId]));
        _service.Tick(); // installs the tracking hooks
        SeeView("PassiveSkillGraphView::UpdateAscendancyWheel");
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

    private HookContext Click(nint control, int graphId, int cluster = -1, string function = "PassiveSkillGraphView::OnNodeClicked (vfunc +0x398)")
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

    private nint Address(string function) =>
        _image + (nint)Functions.Single(fn => fn.Name == function).Rva;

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
        nint memory = Memory((bytes.Length + 63) / 64 * 64); // the host reads 64 bytes at a time
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return memory;
    }

    private static void Write(nint address, nint value) => Marshal.WriteIntPtr(address, value);
}
