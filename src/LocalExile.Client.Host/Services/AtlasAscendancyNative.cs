using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Native half of <see cref="AtlasAscendancyService"/> for client 3.29.3d (build 328228): attaches the stock ascendancy
/// wheel (<c>PassiveSkillGraphControlAscendancy</c>) to the main Atlas passive tree view and answers the Atlas allocation's
/// node queries for the wheel's graph ids from the state the service publishes. It holds no allocation rules.
/// </summary>
/// <remarks>
/// <para>Every function it hooks or calls is checked against pinned bytes, and every vtable slot against its expected
/// target, before anything is installed; any mismatch leaves the service unavailable.</para>
/// <para>Hooks only read memory, answer queries from an immutable snapshot and queue facts. Attaching, removing, refreshing
/// and placing the wheel happen in <see cref="AtlasAscendancyService.Tick"/> on the frame drain.</para>
/// <para>Tracking hooks (wheel update, session, wheel destructor) are installed when the first wheel is registered; the
/// click hooks before the first wheel is attached or the choice window is filled; the query and highlight hooks when the
/// first wheel is attached, after the click hooks. Clicks on any wheel over the Atlas graph are swallowed, and so are clicks
/// on the Atlas view for every id that has been part of an attached wheel, for the rest of the process (fail closed). So a
/// wheel node never reaches the stock Atlas allocation.</para>
/// </remarks>
internal sealed unsafe partial class AtlasAscendancyNative : IDisposable
{
    private const string Category = "atlas-ascendancy";

    // ---- 3.29.3d (328228) code, RVA + pinned bytes (offset into the function) ----
    internal readonly record struct Fn(string Name, uint Rva, string Bytes, int Offset = 0);

    private static readonly Fn UpdateWheel = new("PassiveSkillGraphView::UpdateAscendancyWheel", 0x099e320, "488bc448895820555657415441554156");
    private static readonly Fn FindStartRow = new("FindAscendancyStartRow", 0x0982e40, "48895c24084889742410574156415748");
    private static readonly Fn SetSession = new("PassiveSkillGraphView::SetClientInstanceSession", 0x098c230, "48895c24204889542410555657415441");
    private static readonly Fn WheelCtor = new("PassiveSkillGraphControlAscendancy::ctor", 0x0983c90, "48895c241048894c2408555657415641");
    private static readonly Fn ControlPool = new("ui.control_pool", 0x18b6d20, "48895c24104889742418574883ec3033");
    private static readonly Fn PoolForSize = new("UiPool::ForSize", 0x18b6a00, "4881fa980200000f84a40000004881fa");
    private static readonly Fn AddChild = new("ui.add_child", 0x18b5b10, "4c8944241853574883ec38488b411049");
    private static readonly Fn SetFlag19 = new("UIElement::SetFlag19", 0x18b1150, "48895c2408574883ec30488bd9448b81");
    private static readonly Fn BindAllocation = new("PassiveSkillGraphView::BindAllocation", 0x09956d0, "48895c24184889542410555657415441");
    private static readonly Fn FindGraphNode = new("PassiveSkillGraph::FindNode", 0x1f14be0, "40534883ec20488bd94c8bc24883c120");
    private static readonly Fn RemoveWheel = new("PassiveSkillGraphView::RemoveAscendancyWheel", 0x099f300, "40574883ec20488b9150160000488bf9");
    private static readonly Fn RefreshNodes = new("PassiveSkillGraphView::RefreshNodes", 0x0996030, "48895424105355565741544155415641574881ec88000000");
    // The two click entries share their first bytes; both are pinned by address.
    private static readonly Fn NodeClicked = new("PassiveSkillGraphView::OnNodeClicked", 0x0999550, "48895c241048896c24184889742420574883ec40488bea48");
    private static readonly Fn NodeClickedVirtual = new("PassiveSkillGraphView::OnNodeClicked (vfunc +0x398)", 0x0999410, "48895c241048896c24184889742420574883ec40488bea48");
    // (ctrl, allocation, node widget) -> byte: the "can allocate" glow of a node widget.
    private static readonly Fn NodeHighlight = new("PassiveSkillGraphView::NodeCanAllocateHighlight", 0x0993060, "48895c240848896c2410488974241857415641574883ec40");

    internal static readonly Fn[] RequiredFunctions =
    [
        UpdateWheel, FindStartRow, SetSession, WheelCtor, ControlPool, PoolForSize, AddChild, SetFlag19, BindAllocation,
        FindGraphNode, RemoveWheel, RefreshNodes, NodeClicked, NodeClickedVirtual, NodeHighlight,
    ];

    // Native UI: the stock ascendancy button (built like UpdateAscendancyWheel builds it for the
    // character tree) and an "Ascendancy Points Left" box cloned from the Atlas header's points box (like the character
    // panel's constructor clones it). A mismatch disables only the native UI.
    private static readonly Fn ButtonCtor = new("PassiveSkillGraphAscendancyButton::ctor", 0x0985900, "48895c241048896c2418488974242048894c240857415441");
    private static readonly Fn ToggleWheel = new("PassiveSkillGraphView::ToggleAscendancyWheel", 0x0998ca0, "4055535657488d6c24c14881ecf8000000488bf9488b8950");
    private static readonly Fn DatCache = new("DatFileCache::Instance", 0x21d6540, "4883ec2865488b042558000000b910000000488b008b0c01");
    private static readonly Fn DatTableGet = new("DatFileCache::GetTable (UIArtAscendancy)", 0x09c7450, "48895c24184c894c24205556574154415541564157488bec");
    private static readonly Fn RowsOf = new("DatTableRef::Rows", 0x01297c0, "48895c2408574883ec20488b39488bd94885ff74");
    private static readonly Fn RemoveChild = new("ui.remove_child", 0x18b5e60, "40574883ec204c8bc2488bf9488b5110488b4908");
    private static readonly Fn CentreVertically = new("UIElement::CentreVerticallyInParent", 0x18b1b10, "488bc4534883ec7080b96001000000488bd9");

    private static readonly Fn[] NativeUiFunctions = [ButtonCtor, ToggleWheel, DatCache, DatTableGet, RowsOf, RemoveChild, CentreVertically];

    // Button click sounds: UpdateAscendancyWheel appends a "UIClick2Down" delegate to the button's press event (+0xa3)
    // and a "UIClick2Up" delegate to its release event (+0xa4). Those per-element event lists live in a global map keyed
    // by the event byte's address (FUN_14019b110, create flag); the UIElement destructor erases the keys. A
    // mismatch leaves the button silent and everything else on.
    private static readonly Fn EventMapGet = new("ui.element_event_map_get", 0x019b110, "48895c241848897424204889542410555741544156415748");
    private static readonly Fn EventListGrow = new("ui.event_list_grow", 0x0152430, "4056574883ec48488b7108488bf948895c246048896c2468");
    private static readonly Fn DelegateEntrySize = new("ui.delegate_entry_size", 0x012b330, "b810000000c3");

    private static readonly Fn[] ButtonSoundFunctions = [EventMapGet, EventListGrow, DelegateEntrySize];

    private const uint VtableSoundDownDelegate = 0x317f788; // slot 3 = FUN_1409cc8e0, plays "UIClick2Down"
    private const uint VtableSoundUpDelegate = 0x3180470;   // slot 3 = FUN_1409cc830, plays "UIClick2Up"
    private const uint SoundDownRva = 0x09cc8e0;
    private const uint SoundUpRva = 0x09cc830;
    private const int ElemPressEvent = 0xa3;
    private const int ElemReleaseEvent = 0xa4;
    private const int EventListBegin = 0x08;
    private const int EventListInline = 0x10;
    private const long EventListInlineCapacity = 0x68;
    private const int DelegateEntryBytes = 0x10;            // {vtable, capture}; a null vtable ends the list

    // ---- 3.29.3d vtable slots ----
    private enum Query : byte { CanAllocate, Refundable, RefundableWithPoints, IsAllocated, CanRefund }

    private readonly record struct Slot(Query Query, uint Index, uint TargetRva);

    // AtlasPassiveAllocation vtable 0x1435c1670. Only queries are answered; the staging slots (2 Allocate, 3 Refund,
    // 4 gold respec) stay stock: they refuse a wheel node on their own (Phase 2 F15/F4) and clicks never reach them.
    private static readonly Slot[] QuerySlots =
    [
        new(Query.CanAllocate, 5, 0x1ef4840),
        new(Query.Refundable, 6, 0x1ef5a00),
        new(Query.RefundableWithPoints, 7, 0x1ef5a30),
        new(Query.IsAllocated, 11, 0x1ef4ab0),
        new(Query.CanRefund, 12, 0x1ef4b20),
    ];

    private const uint WheelDtorSlot = 8;           // vtable +0x40 of PassiveSkillGraphControlAscendancy
    private const uint WheelDtorRva = 0x0983fb0;

    // ---- 3.29.3d data ----
    private const uint VtableGraphControl = 0x3183b50;      // PassiveSkillGraphControl (main tree control)
    private const uint VtableAscendancyControl = 0x3180f20; // PassiveSkillGraphControlAscendancy
    private const uint VtableAtlasAllocation = 0x35c1670;   // AtlasPassiveAllocation
    private const uint VtableAtlasPanel = 0x3154e38;        // ui.vtable_atlas_passive_panel

    // The tree-control constructor (FUN_1409875c0) gives every control over the Atlas graph (graph type 1) the Atlas start
    // compass (an image child moved to (-602, -613)) and the point-count box (FUN_140993540, kept at +0x1360). The view draws
    // its own; the wheel's copies sit at the wheel's local origin, i.e. off the wheel by (wheel centre - group centre).
    private const uint VtableImageElement = 0x3033598;      // FUN_14014b0e0 generic image element
    private const int ImageMoveBySlot = 21;                 // +0xa8 = FUN_1418b1db0, pos += delta
    private const uint ImageMoveByRva = 0x18b1db0;
    private const int TreeAtlasPointsBox = 0x1360;          // AtlasPassivePointBackground holding the point-count label (+0x1368)
    private const float AtlasStartArtX = -602f;
    private const float AtlasStartArtY = -613f;

