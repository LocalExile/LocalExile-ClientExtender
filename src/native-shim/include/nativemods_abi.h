#ifndef NATIVEMODS_ABI_H
#define NATIVEMODS_ABI_H

/*
 * NativeMods 3.29 Script Extender — Public C ABI (LocalExile.ClientHost.dll)
 *
 * Shared contract between:
 *   - src/native-shim/              (C++20 Win64 native shim)
 *   - src/LocalExile.Client.Host/   (.NET 10 managed host NativeShimBridge)
 *
 * All addresses in the client are RVAs relative to the loaded module base
 * (DYNAMIC_BASE is enabled on 3.29.3c / 3.29.3d; nominal base 0x140000000).
 * All callbacks and game calls follow the Win64 x64 ABI (unified cdecl).
 */

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(NATIVEMODS_SHIM_EXPORTS)
#    define NM_API __declspec(dllexport)
#  elif defined(NATIVEMODS_SHIM_STATIC)
#    define NM_API
#  else
#    define NM_API __declspec(dllimport)
#  endif
#  define NM_CALL __cdecl
#else
#  define NM_API __attribute__((visibility("default")))
#  define NM_CALL
#endif

/* Semantic ABI version encoded as (major << 16) | (minor << 8) | patch. */
#define NM_ABI_VERSION_MAJOR 0u
#define NM_ABI_VERSION_MINOR 12u
#define NM_ABI_VERSION_PATCH 0u
#define NM_ABI_VERSION ((NM_ABI_VERSION_MAJOR << 16) | (NM_ABI_VERSION_MINOR << 8) | NM_ABI_VERSION_PATCH)

/* Ground-truth protocol & runtime constants (verified in 08/10-verification.md & Phase 1/4 RE). */
#define NM_NOMINAL_IMAGE_BASE            0x140000000ull
#define NM_MSVC_CXX_EXCEPTION_CODE       0xE06D7363u
#define NM_OPCODE_PLAY_C2S               0x000Eu
#define NM_OPCODE_CREATE_CHAR_C2S        0x0012u
#define NM_OPCODE_CREATE_CHAR_S2C        0x0013u
#define NM_OPCODE_RULESET_S2C            0x02C9u
#define NM_OPCODE_RULESET_C2S            0x02CAu
#define NM_OPCODE_CHAT_S2C               0x0017u
#define NM_OPCODE_CHAT_C2S               0x0015u
#define NM_OPCODE_RESERVED_MIN           0x02FCu
#define NM_RULESET_MAX_PAYLOAD           0xFFFFu
#define NM_RULESET_SLOT_COUNT            0xAFu
#define NM_RULESET_FIRST_FREE_NATIVE_ID  0xAEu
#define NM_RULESET_VTABLE_SLOTS          9u
#define NM_RULESET_BASE_SIZE             0x18u
#define NM_CHAT_FALLBACK_PREFIX          "##NM "
#define NM_DEFAULT_ALLOC_TAG             0x0500u
#define NM_TAG_LEAGUE_CARD               0xDC35u
#define NM_TAG_INV_ITEM_VIEW             0xC004u

/* Build identifiers recognized by SHA-256 of the unpatched client executable. */
typedef enum nm_build_id_t {
    NM_BUILD_UNKNOWN         = 0,
    NM_BUILD_3_29_3C_327984  = 1, /* SHA-256 cc8aa383...5964c */
    NM_BUILD_3_29_3C_328126  = 2, /* SHA-256 01a22fac...a70cf (3.29.3.5 hotfix) */
    NM_BUILD_3_29_3D_328228  = 3, /* SHA-256 e9ba3d31...1f53d */
    NM_BUILD_SYNTHETIC       = 0x7FFF /* Host-side unit test / simulation mode */
} nm_build_id_t;

/* Return status codes for all C ABI calls. */
typedef enum nm_status_t {
    NM_OK                           =  0,
    NM_ERR_INVALID_ARG              = -1,
    NM_ERR_NOT_INITIALIZED          = -2,
    NM_ERR_UNSUPPORTED_BUILD        = -3,
    NM_ERR_SYMBOL_NOT_FOUND         = -4,
    NM_ERR_SYMBOL_UNVERIFIED        = -5,
    NM_ERR_BYTE_MISMATCH            = -6,
    NM_ERR_HOOK_ALREADY_INSTALLED   = -7,
    NM_ERR_HOOK_NOT_FOUND           = -8,
    NM_ERR_ALLOC_FAILED             = -9,
    NM_ERR_GAME_EXCEPTION           = -10,
    NM_ERR_BUFFER_TOO_SMALL         = -11,
    NM_ERR_QUEUE_FULL               = -12,
    NM_ERR_RUNTIME_BOOT_FAILED      = -13,
    NM_ERR_NOT_SUPPORTED_ON_PLATFORM = -14,
    NM_ERR_PAYLOAD_TOO_LARGE        = -15,
    NM_ERR_ALREADY_EXISTS           = -16,
    NM_ERR_NOT_FOUND                = -17,
    NM_ERR_INVALID_DATA             = -18
} nm_status_t;

/* Largest output nm_files_oodle_decompress accepts (also the compressed-input cap). */
#define NM_OODLE_MAX_DECOMPRESSED_BYTES  (16u * 1024u * 1024u)

/* Host runtime feature / state flags. */
typedef enum nm_host_flags_t {
    NM_HOST_FLAG_NONE             = 0u,
    NM_HOST_FLAG_INITIALIZED      = 1u << 0,
    NM_HOST_FLAG_FRAME_HOOK_ARMED = 1u << 1,
    NM_HOST_FLAG_CORECLR_BOOTING  = 1u << 2,
    NM_HOST_FLAG_CORECLR_BOOTED   = 1u << 3,
    NM_HOST_FLAG_PROXY_MODE       = 1u << 4,
    NM_HOST_FLAG_SIMULATED        = 1u << 5,
    /* Every live FileSystem read route and the path-hash lookup are hooked, so the game reads what overlays resolve. */
    NM_HOST_FLAG_FILE_HOOKS_ARMED = 1u << 6
} nm_host_flags_t;

/* Address library symbol kinds. */
typedef enum nm_symbol_kind_t {
    NM_SYM_CODE        = 0,
    NM_SYM_DATA        = 1,
    NM_SYM_VTABLE      = 2,
    NM_SYM_IMPORT_SLOT = 3,
    NM_SYM_GLOBAL_REF  = 4
} nm_symbol_kind_t;

/* Verification status of an address library entry for the active build. */
typedef enum nm_symbol_status_t {
    NM_SYM_STATUS_UNVERIFIED      = 0, /* e.g. unverified_3_29_3c (rva == 0) */
    NM_SYM_STATUS_STATIC_VERIFIED = 1, /* static_verified */
    NM_SYM_STATUS_LIVE_VERIFIED   = 2, /* live_verified */
    NM_SYM_STATUS_DOC_VERIFIED    = 3, /* doc_verified */
    NM_SYM_STATUS_CODE_SHARED     = 4  /* code_shared_3_29_3c */
} nm_symbol_status_t;

/* Opaque handle for an installed inline detour or vtable hook. */
typedef uint64_t nm_hook_handle_t;
#define NM_HOOK_INVALID ((nm_hook_handle_t)0ull)

typedef enum nm_hook_kind_t {
    NM_HOOK_INLINE_DETOUR = 1,
    NM_HOOK_VTABLE_SLOT   = 2
} nm_hook_kind_t;

typedef enum nm_hook_phase_t {
    NM_HOOK_PHASE_PRE  = 0,
    NM_HOOK_PHASE_POST = 1
} nm_hook_phase_t;

/* Shared register/argument context for multi-mod pre/post hook chains (0.2.0). */
typedef struct nm_hook_context_t {
    uint64_t args[8];         /* arg0..3 from RCX..R9 (Win64) or RDI..RCX (SysV); arg4..7 from stack / SysV R8..R9+stack */
    uint64_t float_args[4];   /* raw 64-bit bits of XMM0..XMM3 */
    uint64_t return_value;    /* RAX (captured after original, editable by pre-skip or post-hook) */
    uint64_t return_float;    /* raw 64-bit bits of XMM0 return */
    uint64_t target_address;  /* hooked target address */
    uint8_t  skip_original;   /* pre-hook sets to non-zero to bypass original invocation */
    uint8_t  reserved[7];
} nm_hook_context_t;

/* Descriptor for up to 8-arg int/ptr/float/double guarded native calls (0.2.0). */
typedef struct nm_native_call_desc_t {
    uint64_t target_address;
    uint32_t arg_count;        /* 0..8 */
    uint32_t float_arg_mask;   /* bit i = 1 if arg i is float/double (bits in args[i]) */
    uint8_t  return_is_float;  /* non-zero to capture XMM0 into out_float_bits */
    uint8_t  reserved[7];
    uint64_t args[8];
    uint64_t out_int;          /* captured RAX */
    uint64_t out_float_bits;   /* captured XMM0 */
} nm_native_call_desc_t;

/* Snapshot of host shim state & detected client build. */
typedef struct nm_host_info_t {
    uint32_t      struct_size;
    uint32_t      abi_version;
    nm_build_id_t build_id;
    uint32_t      flags;
    uint64_t      image_base;
    uint32_t      image_size;
    uint32_t      symbol_count;
    char          build_version[16]; /* e.g. "3.29.3d", "3.29.3c", "synthetic" */
    char          exe_sha256[65];    /* Lowercase hex SHA-256 + NUL */
} nm_host_info_t;

/* Resolved symbol entry returned by nm_lookup_symbol / nm_get_symbol_at. */
typedef struct nm_symbol_info_t {
    const char*        name;
    const char*        category;
    nm_symbol_kind_t   kind;
    nm_symbol_status_t status;
    uint64_t           rva;                /* 0 when unverified */
    uint64_t           runtime_address;    /* image_base + rva, or 0 when unverified */
    const char*        expected_bytes_hex; /* NULL when no prologue signature is verified */
} nm_symbol_info_t;

/*
 * Game allocator 16-byte prefix header (verified in 08-deep-analysis.md §6 & spikes/agent.js).
 * Placed immediately before the returned payload pointer (payload - 16).
 * For alignment=16 (log2=4) and tag=0x0500, the final 32-bit word is 0x00050004.
 */
#if defined(_MSC_VER)
#  pragma pack(push, 1)
#endif
typedef struct
#if !defined(_MSC_VER)
__attribute__((packed))
#endif
nm_game_alloc_header_t {
    uint64_t size;
    uint32_t reserved0;
    uint8_t  log2_align;
    uint16_t tag;
    uint8_t  reserved1;
} nm_game_alloc_header_t;
#if defined(_MSC_VER)
#  pragma pack(pop)
#endif

/* Exception info captured by nm_call_guarded (SEH / MSVC 0xE06D7363 wall). */
typedef struct nm_exception_info_t {
    uint32_t exception_code;
    uint32_t reserved;
    uint64_t exception_address;
    char     message[512];
} nm_exception_info_t;

/* Callback signatures across the native <-> managed boundary. */
typedef void        (NM_CALL *nm_frame_callback_t)(float delta_seconds, void* user_data);
typedef void        (NM_CALL *nm_work_callback_t)(void* user_data);
typedef int64_t     (NM_CALL *nm_guarded_fn_t)(void* context);
typedef nm_status_t (NM_CALL *nm_file_overlay_callback_t)(
    const char* virtual_path_utf8,
    uint8_t**   out_data,
    size_t*     out_size,
    void*       user_data);
typedef void        (NM_CALL *nm_file_overlay_free_t)(uint8_t* data, void* user_data);
typedef void        (NM_CALL *nm_ruleset_rx_callback_t)(
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length,
    void*          user_data);
typedef int32_t     (NM_CALL *nm_chat_rx_callback_t)(
    const char* sender_utf8,
    const char* text_utf8,
    void*       user_data);
typedef nm_status_t (NM_CALL *nm_packet_tx_override_t)(
    uint16_t       opcode,
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length,
    void*          user_data);
typedef void        (NM_CALL *nm_ui_event_callback_t)(
    void* control,
    void* user_data);
typedef void        (NM_CALL *nm_hook_chain_callback_t)(
    nm_hook_context_t* ctx,
    void*              user_data);
typedef int32_t     (NM_CALL *nm_opcode_handler_t)(
    uint16_t       opcode,
    void*          stream_handle,
    const uint8_t* payload,
    uint32_t       length,
    void*          user_data);

/* --- ABI 0.3.0: Screens, Input, Hover/Cursor & Pre-Game Creation types --- */

typedef enum nm_pregame_screen_t {
    NM_SCREEN_UNKNOWN          = 0,
    NM_SCREEN_LOGIN            = 1,
    NM_SCREEN_SELECT_CHARACTER = 2,
    NM_SCREEN_CREATE_CHARACTER = 3,
    NM_SCREEN_LEAGUE_OVERLAY   = 4,
    NM_SCREEN_IN_GAME          = 5
} nm_pregame_screen_t;

typedef enum nm_panel_flags_t {
    NM_PANEL_NONE         = 0u,
    NM_PANEL_HUD          = 1u << 0,
    NM_PANEL_INVENTORY    = 1u << 1,
    NM_PANEL_STASH        = 1u << 2,
    NM_PANEL_GUILD_STASH  = 1u << 3,
    NM_PANEL_TRADE_STASH  = 1u << 4,
    NM_PANEL_MAP_STASH    = 1u << 5,
    NM_PANEL_BLIGHT_STASH = 1u << 6,
    NM_PANEL_PASSIVE_TREE = 1u << 7,
    NM_PANEL_ATLAS_TREE   = 1u << 8,
    NM_PANEL_VENDOR_BUY   = 1u << 9,
    NM_PANEL_VENDOR_SELL  = 1u << 10,
    NM_PANEL_NPC_DIALOGUE = 1u << 11,
    NM_PANEL_PLAYER_TRADE = 1u << 12,
    NM_PANEL_COSMETICS    = 1u << 13,
    NM_PANEL_MINIMAP      = 1u << 14,
    NM_PANEL_RIGHT_SIDE   = 1u << 15,
    NM_PANEL_LEFT_SIDE    = 1u << 16,
    NM_PANEL_ESCAPE_MENU  = 1u << 17,
    NM_PANEL_MERCENARY_ENCOUNTER = 1u << 18
} nm_panel_flags_t;

typedef enum nm_screen_event_kind_t {
    NM_SCREEN_EVT_INGAME_UI_INIT        = 1,
    NM_SCREEN_EVT_INGAME_LEAVE          = 2,
    NM_SCREEN_EVT_LEAGUE_OVERLAY_FILLED = 3,
    NM_SCREEN_EVT_CREATE_CHAR_ENTER     = 4,
    NM_SCREEN_EVT_CREATE_CHAR_LEAVE     = 5,
    NM_SCREEN_EVT_STASH_TAB_CHANGED     = 6,
    NM_SCREEN_EVT_MAP_SUBTAB_CHANGED    = 7
} nm_screen_event_kind_t;

/* Active pre-game / in-game screen & panel snapshot (280 bytes on x64). */
typedef struct nm_screens_state_t {
    uint32_t struct_size;
    int32_t  screen;                     /* nm_pregame_screen_t */
    uint32_t visible_panels;             /* bitmask of nm_panel_flags_t */
    uint32_t stash_mode;                 /* 0=personal, 1=guild, 2=trade, 0xFFFFFFFF=none */
    void*    active_ui_root;             /* UIManager::root (in-game or pre-game) */
    void*    hud_root;                   /* InGameUI* (InGameState+0x978) */
    void*    inventory_panel;            /* InventoryPanel* (InGameUI+0x628) */
    void*    inventory_content;          /* InventoryPanel+0x518 (auto-hides in Cosmetics) */
    void*    stash_panel;                /* active StashPanel* / GuildStashPanel* */
    void*    active_stash_page;          /* active StashPage* */
    void*    map_stash_page;             /* non-null if active stash page is MapStashPage */
    void*    blight_stash_page;          /* non-null if active stash page is BlightStashPage */
    void*    passive_panel;              /* PassiveShellPC* (InGameUI+0x650) */
    void*    passive_title_bar;          /* PassiveShellPC+0x3e0 */
    void*    vendor_panel;               /* visible VendorBuy/VendorSell/NPCDialogue */
    void*    league_overlay;             /* CreateCharacterState+0x2b8 */
    void*    league_cards_flow;          /* LeagueOverlay+0x3c0 */
    void*    create_char_frame;          /* CreateCharacterState+0x248 */
    int32_t  active_stash_tab_index;     /* server tab index, or -1 if none */
    uint32_t active_stash_tab_id;        /* server tab_id */
    uint32_t active_stash_tab_type;      /* StashType (0/1 Normal/Prem, 3 Currency, 5 Map, 13 Blight, ...) */
    int32_t  active_map_tier;            /* selected map tier/group index, or -1 */
    int32_t  active_map_subtab;          /* inner MapStashPage TabContainer selected index, or -1 */
    uint32_t selected_league_index;      /* CreateCharacterState+0x2c0 (0xFFFFFFFF if none) */
    char     active_stash_tab_name[128]; /* UTF-8 NUL-terminated */
} nm_screens_state_t;

/* Additional results from nm_screens_get_state_ex. The ABI table entry still writes only 280 bytes. */
typedef struct nm_screens_extra_t {
    uint32_t struct_size;
    uint32_t active_stash_tab_flags; /* StashTabInfo+0x3d (byte) */
    void*    mercenary_encounter;    /* EncounterMercenaryLoadout* (InGameUI+0xa10) */
} nm_screens_extra_t;

typedef enum nm_input_kind_t {
    NM_INPUT_KEY_DOWN    = 1,
    NM_INPUT_KEY_UP      = 2,
    NM_INPUT_MOUSE_DOWN  = 3,
    NM_INPUT_MOUSE_UP    = 4,
    NM_INPUT_MOUSE_WHEEL = 5,
    NM_INPUT_MOUSE_MOVE  = 6
} nm_input_kind_t;

typedef enum nm_input_modifiers_t {
    NM_MOD_NONE  = 0u,
    NM_MOD_SHIFT = 1u << 0,
    NM_MOD_CTRL  = 1u << 1,
    NM_MOD_ALT   = 1u << 2
} nm_input_modifiers_t;

typedef enum nm_mouse_button_t {
    NM_MOUSE_NONE   = 0,
    NM_MOUSE_LEFT   = 1,
    NM_MOUSE_RIGHT  = 2,
    NM_MOUSE_MIDDLE = 3,
    NM_MOUSE_X1     = 4,
    NM_MOUSE_X2     = 5
} nm_mouse_button_t;

/* Low-level window input event intercepted in StateStack::OnWindowMessage (40 bytes). */
typedef struct nm_input_event_t {
    uint32_t struct_size;
    uint32_t win32_msg;             /* WM_KEYDOWN 0x100, WM_RBUTTONDOWN 0x204, etc. */
    int32_t  kind;                  /* nm_input_kind_t */
    uint32_t virtual_key;           /* Win32 VK_* code */
    int32_t  mouse_button;          /* nm_mouse_button_t */
    uint32_t modifiers;             /* nm_input_modifiers_t bitmask */
    int32_t  mouse_x;               /* client/UI X */
    int32_t  mouse_y;               /* client/UI Y */
    int32_t  wheel_delta;           /* signed wheel delta (multiples of 120) */
    uint8_t  is_repeat;             /* non-zero for auto-repeat WM_KEYDOWN */
    uint8_t  is_text_input_focused; /* non-zero if focused Control::AsTextInput() != nullptr */
    uint8_t  reserved[2];
} nm_input_event_t;

typedef enum nm_cursor_mode_t {
    NM_CURSOR_EMPTY    = 0,
    NM_CURSOR_HOLDING  = 1,
    NM_CURSOR_USE_MODE = 2
} nm_cursor_mode_t;

/* Snapshot of a hovered or cursor-held item entity (448 bytes on x64). */
typedef struct nm_item_snapshot_t {
    uint8_t  present;            /* non-zero if item fields are populated */
    uint8_t  grid_w;             /* BaseStatic+0x10 */
    uint8_t  grid_h;             /* BaseStatic+0x11 */
    uint8_t  identified;         /* ModsComponent+0xb0 */
    uint8_t  corrupted;          /* BaseComponent+0xc7 & 0x01 */
    uint8_t  account_bound;      /* BaseComponent+0xc7 & 0x08 */
    uint8_t  reserved[2];
    void*    item_entity;        /* ItemEntity* */
    void*    item_view;          /* InventoryItemView* (if available) */
    uint32_t inventory_id;       /* owning InventoryGrid+0x5c0 or cursor source inv */
    uint32_t item_id;            /* InventoryItemView+0x678 / slot itemId */
    int32_t  grid_x;             /* InventoryItemSlot+0x08 (or -1) */
    int32_t  grid_y;             /* InventoryItemSlot+0x0c (or -1) */
    uint32_t stack_size;         /* StackComponent+0x18 (default 1) */
    uint32_t max_stack_size;     /* StackComponent::GetMaxStackSize (default 1) */
    uint32_t rarity;             /* 0=Normal, 1=Magic, 2=Rare, 3=Unique */
    int32_t  item_level;         /* ModsComponent+0x2b8 */
    uint32_t item_class_id;      /* BaseItemTypesRef::GetItemClassId */
    uint32_t base_hash32;        /* BaseStatic+0x8c */
    char     metadata_path[256]; /* UTF-8 BaseItemTypesRow+0x00 Id */
    char     base_name[128];     /* UTF-8 BaseStatic+0x48 baseName */
} nm_item_snapshot_t;

/* Combined hover + cursor item snapshot (952 bytes on x64). */
typedef struct nm_hover_state_t {
    uint32_t           struct_size;
    int32_t            mouse_x;
    int32_t            mouse_y;
    int32_t            cursor_mode;        /* nm_cursor_mode_t */
    void*              hovered_control;    /* UIManager+0x230 */
    uint64_t           hovered_vtable;     /* *(uint64_t*)hovered_control */
    void*              focused_control;    /* UIManager+0x208 */
    uint32_t           use_source_inv_id;  /* Cursor+0x52c when mode==2 */
    int32_t            use_cell_x;         /* Cursor+0x530 when mode==2 */
    int32_t            use_cell_y;         /* Cursor+0x534 when mode==2 */
    uint32_t           reserved;
    nm_item_snapshot_t hovered_item;       /* 448 B */
    nm_item_snapshot_t cursor_item;        /* 448 B */
} nm_hover_state_t;

typedef void    (NM_CALL *nm_screen_event_callback_t)(
    int32_t  event_kind,
    void*    primary_handle,
    uint64_t param0,
    void*    user_data);

/* Returns non-zero to suppress the message BEFORE InGameState / UIManager / InventoryGrid. */
typedef int32_t (NM_CALL *nm_input_callback_t)(
    const nm_input_event_t* ev,
    void*                   user_data);

