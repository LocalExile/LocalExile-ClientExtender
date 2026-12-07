#pragma once

#include <cstdint>

namespace nativemods::overlay {

// Binary command-stream magic ('LOV1' little-endian).
inline constexpr uint32_t kCmdMagic = 0x31564F4Cu;
inline constexpr uint32_t kMaxCmdBytes = 4u * 1024u * 1024u; // 4 MiB safety cap
inline constexpr uint32_t kMaxEventBytes = 512u * 1024u;     // 512 KiB ring cap
inline constexpr uint32_t kMaxTextureDim = 4096u;
inline constexpr uint32_t kMaxTextureCount = 128u;

// Opcodes encoded by managed OverlayWriter and replayed on the GPU Present thread.
// Layout per command: u8 opcode, u8 flags, u16 reserved, [payload].
// Container Begin* commands immediately start payload with u32 skip_to_offset (byte offset past matching End*).
enum class CmdOp : uint8_t {
    // Host & next-item state (0x01..0x0F)
    SetPassthroughHotkeys      = 0x01, // u8 count, u16 vk[count]
    SetHotkeyCapture           = 0x02, // u8 capturing
    SetNextWindowPos           = 0x03, // f32 x, f32 y, u8 cond, f32 pivot_x, f32 pivot_y
    SetNextWindowSize          = 0x04, // f32 w, f32 h, u8 cond
    SetNextWindowConstraints   = 0x05, // f32 min_w, f32 min_h, f32 max_w, f32 max_h
    SetNextWindowBgAlpha       = 0x06, // f32 alpha
    SetNextItemWidth           = 0x07, // f32 width
    SetKeyboardFocusHere       = 0x08, // i32 offset
    SetScrollHereY             = 0x09, // f32 center_y_ratio

    // Containers with u32 skip_to_offset (0x10..0x28)
    BeginWindow                = 0x10, // u32 skip_to, u32 id, u32 imgui_flags, u8 closable, str title
    EndWindow                  = 0x11,
    BeginChild                 = 0x12, // u32 skip_to, u32 id, f32 w, f32 h, u32 child_flags, u32 win_flags, str id_str
    EndChild                   = 0x13,
    BeginTabBar                = 0x14, // u32 skip_to, u32 flags, str id_str
    EndTabBar                  = 0x15,
    BeginTabItem               = 0x16, // u32 skip_to, u32 id, u32 flags, str label
    EndTabItem                 = 0x17,
    BeginTable                 = 0x18, // u32 skip_to, u32 id, i32 cols, u32 flags, f32 outer_w, f32 outer_h, str id_str
    EndTable                   = 0x19,
    TableSetupColumn           = 0x1A, // u32 flags, f32 init_w_or_weight, str label
    TableSetupScrollFreeze     = 0x1B, // i32 cols, i32 rows
    TableHeadersRow            = 0x1C,
    TableNextRow               = 0x1D, // u32 flags, f32 min_row_h
    TableNextColumn            = 0x1E,
    TableSetColumnIndex        = 0x1F, // i32 col
    BeginCollapsingHeader      = 0x20, // u32 skip_to, u32 id, u32 flags, i8 force_open (-1 none, 0 closed, 1 open), str label
    EndCollapsingHeader        = 0x21,
    BeginGroup                 = 0x22,
    EndGroup                   = 0x23,
    BeginPopupModal            = 0x24, // u32 skip_to, u32 id, u32 flags, u8 open_now, str title
    EndPopup                   = 0x25,
    CloseCurrentPopup          = 0x26,
    BeginItemTooltip           = 0x27, // u32 skip_to
    EndTooltip                 = 0x28,
    BeginDisabled              = 0x29, // u8 disabled
    EndDisabled                = 0x2A,

    // Layout & style (0x30..0x3F)
    SameLine                   = 0x30, // f32 offset_from_start_x, f32 spacing
    Separator                  = 0x31,
    SeparatorText              = 0x32, // str label
    Spacing                    = 0x33,
    Dummy                      = 0x34, // f32 w, f32 h
    Indent                     = 0x35, // f32 w
    Unindent                   = 0x36, // f32 w
    PushId                     = 0x37, // u32 id
    PopId                      = 0x38,
    PushStyleColor             = 0x39, // i32 col_idx, u32 abgr
    PopStyleColor              = 0x3A, // i32 count
    PushStyleVarFloat          = 0x3B, // i32 var_idx, f32 val
    PushStyleVarVec2           = 0x3C, // i32 var_idx, f32 x, f32 y
    PopStyleVar                = 0x3D, // i32 count
    SetCursorPosX              = 0x3E, // f32 x
    SetCursorPosY              = 0x3F, // f32 y

    // Display widgets (0x40..0x4F)
    Text                       = 0x40, // str text
    TextColored                = 0x41, // u32 abgr, str text
    TextWrapped                = 0x42, // u32 abgr, u8 has_color, str text
    TextDisabled               = 0x43, // str text
    BulletText                 = 0x44, // str text
    ProgressBar                = 0x45, // f32 fraction, f32 w, f32 h, str overlay
    BadgeChip                  = 0x46, // u32 bg_abgr, u32 fg_abgr, str label