    private const int ViewChildren = 0xb8;
    private const int ViewChildrenBegin = 0xc0;
    private const int ViewChildrenEnd = 0xc8;
    private const int ViewSession = 0x640;
    private const int ViewGraph = 0x648;
    private const int ViewNodeRows = 0x670;
    private const int ViewAllocation = 0x728;
    private const int ViewFlags = 0x7d4;                    // view ctor param_4; bit0 = main tree (drops ascendancy rows)
    private const int ViewWheel = 0x1650;
    private const int ViewGetAllocationSlot = 0x378;
    private const int CtrlMode = 0x17b8;                    // 0 allocate, 1 refund, 2 gold respec

    private const int ElemPosX = 0x150;
    private const int ElemPosY = 0x154;
    private const int ElemLockX = 0x158;
    private const int ElemLockY = 0x160;
    private const int ElemScale = 0x168;
    private const int ElemParent = 0x1e0;
    private const int ElemFlags = 0x1e8;                    // bit 11 = visible
    private const int ElemWidth = 0x268;
    private const int ElemHeight = 0x26c;
    private const int ElemSetScaleSlot = 0x58;
    private const int ElemOnPosChangedSlot = 0x2a8;

    private const int WheelSize = 0x1970;
    private const int WidgetGraphNode = 0x298;
    private const int NodeRefSize = 0x18;
    private const int NodeRefId = 0x10;
    private const int NodeRefCluster = 0x12;
    private const int NodeRow = 0x08;
    private const int NodeClusterIndex = 0x90;              // -1 on main-graph nodes

    private const int TableRows = 0x28;
    private const int TableRefCount = 0x3c;
    private const int PassiveRowSize = 0x162;
    private const int PassiveId = 0x00;
    private const int PassiveGraphId = 0x30;
    private const int PassiveAscendancyRow = 0x66;
    private const int PassiveAscendancyTable = 0x6e;
    private const int PassiveIsAscStart = 0x76;
    private const int AscendancyRowSize = 0x8d;
    private const int AscendancyId = 0x00;

    // Native UI data (3.29.3d).
    private const uint UiArtAscendancyKey = 0x3185128;      // L"Data/UIArtAscendancy.dat" (.rdata), the key UpdateAscendancyWheel uses
    private const int UiArtAscendancyKeyLength = 0x18;
    private const string UiArtAscendancyKeyText = "Data/UIArtAscendancy.dat";
    private const int UiArtAscendancyRowSize = 0x74;
    private const uint DatRefState = 0x3a6b028;             // u32 the game stores at table+0x38 when it takes a row reference
    private const int TableState = 0x38;
    private const uint VtableAscendancyButton = 0x3184170; // PassiveSkillGraphAscendancyButton
    private const int ButtonSize = 0x340;
    private const uint ButtonColour = 0x80ff0000;          // UpdateAscendancyWheel: (button+0x228)->vt+8
    private const int ViewButton = 0x1658;
    private const int ElemColour = 0x228;
    private const int ElemWidthSlot = 0x70;                 // float()
    private const int ElemSizeSlot = 0x80;                  // float*(float* out) -> {w, h}
    private const int ElemCloneSlot = 0xc0;                 // shallow clone (no children)
    private const int PanelView = 0x4c8;
    private const int PanelHeaderRow = 0x400;
    private const int PanelPointsBox = 0x408;
    private const int PanelPointsLabel = 0x410;
    private const int PanelRefundBox = 0x418;
    private const int PanelGoldBox = 0x428;
    private const int PanelRefundToggle = 0x448;
    private const float HeaderGap = 15f;                    // DAT_1436ae4a8, the gap FUN_1409dea10 leaves between header boxes
    private static readonly int[] HeaderBoxes = [PanelPointsBox, PanelRefundBox, PanelGoldBox, PanelRefundToggle];

    internal const float DefaultCentreX = 0f;
    // 1500: with the stock button on the wheel's top edge (graph y 850) the compass, its point label, the button and the
    // wheel do not overlap at any zoom, and the panned view still reaches the whole wheel (live NB3-NB5, 3.29.3d).
    internal const float DefaultCentreY = 1500f;

    internal const byte FlagNode = 1;
    internal const byte FlagAllocated = 2;
    internal const byte FlagAllocatable = 4;
    internal const byte FlagRefundable = 8;

    private readonly INativeBridge _bridge;
    private readonly nint _image;
    private readonly Action<string, string, string> _log;
    private readonly object _installGate = new();
    private readonly List<ulong> _trackingHooks = [];
    private readonly List<ulong> _clickHooks = [];
    private readonly List<ulong> _wheelHooks = [];
    private readonly ulong[] _swallow = new ulong[65536 / 64];
    private readonly ConcurrentQueue<ClickFact> _clicks = new();
    private volatile bool _trackingInstalled;
    private volatile bool _clickHooksInstalled;
    private volatile bool _wheelHooksInstalled;
    private volatile HookSnapshot? _snap;
    private nint _view;          // the main Atlas view, seen by the tracking hooks or found under the Atlas panel
    private int _discoverWait;   // frames until the next search under the Atlas panel
    private nint _liveWheel;     // the wheel this backend attached
    private int _wheelDestroyed;
    private int _viewDestroyed;
    private string? _fault;
    private nint _checkedView;
    private bool _checkedViewOk;
    private int _busy;
    private readonly Dictionary<string, string> _lastWait = new(StringComparer.Ordinal);
    private bool _disposed;

    // Native UI, game thread only (except _buttonClicked).
    private volatile bool _nativeUi;
    private bool _buttonSounds;
    private nint _button;
    private nint _buttonView;
    private IDisposable? _buttonClick;
    private int _buttonClicked;
    private nint _box;
    private nint _boxLabel;
    private nint _boxPanel;
    private nint _boxRow;

    private bool _hideStartArt;  // the image element vtable checked out; hide the wheel's copies of the Atlas start art
    private nint _startArtWheel; // the wheel _startArt/_pointsArt belong to
    private nint _startArt;
    private nint _pointsArt;
    private string? _boxText;

    /// <summary>No checks; use <see cref="TryCreate"/> outside tests.</summary>
    internal AtlasAscendancyNative(INativeBridge bridge, nint image, Action<string, string, string> log)
    {
        _bridge = bridge;
        _image = image;
        _log = log;
    }

    /// <summary>Whether the stock button and the header points box are enabled (bytes checked, no fault).</summary>
    internal bool NativeUi => _nativeUi;

    /// <summary>Checks build, bytes and slots; returns the backend or <see langword="null"/> with the reason.</summary>
    internal static AtlasAscendancyNative? TryCreate(
        INativeBridge bridge,
        IAddressLibrary addresses,
        Action<string, string, string> log,
        out AtlasAscendancyUnavailable reason,
        out string detail)
    {
        if (bridge is not NativeShimBridge shim || addresses.ImageBase == 0)
        {
            reason = AtlasAscendancyUnavailable.NotSupported;
            detail = "needs the native shim";
            return null;
        }

        if (addresses.Build != ClientBuildId.Build3293d)
        {
            reason = AtlasAscendancyUnavailable.UnsupportedClientBuild;
            detail = $"client {addresses.BuildVersion} has no Atlas ascendancy addresses (3.29.3d only)";
            return null;
        }

        AtlasAscendancyNative native = new(bridge, addresses.ImageBase, log);
        foreach (Fn fn in RequiredFunctions)
        {
            if (!native.MatchesBytes(fn, out string actual))
            {
                reason = AtlasAscendancyUnavailable.SignatureMismatch;
                detail = $"{fn.Name} 0x{0x140000000 + fn.Rva:x} +0x{fn.Offset:x} has {actual}, expected {fn.Bytes}";
                return null;
            }
        }

        foreach (Slot slot in QuerySlots)
        {
            if (!native.SlotMatches(VtableAtlasAllocation, slot.Index, slot.TargetRva, out nint actual))
            {
                reason = AtlasAscendancyUnavailable.SignatureMismatch;
                detail = $"Atlas allocation vtable slot {slot.Index} ({slot.Query}) is 0x{(ulong)actual:x}, expected 0x{0x140000000 + slot.TargetRva:x}";
                return null;
            }
        }

        if (!native.SlotMatches(VtableAscendancyControl, WheelDtorSlot, WheelDtorRva, out nint dtorActual))
        {
            reason = AtlasAscendancyUnavailable.SignatureMismatch;
            detail = $"wheel vtable slot {WheelDtorSlot} is 0x{(ulong)dtorActual:x}, expected 0x{0x140000000 + WheelDtorRva:x}";
            return null;
        }

        // The shim's SetGraph detour treats the last control bound to the Atlas allocation as the Atlas renderer; binding the
        // wheel would move LECE's cluster renderer off the tree, so the shim skips the wheel's vtable.
        if (!shim.SupportsAtlasRendererSkip)
        {
            reason = AtlasAscendancyUnavailable.NativeSupportMissing;
            detail = "the native shim cannot keep the Atlas cluster renderer off the wheel (nm_atlas_set_renderer_skip_vtable missing)";
            return null;
        }

        NmStatus skipStatus = shim.SetAtlasRendererSkipVtable(addresses.ImageBase + (nint)VtableAscendancyControl);
        if (skipStatus != NmStatus.Ok)
        {
            reason = AtlasAscendancyUnavailable.NativeSupportMissing;
            detail = $"nm_atlas_set_renderer_skip_vtable failed ({skipStatus})";
            return null;
        }

        native._hideStartArt = native.SlotMatches(VtableImageElement, ImageMoveBySlot, ImageMoveByRva, out nint moveBy);
        if (!native._hideStartArt)
        {
            log("WARN", Category, $"image element vtable slot {ImageMoveBySlot} is 0x{(ulong)moveBy:x}, expected 0x{0x140000000 + ImageMoveByRva:x}; the wheels keep their copy of the Atlas start art");
        }

        string? nativeUiProblem = native.CheckNativeUi();
        native._nativeUi = nativeUiProblem is null;
        string nativeUiDetail = nativeUiProblem is null ? "native UI on" : "native UI off";
        if (nativeUiProblem is not null)
        {
            log("WARN", Category, $"native UI (button, points box) disabled: {nativeUiProblem}");
        }
        else
        {
            string? soundProblem = native.CheckButtonSounds();
            native._buttonSounds = soundProblem is null;
            nativeUiDetail += soundProblem is null ? " (button sounds)" : " (button silent)";
            if (soundProblem is not null)
            {
                log("WARN", Category, $"stock button click sounds disabled: {soundProblem}");
            }
        }

        native.CheckFrameRows();

        string? chooserProblem = native.CheckChooser();
        native._chooserOn = chooserProblem is null;
        if (chooserProblem is not null)
        {
            log("WARN", Category, $"native chooser disabled: {chooserProblem}");
        }

        reason = AtlasAscendancyUnavailable.None;
        detail = $"3.29.3d, image 0x{(ulong)addresses.ImageBase:x}, {nativeUiDetail}, chooser {(native._chooserOn ? "on" : "off")}";
        return native;
    }

