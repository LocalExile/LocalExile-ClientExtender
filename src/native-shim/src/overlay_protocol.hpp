#pragma once

#include <cstdint>

namespace nativemods::overlay {

// Binary command-stream magic ('LOV1' little-endian).
inline constexpr uint32_t kCmdMagic = 0x31564F4Cu;
inline constexpr uint32_t kMaxCmdBytes = 16u * 1024u * 1024u; // 16 MiB safety cap
inline constexpr uint32_t kMaxEventBytes = 2u * 1024u * 1024u;   // 2 MiB ring cap
inline constexpr uint32_t kMaxTextureDim = 4096u;
inline constexpr uint32_t kMaxTextureCount = 2048u;
inline constexpr uint32_t kMaxFontBytes = 64u * 1024u * 1024u; // 64 MiB max single font (e.g. CJK OTF/TTF)
inline constexpr uint32_t kMaxFontChunkBytes = 2u * 1024u * 1024u;
inline constexpr uint32_t kMaxRegisteredFonts = 256u;
inline constexpr uint32_t kMaxDndPayloadBytes = 65535u;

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
    BeginMenuBar               = 0x2B, // u32 skip_to
    EndMenuBar                 = 0x2C,
    BeginMainMenuBar           = 0x2D, // u32 skip_to
    EndMainMenuBar             = 0x2E,
    BeginMenu                  = 0x2F, // u32 skip_to, u8 enabled, str label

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
    RadioButton                = 0x5A, // u32 id, u8 active, str label
    InputFloat                 = 0x5B, // u32 id, f32 val, f32 step, f32 step_fast, u32 flags, str label, str fmt
    InputDouble                = 0x5C, // u32 id, f64 val, f64 step, f64 step_fast, u32 flags, str label, str fmt
    InputTextMultiline         = 0x5D, // u32 id, u32 flags, u16 max_len, u8 force_set, f32 w, f32 h, str label, str value
    DragFloat                  = 0x5E, // u32 id, f32 val, f32 speed, f32 vmin, f32 vmax, u32 flags, str label, str fmt
    DragInt                    = 0x5F, // u32 id, i32 val, f32 speed, i32 vmin, i32 vmax, u32 flags, str label, str fmt

    // Textures, clipped DrawList canvas & screen DrawList (0x60..0x6F)
    Image                      = 0x60, // u32 tex_id, f32 w, f32 h, f32 uv0x, f32 uv0y, f32 uv1x, f32 uv1y
    BeginCanvas                = 0x61, // u32 skip_to, u32 id, f32 w, f32 h, u32 bg_abgr
    CanvasImage                = 0x62, // u32 tex_id, f32 x0, f32 y0, f32 x1, f32 y1, f32 uv0x, f32 uv0y, f32 uv1x, f32 uv1y, u32 tint_abgr
    CanvasLine                 = 0x63, // f32 x0, f32 y0, f32 x1, f32 y1, u32 abgr, f32 thickness
    CanvasRect                 = 0x64, // f32 x0, f32 y0, f32 x1, f32 y1, u32 abgr, u8 filled, f32 thickness
    CanvasCircle               = 0x65, // f32 cx, f32 cy, f32 r, u32 abgr, u8 filled, f32 thickness
    CanvasTriangle             = 0x66, // f32 x0, f32 y0, f32 x1, f32 y1, f32 x2, f32 y2, u32 abgr, u8 filled
    CanvasText                 = 0x67, // f32 x, f32 y, u32 abgr, str text
    EndCanvas                  = 0x68,
    BeginScreenDraw            = 0x69, // u32 skip_to, u8 layer (0=Background, 1=Foreground)
    EndScreenDraw              = 0x6A,
    DrawRectEx                 = 0x6B, // f32 x0, f32 y0, f32 x1, f32 y1, u32 abgr, u8 filled, f32 thickness, f32 rounding
    DrawCircleEx               = 0x6C, // f32 cx, f32 cy, f32 r, u32 abgr, u8 filled, f32 thickness, i32 segments
    DrawTriangleEx             = 0x6D, // f32 x0, f32 y0, f32 x1, f32 y1, f32 x2, f32 y2, u32 abgr, u8 filled, f32 thickness
    DrawPolyline               = 0x6E, // u32 count, u32 abgr, f32 thickness, u8 closed, f32 xs[count], f32 ys[count]
    DrawConvexPolyFilled       = 0x6F, // u32 count, u32 abgr, f32 xs[count], f32 ys[count]

