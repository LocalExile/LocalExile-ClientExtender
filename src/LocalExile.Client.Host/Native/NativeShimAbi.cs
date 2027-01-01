using System.Runtime.InteropServices;
using LocalExile.Client.Sdk.Addresses;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// C ABI constants matching <c>src/native-shim/include/nativemods_abi.h</c> (ABI 0.12.0).
/// </summary>
public static class NativeShimConstants
{
    /// <summary>Packed ABI version <c>(0 &lt;&lt; 16) | (12 &lt;&lt; 8) | 0</c>.</summary>
    public const uint AbiVersion = 0x00000C00u;

    /// <summary>Largest decompressed (and compressed) size <c>nm_files_oodle_decompress</c> accepts (<c>NM_OODLE_MAX_DECOMPRESSED_BYTES</c>).</summary>
    public const int OodleMaxDecompressedBytes = 16 * 1024 * 1024;

    /// <summary>Highest verified unoccupied native ruleset slot (<c>0xAE</c>; <c>0xA0</c> is occupied on 3.29.3d).</summary>
    public const byte RulesetFirstFreeNativeId = 0xAE;

    /// <summary>Maximum number of custom stash affinity targets carried in <see cref="NmAffinityRouteResult"/>.</summary>
    public const int AffinityMaxTargets = 4;

    /// <summary>Maximum number of active ruleset identifiers carried in <see cref="NmAreaInfo"/>.</summary>
    public const int AreaMaxRulesets = 16;

    /// <summary>First custom opcode above the 3.29.3d stock instance dispatcher bound (<c>0x02FC</c>).</summary>
    public const ushort OpcodeReservedMin = 0x02FC;

    /// <summary>Login TCP C→S Play opcode (<c>0x000E</c>).</summary>
    public const ushort OpcodePlayC2s = 0x000E;

    /// <summary>Login TCP C→S CreateCharacter opcode (<c>0x0012</c>).</summary>
    public const ushort OpcodeCreateCharC2s = 0x0012;

    /// <summary>Login TCP S→C CreateCharacterResult opcode (<c>0x0013</c>).</summary>
    public const ushort OpcodeCreateCharS2c = 0x0013;

    /// <summary>Nominal 3.29 PE32+ image base (ASLR DYNAMIC_BASE relocates at runtime).</summary>
    public const ulong NominalImageBase = 0x140000000ul;

    /// <summary>MSVC C++ SEH exception code caught by <c>nm_call_guarded</c>.</summary>
    public const uint MsvcCxxExceptionCode = 0xE06D7363u;

    /// <summary>Default 16-byte game allocator tag (<c>0x0500</c>).</summary>
    public const ushort DefaultAllocTag = 0x0500;

    /// <summary>Numeric control tag (<c>Control+0x1d8</c>) identifying main <c>LeagueCard</c> controls (<c>0xDC35</c>).</summary>
    public const ushort TagLeagueCard = 0xDC35;

    /// <summary>Numeric control tag (<c>Control+0x1d8</c>) identifying <c>InventoryItemView</c> controls (<c>0xC004</c>).</summary>
    public const ushort TagInvItemView = 0xC004;
}

/// <summary>Matches <c>nm_build_id_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmBuildId : int
{
    Unknown = 0,
    Build3293c327984 = 1,
    Build3293c328126 = 2,
    Build3293d328228 = 3,
    Synthetic = 0x7FFF,
}

/// <summary>Matches <c>nm_status_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmStatus : int
{
    Ok = 0,
    ErrInvalidArg = -1,
    ErrNotInitialized = -2,
    ErrUnsupportedBuild = -3,
    ErrSymbolNotFound = -4,
    ErrSymbolUnverified = -5,
    ErrByteMismatch = -6,
    ErrHookAlreadyInstalled = -7,
    ErrHookNotFound = -8,
    ErrAllocFailed = -9,
    ErrGameException = -10,
    ErrBufferTooSmall = -11,
    ErrQueueFull = -12,
    ErrRuntimeBootFailed = -13,
    ErrNotSupportedOnPlatform = -14,
    ErrPayloadTooLarge = -15,
    ErrAlreadyExists = -16,
    ErrNotFound = -17,
    ErrInvalidData = -18,
}

/// <summary>Matches <c>nm_host_flags_t</c> in <c>nativemods_abi.h</c>.</summary>
[Flags]
public enum NmHostFlags : uint
{
    None = 0u,
    Initialized = 1u << 0,
    FrameHookArmed = 1u << 1,
    CoreClrBooting = 1u << 2,
    CoreClrBooted = 1u << 3,
    ProxyMode = 1u << 4,
    Simulated = 1u << 5,
    FileHooksArmed = 1u << 6,
}

/// <summary>Matches <c>nm_symbol_kind_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmSymbolKind : int
{
    Code = 0,
    Data = 1,
    Vtable = 2,
    ImportSlot = 3,
    GlobalRef = 4,
}

/// <summary>Matches <c>nm_symbol_status_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmSymbolStatus : int
{
    Unverified = 0,
    StaticVerified = 1,
    LiveVerified = 2,
    DocVerified = 3,
    CodeShared = 4,
}

/// <summary>Matches <c>nm_pregame_screen_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmPreGameScreen : int
{
    Unknown = 0,
    Login = 1,
    SelectCharacter = 2,
    CreateCharacter = 3,
    LeagueOverlay = 4,
    InGame = 5,
}

/// <summary>Matches <c>nm_panel_flags_t</c> in <c>nativemods_abi.h</c>.</summary>
[Flags]
public enum NmPanelFlags : uint
{
    None = 0u,
    Hud = 1u << 0,
    Inventory = 1u << 1,
    Stash = 1u << 2,
    GuildStash = 1u << 3,
    TradeStash = 1u << 4,
    MapStash = 1u << 5,
    BlightStash = 1u << 6,
    PassiveTree = 1u << 7,
    AtlasTree = 1u << 8,
    VendorBuy = 1u << 9,
    VendorSell = 1u << 10,
    NpcDialogue = 1u << 11,
    PlayerTrade = 1u << 12,
    Cosmetics = 1u << 13,
    Minimap = 1u << 14,
    RightSide = 1u << 15,
    LeftSide = 1u << 16,
    EscapeMenu = 1u << 17,
    MercenaryEncounter = 1u << 18,
}

/// <summary>Matches <c>nm_screen_event_kind_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmScreenEventKind : int
{
    InGameUiInit = 1,
    InGameLeave = 2,
    LeagueOverlayFilled = 3,
    CreateCharEnter = 4,
    CreateCharLeave = 5,
    StashTabChanged = 6,
    MapSubTabChanged = 7,
}

/// <summary>Matches <c>nm_input_kind_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmInputKind : int
{
    KeyDown = 1,
    KeyUp = 2,
    MouseDown = 3,
    MouseUp = 4,
    MouseWheel = 5,
    MouseMove = 6,
}

/// <summary>Matches <c>nm_input_modifiers_t</c> in <c>nativemods_abi.h</c>.</summary>
[Flags]
public enum NmInputModifiers : uint
{
    None = 0u,
    Shift = 1u << 0,
    Ctrl = 1u << 1,
    Alt = 1u << 2,
}

/// <summary>Matches <c>nm_mouse_button_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmMouseButton : int
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
}

/// <summary>Matches <c>nm_cursor_mode_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmCursorMode : int
{
    Empty = 0,
    Holding = 1,
    UseMode = 2,
}

/// <summary>Matches <c>nm_world_entity_kind_t</c> in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[Flags]
public enum NmWorldEntityKind : uint
{
    None = 0u,
    Player = 1u << 0,
    Monster = 1u << 1,
    WorldItem = 1u << 2,
    Chest = 1u << 3,
    Npc = 1u << 4,
    Portal = 1u << 5,
    AreaTransition = 1u << 6,
    MinimapIcon = 1u << 7,
    Targetable = 1u << 8,
    Alive = 1u << 9,
    Opened = 1u << 10,
    LocalPlayer = 1u << 11,
}

/// <summary>Matches <c>nm_area_event_kind_t</c> in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
public enum NmAreaEventKind : int
{
    Entered = 1,
    Left = 2,
}

/// <summary>Matches <c>nm_ui_control_kind_t</c> in <c>nativemods_abi.h</c> (ABI 0.5.0 / 0.9.0).</summary>
public enum NmUiControlKind : int
{
    Unknown = -1,
    Frame = 0,
    Label = 1,
    Button = 2,
    TextBox = 3,
    CheckBox = 4,
    Picture = 5,
    StackLayout = 6,
    ScrollableFrame = 7,
    TabContainer = 8,
    ComboBox = 9,
    ListBox = 10,
    ScrollBar = 11,
    FlowLayout = 12,
    ItemPopup = 13,
    TooltipBubble = 14,
    WorldItemLabel = 15,
}

/// <summary>Matches <c>nm_affinity_route_action_t</c> in <c>nativemods_abi.h</c> (ABI 0.5.0).</summary>
public enum NmAffinityRouteAction : int
{
    Stock = 0,
    Override = 1,
    Append = 2,
}