/*
 * Invoked in PRE hook of LoginClient::WriteCreateCharacter_0x12 (0x142146de0).
 * Return non-zero after writing a NUL-terminated UTF-8 string into out_start_state_utf8
 * to override the S78 start_state string; return 0 to leave stock start_state untouched.
 */
typedef int32_t (NM_CALL *nm_pregame_creating_callback_t)(
    const char* name_utf8,
    const char* league_utf8,
    const char* start_state_utf8,
    char*       out_start_state_utf8,
    size_t      out_capacity,
    void*       user_data);

typedef void    (NM_CALL *nm_pregame_created_callback_t)(
    const char* name_utf8,
    const char* league_utf8,
    uint16_t    result_code,
    void*       user_data);

/* --- ABI 0.4.0: World, Stats, Area Lifecycle, Item Filter & Camera types --- */

typedef enum nm_world_entity_kind_t {
    NM_ENTITY_KIND_NONE            = 0u,
    NM_ENTITY_KIND_PLAYER          = 1u << 0,
    NM_ENTITY_KIND_MONSTER         = 1u << 1,
    NM_ENTITY_KIND_WORLD_ITEM      = 1u << 2,
    NM_ENTITY_KIND_CHEST           = 1u << 3,
    NM_ENTITY_KIND_NPC             = 1u << 4,
    NM_ENTITY_KIND_PORTAL          = 1u << 5,
    NM_ENTITY_KIND_AREA_TRANSITION = 1u << 6,
    NM_ENTITY_KIND_MINIMAP_ICON    = 1u << 7,
    NM_ENTITY_KIND_TARGETABLE      = 1u << 8,
    NM_ENTITY_KIND_ALIVE           = 1u << 9,
    NM_ENTITY_KIND_OPENED          = 1u << 10,
    NM_ENTITY_KIND_LOCAL_PLAYER    = 1u << 11
} nm_world_entity_kind_t;

/* Query filter for nm_world_list_entities (160 bytes, zero hidden padding). */
typedef struct nm_world_entity_query_t {
    uint32_t struct_size;
    uint32_t required_kinds;       /* bitmask of nm_world_entity_kind_t (all bits required) */
    uint32_t excluded_kinds;       /* bitmask of nm_world_entity_kind_t (none may match) */
    uint32_t max_results;          /* 0 = unlimited (bounded by out_buf capacity) */
    float    origin_x;             /* world X for max_distance when use_origin != 0 */
    float    origin_y;             /* world Y for max_distance when use_origin != 0 */
    float    max_distance;         /* <= 0.0f disables distance check (world units) */
    uint8_t  use_origin;           /* 0 = distance from local player, non-zero = origin_x/origin_y */
    uint8_t  filter_visible_only;  /* non-zero = require filter_visible != 0 for WorldItem entities */
    uint8_t  include_world_item;   /* non-zero = populate embedded world_item snapshot for WorldItems */
    uint8_t  reserved;
    char     metadata_prefix[128]; /* optional UTF-8 prefix filter (empty = match all) */
} nm_world_entity_query_t;

/* Snapshot of a live ClientEntity in the active ClientWorld (760 bytes on x64). */
typedef struct nm_world_entity_snapshot_t {
    uint32_t           struct_size;
    uint32_t           entity_id;
    void*              entity_ptr;
    uint32_t           kind_flags;          /* bitmask of nm_world_entity_kind_t */
    int32_t            grid_x;
    int32_t            grid_y;
    float              world_x;
    float              world_y;
    float              world_z;
    int32_t            hp;
    int32_t            max_hp;
    uint32_t           rarity;              /* 0=Normal, 1=Magic, 2=Rare, 3=Unique */
    uint8_t            filter_visible;      /* WorldItem::IsFilterVisible (0 if not a WorldItem) */
    uint8_t            is_alive;
    uint8_t            is_targetable;
    uint8_t            is_opened;
    char               metadata_path[256];  /* UTF-8 ObjectTypeSlot+0x08 metadata path */
    nm_item_snapshot_t world_item;          /* 448 B, populated when WorldItem component present */
} nm_world_entity_snapshot_t;

/* Single stat key/value pair from StatsComponent+0xf0 (8 bytes). */
typedef struct nm_stat_entry_t {
    int32_t stat_id;
    int32_t value;
} nm_stat_entry_t;

typedef enum nm_area_event_kind_t {
    NM_AREA_EVT_ENTERED = 1,
    NM_AREA_EVT_LEFT    = 2
} nm_area_event_kind_t;

#define NM_AREA_MAX_RULESETS 16u

/* Active area / WorldAreasRow + ruleset snapshot (352 bytes). */
typedef struct nm_area_info_t {
    uint32_t struct_size;
    uint8_t  in_game;
    uint8_t  is_town;
    uint8_t  is_hideout;
    uint8_t  is_guild_hideout;
    int32_t  act;
    int32_t  area_level;                    /* WorldAreasRow+0x26 base level */
    int32_t  effective_level;               /* ClientWorld+0xd4 effective runtime level */
    uint16_t hash16;                        /* WorldAreasRow+0x2a */
    uint8_t  transition_type;               /* InstanceClient+0xc298 -> InstanceDetails+0x84 (0=Exit/Login,1=TownPortal,2=Waypoint,4=HideoutReturn,5=MapPortal,7=Special) */
    uint8_t  reserved;
    uint32_t area_seed;                     /* ClientWorld+0x8e0 */
    uint32_t ruleset_count;                 /* clamped to NM_AREA_MAX_RULESETS */
    uint32_t ruleset_ids[NM_AREA_MAX_RULESETS];
    char     area_id[128];                  /* WorldAreasRow+0x00 Id (e.g. "1_1_town") */
    char     area_name[128];                /* WorldAreasRow+0x08 Name */
} nm_area_info_t;

/* Loaded client item-filter metadata & visibility toggle snapshot (784 bytes). */
typedef struct nm_item_filter_state_t {
    uint32_t struct_size;
    uint8_t  loaded;
    uint8_t  hide_filtered_ground_items;
    uint8_t  alt_highlight_active;
    uint8_t  reserved;
    uint32_t filter_kind;                   /* 0=None, 1=Normal, 2=Ruthless */
    uint32_t rule_count;
    char     filter_name[128];
    char     filter_folder[256];
    char     filter_path[384];
} nm_item_filter_state_t;

/* Evaluated ItemFilterStyle + ground label rect for a WorldItem or Item entity (72 bytes). */
typedef struct nm_item_filter_result_t {
    uint32_t struct_size;
    uint8_t  evaluated;
    uint8_t  is_visible;
    uint8_t  beam_temporary;
    uint8_t  has_label_rect;
    uint32_t style_flags;                   /* raw flags b0 | (b1 << 8) | (b2 << 16) */
    uint32_t font_size;
    uint32_t text_rgba;                     /* packed 0xRRGGBBAA */
    uint32_t border_rgba;                   /* packed 0xRRGGBBAA */
    uint32_t bg_rgba;                       /* packed 0xRRGGBBAA */
    int32_t  alert_sound_id;                /* -1 = none */
    uint32_t alert_sound_volume;
    int32_t  minimap_icon_shape;            /* -1 = none */
    int32_t  minimap_icon_color;            /* -1 = none */
    int32_t  minimap_icon_size;             /* -1 = none */
    int32_t  beam_color;                    /* DropEffects row index, -1 = none */
    float    label_x;
    float    label_y;
    float    label_w;
    float    label_h;
    uint32_t reserved;
} nm_item_filter_result_t;

/* Active FollowCamera / CameraController snapshot (120 bytes). */
typedef struct nm_camera_state_t {
    uint32_t struct_size;
    uint8_t  valid;
    uint8_t  reserved[3];
    float    pos_x;
    float    pos_y;
    float    pos_z;
    float    target_x;
    float    target_y;
    float    target_z;
    float    zoom;                          /* CameraController+0x4a8 zoom_current */
    float    zoom_override;                 /* CameraController+0x4ac (<0.0f = stock) */
    float    zoom_target;                   /* CameraController+0x4b0 */
    float    fov;                           /* vertical FOV in radians */
    uint32_t viewport_w;
    uint32_t viewport_h;
    float    view_proj[16];                 /* Camera+0x100 row-major DirectX v_row * M */
} nm_camera_state_t;

typedef void (NM_CALL *nm_area_event_callback_t)(
    int32_t               event_kind,
    const nm_area_info_t* area_info,
    void*                 user_data);

typedef void (NM_CALL *nm_filter_reload_callback_t)(
    int32_t                       succeeded,
    const nm_item_filter_state_t* filter_state,
    void*                         user_data);

/* --- ABI 0.5.0: Rich Dynamic UI, Tooltips, Stash Affinity & Native Extend Registries --- */

typedef enum nm_ui_control_kind_t {
    NM_UI_CTRL_UNKNOWN          = -1,
    NM_UI_CTRL_FRAME            = 0,
    NM_UI_CTRL_LABEL            = 1,
    NM_UI_CTRL_BUTTON           = 2,
    NM_UI_CTRL_TEXTBOX          = 3,
    NM_UI_CTRL_CHECKBOX         = 4,
    NM_UI_CTRL_PICTURE          = 5,
    NM_UI_CTRL_STACK_LAYOUT     = 6,
    NM_UI_CTRL_SCROLLABLE_FRAME = 7,
    NM_UI_CTRL_TAB_CONTAINER    = 8,
    NM_UI_CTRL_COMBOBOX         = 9,
    NM_UI_CTRL_LISTBOX          = 10,
    NM_UI_CTRL_SCROLLBAR        = 11,
    NM_UI_CTRL_FLOW_LAYOUT      = 12,
    NM_UI_CTRL_ITEM_POPUP       = 13,
    NM_UI_CTRL_TOOLTIP_BUBBLE   = 14,
    NM_UI_CTRL_WORLD_ITEM_LABEL = 15
} nm_ui_control_kind_t;

typedef void (NM_CALL *nm_ui_int_event_callback_t)(
    void*   control,
    int32_t value,
    void*   user_data);

typedef void (NM_CALL *nm_tooltip_augment_callback_t)(
    void*                     popup_control,
    const nm_item_snapshot_t* item,
    int32_t                   alt_held,
    void*                     user_data);

/* Single stash affinity target matching native AffinityTarget (4 bytes). */
typedef struct nm_affinity_target_t {
    uint16_t tab_index;
    uint8_t  affinity_id;
    uint8_t  reserved;
} nm_affinity_target_t;

typedef enum nm_affinity_route_action_t {
    NM_AFFINITY_ACTION_STOCK    = 0, /* keep stock targets untouched */
    NM_AFFINITY_ACTION_OVERRIDE = 1, /* replace stock targets with targets[0..target_count-1] */
    NM_AFFINITY_ACTION_APPEND   = 2  /* append targets[0..target_count-1] to stock targets */
} nm_affinity_route_action_t;

#define NM_AFFINITY_MAX_TARGETS 4u

/* Decision returned by nm_affinity_route_callback_t (32 bytes on x64, zero hidden padding). */
typedef struct nm_affinity_route_result_t {
    uint32_t             struct_size;
    int32_t              action;                 /* nm_affinity_route_action_t */
    uint32_t             target_count;           /* 0..NM_AFFINITY_MAX_TARGETS */
    uint32_t             stock_affinity_bitmask; /* bits 0..21 OR'd into items.compute_affinity_bitset */
    nm_affinity_target_t targets[NM_AFFINITY_MAX_TARGETS];
} nm_affinity_route_result_t;

/*
 * Invoked for both items.compute_affinity_bitset (stash_kind == -1) and
 * ui.stash_get_affinity_targets (stash_kind == 0 personal, 1 guild).
 * Return non-zero if out_result was populated.
 */
typedef int32_t (NM_CALL *nm_affinity_route_callback_t)(
    const nm_item_snapshot_t*   item,
    int32_t                     stash_kind,
    nm_affinity_route_result_t* out_result,
    void*                       user_data);

/*
 * Invoked when a .ot GEAL script calls a custom builtin registered via geal_register_builtin.
 * args_json_utf8 is a JSON array of evaluated argument values.
 * When has_return != 0, write a JSON-encoded value into out_result_utf8 and set *out_len.
 */
typedef nm_status_t (NM_CALL *nm_geal_builtin_callback_t)(
    uint32_t    entity_id,
    const char* args_json_utf8,
    char*       out_result_utf8,
    size_t      out_capacity,
    size_t*     out_len,
    void*       user_data);

typedef void (NM_CALL *nm_ruleset_created_cb_t)(
    uint32_t ruleset_id,
    void*    instance_client,
    void*    user_data);
typedef void (NM_CALL *nm_ruleset_area_entered_cb_t)(
    uint32_t ruleset_id,
    uint32_t local_player_entity_id,
    void*    user_data);
typedef void (NM_CALL *nm_ruleset_script_event_cb_t)(
    uint32_t    ruleset_id,
    uint32_t    source_entity_id,
    const char* event_name_utf8,
    void*       user_data);
typedef void (NM_CALL *nm_ruleset_frame_cb_t)(
    uint32_t ruleset_id,
    float    delta_seconds,
    void*    user_data);
typedef void (NM_CALL *nm_ruleset_tick_cb_t)(
    uint32_t ruleset_id,
    float    fixed_dt,
    void*    user_data);
typedef void (NM_CALL *nm_ruleset_update_cb_t)(
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length,
    void*          user_data);
typedef void (NM_CALL *nm_ruleset_area_left_cb_t)(
    uint32_t ruleset_id,
    void*    user_data);

/* Native ClientRuleset proxy callbacks installed in rulesets.creator_table[id] (64 bytes on x64). */
typedef struct nm_native_ruleset_callbacks_t {
    uint32_t                     struct_size;
    uint32_t                     reserved;
    nm_ruleset_created_cb_t      on_created;        /* vtable slot 1 */
    nm_ruleset_area_entered_cb_t on_area_entered;   /* vtable slot 2 */
    nm_ruleset_script_event_cb_t on_script_event;   /* vtable slot 3 */
    nm_ruleset_frame_cb_t        on_frame;          /* vtable slot 4 */
    nm_ruleset_tick_cb_t         on_tick;           /* vtable slot 5 */
    nm_ruleset_update_cb_t       on_ruleset_update; /* vtable slot 8 (S->C 0x2c9) */
    nm_ruleset_area_left_cb_t    on_area_left;      /* vtable slot 0 (~ClientRuleset) */
} nm_native_ruleset_callbacks_t;

typedef void (NM_CALL *nm_custom_ui_created_cb_t)(
    const char* kind_name_utf8,
    void*       control,
    void*       user_data);
typedef void (NM_CALL *nm_custom_ui_property_cb_t)(
    void*       control,
    const char* key_utf8,
    const char* value_utf8,
    void*       user_data);
typedef void (NM_CALL *nm_custom_ui_destroyed_cb_t)(
    void* control,
    void* user_data);

/* Native custom .ui control kind callbacks installed in ui.control_factory_map_global (32 bytes on x64). */
typedef struct nm_custom_ui_control_callbacks_t {
    uint32_t                    struct_size;
    uint32_t                    reserved;
    nm_custom_ui_created_cb_t   on_created;
    nm_custom_ui_property_cb_t  on_property;
    nm_custom_ui_destroyed_cb_t on_destroyed;
} nm_custom_ui_control_callbacks_t;

/* --- ABI 0.7.0: WorldItem Allocation, Life Pool Reservation/Recharge & Player Quest Flags --- */

/* WorldItem loot-allocation snapshot (32 bytes, zero hidden padding). */
typedef struct nm_world_item_allocation_t {
    uint32_t entity_id;                   /* +0x00 */
    uint32_t owner_allocation_key;        /* +0x04 (WorldItem+0x40; 0 = FFA) */
    uint32_t local_player_allocation_key; /* +0x08 (local Player+0x188) */
    uint32_t duration_ms;                 /* +0x0c (WorldItem+0x44 & 0x7FFFFFFFu) */
    uint32_t expire_tick_ms;              /* +0x10 (WorldItem+0x48) */
    int32_t  remaining_ms;                /* +0x14 (wrap-safe >= 0 when timed & owned, else 0) */
    uint8_t  is_permanently_allocated;    /* +0x18 (WorldItem+0x52 != 0) */
    uint8_t  is_allocated_to_other;       /* +0x19 */
    uint8_t  is_allocated_to_local;       /* +0x1a */
    uint8_t  is_dropped_fresh;            /* +0x1b (WorldItem+0x50 != 0) */
    uint32_t reserved;                    /* +0x1c */
} nm_world_item_allocation_t;

/* Single Life / Mana / Energy Shield pool snapshot with reservation & recharge delay (28 bytes). */
typedef struct nm_life_pool_t {
    int32_t current;                      /* +0x00 (pool+0x30) */
    int32_t maximum;                      /* +0x04 (pool+0x2c) */
    int32_t flat_reserved;                /* +0x08 (pool+0x10) */
    int32_t reserved_permyriad;           /* +0x0c (pool+0x14, 10000 = 100%, signed int32_t) */
    int32_t total_reserved;               /* +0x10 (flat + ceil_pos(max * permyriad * 0.0001f)) */
    int32_t unreserved_max;               /* +0x14 (max(0, maximum - total_reserved)) */
    float   recharge_delay_sec;           /* +0x18 (pool+0x40) */
} nm_life_pool_t;

/* Full Life component pool + corpse-flag snapshot (96 bytes, zero hidden padding). */
typedef struct nm_life_pools_t {
    uint32_t       entity_id;              /* +0x00 */
    uint8_t        corpse_usable;          /* +0x04 (Life+0x26a != 0) */
    uint8_t        prevent_corpse_sinking; /* +0x05 (Life+0x26b != 0) */
    uint16_t       reserved;               /* +0x06 */
    nm_life_pool_t life;                   /* +0x08 (28 B, HP pool Life+0x178) */
    nm_life_pool_t mana;                   /* +0x24 (28 B, Mana pool Life+0x1c8) */
    nm_life_pool_t energy_shield;          /* +0x40 (28 B, ES pool Life+0x210) */
    uint32_t       reserved2;              /* +0x5c */
} nm_life_pools_t;

/* --- ABI 0.8.0: Generic Dear ImGui + ImPlot In-Game Overlay & Playtest Helpers --- */

typedef enum nm_overlay_backend_t {
    NM_OVERLAY_BACKEND_NONE   = 0,
    NM_OVERLAY_BACKEND_DX12   = 1,
    NM_OVERLAY_BACKEND_VULKAN = 2
} nm_overlay_backend_t;

typedef enum nm_overlay_window_mode_t {
    NM_OVERLAY_WIN_RESTORE    = 0,
    NM_OVERLAY_WIN_WINDOWED   = 1,
    NM_OVERLAY_WIN_FULLSCREEN = 2,
    NM_OVERLAY_WIN_FOCUS      = 3,
    /* The game exe sees its window as foreground/active/focused; the real foreground window is untouched. */
    NM_OVERLAY_WIN_VIRTUAL_FOCUS     = 4,
    NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF = 5
} nm_overlay_window_mode_t;

/* Overlay runtime snapshot (64 bytes, zero hidden padding). */
typedef struct nm_overlay_state_t {
    uint32_t struct_size;           /* +0x00 (64) */
    int32_t  backend;               /* +0x04 nm_overlay_backend_t */
    uint8_t  initialized;           /* +0x08 */
    uint8_t  visible;               /* +0x09 */
    uint8_t  want_capture_mouse;    /* +0x0a */
    uint8_t  want_capture_keyboard; /* +0x0b */
    uint8_t  want_text_input;       /* +0x0c */
    uint8_t  failed;                /* +0x0d */
    uint8_t  has_modal_alerts;      /* +0x0e */
    uint8_t  reserved0;             /* +0x0f */
    uint32_t display_width;         /* +0x10 */
    uint32_t display_height;        /* +0x14 */
    float    effective_scale;       /* +0x18 */
    float    fps;                   /* +0x1c */
    float    frame_ms;              /* +0x20 */
    uint32_t texture_count;         /* +0x24 */
    uint64_t rendered_frames;       /* +0x28 */
    uint64_t hwnd;                  /* +0x30 */
    uint32_t dropped_events;        /* +0x38 */
    uint32_t reserved1;             /* +0x3c */
} nm_overlay_state_t;

/* Overlay host configuration (32 bytes, zero hidden padding). */
typedef struct nm_overlay_config_t {
    uint32_t    struct_size;        /* +0x00 (32) */
    uint32_t    toggle_vk;          /* +0x04 default VK_INSERT (0x2D); 0 = disabled */
    uint32_t    snapshot_vk;        /* +0x08 default VK_HOME   (0x24); 0 = disabled */
    float       scale_override;     /* +0x0c 0.0 = auto quarter-step; else [0.5..4.0] */
    uint8_t     opaque_background;  /* +0x10 non-zero forces WindowBg/PopupBg alpha = 1.0 */
    uint8_t     enabled;            /* +0x11 non-zero enables overlay rendering/input */
    uint8_t     has_modal_alerts;   /* +0x12 non-zero keeps input routing active while hidden */
    uint8_t     reserved0;          /* +0x13 */
    uint32_t    reserved1;          /* +0x14 */
    const char* ini_path_utf8;      /* +0x18 optional imgui.ini path (NULL = unchanged) */
} nm_overlay_config_t;

/* --- ABI 0.9.0: LECE 1.6.0 Stage 1 — Zero-RE Data Exposure, UI Completeness, 3D Audio & Local Chat --- */

typedef enum nm_entity_lifecycle_event_t {
    NM_ENTITY_EVT_SPAWNED = 1,
    NM_ENTITY_EVT_REMOVED = 2
} nm_entity_lifecycle_event_t;

typedef enum nm_camera_override_mask_t {
    NM_CAM_OVERRIDE_NONE          = 0u,
    NM_CAM_OVERRIDE_Z_ROTATION    = 1u << 0,
    NM_CAM_OVERRIDE_OFFSET        = 1u << 1,
    NM_CAM_OVERRIDE_DISABLE_SHAKE = 1u << 2,
    NM_CAM_OVERRIDE_STOCK_FOG     = 1u << 3  /* area fog as thick as in the game's own view; no struct field */
} nm_camera_override_mask_t;

/* Inventory header & grid dimensions (24 bytes, zero hidden padding). */
typedef struct nm_inventory_info_t {
    uint32_t struct_size;    /* +0x00 (24) */
    uint32_t inventory_id;   /* +0x04 */
    uint32_t inv_type;       /* +0x08 items.inventory.inv_type */
    uint32_t cols;           /* +0x0c items.inventory.cols */
    uint32_t rows;           /* +0x10 items.inventory.rows */
    uint32_t item_count;     /* +0x14 slot_map._Mysize */
} nm_inventory_info_t;