    // ImPlot real-time multi-series plots (0x70..0x7F, 0xB0..0xB5)
    BeginPlot                  = 0x70, // u32 skip_to, f32 w, f32 h, u32 plot_flags, u8 auto_fit, f64 y_min, f64 y_max, str title, str x_label, str y_label
    PlotLine                   = 0x71, // u32 abgr, u8 shaded, u32 count, f32 x_start, f32 x_step, f32 values[count], str label
    PlotLineXY                 = 0x72, // u32 abgr, u32 count, f32 xs[count], f32 ys[count], str label
    PlotHLine                  = 0x73, // u32 abgr, f64 y_value, str label
    EndPlot                    = 0x74,
    BeginPlotEx                = 0x75, // u32 skip_to, u32 id, f32 w, f32 h, u32 plot_flags, u8 auto_fit, f64 xmin, xmax, ymin, ymax, u8 xscale, yscale, u8 has_y2, f64 y2min, y2max, u8 y2scale, str title, x_lbl, y_lbl, y2_lbl
    PlotSetupAxis              = 0x76, // u8 axis, u32 axis_flags, u8 scale, str label
    PlotSetupAxisLimits        = 0x77, // u8 axis, f64 vmin, f64 vmax, u8 cond
    PlotSetAxis                = 0x78, // u8 axis
    PlotLineEx                 = 0x79, // u32 abgr, u8 shaded, f32 fill_alpha, f32 weight, i8 marker, f32 marker_sz, u32 count, f32 x_start, f32 x_step, f32 values[count], str label
    PlotBars                   = 0x7A, // u32 abgr, f32 fill_alpha, u8 horiz, f64 bar_size, f64 shift, u32 count, f32 values[count], str label
    PlotBarsXY                 = 0x7B, // u32 abgr, f32 fill_alpha, u8 horiz, f64 bar_size, u32 count, f32 xs[count], f32 ys[count], str label
    PlotScatter                = 0x7C, // u32 abgr, f32 fill_alpha, i8 marker, f32 marker_sz, u32 count, f32 xs[count], f32 ys[count], str label
    PlotHistogram              = 0x7D, // u32 abgr, f32 fill_alpha, i32 bins, f64 bar_scale, f64 rmin, f64 rmax, u32 hflags, u32 count, f32 values[count], str label
    PlotHeatmap                = 0x7E, // i32 rows, i32 cols, f64 smin, f64 smax, f64 bminx, f64 bminy, f64 bmaxx, f64 bmaxy, i32 cmap, u32 count, f32 values[count], str label, str fmt
    PlotStairs                 = 0x7F, // u32 abgr, u8 shaded, u8 pre_step, f32 fill_alpha, u32 count, f32 x_start, f32 x_step, f32 values[count], str label

    // Fonts & extra DrawList primitives (0x80..0x89)
    RegisterFontChunk          = 0x80, // u32 font_id, u32 total_bytes, u32 offset, u32 chunk_len, u8 data[chunk_len]
    CommitFont                 = 0x81, // u32 font_id, f32 size_px, u8 glyph_range, u8 merge_mode, u32 custom_min, u32 custom_max
    RegisterFontFile           = 0x82, // u32 font_id, f32 size_px, u8 glyph_range, u8 merge_mode, u32 custom_min, u32 custom_max, str utf8_path
    DestroyFont                = 0x83, // u32 font_id
    PushFont                   = 0x84, // u32 font_id, f32 size_px
    PopFont                    = 0x85,
    SetWindowFontScale         = 0x86, // f32 scale
    DrawBezierCubic            = 0x87, // f32 x0,y0,x1,y1,x2,y2,x3,y3, u32 abgr, f32 thickness, i32 segments
    DrawTextScaled             = 0x88, // f32 x, f32 y, u32 abgr, f32 font_scale, str text