    /// <summary>Checks the native UI functions and data; returns the first mismatch or <see langword="null"/>.</summary>
    private string? CheckNativeUi()
    {
        foreach (Fn fn in NativeUiFunctions)
        {
            if (!MatchesBytes(fn, out string actual))
            {
                return $"{fn.Name} 0x{0x140000000 + fn.Rva:x} has {actual}, expected {fn.Bytes}";
            }
        }

        byte[] expected = Encoding.Unicode.GetBytes(UiArtAscendancyKeyText);
        byte[] buffer = new byte[expected.Length];
        if (expected.Length != UiArtAscendancyKeyLength * 2
            || !_bridge.TryReadMemory(_image + (nint)UiArtAscendancyKey, buffer) || !buffer.AsSpan().SequenceEqual(expected))
        {
            return $"the UIArtAscendancy key at 0x{0x140000000 + UiArtAscendancyKey:x} is not \"{UiArtAscendancyKeyText}\"";
        }

        return TryReadPtr(_image + (nint)VtableAscendancyButton, out nint slot0) && slot0 != 0
            ? null
            : $"the ascendancy button vtable 0x{0x140000000 + VtableAscendancyButton:x} is unreadable";
    }

    /// <summary>Checks the click-sound functions and delegate vtables; returns the first mismatch or <see langword="null"/>.</summary>
    private string? CheckButtonSounds()
    {
        foreach (Fn fn in ButtonSoundFunctions)
        {
            if (!MatchesBytes(fn, out string actual))
            {
                return $"{fn.Name} 0x{0x140000000 + fn.Rva:x} has {actual}, expected {fn.Bytes}";
            }
        }

        foreach ((uint vtable, uint play) in new[] { (VtableSoundDownDelegate, SoundDownRva), (VtableSoundUpDelegate, SoundUpRva) })
        {
            bool sizeOk = SlotMatches(vtable, 1, DelegateEntrySize.Rva, out nint size);
            bool callOk = SlotMatches(vtable, 3, play, out nint call);
            if (!sizeOk || !callOk)
            {
                return $"sound delegate vtable 0x{0x140000000 + vtable:x} slots 1/3 are 0x{(ulong)size:x}/0x{(ulong)call:x}";
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ installation

    /// <summary>Installs the tracking hooks (once). Throws when an install fails; the hooks installed so far are removed.</summary>
    internal void EnsureTracking()
    {
        if (_trackingInstalled)
        {
            return;
        }

        lock (_installGate)
        {
            if (_trackingInstalled || _disposed)
            {
                return;
            }

            try
            {
                _trackingHooks.Add(_bridge.InstallVtableHookChain(_image + (nint)VtableAscendancyControl, WheelDtorSlot, HookPhase.Pre, 0, OnWheelDtorPre));
                _trackingHooks.Add(_bridge.InstallInlineHookChainAt(At(UpdateWheel), UpdateWheel.Bytes, HookPhase.Post, 0, OnUpdateWheelPost));
                _trackingHooks.Add(_bridge.InstallInlineHookChainAt(At(SetSession), SetSession.Bytes, HookPhase.Post, 0, OnSetSessionPost));
            }
            catch
            {
                RemoveHooks(_trackingHooks);
                throw;
            }

            InstallFrameHooks();
            _trackingInstalled = true;
        }
    }

    /// <summary>Installs the click hooks (once): before a wheel is attached and before the choice window shows its previews.</summary>
    private void EnsureClickHooks()
    {
        if (_clickHooksInstalled)
        {
            return;
        }

        lock (_installGate)
        {
            if (_clickHooksInstalled || _disposed)
            {
                return;
            }

            try
            {
                _clickHooks.Add(_bridge.InstallInlineHookChainAt(At(NodeClickedVirtual), NodeClickedVirtual.Bytes, HookPhase.Pre, 0, OnClickPre));
                _clickHooks.Add(_bridge.InstallInlineHookChainAt(At(NodeClicked), NodeClicked.Bytes, HookPhase.Pre, 0, OnClickPre));
            }
            catch
            {
                RemoveHooks(_clickHooks);
                throw;
            }

            _clickHooksInstalled = true;
        }
    }

    /// <summary>Installs the click hooks, then the query and highlight hooks (once).</summary>
    private void EnsureWheelHooks()
    {
        EnsureClickHooks();
        if (_wheelHooksInstalled)
        {
            return;
        }

        lock (_installGate)
        {
            if (_wheelHooksInstalled || _disposed)
            {
                return;
            }

            try
            {
                foreach (Slot slot in QuerySlots)
                {
                    Query query = slot.Query;
                    _wheelHooks.Add(_bridge.InstallVtableHookChain(_image + (nint)VtableAtlasAllocation, slot.Index, HookPhase.Pre, 0, ctx => OnStateQuery(ctx, query)));
                }

                _wheelHooks.Add(_bridge.InstallInlineHookChainAt(At(NodeHighlight), NodeHighlight.Bytes, HookPhase.Pre, 0, OnHighlightPre));
            }
            catch
            {
                RemoveHooks(_wheelHooks);
                throw;
            }

            _wheelHooksInstalled = true;
        }
    }

    private void RemoveHooks(List<ulong> hooks)
    {
        for (int i = hooks.Count - 1; i >= 0; i--)
        {
            try
            {
                _bridge.RemoveHook(hooks[i]);
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"hook 0x{hooks[i]:x} removal failed: {ex.Message}");
            }
        }

        hooks.Clear();
    }

    public void Dispose()
    {
        lock (_installGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        nint wheel = Volatile.Read(ref _liveWheel);
        HookSnapshot? snap = _snap;
        _snap = null;
        bool keepClicks = wheel != 0;
        if (wheel != 0 && snap is not null && _bridge.IsOnGameThread)
        {
            try
            {
                Remove(snap.View, wheel);
                keepClicks = false;
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"wheel removal at shutdown failed: {ex.Message}");
            }
        }

        if (_box != 0 && _bridge.IsOnGameThread)
        {
            try
            {
                UpdatePointsBox(_boxPanel != 0 && TryReadPtr(_boxPanel + PanelView, out nint boxView) ? boxView : 0, null);
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"points box removal at shutdown failed: {ex.Message}");
            }
        }

        DropButton();
        keepClicks |= !DisposeChooser();

        // Query/highlight hooks go first, then the click hooks; those stay with a wheel or window that could not be removed.
        RemoveHooks(_wheelHooks);
        if (!keepClicks)
        {
            RemoveHooks(_clickHooks);
        }

        RemoveHooks(_frameHooks);
        RemoveHooks(_trackingHooks);
    }

    // ------------------------------------------------------------------ facts for the service

    /// <summary>Takes the first hook fault, if any.</summary>
    internal bool TryTakeFault(out string message)
    {
        string? fault = Interlocked.Exchange(ref _fault, null);
        message = fault ?? "";
        return fault is not null;
    }

    /// <summary>True once after the game destroyed the tracked view, even if a new one already took its address.</summary>
    internal bool TakeViewDestroyed() => Interlocked.Exchange(ref _viewDestroyed, 0) == 1;

    internal bool TryTakeClick(out ClickFact click) => _clicks.TryDequeue(out click);

    /// <summary>True once after the game destroyed the attached wheel (view closed or destroyed).</summary>
    internal bool TakeWheelDestroyed() => Interlocked.Exchange(ref _wheelDestroyed, 0) == 1;

    internal void Publish(HookSnapshot? snapshot)
    {
        if (snapshot is not null)
        {
            for (int i = 0; i < snapshot.Flags.Length; i++)
            {
                if ((snapshot.Flags[i] & FlagNode) != 0)
                {
                    Swallow(snapshot.MinId + i);
                }
            }
        }

        _snap = snapshot;
    }

    private void Swallow(int id) => Interlocked.Or(ref _swallow[id >> 6], 1UL << (id & 63));

    private bool IsSwallowed(ushort id) => (Volatile.Read(ref _swallow[id >> 6]) & (1UL << (id & 63))) != 0;

    /// <summary>The main Atlas view, when it is ready for a wheel (session, allocation and node rows present).</summary>
    internal bool TryGetView(out AtlasView view, out string? notReady)
    {
        view = default;
        nint v = Volatile.Read(ref _view);
        if (v == 0)
        {
            v = DiscoverView();
        }

        if (v == 0)
        {
            notReady = "no Atlas passive tree view seen yet";
            return false;
        }

        if (!IsMainAtlasView(v, out nint graph, out nint session))
        {
            Interlocked.CompareExchange(ref _view, 0, v);
            ForgetViewCheck();
            notReady = "the Atlas passive tree view is gone";
            return false;
        }

        if (!CheckViewOnce(v))
        {
            notReady = $"view 0x{(ulong)v:x} failed the main Atlas view check";
            return false;
        }

        if (session == 0)
        {
            notReady = "the Atlas view has no session";
            return false;
        }

        if (!TryReadPtr(v + ViewNodeRows, out nint rowsBegin) || !TryReadPtr(v + ViewNodeRows + 8, out nint rowsEnd) || rowsBegin == 0 || rowsEnd <= rowsBegin)
        {
            notReady = "the Atlas view has no node rows yet";
            return false;
        }

        if (!TryReadPtr(v, out nint vtable) || !TryReadPtr(vtable + ViewGetAllocationSlot, out nint getAllocation))
        {
            notReady = "the Atlas view vtable is unreadable";
            return false;
        }

        nint allocation = (nint)Invoke(getAllocation, v);
        if (allocation == 0 || !TryReadPtr(allocation, out nint allocationVtable) || allocationVtable != _image + (nint)VtableAtlasAllocation)
        {
            notReady = $"view allocation 0x{(ulong)allocation:x} is not the Atlas allocation";
            return false;
        }

        view = new AtlasView(v, graph, session, allocation);
        notReady = null;
        return true;
    }

    /// <summary>
    /// Finds the main Atlas view among the children of the Atlas passive panel. The tracking hooks only see a view when
    /// its session is set (login, character change) or its stock wheel is rebuilt; a wheel registered after that (a mod
    /// that registers once the server sent its definitions) would otherwise wait until the next session. Searched at most
    /// every 30 frames while no view is known.
    /// </summary>
    private nint DiscoverView()
    {
        if (_discoverWait > 0)
        {
            _discoverWait--;
            return 0;
        }

        _discoverWait = 30;
        nint panel = _bridge.GetPanelControlHandle(GamePanel.AtlasPassiveTree);
        if (panel == 0 || !TryReadPtr(panel, out nint panelVtable) || panelVtable != _image + (nint)VtableAtlasPanel)
        {
            return 0;
        }

        foreach (nint child in _bridge.GetNativeUiChildren(panel))
        {
            if (IsMainAtlasView(child, out _, out _) && TryReadI32(child + ViewFlags, out int flags) && (flags & 1) != 0)
            {
                nint seen = Interlocked.CompareExchange(ref _view, child, 0);
                if (seen != 0)
                {
                    return seen; // a tracking hook was faster
                }

                _log("INFO", Category, $"view 0x{(ulong)child:x}: found under the Atlas passive panel 0x{(ulong)panel:x} (registered after its session was set)");
                return child;
            }
        }

        return 0;
    }

    /// <summary>F19: the main Atlas tree view (vtable, graph kind 1, main-tree flag) inside the Atlas passive panel; checked once per view.</summary>
    /// <remarks><see cref="ForgetViewCheck"/> repeats the check: a later view can get the address of a destroyed one.</remarks>
    private bool CheckViewOnce(nint view)
    {
        if (view == _checkedView)
        {
            return _checkedViewOk;
        }

        _checkedView = view;
        _checkedViewOk = false;
        if (!TryReadI32(view + ViewFlags, out int flags) || (flags & 1) == 0)
        {
            _log("WARN", Category, $"view 0x{(ulong)view:x}: flags 0x{flags:x} at +0x{ViewFlags:x} have no main-tree bit; no wheel");
            return false;
        }

        List<string> chain = [];
        nint element = view;
        for (int depth = 0; depth < 12; depth++)
        {
            if (!TryReadPtr(element + ElemParent, out element) || element == 0)
            {
                break;
            }

            TryReadPtr(element, out nint vtable);
            chain.Add($"0x{(ulong)vtable:x}");
            if (vtable == _image + (nint)VtableAtlasPanel)
            {
                _checkedViewOk = true;
                _log("INFO", Category, $"view 0x{(ulong)view:x}: main Atlas tree view (flags 0x{flags:x}, Atlas panel at depth {depth + 1})");
                return true;
            }
        }

        _log("WARN", Category, $"view 0x{(ulong)view:x}: no Atlas passive panel (0x{0x140000000 + VtableAtlasPanel:x}) among its parents [{string.Join(' ', chain)}]; no wheel");
        return false;
    }

    internal void ForgetViewCheck() => _checkedView = 0;

    /// <summary>Resolves an Ascendancy row id to its start row and nodes in the Atlas graph.</summary>
    internal ResolveResult Resolve(in AtlasView view, string ascendancyId)
    {
        nint rowsBegin = ReadPtr(view.View + ViewNodeRows);
        if (!TryReadPtr(rowsBegin + 8, out nint table) || table == 0
            || !TryReadPtr(table + TableRows, out nint rowVector) || !TryReadPtr(rowVector, out nint begin) || !TryReadPtr(rowVector + 8, out nint end)
            || begin == 0 || end <= begin || (end - begin) % PassiveRowSize != 0)
        {
            return ResolveResult.Fail("the PassiveSkills table of the Atlas view has an unexpected layout");
        }

        Dictionary<nint, bool> matches = [];
        nint ascRow = 0, startRow = 0;
        bool sawStart = false;
        for (nint row = begin; row < end; row += PassiveRowSize)
        {
            if (*(byte*)(row + PassiveIsAscStart) == 0)
            {
                continue;
            }

            nint candidate = *(nint*)(row + PassiveAscendancyRow);
            if (candidate == 0)
            {
                continue;
            }

            if (!matches.TryGetValue(candidate, out bool match))
            {
                match = TryReadString(*(nint*)(candidate + AscendancyId), out string id) && string.Equals(id, ascendancyId, StringComparison.Ordinal);
                matches[candidate] = match;
            }

            if (!match)
            {
                continue;
            }

            sawStart = true;
            if (FindNode(view.Graph, row, table) != 0)
            {
                ascRow = candidate;
                startRow = row;
                break;
            }
        }

        if (startRow == 0)
        {
            return ResolveResult.Fail(sawStart
                ? $"the start node of Ascendancy '{ascendancyId}' is not in the Atlas passive graph (psg group not merged?)"
                : $"no PassiveSkills row with IsAscendancyStartingNode and AscendancyKey '{ascendancyId}' (rows not merged, or no such Ascendancy row)");
        }

        nint ascTable = AscendancyTableOf(startRow, ascRow);
        if (ascTable == 0)
        {
            return ResolveResult.Fail($"the AscendancyKey of the '{ascendancyId}' start row is not a row of the Ascendancy table");
        }

        // The wheel constructor takes the first start row of the ascendancy in the whole table; it must be ours.
        nint* asc = stackalloc nint[2];
        asc[0] = ascRow;
        asc[1] = ascTable;
        nint* found = stackalloc nint[2];
        found[0] = found[1] = 0;
        Call(FindStartRow, (nint)found, (nint)asc);
        if (found[1] != 0)
        {
            Interlocked.Decrement(ref *(int*)(found[1] + TableRefCount));
        }

        if (found[0] != startRow)
        {
            return ResolveResult.Fail($"the game resolves the start of '{ascendancyId}' to another PassiveSkills row (a character ascendancy?); Atlas wheels need their own Ascendancy row");
        }

        List<AtlasAscendancyNode> nodes = [];
        HashSet<ushort> seen = [];
        for (nint row = begin; row < end; row += PassiveRowSize)
        {
            if (*(nint*)(row + PassiveAscendancyRow) != ascRow || FindNode(view.Graph, row, table) == 0)
            {
                continue;
            }

            ushort graphId = *(ushort*)(row + PassiveGraphId);
            if (!seen.Add(graphId))
            {
                return ResolveResult.Fail($"graph id {graphId} appears twice in '{ascendancyId}'");
            }

            TryReadString(*(nint*)(row + PassiveId), out string rowId);
            nodes.Add(new AtlasAscendancyNode(graphId, rowId, row == startRow || *(byte*)(row + PassiveIsAscStart) != 0));
        }

        nodes.Sort((a, b) => a.GraphId.CompareTo(b.GraphId));
        return ResolveResult.Ok(new ResolvedWheel(view.View, table, startRow, ascRow, ascTable, nodes));
    }

    /// <summary>
    /// Builds the stock wheel for <paramref name="resolved"/> and adds it to the view. Returns 0 with
    /// <paramref name="notReady"/> when the view cannot take a wheel now; throws on native failures.
    /// </summary>
    internal nint Attach(in AtlasView view, ResolvedWheel resolved, float centreX, float centreY, bool visible, bool showButton, out string? notReady)
    {
        if (ReadPtr(view.View + ViewWheel) != 0)
        {
            notReady = "the Atlas view already holds an ascendancy wheel that is not ours";
            return 0;
        }

        EnsureWheelHooks();

        nint poolHolder = (nint)Call(ControlPool);
        nint pool = (nint)Call(PoolForSize, ReadPtr(poolHolder), WheelSize);
        nint memory = (nint)Invoke(ReadPtr(ReadPtr(pool) + 8), pool, WheelSize);
        if (memory == 0)
        {
            notReady = "the UI pool returned no memory";
            return 0;
        }

        // Before the wheel can be clicked, so a fault while it is attached cannot let its clicks through to the stock Atlas.
        foreach (AtlasAscendancyNode node in resolved.Nodes)
        {
            Swallow(node.GraphId);
        }

        nint* asc = stackalloc nint[2];
        asc[0] = resolved.AscRow;
        asc[1] = resolved.AscTable;
        nint wheel = (nint)Call(WheelCtor, memory, view.Graph, (nint)asc, 0, 0, view.View);
        if (wheel == 0 || ReadPtr(wheel) != _image + (nint)VtableAscendancyControl)
        {
            throw new InvalidOperationException($"wheel constructor returned 0x{(ulong)wheel:x} without the wheel vtable");
        }

        try
        {
            BindWheel(view, wheel, centreX, centreY, visible);
        }
        catch
        {
            // The service does not know this wheel yet, so the fault that follows cannot hide it.
            try
            {
                _bridge.SetNativeUiVisible(wheel, false);
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"hiding the half-attached wheel failed: {ex.Message}");
            }

            throw;
        }

        if (showButton && _nativeUi)
        {
            try
            {
                AddButton(view.View, wheel, centreX, centreY);
            }
            catch (Exception ex)
            {
                _nativeUi = false;
                DropButton();
                _log("WARN", Category, $"stock ascendancy button failed, native UI off: {ex.GetType().Name}: {ex.Message}");
            }
        }

        notReady = null;
        return wheel;
    }