/// <summary>Matches <c>nm_host_info_t</c> in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmHostInfo
{
    public uint StructSize;
    public uint AbiVersion;
    public NmBuildId BuildId;
    public NmHostFlags Flags;
    public ulong ImageBase;
    public uint ImageSize;
    public uint SymbolCount;
    public fixed byte BuildVersion[16];
    public fixed byte ExeSha256[65];

    public readonly string GetBuildVersion()
    {
        fixed (byte* p = BuildVersion)
        {
            return Marshal.PtrToStringUTF8((nint)p, 16).TrimEnd('\0');
        }
    }

    public readonly string GetExeSha256()
    {
        fixed (byte* p = ExeSha256)
        {
            return Marshal.PtrToStringUTF8((nint)p, 65).TrimEnd('\0');
        }
    }

    public readonly ClientBuildId ToClientBuildId() => BuildId switch
    {
        NmBuildId.Build3293c327984 or NmBuildId.Build3293c328126 => ClientBuildId.Build3293c,
        NmBuildId.Build3293d328228 => ClientBuildId.Build3293d,
        _ => ClientBuildId.Unknown,
    };
}

/// <summary>Matches <c>nm_symbol_info_t</c> in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmSymbolInfo
{
    public byte* Name;
    public byte* Category;
    public NmSymbolKind Kind;
    public NmSymbolStatus Status;
    public ulong Rva;
    public ulong RuntimeAddress;
    public byte* ExpectedBytesHex;

    public readonly AddressEntry ToAddressEntry()
    {
        string name = Name is not null ? Marshal.PtrToStringUTF8((nint)Name) ?? string.Empty : string.Empty;
        string category = Category is not null ? Marshal.PtrToStringUTF8((nint)Category) ?? string.Empty : string.Empty;
        string? expectedHex = ExpectedBytesHex is not null ? Marshal.PtrToStringUTF8((nint)ExpectedBytesHex) : null;
        string kind = Kind switch
        {
            NmSymbolKind.Code => "code",
            NmSymbolKind.Data => "data",
            NmSymbolKind.Vtable => "vtable",
            NmSymbolKind.ImportSlot => "import_slot",
            NmSymbolKind.GlobalRef => "global_ref",
            _ => "code",
        };
        string status = Status switch
        {
            NmSymbolStatus.LiveVerified => "live_verified",
            NmSymbolStatus.StaticVerified => "static_verified",
            NmSymbolStatus.DocVerified => "doc_verified",
            NmSymbolStatus.CodeShared => "code_shared_3_29_3c",
            _ => "unverified",
        };
        ulong? rva = Status == NmSymbolStatus.Unverified && Rva == 0 ? null : Rva;
        return new AddressEntry(name, rva, category, status, expectedHex, Kind: kind);
    }
}

/// <summary>Matches packed 16-byte <c>nm_game_alloc_header_t</c> in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct NmGameAllocHeader
{
    public ulong Size;
    public uint Reserved0;
    public byte Log2Align;
    public ushort Tag;
    public byte Reserved1;
}