/* Enriched ItemEntity metadata (32 bytes, zero hidden padding). */
typedef struct nm_item_extra_t {
    uint32_t struct_size;     /* +0x00 (32) */
    int32_t  quality;         /* +0x04 QualityComponent+0x18 (0 if absent) */
    uint32_t req_level;       /* +0x08 ModsComponent+0x2bc */
    uint32_t socket_count;    /* +0x0c items.sockets_get_count */
    uint32_t base_hash32;     /* +0x10 BaseStatic+0x8c */
    uint8_t  account_bound;   /* +0x14 BaseComponent+0xc7 & 0x08 */
    uint8_t  corrupted;       /* +0x15 BaseComponent+0xc7 & 0x01 */
    uint8_t  influences_mask; /* +0x16 BaseComponent+0xc6 */
    uint8_t  has_quality;     /* +0x17 non-zero if QualityComponent present */
    uint8_t  has_sockets;     /* +0x18 non-zero if SocketsComponent present */
    uint8_t  mirrored;        /* +0x19 ModsComponent+0x2df */
    uint8_t  split;           /* +0x1a ModsComponent+0x2e0 */
    uint8_t  synthesised;     /* +0x1b ModsComponent+0x2e5 */
    uint8_t  foil;            /* +0x1c ModsComponent+0x2e3 */
    uint8_t  reserved[3];     /* +0x1d */
} nm_item_extra_t;

/* Stash tab metadata entry from InstanceClient tab vectors (160 bytes, zero hidden padding). */
typedef struct nm_stash_tab_info_t {
    uint32_t struct_size;         /* +0x00 (160) */
    uint32_t tab_index;           /* +0x04 server index in tab vector */
    uint32_t tab_id;              /* +0x08 StashTabInfo+0x28 */
    uint32_t colour;              /* +0x0c StashTabInfo+0x2c RGB */
    uint32_t stash_type;          /* +0x10 StashTabInfo+0x34 */
    int32_t  parent_folder_index; /* +0x14 StashTabInfo+0x3a (-1 if none / 0xFFFF) */
    uint32_t flags;               /* +0x18 StashTabInfo+0x3d (0x08 remove-only, 0x20 hidden child) */
    uint32_t stash_mode;          /* +0x1c 0=personal, 1=guild, 2=trade */
    char     name[128];           /* +0x20 StashTabInfo+0x08 UTF-8 */
} nm_stash_tab_info_t;

/* Extended WorldEntity snapshot fields (168 bytes, zero hidden padding). */
typedef struct nm_world_entity_extra_t {
    uint32_t struct_size;          /* +0x00 (168) */
    uint32_t entity_id;            /* +0x04 */
    uint32_t team_flags;           /* +0x08 Positioned+0x1e0 */
    float    rotation;             /* +0x0c Positioned+0x29c radians [0, 2pi) */
    float    bounds_x;             /* +0x10 Render+0x12c[0] */
    float    bounds_y;             /* +0x14 Render+0x12c[1] */
    float    bounds_z;             /* +0x18 Render+0x12c[2] */
    uint32_t tile_hash;            /* +0x1c ClientWorld+0x114 */
    uint8_t  has_transitionable;   /* +0x20 */
    uint8_t  transitionable_state; /* +0x21 Transitionable+0x121 */
    uint8_t  is_hovered;           /* +0x22 Targetable+0x52 */
    uint8_t  is_strongbox;         /* +0x23 Chest+0x16b */
    uint8_t  is_locked;            /* +0x24 Chest+0x16a */
    uint8_t  is_destroyed;         /* +0x25 Chest+0x169 */
    uint8_t  reserved[2];          /* +0x26 */
    char     render_name[128];     /* +0x28 Render+0x148 UTF-8 */
} nm_world_entity_extra_t;

/* WorldLabelManager live hover & highlight state (32 bytes, zero hidden padding). */
typedef struct nm_world_label_state_t {
    uint32_t struct_size;             /* +0x00 (32) */
    uint32_t hovered_entity_id;       /* +0x04 Entity+0x88 (0 if none) */
    void*    hovered_entity_ptr;      /* +0x08 WorldLabelManager+0x4d8 */
    void*    hovered_label_ptr;       /* +0x10 WorldLabelManager+0x4d0 */
    uint8_t  always_highlight_toggle; /* +0x18 WorldLabelManager+0x6b8 */
    uint8_t  reserved[7];             /* +0x19 */
} nm_world_label_state_t;

/* Expanded InGameUI & EscapeState panel control handles (112 bytes, zero hidden padding). */
typedef struct nm_screens_panels_ex_t {
    uint32_t struct_size;         /* +0x00 (112) */
    uint32_t visible_panels;      /* +0x04 full bitmask of nm_panel_flags_t (all 17 + EscapeMenu) */
    void*    atlas_passive_panel; /* +0x08 InGameUI+0x668 */
    void*    npc_dialogue_panel;  /* +0x10 InGameUI+0x790 */
    void*    player_trade_panel;  /* +0x18 InGameUI+0x7c0 */
    void*    vendor_buy_panel;    /* +0x20 InGameUI+0x7b8 */
    void*    vendor_sell_panel;   /* +0x28 InGameUI+0x7c8 */
    void*    cosmetics_panel;     /* +0x30 InventoryPanel+0x520 */
    void*    minimap_panel;       /* +0x38 InGameUI+0x6e0 */
    void*    left_side_panel;     /* +0x40 InGameUI+0x608 */
    void*    right_side_panel;    /* +0x48 InGameUI+0x610 */
    void*    guild_stash_panel;   /* +0x50 InGameUI+0x638 */
    void*    trade_stash_panel;   /* +0x58 InGameUI+0x640 */
    void*    escape_menu_panel;   /* +0x60 EscapeState+0x7b0 - 0x298 */
    void*    chat_box_panel;      /* +0x68 InGameUI+0x540 */
} nm_screens_panels_ex_t;

/* Extended CameraController / FollowCamera matrices & planes (240 bytes, zero hidden padding). */
typedef struct nm_camera_state_ex_t {
    uint32_t struct_size;       /* +0x00 (240) */
    uint8_t  valid;             /* +0x04 */
    uint8_t  reserved[3];       /* +0x05 */
    float    offset[3];         /* +0x08 CameraController+0x45c */
    float    z_rotation;        /* +0x14 CameraController+0x46c radians */
    float    focus_world[3];    /* +0x18 CameraController+0x478 */
    float    near_plane;        /* +0x24 FollowCamera+0x260 */
    float    far_plane;         /* +0x28 FollowCamera+0x264 */
    float    reserved_f;        /* +0x2c */
    float    view_matrix[16];   /* +0x30 FollowCamera+0x2a8 */
    float    proj_matrix[16];   /* +0x70 FollowCamera+0x2e8 */
    float    view_no_shake[16]; /* +0xb0 FollowCamera+0x200 */
} nm_camera_state_ex_t;

/* Persistent camera rotation / offset / shake override (32 bytes, zero hidden padding). */
typedef struct nm_camera_override_t {
    uint32_t struct_size;   /* +0x00 (32) */
    uint32_t mask;          /* +0x04 bitmask of nm_camera_override_mask_t (0 clears all) */
    float    z_rotation;    /* +0x08 radians */
    float    offset_x;      /* +0x0c */
    float    offset_y;      /* +0x10 */
    float    offset_z;      /* +0x14 */
    uint8_t  disable_shake; /* +0x18 non-zero suppresses camera shake */
    uint8_t  reserved[7];   /* +0x19 */
} nm_camera_override_t;

/* Installed item filter metadata from ItemFilterManager.entries (400 bytes, zero hidden padding). */
typedef struct nm_item_filter_entry_t {
    uint32_t struct_size; /* +0x00 (400) */
    uint32_t index;       /* +0x04 */
    uint32_t filter_kind; /* +0x08 0=None, 1=Normal, 2=Ruthless */
    uint8_t  is_active;   /* +0x0c */
    uint8_t  is_online;   /* +0x0d */
    uint8_t  reserved[2]; /* +0x0e */
    char     name[128];   /* +0x10 UTF-8 display name */
    char     path[256];   /* +0x90 UTF-8 file/source path */
} nm_item_filter_entry_t;

typedef void (NM_CALL *nm_entity_lifecycle_callback_t)(
    int32_t                           event_kind,
    uint32_t                          entity_id,
    const nm_world_entity_snapshot_t* snapshot,
    void*                             user_data);

typedef void (NM_CALL *nm_stat_changed_callback_t)(
    uint32_t entity_id,
    int32_t  stat_id,
    int32_t  new_value,
    void*    user_data);

/* --- ABI 0.9.0 Stage 2: Deep Game-State Integration (Batches 1..5) --- */

typedef enum nm_item_mod_kind_t {
    NM_ITEM_MOD_IMPLICIT = 0,
    NM_ITEM_MOD_EXPLICIT = 1,
    NM_ITEM_MOD_ENCHANT  = 2,
    NM_ITEM_MOD_SCOURGE  = 3,
    NM_ITEM_MOD_HIDDEN   = 4
} nm_item_mod_kind_t;

typedef enum nm_item_mod_mask_t {
    NM_ITEM_MOD_MASK_ALL      = 0u,
    NM_ITEM_MOD_MASK_IMPLICIT = 1u << 0,
    NM_ITEM_MOD_MASK_EXPLICIT = 1u << 1,
    NM_ITEM_MOD_MASK_ENCHANT  = 1u << 2,
    NM_ITEM_MOD_MASK_SCOURGE  = 1u << 3,
    NM_ITEM_MOD_MASK_HIDDEN   = 1u << 4
} nm_item_mod_mask_t;

typedef enum nm_item_details_has_flags_t {
    NM_ITEM_HAS_NONE    = 0u,
    NM_ITEM_HAS_MODS    = 1u << 0,
    NM_ITEM_HAS_SOCKETS = 1u << 1,
    NM_ITEM_HAS_QUALITY = 1u << 2,
    NM_ITEM_HAS_GEM     = 1u << 3,
    NM_ITEM_HAS_MAP     = 1u << 4,
    NM_ITEM_HAS_ARMOUR  = 1u << 5,
    NM_ITEM_HAS_WEAPON  = 1u << 6,
    NM_ITEM_HAS_CHARGES = 1u << 7
} nm_item_details_has_flags_t;

typedef enum nm_buff_event_kind_t {
    NM_BUFF_EVT_ADDED   = 1,
    NM_BUFF_EVT_REMOVED = 2
} nm_buff_event_kind_t;

typedef enum nm_player_lifecycle_event_t {
    NM_PLAYER_EVT_DIED      = 1,
    NM_PLAYER_EVT_RESPAWNED = 2,
    NM_PLAYER_EVT_LEVEL_UP  = 3
} nm_player_lifecycle_event_t;

typedef enum nm_panel_p2_flags_t {
    NM_PANEL_P2_NONE                = 0u,
    NM_PANEL_P2_DEATH_SCREEN        = 1u << 0,
    NM_PANEL_P2_CHARACTER_PANEL     = 1u << 1,
    NM_PANEL_P2_HIDEOUT_MAP_DEVICE  = 1u << 2,
    NM_PANEL_P2_MAP_RECEPTACLE      = 1u << 3,
    NM_PANEL_P2_CRAFTING_BENCH      = 1u << 4,
    NM_PANEL_P2_DYNAMIC_CRAFT_BENCH = 1u << 5,
    NM_PANEL_P2_TRADE_MARKET        = 1u << 6,
    NM_PANEL_P2_CURRENCY_EXCHANGE   = 1u << 7
} nm_panel_p2_flags_t;

typedef enum nm_packet_dir_t {
    NM_PKT_DIR_S2C = 0,
    NM_PKT_DIR_C2S = 1
} nm_packet_dir_t;

typedef enum nm_packet_observer_flags_t {
    NM_PKT_OBS_NONE        = 0u,
    NM_PKT_OBS_S2C_RAW     = 1u << 0,
    NM_PKT_OBS_C2S_RAW     = 1u << 1,
    NM_PKT_OBS_RULESET_S2C = 1u << 2,
    NM_PKT_OBS_RULESET_C2S = 1u << 3,
    NM_PKT_OBS_ALL         = 0x0Fu
} nm_packet_observer_flags_t;

/* Deep ItemEntity inspection snapshot (320 bytes, zero hidden padding). */
typedef struct nm_item_details_t {
    uint32_t struct_size;     /* +0x00 (320) */
    int32_t  quality;         /* +0x04 QualityComponent+0x18 */
    uint32_t item_level;      /* +0x08 Mods+0x2b8 or Base+0xc5 */
    uint32_t req_level;       /* +0x0c Mods+0x2bc */
    uint32_t rarity;          /* +0x10 Mods+0xb4 */
    uint32_t base_hash32;     /* +0x14 BaseStatic+0x8c */
    uint8_t  identified;      /* +0x18 Mods+0xb0 */
    uint8_t  corrupted;       /* +0x19 Base+0xc7 & 0x01 */
    uint8_t  account_bound;   /* +0x1a Base+0xc7 & 0x08 */
    uint8_t  influences_mask; /* +0x1b bits 0..5 Base+0xc6; bit 6=Exarch, bit 7=Eater */
    uint8_t  mirrored;        /* +0x1c Mods+0x2df */
    uint8_t  split;           /* +0x1d Mods+0x2e0 */
    uint8_t  synthesised;     /* +0x1e Mods+0x2e5 */
    uint8_t  foil;            /* +0x1f Mods+0x2e3 */
    uint8_t  fractured_count; /* +0x20 Mods+0xb2 */
    uint8_t  cannot_use;      /* +0x21 Mods+0x2de */
    uint8_t  gem_flags;       /* +0x22 SkillGem+0x10 */
    uint8_t  has_flags;       /* +0x23 bitmask of nm_item_details_has_flags_t */
    uint32_t gem_level;       /* +0x24 SkillGem+0x2c */
    uint32_t gem_max_level;   /* +0x28 SkillGemStatic+0x28 */
    uint32_t gem_experience;  /* +0x2c SkillGem+0x28 */
    int32_t  map_tier;        /* +0x30 items.map_get_tier / MapKey */
    int32_t  armour;          /* +0x34 items.armour_get_armour */
    int32_t  evasion;         /* +0x38 items.armour_get_evasion */
    int32_t  energy_shield;   /* +0x3c items.armour_get_energy_shield */
    int32_t  ward;            /* +0x40 items.armour_get_ward */
    int32_t  block_chance;    /* +0x44 items.shield_get_block */
    int32_t  phys_min;        /* +0x48 Weapon+0x10 weapon_get_phys_min */
    int32_t  phys_max;        /* +0x4c */
    int32_t  fire_min;        /* +0x50 */
    int32_t  fire_max;        /* +0x54 */
    int32_t  cold_min;        /* +0x58 */
    int32_t  cold_max;        /* +0x5c */
    int32_t  lightning_min;   /* +0x60 */
    int32_t  lightning_max;   /* +0x64 */
    int32_t  chaos_min;       /* +0x68 */
    int32_t  chaos_max;       /* +0x6c */
    int32_t  crit_chance;     /* +0x70 weapon_get_crit (basis points) */
    int32_t  attack_time_ms;  /* +0x74 weapon_get_attack_time */
    int32_t  weapon_range;    /* +0x78 weapon_get_range / WeaponStatic+0x18 */
    int32_t  current_charges; /* +0x7c Charges+0x18 */
    int32_t  max_charges;     /* +0x80 items.charges_get_max */
    int32_t  charges_per_use; /* +0x84 items.charges_get_per_use */
    uint32_t memory_strands;  /* +0x88 Mods+0x2db */
    uint32_t reserved0;       /* +0x8c */
    char     item_name[176];  /* +0x90 UTF-8 rare/unique/custom name */
} nm_item_details_t;

/* Single item or monster ModRecord snapshot (192 bytes, zero hidden padding). */
typedef struct nm_item_mod_t {
    uint32_t struct_size;     /* +0x00 (192) */
    uint32_t mod_kind;        /* +0x04 nm_item_mod_kind_t */
    int32_t  domain;          /* +0x08 ModsRow+0x5e (9 = Crafted) */
    int32_t  generation_type; /* +0x0c ModsRow+0x6a (1=Prefix,2=Suffix,3=Unique,5=Corrupted,10=Enchant,0x1c=Exarch,0x1d=Eater) */
    uint32_t hash32;          /* +0x10 ModsRow+0x265 */
    uint16_t hash16;          /* +0x14 ModsRow+0x08 */
    uint8_t  is_crafted;      /* +0x16 non-zero when domain == 9 */
    uint8_t  is_fractured;    /* +0x17 non-zero for fractured explicit mod */
    uint32_t value_count;     /* +0x18 number of rolled values copied (0..8) */
    int32_t  values[8];       /* +0x1c rolled stat values */
    uint32_t reserved0;       /* +0x3c */
    char     id[64];          /* +0x40 ModsRow+0x00 UTF-8 */
    char     name[64];        /* +0x80 ModsRow+0x62 UTF-8 */
} nm_item_mod_t;

/* Item SocketsComponent layout (80 bytes, zero hidden padding). */
typedef struct nm_item_sockets_t {
    uint32_t struct_size;      /* +0x00 (80) */
    uint32_t socket_count;     /* +0x04 0..6 */
    uint32_t link_group_count; /* +0x08 0..6 */
    uint8_t  link_groups[6];   /* +0x0c sizes of each linked group */
    uint8_t  colors[6];        /* +0x12 1=R,2=G,3=B,4=W,5=Abyss,6=Delve */
    uint8_t  hidden_sockets;   /* +0x18 Sockets+0x78 */
    uint8_t  reserved[7];      /* +0x19 */
    void*    socketed_gems[6]; /* +0x20 nullable Entity* per socket 0..5 */
} nm_item_sockets_t;

/* Active Buff / Debuff / Flask snapshot (240 bytes, zero hidden padding). */
typedef struct nm_buff_info_t {
    uint32_t struct_size;      /* +0x00 (240) */
    uint32_t source_entity_id; /* +0x04 Buff+0x28 */
    float    duration;         /* +0x08 Buff+0x18 seconds */
    float    time_left;        /* +0x0c remaining seconds */
    float    time_rate;        /* +0x10 Buff+0x20 */
    int32_t  charges;          /* +0x14 stacks/charges */
    int32_t  buff_category;    /* +0x18 BuffDef+0x67 */
    uint16_t instance_id;      /* +0x1c Buff+0x9c */
    uint16_t skill_id;         /* +0x1e Buff+0x3e */
    uint16_t flask_slot;       /* +0x20 Buff+0x42 (0..4 when is_flask) */
    uint8_t  is_debuff;        /* +0x22 category in {2,5,11,14} */
    uint8_t  is_flask;         /* +0x23 category in {4,17} */
    uint8_t  is_invisible;     /* +0x24 BuffDef+0x10 */
    uint8_t  is_removable;     /* +0x25 BuffDef+0x11 */
    uint8_t  display_mode;     /* +0x26 Buff+0x118 */
    uint8_t  flags;            /* +0x27 Buff+0xd0 */
    char     id[96];           /* +0x28 BuffDef+0x00 UTF-8 */
    char     name[104];        /* +0x88 BuffDef+0x12 UTF-8 */
} nm_buff_info_t;

/* Player identity & death-state snapshot (104 bytes, zero hidden padding). */
typedef struct nm_player_identity_t {
    uint32_t struct_size;       /* +0x00 (104) */
    uint32_t entity_id;         /* +0x04 */
    uint32_t allocation_key;    /* +0x08 Player+0x188 */
    uint32_t experience;        /* +0x0c Player+0x18c */
    uint8_t  level;             /* +0x10 Player+0x1ac */
    uint8_t  class_id;          /* +0x11 PlayerClass+0x158 & 0x1f */
    uint8_t  ascendancy_id;     /* +0x12 (b >> 6) | ((b >> 3) & 4) */
    uint8_t  is_dead;           /* +0x13 Life.die_processed || cur_hp<=0 || Actor.flags&0x40 */
    uint16_t portrait_frame;    /* +0x14 Player+0x1a8 */
    uint16_t portrait_id;       /* +0x16 Player+0x1aa */
    char     character_name[80];/* +0x18 Player+0x168 UTF-8 */
} nm_player_identity_t;

/* ABI 0.11.0: Live Effects, Shader Diagnostics, and Bone World Position */
typedef uint64_t nm_effect_handle_t;

typedef enum nm_effect_placement_kind_t {
    NM_EFFECT_AT_ENTITY      = 0u, /* entity_id (0 = local player) + optional bone/offset */
    NM_EFFECT_AT_WORLD_POINT = 1u  /* world x, y, z (no anchor entity required) */
} nm_effect_placement_kind_t;

typedef struct nm_effect_placement_t {
    uint32_t    struct_size;    /* +0x00 (40) */
    uint32_t    kind;           /* +0x04 nm_effect_placement_kind_t */
    uint32_t    entity_id;      /* +0x08 used when kind == NM_EFFECT_AT_ENTITY */
    float       x;              /* +0x0c world x or local offset x */
    float       y;              /* +0x10 world y or local offset y */
    float       z;              /* +0x14 world z or local offset z */
    float       rotation_rad;   /* +0x18 */
    float       scale;          /* +0x1c <= 0 -> default 1.0f */
    const char* bone_name_utf8; /* +0x20 optional; nullable */
} nm_effect_placement_t;

typedef void (NM_CALL *nm_shader_diag_callback_t)(
    uint32_t    category_hash,
    uint32_t    level,
    const char* message_utf8,
    void*       user_data);

/* Actor action / animation / flags state (64 bytes, zero hidden padding). */
typedef struct nm_actor_state_t {
    uint32_t struct_size;              /* +0x00 (64) */
    uint32_t entity_id;                /* +0x04 */
    uint32_t current_animation_id;     /* +0x08 Actor+0x248 */
    uint32_t prev_animation_id;        /* +0x0c Actor+0x274 */
    uint8_t  flags;                    /* +0x10 Actor+0x218 (0x02=exec,0x40=dead,0x80=moving) */
    uint8_t  flags2;                   /* +0x11 Actor+0x219 (0x08=can_detonate_mines) */
    uint16_t current_skill_id;         /* +0x12 CurrentAction+0x118 */
    uint16_t current_action_seq;       /* +0x14 CurrentAction+0x11a */
    uint16_t current_action_flags;     /* +0x16 CurrentAction+0x122 */
    uint32_t current_target_entity_id; /* +0x18 CurrentAction+0x128 -> Entity+0x88 */
    int32_t  current_target_grid_x;    /* +0x1c CurrentAction+0x130 */
    int32_t  current_target_grid_y;    /* +0x20 CurrentAction+0x134 */
    uint16_t queued_skill_id;          /* +0x24 QueuedAction+0x118 */
    uint16_t reserved0;                /* +0x26 */
    uint32_t skill_count;                  /* +0x28 */
    uint32_t deployed_count;               /* +0x2c */
    float    animation_elapsed_time;       /* +0x30 AnimationController+0x1a4 */
    float    animation_duration;           /* +0x34 AnimationController+0x1bc - +0x1b8 */
    float    animation_playback_speed;     /* +0x38 AnimationController+0x1b0 */
    float    animation_normalized_progress;/* +0x3c elapsed / duration (0 if duration <= 0) */
} nm_actor_state_t;