    // Menus, trees, popups, drag-drop, clipper & table extensions (0x8A..0x9F)
    EndMenu                    = 0x8A,
    MenuItem                   = 0x8B, // u32 id, u8 selected, u8 enabled, str label, str shortcut
    BeginTreeNode              = 0x8C, // u32 skip_to, u32 id, u32 flags, i8 force_open, str label
    EndTreeNode                = 0x8D,
    OpenPopup                  = 0x8E, // u32 popup_flags, str id_str
    BeginPopup                 = 0x8F, // u32 skip_to, u32 id, u32 win_flags, str id_str
    BeginPopupContextItem      = 0x90, // u32 skip_to, u32 id, u32 popup_flags, str id_str
    BeginPopupContextWindow    = 0x91, // u32 skip_to, u32 id, u32 popup_flags, str id_str
    BeginTooltip               = 0x92, // u32 skip_to
    BeginDragDropSource        = 0x93, // u32 skip_to, u32 dnd_flags
    SetDragDropPayload         = 0x94, // str type, u16 len, u8 bytes[len]
    EndDragDropSource          = 0x95,
    BeginDragDropTarget        = 0x96, // u32 skip_to
    AcceptDragDropPayload      = 0x97, // u32 id, u32 dnd_flags, str type
    EndDragDropTarget          = 0x98,
    BeginListClipper           = 0x99, // u32 id, i32 item_count, i32 submitted_start, i32 submitted_end, f32 item_height
    EndListClipper             = 0x9A,
    TableSetupColumnEx         = 0x9B, // u32 flags, f32 init_w_or_weight, u32 user_id, str label
    TableGetSortSpecs          = 0x9C, // u32 table_id
    TableSetBgColor            = 0x9D, // i32 target, u32 abgr, i32 column_index

    // Extended interactive widgets & queries (0xA0..0xAF)
    DragFloat2                 = 0xA0, // u32 id, f32 x, f32 y, f32 speed, f32 vmin, f32 vmax, u32 flags, str label, str fmt
    DragFloat3                 = 0xA1, // u32 id, f32 x, f32 y, f32 z, f32 speed, f32 vmin, f32 vmax, u32 flags, str label, str fmt
    SliderFloat2               = 0xA2, // u32 id, f32 x, f32 y, f32 vmin, f32 vmax, u32 flags, str label, str fmt
    SliderFloat3               = 0xA3, // u32 id, f32 x, f32 y, f32 z, f32 vmin, f32 vmax, u32 flags, str label, str fmt
    ColorEdit3                 = 0xA4, // u32 id, f32 r, f32 g, f32 b, u32 flags, str label
    ColorEdit4                 = 0xA5, // u32 id, f32 r, f32 g, f32 b, f32 a, u32 flags, str label
    ColorPicker4               = 0xA6, // u32 id, f32 r, f32 g, f32 b, f32 a, u32 flags, str label
    ColorButton                = 0xA7, // u32 id, f32 r, f32 g, f32 b, f32 a, u32 flags, f32 w, f32 h, str desc_id
    ImageButton                = 0xA8, // u32 id, u32 tex_id, f32 w, f32 h, f32 u0, f32 v0, f32 u1, f32 v1, u32 bg_abgr, u32 tint_abgr, str str_id
    ArrowButton                = 0xA9, // u32 id, i32 dir, str str_id
    ImageTinted                = 0xAA, // u32 tex_id, f32 w, f32 h, f32 u0, f32 v0, f32 u1, f32 v1, u32 bg_abgr, u32 tint_abgr
    ProbeItemState             = 0xAB, // u32 probe_id, u32 hovered_flags
    QueryLayout                = 0xAC, // u32 query_id, u8 kind (0=ContentRegionAvail, 1=WindowPos, 2=WindowSize)
    QueryTextSize              = 0xAD, // u32 query_id, f32 wrap_width, str text