    /// <summary>Adds a new wheel to the view and binds it to the view's session and allocation.</summary>
    private void BindWheel(in AtlasView view, nint wheel, float centreX, float centreY, bool visible)
    {
        *(ulong*)(wheel + 8) = WheelSize;
        nint childCount = (ReadPtr(view.View + ViewChildrenEnd) - ReadPtr(view.View + ViewChildrenBegin)) >> 3;
        Call(AddChild, view.View + ViewChildren, childCount, wheel);
        *(nint*)(view.View + ViewWheel) = wheel;
        Volatile.Write(ref _liveWheel, wheel);
        Interlocked.Exchange(ref _wheelDestroyed, 0);
        Call(SetFlag19, wheel, 1);

        nint parent = ReadPtr(wheel + ElemParent);
        float scale = parent != 0 ? *(float*)(parent + ElemScale) : 1f;
        Invoke(ReadPtr(ReadPtr(wheel) + ElemSetScaleSlot), wheel, NativeCallArgument.FromFloat(scale), 1, 0);
        Call(SetSession, wheel, view.Session);

        byte* change = stackalloc byte[NodeRefSize];
        new Span<byte>(change, NodeRefSize).Clear();
        *(ushort*)(change + NodeRefId) = 0xffff;
        Call(BindAllocation, wheel, view.Allocation, (nint)change, 0, 0);
        nint changeTable = *(nint*)(change + 8);
        if (changeTable != 0)
        {
            Interlocked.Decrement(ref *(int*)(changeTable + TableRefCount));
        }

        Place(wheel, centreX, centreY);
        HideStartArt(wheel);
        _bridge.SetNativeUiVisible(wheel, visible);
    }