/* Actor skill + cooldown + Vaal soul entry (112 bytes, zero hidden padding). */
typedef struct nm_actor_skill_t {
    uint32_t struct_size;               /* +0x00 (112) */
    uint16_t skill_id;                  /* +0x04 ActorSkill+0x40 */
    uint16_t action_type_id;            /* +0x06 ActorSkill+0x42 */
    int32_t  base_cooldown_ms;          /* +0x08 ActorSkill+0xc8 */
    int32_t  cooldown_ms;               /* +0x0c SkillCooldown+0x34 */
    int32_t  max_uses;                  /* +0x10 SkillCooldown+0x30 */
    int32_t  active_uses;               /* +0x14 count of recharging uses */
    float    next_charge_remaining_sec; /* +0x18 uses[0].remaining_sec */
    float    next_charge_total_sec;     /* +0x1c uses[0].total_sec */
    uint32_t vaal_souls_current;        /* +0x20 VaalSoulEntry+0x14 */
    uint32_t vaal_souls_capacity;       /* +0x24 VaalSoulEntry+0x10 */
    uint8_t  is_vaal;                   /* +0x28 ActorSkill+0xec != 0 */
    uint8_t  on_cooldown;               /* +0x29 active_uses >= max_uses && max_uses > 0 */
    uint8_t  reserved[6];               /* +0x2a */
    char     internal_id[64];           /* +0x30 ActiveSkills/GrantedEffects id UTF-8 */
} nm_actor_skill_t;

/* Actor deployed object entry (16 bytes, zero hidden padding). */
typedef struct nm_deployed_object_t {
    uint32_t entity_id;      /* +0x00 */
    uint32_t skill_id;       /* +0x04 */
    uint16_t object_type_id; /* +0x08 */
    uint16_t reserved[3];    /* +0x0a */
} nm_deployed_object_t;

/* Terrain grid dimensions & buffer sizes (40 bytes, zero hidden padding). */
typedef struct nm_terrain_info_t {
    uint32_t struct_size;      /* +0x00 (40) */
    uint32_t tiles_x;          /* +0x04 TerrainGrid+0x18 */
    uint32_t tiles_y;          /* +0x08 TerrainGrid+0x20 */
    uint32_t cells_x;          /* +0x0c tiles_x * 23 */
    uint32_t cells_y;          /* +0x10 tiles_y * 23 */
    uint32_t row_stride_bytes; /* +0x14 TerrainGrid+0x100 */
    uint32_t layer0_byte_len;  /* +0x18 walk/ground nibble-packed byte length */
    uint32_t layer1_byte_len;  /* +0x1c projectile/fly nibble-packed byte length */
    int16_t  height_step;      /* +0x20 TerrainGrid+0x104 */
    uint16_t reserved0;        /* +0x22 */
    uint32_t tile_hash;        /* +0x24 ClientWorld+0x114 */
} nm_terrain_info_t;

/* World entity MinimapIcon entry (112 bytes, zero hidden padding). */
typedef struct nm_minimap_icon_t {
    uint32_t struct_size;      /* +0x00 (112) */
    uint32_t entity_id;        /* +0x04 */
    float    world_x;          /* +0x08 */
    float    world_y;          /* +0x0c */
    int32_t  grid_x;           /* +0x10 */
    int32_t  grid_y;           /* +0x14 */
    int32_t  minimap_radius;   /* +0x18 MinimapIconsRow+0x08 */
    int32_t  largemap_radius;  /* +0x1c MinimapIconsRow+0x0c */
    uint8_t  is_hidden;        /* +0x20 MinimapIcon+0x3c */
    uint8_t  has_vis_override; /* +0x21 MinimapIcon+0x3d */
    uint8_t  reserved[6];      /* +0x22 */
    char     icon_id[72];      /* +0x28 MinimapIconsRow+0x00 UTF-8 */
} nm_minimap_icon_t;

/* Character or Atlas Passive Tree state summary (48 bytes, zero hidden padding). */
typedef struct nm_passive_tree_state_t {
    uint32_t struct_size;          /* +0x00 (48) */
    uint32_t is_atlas;             /* +0x04 0=Character, 1=Atlas */
    uint32_t allocated_count;      /* +0x08 */
    uint32_t cluster_count;        /* +0x0c character cluster/expansion nodes */
    uint32_t unspent_points;       /* +0x10 */
    uint32_t unspent_ascendancy;   /* +0x14 */
    uint32_t refund_points;        /* +0x18 */
    uint32_t ascendancy_total;     /* +0x1c */
    uint32_t ascendancy_allocated; /* +0x20 */
    uint32_t atlas_preset_index;   /* +0x24 0..2 */
    uint8_t  class_id;             /* +0x28 */
    uint8_t  ascendancy_id;        /* +0x29 */
    uint16_t reserved0;            /* +0x2a */
    uint32_t level;                /* +0x2c */
} nm_passive_tree_state_t;

/* GroundEffect component snapshot (40 bytes, zero hidden padding). */
typedef struct nm_ground_effect_t {
    uint32_t struct_size;       /* +0x00 (40) */
    uint32_t entity_id;         /* +0x04 */
    uint32_t effect_kind;       /* +0x08 GroundEffect+0x38 */
    float    scale;             /* +0x0c GroundEffect+0x44 */
    uint8_t  is_hidden;         /* +0x10 GroundEffect+0x48 */
    uint8_t  reserved[7];       /* +0x11 */
    void*    ground_effect_row; /* +0x18 GroundEffect+0x28 */
    uint64_t reserved1;         /* +0x20 */
} nm_ground_effect_t;

/* Batch 5 InGameUI P2 panel control handles & visibility bitmask (88 bytes, zero hidden padding). */
typedef struct nm_screens_panels_p2_t {
    uint32_t struct_size;         /* +0x00 (88) */
    uint32_t visible_p2_panels;   /* +0x04 bitmask of nm_panel_p2_flags_t */
    void*    death_screen;        /* +0x08 InGameUI+0xb78 */
    void*    character_panel;     /* +0x10 InGameUI+0x670 */
    void*    hideout_map_device;  /* +0x18 InGameUI+0x908 */
    void*    map_receptacle;      /* +0x20 InGameUI+0x7d8 */
    void*    crafting_bench;      /* +0x28 InGameUI+0x880 */
    void*    dynamic_craft_bench; /* +0x30 InGameUI+0xa88 */
    void*    trade_market;        /* +0x38 InGameUI+0xb50 */
    void*    currency_exchange;   /* +0x40 InGameUI+0xa78 */
    uint64_t reserved[2];         /* +0x48 */
} nm_screens_panels_p2_t;

typedef void (NM_CALL *nm_buff_event_callback_t)(
    int32_t               event_kind,
    uint32_t              entity_id,
    uint16_t              instance_id,
    const nm_buff_info_t* buff_or_null,
    void*                 user_data);

typedef void (NM_CALL *nm_player_lifecycle_callback_t)(
    int32_t  event_kind,
    uint32_t entity_id,
    uint32_t param0,
    uint32_t param1,
    void*    user_data);

typedef void (NM_CALL *nm_packet_observer_callback_t)(
    int32_t        direction,
    uint16_t       opcode,
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       payload_len,
    void*          user_data);

/* ABI 0.10.0. IDs are case-sensitive. Callbacks are synchronous and borrowed until unregister. */
typedef enum nm_action_phase_t {
    NM_ACTION_PHASE_CREATE, NM_ACTION_PHASE_PRELOAD, NM_ACTION_PHASE_SELECT_PROJECTILE,
    NM_ACTION_PHASE_SELECT_ANIMATION, NM_ACTION_PHASE_EMIT_PRIMARY
} nm_action_phase_t;
typedef void (NM_CALL *nm_action_lifecycle_cb_t)(uint16_t hash16, uint32_t phase, void* user_ctx);

typedef enum nm_projectile_mode_t {
    NM_PROJ_POLICY_STOCK, NM_PROJ_POLICY_OVERRIDE_ROW,
    NM_PROJ_POLICY_SUPPRESS_CLIENT_PREDICTED, NM_PROJ_POLICY_OVERRIDE_ART_VARIATION
} nm_projectile_mode_t;
typedef struct nm_projectile_policy_t {
    uint32_t mode;
    int32_t  projectile_row_index;
    int32_t  art_variation_index; /* -1 keeps stock */
    uint32_t flags;
} nm_projectile_policy_t;

#define NM_ANIMATION_SUPPRESS_STOCK 1u
typedef struct nm_animation_override_t {
    int32_t animation_id; /* -1 for name or fallback */
    float speed_multiplier;
    int32_t weapon_class_fallback;
    uint32_t flags;
    char animation_name[64]; /* NUL-terminated */
} nm_animation_override_t;

typedef struct nm_action_diagnostics_t {
    uint32_t hooked_mask;
    uint32_t aliases_registered;
    uint32_t adapters_registered;
    uint32_t projectile_policies;
    uint32_t animation_overrides;
    uint32_t reserved;
    uint64_t lifecycle_invocations;
    uint64_t suppressed_primary_emissions;
    uint64_t overridden_projectile_selects;
    uint64_t overridden_animation_selects;
} nm_action_diagnostics_t;

typedef enum nm_action_event_kind_t {
    NM_ACTION_EVENT_STARTED  = 1,
    NM_ACTION_EVENT_ENDED    = 2,
    NM_ACTION_EVENT_REJECTED = 3  /* The client created the action but never ran it. */
} nm_action_event_kind_t;

typedef enum nm_action_slot_t {
    NM_ACTION_SLOT_MAIN     = 0, /* actor+0x1b0: skills and attacks. */
    NM_ACTION_SLOT_MOVEMENT = 1  /* actor+0x1b8: walking, including the approach of a skill. */
} nm_action_slot_t;

typedef enum nm_action_outcome_t {
    NM_ACTION_OUTCOME_NONE         = 0,
    /* ENDED events. */
    NM_ACTION_OUTCOME_FINISHED     = 1, /* The action's own finish path ran. Not proof of a server result. */
    NM_ACTION_OUTCOME_REPLACED     = 2, /* Ended while next_skill_id was waiting to take over. */
    NM_ACTION_OUTCOME_STOPPED      = 3, /* Ended early with nothing waiting. */
    NM_ACTION_OUTCOME_HANDED_OVER  = 4, /* The approach is over; the same instance starts in the main slot. */
    NM_ACTION_OUTCOME_ENDED        = 5, /* Movement ended; the client gives no reason. */
    /* REJECTED events. */
    NM_ACTION_OUTCOME_NOT_ADMITTED = 6, /* Refused when it was requested. */
    NM_ACTION_OUTCOME_DISCARDED    = 7, /* Queued, then dropped before it got a slot. */
    NM_ACTION_OUTCOME_NOT_EXECUTED = 8  /* Got the main slot but failed its start checks. */
} nm_action_outcome_t;

/* One lifecycle event of a local player action. */
typedef struct nm_action_event_t {
    uint64_t order;            /* +0x00: 1-based capture order; a gap means dropped events. */
    uint32_t age_us;           /* +0x08: microseconds between the event and this poll. */
    uint32_t entity_id;        /* +0x0c */
    uint32_t instance;         /* +0x10: shared by the STARTED and ENDED events of one action. */
    uint8_t  kind;             /* +0x14: nm_action_event_kind_t */
    uint8_t  slot;             /* +0x15: nm_action_slot_t */
    uint8_t  outcome;          /* +0x16: nm_action_outcome_t */
    uint8_t  stage;            /* +0x17: action+0x120 */
    uint16_t skill_id;         /* +0x18: action skill+0x40, as nm_actor_skill_t.skill_id */
    uint16_t sequence;         /* +0x1a: action+0x11a, shared with the server; bit 15 = chosen by the server. */
    uint16_t flags;            /* +0x1c: action+0x122 */
    uint16_t action_type_id;   /* +0x1e: action+0x118, as nm_actor_skill_t.action_type_id */
    uint16_t next_skill_id;    /* +0x20: skill waiting in the pending slot when the action ended, or 0. */
    uint16_t reserved;         /* +0x22 */
    uint32_t target_entity_id; /* +0x24 */
    int32_t  target_grid_x;    /* +0x28 */
    int32_t  target_grid_y;    /* +0x2c */
} nm_action_event_t;

/*
 * Versioned function-pointer table passed to the managed host entry point:
 *   int LocalExile.Client.Host.NativeEntryPoint.Initialize(IntPtr abiTablePtr)
 */