/// <summary>Matches <c>nm_exception_info_t</c> in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmExceptionInfo
{
    public uint ExceptionCode;
    public uint Reserved;
    public ulong ExceptionAddress;
    public fixed byte Message[512];

    public readonly string GetMessage()
    {
        fixed (byte* p = Message)
        {
            return Marshal.PtrToStringUTF8((nint)p, 512).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_hook_kind_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmHookKind : int
{
    InlineDetour = 1,
    VtableSlot = 2,
}

/// <summary>Matches <c>nm_hook_phase_t</c> in <c>nativemods_abi.h</c>.</summary>
public enum NmHookPhase : int
{
    Pre = 0,
    Post = 1,
}

/// <summary>Matches <c>nm_hook_context_t</c> (128 bytes) in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmHookContext
{
    public fixed ulong Args[8];
    public fixed ulong FloatArgs[4];
    public ulong ReturnValue;
    public ulong ReturnFloat;
    public ulong TargetAddress;
    public byte SkipOriginal;
    public fixed byte Reserved[7];
}

/// <summary>Matches <c>nm_native_call_desc_t</c> (104 bytes) in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmNativeCallDesc
{
    public ulong TargetAddress;
    public uint ArgCount;
    public uint FloatArgMask;
    public byte ReturnIsFloat;
    public fixed byte Reserved[7];
    public fixed ulong Args[8];
    public ulong OutInt;
    public ulong OutFloatBits;
}

/// <summary>Matches <c>nm_screens_state_t</c> (280 bytes on x64) in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmScreensState
{
    public uint StructSize;
    public int Screen;
    public uint VisiblePanels;
    public uint StashMode;
    public void* ActiveUiRoot;
    public void* HudRoot;
    public void* InventoryPanel;
    public void* InventoryContent;
    public void* StashPanel;
    public void* ActiveStashPage;
    public void* MapStashPage;
    public void* BlightStashPage;
    public void* PassivePanel;
    public void* PassiveTitleBar;
    public void* VendorPanel;
    public void* LeagueOverlay;
    public void* LeagueCardsFlow;
    public void* CreateCharFrame;
    public int ActiveStashTabIndex;
    public uint ActiveStashTabId;
    public uint ActiveStashTabType;
    public int ActiveMapTier;
    public int ActiveMapSubtab;
    public uint SelectedLeagueIndex;
    public fixed byte ActiveStashTabName[128];

    public readonly string GetActiveStashTabName()
    {
        fixed (byte* p = ActiveStashTabName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_screens_extra_t</c> on shims with the optional extended screen export.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmScreensExtra
{
    public uint StructSize;
    public uint ActiveStashTabFlags;
    public void* MercenaryEncounter;
}

/// <summary>Matches <c>nm_input_event_t</c> (40 bytes on x64) in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmInputEvent
{
    public uint StructSize;
    public uint Win32Msg;
    public int Kind;
    public uint VirtualKey;
    public int MouseButton;
    public uint Modifiers;
    public int MouseX;
    public int MouseY;
    public int WheelDelta;
    public byte IsRepeat;
    public byte IsTextInputFocused;
    public fixed byte Reserved[2];
}

/// <summary>Matches <c>nm_item_snapshot_t</c> (448 bytes on x64) in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemSnapshot
{
    public byte Present;
    public byte GridW;
    public byte GridH;
    public byte Identified;
    public byte Corrupted;
    public byte AccountBound;
    public fixed byte Reserved[2];
    public void* ItemEntity;
    public void* ItemView;
    public uint InventoryId;
    public uint ItemId;
    public int GridX;
    public int GridY;
    public uint StackSize;
    public uint MaxStackSize;
    public uint Rarity;
    public int ItemLevel;
    public uint ItemClassId;
    public uint BaseHash32;
    public fixed byte MetadataPath[256];
    public fixed byte BaseName[128];

    public readonly string GetMetadataPath()
    {
        fixed (byte* p = MetadataPath)
        {
            return Marshal.PtrToStringUTF8((nint)p, 256).TrimEnd('\0');
        }
    }

    public readonly string GetBaseName()
    {
        fixed (byte* p = BaseName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_hover_state_t</c> (952 bytes on x64) in <c>nativemods_abi.h</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmHoverState
{
    public uint StructSize;
    public int MouseX;
    public int MouseY;
    public int CursorMode;
    public void* HoveredControl;
    public ulong HoveredVtable;
    public void* FocusedControl;
    public uint UseSourceInvId;
    public int UseCellX;
    public int UseCellY;
    public uint Reserved;
    public NmItemSnapshot HoveredItem;
    public NmItemSnapshot CursorItem;
}

/// <summary>Matches <c>nm_world_entity_query_t</c> (160 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmWorldEntityQuery
{
    public uint StructSize;
    public uint RequiredKinds;
    public uint ExcludedKinds;
    public uint MaxResults;
    public float OriginX;
    public float OriginY;
    public float MaxDistance;
    public byte UseOrigin;
    public byte FilterVisibleOnly;
    public byte IncludeWorldItem;
    public byte Reserved;
    public fixed byte MetadataPrefix[128];
}

/// <summary>Matches <c>nm_world_entity_snapshot_t</c> (760 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmWorldEntitySnapshot
{
    public uint StructSize;
    public uint EntityId;
    public void* EntityPtr;
    public uint KindFlags;
    public int GridX;
    public int GridY;
    public float WorldX;
    public float WorldY;
    public float WorldZ;
    public int Hp;
    public int MaxHp;
    public uint Rarity;
    public byte FilterVisible;
    public byte IsAlive;
    public byte IsTargetable;
    public byte IsOpened;
    public fixed byte MetadataPath[256];
    public NmItemSnapshot WorldItem;

    public readonly string GetMetadataPath()
    {
        fixed (byte* p = MetadataPath)
        {
            return Marshal.PtrToStringUTF8((nint)p, 256).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_stat_entry_t</c> (8 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmStatEntry
{
    public int StatId;
    public int Value;
}

/// <summary>Matches <c>nm_area_info_t</c> (352 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0; <c>TransitionType</c> populated in ABI 0.7.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmAreaInfo
{
    public uint StructSize;
    public byte InGame;
    public byte IsTown;
    public byte IsHideout;
    public byte IsGuildHideout;
    public int Act;
    public int AreaLevel;
    public int EffectiveLevel;
    public ushort Hash16;
    public byte TransitionType;
    public byte Reserved;
    public uint AreaSeed;
    public uint RulesetCount;
    public fixed uint RulesetIds[16];
    public fixed byte AreaId[128];
    public fixed byte AreaName[128];

    public readonly string GetAreaId()
    {
        fixed (byte* p = AreaId)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }

    public readonly string GetAreaName()
    {
        fixed (byte* p = AreaName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_item_filter_state_t</c> (784 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemFilterState
{
    public uint StructSize;
    public byte Loaded;
    public byte HideFilteredGroundItems;
    public byte AltHighlightActive;
    public byte Reserved;
    public uint FilterKind;
    public uint RuleCount;
    public fixed byte FilterName[128];
    public fixed byte FilterFolder[256];
    public fixed byte FilterPath[384];

    public readonly string GetFilterName()
    {
        fixed (byte* p = FilterName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }

    public readonly string GetFilterFolder()
    {
        fixed (byte* p = FilterFolder)
        {
            return Marshal.PtrToStringUTF8((nint)p, 256).TrimEnd('\0');
        }
    }

    public readonly string GetFilterPath()
    {
        fixed (byte* p = FilterPath)
        {
            return Marshal.PtrToStringUTF8((nint)p, 384).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_item_filter_result_t</c> (72 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmItemFilterResult
{
    public uint StructSize;
    public byte Evaluated;
    public byte IsVisible;
    public byte BeamTemporary;
    public byte HasLabelRect;
    public uint StyleFlags;
    public uint FontSize;
    public uint TextRgba;
    public uint BorderRgba;
    public uint BgRgba;
    public int AlertSoundId;
    public uint AlertSoundVolume;
    public int MinimapIconShape;
    public int MinimapIconColor;
    public int MinimapIconSize;
    public int BeamColor;
    public float LabelX;
    public float LabelY;
    public float LabelW;
    public float LabelH;
    public uint Reserved;
}

/// <summary>Matches <c>nm_camera_state_t</c> (120 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.4.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmCameraState
{
    public uint StructSize;
    public byte Valid;
    public fixed byte Reserved[3];
    public float PosX;
    public float PosY;
    public float PosZ;
    public float TargetX;
    public float TargetY;
    public float TargetZ;
    public float Zoom;
    public float ZoomOverride;
    public float ZoomTarget;
    public float Fov;
    public uint ViewportW;
    public uint ViewportH;
    public fixed float ViewProj[16];
}

/// <summary>Matches <c>nm_affinity_target_t</c> (4 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.5.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmAffinityTarget
{
    public ushort TabIndex;
    public byte AffinityId;
    public byte Reserved;
}

/// <summary>Matches <c>nm_affinity_route_result_t</c> (32 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.5.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmAffinityRouteResult
{
    public uint StructSize;
    public int Action;
    public uint TargetCount;
    public uint StockAffinityBitmask;
    public NmAffinityTarget Target0;
    public NmAffinityTarget Target1;
    public NmAffinityTarget Target2;
    public NmAffinityTarget Target3;

    public void SetTarget(int index, NmAffinityTarget target)
    {
        switch (index)
        {
            case 0: Target0 = target; break;
            case 1: Target1 = target; break;
            case 2: Target2 = target; break;
            case 3: Target3 = target; break;
            default: throw new ArgumentOutOfRangeException(nameof(index));
        }
    }

    public readonly NmAffinityTarget GetTarget(int index) => index switch
    {
        0 => Target0,
        1 => Target1,
        2 => Target2,
        3 => Target3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}

/// <summary>Matches <c>nm_native_ruleset_callbacks_t</c> (64 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.5.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmNativeRulesetCallbacks
{
    public uint StructSize;
    public uint Reserved;
    public delegate* unmanaged[Cdecl]<uint, void*, void*, void> OnCreated;
    public delegate* unmanaged[Cdecl]<uint, uint, void*, void> OnAreaEntered;
    public delegate* unmanaged[Cdecl]<uint, uint, byte*, void*, void> OnScriptEvent;
    public delegate* unmanaged[Cdecl]<uint, float, void*, void> OnFrame;
    public delegate* unmanaged[Cdecl]<uint, float, void*, void> OnTick;
    public delegate* unmanaged[Cdecl]<uint, byte*, uint, void*, void> OnRulesetUpdate;
    public delegate* unmanaged[Cdecl]<uint, void*, void> OnAreaLeft;
}

/// <summary>Matches <c>nm_custom_ui_control_callbacks_t</c> (32 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.5.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmCustomUiControlCallbacks
{
    public uint StructSize;
    public uint Reserved;
    public delegate* unmanaged[Cdecl]<byte*, void*, void*, void> OnCreated;
    public delegate* unmanaged[Cdecl]<void*, byte*, byte*, void*, void> OnProperty;
    public delegate* unmanaged[Cdecl]<void*, void*, void> OnDestroyed;
}

/// <summary>Matches <c>nm_world_item_allocation_t</c> (32 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.7.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmWorldItemAllocation
{
    public uint EntityId;
    public uint OwnerAllocationKey;
    public uint LocalPlayerAllocationKey;
    public uint DurationMs;
    public uint ExpireTickMs;
    public int RemainingMs;
    public byte IsPermanentlyAllocated;
    public byte IsAllocatedToOther;
    public byte IsAllocatedToLocal;
    public byte IsDroppedFresh;
    public uint Reserved;
}

/// <summary>Matches <c>nm_life_pool_t</c> (28 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.7.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmLifePool
{
    public int Current;
    public int Maximum;
    public int FlatReserved;
    public int ReservedPermyriad;
    public int TotalReserved;
    public int UnreservedMax;
    public float RechargeDelaySeconds;
}

/// <summary>Matches <c>nm_life_pools_t</c> (96 bytes on x64) in <c>nativemods_abi.h</c> (ABI 0.7.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmLifePools
{
    public uint EntityId;
    public byte CorpseUsable;
    public byte PreventCorpseSinking;
    public ushort Reserved;
    public NmLifePool Life;
    public NmLifePool Mana;
    public NmLifePool EnergyShield;
    public uint Reserved2;
}

/// <summary>Matches <c>nm_overlay_state_t</c> (64 bytes, zero hidden padding; ABI 0.8.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmOverlayState
{
    public uint StructSize;
    public int Backend;
    public byte Initialized;
    public byte Visible;
    public byte WantCaptureMouse;
    public byte WantCaptureKeyboard;
    public byte WantTextInput;
    public byte Failed;
    public byte HasModalAlerts;
    public byte Reserved0;
    public uint DisplayWidth;
    public uint DisplayHeight;
    public float EffectiveScale;
    public float Fps;
    public float FrameMs;
    public uint TextureCount;
    public ulong RenderedFrames;
    public ulong Hwnd;
    public uint DroppedEvents;
    public uint Reserved1;
}

/// <summary>Matches <c>nm_overlay_config_t</c> (32 bytes, zero hidden padding; ABI 0.8.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmOverlayConfig
{
    public uint StructSize;
    public uint ToggleVk;
    public uint SnapshotVk;
    public float ScaleOverride;
    public byte OpaqueBackground;
    public byte Enabled;
    public byte HasModalAlerts;
    public byte Reserved0;
    public uint Reserved1;
    public byte* IniPathUtf8;
}

// ── ABI 0.9.0 Stage 1 Enums & Structs ──────────────────────────────────────────────────────────

/// <summary>Matches <c>nm_entity_lifecycle_event_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
public enum NmEntityLifecycleEvent : int
{
    Spawned = 1,
    Removed = 2,
}

/// <summary>Matches <c>nm_camera_override_mask_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
[Flags]
public enum NmCameraOverrideMask : uint
{
    None = 0u,
    ZRotation = 1u << 0,
    Offset = 1u << 1,
    DisableShake = 1u << 2,
    StockFog = 1u << 3,
}

/// <summary>Matches <c>nm_inventory_info_t</c> (24 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmInventoryInfo
{
    public uint StructSize;
    public uint InventoryId;
    public uint InvType;
    public uint Cols;
    public uint Rows;
    public uint ItemCount;
}

/// <summary>Matches <c>nm_item_extra_t</c> (32 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemExtra
{
    public uint StructSize;
    public int Quality;
    public uint ReqLevel;
    public uint SocketCount;
    public uint BaseHash32;
    public byte AccountBound;
    public byte Corrupted;
    public byte InfluencesMask;
    public byte HasQuality;
    public byte HasSockets;
    public byte Mirrored;
    public byte Split;
    public byte Synthesised;
    public byte Foil;
    public fixed byte Reserved[3];
}

/// <summary>Matches <c>nm_stash_tab_info_t</c> (160 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmStashTabInfo
{
    public uint StructSize;
    public uint TabIndex;
    public uint TabId;
    public uint Colour;
    public uint StashType;
    public int ParentFolderIndex;
    public uint Flags;
    public uint StashMode;
    public fixed byte Name[128];

    public readonly string GetName()
    {
        fixed (byte* p = Name)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_world_entity_extra_t</c> (168 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmWorldEntityExtra
{
    public uint StructSize;
    public uint EntityId;
    public uint TeamFlags;
    public float Rotation;
    public float BoundsX;
    public float BoundsY;
    public float BoundsZ;
    public uint TileHash;
    public byte HasTransitionable;
    public byte TransitionableState;
    public byte IsHovered;
    public byte IsStrongbox;
    public byte IsLocked;
    public byte IsDestroyed;
    public fixed byte Reserved[2];
    public fixed byte RenderName[128];

    public readonly string GetRenderName()
    {
        fixed (byte* p = RenderName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_world_label_state_t</c> (32 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmWorldLabelState
{
    public uint StructSize;
    public uint HoveredEntityId;
    public void* HoveredEntityPtr;
    public void* HoveredLabelPtr;
    public byte AlwaysHighlightToggle;
    public fixed byte Reserved[7];
}

/// <summary>Matches <c>nm_screens_panels_ex_t</c> (112 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmScreensPanelsEx
{
    public uint StructSize;
    public uint VisiblePanels;
    public void* AtlasPassivePanel;
    public void* NpcDialoguePanel;
    public void* PlayerTradePanel;
    public void* VendorBuyPanel;
    public void* VendorSellPanel;
    public void* CosmeticsPanel;
    public void* MinimapPanel;
    public void* LeftSidePanel;
    public void* RightSidePanel;
    public void* GuildStashPanel;
    public void* TradeStashPanel;
    public void* EscapeMenuPanel;
    public void* ChatBoxPanel;
}

/// <summary>Matches <c>nm_camera_state_ex_t</c> (240 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmCameraStateEx
{
    public uint StructSize;
    public byte Valid;
    public fixed byte Reserved[3];
    public fixed float Offset[3];
    public float ZRotation;
    public fixed float FocusWorld[3];
    public float NearPlane;
    public float FarPlane;
    public float ReservedF;
    public fixed float ViewMatrix[16];
    public fixed float ProjMatrix[16];
    public fixed float ViewNoShake[16];
}

/// <summary>Matches <c>nm_camera_override_t</c> (32 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmCameraOverride
{
    public uint StructSize;
    public uint Mask;
    public float ZRotation;
    public float OffsetX;
    public float OffsetY;
    public float OffsetZ;
    public byte DisableShake;
    public fixed byte Reserved[7];
}

/// <summary>Matches <c>nm_item_filter_entry_t</c> (400 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemFilterEntry
{
    public uint StructSize;
    public uint Index;
    public uint FilterKind;
    public byte IsActive;
    public byte IsOnline;
    public fixed byte Reserved[2];
    public fixed byte Name[128];
    public fixed byte Path[256];

    public readonly string GetName()
    {
        fixed (byte* p = Name)
        {
            return Marshal.PtrToStringUTF8((nint)p, 128).TrimEnd('\0');
        }
    }

    public readonly string GetPath()
    {
        fixed (byte* p = Path)
        {
            return Marshal.PtrToStringUTF8((nint)p, 256).TrimEnd('\0');
        }
    }
}

// ── ABI 0.9.0 Stage 2 Enums & Structs ──────────────────────────────────────────────────────────

/// <summary>Matches <c>nm_item_mod_kind_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
public enum NmItemModKind : int
{
    Implicit = 0,
    Explicit = 1,
    Enchant = 2,
    Scourge = 3,
    Hidden = 4,
}

/// <summary>Matches <c>nm_item_mod_mask_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
[Flags]
public enum NmItemModMask : uint
{
    All = 0u,
    Implicit = 1u << 0,
    Explicit = 1u << 1,
    Enchant = 1u << 2,
    Scourge = 1u << 3,
    Hidden = 1u << 4,
}

/// <summary>Matches <c>nm_item_details_has_flags_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
[Flags]
public enum NmItemDetailsHasFlags : uint
{
    None = 0u,
    Mods = 1u << 0,
    Sockets = 1u << 1,
    Quality = 1u << 2,
    Gem = 1u << 3,
    Map = 1u << 4,
    Armour = 1u << 5,
    Weapon = 1u << 6,
    Charges = 1u << 7,
}

/// <summary>Matches <c>nm_buff_event_kind_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
public enum NmBuffEventKind : int
{
    Added = 1,
    Removed = 2,
}

/// <summary>Matches <c>nm_player_lifecycle_event_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
public enum NmPlayerLifecycleEvent : int
{
    Died = 1,
    Respawned = 2,
    LevelUp = 3,
}

/// <summary>Matches <c>nm_panel_p2_flags_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
[Flags]
public enum NmPanelP2Flags : uint
{
    None = 0u,
    DeathScreen = 1u << 0,
    CharacterPanel = 1u << 1,
    HideoutMapDevice = 1u << 2,
    MapReceptacle = 1u << 3,
    CraftingBench = 1u << 4,
    DynamicCraftBench = 1u << 5,
    TradeMarket = 1u << 6,
    CurrencyExchange = 1u << 7,
}

/// <summary>Matches <c>nm_packet_dir_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
public enum NmPacketDir : int
{
    S2c = 0,
    C2s = 1,
}

/// <summary>Matches <c>nm_packet_observer_flags_t</c> in <c>nativemods_abi.h</c> (ABI 0.9.0).</summary>
[Flags]
public enum NmPacketObserverFlags : uint
{
    None = 0u,
    S2cRaw = 1u << 0,
    C2sRaw = 1u << 1,
    RulesetS2c = 1u << 2,
    RulesetC2s = 1u << 3,
    All = 0x0Fu,
}

/// <summary>Matches <c>nm_item_details_t</c> (320 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemDetails
{
    public uint StructSize;
    public int Quality;
    public uint ItemLevel;
    public uint ReqLevel;
    public uint Rarity;
    public uint BaseHash32;
    public byte Identified;
    public byte Corrupted;
    public byte AccountBound;
    public byte InfluencesMask;
    public byte Mirrored;
    public byte Split;
    public byte Synthesised;
    public byte Foil;
    public byte FracturedCount;
    public byte CannotUse;
    public byte GemFlags;
    public byte HasFlags;
    public uint GemLevel;
    public uint GemMaxLevel;
    public uint GemExperience;
    public int MapTier;
    public int Armour;
    public int Evasion;
    public int EnergyShield;
    public int Ward;
    public int BlockChance;
    public int PhysMin;
    public int PhysMax;
    public int FireMin;
    public int FireMax;
    public int ColdMin;
    public int ColdMax;
    public int LightningMin;
    public int LightningMax;
    public int ChaosMin;
    public int ChaosMax;
    public int CritChance;
    public int AttackTimeMs;
    public int WeaponRange;
    public int CurrentCharges;
    public int MaxCharges;
    public int ChargesPerUse;
    public uint MemoryStrands;
    public uint Reserved0;
    public fixed byte ItemName[176];

    public readonly string GetItemName()
    {
        fixed (byte* p = ItemName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 176).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_item_mod_t</c> (192 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemMod
{
    public uint StructSize;
    public uint ModKind;
    public int Domain;
    public int GenerationType;
    public uint Hash32;
    public ushort Hash16;
    public byte IsCrafted;
    public byte IsFractured;
    public uint ValueCount;
    public fixed int Values[8];
    public uint Reserved0;
    public fixed byte Id[64];
    public fixed byte Name[64];

    public readonly string GetId()
    {
        fixed (byte* p = Id)
        {
            return Marshal.PtrToStringUTF8((nint)p, 64).TrimEnd('\0');
        }
    }

    public readonly string GetName()
    {
        fixed (byte* p = Name)
        {
            return Marshal.PtrToStringUTF8((nint)p, 64).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_item_sockets_t</c> (80 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmItemSockets
{
    public uint StructSize;
    public uint SocketCount;
    public uint LinkGroupCount;
    public fixed byte LinkGroups[6];
    public fixed byte Colors[6];
    public byte HiddenSockets;
    public fixed byte Reserved[7];
    public fixed ulong SocketedGems[6];
}

/// <summary>Matches <c>nm_buff_info_t</c> (240 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmBuffInfo
{
    public uint StructSize;
    public uint SourceEntityId;
    public float Duration;
    public float TimeLeft;
    public float TimeRate;
    public int Charges;
    public int BuffCategory;
    public ushort InstanceId;
    public ushort SkillId;
    public ushort FlaskSlot;
    public byte IsDebuff;
    public byte IsFlask;
    public byte IsInvisible;
    public byte IsRemovable;
    public byte DisplayMode;
    public byte Flags;
    public fixed byte Id[96];
    public fixed byte Name[104];

    public readonly string GetId()
    {
        fixed (byte* p = Id)
        {
            return Marshal.PtrToStringUTF8((nint)p, 96).TrimEnd('\0');
        }
    }

    public readonly string GetName()
    {
        fixed (byte* p = Name)
        {
            return Marshal.PtrToStringUTF8((nint)p, 104).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_player_identity_t</c> (104 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmPlayerIdentity
{
    public uint StructSize;
    public uint EntityId;
    public uint AllocationKey;
    public uint Experience;
    public byte Level;
    public byte ClassId;
    public byte AscendancyId;
    public byte IsDead;
    public ushort PortraitFrame;
    public ushort PortraitId;
    public fixed byte CharacterName[80];

    public readonly string GetCharacterName()
    {
        fixed (byte* p = CharacterName)
        {
            return Marshal.PtrToStringUTF8((nint)p, 80).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_actor_state_t</c> (64 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmActorState
{
    public uint StructSize;
    public uint EntityId;
    public uint CurrentAnimationId;
    public uint PrevAnimationId;
    public byte Flags;
    public byte Flags2;
    public ushort CurrentSkillId;
    public ushort CurrentActionSeq;
    public ushort CurrentActionFlags;
    public uint CurrentTargetEntityId;
    public int CurrentTargetGridX;
    public int CurrentTargetGridY;
    public ushort QueuedSkillId;
    public ushort Reserved0;
    public uint SkillCount;
    public uint DeployedCount;
    public float AnimationElapsedTime;
    public float AnimationDuration;
    public float AnimationPlaybackSpeed;
    public float AnimationNormalizedProgress;
}

/// <summary>Matches <c>nm_effect_placement_kind_t</c> (ABI 0.11.0).</summary>
public enum NmEffectPlacementKind : uint
{
    AtEntity = 0u,
    AtWorldPoint = 1u,
}

/// <summary>Matches <c>nm_effect_placement_t</c> (40 bytes, zero hidden padding; ABI 0.11.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmEffectPlacement
{
    public uint StructSize;
    public uint Kind;
    public uint EntityId;
    public float X;
    public float Y;
    public float Z;
    public float RotationRad;
    public float Scale;
    public byte* BoneNameUtf8;
}

/// <summary>Matches <c>nm_actor_skill_t</c> (112 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmActorSkill
{
    public uint StructSize;
    public ushort SkillId;
    public ushort ActionTypeId;
    public int BaseCooldownMs;
    public int CooldownMs;
    public int MaxUses;
    public int ActiveUses;
    public float NextChargeRemainingSec;
    public float NextChargeTotalSec;
    public uint VaalSoulsCurrent;
    public uint VaalSoulsCapacity;
    public byte IsVaal;
    public byte OnCooldown;
    public fixed byte Reserved[6];
    public fixed byte InternalId[64];

    public readonly string GetInternalId()
    {
        fixed (byte* p = InternalId)
        {
            return Marshal.PtrToStringUTF8((nint)p, 64).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_deployed_object_t</c> (16 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmDeployedObject
{
    public uint EntityId;
    public uint SkillId;
    public ushort ObjectTypeId;
    public fixed ushort Reserved[3];
}

/// <summary>Matches <c>nm_terrain_info_t</c> (40 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmTerrainInfo
{
    public uint StructSize;
    public uint TilesX;
    public uint TilesY;
    public uint CellsX;
    public uint CellsY;
    public uint RowStrideBytes;
    public uint Layer0ByteLen;
    public uint Layer1ByteLen;
    public short HeightStep;
    public ushort Reserved0;
    public uint TileHash;
}

/// <summary>Matches <c>nm_minimap_icon_t</c> (112 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmMinimapIcon
{
    public uint StructSize;
    public uint EntityId;
    public float WorldX;
    public float WorldY;
    public int GridX;
    public int GridY;
    public int MinimapRadius;
    public int LargeMapRadius;
    public byte IsHidden;
    public byte HasVisOverride;
    public fixed byte Reserved[6];
    public fixed byte IconId[72];

    public readonly string GetIconId()
    {
        fixed (byte* p = IconId)
        {
            return Marshal.PtrToStringUTF8((nint)p, 72).TrimEnd('\0');
        }
    }
}

/// <summary>Matches <c>nm_passive_tree_state_t</c> (48 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NmPassiveTreeState
{
    public uint StructSize;
    public uint IsAtlas;
    public uint AllocatedCount;
    public uint ClusterCount;
    public uint UnspentPoints;
    public uint UnspentAscendancy;
    public uint RefundPoints;
    public uint AscendancyTotal;
    public uint AscendancyAllocated;
    public uint AtlasPresetIndex;
    public byte ClassId;
    public byte AscendancyId;
    public ushort Reserved0;
    public uint Level;
}

/// <summary>Matches <c>nm_ground_effect_t</c> (40 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmGroundEffect
{
    public uint StructSize;
    public uint EntityId;
    public uint EffectKind;
    public float Scale;
    public byte IsHidden;
    public fixed byte Reserved[7];
    public void* GroundEffectRow;
    public ulong Reserved1;
}

/// <summary>Matches <c>nm_screens_panels_p2_t</c> (88 bytes, zero hidden padding; ABI 0.9.0).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmScreensPanelsP2
{
    public uint StructSize;
    public uint VisibleP2Panels;
    public void* DeathScreen;
    public void* CharacterPanel;
    public void* HideoutMapDevice;
    public void* MapReceptacle;
    public void* CraftingBench;
    public void* DynamicCraftBench;
    public void* TradeMarket;
    public void* CurrencyExchange;
    public fixed ulong Reserved[2];
}

/// <summary>
/// Binary layout matching <c>nm_abi_table_t</c> in <c>src/native-shim/include/nativemods_abi.h</c> (ABI 0.10.0, 233 function pointers, 1872 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmAbiTable
{
    public uint StructSize;
    public uint AbiVersion;

    /* Host info & address library (4) */
    public delegate* unmanaged[Cdecl]<NmHostInfo*, NmStatus> GetHostInfo;
    public delegate* unmanaged[Cdecl]<byte*, NmSymbolInfo*, NmStatus> LookupSymbol;
    public delegate* unmanaged[Cdecl]<uint, NmSymbolInfo*, NmStatus> GetSymbolAt;
    public delegate* unmanaged[Cdecl]<ulong, byte*, NmStatus> VerifyBytes;

    /* Hook engine (4) */
    public delegate* unmanaged[Cdecl]<byte*, void*, void**, ulong*, NmStatus> InstallInlineHook;
    public delegate* unmanaged[Cdecl]<ulong, byte*, void*, void**, ulong*, NmStatus> InstallInlineHookAt;
    public delegate* unmanaged[Cdecl]<void*, uint, void*, void**, ulong*, NmStatus> InstallVtableHook;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> RemoveHook;

    /* Main-thread frame queue (4) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<float, void*, void>, void*, ulong*, NmStatus> RegisterFrameCallback;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UnregisterFrameCallback;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<void*, void>, void*, NmStatus> EnqueueMainThread;
    public delegate* unmanaged[Cdecl]<float, uint, NmStatus> DrainMainThreadQueue;

    /* SEH / C++ exception wall (1) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<void*, long>, void*, long*, NmExceptionInfo*, NmStatus> CallGuarded;

    /* Win64 game allocator ABI wrapper (2) */
    public delegate* unmanaged[Cdecl]<nuint, nuint, ushort, void**, NmStatus> GameAlloc;
    public delegate* unmanaged[Cdecl]<void*, nuint, NmStatus> GameFree;

    /* File overlay hook registration (3) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<byte*, byte**, nuint*, void*, NmStatus>, delegate* unmanaged[Cdecl]<byte*, void*, void>, void*, ulong*, NmStatus> RegisterFileOverlay;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UnregisterFileOverlay;
    public delegate* unmanaged[Cdecl]<byte*, byte**, nuint*, NmStatus> ResolveFileOverlay;

    /* Host-ruleset & chat fallback channels (6) */
    public delegate* unmanaged[Cdecl]<uint, delegate* unmanaged[Cdecl]<uint, byte*, uint, void*, void>, void*, ulong*, NmStatus> RegisterRulesetHandler;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UnregisterRulesetHandler;
    public delegate* unmanaged[Cdecl]<uint, byte*, uint, NmStatus> SendRulesetPacket;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<byte*, byte*, void*, int>, void*, ulong*, NmStatus> RegisterChatChannelHandler;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UnregisterChatChannelHandler;
    public delegate* unmanaged[Cdecl]<byte*, NmStatus> SendChatLine;

    /* Native disk file overlay directories & buffer release (4) */
    public delegate* unmanaged[Cdecl]<byte*, ulong*, NmStatus> RegisterFileOverlayDir;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UnregisterFileOverlayDir;
    public delegate* unmanaged[Cdecl]<byte*, nuint*, NmStatus> HasFileOverlay;
    public delegate* unmanaged[Cdecl]<byte*, NmStatus> FreeFileOverlayBuffer;

    /* Live FMOD 2.03 (.ogg) & engine audio playback (5) */
    public delegate* unmanaged[Cdecl]<byte*, float, int, int*, NmStatus> AudioPlayOgg;
    public delegate* unmanaged[Cdecl]<byte*, float, int*, NmStatus> AudioPlayEvent;
    public delegate* unmanaged[Cdecl]<int, NmStatus> AudioStop;
    public delegate* unmanaged[Cdecl]<int, float, NmStatus> AudioSetVolume;
    public delegate* unmanaged[Cdecl]<int, int*, NmStatus> AudioIsPlaying;

    /* Live native UI bridge (6) */
    public delegate* unmanaged[Cdecl]<void**, NmStatus> UiGetRoot;
    public delegate* unmanaged[Cdecl]<byte*, void**, NmStatus> UiCreateWindow;
    public delegate* unmanaged[Cdecl]<void*, byte*, void**, NmStatus> UiFindChild;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiSetVisible;
    public delegate* unmanaged[Cdecl]<void*, byte*, int, NmStatus> UiSetText;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, void*, void>, void*, ulong*, NmStatus> UiSubscribeClick;

    /* Fast overlay path pre-filter & live connection generation token (2) */
    public delegate* unmanaged[Cdecl]<ulong, byte**, nuint, NmStatus> SetFileOverlayKnownPaths;
    public delegate* unmanaged[Cdecl]<ulong*, NmStatus> GetActiveConnectionToken;

    /* ABI 0.2.0: Multi-mod pre/post hook chains & 8-arg/float guarded native calls (4) */
    public delegate* unmanaged[Cdecl]<ulong, byte*, int, int, delegate* unmanaged[Cdecl]<NmHookContext*, void*, void>, void*, ulong*, NmStatus> InstallInlineChainHook;
    public delegate* unmanaged[Cdecl]<byte*, int, int, delegate* unmanaged[Cdecl]<NmHookContext*, void*, void>, void*, ulong*, NmStatus> InstallInlineChainHookSym;
    public delegate* unmanaged[Cdecl]<void*, uint, int, int, delegate* unmanaged[Cdecl]<NmHookContext*, void*, void>, void*, ulong*, NmStatus> InstallVtableChainHook;
    public delegate* unmanaged[Cdecl]<NmNativeCallDesc*, NmExceptionInfo*, NmStatus> CallNativeGuarded;

    /* ABI 0.2.0: Stock game file reads & hot-reload invalidation (2) */
    public delegate* unmanaged[Cdecl]<byte*, byte**, nuint*, NmStatus> FilesReadStock;
    public delegate* unmanaged[Cdecl]<byte*, NmStatus> FilesInvalidate;

    /* ABI 0.2.0: Raw packets & 0x02FC+ opcode handler group (4) */
    public delegate* unmanaged[Cdecl]<ushort, byte*, uint, NmStatus> SendRawPacket;
    public delegate* unmanaged[Cdecl]<ushort, ushort, delegate* unmanaged[Cdecl]<ushort, void*, byte*, uint, void*, int>, void*, ulong*, NmStatus> RegisterOpcodeHandlerGroup;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UnregisterOpcodeHandlerGroup;
    public delegate* unmanaged[Cdecl]<void*, void*, ulong, NmStatus> StreamRead;

    /* ABI 0.2.0: Extended live native UI controls (15) */
    public delegate* unmanaged[Cdecl]<void*, byte*, void**, NmStatus> UiCreateWindowInto;
    public delegate* unmanaged[Cdecl]<void*, float*, float*, float*, float*, NmStatus> UiGetRect;
    public delegate* unmanaged[Cdecl]<void*, float, float, NmStatus> UiSetPosition;
    public delegate* unmanaged[Cdecl]<void*, float, float, NmStatus> UiSetSize;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiSetEnabled;
    public delegate* unmanaged[Cdecl]<void*, void*, NmStatus> UiRemoveChild;
    public delegate* unmanaged[Cdecl]<void*, NmStatus> UiDestroyControl;
    public delegate* unmanaged[Cdecl]<void*, byte*, nuint, nuint*, NmStatus> UiTextboxGetText;
    public delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> UiTextboxSetText;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, void*, void>, void*, ulong*, NmStatus> UiTextboxSubscribeChanged;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, void*, void>, void*, ulong*, NmStatus> UiTextboxSubscribeSubmitted;
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiCheckboxGetChecked;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiCheckboxSetChecked;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, void*, void>, void*, ulong*, NmStatus> UiCheckboxSubscribeChanged;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UiUnsubscribe;

    /* ABI 0.2.0: Clipboard (2) */
    public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, NmStatus> ClipboardGetText;
    public delegate* unmanaged[Cdecl]<byte*, NmStatus> ClipboardSetText;

    /* ABI 0.2.0: Control enabled readback (1) */
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiGetEnabled;

    /* ABI 0.3.0: Native stock-tree UI traversal & layout helpers (14; slots 69..82) */
    public delegate* unmanaged[Cdecl]<void**, NmStatus> UiGetActiveRoot;
    public delegate* unmanaged[Cdecl]<void*, uint*, NmStatus> UiGetChildCount;
    public delegate* unmanaged[Cdecl]<void*, uint, void**, NmStatus> UiGetChildAt;
    public delegate* unmanaged[Cdecl]<void*, ulong*, NmStatus> UiGetVtable;
    public delegate* unmanaged[Cdecl]<void*, ushort*, NmStatus> UiGetControlTag;
    public delegate* unmanaged[Cdecl]<void*, byte*, nuint, nuint*, NmStatus> UiGetControlId;
    public delegate* unmanaged[Cdecl]<void*, void**, NmStatus> UiGetControlParent;
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiIsVisible;
    public delegate* unmanaged[Cdecl]<void*, float, NmStatus> UiSetWidth;
    public delegate* unmanaged[Cdecl]<void*, float, NmStatus> UiSetHeight;
    public delegate* unmanaged[Cdecl]<void*, byte*, void**, NmStatus> UiCreateCheckBoxChild;
    public delegate* unmanaged[Cdecl]<void*, int, void**, NmStatus> UiCreateStackLayout;
    public delegate* unmanaged[Cdecl]<void*, NmStatus> UiLayoutUpdate;
    public delegate* unmanaged[Cdecl]<void*, uint, float, uint, float, NmStatus> UiSetAnchor;

    /* ABI 0.3.0: Screens & Tabs (2; slots 83..84) */
    public delegate* unmanaged[Cdecl]<NmScreensState*, NmStatus> ScreensGetState;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, void*, ulong, void*, void>, void*, NmStatus> ScreensSetCallback;

    /* ABI 0.3.0: Input interception & text focus (2; slots 85..86) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<NmInputEvent*, void*, int>, void*, NmStatus> InputSetCallback;
    public delegate* unmanaged[Cdecl]<int*, NmStatus> InputIsTextFocused;

    /* ABI 0.3.0: Hover & Cursor item inspection (1; slot 87) */
    public delegate* unmanaged[Cdecl]<NmHoverState*, NmStatus> HoverGetState;

    /* ABI 0.3.0: Pre-Game character creation hooks (1; slot 88) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<byte*, byte*, byte*, byte*, nuint, void*, int>, delegate* unmanaged[Cdecl]<byte*, byte*, ushort, void*, void>, void*, NmStatus> PreGameSetCallbacks;

    /* ABI 0.4.0: Live World entities & client objects (5; slots 89..93) */
    public delegate* unmanaged[Cdecl]<NmWorldEntitySnapshot*, NmStatus> WorldGetLocalPlayer;
    public delegate* unmanaged[Cdecl]<NmWorldEntityQuery*, NmWorldEntitySnapshot*, uint, uint*, uint*, NmStatus> WorldListEntities;
    public delegate* unmanaged[Cdecl]<uint, NmWorldEntitySnapshot*, NmStatus> WorldGetEntity;
    public delegate* unmanaged[Cdecl]<byte*, float, float, float, ulong*, NmStatus> WorldCreateClientObject;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> WorldRemoveClientObject;

    /* ABI 0.4.0: Live Stats reads, local writes & high-ID enumeration (3; slots 94..96) */
    public delegate* unmanaged[Cdecl]<uint, int, int*, NmStatus> StatsReadEntity;
    public delegate* unmanaged[Cdecl]<uint, int, int, NmStatus> StatsSetLocalEntity;
    public delegate* unmanaged[Cdecl]<uint, NmStatEntry*, uint, uint*, uint*, NmStatus> StatsListEntity;

    /* ABI 0.4.0: Live Area lifecycle metadata & hooks (2; slots 97..98) */
    public delegate* unmanaged[Cdecl]<NmAreaInfo*, NmStatus> LifecycleGetAreaInfo;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, NmAreaInfo*, void*, void>, void*, NmStatus> LifecycleSetAreaCallback;

    /* ABI 0.4.0: Item Filter state, cached world-item results, evaluation & reload hook (5; slots 99..103) */
    public delegate* unmanaged[Cdecl]<NmItemFilterState*, NmStatus> FilterGetState;
    public delegate* unmanaged[Cdecl]<NmStatus> FilterReload;
    public delegate* unmanaged[Cdecl]<uint, NmItemFilterResult*, NmStatus> FilterGetWorldItemResult;
    public delegate* unmanaged[Cdecl]<uint, NmItemFilterResult*, NmStatus> FilterEvaluateEntity;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, NmItemFilterState*, void*, void>, void*, NmStatus> FilterSetReloadCallback;

    /* ABI 0.4.0: Camera state, world-to-screen projection & zoom override (3; slots 104..106) */
    public delegate* unmanaged[Cdecl]<NmCameraState*, NmStatus> CameraGetState;
    public delegate* unmanaged[Cdecl]<float, float, float, float*, float*, int*, NmStatus> CameraWorldToScreen;
    public delegate* unmanaged[Cdecl]<float, NmStatus> CameraSetZoomOverride;

    /* ABI 0.5.0: Programmatic & Rich UI Controls (22; slots 107..128) */
    public delegate* unmanaged[Cdecl]<int, void*, byte*, void**, NmStatus> UiCreateControl;
    public delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> UiPictureSetTexture;
    public delegate* unmanaged[Cdecl]<void*, float*, float*, NmStatus> UiScrollableGetScroll;
    public delegate* unmanaged[Cdecl]<void*, float, NmStatus> UiScrollableSetScroll;
    public delegate* unmanaged[Cdecl]<void*, void**, NmStatus> UiScrollableGetContent;
    public delegate* unmanaged[Cdecl]<void*, uint*, NmStatus> UiTabContainerGetCount;
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiTabContainerGetActive;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiTabContainerSelect;
    public delegate* unmanaged[Cdecl]<void*, byte*, uint, int, void**, NmStatus> UiTabContainerAddTab;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, int, void*, void>, void*, ulong*, NmStatus> UiTabContainerSubscribeChanged;
    public delegate* unmanaged[Cdecl]<void*, uint*, NmStatus> UiComboBoxGetCount;
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiComboBoxGetSelected;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiComboBoxSetSelected;
    public delegate* unmanaged[Cdecl]<void*, byte*, int, uint, uint*, NmStatus> UiComboBoxAddItem;
    public delegate* unmanaged[Cdecl]<void*, NmStatus> UiComboBoxClear;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, int, void*, void>, void*, ulong*, NmStatus> UiComboBoxSubscribeChanged;
    public delegate* unmanaged[Cdecl]<void*, uint*, NmStatus> UiListBoxGetCount;
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiListBoxGetSelected;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiListBoxSetSelected;
    public delegate* unmanaged[Cdecl]<void*, uint, void*, ulong, NmStatus> UiListBoxInsertItem;
    public delegate* unmanaged[Cdecl]<void*, NmStatus> UiListBoxClear;
    public delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, int, void*, void>, void*, ulong*, NmStatus> UiListBoxSubscribeChanged;

    /* ABI 0.5.0: Stock Item Tooltip Augmentation (2; slots 129..130) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<void*, NmItemSnapshot*, int, void*, void>, void*, NmStatus> TooltipSetItemAugmentCallback;
    public delegate* unmanaged[Cdecl]<void*, byte*, uint, int, NmStatus> TooltipAddItemSection;

    /* ABI 0.5.0: Custom Stash Affinity Router (1; slot 131) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<NmItemSnapshot*, int, NmAffinityRouteResult*, void*, int>, void*, NmStatus> AffinitySetRouterCallback;

    /* ABI 0.5.0: Native Extend Registries (7; slots 132..138) */
    public delegate* unmanaged[Cdecl]<byte*, uint, uint, int, delegate* unmanaged[Cdecl]<uint, byte*, byte*, nuint, nuint*, void*, NmStatus>, void*, ulong*, NmStatus> GealRegisterBuiltin;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> GealUnregisterBuiltin;
    public delegate* unmanaged[Cdecl]<uint, byte*, byte*, byte*, nuint, nuint*, NmStatus> GealInvokeFunction;
    public delegate* unmanaged[Cdecl]<uint, NmNativeRulesetCallbacks*, void*, ulong*, NmStatus> RulesetRegisterNative;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> RulesetUnregisterNative;
    public delegate* unmanaged[Cdecl]<byte*, NmCustomUiControlCallbacks*, void*, ulong*, NmStatus> UiRegisterCustomControlKind;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> UiUnregisterCustomControlKind;

    /* ABI 0.6.0: Phase 5 Stacks, Compact Sockets & Live World VFX / Transform (6; slots 139..144) */
    public delegate* unmanaged[Cdecl]<int, NmStatus> StackSetU32WireEnabled;
    public delegate* unmanaged[Cdecl]<int, NmStatus> StackSetFormatMillionsEnabled;
    public delegate* unmanaged[Cdecl]<uint, uint, NmStatus> StackSetEntityOverride;
    public delegate* unmanaged[Cdecl]<int, NmStatus> UiSetCompactSocketsEnabled;
    public delegate* unmanaged[Cdecl]<uint, byte*, NmStatus> WorldPlayEffect;
    public delegate* unmanaged[Cdecl]<byte*, float, float, float, float, float, ulong*, NmStatus> WorldCreateClientObjectEx;

    /* ABI 0.7.0: Protocol 1.3.0 Allocation, Life Pools & Quest Flags (5; slots 145..149) */
    public delegate* unmanaged[Cdecl]<uint, uint*, NmStatus> WorldGetPlayerAllocationKey;
    public delegate* unmanaged[Cdecl]<uint, NmWorldItemAllocation*, NmStatus> WorldGetWorldItemAllocation;
    public delegate* unmanaged[Cdecl]<uint, NmLifePools*, NmStatus> WorldGetEntityLifePools;
    public delegate* unmanaged[Cdecl]<uint, uint, int, int*, NmStatus> WorldHasPlayerQuestFlag;
    public delegate* unmanaged[Cdecl]<uint, int, uint*, uint, uint*, uint*, NmStatus> WorldListPlayerQuestFlags;

    /* ABI 0.8.0: Generic Dear ImGui + ImPlot Overlay, Log Ring & Playtest Control (12; slots 150..161) */
    public delegate* unmanaged[Cdecl]<NmOverlayState*, NmStatus> OverlayGetState;
    public delegate* unmanaged[Cdecl]<int, NmStatus> OverlaySetVisible;
    public delegate* unmanaged[Cdecl]<NmOverlayConfig*, NmStatus> OverlaySetConfig;
    public delegate* unmanaged[Cdecl]<byte*, uint, ulong, NmStatus> OverlaySubmitFrame;
    public delegate* unmanaged[Cdecl]<byte*, uint, uint*, NmStatus> OverlayPollEvents;
    public delegate* unmanaged[Cdecl]<uint, uint, uint, byte*, NmStatus> OverlayUploadTexture;
    public delegate* unmanaged[Cdecl]<uint, NmStatus> OverlayDestroyTexture;
    public delegate* unmanaged[Cdecl]<int, ulong*, NmStatus> OverlayRequestScreenshot;
    public delegate* unmanaged[Cdecl]<ulong, uint*, uint*, byte*, uint, uint*, NmStatus> OverlayReadScreenshot;
    public delegate* unmanaged[Cdecl]<ulong, byte*, uint, uint*, ulong*, NmStatus> OverlayReadLogs;
    public delegate* unmanaged[Cdecl]<int, int, int, NmStatus> OverlaySetWindowMode;
    public delegate* unmanaged[Cdecl]<uint, uint, int, int, int, NmStatus> OverlaySendInput;

    /* ABI 0.9.0 Stage 1: UI Completeness (14; slots 162..175) */
    public delegate* unmanaged[Cdecl]<void*, byte*, int, NmStatus> UiPictureSetTextureEx;
    public delegate* unmanaged[Cdecl]<void*, float, float, NmStatus> UiScrollableSetRange;
    public delegate* unmanaged[Cdecl]<void*, NmStatus> UiScrollableUpdateBounds;
    public delegate* unmanaged[Cdecl]<void*, byte*, byte*, uint, int, void**, NmStatus> UiTabContainerAddTabEx;
    public delegate* unmanaged[Cdecl]<void*, NmStatus> UiTabContainerClearTabs;
    public delegate* unmanaged[Cdecl]<void*, byte*, nuint, nuint*, NmStatus> UiComboBoxGetSelectedText;
    public delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiSetAutoWidth;
    public delegate* unmanaged[Cdecl]<void*, uint, NmStatus> UiLabelSetColor;
    public delegate* unmanaged[Cdecl]<void*, byte*, nuint, nuint*, NmStatus> UiGetText;
    public delegate* unmanaged[Cdecl]<void*, int*, NmStatus> UiClassifyControl;
    public delegate* unmanaged[Cdecl]<void*, void*, int, NmStatus> UiAddChild;
    public delegate* unmanaged[Cdecl]<NmStatus> UiInGameCloseAllPanels;
    public delegate* unmanaged[Cdecl]<uint, uint, uint, ushort, ushort, NmStatus> UiSplitWindowShow;
    public delegate* unmanaged[Cdecl]<int, NmStatus> UiInventorySetCosmetics;

    /* ABI 0.9.0 Stage 1: 3D Spatial Audio (3; slots 176..178) */
    public delegate* unmanaged[Cdecl]<byte*, float, float, float, float, float, float, int, int*, NmStatus> AudioPlayOgg3d;
    public delegate* unmanaged[Cdecl]<int, float, float, float, float, float, NmStatus> AudioSetChannel3d;
    public delegate* unmanaged[Cdecl]<float, float, float, float, float, float, float, float, float, NmStatus> AudioSetListener3d;

    /* ABI 0.9.0 Stage 1: Inventory, Stash & Enriched Item Snapshot (6; slots 179..184) */
    public delegate* unmanaged[Cdecl]<uint, NmInventoryInfo*, NmStatus> InvGetInfo;
    public delegate* unmanaged[Cdecl]<uint, NmItemSnapshot*, uint, uint*, uint*, NmStatus> InvListItems;
    public delegate* unmanaged[Cdecl]<void*, NmItemExtra*, NmStatus> ItemGetExtra;
    public delegate* unmanaged[Cdecl]<uint, NmStashTabInfo*, uint, uint*, uint*, NmStatus> StashListTabs;
    public delegate* unmanaged[Cdecl]<uint, uint, NmStatus> StashSelectTab;
    public delegate* unmanaged[Cdecl]<uint, NmAffinityTarget*, uint, uint*, uint*, NmStatus> StashGetAffinities;

    /* ABI 0.9.0 Stage 1: Enriched WorldEntity, WorldLabel & Entity Lifecycle (3; slots 185..187) */
    public delegate* unmanaged[Cdecl]<uint, NmWorldEntityExtra*, NmStatus> WorldGetEntityExtra;
    public delegate* unmanaged[Cdecl]<NmWorldLabelState*, NmStatus> WorldGetLabelState;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, uint, NmWorldEntitySnapshot*, void*, void>, void*, NmStatus> WorldSetEntityLifecycleCallback;

    /* ABI 0.9.0 Stage 1: Extended Screens Panels & Local Chat (2; slots 188..189) */
    public delegate* unmanaged[Cdecl]<NmScreensPanelsEx*, NmStatus> ScreensGetPanelHandles;
    public delegate* unmanaged[Cdecl]<byte*, byte*, uint, NmStatus> ChatAddLocal;

    /* ABI 0.9.0 Stage 1: Extended Camera & Overrides (2; slots 190..191) */
    public delegate* unmanaged[Cdecl]<NmCameraStateEx*, NmStatus> CameraGetStateEx;
    public delegate* unmanaged[Cdecl]<NmCameraOverride*, NmStatus> CameraSetOverrides;

    /* ABI 0.9.0 Stage 1: Extended Item Filter (4; slots 192..195) */
    public delegate* unmanaged[Cdecl]<NmItemFilterEntry*, uint, uint*, uint*, NmStatus> FilterListInstalled;
    public delegate* unmanaged[Cdecl]<byte*, uint, NmStatus> FilterSelect;
    public delegate* unmanaged[Cdecl]<byte*, uint, NmItemFilterResult*, byte*, nuint, nuint*, NmStatus> FilterParseAndEvaluate;
    public delegate* unmanaged[Cdecl]<uint, byte*, nuint, nuint*, NmStatus> FilterGetWorldItemCustomSound;

    /* ABI 0.9.0 Stage 1: Live Stats Callback, GEAL Builtins & Address Library Lookup (5; slots 196..200) */
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, int, int, void*, void>, void*, NmStatus> StatsSetChangedCallback;
    public delegate* unmanaged[Cdecl]<uint*, NmStatus> GealGetStockBuiltinCount;
    public delegate* unmanaged[Cdecl]<uint, byte*, nuint, nuint*, NmStatus> GealGetStockBuiltinAt;
    public delegate* unmanaged[Cdecl]<byte*, uint*, NmStatus> LookupOffset;
    public delegate* unmanaged[Cdecl]<byte*, long*, byte*, nuint, nuint*, int*, NmStatus> LookupConstant;

    /* ABI 0.9.0 Stage 2 Batch 1: Deep Item Inspection (3; slots 201..203) */
    public delegate* unmanaged[Cdecl]<void*, NmItemDetails*, NmStatus> ItemGetDetails;
    public delegate* unmanaged[Cdecl]<void*, uint, NmItemMod*, uint, uint*, uint*, NmStatus> ItemListMods;
    public delegate* unmanaged[Cdecl]<void*, NmItemSockets*, NmStatus> ItemGetSockets;

    /* ABI 0.9.0 Stage 2 Batch 2: Active Buffs / Debuffs / Flasks (2; slots 204..205) */
    public delegate* unmanaged[Cdecl]<uint, NmBuffInfo*, uint, uint*, uint*, NmStatus> WorldListEntityBuffs;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, uint, ushort, NmBuffInfo*, void*, void>, void*, NmStatus> WorldSetBuffCallback;

    /* ABI 0.9.0 Stage 2 Batch 3: Player Identity, Lifecycle & Actor/Skills (5; slots 206..210) */
    public delegate* unmanaged[Cdecl]<uint, NmPlayerIdentity*, NmStatus> WorldGetPlayerIdentity;
    public delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, uint, uint, uint, void*, void>, void*, NmStatus> WorldSetPlayerLifecycleCallback;
    public delegate* unmanaged[Cdecl]<uint, NmActorState*, NmStatus> WorldGetActorState;
    public delegate* unmanaged[Cdecl]<uint, NmActorSkill*, uint, uint*, uint*, NmStatus> WorldListActorSkills;
    public delegate* unmanaged[Cdecl]<uint, NmDeployedObject*, uint, uint*, uint*, NmStatus> WorldListDeployedObjects;

    /* ABI 0.9.0 Stage 2 Batch 4: Terrain/Minimap, Passive/Atlas Tree, Monster Mods & GroundEffect (9; slots 211..219) */
    public delegate* unmanaged[Cdecl]<NmTerrainInfo*, NmStatus> WorldGetTerrainInfo;
    public delegate* unmanaged[Cdecl]<uint, byte*, uint, uint*, NmStatus> WorldReadTerrainWalkability;
    public delegate* unmanaged[Cdecl]<float, float, int, float*, NmStatus> WorldGetTerrainHeight;
    public delegate* unmanaged[Cdecl]<NmMinimapIcon*, uint, uint*, uint*, NmStatus> WorldListMinimapIcons;
    public delegate* unmanaged[Cdecl]<int, NmPassiveTreeState*, NmStatus> PassiveGetTreeState;
    public delegate* unmanaged[Cdecl]<int, int, ushort*, uint, uint*, uint*, NmStatus> PassiveListAllocated;
    public delegate* unmanaged[Cdecl]<int, byte*, NmStatus> PassiveSetSearchText;
    public delegate* unmanaged[Cdecl]<uint, uint, NmItemMod*, uint, uint*, uint*, NmStatus> WorldListMonsterMods;
    public delegate* unmanaged[Cdecl]<uint, NmGroundEffect*, NmStatus> WorldGetGroundEffect;

    /* ABI 0.9.0 Stage 2 Batch 5: Missing InGameUI P2 Panels & Read-Only Stock Packet Observer (3; slots 220..222) */
    public delegate* unmanaged[Cdecl]<NmScreensPanelsP2*, NmStatus> ScreensGetP2Panels;
    public delegate* unmanaged[Cdecl]<uint, delegate* unmanaged[Cdecl]<int, ushort, uint, byte*, uint, void*, void>, void*, ulong*, NmStatus> NetRegisterPacketObserver;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> NetUnregisterPacketObserver;

    /* ABI 0.9.0: Game data decompression (1; slot 223) */
    public delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, NmStatus> FilesOodleDecompress;

    // ABI 0.10.0, slots 224..232.
    public delegate* unmanaged[Cdecl]<byte*, byte*, uint, ulong*, NmStatus> ActionRegisterAlias;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> ActionUnregister;
    public delegate* unmanaged[Cdecl]<byte*, ushort*, byte*, NmStatus> ActionQueryHash;
    public delegate* unmanaged[Cdecl]<ushort*, uint, uint*, NmStatus> ActionListRegistered;
    public delegate* unmanaged[Cdecl]<byte*, delegate* unmanaged[Cdecl]<ushort, uint, nint, void>, nint, ulong*, NmStatus> ActionSubscribeAdapter;
    public delegate* unmanaged[Cdecl]<byte*, NmProjectilePolicy*, ulong*, NmStatus> ActionSetProjectilePolicy;
    public delegate* unmanaged[Cdecl]<byte*, NmAnimationOverride*, ulong*, NmStatus> ActionSetAnimationOverride;
    public delegate* unmanaged[Cdecl]<ulong, NmStatus> ActionClearOverride;
    public delegate* unmanaged[Cdecl]<NmActionDiagnostics*, NmStatus> ActionGetDiagnostics;

    // ABI 0.11.0, slots 233..239.
    public delegate* unmanaged[Cdecl]<byte*, NmEffectPlacement*, ulong*, NmStatus> WorldPlayEffectEx;
    public delegate* unmanaged[Cdecl]<ulong, float, float, float, float, float, NmStatus> WorldEffectSetTransform;
    public delegate* unmanaged[Cdecl]<ulong, byte*, float, float, float, float, NmStatus> WorldEffectSetParam;
    public delegate* unmanaged[Cdecl]<ulong, byte, NmStatus> WorldEffectStop;
    public delegate* unmanaged[Cdecl]<byte*, NmStatus> WorldPreloadEffect;
    public delegate* unmanaged[Cdecl]<
        delegate* unmanaged[Cdecl]<uint, uint, byte*, void*, void>, void*, NmStatus> SetShaderDiagCallback;
    public delegate* unmanaged[Cdecl]<uint, byte*, float*, float*, float*, NmStatus> WorldGetBoneWorldPosition;

    // ABI 0.12.0, slot 240.
    public delegate* unmanaged[Cdecl]<NmStatus> FilesHotReloadAll;
}

/// <summary>Matches <c>nm_atlas_widget_desc_t</c> (672 bytes, zero hidden padding).</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct NmAtlasWidgetDesc
{
    public uint StructSize;
    public uint Kind;
    public int Progress;
    public int MaxProgress;
    public byte IsActive;
    public byte Reserved0;
    public ushort Reserved1;
    public float OffsetX;
    public float OffsetY;
    public uint Reserved2;
    public fixed byte Title[64];
    public fixed byte Tooltip[256];
    public fixed byte ActiveTooltip[256];
    public fixed byte Text[64];
}