    /// <summary>
    /// Hides the wheel's own copies of the Atlas start compass and point-count box (see <see cref="VtableImageElement"/>);
    /// without this they show up at (wheel centre - group centre) in Atlas coordinates while the wheel is visible. Fail-closed:
    /// anything unexpected leaves the children alone and logs once.
    /// </summary>
    private void HideStartArt(nint wheel)
    {
        _startArtWheel = wheel;
        _startArt = 0;
        _pointsArt = 0;
        if (!_hideStartArt)
        {
            return;
        }

        if (!TryReadPtr(wheel + ViewChildrenBegin, out nint begin) || !TryReadPtr(wheel + ViewChildrenEnd, out nint end)
            || end < begin || ((end - begin) >> 3) > 64 || !TryReadPtr(wheel + TreeAtlasPointsBox, out nint points))
        {
            LogOnce("start-art", "WARN", $"wheel 0x{(ulong)wheel:x}: unreadable children list; the Atlas start art copies stay");
            return;
        }

        nint image = _image + (nint)VtableImageElement;
        nint compass = 0;
        bool pointsIsChild = false;
        for (nint at = begin; at < end; at += 8)
        {
            if (!TryReadPtr(at, out nint child) || child == 0 || !TryReadPtr(child, out nint vtable) || vtable != image)
            {
                continue;
            }

            if (child == points)
            {
                pointsIsChild = true;
            }
            else if (compass == 0 && *(float*)(child + ElemPosX) == AtlasStartArtX && *(float*)(child + ElemPosY) == AtlasStartArtY)
            {
                compass = child;
            }
        }

        if (compass != 0)
        {
            _startArt = compass;
            _bridge.SetNativeUiVisible(compass, false);
        }

        if (points != 0 && pointsIsChild)
        {
            _pointsArt = points;
            _bridge.SetNativeUiVisible(points, false);
        }

        string message = $"wheel 0x{(ulong)wheel:x}: start compass {(compass != 0 ? "hidden" : "not found")}, point box {(_pointsArt != 0 ? "hidden" : points == 0 ? "absent" : "not a child")} ({(end - begin) >> 3} children)";
        if (compass != 0 && _pointsArt != 0)
        {
            _log("INFO", Category, message);
        }
        else
        {
            LogOnce("start-art", "WARN", message);
        }
    }

    /// <summary>Hides the start art again if something showed it (called with node refreshes).</summary>
    private void KeepStartArtHidden(nint wheel)
    {
        if (wheel != _startArtWheel)
        {
            return;
        }

        foreach (nint element in new[] { _startArt, _pointsArt })
        {
            if (element != 0 && TryReadI32(element + ElemFlags, out int flags) && ((flags >> 11) & 1) != 0)
            {
                _bridge.SetNativeUiVisible(element, false);
                LogOnce("start-art-shown", "WARN", $"wheel 0x{(ulong)wheel:x}: the game showed start art 0x{(ulong)element:x} again; hidden");
            }
        }
    }

    // ------------------------------------------------------------------ native UI

    /// <summary>
    /// Builds the stock ascendancy button (PassiveSkillGraphAscendancyButton, the character tree's round tab) the way
    /// UpdateAscendancyWheel does and puts it in the view's button slot (+0x1658), so RemoveAscendancyWheel removes it
    /// with the wheel. The character tree puts it on the wheel edge facing the class start; the Atlas has no class start,
    /// so it goes on the edge facing the tree centre (the Atlas start), turned towards the wheel centre.
    /// </summary>
    private void AddButton(nint view, nint wheel, float centreX, float centreY)
    {
        if (ReadPtr(view + ViewButton) != 0)
        {
            LogOnce("button-slot", "WARN", $"view 0x{(ulong)view:x}: the ascendancy button slot +0x{ViewButton:x} is taken; no stock button");
            return;
        }

        float ux = 0f, uy = 1f;
        float length = MathF.Sqrt(centreX * centreX + centreY * centreY);
        if (length >= 10f)
        {
            ux = centreX / length;
            uy = centreY / length;
        }

        float angle = MathF.Atan2(uy, ux);

        // UIArtAscendancy row 0, referenced the way UpdateAscendancyWheel does it (two keys, +1 on the row ref, both refs dropped after the ctor).
        nint* keys = stackalloc nint[4];
        keys[0] = _image + (nint)UiArtAscendancyKey;
        keys[1] = UiArtAscendancyKeyLength;
        keys[2] = keys[0];
        keys[3] = keys[1];
        nint table = (nint)Call(DatTableGet, (nint)Call(DatCache), (nint)keys, (nint)(keys + 2), 0);
        if (table == 0)
        {
            throw new InvalidOperationException("Data/UIArtAscendancy.dat is not loaded");
        }

        nint* rowRef = stackalloc nint[2];
        rowRef[0] = 0;
        rowRef[1] = 0;
        nint button = 0;
        try
        {
            nint* holder = stackalloc nint[1];
            holder[0] = table;
            nint rows = (nint)Call(RowsOf, (nint)holder);
            nint begin = ReadPtr(rows);
            nint end = ReadPtr(rows + 8);
            if ((end - begin) / UiArtAscendancyRowSize > 0)
            {
                rowRef[0] = begin;
                rowRef[1] = table;
                Interlocked.Increment(ref *(int*)(table + TableRefCount));
                *(int*)(table + TableState) = *(int*)(_image + (nint)DatRefState);
            }

            nint poolHolder = (nint)Call(ControlPool);
            nint pool = (nint)Call(PoolForSize, ReadPtr(poolHolder), ButtonSize);
            nint memory = (nint)Invoke(ReadPtr(ReadPtr(pool) + 8), pool, ButtonSize);
            if (memory == 0)
            {
                throw new InvalidOperationException("the UI pool returned no memory for the button");
            }

            button = (nint)Invoke(At(ButtonCtor), memory, (nint)rowRef, NativeCallArgument.FromFloat(angle));
        }
        finally
        {
            if (rowRef[1] != 0)
            {
                Interlocked.Decrement(ref *(int*)(rowRef[1] + TableRefCount));
            }

            Interlocked.Decrement(ref *(int*)(table + TableRefCount));
        }

        if (button == 0 || ReadPtr(button) != _image + (nint)VtableAscendancyButton)
        {
            throw new InvalidOperationException($"button constructor returned 0x{(ulong)button:x} without the button vtable");
        }

        *(ulong*)(button + 8) = ButtonSize;
        nint childCount = (ReadPtr(view + ViewChildrenEnd) - ReadPtr(view + ViewChildrenBegin)) >> 3;
        Call(AddChild, view + ViewChildren, childCount, button);
        *(nint*)(view + ViewButton) = button;

        nint colour = button + ElemColour;
        Invoke(ReadPtr(ReadPtr(colour) + 8), colour, unchecked((nint)(long)ButtonColour));
        nint parent = ReadPtr(button + ElemParent);
        float scale = parent != 0 ? *(float*)(parent + ElemScale) : 1f;
        Invoke(ReadPtr(ReadPtr(button) + ElemSetScaleSlot), button, NativeCallArgument.FromFloat(scale), 1, 0);
        string sounds = "silent";
        if (_buttonSounds)
        {
            try
            {
                int down = AppendDelegate(button + ElemPressEvent, VtableSoundDownDelegate);
                int up = AppendDelegate(button + ElemReleaseEvent, VtableSoundUpDelegate);
                sounds = $"sounds (+0xa3 {down}, +0xa4 {up} earlier entries)";
            }
            catch (Exception ex)
            {
                _buttonSounds = false;
                sounds = "silent";
                _log("WARN", Category, $"button 0x{(ulong)button:x}: click sounds failed, later buttons stay silent: {ex.GetType().Name}: {ex.Message}");
            }
        }

        float* sizeOut = stackalloc float[4];
        nint size = (nint)Invoke(ReadPtr(ReadPtr(button) + ElemSizeSlot), button, (nint)sizeOut);
        float width = *(float*)size;
        float height = *(float*)(size + 4);
        float wheelWidth = *(float*)(wheel + ElemWidth);
        float bx = centreX - ux * wheelWidth * 0.5f;
        float by = centreY - uy * wheelWidth * 0.5f;
        SetPosition(button, bx - width * 0.5f, by - height * 0.5f);

        _button = button;
        _buttonView = view;
        Interlocked.Exchange(ref _buttonClicked, 0);
        _buttonClick = _bridge.SubscribeNativeUiClick(button, () => Interlocked.Exchange(ref _buttonClicked, 1));
        _log("INFO", Category, string.Create(CultureInfo.InvariantCulture,
            $"button 0x{(ulong)button:x}: centre ({bx:0.#}, {by:0.#}), size {width:0.#}x{height:0.#}, angle {angle:0.###} rad, UIArtAscendancy row 0x{(ulong)rowRef[0]:x}, {sounds}"));
    }