    // Interactive widgets (0x50..0x5F)
    Button                     = 0x50, // u32 id, f32 w, f32 h, str label
    SmallButton                = 0x51, // u32 id, str label
    Checkbox                   = 0x52, // u32 id, u8 value, str label
    Selectable                 = 0x53, // u32 id, u8 selected, u32 flags, f32 w, f32 h, str label
    InputText                  = 0x54, // u32 id, u32 flags, u16 max_len, u8 force_set, str label, str hint, str value
    SliderFloat                = 0x55, // u32 id, f32 value, f32 min, f32 max, str label, str fmt
    SliderInt                  = 0x56, // u32 id, i32 value, i32 min, i32 max, str label, str fmt
    InputInt                   = 0x57, // u32 id, i32 value, i32 step, str label
    Combo                      = 0x58, // u32 id, i32 current, str label, u16 count, str items[count]
    CopyButton                 = 0x59, // u32 id, str label, str copy_text

    // Textures & clipped DrawList canvas (0x60..0x6F)
    Image                      = 0x60, // u32 tex_id, f32 w, f32 h, f32 uv0x, f32 uv0y, f32 uv1x, f32 uv1y
    BeginCanvas                = 0x61, // u32 skip_to, u32 id, f32 w, f32 h, u32 bg_abgr
    CanvasImage                = 0x62, // u32 tex_id, f32 x0, f32 y0, f32 x1, f32 y1, f32 uv0x, f32 uv0y, f32 uv1x, f32 uv1y, u32 tint_abgr
    CanvasLine                 = 0x63, // f32 x0, f32 y0, f32 x1, f32 y1, u32 abgr, f32 thickness
    CanvasRect                 = 0x64, // f32 x0, f32 y0, f32 x1, f32 y1, u32 abgr, u8 filled, f32 thickness
    CanvasCircle               = 0x65, // f32 cx, f32 cy, f32 r, u32 abgr, u8 filled, f32 thickness
    CanvasTriangle             = 0x66, // f32 x0, f32 y0, f32 x1, f32 y1, f32 x2, f32 y2, u32 abgr, u8 filled
    CanvasText                 = 0x67, // f32 x, f32 y, u32 abgr, str text
    EndCanvas                  = 0x68,

    // ImPlot real-time multi-series plots (0x70..0x7F)
    BeginPlot                  = 0x70, // u32 skip_to, f32 w, f32 h, u32 plot_flags, u8 auto_fit, f64 y_min, f64 y_max, str title, str x_label, str y_label
    PlotLine                   = 0x71, // u32 abgr, u8 shaded, u32 count, f32 x_start, f32 x_step, f32 values[count], str label
    PlotLineXY                 = 0x72, // u32 abgr, u32 count, f32 xs[count], f32 ys[count], str label
    PlotHLine                  = 0x73, // u32 abgr, f64 y_value, str label
    EndPlot                    = 0x74,
};

// Inbound event records returned by nm_overlay_poll_events.
// Layout: u8 kind, u8 flags, u16 payload_len, u32 widget_id, u8 payload[payload_len].
enum class EvtKind : uint8_t {
    Click              = 0x01, // flags: bit0=left, bit1=right, bit2=double
    Bool               = 0x02, // u8 val
    Int                = 0x03, // i32 val
    Float              = 0x04, // f32 val
    TextChanged        = 0x05, // utf8 bytes
    TextSubmit         = 0x06, // utf8 bytes
    TextTab            = 0x07, // utf8 bytes
    TextHistory        = 0x08, // i8 dir (-1 up, +1 down)
    WindowClosed       = 0x09,
    TabSelected        = 0x0A,
    CanvasInput        = 0x0B, // f32 mx, my, drag_dx, drag_dy, wheel, w, h; u8 hovered, left_click, right_click, dragging
    VisibilityChanged  = 0x0C, // u8 visible
    SnapshotRequested  = 0x0D,
    Shortcut           = 0x0E, // u16 shortcut_id (1=Ctrl+P, 2=Ctrl+F, 3=Ctrl+PgUp, 4=Ctrl+PgDn, 5=Escape)
    PassthroughHotkey  = 0x0F, // u16 vk
    CapturedHotkey     = 0x10, // u16 vk
    CollapsingState    = 0x11, // u8 open
};

enum class ShortcutId : uint16_t {
    CommandPalette = 1, // Ctrl+P
    FocusFilter    = 2, // Ctrl+F
    PrevTab        = 3, // Ctrl+PageUp
    NextTab        = 4, // Ctrl+PageDown
    Escape         = 5, // Escape
};

enum class InputSendKind : uint32_t {
    KeyDown    = 1,
    KeyUp      = 2,
    KeyPress   = 3,
    Char       = 4,
    MouseMove  = 5,
    MouseDown  = 6, // code: 1=L, 2=R, 3=M
    MouseUp    = 7,
    MouseClick = 8,
    MouseWheel = 9,
};

} // namespace nativemods::overlay