typedef struct nm_abi_table_t {
    uint32_t struct_size;
    uint32_t abi_version;

    /* Host info & address library (4) */
    nm_status_t (NM_CALL *get_host_info)(nm_host_info_t* out_info);
    nm_status_t (NM_CALL *lookup_symbol)(const char* name, nm_symbol_info_t* out_symbol);
    nm_status_t (NM_CALL *get_symbol_at)(uint32_t index, nm_symbol_info_t* out_symbol);
    nm_status_t (NM_CALL *verify_bytes)(uint64_t address, const char* expected_bytes_hex);

    /* Hook engine (byte-verified inline detour & vtable swap) (4) */
    /* out_trampoline / out_original_fn is written before the detour can run; see nm_install_inline_hook below. */
    nm_status_t (NM_CALL *install_inline_hook)(
        const char*       symbol_name,
        void*             detour_fn,
        void**            out_trampoline,
        nm_hook_handle_t* out_handle);
    nm_status_t (NM_CALL *install_inline_hook_at)(
        uint64_t          address,
        const char*       expected_bytes_hex,
        void*             detour_fn,
        void**            out_trampoline,
        nm_hook_handle_t* out_handle);
    nm_status_t (NM_CALL *install_vtable_hook)(
        void*             vtable_address,
        uint32_t          slot_index,
        void*             detour_fn,
        void**            out_original_fn,
        nm_hook_handle_t* out_handle);
    nm_status_t (NM_CALL *remove_hook)(nm_hook_handle_t handle);

    /* Main-thread frame queue (4) */
    nm_status_t (NM_CALL *register_frame_callback)(
        nm_frame_callback_t cb,
        void*               user_data,
        uint64_t*           out_token);
    nm_status_t (NM_CALL *unregister_frame_callback)(uint64_t token);
    nm_status_t (NM_CALL *enqueue_main_thread)(nm_work_callback_t cb, void* user_data);
    nm_status_t (NM_CALL *drain_main_thread_queue)(float delta_seconds, uint32_t max_items);

    /* SEH / C++ exception wall (1) */
    nm_status_t (NM_CALL *call_guarded)(
        nm_guarded_fn_t      fn,
        void*                context,
        int64_t*             out_result,
        nm_exception_info_t* out_exception);

    /* Win64 game allocator ABI wrapper (2) */
    nm_status_t (NM_CALL *game_alloc)(
        size_t   size,
        size_t   alignment,
        uint16_t tag,
        void**   out_ptr);
    nm_status_t (NM_CALL *game_free)(void* ptr, size_t alignment);

    /* File overlay hook registration (3) */
    nm_status_t (NM_CALL *register_file_overlay)(
        nm_file_overlay_callback_t cb,
        nm_file_overlay_free_t     free_cb,
        void*                      user_data,
        uint64_t*                  out_token);
    nm_status_t (NM_CALL *unregister_file_overlay)(uint64_t token);
    nm_status_t (NM_CALL *resolve_file_overlay)(
        const char* virtual_path_utf8,
        uint8_t**   out_data,
        size_t*     out_size);

    /* Host-ruleset (0x2c9/0x2ca) & chat fallback (0x17/0x15) channels (6) */
    nm_status_t (NM_CALL *register_ruleset_handler)(
        uint32_t                 ruleset_id,
        nm_ruleset_rx_callback_t cb,
        void*                    user_data,
        uint64_t*                out_token);
    nm_status_t (NM_CALL *unregister_ruleset_handler)(uint64_t token);
    nm_status_t (NM_CALL *send_ruleset_packet)(
        uint32_t       ruleset_id,
        const uint8_t* payload,
        uint32_t       length);
    nm_status_t (NM_CALL *register_chat_channel_handler)(
        nm_chat_rx_callback_t cb,
        void*                 user_data,
        uint64_t*             out_token);
    nm_status_t (NM_CALL *unregister_chat_channel_handler)(uint64_t token);
    nm_status_t (NM_CALL *send_chat_line)(const char* text_utf8);

    /* Native disk file overlay directories & buffer release (4) */
    nm_status_t (NM_CALL *register_file_overlay_dir)(
        const char* root_dir_utf8,
        uint64_t*   out_token);
    nm_status_t (NM_CALL *unregister_file_overlay_dir)(uint64_t token);
    nm_status_t (NM_CALL *has_file_overlay)(
        const char* virtual_path_utf8,
        size_t*     out_size);
    nm_status_t (NM_CALL *free_file_overlay_buffer)(uint8_t* data);

    /* Live FMOD 2.03 (.ogg) & engine audio playback (5) */
    nm_status_t (NM_CALL *audio_play_ogg)(
        const char* virtual_or_disk_path_utf8,
        float       volume,
        int32_t     loop,
        int32_t*    out_handle);
    nm_status_t (NM_CALL *audio_play_event)(
        const char* fmod_event_utf8,
        float       volume,
        int32_t*    out_handle);
    nm_status_t (NM_CALL *audio_stop)(int32_t channel_handle);
    nm_status_t (NM_CALL *audio_set_volume)(int32_t channel_handle, float volume);
    nm_status_t (NM_CALL *audio_is_playing)(int32_t channel_handle, int32_t* out_playing);

    /* Live native UI bridge (6) */
    nm_status_t (NM_CALL *ui_get_root)(void** out_root);
    nm_status_t (NM_CALL *ui_create_window)(const char* virtual_path_utf8, void** out_control);
    nm_status_t (NM_CALL *ui_find_child)(void* parent_control, const char* dot_path_utf8, void** out_child);
    nm_status_t (NM_CALL *ui_set_visible)(void* control, int32_t visible);
    nm_status_t (NM_CALL *ui_set_text)(void* control, const char* text_utf8, int32_t is_button);
    nm_status_t (NM_CALL *ui_subscribe_click)(
        void*                  button_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);

    /* Fast overlay path pre-filter & live connection generation token (2) */
    nm_status_t (NM_CALL *set_file_overlay_known_paths)(
        uint64_t           token,
        const char* const* paths_utf8,
        size_t             path_count);
    nm_status_t (NM_CALL *get_active_connection_token)(uint64_t* out_token);

    /* ABI 0.2.0: Multi-mod pre/post hook chains & 8-arg/float guarded native calls (4) */
    nm_status_t (NM_CALL *install_inline_chain_hook)(
        uint64_t                  address,
        const char*               expected_bytes_hex,
        int32_t                   phase,
        int32_t                   priority,
        nm_hook_chain_callback_t  cb,
        void*                     user_data,
        nm_hook_handle_t*         out_handle);
    nm_status_t (NM_CALL *install_inline_chain_hook_sym)(
        const char*               symbol_name,
        int32_t                   phase,
        int32_t                   priority,
        nm_hook_chain_callback_t  cb,
        void*                     user_data,
        nm_hook_handle_t*         out_handle);
    nm_status_t (NM_CALL *install_vtable_chain_hook)(
        void*                     vtable_address,
        uint32_t                  slot_index,
        int32_t                   phase,
        int32_t                   priority,
        nm_hook_chain_callback_t  cb,
        void*                     user_data,
        nm_hook_handle_t*         out_handle);
    nm_status_t (NM_CALL *call_native_guarded)(
        nm_native_call_desc_t* desc,
        nm_exception_info_t*   out_exception);

    /* ABI 0.2.0: Stock game file reads & hot-reload invalidation (2) */
    nm_status_t (NM_CALL *files_read_stock)(
        const char* virtual_path_utf8,
        uint8_t**   out_data,
        size_t*     out_size);
    nm_status_t (NM_CALL *files_invalidate)(const char* virtual_path_utf8);

    /* ABI 0.2.0: Raw packets & 0x02FC+ opcode handler group (4) */
    nm_status_t (NM_CALL *send_raw_packet)(
        uint16_t       opcode,
        const uint8_t* payload,
        uint32_t       length);
    nm_status_t (NM_CALL *register_opcode_handler_group)(
        uint16_t             min_opcode,
        uint16_t             max_opcode,
        nm_opcode_handler_t  cb,
        void*                user_data,
        uint64_t*            out_token);
    nm_status_t (NM_CALL *unregister_opcode_handler_group)(uint64_t token);
    nm_status_t (NM_CALL *stream_read)(
        void*    stream_handle,
        void*    dst,
        uint64_t length);

    /* ABI 0.2.0: Extended live native UI controls (15) */
    nm_status_t (NM_CALL *ui_create_window_into)(
        void*       parent_control,
        const char* virtual_path_utf8,
        void**      out_control);
    nm_status_t (NM_CALL *ui_get_rect)(
        void*  control,
        float* out_x,
        float* out_y,
        float* out_w,
        float* out_h);
    nm_status_t (NM_CALL *ui_set_position)(void* control, float x, float y);
    nm_status_t (NM_CALL *ui_set_size)(void* control, float w, float h);
    nm_status_t (NM_CALL *ui_set_enabled)(void* control, int32_t enabled);
    nm_status_t (NM_CALL *ui_remove_child)(void* parent_control, void* child_control);
    nm_status_t (NM_CALL *ui_destroy_control)(void* control);
    nm_status_t (NM_CALL *ui_textbox_get_text)(
        void*   textbox_control,
        char*   out_utf8,
        size_t  capacity,
        size_t* out_length);
    nm_status_t (NM_CALL *ui_textbox_set_text)(void* textbox_control, const char* text_utf8);
    nm_status_t (NM_CALL *ui_textbox_subscribe_changed)(
        void*                  textbox_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t (NM_CALL *ui_textbox_subscribe_submitted)(
        void*                  textbox_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t (NM_CALL *ui_checkbox_get_checked)(void* checkbox_control, int32_t* out_checked);
    nm_status_t (NM_CALL *ui_checkbox_set_checked)(void* checkbox_control, int32_t checked);
    nm_status_t (NM_CALL *ui_checkbox_subscribe_changed)(
        void*                  checkbox_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t (NM_CALL *ui_unsubscribe)(uint64_t token);

    /* ABI 0.2.0: Clipboard (2) */
    nm_status_t (NM_CALL *clipboard_get_text)(
        char*   out_utf8,
        size_t  capacity,
        size_t* out_length);
    nm_status_t (NM_CALL *clipboard_set_text)(const char* text_utf8);

    /* ABI 0.2.0: Control enabled readback (1) */
    nm_status_t (NM_CALL *ui_get_enabled)(void* control, int32_t* out_enabled);

    /* ABI 0.3.0: Native stock-tree UI traversal & layout helpers (14; slots 69..82) */
    nm_status_t (NM_CALL *ui_get_active_root)(void** out_root);
    nm_status_t (NM_CALL *ui_get_child_count)(void* parent_control, uint32_t* out_count);
    nm_status_t (NM_CALL *ui_get_child_at)(void* parent_control, uint32_t index, void** out_child);
    nm_status_t (NM_CALL *ui_get_vtable)(void* control, uint64_t* out_vtable);
    nm_status_t (NM_CALL *ui_get_control_tag)(void* control, uint16_t* out_tag);
    nm_status_t (NM_CALL *ui_get_control_id)(
        void*   control,
        char*   out_utf8,
        size_t  capacity,
        size_t* out_length);
    nm_status_t (NM_CALL *ui_get_control_parent)(void* control, void** out_parent);
    nm_status_t (NM_CALL *ui_is_visible)(void* control, int32_t* out_visible);
    nm_status_t (NM_CALL *ui_set_width)(void* control, float width);
    nm_status_t (NM_CALL *ui_set_height)(void* control, float height);
    nm_status_t (NM_CALL *ui_create_checkbox_child)(
        void*       parent_control,
        const char* caption_utf8,
        void**      out_checkbox);
    nm_status_t (NM_CALL *ui_create_stack_layout)(
        void*   parent_control,
        int32_t vertical,
        void**  out_layout);
    nm_status_t (NM_CALL *ui_layout_update)(void* control);
    nm_status_t (NM_CALL *ui_set_anchor)(
        void*    control,
        uint32_t x_anchor,
        float    x_offset,
        uint32_t y_anchor,
        float    y_offset);

    /* ABI 0.3.0: Screens & Tabs (2; slots 83..84) */
    nm_status_t (NM_CALL *screens_get_state)(nm_screens_state_t* out_state);
    nm_status_t (NM_CALL *screens_set_callback)(
        nm_screen_event_callback_t cb,
        void*                      user_data);

    /* ABI 0.3.0: Input interception & text focus (2; slots 85..86) */
    nm_status_t (NM_CALL *input_set_callback)(
        nm_input_callback_t cb,
        void*               user_data);
    nm_status_t (NM_CALL *input_is_text_focused)(int32_t* out_focused);

    /* ABI 0.3.0: Hover & Cursor item inspection (1; slot 87) */
    nm_status_t (NM_CALL *hover_get_state)(nm_hover_state_t* out_state);

    /* ABI 0.3.0: Pre-Game character creation hooks (1; slot 88) */
    nm_status_t (NM_CALL *pregame_set_callbacks)(
        nm_pregame_creating_callback_t on_creating,
        nm_pregame_created_callback_t  on_created,
        void*                          user_data);

    /* ABI 0.4.0: World entities & client objects (5; slots 89..93) */
    nm_status_t (NM_CALL *world_get_local_player)(nm_world_entity_snapshot_t* out_entity);
    nm_status_t (NM_CALL *world_list_entities)(
        const nm_world_entity_query_t* query,
        nm_world_entity_snapshot_t*    out_buf,
        uint32_t                       capacity,
        uint32_t*                      out_count,
        uint32_t*                      out_total);
    nm_status_t (NM_CALL *world_get_entity)(
        uint32_t                    entity_id,
        nm_world_entity_snapshot_t* out_entity);
    nm_status_t (NM_CALL *world_create_client_object)(
        const char* metadata_utf8,
        float       x,
        float       y,
        float       z,
        uint64_t*   out_handle);
    nm_status_t (NM_CALL *world_remove_client_object)(uint64_t handle);

    /* ABI 0.4.0: Entity stats (3; slots 94..96) */
    nm_status_t (NM_CALL *stats_read_entity)(
        uint32_t entity_id,
        int32_t  stat_id,
        int32_t* out_value);
    nm_status_t (NM_CALL *stats_set_local_entity)(
        uint32_t entity_id,
        int32_t  stat_id,
        int32_t  value);
    nm_status_t (NM_CALL *stats_list_entity)(
        uint32_t         entity_id,
        nm_stat_entry_t* out_buf,
        uint32_t         capacity,
        uint32_t*        out_count,
        uint32_t*        out_total);

    /* ABI 0.4.0: Area lifecycle (2; slots 97..98) */
    nm_status_t (NM_CALL *lifecycle_get_area_info)(nm_area_info_t* out_info);
    nm_status_t (NM_CALL *lifecycle_set_area_callback)(
        nm_area_event_callback_t cb,
        void*                    user_data);

    /* ABI 0.4.0: Client Item Filter & Ground Loot visibility (5; slots 99..103) */
    nm_status_t (NM_CALL *filter_get_state)(nm_item_filter_state_t* out_state);
    nm_status_t (NM_CALL *filter_reload)(void);
    nm_status_t (NM_CALL *filter_get_world_item_result)(
        uint32_t                 entity_id,
        nm_item_filter_result_t* out_result);
    nm_status_t (NM_CALL *filter_evaluate_entity)(
        uint32_t                 entity_id,
        nm_item_filter_result_t* out_result);
    nm_status_t (NM_CALL *filter_set_reload_callback)(
        nm_filter_reload_callback_t cb,
        void*                       user_data);

    /* ABI 0.4.0: Camera state, WorldToScreen & Zoom Override (3; slots 104..106) */
    nm_status_t (NM_CALL *camera_get_state)(nm_camera_state_t* out_state);
    nm_status_t (NM_CALL *camera_world_to_screen)(
        float    wx,
        float    wy,
        float    wz,
        float*   out_sx,
        float*   out_sy,
        int32_t* out_in_front);
    nm_status_t (NM_CALL *camera_set_zoom_override)(float zoom_override);

    /* ABI 0.5.0: Programmatic & Rich UI Controls (22; slots 107..128) */
    nm_status_t (NM_CALL *ui_create_control)(
        int32_t     kind,
        void*       parent_control,
        const char* id_utf8,
        void**      out_control);
    nm_status_t (NM_CALL *ui_picture_set_texture)(
        void*       picture_control,
        const char* texture_path_utf8);
    nm_status_t (NM_CALL *ui_scrollable_get_scroll)(
        void*  ctrl,
        float* out_offset,
        float* out_max);
    nm_status_t (NM_CALL *ui_scrollable_set_scroll)(
        void* ctrl,
        float offset);
    nm_status_t (NM_CALL *ui_scrollable_get_content)(
        void*  ctrl,
        void** out_content);
    nm_status_t (NM_CALL *ui_tab_container_get_count)(
        void*     ctrl,
        uint32_t* out_count);
    nm_status_t (NM_CALL *ui_tab_container_get_active)(
        void*    ctrl,
        int32_t* out_index);
    nm_status_t (NM_CALL *ui_tab_container_select)(
        void*   ctrl,
        int32_t index);
    nm_status_t (NM_CALL *ui_tab_container_add_tab)(
        void*       ctrl,
        const char* label_utf8,
        uint32_t    style,
        int32_t     hidden,
        void**      out_page);
    nm_status_t (NM_CALL *ui_tab_container_subscribe_changed)(
        void*                      ctrl,
        nm_ui_int_event_callback_t cb,
        void*                      user_data,
        uint64_t*                  out_sub);
    nm_status_t (NM_CALL *ui_combobox_get_count)(
        void*     ctrl,
        uint32_t* out_count);
    nm_status_t (NM_CALL *ui_combobox_get_selected)(
        void*    ctrl,
        int32_t* out_index);
    nm_status_t (NM_CALL *ui_combobox_set_selected)(
        void*   ctrl,
        int32_t index);
    nm_status_t (NM_CALL *ui_combobox_add_item)(
        void*       ctrl,
        const char* text_utf8,
        int32_t     enabled,
        uint32_t    tag,
        uint32_t*   out_index);
    nm_status_t (NM_CALL *ui_combobox_clear)(void* ctrl);
    nm_status_t (NM_CALL *ui_combobox_subscribe_changed)(
        void*                      ctrl,
        nm_ui_int_event_callback_t cb,
        void*                      user_data,
        uint64_t*                  out_sub);
    nm_status_t (NM_CALL *ui_listbox_get_count)(
        void*     ctrl,
        uint32_t* out_count);
    nm_status_t (NM_CALL *ui_listbox_get_selected)(
        void*    ctrl,
        int32_t* out_index);
    nm_status_t (NM_CALL *ui_listbox_set_selected)(
        void*   ctrl,
        int32_t index);
    nm_status_t (NM_CALL *ui_listbox_insert_item)(
        void*    ctrl,
        uint32_t index,
        void*    child_control,
        uint64_t item_user_data);
    nm_status_t (NM_CALL *ui_listbox_clear)(void* ctrl);
    nm_status_t (NM_CALL *ui_listbox_subscribe_changed)(
        void*                      ctrl,
        nm_ui_int_event_callback_t cb,
        void*                      user_data,
        uint64_t*                  out_sub);

    /* ABI 0.5.0: Stock Item Tooltip Augmentation (2; slots 129..130) */
    nm_status_t (NM_CALL *tooltip_set_item_augment_callback)(
        nm_tooltip_augment_callback_t cb,
        void*                         user_data);
    nm_status_t (NM_CALL *tooltip_add_item_section)(
        void*       popup_control,
        const char* text_utf8,
        uint32_t    rgba,
        int32_t     add_separator);

    /* ABI 0.5.0: Custom Stash Affinity Router (1; slot 131) */
    nm_status_t (NM_CALL *affinity_set_router_callback)(
        nm_affinity_route_callback_t cb,
        void*                        user_data);

    /* ABI 0.5.0: Native Extend Registries (7; slots 132..138) */
    nm_status_t (NM_CALL *geal_register_builtin)(
        const char*                name_utf8,
        uint32_t                   min_args,
        uint32_t                   max_args,
        int32_t                    has_return,
        nm_geal_builtin_callback_t cb,
        void*                      user_data,
        uint64_t*                  out_handle);
    nm_status_t (NM_CALL *geal_unregister_builtin)(uint64_t handle);
    nm_status_t (NM_CALL *geal_invoke_function)(
        uint32_t    entity_id,
        const char* script_or_fn_utf8,
        const char* args_json_utf8,
        char*       out_result_utf8,
        size_t      capacity,
        size_t*     out_len);
    nm_status_t (NM_CALL *ruleset_register_native)(
        uint32_t                             ruleset_id,
        const nm_native_ruleset_callbacks_t* callbacks,
        void*                                user_data,
        uint64_t*                            out_handle);
    nm_status_t (NM_CALL *ruleset_unregister_native)(uint64_t handle);
    nm_status_t (NM_CALL *ui_register_custom_control_kind)(
        const char*                             kind_name_utf8,
        const nm_custom_ui_control_callbacks_t* callbacks,
        void*                                   user_data,
        uint64_t*                               out_handle);
    nm_status_t (NM_CALL *ui_unregister_custom_control_kind)(uint64_t handle);

    /* ABI 0.6.0: Phase 5 — U32 Stack Wire/Format/Override, Compact 6-Socket Polish & Live World VFX (6; slots 139..144) */
    nm_status_t (NM_CALL *stack_set_u32_wire_enabled)(int32_t enabled);
    nm_status_t (NM_CALL *stack_set_format_millions_enabled)(int32_t enabled);
    nm_status_t (NM_CALL *stack_set_entity_override)(
        uint32_t entity_id,
        uint32_t stack_size);
    nm_status_t (NM_CALL *ui_set_compact_sockets_enabled)(int32_t enabled);
    nm_status_t (NM_CALL *world_play_effect)(
        uint32_t    target_entity_id,
        const char* effect_path_utf8);
    nm_status_t (NM_CALL *world_create_client_object_ex)(
        const char* metadata_utf8,
        float       x,
        float       y,
        float       z,
        float       rotation_rad,
        float       scale,
        uint64_t*   out_handle);

    /* ABI 0.7.0: WorldItem Allocation, Life Pools & Player Quest Flags (5; slots 145..149) */
    nm_status_t (NM_CALL *world_get_player_allocation_key)(
        uint32_t  entity_id,
        uint32_t* out_key);
    nm_status_t (NM_CALL *world_get_world_item_allocation)(
        uint32_t                    entity_id,
        nm_world_item_allocation_t* out_alloc);
    nm_status_t (NM_CALL *world_get_entity_life_pools)(
        uint32_t         entity_id,
        nm_life_pools_t* out_pools);
    nm_status_t (NM_CALL *world_has_player_quest_flag)(
        uint32_t entity_id,
        uint32_t flag_id,
        int32_t  is_league_flag,
        int32_t* out_has_flag);
    nm_status_t (NM_CALL *world_list_player_quest_flags)(
        uint32_t  entity_id,
        int32_t   is_league_flag,
        uint32_t* out_flag_ids,
        uint32_t  capacity,
        uint32_t* out_count,
        uint32_t* out_total);

    /* ABI 0.8.0: Generic Dear ImGui + ImPlot Overlay, Log Ring & Playtest Control (12; slots 150..161) */
    nm_status_t (NM_CALL *overlay_get_state)(nm_overlay_state_t* out_state);
    nm_status_t (NM_CALL *overlay_set_visible)(int32_t visible);
    nm_status_t (NM_CALL *overlay_set_config)(const nm_overlay_config_t* config);
    nm_status_t (NM_CALL *overlay_submit_frame)(
        const uint8_t* cmd_bytes,
        uint32_t       cmd_len,
        uint64_t       frame_seq);
    nm_status_t (NM_CALL *overlay_poll_events)(
        uint8_t*  out_bytes,
        uint32_t  capacity,
        uint32_t* out_len);
    nm_status_t (NM_CALL *overlay_upload_texture)(
        uint32_t       texture_id,
        uint32_t       width,
        uint32_t       height,
        const uint8_t* rgba_pixels);
    nm_status_t (NM_CALL *overlay_destroy_texture)(uint32_t texture_id);
    nm_status_t (NM_CALL *overlay_request_screenshot)(
        int32_t   include_overlay,
        uint64_t* out_request_id);
    nm_status_t (NM_CALL *overlay_read_screenshot)(
        uint64_t  request_id,
        uint32_t* out_width,
        uint32_t* out_height,
        uint8_t*  out_rgba,
        uint32_t  capacity,
        uint32_t* out_len);
    nm_status_t (NM_CALL *overlay_read_logs)(
        uint64_t  since_seq,
        char*     out_utf8,
        uint32_t  capacity,
        uint32_t* out_len,
        uint64_t* out_next_seq);
    nm_status_t (NM_CALL *overlay_set_window_mode)(
        int32_t mode,
        int32_t width,
        int32_t height);
    nm_status_t (NM_CALL *overlay_send_input)(
        uint32_t kind,
        uint32_t code,
        int32_t  x,
        int32_t  y,
        int32_t  delta);

    /* ABI 0.9.0 Stage 1: UI Completeness (14; slots 162..175) */
    nm_status_t (NM_CALL *ui_picture_set_texture_ex)(
        void*       picture_control,
        const char* texture_path_utf8,
        int32_t     resize_to_image);
    nm_status_t (NM_CALL *ui_scrollable_set_range)(
        void* ctrl,
        float min_offset,
        float max_offset);
    nm_status_t (NM_CALL *ui_scrollable_update_bounds)(void* ctrl);
    nm_status_t (NM_CALL *ui_tab_container_add_tab_ex)(
        void*       ctrl,
        const char* label_utf8,
        const char* icon_path_utf8,
        uint32_t    style,
        int32_t     hidden,
        void**      out_page);
    nm_status_t (NM_CALL *ui_tab_container_clear_tabs)(void* ctrl);
    nm_status_t (NM_CALL *ui_combobox_get_selected_text)(
        void*   ctrl,
        char*   out_utf8,
        size_t  capacity,
        size_t* out_len);
    nm_status_t (NM_CALL *ui_set_auto_width)(
        void*   ctrl,
        int32_t enabled);
    nm_status_t (NM_CALL *ui_label_set_color)(
        void*    label_ctrl,
        uint32_t rgba);
    nm_status_t (NM_CALL *ui_get_text)(
        void*   ctrl,
        char*   out_utf8,
        size_t  capacity,
        size_t* out_len);
    nm_status_t (NM_CALL *ui_classify_control)(
        void*    ctrl,
        int32_t* out_kind);
    nm_status_t (NM_CALL *ui_add_child)(
        void*   parent_ctrl,
        void*   child_ctrl,
        int32_t index);
    nm_status_t (NM_CALL *ui_ingame_close_all_panels)(void);
    nm_status_t (NM_CALL *ui_split_window_show)(
        uint32_t inv_id,
        uint32_t item_id,
        uint32_t max_stack,
        uint16_t flags,
        uint16_t extra);
    nm_status_t (NM_CALL *ui_inventory_set_cosmetics)(int32_t cosmetics_tab);

    /* ABI 0.9.0 Stage 1: 3D Spatial Audio (3; slots 176..178) */
    nm_status_t (NM_CALL *audio_play_ogg_3d)(
        const char* virtual_or_disk_path_utf8,
        float       x,
        float       y,
        float       z,
        float       volume,
        float       min_distance,
        float       max_distance,
        int32_t     loop,
        int32_t*    out_handle);
    nm_status_t (NM_CALL *audio_set_channel_3d)(
        int32_t channel_handle,
        float   x,
        float   y,
        float   z,
        float   min_distance,
        float   max_distance);
    nm_status_t (NM_CALL *audio_set_listener_3d)(
        float pos_x, float pos_y, float pos_z,
        float fwd_x, float fwd_y, float fwd_z,
        float up_x,  float up_y,  float up_z);

    /* ABI 0.9.0 Stage 1: Inventory, Stash & Enriched Item Snapshot (6; slots 179..184) */
    nm_status_t (NM_CALL *inv_get_info)(
        uint32_t             inv_id,
        nm_inventory_info_t* out_info);
    nm_status_t (NM_CALL *inv_list_items)(
        uint32_t            inv_id,
        nm_item_snapshot_t* out_buf,
        uint32_t            capacity,
        uint32_t*           out_count,
        uint32_t*           out_total);
    nm_status_t (NM_CALL *item_get_extra)(
        void*            item_entity,
        nm_item_extra_t* out_extra);
    nm_status_t (NM_CALL *stash_list_tabs)(
        uint32_t             stash_mode,
        nm_stash_tab_info_t* out_buf,
        uint32_t             capacity,
        uint32_t*            out_count,
        uint32_t*            out_total);
    nm_status_t (NM_CALL *stash_select_tab)(
        uint32_t stash_mode,
        uint32_t tab_index);
    nm_status_t (NM_CALL *stash_get_affinities)(
        uint32_t              stash_mode,
        nm_affinity_target_t* out_buf,
        uint32_t              capacity,
        uint32_t*             out_count,
        uint32_t*             out_total);

    /* ABI 0.9.0 Stage 1: Enriched WorldEntity, WorldLabel & Entity Lifecycle (3; slots 185..187) */
    nm_status_t (NM_CALL *world_get_entity_extra)(
        uint32_t                 entity_id,
        nm_world_entity_extra_t* out_extra);
    nm_status_t (NM_CALL *world_get_label_state)(nm_world_label_state_t* out_state);
    nm_status_t (NM_CALL *world_set_entity_lifecycle_callback)(
        nm_entity_lifecycle_callback_t cb,
        void*                          user_data);

    /* ABI 0.9.0 Stage 1: Extended Screens Panels & Local Chat (#14) (2; slots 188..189) */
    nm_status_t (NM_CALL *screens_get_panel_handles)(nm_screens_panels_ex_t* out_panels);
    nm_status_t (NM_CALL *chat_add_local)(
        const char* sender_utf8,
        const char* text_utf8,
        uint32_t    argb_color);

    /* ABI 0.9.0 Stage 1: Extended Camera & Overrides (2; slots 190..191) */
    nm_status_t (NM_CALL *camera_get_state_ex)(nm_camera_state_ex_t* out_state);
    nm_status_t (NM_CALL *camera_set_overrides)(const nm_camera_override_t* overrides);

    /* ABI 0.9.0 Stage 1: Extended Item Filter (4; slots 192..195) */
    nm_status_t (NM_CALL *filter_list_installed)(
        nm_item_filter_entry_t* out_buf,
        uint32_t                capacity,
        uint32_t*               out_count,
        uint32_t*               out_total);
    nm_status_t (NM_CALL *filter_select)(
        const char* name_or_path_utf8,
        uint32_t    filter_kind);
    nm_status_t (NM_CALL *filter_parse_and_evaluate)(
        const char*              filter_text_utf8,
        uint32_t                 entity_id,
        nm_item_filter_result_t* out_result,
        char*                    out_custom_sound_utf8,
        size_t                   sound_capacity,
        size_t*                  out_sound_len);
    nm_status_t (NM_CALL *filter_get_world_item_custom_sound)(
        uint32_t entity_id,
        char*    out_utf8,
        size_t   capacity,
        size_t*  out_len);

    /* ABI 0.9.0 Stage 1: Live Stats Callback, GEAL Builtins & Address Library Lookup (5; slots 196..200) */
    nm_status_t (NM_CALL *stats_set_changed_callback)(
        nm_stat_changed_callback_t cb,
        void*                      user_data);
    nm_status_t (NM_CALL *geal_get_stock_builtin_count)(uint32_t* out_count);
    nm_status_t (NM_CALL *geal_get_stock_builtin_at)(
        uint32_t index,
        char*    out_name_utf8,
        size_t   capacity,
        size_t*  out_len);
    nm_status_t (NM_CALL *lookup_offset)(
        const char* name,
        uint32_t*   out_offset);
    nm_status_t (NM_CALL *lookup_constant)(
        const char* name,
        int64_t*    out_int,
        char*       out_str_utf8,
        size_t      capacity,
        size_t*     out_len,
        int32_t*    out_is_string);

    /* ABI 0.9.0 Stage 2 Batch 1: Deep Item Inspection (3; slots 201..203) */
    nm_status_t (NM_CALL *item_get_details)(
        void*              item_entity,
        nm_item_details_t* out_details);
    nm_status_t (NM_CALL *item_list_mods)(
        void*          item_entity,
        uint32_t       mod_kind_mask,
        nm_item_mod_t* out_buf,
        uint32_t       capacity,
        uint32_t*      out_count,
        uint32_t*      out_total);
    nm_status_t (NM_CALL *item_get_sockets)(
        void*              item_entity,
        nm_item_sockets_t* out_sockets);

    /* ABI 0.9.0 Stage 2 Batch 2: Active Buffs / Debuffs / Flasks (2; slots 204..205) */
    nm_status_t (NM_CALL *world_list_entity_buffs)(
        uint32_t        entity_id,
        nm_buff_info_t* out_buf,
        uint32_t        capacity,
        uint32_t*       out_count,
        uint32_t*       out_total);
    nm_status_t (NM_CALL *world_set_buff_callback)(
        nm_buff_event_callback_t cb,
        void*                    user_data);

    /* ABI 0.9.0 Stage 2 Batch 3: Player Identity, Lifecycle & Actor/Skills (5; slots 206..210) */
    nm_status_t (NM_CALL *world_get_player_identity)(
        uint32_t              entity_id,
        nm_player_identity_t* out_identity);
    nm_status_t (NM_CALL *world_set_player_lifecycle_callback)(
        nm_player_lifecycle_callback_t cb,
        void*                          user_data);
    nm_status_t (NM_CALL *world_get_actor_state)(
        uint32_t          entity_id,
        nm_actor_state_t* out_state);
    nm_status_t (NM_CALL *world_list_actor_skills)(
        uint32_t          entity_id,
        nm_actor_skill_t* out_buf,
        uint32_t          capacity,
        uint32_t*         out_count,
        uint32_t*         out_total);
    nm_status_t (NM_CALL *world_list_deployed_objects)(
        uint32_t              entity_id,
        nm_deployed_object_t* out_buf,
        uint32_t              capacity,
        uint32_t*             out_count,
        uint32_t*             out_total);

    /* ABI 0.9.0 Stage 2 Batch 4: Terrain/Minimap, Passive/Atlas Tree, Monster Mods & GroundEffect (9; slots 211..219) */
    nm_status_t (NM_CALL *world_get_terrain_info)(nm_terrain_info_t* out_info);
    nm_status_t (NM_CALL *world_read_terrain_walkability)(
        uint32_t  layer,
        uint8_t*  out_buf,
        uint32_t  capacity,
        uint32_t* out_len);
    nm_status_t (NM_CALL *world_get_terrain_height)(
        float   coord_x,
        float   coord_y,
        int32_t is_grid_coords,
        float*  out_height);
    nm_status_t (NM_CALL *world_list_minimap_icons)(
        nm_minimap_icon_t* out_buf,
        uint32_t           capacity,
        uint32_t*          out_count,
        uint32_t*          out_total);
    nm_status_t (NM_CALL *passive_get_tree_state)(
        int32_t                  is_atlas,
        nm_passive_tree_state_t* out_state);
    nm_status_t (NM_CALL *passive_list_allocated)(
        int32_t   is_atlas,
        int32_t   include_clusters,
        uint16_t* out_node_ids,
        uint32_t  capacity,
        uint32_t* out_count,
        uint32_t* out_total);
    nm_status_t (NM_CALL *passive_set_search_text)(
        int32_t     is_atlas,
        const char* query_utf8);
    nm_status_t (NM_CALL *world_list_monster_mods)(
        uint32_t       entity_id,
        uint32_t       mod_kind_mask,
        nm_item_mod_t* out_buf,
        uint32_t       capacity,
        uint32_t*      out_count,
        uint32_t*      out_total);
    nm_status_t (NM_CALL *world_get_ground_effect)(
        uint32_t            entity_id,
        nm_ground_effect_t* out_effect);

    /* ABI 0.9.0 Stage 2 Batch 5: Missing InGameUI P2 Panels & Read-Only Stock Packet Observer (3; slots 220..222) */
    nm_status_t (NM_CALL *screens_get_p2_panels)(nm_screens_panels_p2_t* out_panels);
    nm_status_t (NM_CALL *net_register_packet_observer)(
        uint32_t                      flags_mask,
        nm_packet_observer_callback_t cb,
        void*                         user_data,
        uint64_t*                     out_token);
    nm_status_t (NM_CALL *net_unregister_packet_observer)(uint64_t token);

    /* ABI 0.9.0: Game data decompression (1; slot 223) */
    nm_status_t (NM_CALL *files_oodle_decompress)(
        const uint8_t* compressed,
        size_t         compressed_len,
        uint8_t*       out_raw,
        size_t         raw_len);

    /* ABI 0.10.0: action services, slots 224..232 */
    nm_status_t (NM_CALL *action_register_alias)(const char* new_action_id, const char* base_action_id, uint32_t mode, uint64_t* out_handle);
    nm_status_t (NM_CALL *action_unregister)(uint64_t handle);
    nm_status_t (NM_CALL *action_query_hash)(const char* action_id, uint16_t* out_hash16, uint8_t* out_is_registered);
    nm_status_t (NM_CALL *action_list_registered)(uint16_t* out_hashes, uint32_t capacity, uint32_t* out_count);
    nm_status_t (NM_CALL *action_subscribe_adapter)(const char* action_id, nm_action_lifecycle_cb_t cb, void* user_ctx, uint64_t* out_handle);
    nm_status_t (NM_CALL *action_set_projectile_policy)(const char* skill_or_action_id, const nm_projectile_policy_t* policy, uint64_t* out_handle);
    nm_status_t (NM_CALL *action_set_animation_override)(const char* skill_or_action_id, const nm_animation_override_t* override_cfg, uint64_t* out_handle);
    nm_status_t (NM_CALL *action_clear_override)(uint64_t handle);
    nm_status_t (NM_CALL *action_get_diagnostics)(nm_action_diagnostics_t* out_diag);

    /* ABI 0.11.0: live effects, shader diagnostics, bone world position (7; slots 233..239) */
    nm_status_t (NM_CALL *world_play_effect_ex)(
        const char*                  effect_path_utf8,
        const nm_effect_placement_t* placement,
        nm_effect_handle_t*          out_handle);
    nm_status_t (NM_CALL *world_effect_set_transform)(
        nm_effect_handle_t handle,
        float              x,
        float              y,
        float              z,
        float              rotation_rad,
        float              scale);
    nm_status_t (NM_CALL *world_effect_set_param)(
        nm_effect_handle_t handle,
        const char*        name_utf8,
        float              x,
        float              y,
        float              z,
        float              w);
    nm_status_t (NM_CALL *world_effect_stop)(
        nm_effect_handle_t handle,
        uint8_t            let_particles_finish);
    nm_status_t (NM_CALL *world_preload_effect)(const char* effect_path_utf8);
    nm_status_t (NM_CALL *set_shader_diag_callback)(
        nm_shader_diag_callback_t cb,
        void*                     user_data);
    nm_status_t (NM_CALL *world_get_bone_world_position)(
        uint32_t    entity_id,
        const char* bone_name_utf8,
        float*      out_x,
        float*      out_y,
        float*      out_z);

    /* ABI 0.12.0: full asset hot-reload (1; slot 240) */
    nm_status_t (NM_CALL *files_hot_reload_all)(void);
} nm_abi_table_t;

/* ABI 0.12.0 exports */
/* Invokes the client's dormant reload-everything routine (files.hot_reload_all 0x1011270) under
 * the exception wall after verifying symbol prologues. Must be called on the main game thread. */
NM_API nm_status_t NM_CALL nm_files_hot_reload_all(void);

/* ABI 0.11.0 exports */
/* Accepts .ao paths only. Every other extension, including .epk, returns NM_ERR_INVALID_ARG. */
NM_API nm_status_t NM_CALL nm_world_play_effect_ex(
    const char*                  effect_path_utf8,
    const nm_effect_placement_t* placement,
    nm_effect_handle_t*          out_handle);
NM_API nm_status_t NM_CALL nm_world_effect_set_transform(
    nm_effect_handle_t handle,
    float              x,
    float              y,
    float              z,
    float              rotation_rad,
    float              scale);
NM_API nm_status_t NM_CALL nm_world_effect_set_param(
    nm_effect_handle_t handle,
    const char*        name_utf8,
    float              x,
    float              y,
    float              z,
    float              w);
NM_API nm_status_t NM_CALL nm_world_effect_stop(
    nm_effect_handle_t handle,
    uint8_t            let_particles_finish);
/* Accepts .ao paths only. Every other extension, including .epk, returns NM_ERR_INVALID_ARG. */
NM_API nm_status_t NM_CALL nm_world_preload_effect(const char* effect_path_utf8);
NM_API nm_status_t NM_CALL nm_set_shader_diag_callback(
    nm_shader_diag_callback_t cb,
    void*                     user_data);
NM_API nm_status_t NM_CALL nm_world_get_bone_world_position(
    uint32_t    entity_id,
    const char* bone_name_utf8,
    float*      out_x,
    float*      out_y,
    float*      out_z);

NM_API nm_status_t NM_CALL nm_action_register_alias(const char* new_action_id, const char* base_action_id, uint32_t mode, uint64_t* out_handle);
NM_API nm_status_t NM_CALL nm_action_unregister(uint64_t handle);
NM_API nm_status_t NM_CALL nm_action_query_hash(const char* action_id, uint16_t* out_hash16, uint8_t* out_is_registered);
NM_API nm_status_t NM_CALL nm_action_list_registered(uint16_t* out_hashes, uint32_t capacity, uint32_t* out_count);
NM_API nm_status_t NM_CALL nm_action_subscribe_adapter(const char* action_id, nm_action_lifecycle_cb_t cb, void* user_ctx, uint64_t* out_handle);
NM_API nm_status_t NM_CALL nm_action_set_projectile_policy(const char* skill_or_action_id, const nm_projectile_policy_t* policy, uint64_t* out_handle);
NM_API nm_status_t NM_CALL nm_action_set_animation_override(const char* skill_or_action_id, const nm_animation_override_t* override_cfg, uint64_t* out_handle);
NM_API nm_status_t NM_CALL nm_action_clear_override(uint64_t handle);
NM_API nm_status_t NM_CALL nm_action_get_diagnostics(nm_action_diagnostics_t* out_diag);
/* Drains the local player's action events. Polling turns recording on; call it once per frame. A call with
 * capacity 0 turns it off, clears the buffer and reports whether the hooks are installed
 * (NM_ERR_SYMBOL_UNVERIFIED if not). out_dropped counts events overwritten since recording started.
 * Poll on the game thread. A capacity-zero stop only clears synchronized state and is safe during
 * teardown on any thread. Both output counters are required. Hosts resolve this export by name. */
NM_API nm_status_t NM_CALL nm_player_poll_action_events(
    nm_action_event_t* out_events,
    uint32_t           capacity,
    uint32_t*          out_count,
    uint64_t*          out_dropped);
NM_API nm_status_t NM_CALL nm_test_dispatch_action_lifecycle(const char* action_id, uint32_t phase);
NM_API nm_status_t NM_CALL nm_test_eval_projectile_policy(const char* id, uint32_t row_count, nm_projectile_policy_t* out_policy);
NM_API nm_status_t NM_CALL nm_test_eval_animation_override(const char* id, nm_animation_override_t* out_selection);

/* Exported C ABI functions. */
NM_API nm_status_t NM_CALL nm_get_abi_table(const nm_abi_table_t** out_table);
NM_API nm_status_t NM_CALL nm_get_host_info(nm_host_info_t* out_info);
NM_API nm_status_t NM_CALL nm_lookup_symbol(const char* name, nm_symbol_info_t* out_symbol);
NM_API nm_status_t NM_CALL nm_get_symbol_at(uint32_t index, nm_symbol_info_t* out_symbol);
NM_API nm_status_t NM_CALL nm_verify_bytes(uint64_t address, const char* expected_bytes_hex);
/* Reads length bytes at address as they were before any installed inline hook patched them
 * (live bytes elsewhere). Export only, not an ABI table slot: hosts resolve it by name and fall
 * back to a live read when it is missing. */
NM_API nm_status_t NM_CALL nm_read_original_code(uint64_t address, void* buffer, size_t length);

/* One run of code bytes for nm_patch_code: length bytes (1 to 16) at address, expected there now, and their replacement. */
typedef struct nm_code_patch_t {
    uint64_t       address;
    const uint8_t* expected;
    const uint8_t* bytes;
    uint32_t       length;
} nm_code_patch_t;

/* Replaces code bytes in place, all count patches (1 to 32) or none, with the process's other threads suspended, so no
 * thread runs a mix of old and new bytes. Replace whole instructions; a call may only be the last one of a range, because
 * return addresses are not checked. NM_ERR_NOT_SUPPORTED_ON_PLATFORM, whatever the arguments, where threads are not
 * suspended (Wine/Proton, and builds for other systems than Windows).
 * NM_ERR_BYTE_MISMATCH when any expected bytes are not there; NM_ERR_ALLOC_FAILED for what can pass: the pages cannot be
 * made or kept writable, the threads cannot be suspended or their registers read, one stands inside a patched range, or
 * memory runs out. Callable from any thread, also after nm_shutdown. Export only, not an ABI table slot: hosts resolve it
 * by name. */
NM_API nm_status_t NM_CALL nm_patch_code(const nm_code_patch_t* patches, uint32_t count);

/* Raw hooks: *out_trampoline / *out_original_fn is written before the detour becomes reachable, because a game thread
 * can enter the detour as soon as it is linked, before this call returns. Pass the exact storage your detour reads the
 * original from (e.g. a global), not a local you copy afterwards. The slot is written only on success. */
NM_API nm_status_t NM_CALL nm_install_inline_hook(
    const char*       symbol_name,
    void*             detour_fn,
    void**            out_trampoline,
    nm_hook_handle_t* out_handle);
NM_API nm_status_t NM_CALL nm_install_inline_hook_at(
    uint64_t          address,
    const char*       expected_bytes_hex,
    void*             detour_fn,
    void**            out_trampoline,
    nm_hook_handle_t* out_handle);
NM_API nm_status_t NM_CALL nm_install_vtable_hook(
    void*             vtable_address,
    uint32_t          slot_index,
    void*             detour_fn,
    void**            out_original_fn,
    nm_hook_handle_t* out_handle);
NM_API nm_status_t NM_CALL nm_install_inline_chain_hook(
    uint64_t                  address,
    const char*               expected_bytes_hex,
    int32_t                   phase,
    int32_t                   priority,
    nm_hook_chain_callback_t  cb,
    void*                     user_data,
    nm_hook_handle_t*         out_handle);
NM_API nm_status_t NM_CALL nm_install_inline_chain_hook_sym(
    const char*               symbol_name,
    int32_t                   phase,
    int32_t                   priority,
    nm_hook_chain_callback_t  cb,
    void*                     user_data,
    nm_hook_handle_t*         out_handle);
NM_API nm_status_t NM_CALL nm_install_vtable_chain_hook(
    void*                     vtable_address,
    uint32_t                  slot_index,
    int32_t                   phase,
    int32_t                   priority,
    nm_hook_chain_callback_t  cb,
    void*                     user_data,
    nm_hook_handle_t*         out_handle);
NM_API nm_status_t NM_CALL nm_remove_hook(nm_hook_handle_t handle);

NM_API nm_status_t NM_CALL nm_register_frame_callback(
    nm_frame_callback_t cb,
    void*               user_data,
    uint64_t*           out_token);
NM_API nm_status_t NM_CALL nm_unregister_frame_callback(uint64_t token);
NM_API nm_status_t NM_CALL nm_enqueue_main_thread(nm_work_callback_t cb, void* user_data);
NM_API nm_status_t NM_CALL nm_drain_main_thread_queue(float delta_seconds, uint32_t max_items);

NM_API nm_status_t NM_CALL nm_call_guarded(
    nm_guarded_fn_t      fn,
    void*                context,
    int64_t*             out_result,
    nm_exception_info_t* out_exception);
NM_API nm_status_t NM_CALL nm_call_native_guarded(
    nm_native_call_desc_t* desc,
    nm_exception_info_t*   out_exception);

NM_API nm_status_t NM_CALL nm_game_alloc(
    size_t   size,
    size_t   alignment,
    uint16_t tag,
    void**   out_ptr);
NM_API nm_status_t NM_CALL nm_game_free(void* ptr, size_t alignment);

NM_API nm_status_t NM_CALL nm_register_file_overlay(
    nm_file_overlay_callback_t cb,
    nm_file_overlay_free_t     free_cb,
    void*                      user_data,
    uint64_t*                  out_token);
NM_API nm_status_t NM_CALL nm_unregister_file_overlay(uint64_t token);
NM_API nm_status_t NM_CALL nm_resolve_file_overlay(
    const char* virtual_path_utf8,
    uint8_t**   out_data,
    size_t*     out_size);
NM_API nm_status_t NM_CALL nm_register_file_overlay_dir(
    const char* root_dir_utf8,
    uint64_t*   out_token);
NM_API nm_status_t NM_CALL nm_unregister_file_overlay_dir(uint64_t token);
NM_API nm_status_t NM_CALL nm_has_file_overlay(
    const char* virtual_path_utf8,
    size_t*     out_size);
NM_API nm_status_t NM_CALL nm_free_file_overlay_buffer(uint8_t* data);
NM_API nm_status_t NM_CALL nm_set_file_overlay_known_paths(
    uint64_t           token,
    const char* const* paths_utf8,
    size_t             path_count);
NM_API nm_status_t NM_CALL nm_get_active_connection_token(uint64_t* out_token);
NM_API nm_status_t NM_CALL nm_files_read_stock(
    const char* virtual_path_utf8,
    uint8_t**   out_data,
    size_t*     out_size);
NM_API nm_status_t NM_CALL nm_files_invalidate(const char* virtual_path_utf8);

NM_API nm_status_t NM_CALL nm_audio_play_ogg(
    const char* virtual_or_disk_path_utf8,
    float       volume,
    int32_t     loop,
    int32_t*    out_handle);
NM_API nm_status_t NM_CALL nm_audio_play_event(
    const char* fmod_event_utf8,
    float       volume,
    int32_t*    out_handle);
NM_API nm_status_t NM_CALL nm_audio_stop(int32_t channel_handle);
NM_API nm_status_t NM_CALL nm_audio_set_volume(int32_t channel_handle, float volume);
NM_API nm_status_t NM_CALL nm_audio_is_playing(int32_t channel_handle, int32_t* out_playing);

NM_API nm_status_t NM_CALL nm_ui_get_root(void** out_root);
NM_API nm_status_t NM_CALL nm_ui_create_window(const char* virtual_path_utf8, void** out_control);
NM_API nm_status_t NM_CALL nm_ui_find_child(void* parent_control, const char* dot_path_utf8, void** out_child);
NM_API nm_status_t NM_CALL nm_ui_set_visible(void* control, int32_t visible);
NM_API nm_status_t NM_CALL nm_ui_set_text(void* control, const char* text_utf8, int32_t is_button);
NM_API nm_status_t NM_CALL nm_ui_subscribe_click(
    void*                  button_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token);
NM_API nm_status_t NM_CALL nm_ui_create_window_into(
    void*       parent_control,
    const char* virtual_path_utf8,
    void**      out_control);
/* Mounts a .ui window with its top-level ids checked first. Export only (not an ABI table slot, so the ABI 0.9.0
 * layout stays unchanged): hosts resolve it by name and fall back to ui_create_window[_into], unchecked.
 * parent_control NULL = the captured UI root. root_ids_utf8 = the .ui's top-level control ids, '\n'-separated,
 * or NULL if unknown (then it mounts unchecked). If the parent already has one of those ids as a direct child,
 * Control::Load would delete every child of the parent, so nothing is loaded and NM_ERR_ALREADY_EXISTS is
 * returned (LECE's own window cached for this parent and path is returned as before). A fault while checking
 * gives NM_ERR_GAME_EXCEPTION (nothing loaded). */
NM_API nm_status_t NM_CALL nm_ui_create_window_with_ids(
    void*       parent_control,
    const char* virtual_path_utf8,
    const char* root_ids_utf8,
    void**      out_control);
NM_API nm_status_t NM_CALL nm_ui_get_rect(
    void*  control,
    float* out_x,
    float* out_y,
    float* out_w,
    float* out_h);
NM_API nm_status_t NM_CALL nm_ui_set_position(void* control, float x, float y);
NM_API nm_status_t NM_CALL nm_ui_set_size(void* control, float w, float h);
NM_API nm_status_t NM_CALL nm_ui_set_enabled(void* control, int32_t enabled);
NM_API nm_status_t NM_CALL nm_ui_get_enabled(void* control, int32_t* out_enabled);
NM_API nm_status_t NM_CALL nm_ui_remove_child(void* parent_control, void* child_control);
NM_API nm_status_t NM_CALL nm_ui_destroy_control(void* control);
NM_API nm_status_t NM_CALL nm_ui_textbox_get_text(
    void*   textbox_control,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_length);
NM_API nm_status_t NM_CALL nm_ui_textbox_set_text(void* textbox_control, const char* text_utf8);
NM_API nm_status_t NM_CALL nm_ui_textbox_subscribe_changed(
    void*                  textbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token);
NM_API nm_status_t NM_CALL nm_ui_textbox_subscribe_submitted(
    void*                  textbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token);
NM_API nm_status_t NM_CALL nm_ui_checkbox_get_checked(void* checkbox_control, int32_t* out_checked);
NM_API nm_status_t NM_CALL nm_ui_checkbox_set_checked(void* checkbox_control, int32_t checked);
NM_API nm_status_t NM_CALL nm_ui_checkbox_subscribe_changed(
    void*                  checkbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token);
NM_API nm_status_t NM_CALL nm_ui_unsubscribe(uint64_t token);
NM_API nm_status_t NM_CALL nm_clipboard_get_text(
    char*   out_utf8,
    size_t  capacity,
    size_t* out_length);
NM_API nm_status_t NM_CALL nm_clipboard_set_text(const char* text_utf8);

NM_API nm_status_t NM_CALL nm_register_ruleset_handler(
    uint32_t                 ruleset_id,
    nm_ruleset_rx_callback_t cb,
    void*                    user_data,
    uint64_t*                out_token);
NM_API nm_status_t NM_CALL nm_unregister_ruleset_handler(uint64_t token);
NM_API nm_status_t NM_CALL nm_send_ruleset_packet(
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length);
NM_API nm_status_t NM_CALL nm_register_chat_channel_handler(
    nm_chat_rx_callback_t cb,
    void*                 user_data,
    uint64_t*             out_token);
NM_API nm_status_t NM_CALL nm_unregister_chat_channel_handler(uint64_t token);
NM_API nm_status_t NM_CALL nm_send_chat_line(const char* text_utf8);
NM_API nm_status_t NM_CALL nm_send_raw_packet(
    uint16_t       opcode,
    const uint8_t* payload,
    uint32_t       length);
NM_API nm_status_t NM_CALL nm_register_opcode_handler_group(
    uint16_t             min_opcode,
    uint16_t             max_opcode,
    nm_opcode_handler_t  cb,
    void*                user_data,
    uint64_t*            out_token);
NM_API nm_status_t NM_CALL nm_unregister_opcode_handler_group(uint64_t token);
NM_API nm_status_t NM_CALL nm_stream_read(
    void*    stream_handle,
    void*    dst,
    uint64_t length);

/* Inbound dispatch & lifecycle helpers (used by internal hooks and host-side tests). */
NM_API nm_status_t NM_CALL nm_dispatch_ruleset_rx(
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length);
NM_API int32_t     NM_CALL nm_dispatch_chat_rx(
    const char* sender_utf8,
    const char* text_utf8);
NM_API nm_status_t NM_CALL nm_dispatch_opcode_rx(
    uint16_t       opcode,
    const uint8_t* payload,
    uint32_t       length,
    int32_t*       out_handled);
NM_API nm_status_t NM_CALL nm_set_packet_tx_override(
    nm_packet_tx_override_t tx_fn,
    void*                   user_data);

/* ABI 0.3.0 exported functions: Stock-tree UI traversal, Screens, Input, Hover & Pre-Game. */
NM_API nm_status_t NM_CALL nm_ui_get_active_root(void** out_root);
NM_API nm_status_t NM_CALL nm_ui_get_child_count(void* parent_control, uint32_t* out_count);
NM_API nm_status_t NM_CALL nm_ui_get_child_at(void* parent_control, uint32_t index, void** out_child);
NM_API nm_status_t NM_CALL nm_ui_get_vtable(void* control, uint64_t* out_vtable);
NM_API nm_status_t NM_CALL nm_ui_get_control_tag(void* control, uint16_t* out_tag);
NM_API nm_status_t NM_CALL nm_ui_get_control_id(
    void*   control,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_length);
NM_API nm_status_t NM_CALL nm_ui_get_control_parent(void* control, void** out_parent);
NM_API nm_status_t NM_CALL nm_ui_is_visible(void* control, int32_t* out_visible);
NM_API nm_status_t NM_CALL nm_ui_set_width(void* control, float width);
NM_API nm_status_t NM_CALL nm_ui_set_height(void* control, float height);
NM_API nm_status_t NM_CALL nm_ui_create_checkbox_child(
    void*       parent_control,
    const char* caption_utf8,
    void**      out_checkbox);
NM_API nm_status_t NM_CALL nm_ui_create_stack_layout(
    void*   parent_control,
    int32_t vertical,
    void**  out_layout);
NM_API nm_status_t NM_CALL nm_ui_layout_update(void* control);
NM_API nm_status_t NM_CALL nm_ui_set_anchor(
    void*    control,
    uint32_t x_anchor,
    float    x_offset,
    uint32_t y_anchor,
    float    y_offset);
NM_API nm_status_t NM_CALL nm_screens_get_state(nm_screens_state_t* out_state);
/* Optional export only. Both outputs describe the same frame. */
NM_API nm_status_t NM_CALL nm_screens_get_state_ex(nm_screens_state_t* out_state, nm_screens_extra_t* extra);
NM_API nm_status_t NM_CALL nm_screens_set_callback(
    nm_screen_event_callback_t cb,
    void*                      user_data);
NM_API nm_status_t NM_CALL nm_input_set_callback(
    nm_input_callback_t cb,
    void*               user_data);
NM_API nm_status_t NM_CALL nm_input_is_text_focused(int32_t* out_focused);
NM_API nm_status_t NM_CALL nm_hover_get_state(nm_hover_state_t* out_state);
NM_API nm_status_t NM_CALL nm_pregame_set_callbacks(
    nm_pregame_creating_callback_t on_creating,
    nm_pregame_created_callback_t  on_created,
    void*                          user_data);

/* ABI 0.3.0 deterministic dispatch helpers (used by internal hooks and host-side tests). */
NM_API void    NM_CALL nm_dispatch_screen_event(int32_t event_kind, void* primary_handle, uint64_t param0);
NM_API int32_t NM_CALL nm_dispatch_input_event(const nm_input_event_t* ev);
NM_API int32_t NM_CALL nm_dispatch_pregame_creating(
    const char* name_utf8,
    const char* league_utf8,
    const char* start_state_utf8,
    char*       out_start_state_utf8,
    size_t      out_capacity);
NM_API void    NM_CALL nm_dispatch_pregame_created(
    const char* name_utf8,
    const char* league_utf8,
    uint16_t    result_code);

/* ABI 0.4.0 exported functions: World, Stats, Area Lifecycle, Item Filter & Camera. */
NM_API nm_status_t NM_CALL nm_world_get_local_player(nm_world_entity_snapshot_t* out_entity);
NM_API nm_status_t NM_CALL nm_world_list_entities(
    const nm_world_entity_query_t* query,
    nm_world_entity_snapshot_t*    out_buf,
    uint32_t                       capacity,
    uint32_t*                      out_count,
    uint32_t*                      out_total);
NM_API nm_status_t NM_CALL nm_world_get_entity(
    uint32_t                    entity_id,
    nm_world_entity_snapshot_t* out_entity);
NM_API nm_status_t NM_CALL nm_world_create_client_object(
    const char* metadata_utf8,
    float       x,
    float       y,
    float       z,
    uint64_t*   out_handle);
NM_API nm_status_t NM_CALL nm_world_remove_client_object(uint64_t handle);

NM_API nm_status_t NM_CALL nm_stats_read_entity(
    uint32_t entity_id,
    int32_t  stat_id,
    int32_t* out_value);
NM_API nm_status_t NM_CALL nm_stats_set_local_entity(
    uint32_t entity_id,
    int32_t  stat_id,
    int32_t  value);
NM_API nm_status_t NM_CALL nm_stats_list_entity(
    uint32_t         entity_id,
    nm_stat_entry_t* out_buf,
    uint32_t         capacity,
    uint32_t*        out_count,
    uint32_t*        out_total);

NM_API nm_status_t NM_CALL nm_lifecycle_get_area_info(nm_area_info_t* out_info);
NM_API nm_status_t NM_CALL nm_lifecycle_set_area_callback(
    nm_area_event_callback_t cb,
    void*                    user_data);

NM_API nm_status_t NM_CALL nm_filter_get_state(nm_item_filter_state_t* out_state);
NM_API nm_status_t NM_CALL nm_filter_reload(void);
NM_API nm_status_t NM_CALL nm_filter_get_world_item_result(
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result);
NM_API nm_status_t NM_CALL nm_filter_evaluate_entity(
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result);
NM_API nm_status_t NM_CALL nm_filter_set_reload_callback(
    nm_filter_reload_callback_t cb,
    void*                       user_data);

NM_API nm_status_t NM_CALL nm_camera_get_state(nm_camera_state_t* out_state);
NM_API nm_status_t NM_CALL nm_camera_world_to_screen(
    float    wx,
    float    wy,
    float    wz,
    float*   out_sx,
    float*   out_sy,
    int32_t* out_in_front);
NM_API nm_status_t NM_CALL nm_camera_set_zoom_override(float zoom_override);

/* ABI 0.4.0 deterministic dispatch helpers (used by internal hooks and host-side tests). */
NM_API void NM_CALL nm_dispatch_area_event(int32_t event_kind, const nm_area_info_t* area_info);
NM_API void NM_CALL nm_dispatch_filter_reloaded(int32_t succeeded, const nm_item_filter_state_t* filter_state);

/* ABI 0.5.0 exported functions: Rich UI Controls, Tooltips, Stash Affinity & Native Extend Registries. */
NM_API nm_status_t NM_CALL nm_ui_create_control(
    int32_t     kind,
    void*       parent_control,
    const char* id_utf8,
    void**      out_control);
/* Dynamically creates a stock or registered .ui control by its g_uiControlFactoryMap type name (for example
 * "ImageButton", "FlowLayout", "CollapsableFrame", "Table", or a custom type registered via
 * nm_ui_register_custom_control_kind), assigns id_utf8 (when non-NULL/non-empty), and attaches it under
 * parent_control via ui.add_child. Export only, not an ABI table slot: hosts resolve it by name and treat a
 * missing export as unsupported (zero handle). type_name_utf8 must be non-empty, parent_control and out_control
 * must be non-NULL; otherwise NM_ERR_INVALID_ARG. On synthetic or non-Windows builds returns
 * NM_ERR_NOT_SUPPORTED_ON_PLATFORM. Returns NM_ERR_NOT_FOUND when no factory exists for the name and
 * NM_ERR_GAME_EXCEPTION when game code throws/faults. CheckBox uses the map factory path here; the dedicated
 * CheckBox child constructor used by ui_create_control is only used as a fallback if the map has no factory. */
NM_API nm_status_t NM_CALL nm_ui_create_control_by_name(
    void*       parent_control,
    const char* type_name_utf8,
    const char* id_utf8,
    void**      out_control);
/* Style color slots for nm_ui_set_control_color. Colors are packed 0xRRGGBBAA (SDK convention). */
typedef enum nm_ui_color_slot {
    NM_UI_COLOR_BACKGROUND = 0,
    NM_UI_COLOR_BORDER     = 1,
    NM_UI_COLOR_FOREGROUND = 2,
    NM_UI_COLOR_OUTLINE    = 3,
    NM_UI_COLOR_GLOW       = 4,
} nm_ui_color_slot_t;

/* Text alignment values for nm_ui_set_text_align (same values as .ui text_align and Label layout). */
typedef enum nm_ui_text_align {
    NM_UI_TEXT_ALIGN_TOP_LEFT      = 0,
    NM_UI_TEXT_ALIGN_TOP_CENTRE    = 1,
    NM_UI_TEXT_ALIGN_TOP_RIGHT     = 2,
    NM_UI_TEXT_ALIGN_MIDDLE_LEFT   = 3,
    NM_UI_TEXT_ALIGN_MIDDLE_CENTRE = 4,
    NM_UI_TEXT_ALIGN_MIDDLE_RIGHT  = 5,
    NM_UI_TEXT_ALIGN_BOTTOM_LEFT   = 6,
    NM_UI_TEXT_ALIGN_BOTTOM_CENTRE = 7,
    NM_UI_TEXT_ALIGN_BOTTOM_RIGHT  = 8,
} nm_ui_text_align_t;

/* Button state image slots for nm_ui_set_button_state_image. */
typedef enum nm_ui_button_image_state {
    NM_UI_BUTTON_IMAGE_NORMAL  = 0,
    NM_UI_BUTTON_IMAGE_HOVER   = 1,
    NM_UI_BUTTON_IMAGE_PRESSED = 2,
} nm_ui_button_image_state_t;

/* Applies a native UI font face and optional point size to a live control (Label/Button/TextBox/...). font_id_utf8
 * accepts "Fonts.<Font id>", "Fonts[\"Set\"].<Font id>" (including faces inherited from a parent <Props> scope), or a
 * bare font id from UISettings.xml (including custom nativeClient.uiFonts entries). font_size == 0 keeps the face's
 * default size. Passing font_id_utf8 NULL/"" with a non-zero font_size changes only the point size on a control whose
 * style already has a font. Export only, not an ABI table slot: hosts resolve it by name. Returns NM_ERR_NOT_FOUND when
 * the font id/set is unknown. */
NM_API nm_status_t NM_CALL nm_ui_set_font(
    void*       control,
    const char* font_id_utf8,
    uint32_t    font_size);
/* Sets a runtime style color on any live control through the same style-interface setters the .ui parser uses.
 * color_slot is an nm_ui_color_slot_t value; rgba is packed 0xRRGGBBAA (red in bits 31..24, alpha in 7..0).
 * Works on Frames, Labels, Buttons, TextBoxes, CheckBoxes, etc. Export only, not an ABI table slot. Returns
 * NM_ERR_INVALID_ARG when the control or slot is invalid; NM_ERR_NOT_SUPPORTED_ON_PLATFORM on non-Windows. */
NM_API nm_status_t NM_CALL nm_ui_set_control_color(
    void*    control,
    int32_t  color_slot,
    uint32_t rgba);

/* Measures UTF-8 text using the control's current native text style (font face, size, bold/italic, scale) and
 * returns the text's native layout width and height in 1600-high virtual UI units. Supports PoE rich-text markup.
 * Export only, not an ABI table slot. Allocates and releases a temporary slab Label on the game thread; call from
 * a UI event/key handler/frame callback. Returns NM_ERR_INVALID_ARG when no style can be measured. */
NM_API nm_status_t NM_CALL nm_ui_measure_text(
    void*   control,
    const char* text_utf8,
    float*  out_width,
    float*  out_height);

/* Sets runtime text alignment on a live native Label (same field/setter as the .ui text_align property):
 * 0 TopLeft, 1 TopCentre, 2 TopRight, 3 MiddleLeft, 4 MiddleCentre, 5 MiddleRight, 6 BottomLeft,
 * 7 BottomCentre, 8 BottomRight. Export only, not an ABI table slot. Returns NM_ERR_INVALID_ARG when the
 * control is not a Label or the value is out of range. */
NM_API nm_status_t NM_CALL nm_ui_set_text_align(
    void*   control,
    int32_t align);

/* Assigns normal/hover/pressed state art on a live Button/ImageButton from a virtual image path (same path rules
 * as the .ui normal_image/hover_image/pressed_image properties). Empty texture_path_utf8 clears the chosen state.
 * Export only, not an ABI table slot. Returns NM_ERR_INVALID_ARG when the control has no button image interface. */
NM_API nm_status_t NM_CALL nm_ui_set_button_state_image(
    void*       control,
    int32_t     state,
    const char* texture_path_utf8);
/* Sets or clears a control's runtime background nine-slice/background sprite through the same style image setter
 * the .ui `background` property uses. Empty texture_path_utf8 clears it. Export only, not an ABI table slot.
 * Returns NM_ERR_INVALID_ARG when the control has no background style interface; NM_ERR_SYMBOL_NOT_FOUND when the
 * runtime helper is unavailable. */
NM_API nm_status_t NM_CALL nm_ui_set_background_texture(
    void*       control,
    const char* texture_path_utf8);

/* Sets or clears the eight runtime border sprites (`border = [ "tl", "t", "tr", "l", "r", "bl", "b", "br" ]` in
 * .ui) of a control. count == 0 clears all; count == 1 repeats paths_utf8[0] for all eight slots; count == 8 assigns
 * each slot in the .ui border order. An empty/NULL path in a slot clears that slot. Export only, not an ABI table
 * slot. Returns NM_ERR_INVALID_ARG for an invalid control/count or missing path array. */
NM_API nm_status_t NM_CALL nm_ui_set_border_sprites(
    void*              control,
    const char* const* paths_utf8,
    uint32_t           count);

/* Sets runtime auto-size flags on a control's layout object (the .ui `auto_size = width, height` property).
 * Export only, not an ABI table slot. */
NM_API nm_status_t NM_CALL nm_ui_set_auto_size(
    void*   control,
    int32_t auto_width,
    int32_t auto_height);

/* Sets the empty-text placeholder of a live native TextBox (the .ui `empty_text` property). Empty text clears it.
 * Export only, not an ABI table slot. Returns NM_ERR_INVALID_ARG when the control has no TextBox text-input interface. */
NM_API nm_status_t NM_CALL nm_ui_textbox_set_empty_text(
    void*       textbox_control,
    const char* text_utf8);

NM_API nm_status_t NM_CALL nm_ui_picture_set_texture(
    void*       picture_control,
    const char* texture_path_utf8);
NM_API nm_status_t NM_CALL nm_ui_scrollable_get_scroll(
    void*  ctrl,
    float* out_offset,
    float* out_max);
NM_API nm_status_t NM_CALL nm_ui_scrollable_set_scroll(
    void* ctrl,
    float offset);
NM_API nm_status_t NM_CALL nm_ui_scrollable_get_content(
    void*  ctrl,
    void** out_content);
NM_API nm_status_t NM_CALL nm_ui_tab_container_get_count(
    void*     ctrl,
    uint32_t* out_count);
NM_API nm_status_t NM_CALL nm_ui_tab_container_get_active(
    void*    ctrl,
    int32_t* out_index);
NM_API nm_status_t NM_CALL nm_ui_tab_container_select(
    void*   ctrl,
    int32_t index);
NM_API nm_status_t NM_CALL nm_ui_tab_container_add_tab(
    void*       ctrl,
    const char* label_utf8,
    uint32_t    style,
    int32_t     hidden,
    void**      out_page);
NM_API nm_status_t NM_CALL nm_ui_tab_container_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub);
NM_API nm_status_t NM_CALL nm_ui_combobox_get_count(
    void*     ctrl,
    uint32_t* out_count);
NM_API nm_status_t NM_CALL nm_ui_combobox_get_selected(
    void*    ctrl,
    int32_t* out_index);
NM_API nm_status_t NM_CALL nm_ui_combobox_set_selected(
    void*   ctrl,
    int32_t index);
NM_API nm_status_t NM_CALL nm_ui_combobox_add_item(
    void*       ctrl,
    const char* text_utf8,
    int32_t     enabled,
    uint32_t    tag,
    uint32_t*   out_index);
NM_API nm_status_t NM_CALL nm_ui_combobox_clear(void* ctrl);
NM_API nm_status_t NM_CALL nm_ui_combobox_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub);
NM_API nm_status_t NM_CALL nm_ui_listbox_get_count(
    void*     ctrl,
    uint32_t* out_count);
NM_API nm_status_t NM_CALL nm_ui_listbox_get_selected(
    void*    ctrl,
    int32_t* out_index);
NM_API nm_status_t NM_CALL nm_ui_listbox_set_selected(
    void*   ctrl,
    int32_t index);
NM_API nm_status_t NM_CALL nm_ui_listbox_insert_item(
    void*    ctrl,
    uint32_t index,
    void*    child_control,
    uint64_t item_user_data);
NM_API nm_status_t NM_CALL nm_ui_listbox_clear(void* ctrl);
NM_API nm_status_t NM_CALL nm_ui_listbox_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub);