    /// <summary>
    /// Appends a capture-less stock delegate to an element event list the way UpdateAscendancyWheel does for the button
    /// sounds (0x14099ef4c..0x14099f000, 3.29.3d): get or create the list for the event byte's address, walk to the null
    /// terminator, grow when fewer than 0x18 bytes are left, write {vtable, 0} and a new terminator, then drop the holder
    /// reference. Idempotent: a list that already holds the vtable is left alone. Returns the number of earlier entries.
    /// </summary>
    private int AppendDelegate(nint eventKey, uint vtableRva)
    {
        nint vtable = _image + (nint)vtableRva;
        nint* shared = stackalloc nint[2];
        shared[0] = 0;
        shared[1] = 0;
        Call(EventMapGet, eventKey, (nint)shared, 1);
        nint list = shared[0];
        nint holder = shared[1];
        try
        {
            if (list == 0)
            {
                throw new InvalidOperationException($"no event list for 0x{(ulong)eventKey:x}");
            }

            nint start = ReadPtr(list + EventListBegin);
            nint p = start;
            int count = 0;
            for (nint vt = ReadPtr(p); vt != 0; vt = ReadPtr(p))
            {
                if (vt == vtable)
                {
                    return -1;
                }

                long step = (long)Invoke(ReadPtr(vt + 8), p);
                if (step <= 0 || step > 0x100 || ++count > 64)
                {
                    throw new InvalidOperationException($"event list 0x{(ulong)list:x}: entry {count} has size {step}");
                }

                p += (nint)step;
            }

            long capacity = start == list + EventListInline ? EventListInlineCapacity : (long)ReadPtr(list + EventListInline);
            if (capacity - (p - start) < DelegateEntryBytes + 8)
            {
                nint offset = p - start;
                Call(EventListGrow, list);
                start = ReadPtr(list + EventListBegin);
                p = start + offset;
            }

            *(nint*)p = vtable;
            *(nint*)(p + 8) = 0;
            *(nint*)(p + DelegateEntryBytes) = 0;
            return count;
        }
        finally
        {
            if (holder != 0 && Interlocked.Decrement(ref *(int*)(holder + 8)) == 0)
            {
                Invoke(ReadPtr(ReadPtr(holder)), holder);
                if (Interlocked.Decrement(ref *(int*)(holder + 0xc)) == 0)
                {
                    Invoke(ReadPtr(ReadPtr(holder) + 8), holder);
                }
            }
        }
    }

    private void SetPosition(nint element, float x, float y)
    {
        bool lockX = *(byte*)(element + ElemLockX) != 0;
        bool lockY = *(byte*)(element + ElemLockY) != 0;
        if ((lockX || *(float*)(element + ElemPosX) == x) && (lockY || *(float*)(element + ElemPosY) == y))
        {
            return;
        }

        if (!lockX)
        {
            *(float*)(element + ElemPosX) = x;
        }

        if (!lockY)
        {
            *(float*)(element + ElemPosY) = y;
        }

        Invoke(ReadPtr(ReadPtr(element) + ElemOnPosChangedSlot), element);
    }

    /// <summary>Forgets the button's click subscription (never touches the control) and the button.</summary>
    private void DropButton()
    {
        Interlocked.Exchange(ref _buttonClick, null)?.Dispose();
        _button = 0;
        _buttonView = 0;
        Interlocked.Exchange(ref _buttonClicked, 0);
    }

    /// <summary>
    /// Runs a pending click on the stock button: the stock toggle (wheel visibility, then pan to the wheel when it opens),
    /// called from the tick rather than inside the click dispatch. Returns whether it toggled.
    /// </summary>
    internal bool RunButtonClick()
    {
        if (Interlocked.Exchange(ref _buttonClicked, 0) == 0 || _button == 0)
        {
            return false;
        }

        nint view = _buttonView;
        if (!IsMainAtlasView(view, out _, out _) || !TryReadPtr(view + ViewButton, out nint slot) || slot != _button
            || !TryReadPtr(view + ViewWheel, out nint wheel) || wheel == 0 || wheel != Volatile.Read(ref _liveWheel))
        {
            LogOnce("button-gone", "WARN", $"button 0x{(ulong)_button:x}: click ignored, the view no longer holds it with our wheel");
            DropButton();
            return false;
        }

        Call(ToggleWheel, view);
        return true;
    }

    /// <summary>The wheel's native visible bit (bit 11 of +0x1e8), or <see langword="null"/> when unreadable.</summary>
    internal bool? ReadVisible(nint wheel) =>
        wheel != 0 && TryReadI32(wheel + ElemFlags, out int flags) ? ((flags >> 11) & 1) != 0 : null;

    /// <summary>
    /// Shows <paramref name="text"/> in a points box cloned from the Atlas header's "Points Left" box (the character
    /// panel clones the same box for "Ascendancy Points Left"), placed after the last visible header box; removes the
    /// box when <paramref name="text"/> is <see langword="null"/>.
    /// </summary>
    internal void UpdatePointsBox(nint view, string? text)
    {
        if (!_nativeUi)
        {
            return;
        }

        nint panel = text is null && _box == 0 ? 0 : FindAtlasPanel(view);
        nint row = panel != 0 && TryReadPtr(panel + PanelHeaderRow, out nint r) ? r : 0;
        if (_box != 0 && (panel != _boxPanel || row != _boxRow || !IsChildOf(_boxRow, _box)))
        {
            _log("INFO", Category, $"points box 0x{(ulong)_box:x}: its header row is gone or changed; forgotten");
            ForgetBox();
        }

        if (text is null)
        {
            if (_box != 0)
            {
                Call(RemoveChild, _boxRow + ViewChildren, _box);
                _log("INFO", Category, $"points box 0x{(ulong)_box:x}: removed");
                ForgetBox();
            }

            return;
        }

        if (panel == 0 || row == 0)
        {
            return;
        }

        if (_box == 0 && !CreateBox(panel, row))
        {
            return;
        }

        if (!string.Equals(text, _boxText, StringComparison.Ordinal))
        {
            _bridge.SetNativeUiText(_boxLabel, text, false);
            Call(CentreVertically, _boxLabel);
            _boxText = text;
        }

        float right = 0f;
        bool any = false;
        foreach (int offset in HeaderBoxes)
        {
            if (!TryReadPtr(panel + offset, out nint element) || element == 0 || ReadVisible(element) != true
                || !TryReadPtr(element + ElemParent, out nint elementParent) || elementParent != row)
            {
                continue;
            }

            float w = _bridge.InvokeNativeEx(ReadPtr(ReadPtr(element) + ElemWidthSlot), [element], returnIsFloat: true).AsFloat;
            right = Math.Max(right, *(float*)(element + ElemPosX) + w);
            any = true;
        }

        SetPosition(_box, any ? right + HeaderGap : 0f, *(float*)(_box + ElemPosY));
    }