    // Additional ImPlot series & queries (0xB0..0xB5)
    PlotShaded                 = 0xB0, // u32 abgr, f32 fill_alpha, u32 count, f32 xs[count], f32 ys1[count], f32 ys2[count], str label
    PlotShadedRef              = 0xB1, // u32 abgr, f32 fill_alpha, f64 y_ref, f32 x_start, f32 x_step, u32 count, f32 values[count], str label
    PlotVLine                  = 0xB2, // u32 abgr, f64 x_value, str label
    PlotText                   = 0xB3, // f64 x, f64 y, f32 pix_ox, f32 pix_oy, u8 vertical, u8 has_color, u32 abgr, str text
    PlotAnnotation             = 0xB4, // f64 x, f64 y, u32 abgr, f32 pix_ox, f32 pix_oy, u8 clamp, str text
    QueryPlotState             = 0xB5, // u32 plot_id, u8 x_axis, u8 y_axis
};

enum class FontGlyphRange : uint8_t {
    Default           = 0,
    Latin             = 1,
    Cyrillic          = 2,
    Greek             = 3,
    Japanese          = 4,
    Korean            = 5,
    ChineseSimplified = 6,
    ChineseFull       = 7,
    Thai              = 8,
    Vietnamese        = 9,
    Icons             = 10,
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
    CanvasInput        = 0x0B, // 32B (v1.5) or 53B (v1.6): + f32 rdx, rdy, mdx, mdy; u8 mclick, dclick, rdrag, mdrag, mods
    VisibilityChanged  = 0x0C, // u8 visible
    SnapshotRequested  = 0x0D,
    Shortcut           = 0x0E, // u16 shortcut_id (1=Ctrl+P, 2=Ctrl+F, 3=Ctrl+PgUp, 4=Ctrl+PgDn, 5=Escape)
    PassthroughHotkey  = 0x0F, // u16 vk
    CapturedHotkey     = 0x10, // u16 vk
    CollapsingState    = 0x11, // u8 open
    Double             = 0x12, // f64 val
    Vec2               = 0x13, // f32 x, f32 y
    Vec3               = 0x14, // f32 x, f32 y, f32 z
    Vec4               = 0x15, // f32 x, f32 y, f32 z, f32 w
    ItemState          = 0x16, // u8 bits (0=hov,1=act,2=edit,3=lclk,4=rclk,5=mclk)
    LayoutVec2         = 0x17, // f32 x, f32 y
    TableSortSpecs     = 0x18, // u8 count, count*(i16 col, i16 order, u8 dir, u32 user_id)
    ListClipperRange   = 0x19, // i32 start, i32 end, f32 item_height
    DragDropPayload    = 0x1A, // flags: bit0=delivery, bit1=preview; u8 payload[len]
    PlotMouseState     = 0x1B, // u8 hovered, f64 mx, f64 my
    // flags low 7 bits: 1=LimitReached, 2=AllocFailed, 3=UploadFailed; bit 7 (0x80)=retained_live; widget_id=texture_id
    TextureFailed      = 0x1C,
    TexturesInvalidated = 0x1D, // widget_id=0, flags=0 (device reset / swapchain teardown cleared GPU textures)
    FontFailed         = 0x1E, // flags: 1=LimitReached, 2=InvalidFont, 3=ReadFailed; widget_id=font_id
};

inline constexpr uint8_t kTexFailedRetainedLiveFlag = 0x80u;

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