NM_API nm_status_t NM_CALL nm_tooltip_set_item_augment_callback(
    nm_tooltip_augment_callback_t cb,
    void*                         user_data);
NM_API nm_status_t NM_CALL nm_tooltip_add_item_section(
    void*       popup_control,
    const char* text_utf8,
    uint32_t    rgba,
    int32_t     add_separator);
/* Marks any currently displayed hovered item tooltip(s) (primary & comparison) dirty so PoE rebuilds
 * them on the next UI tick via BaseItemHover::vtable[32] -> ItemPopup::Rebuild. Export only (not an
 * ABI table slot so ABI 0.9.0 layout stays unchanged): hosts resolve by name and fall back to false. */
NM_API nm_status_t NM_CALL nm_tooltip_invalidate_hovered(uint32_t* out_invalidated_count);

NM_API nm_status_t NM_CALL nm_affinity_set_router_callback(
    nm_affinity_route_callback_t cb,
    void*                        user_data);

NM_API nm_status_t NM_CALL nm_geal_register_builtin(
    const char*                name_utf8,
    uint32_t                   min_args,
    uint32_t                   max_args,
    int32_t                    has_return,
    nm_geal_builtin_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_handle);
NM_API nm_status_t NM_CALL nm_geal_unregister_builtin(uint64_t handle);
NM_API nm_status_t NM_CALL nm_geal_invoke_function(
    uint32_t    entity_id,
    const char* script_or_fn_utf8,
    const char* args_json_utf8,
    char*       out_result_utf8,
    size_t      capacity,
    size_t*     out_len);