    private bool CreateBox(nint panel, nint row)
    {
        nint source = ReadPtr(panel + PanelPointsBox);
        nint sourceLabel = ReadPtr(panel + PanelPointsLabel);
        if (source == 0 || sourceLabel == 0 || ReadPtr(source + ElemParent) != row || ReadPtr(sourceLabel + ElemParent) != source)
        {
            LogOnce("box-source", "WARN", $"panel 0x{(ulong)panel:x}: the header points box/label (+0x{PanelPointsBox:x}/+0x{PanelPointsLabel:x}) is not where the character panel expects it; no points box");
            return false;
        }

        nint box = (nint)Invoke(ReadPtr(ReadPtr(source) + ElemCloneSlot), source);
        if (box == 0)
        {
            LogOnce("box-clone", "WARN", "the header points box clone returned null; no points box");
            return false;
        }

        Call(AddChild, row + ViewChildren, (ReadPtr(row + ViewChildrenEnd) - ReadPtr(row + ViewChildrenBegin)) >> 3, box);

        // NB1 (live): the clone copies the children too, so the box already holds a copy of the "N Points Left" label.
        // The character panel clones the box at construction, while the label is still empty, so a second label is
        // invisible there; at run time the copied label keeps the Atlas text. Reuse the copied label when it is there.
        nint sourceLabelVtable = ReadPtr(sourceLabel);
        nint label = 0;
        int copied = 0;
        if (TryReadPtr(box + ViewChildrenBegin, out nint begin) && TryReadPtr(box + ViewChildrenEnd, out nint end)
            && begin != 0 && end >= begin && end - begin <= 0x800)
        {
            for (nint p = begin; p < end; p += 8)
            {
                if (TryReadPtr(p, out nint child) && child != 0)
                {
                    copied++;
                    if (label == 0 && TryReadPtr(child, out nint vt) && vt == sourceLabelVtable)
                    {
                        label = child;
                    }
                }
            }
        }

        bool reused = label != 0;
        if (!reused)
        {
            label = (nint)Invoke(ReadPtr(sourceLabelVtable + ElemCloneSlot), sourceLabel);
            if (label == 0)
            {
                Call(RemoveChild, row + ViewChildren, box);
                LogOnce("box-clone", "WARN", "the header points label clone returned null; no points box");
                return false;
            }

            Call(AddChild, box + ViewChildren, (ReadPtr(box + ViewChildrenEnd) - ReadPtr(box + ViewChildrenBegin)) >> 3, label);
        }

        _log("INFO", Category, $"points box clone: {copied} copied child(ren); label {(reused ? "reused from the copy" : "cloned")}");
        _bridge.SetNativeUiVisible(box, true);
        _bridge.SetNativeUiVisible(label, true);
        _box = box;
        _boxLabel = label;
        _boxPanel = panel;
        _boxRow = row;
        _boxText = null;
        _log("INFO", Category, $"points box 0x{(ulong)box:x} (label 0x{(ulong)label:x}) cloned into header row 0x{(ulong)row:x} of panel 0x{(ulong)panel:x}");
        return true;
    }

    private void ForgetBox()
    {
        _box = 0;
        _boxLabel = 0;
        _boxPanel = 0;
        _boxRow = 0;
        _boxText = null;
    }

    /// <summary>The Atlas passive panel holding <paramref name="view"/> (vtable and its view field both checked).</summary>
    private nint FindAtlasPanel(nint view)
    {
        nint element = view;
        for (int depth = 0; depth < 12; depth++)
        {
            if (!TryReadPtr(element + ElemParent, out element) || element == 0)
            {
                return 0;
            }

            if (TryReadPtr(element, out nint vtable) && vtable == _image + (nint)VtableAtlasPanel)
            {
                return TryReadPtr(element + PanelView, out nint panelView) && panelView == view ? element : 0;
            }
        }

        return 0;
    }

    private bool IsChildOf(nint parent, nint child)
    {
        if (!TryReadPtr(parent + ViewChildrenBegin, out nint begin) || !TryReadPtr(parent + ViewChildrenEnd, out nint end)
            || begin == 0 || end < begin || end - begin > 0x800)
        {
            return false;
        }

        for (nint p = begin; p < end; p += 8)
        {
            if (TryReadPtr(p, out nint c) && c == child)
            {
                return true;
            }
        }

        return false;
    }

    private void Place(nint wheel, float centreX, float centreY)
    {
        float width = *(float*)(wheel + ElemWidth);
        float height = *(float*)(wheel + ElemHeight);
        if (*(byte*)(wheel + ElemLockX) == 0)
        {
            *(float*)(wheel + ElemPosX) = centreX - width * 0.5f;
        }

        if (*(byte*)(wheel + ElemLockY) == 0)
        {
            *(float*)(wheel + ElemPosY) = centreY - height * 0.5f;
        }

        Invoke(ReadPtr(ReadPtr(wheel) + ElemOnPosChangedSlot), wheel);
        _log("INFO", Category, string.Create(CultureInfo.InvariantCulture,
            $"wheel 0x{(ulong)wheel:x} placed: centre ({centreX:0.#}, {centreY:0.#}), size {width:0.#}x{height:0.#}, scale {*(float*)(wheel + ElemScale):0.###}"));
    }

    /// <summary>Whether the attached wheel is still alive and owned by the view.</summary>
    internal bool IsIntact(nint view, nint wheel) =>
        wheel != 0
        && Volatile.Read(ref _liveWheel) == wheel
        && Volatile.Read(ref _wheelDestroyed) == 0
        && IsMainAtlasView(view, out _, out _)
        && TryReadPtr(view + ViewWheel, out nint slot) && slot == wheel
        && TryReadPtr(wheel, out nint vtable) && vtable == _image + (nint)VtableAscendancyControl
        && TryReadPtr(wheel + ElemParent, out nint parent) && parent == view;

    /// <summary>The allocation the wheel is bound to (changes when the game rebinds the view).</summary>
    internal nint AllocationOf(nint wheel) => TryReadPtr(wheel + ViewAllocation, out nint allocation) ? allocation : 0;

    /// <summary>Re-reads every node of the wheel (frames, tooltips, glow) through the hooked queries.</summary>
    internal void Refresh(nint wheel)
    {
        nint allocation = AllocationOf(wheel);
        if (allocation == 0)
        {
            return;
        }

        byte* change = stackalloc byte[NodeRefSize];
        new Span<byte>(change, NodeRefSize).Clear();
        *(ushort*)(change + NodeRefId) = 0xffff;
        Call(RefreshNodes, wheel, allocation, (nint)change);
        KeepStartArtHidden(wheel);
    }

    internal void SetVisible(nint wheel, bool visible)
    {
        if (TryReadI32(wheel + ElemFlags, out int flags) && ((flags >> 11) & 1) != 0 == visible)
        {
            return;
        }

        _bridge.SetNativeUiVisible(wheel, visible);
    }

    /// <summary>Removes the wheel from the view (the game destroys it). The hooks forget it first.</summary>
    internal void Remove(nint view, nint wheel)
    {
        _snap = null;
        Volatile.Write(ref _liveWheel, 0);
        Interlocked.Exchange(ref _wheelDestroyed, 0);
        DropButton(); // RemoveAscendancyWheel removes the button slot (+0x1658) with the wheel
        if (IsMainAtlasView(view, out _, out _) && TryReadPtr(view + ViewWheel, out nint slot) && slot == wheel)
        {
            Call(RemoveWheel, view);
        }
        else
        {
            _log("WARN", Category, $"wheel 0x{(ulong)wheel:x} is no longer in view 0x{(ulong)view:x}; left to the game");
        }
    }

    /// <summary>Forgets the attached wheel without touching it (the game destroyed it or a fault stopped the backend).</summary>
    internal void Forget()
    {
        _snap = null;
        Volatile.Write(ref _liveWheel, 0);
        DropButton();
    }

    /// <summary>The view's mode byte; the enum has the same values, and unknown ones are passed on.</summary>
    internal static AtlasTreeClickMode ModeOf(byte mode) => (AtlasTreeClickMode)mode;

    // ------------------------------------------------------------------ hooks

    private void Fault(string where, Exception ex)
    {
        _snap = null;
        Interlocked.CompareExchange(ref _fault, $"{where}: {ex.GetType().Name}: {ex.Message}", null);
    }

    private void OnWheelDtorPre(HookContext ctx)
    {
        nint wheel = (nint)ctx.Args[0];
        if (wheel != 0 && wheel == Volatile.Read(ref _liveWheel))
        {
            _snap = null;
            Volatile.Write(ref _liveWheel, 0);
            Interlocked.Exchange(ref _wheelDestroyed, 1);
        }
    }

    private void OnUpdateWheelPost(HookContext ctx)
    {
        try
        {
            nint view = (nint)ctx.Args[0];
            if (IsMainAtlasView(view, out _, out _))
            {
                Volatile.Write(ref _view, view);
            }
        }
        catch (Exception ex)
        {
            Fault("UpdateAscendancyWheel hook", ex);
        }
    }

    private void OnSetSessionPost(HookContext ctx)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            nint view = (nint)ctx.Args[0];
            if (IsMainAtlasView(view, out _, out _))
            {
                Volatile.Write(ref _view, view);
            }
            else
            {
                // The view destructor resets the vtable and clears the session before it frees its children.
                if (Interlocked.CompareExchange(ref _view, 0, view) == view)
                {
                    Interlocked.Exchange(ref _viewDestroyed, 1);
                }

                return;
            }

            HookSnapshot? snap = _snap;
            if (snap is null || snap.View != view || snap.Wheel != Volatile.Read(ref _liveWheel)
                || !TryReadPtr(view + ViewWheel, out nint slot) || slot != snap.Wheel)
            {
                return;
            }

            // The session update re-binds the wheel; keep the mod's visibility.
            SetVisible(snap.Wheel, snap.Visible);
        }
        catch (Exception ex)
        {
            Fault("SetClientInstanceSession hook", ex);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private void OnStateQuery(HookContext ctx, Query query)
    {
        // Any Atlas allocation, not only the one bound to the wheel: the node tooltip asks a second allocation object
        // (S3c: "Requirements not met" on allocatable wheel nodes while the frames, which ask the bound one, were right).
        // The hook sits on the Atlas allocation vtable, and the flagged ids exist only in the wheel.
        HookSnapshot? snap = _snap;
        if (snap is null)
        {
            return;
        }

        try
        {
            nint nodeRef = (nint)ctx.Args[1];
            if (nodeRef == 0 || *(byte*)(nodeRef + NodeRefCluster) != 0)
            {
                return;
            }

            int index = *(ushort*)(nodeRef + NodeRefId) - snap.MinId;
            if ((uint)index >= (uint)snap.Flags.Length)
            {
                return;
            }

            byte flags = snap.Flags[index];
            if ((flags & FlagNode) == 0)
            {
                return;
            }

            bool allocated = (flags & FlagAllocated) != 0;
            bool result = query switch
            {
                Query.IsAllocated => allocated,
                Query.CanAllocate => !allocated && (flags & FlagAllocatable) != 0,
                _ => allocated && (flags & FlagRefundable) != 0,
            };

            ctx.ReturnValue = result ? 1UL : 0UL;
            ctx.SkipOriginal = true;
        }
        catch (Exception ex)
        {
            Fault($"{query} hook", ex);
        }
    }

    private void OnHighlightPre(HookContext ctx)
    {
        HookSnapshot? snap = _snap;
        if (snap is null)
        {
            return;
        }

        nint ctrl = (nint)ctx.Args[0];
        if (ctrl != snap.Wheel && ctrl != snap.View)
        {
            return;
        }

        try
        {
            nint widget = (nint)ctx.Args[2];
            nint node = widget != 0 ? *(nint*)(widget + WidgetGraphNode) : 0;
            if (node == 0 || *(int*)(node + NodeClusterIndex) != -1)
            {
                return;
            }

            nint row = *(nint*)(node + NodeRow);
            if (row == 0)
            {
                return;
            }

            int index = *(ushort*)(row + PassiveGraphId) - snap.MinId;
            if ((uint)index >= (uint)snap.Flags.Length || (snap.Flags[index] & FlagNode) == 0)
            {
                return;
            }

            byte flags = snap.Flags[index];
            ctx.ReturnValue = (flags & FlagAllocated) == 0 && (flags & FlagAllocatable) != 0 ? 1UL : 0UL;
            ctx.SkipOriginal = true;
        }
        catch (Exception ex)
        {
            Fault("highlight hook", ex);
        }
    }

    private void OnClickPre(HookContext ctx)
    {
        try
        {
            if (!TryNodeOfWidget((nint)ctx.Args[1], out ushort id, out bool cluster))
            {
                return;
            }

            // Fail closed: no click on an Atlas ascendancy wheel, also a preview in the choice window, reaches the stock
            // Atlas staging, and neither does the id of an attached wheel in the Atlas view.
            nint ctrl = (nint)ctx.Args[0];
            HookSnapshot? snap = _snap;
            if (!IsAtlasWheel(ctrl) && (cluster || !IsSwallowed(id) || (ctrl != snap?.View && !IsMainAtlasView(ctrl, out _, out _))))
            {
                return;
            }

            ctx.SkipOriginal = true;
            if (snap is null || (ctrl != snap.View && ctrl != snap.Wheel))
            {
                return;
            }

            int index = id - snap.MinId;
            if ((uint)index >= (uint)snap.Flags.Length || (snap.Flags[index] & FlagNode) == 0)
            {
                return;
            }

            byte mode = TryReadI32(snap.View + CtrlMode, out int raw) ? (byte)raw : (byte)0;
            _clicks.Enqueue(new ClickFact(snap.Owner, id, (snap.Flags[index] & FlagAllocated) != 0, mode, snap.Tag));
        }
        catch (Exception ex)
        {
            ctx.SkipOriginal = true;
            Fault("click hook", ex);
        }
    }

    /// <summary>A wheel over the Atlas graph (kind 1): the one in the Atlas view or a preview in the choice window.</summary>
    private bool IsAtlasWheel(nint ctrl) =>
        TryReadPtr(ctrl, out nint vtable) && vtable == _image + (nint)VtableAscendancyControl
            && TryReadPtr(ctrl + ViewGraph, out nint graph) && TryReadI32(graph, out int kind) && kind == 1;

    private bool TryNodeOfWidget(nint widget, out ushort id, out bool cluster)
    {
        id = 0;
        cluster = false;
        if (!TryReadPtr(widget + WidgetGraphNode, out nint node) || node == 0
            || !TryReadI32(node + NodeClusterIndex, out int clusterIndex)
            || !TryReadPtr(node + NodeRow, out nint row) || row == 0
            || !TryReadI32(row + PassiveGraphId, out int raw))
        {
            return false;
        }

        cluster = clusterIndex != -1;
        id = (ushort)raw;
        return true;
    }

    // ------------------------------------------------------------------ lookups and helpers

    private bool IsMainAtlasView(nint view, out nint graph, out nint session)
    {
        graph = 0;
        session = 0;
        if (view == 0 || !TryReadPtr(view, out nint vtable) || vtable != _image + (nint)VtableGraphControl)
        {
            return false;
        }

        if (!TryReadPtr(view + ViewGraph, out graph) || graph == 0 || !TryReadI32(graph, out int kind) || kind != 1)
        {
            return false; // graph kind 1 = Atlas psg
        }

        TryReadPtr(view + ViewSession, out session);
        return true;
    }

    private nint FindNode(nint graph, nint row, nint table)
    {
        nint* handle = stackalloc nint[2];
        handle[0] = row;
        handle[1] = table;
        return (nint)Call(FindGraphNode, graph, (nint)handle);
    }

    private nint AscendancyTableOf(nint startRow, nint ascRow)
    {
        if (!TryReadPtr(startRow + PassiveAscendancyTable, out nint table) || table == 0
            || !TryReadPtr(table + TableRows, out nint rowVector) || !TryReadPtr(rowVector, out nint begin) || !TryReadPtr(rowVector + 8, out nint end))
        {
            return 0;
        }

        return ascRow >= begin && ascRow < end && (ascRow - begin) % AscendancyRowSize == 0 ? table : 0;
    }

    private bool TryReadString(nint address, out string value)
    {
        value = "";
        if (address == 0)
        {
            return false;
        }

        StringBuilder builder = new();
        Span<byte> chunk = stackalloc byte[64];
        for (int offset = 0; offset < 512; offset += chunk.Length)
        {
            if (!_bridge.TryReadMemory(address + offset, chunk))
            {
                return false;
            }

            for (int i = 0; i < chunk.Length; i += 2)
            {
                char c = (char)(chunk[i] | (chunk[i + 1] << 8));
                if (c == '\0')
                {
                    value = builder.ToString();
                    return true;
                }

                builder.Append(c);
            }
        }

        return false;
    }

    private nint At(Fn fn) => _image + (nint)fn.Rva;

    private ulong Call(Fn fn, params nint[] args) => Invoke(At(fn), args);

    private ulong Invoke(nint target, params NativeCallArgument[] args) => _bridge.InvokeNativeEx(target, args).RawInt;

    private ulong Invoke(nint target, params nint[] args)
    {
        NativeCallArgument[] native = new NativeCallArgument[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            native[i] = args[i];
        }

        return _bridge.InvokeNativeEx(target, native).RawInt;
    }

    private bool MatchesBytes(Fn fn, out string actual)
    {
        byte[] expected = Convert.FromHexString(fn.Bytes);
        byte[] buffer = new byte[expected.Length];
        if (!_bridge.TryReadMemory(At(fn) + fn.Offset, buffer))
        {
            actual = "<unreadable>";
            return false;
        }

        actual = Convert.ToHexString(buffer).ToLowerInvariant();
        return buffer.AsSpan().SequenceEqual(expected);
    }

    private bool SlotMatches(uint vtableRva, uint index, uint targetRva, out nint actual)
    {
        actual = 0;
        return TryReadPtr(_image + (nint)vtableRva + (nint)(index * 8), out actual) && actual == _image + (nint)targetRva;
    }

    private bool TryReadPtr(nint address, out nint value)
    {
        Span<byte> buffer = stackalloc byte[8];
        if (address == 0 || !_bridge.TryReadMemory(address, buffer))
        {
            value = 0;
            return false;
        }

        value = (nint)BitConverter.ToInt64(buffer);
        return true;
    }

    private bool TryReadI32(nint address, out int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        if (address == 0 || !_bridge.TryReadMemory(address, buffer))
        {
            value = 0;
            return false;
        }

        value = BitConverter.ToInt32(buffer);
        return true;
    }

    private nint ReadPtr(nint address) =>
        TryReadPtr(address, out nint value) ? value : throw new InvalidOperationException($"unreadable pointer at 0x{(ulong)address:x}");

    /// <summary>Logs why <paramref name="who"/> waits, once per reason: the service asks every frame.</summary>
    internal void LogWait(string who, string reason)
    {
        if (!_lastWait.TryGetValue(who, out string? last) || last != reason)
        {
            _lastWait[who] = reason;
            _log("INFO", Category, $"{who} waits: {reason}");
        }
    }

    private readonly HashSet<string> _loggedKeys = new(StringComparer.Ordinal);

    private void LogOnce(string key, string level, string message)
    {
        if (_loggedKeys.Add(key))
        {
            _log(level, Category, message);
        }
    }

    // ------------------------------------------------------------------ types

    internal readonly record struct AtlasView(nint View, nint Graph, nint Session, nint Allocation);

    internal sealed record ResolvedWheel(nint View, nint Table, nint StartRow, nint AscRow, nint AscTable, IReadOnlyList<AtlasAscendancyNode> Nodes);

    internal readonly record struct ResolveResult(ResolvedWheel? Wheel, string? Error)
    {
        public static ResolveResult Ok(ResolvedWheel wheel) => new(wheel, null);

        public static ResolveResult Fail(string error) => new(null, error);
    }

    /// <summary>What the hooks answer from; replaced as a whole, never mutated.</summary>
    internal sealed record HookSnapshot(nint View, nint Wheel, nint Allocation, ushort MinId, byte[] Flags, object Owner, long Tag, bool Visible);

    internal readonly record struct ClickFact(object Owner, ushort GraphId, bool WasAllocated, byte Mode, long Tag);
}