NM_API nm_status_t NM_CALL nm_ruleset_register_native(
    uint32_t                             ruleset_id,
    const nm_native_ruleset_callbacks_t* callbacks,
    void*                                user_data,
    uint64_t*                            out_handle);
NM_API nm_status_t NM_CALL nm_ruleset_unregister_native(uint64_t handle);
NM_API nm_status_t NM_CALL nm_ui_register_custom_control_kind(
    const char*                             kind_name_utf8,
    const nm_custom_ui_control_callbacks_t* callbacks,
    void*                                   user_data,
    uint64_t*                               out_handle);
NM_API nm_status_t NM_CALL nm_ui_unregister_custom_control_kind(uint64_t handle);

/* ABI 0.5.0 deterministic dispatch helpers (used by internal hooks and host-side tests). */
NM_API void    NM_CALL nm_dispatch_tooltip_augment(
    void*                     popup_control,
    const nm_item_snapshot_t* item,
    int32_t                   alt_held);
NM_API int32_t NM_CALL nm_dispatch_affinity_route(
    const nm_item_snapshot_t*   item,
    int32_t                     stash_kind,
    nm_affinity_route_result_t* out_result);

/* ABI 0.6.0 exported functions: U32 Stacks, Compact 6-Socket Polish & Live World VFX. */
NM_API nm_status_t NM_CALL nm_stack_set_u32_wire_enabled(int32_t enabled);
NM_API nm_status_t NM_CALL nm_stack_set_format_millions_enabled(int32_t enabled);
NM_API nm_status_t NM_CALL nm_stack_set_entity_override(
    uint32_t entity_id,
    uint32_t stack_size);
NM_API nm_status_t NM_CALL nm_ui_set_compact_sockets_enabled(int32_t enabled);
/* Accepts an .ot metadata path (extension optional), an .ao path, or a bare GEAL function name.
 * Every other extension, including .epk, returns NM_ERR_INVALID_ARG. */
NM_API nm_status_t NM_CALL nm_world_play_effect(
    uint32_t    target_entity_id,
    const char* effect_path_utf8);
NM_API nm_status_t NM_CALL nm_world_create_client_object_ex(
    const char* metadata_utf8,
    float       x,
    float       y,
    float       z,
    float       rotation_rad,
    float       scale,
    uint64_t*   out_handle);

/* ABI 0.7.0 exported functions: WorldItem Allocation, Life Pools & Player Quest Flags. */
NM_API nm_status_t NM_CALL nm_world_get_player_allocation_key(
    uint32_t  entity_id,
    uint32_t* out_key);
NM_API nm_status_t NM_CALL nm_world_get_world_item_allocation(
    uint32_t                    entity_id,
    nm_world_item_allocation_t* out_alloc);
NM_API nm_status_t NM_CALL nm_world_get_entity_life_pools(
    uint32_t         entity_id,
    nm_life_pools_t* out_pools);
NM_API nm_status_t NM_CALL nm_world_has_player_quest_flag(
    uint32_t entity_id,
    uint32_t flag_id,
    int32_t  is_league_flag,
    int32_t* out_has_flag);
NM_API nm_status_t NM_CALL nm_world_list_player_quest_flags(
    uint32_t  entity_id,
    int32_t   is_league_flag,
    uint32_t* out_flag_ids,
    uint32_t  capacity,
    uint32_t* out_count,
    uint32_t* out_total);

/* ABI 0.8.0 exported functions: Generic Dear ImGui + ImPlot Overlay, Log Ring & Playtest Control. */
NM_API nm_status_t NM_CALL nm_overlay_get_state(nm_overlay_state_t* out_state);
NM_API nm_status_t NM_CALL nm_overlay_set_visible(int32_t visible);
NM_API nm_status_t NM_CALL nm_overlay_set_config(const nm_overlay_config_t* config);
NM_API nm_status_t NM_CALL nm_overlay_submit_frame(
    const uint8_t* cmd_bytes,
    uint32_t       cmd_len,
    uint64_t       frame_seq);
NM_API nm_status_t NM_CALL nm_overlay_poll_events(
    uint8_t*  out_bytes,
    uint32_t  capacity,
    uint32_t* out_len);
NM_API nm_status_t NM_CALL nm_overlay_upload_texture(
    uint32_t       texture_id,
    uint32_t       width,
    uint32_t       height,
    const uint8_t* rgba_pixels);
NM_API nm_status_t NM_CALL nm_overlay_destroy_texture(uint32_t texture_id);
NM_API nm_status_t NM_CALL nm_overlay_request_screenshot(
    int32_t   include_overlay,
    uint64_t* out_request_id);
NM_API nm_status_t NM_CALL nm_overlay_read_screenshot(
    uint64_t  request_id,
    uint32_t* out_width,
    uint32_t* out_height,
    uint8_t*  out_rgba,
    uint32_t  capacity,
    uint32_t* out_len);
NM_API nm_status_t NM_CALL nm_overlay_read_logs(
    uint64_t  since_seq,
    char*     out_utf8,
    uint32_t  capacity,
    uint32_t* out_len,
    uint64_t* out_next_seq);
NM_API nm_status_t NM_CALL nm_overlay_set_window_mode(
    int32_t mode,
    int32_t width,
    int32_t height);
NM_API nm_status_t NM_CALL nm_overlay_send_input(
    uint32_t kind,
    uint32_t code,
    int32_t  x,
    int32_t  y,
    int32_t  delta);

/* ABI 0.9.0 exported functions: Stage 1 UI Completeness, 3D Audio, Inventory/Stash, World/Stats/GEAL & Local Chat. */
NM_API nm_status_t NM_CALL nm_ui_picture_set_texture_ex(
    void*       picture_control,
    const char* texture_path_utf8,
    int32_t     resize_to_image);
NM_API nm_status_t NM_CALL nm_ui_scrollable_set_range(
    void* ctrl,
    float min_offset,
    float max_offset);
NM_API nm_status_t NM_CALL nm_ui_scrollable_update_bounds(void* ctrl);
NM_API nm_status_t NM_CALL nm_ui_tab_container_add_tab_ex(
    void*       ctrl,
    const char* label_utf8,
    const char* icon_path_utf8,
    uint32_t    style,
    int32_t     hidden,
    void**      out_page);
NM_API nm_status_t NM_CALL nm_ui_tab_container_clear_tabs(void* ctrl);
NM_API nm_status_t NM_CALL nm_ui_combobox_get_selected_text(
    void*   ctrl,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_len);
/* Writes 1 to *out_open while the ComboBox's dropdown list is open, else 0 (field ui.combobox.is_open). ctrl must be a
 * live native ComboBox control. Export only, not an ABI table slot: hosts resolve it by name and treat a missing export
 * as "unknown". */
NM_API nm_status_t NM_CALL nm_ui_combobox_is_open(void* ctrl, int32_t* out_open);
/* Closes the ComboBox's open dropdown list the way a click elsewhere does: clears the UI focus when it is on the combo
 * box or inside it (the game then commits the highlighted item and closes, so selection events can fire before this
 * returns). Afterwards no control has the UI focus. Writes 1 to *out_closed when the list was open and is now closed,
 * else 0 (not open, or the focus is elsewhere). NM_ERR_INVALID_ARG when ctrl is not a ComboBox. Export only, not an ABI
 * table slot. */
NM_API nm_status_t NM_CALL nm_ui_combobox_close_dropdown(void* ctrl, int32_t* out_closed);
/* Reads the dropdown list height (field ui.combobox.drop_height, the .ui drop_height property; 1600-high virtual UI
 * units, game default 100). NM_ERR_INVALID_ARG when ctrl is not a ComboBox. Export only, not an ABI table slot. */
NM_API nm_status_t NM_CALL nm_ui_combobox_get_drop_height(void* ctrl, int32_t* out_height);
/* Sets the dropdown list height (height > 0) through the same setter the .ui parser uses for drop_height, which also
 * re-lays the combo box out. NM_ERR_INVALID_ARG when ctrl is not a ComboBox; NM_ERR_SYMBOL_UNVERIFIED when that setter
 * (items interface slot 1, no Address Library entry) does not start with the expected store. Export only, not an ABI
 * table slot. */
NM_API nm_status_t NM_CALL nm_ui_combobox_set_drop_height(void* ctrl, int32_t height);
NM_API nm_status_t NM_CALL nm_ui_set_auto_width(void* ctrl, int32_t enabled);
NM_API nm_status_t NM_CALL nm_ui_label_set_color(void* label_ctrl, uint32_t rgba);
NM_API nm_status_t NM_CALL nm_ui_get_text(
    void*   ctrl,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_len);
NM_API nm_status_t NM_CALL nm_ui_classify_control(void* ctrl, int32_t* out_kind);
NM_API nm_status_t NM_CALL nm_ui_add_child(void* parent_ctrl, void* child_ctrl, int32_t index);
NM_API nm_status_t NM_CALL nm_ui_ingame_close_all_panels(void);
NM_API nm_status_t NM_CALL nm_ui_split_window_show(
    uint32_t inv_id,
    uint32_t item_id,
    uint32_t max_stack,
    uint16_t flags,
    uint16_t extra);
NM_API nm_status_t NM_CALL nm_ui_inventory_set_cosmetics(int32_t cosmetics_tab);

NM_API nm_status_t NM_CALL nm_audio_play_ogg_3d(
    const char* virtual_or_disk_path_utf8,
    float       x,
    float       y,
    float       z,
    float       volume,
    float       min_distance,
    float       max_distance,
    int32_t     loop,
    int32_t*    out_handle);
NM_API nm_status_t NM_CALL nm_audio_set_channel_3d(
    int32_t channel_handle,
    float   x,
    float   y,
    float   z,
    float   min_distance,
    float   max_distance);
NM_API nm_status_t NM_CALL nm_audio_set_listener_3d(
    float pos_x, float pos_y, float pos_z,
    float fwd_x, float fwd_y, float fwd_z,
    float up_x,  float up_y,  float up_z);

NM_API nm_status_t NM_CALL nm_inv_get_info(uint32_t inv_id, nm_inventory_info_t* out_info);
NM_API nm_status_t NM_CALL nm_inv_list_items(
    uint32_t            inv_id,
    nm_item_snapshot_t* out_buf,
    uint32_t            capacity,
    uint32_t*           out_count,
    uint32_t*           out_total);
NM_API nm_status_t NM_CALL nm_item_get_extra(void* item_entity, nm_item_extra_t* out_extra);
NM_API nm_status_t NM_CALL nm_stash_list_tabs(
    uint32_t             stash_mode,
    nm_stash_tab_info_t* out_buf,
    uint32_t             capacity,
    uint32_t*            out_count,
    uint32_t*            out_total);
NM_API nm_status_t NM_CALL nm_stash_select_tab(uint32_t stash_mode, uint32_t tab_index);
NM_API nm_status_t NM_CALL nm_stash_get_affinities(
    uint32_t              stash_mode,
    nm_affinity_target_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total);

NM_API nm_status_t NM_CALL nm_world_get_entity_extra(
    uint32_t                 entity_id,
    nm_world_entity_extra_t* out_extra);
NM_API nm_status_t NM_CALL nm_world_get_label_state(nm_world_label_state_t* out_state);
NM_API nm_status_t NM_CALL nm_world_set_entity_lifecycle_callback(
    nm_entity_lifecycle_callback_t cb,
    void*                          user_data);

NM_API nm_status_t NM_CALL nm_screens_get_panel_handles(nm_screens_panels_ex_t* out_panels);
NM_API nm_status_t NM_CALL nm_chat_add_local(
    const char* sender_utf8,
    const char* text_utf8,
    uint32_t    argb_color);

NM_API nm_status_t NM_CALL nm_camera_get_state_ex(nm_camera_state_ex_t* out_state);
NM_API nm_status_t NM_CALL nm_camera_set_overrides(const nm_camera_override_t* overrides);

NM_API nm_status_t NM_CALL nm_filter_list_installed(
    nm_item_filter_entry_t* out_buf,
    uint32_t                capacity,
    uint32_t*               out_count,
    uint32_t*               out_total);
NM_API nm_status_t NM_CALL nm_filter_select(
    const char* name_or_path_utf8,
    uint32_t    filter_kind);
NM_API nm_status_t NM_CALL nm_filter_parse_and_evaluate(
    const char*              filter_text_utf8,
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result,
    char*                    out_custom_sound_utf8,
    size_t                   sound_capacity,
    size_t*                  out_sound_len);
NM_API nm_status_t NM_CALL nm_filter_get_world_item_custom_sound(
    uint32_t entity_id,
    char*    out_utf8,
    size_t   capacity,
    size_t*  out_len);

NM_API nm_status_t NM_CALL nm_stats_set_changed_callback(
    nm_stat_changed_callback_t cb,
    void*                      user_data);
NM_API nm_status_t NM_CALL nm_geal_get_stock_builtin_count(uint32_t* out_count);
NM_API nm_status_t NM_CALL nm_geal_get_stock_builtin_at(
    uint32_t index,
    char*    out_name_utf8,
    size_t   capacity,
    size_t*  out_len);
NM_API nm_status_t NM_CALL nm_lookup_offset(const char* name, uint32_t* out_offset);
NM_API nm_status_t NM_CALL nm_lookup_constant(
    const char* name,
    int64_t*    out_int,
    char*       out_str_utf8,
    size_t      capacity,
    size_t*     out_len,
    int32_t*    out_is_string);

/* Deterministic test dispatch helpers for ABI 0.9.0 callbacks. */
NM_API void NM_CALL nm_dispatch_entity_lifecycle(
    int32_t                           event_kind,
    uint32_t                          entity_id,
    const nm_world_entity_snapshot_t* snapshot);
NM_API void NM_CALL nm_dispatch_stat_changed(
    uint32_t entity_id,
    int32_t  stat_id,
    int32_t  new_value);

/* ABI 0.9.0 Stage 2 exported functions: Deep Item Inspection, Buffs, Player/Actor/Skills, Terrain/Passives/Mods & P2 Panels/Packets. */
NM_API nm_status_t NM_CALL nm_item_get_details(void* item_entity, nm_item_details_t* out_details);
NM_API nm_status_t NM_CALL nm_item_list_mods(
    void*          item_entity,
    uint32_t       mod_kind_mask,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total);
NM_API nm_status_t NM_CALL nm_item_get_sockets(void* item_entity, nm_item_sockets_t* out_sockets);

NM_API nm_status_t NM_CALL nm_world_list_entity_buffs(
    uint32_t        entity_id,
    nm_buff_info_t* out_buf,
    uint32_t        capacity,
    uint32_t*       out_count,
    uint32_t*       out_total);
NM_API nm_status_t NM_CALL nm_world_set_buff_callback(
    nm_buff_event_callback_t cb,
    void*                    user_data);

NM_API nm_status_t NM_CALL nm_world_get_player_identity(
    uint32_t              entity_id,
    nm_player_identity_t* out_identity);
NM_API nm_status_t NM_CALL nm_world_set_player_lifecycle_callback(
    nm_player_lifecycle_callback_t cb,
    void*                          user_data);
NM_API nm_status_t NM_CALL nm_world_get_actor_state(
    uint32_t          entity_id,
    nm_actor_state_t* out_state);
NM_API nm_status_t NM_CALL nm_world_list_actor_skills(
    uint32_t          entity_id,
    nm_actor_skill_t* out_buf,
    uint32_t          capacity,
    uint32_t*         out_count,
    uint32_t*         out_total);
NM_API nm_status_t NM_CALL nm_world_list_deployed_objects(
    uint32_t              entity_id,
    nm_deployed_object_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total);

NM_API nm_status_t NM_CALL nm_world_get_terrain_info(nm_terrain_info_t* out_info);
NM_API nm_status_t NM_CALL nm_world_read_terrain_walkability(
    uint32_t  layer,
    uint8_t*  out_buf,
    uint32_t  capacity,
    uint32_t* out_len);
NM_API nm_status_t NM_CALL nm_world_get_terrain_height(
    float   coord_x,
    float   coord_y,
    int32_t is_grid_coords,
    float*  out_height);
NM_API nm_status_t NM_CALL nm_world_list_minimap_icons(
    nm_minimap_icon_t* out_buf,
    uint32_t           capacity,
    uint32_t*          out_count,
    uint32_t*          out_total);
NM_API nm_status_t NM_CALL nm_passive_get_tree_state(
    int32_t                  is_atlas,
    nm_passive_tree_state_t* out_state);
NM_API nm_status_t NM_CALL nm_passive_list_allocated(
    int32_t   is_atlas,
    int32_t   include_clusters,
    uint16_t* out_node_ids,
    uint32_t  capacity,
    uint32_t* out_count,
    uint32_t* out_total);
NM_API nm_status_t NM_CALL nm_passive_set_search_text(
    int32_t     is_atlas,
    const char* query_utf8);
NM_API nm_status_t NM_CALL nm_world_list_monster_mods(
    uint32_t       entity_id,
    uint32_t       mod_kind_mask,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total);
NM_API nm_status_t NM_CALL nm_world_get_ground_effect(
    uint32_t            entity_id,
    nm_ground_effect_t* out_effect);

NM_API nm_status_t NM_CALL nm_screens_get_p2_panels(nm_screens_panels_p2_t* out_panels);
NM_API nm_status_t NM_CALL nm_net_register_packet_observer(
    uint32_t                      flags_mask,
    nm_packet_observer_callback_t cb,
    void*                         user_data,
    uint64_t*                     out_token);
NM_API nm_status_t NM_CALL nm_net_unregister_packet_observer(uint64_t token);

/* Deterministic test dispatch helpers for ABI 0.9.0 Stage 2 callbacks. */
NM_API void NM_CALL nm_dispatch_buff_event(
    int32_t               event_kind,
    uint32_t              entity_id,
    uint16_t              instance_id,
    const nm_buff_info_t* buff_or_null);
NM_API void NM_CALL nm_dispatch_player_lifecycle(
    int32_t  event_kind,
    uint32_t entity_id,
    uint32_t param0,
    uint32_t param1);
NM_API void NM_CALL nm_dispatch_packet_observed(
    int32_t        direction,
    uint16_t       opcode,
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       payload_len);

/* ABI 0.9.0: decompresses one Oodle block with the game's own decoder (files.oodle_decompress),
 * under the exception wall. raw_len is the exact decompressed size (1..NM_OODLE_MAX_DECOMPRESSED_BYTES);
 * compressed_len is 1..NM_OODLE_MAX_DECOMPRESSED_BYTES. The decoder writes into a padded internal buffer;
 * only raw_len bytes are copied to out_raw, on success. NM_ERR_INVALID_DATA when the stream is structurally
 * invalid or does not produce exactly raw_len bytes (no CRC check: success does not prove the content is
 * intact). NM_ERR_GAME_EXCEPTION when the decoder faults; later calls then return
 * NM_ERR_NOT_SUPPORTED_ON_PLATFORM. Callable from any thread once initialized. */
NM_API nm_status_t NM_CALL nm_files_oodle_decompress(
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len);

/* Central Atlas Widgets API (beacons & counter plaques cloned from Maven's tracker). */
typedef enum nm_atlas_widget_kind_t {
    NM_ATLAS_WIDGET_BEACON  = 1,
    NM_ATLAS_WIDGET_COUNTER = 2
} nm_atlas_widget_kind_t;

/* Fixed-layout descriptor for registering/updating a Central Atlas widget (672 bytes). */
typedef struct nm_atlas_widget_desc_t {
    uint32_t struct_size;       /* +0x000 sizeof(nm_atlas_widget_desc_t) */
    uint32_t kind;              /* +0x004 nm_atlas_widget_kind_t */
    int32_t  progress;          /* +0x008 beacon progress numerator (>= 0) */
    int32_t  max_progress;      /* +0x00c beacon progress denominator (>= 0) */
    uint8_t  is_active;         /* +0x010 non-zero when beacon glow/active state is enabled */
    uint8_t  reserved[3];       /* +0x011 zero-padded */
    float    offset_x;          /* +0x014 horizontal offset relative to Maven tracker */
    float    offset_y;          /* +0x018 vertical offset relative to Maven tracker */
    uint32_t reserved2;         /* +0x01c zero-padded */
    char     title[64];         /* +0x020 UTF-8 beacon title (fallback label when max_progress == 0) */
    char     tooltip[256];      /* +0x060 UTF-8 default hover tooltip */
    char     active_tooltip[256]; /* +0x160 UTF-8 active-state beacon tooltip (optional) */
    char     text[64];          /* +0x260 UTF-8 counter plaque text */
} nm_atlas_widget_desc_t;

typedef void (NM_CALL *nm_atlas_widget_click_fn)(uint32_t widget_id, void* user_data);

NM_API nm_status_t NM_CALL nm_atlas_widget_register(
    const nm_atlas_widget_desc_t* desc,
    uint32_t*                     out_widget_id);
NM_API nm_status_t NM_CALL nm_atlas_widget_update(
    uint32_t                      widget_id,
    const nm_atlas_widget_desc_t* desc);
NM_API nm_status_t NM_CALL nm_atlas_widget_unregister(uint32_t widget_id);
NM_API nm_status_t NM_CALL nm_atlas_widget_clear_all(void);
/* A null callback clears only matching user_data, or clears unconditionally if both are null. */
NM_API nm_status_t NM_CALL nm_atlas_widget_set_click_callback(
    nm_atlas_widget_click_fn callback,
    void*                    user_data);
NM_API uint8_t NM_CALL nm_atlas_widgets_is_ready(void);

/* Atlas Cluster Jewel Generic Registration API.
 * Allows mods to register data-driven also-grant stat remappings, empty-node
 * rewrite rules, and the Atlas cluster marker stat ID without hardcoding mod
 * content in the native shim. All rule tables start empty; marker stat ID
 * defaults to 0 (disabled; set to a non-zero custom 1-based Stats.dat ID to enable).
 *
 * Caps:
 *   - also-grant entries are unbounded (deterministic ordered registration, matching Core #2579)
 *   - max 64 empty-node rewrite rules (NM_ERR_QUEUE_FULL when full)
 *   - max 128 UTF-16 code units / characters for source_prefix_utf8 and target_node_id_utf8
 *
 * Conflict semantics:
 *   - register_also_grant layers registrations in deterministic sequence order (default rank 0;
 *     last writer wins per reused_stat_id), matching Core #2579 sequence tie-breaking.
 *   - set_marker_stat_id treats 0 as a no-op (NM_OK) and records non-zero values with
 *     last-writer-wins semantics for the session; there is no exported per-override pop API,
 *     and registrations are cleared on host reset/teardown (atlas_cluster_reset_registrations),
 *     matching the session-scoped lifecycle of nm_atlas_cluster_register_also_grant.
 *   - reused_stat_id == 0, target_stat_id == 0, or reused_stat_id == target_stat_id returns NM_ERR_INVALID_ARG.
 *   - Empty/null strings, invalid UTF-8, or strings exceeding 128 chars return NM_ERR_INVALID_ARG.
 *   - Allocation failures return NM_ERR_ALLOC_FAILED. */
NM_API nm_status_t NM_CALL nm_atlas_cluster_register_also_grant(
    uint32_t reused_stat_id,
    uint32_t target_stat_id);
NM_API nm_status_t NM_CALL nm_atlas_cluster_clear_also_grants(void);
NM_API nm_status_t NM_CALL nm_atlas_cluster_register_empty_node_rewrite(
    const char* source_prefix_utf8,
    const char* target_node_id_utf8);
NM_API nm_status_t NM_CALL nm_atlas_cluster_clear_empty_node_rewrites(void);
NM_API nm_status_t NM_CALL nm_atlas_cluster_set_marker_stat_id(uint32_t stat_id);
/* Returns 0 when uninitialized or when the marker stat ID is disabled. */
NM_API uint32_t    NM_CALL nm_atlas_cluster_get_marker_stat_id(void);

/* Graph controls with this vtable are not tracked as the Atlas tree's renderer when they are bound to the Atlas graph
 * (an ascendancy wheel placed on the tree). NULL clears it. Optional export: resolve it by name. */
NM_API nm_status_t NM_CALL nm_atlas_set_renderer_skip_vtable(const void* vtable);

/* Grid-backed native custom stash tab API (Path A).
 * Keeps the backing tab as a standard Normal/Premium (12x12) or Quad (24x24) grid tab for vanilla
 * save safety, hides its original InventoryGrid, mounts an optional procedural DDS backdrop Picture
 * at child index 0, and creates one real native InventoryGrid slot view per entry via
 * StashView::CreateSlotGrid + SetCellSize + SetViewRect. Optional exports: resolve by name. */
typedef struct nm_custom_stash_slot_t {
    uint32_t col;           /* Backing inventory column (0..gridCols-1). */
    uint32_t row;           /* Backing inventory row (0..gridRows-1). */
    uint32_t w_cells;       /* Backing cell width span (typically 1). */
    uint32_t h_cells;       /* Backing cell height span (typically 1). */
    float    x_px;          /* Pixel X relative to the stash page. */
    float    y_px;          /* Pixel Y relative to the stash page. */
    float    cell_size_px;  /* Rendered cell size in pixels (> 0). */
    uint32_t flags;         /* Reserved (0). */
} nm_custom_stash_slot_t;

typedef struct nm_custom_stash_page_info_t {
    void*    page_handle;   /* StashGridPage* (vtable == ui.vtable_stash_grid_page). */
    void*    orig_grid;     /* Original 12x12 / 24x24 InventoryGrid* (slot_grids[0]). */
    uint32_t tab_index;     /* Server stash tab index (page+0x4a4). */
    uint32_t stash_kind;    /* 0 = personal, 1 = guild, 2 = trade. */
    uint32_t inventory_id;  /* Backing inventory id (page+0x4a0). */
    uint32_t is_quad;       /* 1 if 24x24 Quad tab, 0 if 12x12 Normal/Premium. */
    uint32_t is_custom;     /* 1 if custom layout is currently applied to this page. */
    uint32_t active_slots;  /* Number of injected slot grids currently attached. */
    float    page_width;    /* Original grid width in pixels. */
    float    page_height;   /* Original grid height in pixels. */
} nm_custom_stash_page_info_t;

NM_API nm_status_t NM_CALL nm_custom_stash_get_active_page(
    uint32_t                        stash_mode,
    nm_custom_stash_page_info_t*    out_info);
NM_API nm_status_t NM_CALL nm_custom_stash_apply_layout(
    void*                           page_handle,
    const char*                     backdrop_dds_utf8,
    const nm_custom_stash_slot_t*   slots,
    uint32_t                        slot_count);
NM_API nm_status_t NM_CALL nm_custom_stash_clear_layout(void* page_handle);

/* Deferred CoreCLR (.NET 10) bootstrapper (off game thread to avoid DeadlockDetector). */
NM_API nm_status_t NM_CALL nm_bootstrap_managed_host(
    const char* hostfxr_path_utf8,
    const char* runtimeconfig_path_utf8,
    const char* host_assembly_path_utf8);

/* Host-side lifecycle (for standalone initialization / Linux unit tests). */
NM_API nm_status_t NM_CALL nm_initialize_for_build(
    nm_build_id_t build_id,
    uint64_t      image_base,
    uint32_t      image_size,
    const char*   exe_sha256_or_null);
NM_API nm_status_t NM_CALL nm_shutdown(void);

/*
 * Dummy anchor export used by the PE32+ import-table patcher so the Windows
 * loader resolves at least one symbol from LocalExile.ClientHost.dll on startup.
 */
NM_API void NM_CALL LocalExileClientHost_ImportAnchor(void);

#ifdef __cplusplus
}
#endif

#endif /* NATIVEMODS_ABI_H */
