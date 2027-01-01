#include "overlay_runtime.hpp"

#include "extreme_trace.hpp"
#include "overlay_dx12.hpp"
#include "overlay_vulkan.hpp"
#include "shim_logger.hpp"
#include "virtual_focus.hpp"

#include "imgui.h"
#include "implot.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <windows.h>
#endif

namespace nativemods::overlay {

namespace {

// Strict bounds-checked little-endian reader for LOV1 binary command streams.
struct CmdReader {
    const uint8_t* data = nullptr;
    size_t         len = 0;
    size_t         pos = 0;

    bool has(size_t n) const noexcept { return n <= len - pos; }

    template <typename T>
    bool read(T& out) noexcept {
        if (!has(sizeof(T))) return false;
        std::memcpy(&out, data + pos, sizeof(T));
        pos += sizeof(T);
        return true;
    }

    bool read_str(std::string& out) {
        uint16_t slen = 0;
        if (!read(slen)) return false;
        if (!has(slen)) return false;
        out.assign(reinterpret_cast<const char*>(data + pos), slen);
        pos += slen;
        return true;
    }

    bool jump(uint32_t target) noexcept {
        if (target < pos || target > len) return false;
        pos = target;
        return true;
    }
};

struct InputTextCbState {
    OverlayRuntime* runtime = nullptr;
    uint32_t        widget_id = 0;
    const char*     force_text = nullptr;
    int             force_text_len = 0;
    bool            apply_force = false;
    bool            applied_force = false;
};

int input_text_callback(ImGuiInputTextCallbackData* data) {
    auto* st = static_cast<InputTextCbState*>(data->UserData);
    if (!st) return 0;

    // Apply pending force_set independently of EventFlag because ImGui dispatches Completion/History/Always exclusively.
    if (st->apply_force) {
        st->apply_force = false;
        st->applied_force = true;
        data->DeleteChars(0, data->BufTextLen);
        if (st->force_text && st->force_text_len > 0) {
            data->InsertChars(0, st->force_text, st->force_text + st->force_text_len);
        }
    }

    if (data->EventFlag == ImGuiInputTextFlags_CallbackCompletion) {
        const uint16_t n = static_cast<uint16_t>(std::min<int>(std::max(0, data->BufTextLen), 0xFFFF));
        st->runtime->push_event(EvtKind::TextTab, 0, st->widget_id, data->Buf, n);
    } else if (data->EventFlag == ImGuiInputTextFlags_CallbackHistory) {
        const int8_t dir = (data->EventKey == ImGuiKey_UpArrow) ? int8_t{-1} : int8_t{1};
        st->runtime->push_event(EvtKind::TextHistory, 0, st->widget_id, &dir, sizeof(dir));
    }
    return 0;
}

size_t utf8_clamp_len(const std::string& s, size_t max_bytes) noexcept {
    size_t n = std::min<size_t>(s.size(), max_bytes);
    if (n < s.size()) {
        while (n > 0 && (static_cast<unsigned char>(s[n]) & 0xC0u) == 0x80u) {
            --n;
        }
    }
    return n;
}

enum class ScopeKind : uint8_t {
    Window = 0,
    Child,
    TabBar,
    TabItem,
    Table,
    Group,
    Popup,
    Tooltip,
    Disabled,
    Plot,
    Id,
    Color,
    Var,
    Canvas,
    ScreenDraw,
    MenuBar,
    MainMenuBar,
    Menu,
    TreeNode,
    DragDropSource,
    DragDropTarget,
    Font,
    ListClipper,
};

struct CanvasScope {
    ImDrawList* dl = nullptr;
    ImVec2      origin{0.0f, 0.0f};
    bool        clipped = true;
};

struct ClipperScope {
    uint32_t id = 0;
    int32_t  item_count = 0;
    int32_t  submitted_start = 0;
    int32_t  submitted_end = 0;
    float    item_height = 16.0f;
    float    cursor_y_after_top = 0.0f;
    bool     in_table = false;
};

bool is_valid_ttf_or_otf(const std::vector<uint8_t>& bytes) noexcept {
    if (bytes.size() <= 100u || bytes.size() > kMaxFontBytes) return false;
    const uint32_t tag =
        (static_cast<uint32_t>(bytes[0]) << 24) |
        (static_cast<uint32_t>(bytes[1]) << 16) |
        (static_cast<uint32_t>(bytes[2]) << 8) |
        static_cast<uint32_t>(bytes[3]);
    return tag == 0x00010000u || // TrueType
           tag == 0x4F54544Fu || // 'OTTO' OpenType CFF
           tag == 0x74727565u || // 'true' Apple TrueType
           tag == 0x74746366u;   // 'ttcf' TrueType Collection
}

uint64_t pack_vec2_key(float x, float y) noexcept {
    uint32_t bx = 0, by = 0;
    std::memcpy(&bx, &x, 4);
    std::memcpy(&by, &y, 4);
    return (static_cast<uint64_t>(bx) << 32) | static_cast<uint64_t>(by);
}

ImVec4 abgr_to_vec4(uint32_t abgr) noexcept {
    return ImVec4(
        static_cast<float>((abgr >> 0) & 0xFFu) / 255.0f,
        static_cast<float>((abgr >> 8) & 0xFFu) / 255.0f,
        static_cast<float>((abgr >> 16) & 0xFFu) / 255.0f,
        static_cast<float>((abgr >> 24) & 0xFFu) / 255.0f);
}

#if defined(_WIN32)

constexpr UINT kWmLeceWindowCtl = WM_APP + 0x43u;
constexpr UINT kWmLeceKeyState = WM_APP + 0x45u;
// Sent (not posted) by set_window_mode for the virtual focus modes; wParam/lParam unused (the handler applies
// virtual_focus_wanted_). Result: kVfHandled | [kVfAppliedOn | import slots redirected].
constexpr UINT kWmLeceVirtualFocus = WM_APP + 0x44u;
// Set in handle_virtual_focus_message's result when it turned virtual focus on (low bits: import slots patched).
constexpr std::size_t kVfAppliedOn = std::size_t{1} << (sizeof(std::size_t) * 8 - 1);
// Set in every result of handle_virtual_focus_message for the attached window: 0 means no one of ours answered.
constexpr std::size_t kVfHandled = kVfAppliedOn >> 1;
void end_virtual_focus(HWND hwnd, const char* why);

enum class KeyRoute : uint8_t {
    None = 0,
    Overlay = 1,
    Passthrough = 2,
    Rebind = 3,
};

struct KeyPressState {
    KeyRoute window = KeyRoute::None;
    KeyRoute raw = KeyRoute::None;

    KeyRoute route(bool is_raw, bool down, KeyRoute decided) noexcept {
        KeyRoute& own = is_raw ? raw : window;
        const KeyRoute other = is_raw ? window : raw;
        KeyRoute r = (own != KeyRoute::None) ? own : ((other != KeyRoute::None) ? other : decided);
        own = down ? r : KeyRoute::None;
        return r;
    }
};

std::mutex                         g_wndproc_mutex;
std::unordered_map<HWND, WNDPROC>  g_subclassed_wndprocs;
HWND                               g_vf_window = nullptr; // window virtual focus may be turned on for; g_wndproc_mutex

thread_local std::array<KeyPressState, 256> g_presses{};
thread_local std::array<KeyRoute, 512>      g_char_routes{};
thread_local bool                           g_tracking_raw = false;
thread_local uint8_t                        g_captured_buttons = 0;
thread_local Utf16SurrogateDecoder          g_surrogate_decoder{};

bool is_bare_modifier_vk(uint16_t vk) noexcept {
    return vk == VK_SHIFT || vk == VK_LSHIFT || vk == VK_RSHIFT ||
           vk == VK_CONTROL || vk == VK_LCONTROL || vk == VK_RCONTROL ||
           vk == VK_MENU || vk == VK_LMENU || vk == VK_RMENU ||
           vk == VK_LWIN || vk == VK_RWIN;
}

LPCSTR imgui_cursor_to_idc(int32_t cursor) noexcept {
    switch (cursor) {
        case ImGuiMouseCursor_TextInput:  return IDC_IBEAM;
        case ImGuiMouseCursor_ResizeAll:  return IDC_SIZEALL;
        case ImGuiMouseCursor_ResizeNS:   return IDC_SIZENS;
        case ImGuiMouseCursor_ResizeEW:   return IDC_SIZEWE;
        case ImGuiMouseCursor_ResizeNESW: return IDC_SIZENESW;
        case ImGuiMouseCursor_ResizeNWSE: return IDC_SIZENWSE;
        case ImGuiMouseCursor_Hand:       return IDC_HAND;
        case ImGuiMouseCursor_NotAllowed: return IDC_NO;
        default:                          return IDC_ARROW;
    }
}

ImGuiKey vk_to_imgui_key(WPARAM vk, LPARAM lparam) noexcept {
    const bool is_ext = (lparam & (1LL << 24)) != 0;
    uint32_t resolved_vk = static_cast<uint32_t>(vk & 0xFFFFu);
    if (resolved_vk == VK_SHIFT) {
        const UINT sc = static_cast<UINT>((lparam >> 16) & 0xFFu);
        const UINT mapped = MapVirtualKeyW(sc, MAPVK_VSC_TO_VK_EX);
        if (mapped == VK_LSHIFT || mapped == VK_RSHIFT) resolved_vk = mapped;
    } else if (resolved_vk == VK_CONTROL) {
        resolved_vk = is_ext ? VK_RCONTROL : VK_LCONTROL;
    } else if (resolved_vk == VK_MENU) {
        resolved_vk = is_ext ? VK_RMENU : VK_LMENU;
    }
    return static_cast<ImGuiKey>(map_win32_vk_to_imgui_key(resolved_vk, is_ext));
}

void push_modifier_keys(OverlayRuntime& rt) {
    auto send_mod = [&](ImGuiKey key, int vk) {
        InputEvent ev{};
        ev.kind = InputEvent::Kind::Key;
        ev.code = static_cast<int32_t>(key);
        ev.down = (GetKeyState(vk) & 0x8000) != 0;
        rt.push_input_event(ev);
    };
    send_mod(ImGuiMod_Ctrl, VK_CONTROL);
    send_mod(ImGuiMod_Shift, VK_SHIFT);
    send_mod(ImGuiMod_Alt, VK_MENU);
    InputEvent sup{};
    sup.kind = InputEvent::Kind::Key;
    sup.code = static_cast<int32_t>(ImGuiMod_Super);
    sup.down = ((GetKeyState(VK_LWIN) & 0x8000) != 0) || ((GetKeyState(VK_RWIN) & 0x8000) != 0);
    rt.push_input_event(sup);
}

void client_to_swapchain(HWND hwnd, LPARAM lparam, OverlayRuntime& rt, float& ox, float& oy) noexcept {
    const float x = static_cast<float>(static_cast<int16_t>(LOWORD(lparam)));
    const float y = static_cast<float>(static_cast<int16_t>(HIWORD(lparam)));
    RECT r{};
    const uint32_t w = rt.display_width();
    const uint32_t h = rt.display_height();
    if (GetClientRect(hwnd, &r) && r.right > 0 && r.bottom > 0 && w > 0 && h > 0) {
        ox = x * static_cast<float>(w) / static_cast<float>(r.right);
        oy = y * static_cast<float>(h) / static_cast<float>(r.bottom);
    } else {
        ox = x;
        oy = y;
    }
}

KeyRoute decide_key_route(OverlayRuntime& rt, uint16_t vk, bool active) {
    if (active && rt.is_capturing_hotkey()) return KeyRoute::Rebind;
    const bool reserved = (vk == rt.toggle_vk()) || (vk == rt.snapshot_vk());
    if (!reserved && !(active && rt.want_text_input()) && rt.is_passthrough_vk(vk)) {
        return KeyRoute::Passthrough;
    }
    return KeyRoute::Overlay;
}

KeyRoute route_key(OverlayRuntime& rt, uint16_t vk, bool is_raw, bool down, bool active) {
    if (vk >= g_presses.size()) return KeyRoute::Overlay;
    return g_presses[vk].route(is_raw, down, decide_key_route(rt, vk, active));
}

LRESULT CALLBACK overlay_wndproc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    auto& rt = OverlayRuntime::instance();
    WNDPROC orig = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_wndproc_mutex);
        auto it = g_subclassed_wndprocs.find(hwnd);
        if (it != g_subclassed_wndprocs.end()) {
            orig = it->second;
            if (msg == WM_NCDESTROY) {
                g_subclassed_wndprocs.erase(it);
                if (g_vf_window == hwnd) {
                    g_vf_window = nullptr;
                    rt.clear_virtual_focus_wanted();
                }
                if (GetWindowLongPtrW(hwnd, GWLP_WNDPROC) == reinterpret_cast<LONG_PTR>(overlay_wndproc)) {
                    SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig));
                }
            }
        }
    }
    if (!orig) return DefWindowProcW(hwnd, msg, wparam, lparam);

    if (msg == WM_NCDESTROY) {
        rt.release_synthetic_mods_on_destroy(hwnd);
        g_captured_buttons = 0;
        g_surrogate_decoder.reset();
        virtual_focus_window_destroyed(hwnd);
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }

    if (msg == kWmLeceWindowCtl) {
        rt.handle_window_ctl_message(hwnd);
        return 0;
    }
    if (msg == kWmLeceKeyState) {
        // Posted ahead of a control-plane modifier key message so GetKeyState on this thread sees it (posted key
        // messages do not update the thread's key state). wParam: changed bits, lParam: held bits.
        BYTE keys[256];
        if (GetKeyboardState(keys)) {
            apply_synthetic_modifiers(keys, static_cast<uint32_t>(wparam), static_cast<uint32_t>(lparam));
            SetKeyboardState(keys);
        }
        return 0;
    }
    if (msg == kWmLeceVirtualFocus) {
        return static_cast<LRESULT>(rt.handle_virtual_focus_message(hwnd));
    }

    // Virtual focus on: the game must not learn about a real deactivation (WM_KILLFOCUS is kept from it).
    std::uintptr_t vf_wparam = wparam;
    const bool vf_swallow = virtual_focus_filter_message(hwnd, msg, &vf_wparam);
    wparam = static_cast<WPARAM>(vf_wparam);

    // Extreme Trace input capture sits ABOVE !rt.is_enabled() and !active early returns.
    if (::nativemods::trace::enabled(::nativemods::trace::kChInput)) {
        ::nativemods::trace::record_wndproc(
            static_cast<uint32_t>(msg),
            static_cast<uintptr_t>(wparam),
            static_cast<intptr_t>(lparam),
            rt.is_input_active(),
            rt.want_mouse(),
            rt.want_keyboard());
    }
    if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) {
        const auto vk = static_cast<uint32_t>(wparam & 0xFFFFu);
        const bool repeat = (lparam & (1LL << 30)) != 0;
        const uint32_t dump_vk = ::nativemods::trace::dump_vk();
        if (!repeat && dump_vk != 0 && vk == dump_vk &&
            vk != rt.toggle_vk() && vk != rt.snapshot_vk()) {
            ::nativemods::trace::request_dump();
        }
    }

    // Drain any pending trace status message onto local chat on the game UI thread.
    if (::nativemods::trace::has_pending_chat()) {
        std::string trace_msg;
        if (::nativemods::trace::take_pending_chat(trace_msg)) {
            (void)nm_chat_add_local("LECE", trace_msg.c_str(), 0xFF66D966u);
        }
    }

    if (!rt.is_enabled()) {
        return vf_swallow ? 0 : CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }
    if (vf_swallow && msg != WM_KILLFOCUS) return 0; // WM_KILLFOCUS still resets the overlay's input state below

    const bool active = rt.is_input_active();
    if (!active && g_tracking_raw) {
        g_tracking_raw = false;
        for (auto& p : g_presses) p.raw = KeyRoute::None;
    }

    if (msg == WM_KILLFOCUS) {
        g_presses.fill(KeyPressState{});
        g_char_routes.fill(KeyRoute::Overlay);
        g_surrogate_decoder.reset();
        if (g_captured_buttons != 0) {
            g_captured_buttons = 0;
            if (GetCapture() == hwnd) ReleaseCapture();
        }
        InputEvent ev{};
        ev.kind = InputEvent::Kind::FocusLost;
        rt.push_input_event(ev);
        return vf_swallow ? 0 : CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }
    if (msg == WM_SETFOCUS) {
        InputEvent ev{};
        ev.kind = InputEvent::Kind::FocusGained;
        rt.push_input_event(ev);
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }
    if (msg == WM_CAPTURECHANGED) {
        g_captured_buttons = 0;
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }

    const bool key_down = (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN);
    const bool key_up   = (msg == WM_KEYUP   || msg == WM_SYSKEYUP);
    bool pass_passthrough_key = false;

    if (key_down || key_up) {
        const auto vk = static_cast<uint16_t>(wparam & 0xFFFFu);
        const bool repeat = (lparam & (1LL << 30)) != 0;
        const size_t scan = (static_cast<size_t>(lparam) >> 16) & 0x1FFu;
        const KeyRoute route = route_key(rt, vk, false, key_down, active);
        if (key_down && scan > 0 && scan < g_char_routes.size()) {
            g_char_routes[scan] = route;
        }

        if (route == KeyRoute::Rebind) {
            if (key_down && !repeat) {
                if (vk == VK_ESCAPE) {
                    const uint16_t sc = static_cast<uint16_t>(ShortcutId::Escape);
                    rt.push_event(EvtKind::Shortcut, 0, 0, &sc, sizeof(sc));
                } else if (!is_bare_modifier_vk(vk) &&
                           vk != rt.toggle_vk() &&
                           vk != rt.snapshot_vk()) {
                    rt.push_event(EvtKind::CapturedHotkey, 0, 0, &vk, sizeof(vk));
                }
            }
            if (key_down) return 0; // Key-up always passes so no game key sticks.
        }

        if (route == KeyRoute::Passthrough) {
            if (key_down && !repeat) {
                rt.push_event(EvtKind::PassthroughHotkey, 0, 0, &vk, sizeof(vk));
            }
            pass_passthrough_key = true;
        }

        const uint32_t toggle_vk = rt.toggle_vk();
        if (toggle_vk != 0 && vk == toggle_vk) {
            if (key_down && !repeat) {
                rt.set_visible(rt.is_visible() ? 0 : 1);
            }
            return 0;
        }

        const uint32_t snap_vk = rt.snapshot_vk();
        if (snap_vk != 0 && vk == snap_vk) {
            if (key_down && !repeat) {
                rt.push_event(EvtKind::SnapshotRequested, 0, 0);
            }
            return 0;
        }

        // In-overlay shortcuts (Ctrl+P palette, Ctrl+F filter, Ctrl+PgUp/PgDn cycle tabs, Esc).
        // Only intercept global Ctrl+P/F/PgUp/PgDn when main shell is visible so always-on HUDs never steal game hotkeys.
        if (active && key_down && !repeat && !pass_passthrough_key) {
            const bool shell_visible = rt.is_visible();
            const bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            const bool ctrl = ((GetKeyState(VK_CONTROL) & 0x8000) != 0) && !alt;
            uint16_t sc = 0;
            if (shell_visible && ctrl && vk == 'P') sc = static_cast<uint16_t>(ShortcutId::CommandPalette);
            else if (shell_visible && ctrl && vk == 'F') sc = static_cast<uint16_t>(ShortcutId::FocusFilter);
            else if (shell_visible && ctrl && vk == VK_PRIOR) sc = static_cast<uint16_t>(ShortcutId::PrevTab);
            else if (shell_visible && ctrl && vk == VK_NEXT) sc = static_cast<uint16_t>(ShortcutId::NextTab);
            else if (vk == VK_ESCAPE && rt.want_keyboard()) sc = static_cast<uint16_t>(ShortcutId::Escape);
            if (sc != 0) {
                rt.push_event(EvtKind::Shortcut, 0, 0, &sc, sizeof(sc));
                if (vk != VK_ESCAPE) return 0;
            }
        }
    }

    if (!active) {
        if (g_captured_buttons != 0) {
            g_captured_buttons = 0;
            if (GetCapture() == hwnd) ReleaseCapture();
        }
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }

    const bool want_mouse = rt.want_mouse();
    const bool want_kbd   = rt.want_keyboard();

    switch (msg) {
        case WM_SETCURSOR: {
            if (want_mouse && LOWORD(lparam) == HTCLIENT) {
                const int32_t cur = rt.mouse_cursor();
                SetCursor(cur == ImGuiMouseCursor_None ? nullptr : LoadCursorA(nullptr, imgui_cursor_to_idc(cur)));
                return TRUE;
            }
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_MOUSEMOVE: {
            InputEvent ev{};
            ev.kind = InputEvent::Kind::MousePos;
            client_to_swapchain(hwnd, lparam, rt, ev.x, ev.y);
            rt.push_input_event(ev);
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_LBUTTONDOWN:
        case WM_LBUTTONDBLCLK:
        case WM_LBUTTONUP:
        case WM_RBUTTONDOWN:
        case WM_RBUTTONDBLCLK:
        case WM_RBUTTONUP:
        case WM_MBUTTONDOWN:
        case WM_MBUTTONDBLCLK:
        case WM_MBUTTONUP: {
            int btn = 0;
            if (msg == WM_RBUTTONDOWN || msg == WM_RBUTTONDBLCLK || msg == WM_RBUTTONUP) btn = 1;
            else if (msg == WM_MBUTTONDOWN || msg == WM_MBUTTONDBLCLK || msg == WM_MBUTTONUP) btn = 2;
            const bool down = (msg != WM_LBUTTONUP && msg != WM_RBUTTONUP && msg != WM_MBUTTONUP);
            const auto bit = static_cast<uint8_t>(1u << btn);

            InputEvent pos{};
            pos.kind = InputEvent::Kind::MousePos;
            client_to_swapchain(hwnd, lparam, rt, pos.x, pos.y);
            rt.push_input_event(pos);

            InputEvent ev{};
            ev.kind = InputEvent::Kind::MouseButton;
            ev.code = btn;
            ev.down = down;
            rt.push_input_event(ev);
            if (down && want_mouse) {
                g_captured_buttons |= bit;
                if (GetCapture() != hwnd) SetCapture(hwnd);
                return 0;
            }
            if (!down && (g_captured_buttons & bit) != 0) {
                g_captured_buttons &= static_cast<uint8_t>(~bit);
                if (g_captured_buttons == 0 && GetCapture() == hwnd) ReleaseCapture();
            }
            // Always pass mouse releases through to the game so drags never stick.
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_XBUTTONDOWN:
        case WM_XBUTTONDBLCLK:
        case WM_XBUTTONUP: {
            const int btn = (GET_XBUTTON_WPARAM(wparam) == XBUTTON1) ? 3 : 4;
            const bool down = (msg != WM_XBUTTONUP);
            const auto bit = static_cast<uint8_t>(1u << btn);
            InputEvent ev{};
            ev.kind = InputEvent::Kind::MouseButton;
            ev.code = btn;
            ev.down = down;
            rt.push_input_event(ev);
            if (down && want_mouse) {
                g_captured_buttons |= bit;
                if (GetCapture() != hwnd) SetCapture(hwnd);
                return 0;
            }
            if (!down && (g_captured_buttons & bit) != 0) {
                g_captured_buttons &= static_cast<uint8_t>(~bit);
                if (g_captured_buttons == 0 && GetCapture() == hwnd) ReleaseCapture();
            }
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_MOUSEWHEEL: {
            InputEvent ev{};
            ev.kind = InputEvent::Kind::MouseWheel;
            ev.y = static_cast<float>(GET_WHEEL_DELTA_WPARAM(wparam)) / static_cast<float>(WHEEL_DELTA);
            rt.push_input_event(ev);
            if (want_mouse) return 0;
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_MOUSEHWHEEL: {
            InputEvent ev{};
            ev.kind = InputEvent::Kind::MouseWheel;
            ev.x = -static_cast<float>(GET_WHEEL_DELTA_WPARAM(wparam)) / static_cast<float>(WHEEL_DELTA);
            rt.push_input_event(ev);
            if (want_mouse) return 0;
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_KEYDOWN:
        case WM_SYSKEYDOWN:
        case WM_KEYUP:
        case WM_SYSKEYUP: {
            push_modifier_keys(rt);
            const ImGuiKey ik = vk_to_imgui_key(wparam, lparam);
            if (ik != ImGuiKey_None) {
                InputEvent ev{};
                ev.kind = InputEvent::Kind::Key;
                ev.code = static_cast<int32_t>(ik);
                ev.down = key_down;
                rt.push_input_event(ev);
            }
            // Key-ups always pass so movement/skill keys never stay stuck.
            if (key_down && want_kbd && !pass_passthrough_key) return 0;
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_CHAR: {
            const size_t scan = (static_cast<size_t>(lparam) >> 16) & 0x1FFu;
            const KeyRoute r = (scan > 0 && scan < g_char_routes.size()) ? g_char_routes[scan] : KeyRoute::Overlay;
            if (r == KeyRoute::Passthrough) {
                return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
            }
            if (r == KeyRoute::Rebind) return 0;
            if (wparam > 0 && wparam <= 0xFFFFu) {
                const uint32_t cp = g_surrogate_decoder.feed(static_cast<uint16_t>(wparam));
                if (cp != 0u) {
                    InputEvent ev{};
                    ev.kind = InputEvent::Kind::Char;
                    ev.ch = cp;
                    rt.push_input_event(ev);
                }
            } else if (wparam >= 0x10000u && wparam <= 0x10FFFFu) {
                g_surrogate_decoder.reset();
                InputEvent ev{};
                ev.kind = InputEvent::Kind::Char;
                ev.ch = static_cast<uint32_t>(wparam);
                rt.push_input_event(ev);
            }
            if (want_kbd || rt.want_text_input()) return 0;
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_UNICHAR: {
            if (wparam == UNICODE_NOCHAR) return TRUE;
            if (wparam > 0 && wparam <= 0x10FFFFu) {
                g_surrogate_decoder.reset();
                InputEvent ev{};
                ev.kind = InputEvent::Kind::Char;
                ev.ch = static_cast<uint32_t>(wparam);
                rt.push_input_event(ev);
            }
            if (want_kbd || rt.want_text_input()) return 0;
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        case WM_INPUT: {
            g_tracking_raw = true;
            RAWINPUT raw{};
            UINT sz = sizeof(raw);
            const UINT n = GetRawInputData(
                reinterpret_cast<HRAWINPUT>(lparam),
                RID_INPUT,
                &raw,
                &sz,
                sizeof(RAWINPUTHEADER));
            if (n >= sizeof(RAWINPUTHEADER) && n != static_cast<UINT>(-1)) {
                constexpr USHORT kMouseUpMask =
                    RI_MOUSE_LEFT_BUTTON_UP | RI_MOUSE_RIGHT_BUTTON_UP | RI_MOUSE_MIDDLE_BUTTON_UP |
                    RI_MOUSE_BUTTON_4_UP | RI_MOUSE_BUTTON_5_UP;
                if (raw.header.dwType == RIM_TYPEMOUSE && want_mouse &&
                    (raw.data.mouse.usButtonFlags & kMouseUpMask) == 0) {
                    return DefWindowProcW(hwnd, msg, wparam, lparam);
                }
                if (raw.header.dwType == RIM_TYPEKEYBOARD) {
                    const bool down = (raw.data.keyboard.Flags & RI_KEY_BREAK) == 0;
                    const uint16_t vk = raw.data.keyboard.VKey;
                    const bool reserved = (vk != 0 && (vk == rt.toggle_vk() || vk == rt.snapshot_vk()));
                    const KeyRoute r = route_key(rt, vk, true, down, active);
                    if (down && (reserved || r == KeyRoute::Rebind || (r == KeyRoute::Overlay && want_kbd))) {
                        return DefWindowProcW(hwnd, msg, wparam, lparam);
                    }
                }
            }
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
        }
        default:
            return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }
}

struct HookThreadArgs {
    OverlayRuntime* runtime;
    HookEngine*     hooks;
};

DWORD WINAPI overlay_hook_discovery_thread(LPVOID param) {
    auto* args = static_cast<HookThreadArgs*>(param);
    OverlayRuntime* rt = args->runtime;
    HookEngine* hooks = args->hooks;
    delete args;

    // 1. Arm Vulkan PE export-table patches early (harmless if PoE picks DX12).
    if (rt->should_stop_hook_thread() || !rt->is_enabled()) return 0;
    (void)vulkan_try_install_hooks();
    bool dx12_armed = false;

    // 2. Poll up to 90 s for dynamically loaded d3d12.dll, vulkan-1.dll, winevulkan.dll, and sl.interposer.dll.
    for (int i = 0; i < 900; ++i) {
        if (rt->should_stop_hook_thread() || !rt->is_enabled()) break;
        if (dx12_is_active() || vulkan_is_active()) break;

        if (GetModuleHandleW(L"vulkan-1.dll") != nullptr ||
            GetModuleHandleW(L"winevulkan.dll") != nullptr ||
            GetModuleHandleW(L"sl.interposer.dll") != nullptr) {
            if (rt->should_stop_hook_thread()) break;
            (void)vulkan_try_install_hooks();
        }
        if (!dx12_armed && GetModuleHandleW(L"d3d12.dll") != nullptr && GetModuleHandleW(L"dxgi.dll") != nullptr) {
            // Brief settle pause so PoE finishes initializing its DXGI/D3D12 modules.
            Sleep(250);
            if (rt->should_stop_hook_thread() || !rt->is_enabled()) break;
            dx12_armed = dx12_try_install_hooks(hooks);
            if (dx12_armed) {
                logger_logf("INFO", "[OVERLAY] DX12 swapchain hooks armed; awaiting first Present()");
            }
        }
        Sleep(100);
    }
    return 0;
}

#endif // _WIN32

} // namespace

uint32_t synthetic_modifier_bit(uint32_t vk) noexcept {
    switch (vk) {
        case 0x10u: case 0xA0u: return 1u << 0;  // VK_SHIFT, VK_LSHIFT
        case 0xA1u:             return 1u << 1;  // VK_RSHIFT
        case 0x11u: case 0xA2u: return 1u << 2;  // VK_CONTROL, VK_LCONTROL
        case 0xA3u:             return 1u << 3;  // VK_RCONTROL
        case 0x12u: case 0xA4u: return 1u << 4;  // VK_MENU, VK_LMENU
        case 0xA5u:             return 1u << 5;  // VK_RMENU
        default:                return 0u;
    }
}

uint32_t synthetic_modifier_mk(uint32_t held) noexcept {
    return ((held & 0x3u) ? 0x0004u : 0u)    // MK_SHIFT
         | ((held & 0xCu) ? 0x0008u : 0u);   // MK_CONTROL
}

void apply_synthetic_modifiers(uint8_t* key_state, uint32_t changed, uint32_t held) noexcept {
    static constexpr uint8_t kSided[6] = {0xA0u, 0xA1u, 0xA2u, 0xA3u, 0xA4u, 0xA5u};
    static constexpr uint8_t kGeneric[3] = {0x10u, 0x11u, 0x12u};
    for (uint32_t i = 0; i < 6u; ++i) {
        if (!(changed & (1u << i))) continue;
        uint8_t& k = key_state[kSided[i]];
        k = static_cast<uint8_t>((held & (1u << i)) ? (k | 0x80u) : (k & ~0x80u));
    }
    for (uint32_t g = 0; g < 3u; ++g) {
        if (!(changed & (3u << (2u * g)))) continue;
        uint8_t& k = key_state[kGeneric[g]];
        const bool down = ((key_state[kSided[2u * g]] | key_state[kSided[2u * g + 1u]]) & 0x80u) != 0;
        k = static_cast<uint8_t>(down ? (k | 0x80u) : (k & ~0x80u));
    }
}

int32_t map_win32_vk_to_imgui_key(uint32_t vk, bool is_extended) noexcept {
    switch (vk) {
        case 0x09u: return ImGuiKey_Tab;
        case 0x25u: return ImGuiKey_LeftArrow;
        case 0x27u: return ImGuiKey_RightArrow;
        case 0x26u: return ImGuiKey_UpArrow;
        case 0x28u: return ImGuiKey_DownArrow;
        case 0x21u: return ImGuiKey_PageUp;
        case 0x22u: return ImGuiKey_PageDown;
        case 0x24u: return ImGuiKey_Home;
        case 0x23u: return ImGuiKey_End;
        case 0x2Du: return ImGuiKey_Insert;
        case 0x2Eu: return ImGuiKey_Delete;
        case 0x08u: return ImGuiKey_Backspace;
        case 0x20u: return ImGuiKey_Space;
        case 0x0Du: return is_extended ? ImGuiKey_KeypadEnter : ImGuiKey_Enter;
        case 0x1Bu: return ImGuiKey_Escape;
        case 0xDEu: return ImGuiKey_Apostrophe;
        case 0xBCu: return ImGuiKey_Comma;
        case 0xBDu: return ImGuiKey_Minus;
        case 0xBEu: return ImGuiKey_Period;
        case 0xBFu: return ImGuiKey_Slash;
        case 0xBAu: return ImGuiKey_Semicolon;
        case 0xBBu: return ImGuiKey_Equal;
        case 0xDBu: return ImGuiKey_LeftBracket;
        case 0xDCu: return ImGuiKey_Backslash;
        case 0xDDu: return ImGuiKey_RightBracket;
        case 0xC0u: return ImGuiKey_GraveAccent;
        case 0xE2u: return ImGuiKey_Oem102;
        case 0x14u: return ImGuiKey_CapsLock;
        case 0x91u: return ImGuiKey_ScrollLock;
        case 0x90u: return ImGuiKey_NumLock;
        case 0x2Cu: return ImGuiKey_PrintScreen;
        case 0x13u: return ImGuiKey_Pause;
        case 0x10u:
        case 0xA0u: return ImGuiKey_LeftShift;
        case 0xA1u: return ImGuiKey_RightShift;
        case 0x11u:
        case 0xA2u: return ImGuiKey_LeftCtrl;
        case 0xA3u: return ImGuiKey_RightCtrl;
        case 0x12u:
        case 0xA4u: return ImGuiKey_LeftAlt;
        case 0xA5u: return ImGuiKey_RightAlt;
        case 0x5Bu: return ImGuiKey_LeftSuper;
        case 0x5Cu: return ImGuiKey_RightSuper;
        case 0x5Du: return ImGuiKey_Menu;        // VK_APPS
        case 0xA6u: return ImGuiKey_AppBack;     // VK_BROWSER_BACK
        case 0xA7u: return ImGuiKey_AppForward;  // VK_BROWSER_FORWARD
        case 0x60u: return ImGuiKey_Keypad0;
        case 0x61u: return ImGuiKey_Keypad1;
        case 0x62u: return ImGuiKey_Keypad2;
        case 0x63u: return ImGuiKey_Keypad3;
        case 0x64u: return ImGuiKey_Keypad4;
        case 0x65u: return ImGuiKey_Keypad5;
        case 0x66u: return ImGuiKey_Keypad6;
        case 0x67u: return ImGuiKey_Keypad7;
        case 0x68u: return ImGuiKey_Keypad8;
        case 0x69u: return ImGuiKey_Keypad9;
        case 0x6Eu: return ImGuiKey_KeypadDecimal;
        case 0x6Fu: return ImGuiKey_KeypadDivide;
        case 0x6Au: return ImGuiKey_KeypadMultiply;
        case 0x6Du: return ImGuiKey_KeypadSubtract;
        case 0x6Bu: return ImGuiKey_KeypadAdd;
        default: break;
    }
    if (vk >= '0' && vk <= '9') return static_cast<int32_t>(ImGuiKey_0 + (vk - '0'));
    if (vk >= 'A' && vk <= 'Z') return static_cast<int32_t>(ImGuiKey_A + (vk - 'A'));
    if (vk >= 0x70u && vk <= 0x87u) return static_cast<int32_t>(ImGuiKey_F1 + (vk - 0x70u)); // VK_F1..VK_F24
    return ImGuiKey_None;
}

namespace {
std::atomic<OverlayRuntime*> g_overlay_runtime_inst{nullptr};
}

// Heap-held for the same reason as the shim state: no destructor at process exit.
OverlayRuntime& OverlayRuntime::instance() {
#if defined(_WIN32)
    static OverlayRuntime* const inst = []() {
        auto* p = new OverlayRuntime;
        g_overlay_runtime_inst.store(p, std::memory_order_release);
        return p;
    }();
    return *inst;
#else
    static OverlayRuntime inst;
    g_overlay_runtime_inst.store(&inst, std::memory_order_release);
    return inst;
#endif
}

OverlayRuntime* OverlayRuntime::try_instance() noexcept {
    return g_overlay_runtime_inst.load(std::memory_order_acquire);
}

OverlayRuntime::~OverlayRuntime() {
    (void)shutdown();
}

float OverlayRuntime::compute_auto_scale(uint32_t display_height) noexcept {
    if (display_height == 0) return 1.0f;
    const float q = std::round((static_cast<float>(display_height) / 1080.0f) * 4.0f);
    return std::clamp(q, 4.0f, 16.0f) / 4.0f;
}

nm_status_t OverlayRuntime::get_state(nm_overlay_state_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size           = static_cast<uint32_t>(sizeof(nm_overlay_state_t));
    out_state->backend               = backend_.load(std::memory_order_acquire);
    out_state->initialized           = initialized_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->visible               = visible_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->want_capture_mouse    = want_mouse_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->want_capture_keyboard = want_keyboard_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->want_text_input       = want_text_input_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->failed                = failed_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->has_modal_alerts      = has_modal_alerts_.load(std::memory_order_acquire) ? 1u : 0u;
    out_state->display_width         = display_width_.load(std::memory_order_relaxed);
    out_state->display_height        = display_height_.load(std::memory_order_relaxed);
    out_state->effective_scale       = effective_scale_.load(std::memory_order_relaxed);
    out_state->fps                   = fps_.load(std::memory_order_relaxed);
    out_state->frame_ms              = frame_ms_.load(std::memory_order_relaxed);
    out_state->texture_count         = texture_count_.load(std::memory_order_relaxed);
    out_state->rendered_frames       = rendered_frames_.load(std::memory_order_relaxed);
    out_state->hwnd                  = hwnd_.load(std::memory_order_relaxed);
    out_state->dropped_events        = dropped_events_.load(std::memory_order_relaxed);
    return NM_OK;
}

nm_status_t OverlayRuntime::set_visible(int32_t visible) {
    const bool next = (visible != 0);
    const bool prev = visible_.exchange(next, std::memory_order_acq_rel);
    if (!next) {
        want_mouse_.store(false, std::memory_order_release);
        want_keyboard_.store(false, std::memory_order_release);
        want_text_input_.store(false, std::memory_order_release);
    }
    if (prev != next) {
        const uint8_t v = next ? 1u : 0u;
        push_event(EvtKind::VisibilityChanged, 0, 0, &v, 1);
    }
    return NM_OK;
}

nm_status_t OverlayRuntime::set_config(const nm_overlay_config_t* cfg) {
    if (!cfg || cfg->struct_size < sizeof(nm_overlay_config_t)) return NM_ERR_INVALID_ARG;
    toggle_vk_.store(cfg->toggle_vk, std::memory_order_release);
    snapshot_vk_.store(cfg->snapshot_vk, std::memory_order_release);
    float s = cfg->scale_override;
    if (s != 0.0f) {
        s = std::clamp(s, 0.5f, 4.0f);
    }
    scale_override_.store(s, std::memory_order_release);
    opaque_bg_.store(cfg->opaque_background != 0, std::memory_order_release);
    enabled_.store(cfg->enabled != 0, std::memory_order_release);
    has_modal_alerts_.store(cfg->has_modal_alerts != 0, std::memory_order_release);
    if (cfg->ini_path_utf8 != nullptr) {
        std::lock_guard<std::mutex> lock(config_mutex_);
        if (ini_path_ != cfg->ini_path_utf8) {
            ini_path_ = cfg->ini_path_utf8;
            ini_path_dirty_ = true;
        }
    }
    return NM_OK;
}

nm_status_t OverlayRuntime::submit_frame(const uint8_t* cmd_bytes, uint32_t cmd_len, uint64_t frame_seq) {
    if (cmd_len > kMaxCmdBytes) return NM_ERR_PAYLOAD_TOO_LARGE;
    if (cmd_len > 0 && !cmd_bytes) return NM_ERR_INVALID_ARG;
    if (cmd_len > 0 && cmd_len < 8) return NM_ERR_INVALID_ARG;
    if (cmd_len >= 8) {
        uint32_t magic = 0;
        std::memcpy(&magic, cmd_bytes, sizeof(magic));
        if (magic != kCmdMagic) return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(cmd_mutex_);
    submitted_cmds_.assign(cmd_bytes, cmd_bytes + cmd_len);
    submitted_seq_ = frame_seq;
    return NM_OK;
}

nm_status_t OverlayRuntime::poll_events(uint8_t* out_bytes, uint32_t capacity, uint32_t* out_len) {
    if (!out_len) return NM_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(evt_mutex_);
    const size_t avail = event_buf_.size();
    if (avail == 0) {
        *out_len = 0;
        return NM_OK;
    }
    if (!out_bytes || capacity < avail) {
        *out_len = static_cast<uint32_t>(avail);
        return NM_ERR_BUFFER_TOO_SMALL;
    }
    std::memcpy(out_bytes, event_buf_.data(), avail);
    *out_len = static_cast<uint32_t>(avail);
    event_buf_.clear();
    return NM_OK;
}

nm_status_t OverlayRuntime::upload_texture(uint32_t texture_id, uint32_t width, uint32_t height, const uint8_t* rgba_pixels) {
    if (texture_id == 0 || width == 0 || height == 0 || !rgba_pixels) return NM_ERR_INVALID_ARG;
    if (width > kMaxTextureDim || height > kMaxTextureDim) return NM_ERR_PAYLOAD_TOO_LARGE;
    const uint64_t byte_count = static_cast<uint64_t>(width) * static_cast<uint64_t>(height) * 4ull;
    if (byte_count > 64ull * 1024ull * 1024ull) return NM_ERR_PAYLOAD_TOO_LARGE;

    PendingTextureOp op{};
    op.texture_id = texture_id;
    op.width = width;
    op.height = height;
    op.destroy = false;
    op.rgba.assign(rgba_pixels, rgba_pixels + static_cast<size_t>(byte_count));

    std::lock_guard<std::mutex> lock(tex_mutex_);
    if (tracked_texture_ids_.find(texture_id) == tracked_texture_ids_.end()) {
        if (tracked_texture_ids_.size() >= kMaxTextureCount) {
            return NM_ERR_QUEUE_FULL;
        }
        tracked_texture_ids_.insert(texture_id);
    }
    // Coalesce pending ops for the same texture_id so rapid updates never bloat RAM.
    pending_textures_.erase(
        std::remove_if(pending_textures_.begin(), pending_textures_.end(),
            [texture_id](const PendingTextureOp& p) { return p.texture_id == texture_id; }),
        pending_textures_.end());
    pending_textures_.push_back(std::move(op));
    return NM_OK;
}

nm_status_t OverlayRuntime::destroy_texture(uint32_t texture_id) {
    if (texture_id == 0) return NM_ERR_INVALID_ARG;
    PendingTextureOp op{};
    op.texture_id = texture_id;
    op.destroy = true;

    std::lock_guard<std::mutex> lock(tex_mutex_);
    tracked_texture_ids_.erase(texture_id);
    const bool already_queued_destroy = std::any_of(
        pending_textures_.begin(), pending_textures_.end(),
        [texture_id](const PendingTextureOp& p) { return p.texture_id == texture_id && p.destroy; });
    if (already_queued_destroy) {
        return NM_OK;
    }
    pending_textures_.erase(
        std::remove_if(pending_textures_.begin(), pending_textures_.end(),
            [texture_id](const PendingTextureOp& p) { return p.texture_id == texture_id; }),
        pending_textures_.end());
    pending_textures_.push_back(std::move(op));
    return NM_OK;
}

void OverlayRuntime::prune_expired_completed_shots_locked() {
    const auto cutoff = std::chrono::steady_clock::now() - std::chrono::seconds(60);
    while (!completed_shots_.empty() &&
           completed_shots_.front().completed_at != std::chrono::steady_clock::time_point{} &&
           completed_shots_.front().completed_at < cutoff) {
        const size_t sz = completed_shots_.front().rgba.size();
        completed_shot_bytes_ = (completed_shot_bytes_ >= sz) ? (completed_shot_bytes_ - sz) : 0u;
        completed_shots_.pop_front();
    }
}

nm_status_t OverlayRuntime::request_screenshot(int32_t include_overlay, uint64_t* out_request_id) {
    if (!out_request_id) return NM_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(shot_mutex_);
    prune_expired_completed_shots_locked();
    if (pending_shots_.size() >= kMaxPendingScreenshots) {
        return NM_ERR_QUEUE_FULL;
    }
    const uint64_t id = next_shot_id_++;
    pending_shots_.push_back(ScreenshotRequest{id, include_overlay != 0});
    *out_request_id = id;
    return NM_OK;
}

nm_status_t OverlayRuntime::read_screenshot(
    uint64_t  request_id,
    uint32_t* out_width,
    uint32_t* out_height,
    uint8_t*  out_rgba,
    uint32_t  capacity,
    uint32_t* out_len) {
    if (!out_len) return NM_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(shot_mutex_);
    prune_expired_completed_shots_locked();
    auto it = std::find_if(completed_shots_.begin(), completed_shots_.end(),
        [request_id](const CompletedScreenshot& s) { return s.id == request_id; });
    if (it == completed_shots_.end()) {
        const bool is_in_flight = (request_id != 0 && request_id == in_flight_shot_id_);
        const bool is_pending = std::any_of(pending_shots_.begin(), pending_shots_.end(),
            [request_id](const ScreenshotRequest& r) { return r.request_id == request_id; });
        *out_len = 0;
        return (is_in_flight || is_pending) ? NM_ERR_NOT_FOUND : NM_ERR_INVALID_ARG;
    }
    if (!it->ok) {
        *out_len = 0;
        const size_t sz = it->rgba.size();
        completed_shot_bytes_ = (completed_shot_bytes_ >= sz) ? (completed_shot_bytes_ - sz) : 0u;
        completed_shots_.erase(it);
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    if (it->rgba.size() > kMaxSingleScreenshotBytes) {
        *out_len = 0;
        const size_t sz = it->rgba.size();
        completed_shot_bytes_ = (completed_shot_bytes_ >= sz) ? (completed_shot_bytes_ - sz) : 0u;
        completed_shots_.erase(it);
        return NM_ERR_PAYLOAD_TOO_LARGE;
    }
    if (out_width) *out_width = it->width;
    if (out_height) *out_height = it->height;
    const size_t n = it->rgba.size();
    *out_len = static_cast<uint32_t>(n);
    if (!out_rgba || capacity < n) {
        return NM_ERR_BUFFER_TOO_SMALL;
    }
    if (n > 0) {
        std::memcpy(out_rgba, it->rgba.data(), n);
    }
    completed_shot_bytes_ = (completed_shot_bytes_ >= n) ? (completed_shot_bytes_ - n) : 0u;
    completed_shots_.erase(it);
    return NM_OK;
}

nm_status_t OverlayRuntime::set_window_mode(int32_t mode, int32_t width, int32_t height) {
#if defined(_WIN32)
    auto* hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(hwnd_.load(std::memory_order_acquire)));
    if (mode < NM_OVERLAY_WIN_RESTORE || mode > NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF) return NM_ERR_INVALID_ARG;
    if (!hwnd || !IsWindow(hwnd)) return NM_ERR_NOT_INITIALIZED;
    if (mode == NM_OVERLAY_WIN_VIRTUAL_FOCUS || mode == NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF) {
        // Applied on the window thread and waited for, so the caller learns whether anything could be redirected.
        // The handler applies the last request, not the message's; a request that timed out is posted again, so it
        // still ends in the state asked for last once the thread pumps. It may overtake a posted kWmLeceWindowCtl (focus/restore).
        const bool on = mode == NM_OVERLAY_WIN_VIRTUAL_FOCUS;
        DWORD_PTR result = 0;
        static std::mutex vf_request_mutex;
        std::unique_lock<std::mutex> request_lock(vf_request_mutex, std::defer_lock); // held through the result
        if (GetWindowThreadProcessId(hwnd, nullptr) == GetCurrentThreadId()) {
            // On the window thread: apply directly. Waiting for another caller's send here would stall the pump.
            virtual_focus_wanted_.store(on, std::memory_order_release);
            result = handle_virtual_focus_message(hwnd);
        } else {
            // One request at a time from other threads, so concurrent on/off callers get the answer for their own
            // request; the applied-on bit still catches a window-thread request that overtook this one.
            request_lock.lock();
            virtual_focus_wanted_.store(on, std::memory_order_release);
            if (!SendMessageTimeoutW(hwnd, kWmLeceVirtualFocus, 0, 0, SMTO_ABORTIFHUNG, 2000, &result)) {
                // Window thread busy or hung. A timed-out send is dropped, so post it: the handler applies the last
                // request (virtual_focus_wanted_) once the thread pumps again.
                PostMessageW(hwnd, kWmLeceVirtualFocus, 0, 0);
                return NM_ERR_NOT_INITIALIZED;
            }
        }
        if ((result & kVfHandled) == 0) {
            // Our subclass did not answer (window no longer ours, or a broken subclass chain above us). Off must
            // still end it: nothing else would.
            if (on) return NM_ERR_NOT_INITIALIZED;
            std::lock_guard<std::mutex> lock(g_wndproc_mutex);
            if (virtual_focus_wanted_.load(std::memory_order_acquire)) return NM_ERR_NOT_INITIALIZED; // overtaken by on
            // Tell the window it was really on for, not the one this call started with.
            end_virtual_focus(static_cast<HWND>(virtual_focus_window()), "off (no subclass answered)");
            return NM_OK;
        }
        const bool applied_on = (result & kVfAppliedOn) != 0;
        if (applied_on != on) return NM_ERR_NOT_INITIALIZED; // overtaken by another request
        return (on && (result & ~(kVfAppliedOn | kVfHandled)) == 0) ? NM_ERR_SYMBOL_NOT_FOUND : NM_OK;
    }
    {
        std::lock_guard<std::mutex> lock(win_ctl_mutex_);
        pending_win_mode_ = mode;
        pending_win_w_ = width;
        pending_win_h_ = height;
    }
    PostMessageW(hwnd, kWmLeceWindowCtl, 0, 0);
    return NM_OK;
#else
    (void)mode; (void)width; (void)height;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t OverlayRuntime::send_input(uint32_t kind, uint32_t code, int32_t x, int32_t y, int32_t delta) {
#if defined(_WIN32)
    auto* hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(hwnd_.load(std::memory_order_acquire)));
    if (!hwnd || !IsWindow(hwnd)) return NM_ERR_NOT_INITIALIZED;
    const LPARAM lp = MAKELPARAM(static_cast<int16_t>(x), static_cast<int16_t>(y));
    const UINT scan = MapVirtualKeyW(code, MAPVK_VK_TO_VSC);
    const LPARAM key_down_lp = static_cast<LPARAM>(1u | ((scan & 0xFFu) << 16));
    const LPARAM key_up_lp   = static_cast<LPARAM>(1u | ((scan & 0xFFu) << 16) | (1u << 30) | (1u << 31));

    // Held control-plane modifiers: the game thread's key state follows them, mouse messages carry MK_SHIFT/MK_CONTROL.
    std::lock_guard<std::mutex> lock(send_input_mutex_);
    bool subclassed = false;  // only our subclass applies kWmLeceKeyState; elsewhere behave as before (no MK_ bits)
    {
        std::lock_guard<std::mutex> wlock(g_wndproc_mutex);
        subclassed = g_subclassed_wndprocs.find(hwnd) != g_subclassed_wndprocs.end();
    }
    const auto hwnd_id = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd));
    if (synthetic_mods_hwnd_ != hwnd_id) {
        // Held modifiers belong to one window; a window change not seen by attach_window (set_backend_info) ends them.
        release_synthetic_mods_locked();
        synthetic_mods_hwnd_ = hwnd_id;
    }
    const uint32_t mod_bit = subclassed ? synthetic_modifier_bit(code) : 0u;
    auto set_mod = [&](bool down) {
        if (mod_bit == 0u) return;
        synthetic_mods_ = down ? (synthetic_mods_ | mod_bit) : (synthetic_mods_ & ~mod_bit);
        PostMessageW(hwnd, kWmLeceKeyState, mod_bit, static_cast<LPARAM>(synthetic_mods_));
    };
    // Re-apply held modifiers ahead of a mouse message: the thread's key state may have been resynced since
    // (the user released the real key, focus changed). Only held keys are touched.
    auto reassert = [&] {
        if (synthetic_mods_ != 0u) {
            PostMessageW(hwnd, kWmLeceKeyState, synthetic_mods_, static_cast<LPARAM>(synthetic_mods_));
        }
    };
    const WPARAM mk = subclassed ? synthetic_modifier_mk(synthetic_mods_) : 0u;
    const auto send_kind = static_cast<InputSendKind>(kind);
    const bool is_mouse_input = kind >= static_cast<uint32_t>(InputSendKind::MouseMove) &&
                                kind <= static_cast<uint32_t>(InputSendKind::MouseWheel);
    const bool is_non_mod_key = mod_bit == 0u &&
                                (send_kind == InputSendKind::KeyDown || send_kind == InputSendKind::KeyPress);
    if (subclassed && (is_mouse_input || is_non_mod_key)) {
        reassert();
    }

    switch (static_cast<InputSendKind>(kind)) {
        case InputSendKind::KeyDown:
            set_mod(true);
            PostMessageW(hwnd, WM_KEYDOWN, code, key_down_lp);
            return NM_OK;
        case InputSendKind::KeyUp:
            set_mod(false);
            PostMessageW(hwnd, WM_KEYUP, code, key_up_lp);
            return NM_OK;
        case InputSendKind::KeyPress:
            set_mod(true);
            PostMessageW(hwnd, WM_KEYDOWN, code, key_down_lp);
            set_mod(false);
            PostMessageW(hwnd, WM_KEYUP, code, key_up_lp);
            return NM_OK;
        case InputSendKind::Char:
            if (code >= 0x10000u && code <= 0x10FFFFu) {
                const uint32_t adj = code - 0x10000u;
                const WPARAM hi = static_cast<WPARAM>(0xD800u + (adj >> 10));
                const WPARAM lo = static_cast<WPARAM>(0xDC00u + (adj & 0x3FFu));
                PostMessageW(hwnd, WM_CHAR, hi, 1);
                PostMessageW(hwnd, WM_CHAR, lo, 1);
            } else {
                PostMessageW(hwnd, WM_CHAR, code, 1);
            }
            return NM_OK;
        case InputSendKind::MouseMove:
            PostMessageW(hwnd, WM_MOUSEMOVE, mk, lp);
            return NM_OK;
        case InputSendKind::MouseDown: {
            UINT m = (code == 2) ? WM_RBUTTONDOWN : ((code == 3) ? WM_MBUTTONDOWN : WM_LBUTTONDOWN);
            WPARAM w = (code == 2) ? MK_RBUTTON : ((code == 3) ? MK_MBUTTON : MK_LBUTTON);
            PostMessageW(hwnd, WM_MOUSEMOVE, mk, lp);
            PostMessageW(hwnd, m, w | mk, lp);
            return NM_OK;
        }
        case InputSendKind::MouseUp: {
            UINT m = (code == 2) ? WM_RBUTTONUP : ((code == 3) ? WM_MBUTTONUP : WM_LBUTTONUP);
            PostMessageW(hwnd, WM_MOUSEMOVE, mk, lp);
            PostMessageW(hwnd, m, mk, lp);
            return NM_OK;
        }
        case InputSendKind::MouseClick: {
            UINT md = (code == 2) ? WM_RBUTTONDOWN : ((code == 3) ? WM_MBUTTONDOWN : WM_LBUTTONDOWN);
            UINT mu = (code == 2) ? WM_RBUTTONUP   : ((code == 3) ? WM_MBUTTONUP   : WM_LBUTTONUP);
            WPARAM w = (code == 2) ? MK_RBUTTON : ((code == 3) ? MK_MBUTTON : MK_LBUTTON);
            PostMessageW(hwnd, WM_MOUSEMOVE, mk, lp);
            PostMessageW(hwnd, md, w | mk, lp);
            PostMessageW(hwnd, mu, mk, lp);
            return NM_OK;
        }
        case InputSendKind::MouseWheel: {
            POINT pt{x, y};
            ClientToScreen(hwnd, &pt);
            PostMessageW(hwnd, WM_MOUSEWHEEL, MAKEWPARAM(static_cast<WORD>(mk), static_cast<int16_t>(delta)), MAKELPARAM(pt.x, pt.y));
            return NM_OK;
        }
        default:
            return NM_ERR_INVALID_ARG;
    }
#else
    (void)kind; (void)code; (void)x; (void)y; (void)delta;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

void OverlayRuntime::start_live_hooks(HookEngine* hooks) {
#if defined(_WIN32)
    if (hook_thread_ != nullptr) {
        HANDLE existing = static_cast<HANDLE>(hook_thread_);
        if (WaitForSingleObject(existing, 0) != WAIT_OBJECT_0) {
            return;
        }
        CloseHandle(existing);
        hook_thread_ = nullptr;
    }
    wchar_t env[16] = {};
    if (GetEnvironmentVariableW(L"LECE_DISABLE_OVERLAY", env, 16) > 0 && env[0] == L'1') {
        logger_logf("INFO", "[OVERLAY] LECE_DISABLE_OVERLAY=1; skipping ImGui swapchain hooks");
        enabled_.store(false, std::memory_order_release);
        return;
    }
    enabled_.store(true, std::memory_order_release);
    hooks_ref_ = hooks;
    stop_hook_thread_.store(false, std::memory_order_release);
    auto* args = new HookThreadArgs{this, hooks};
    HANDLE h = CreateThread(nullptr, 0, overlay_hook_discovery_thread, args, 0, nullptr);
    if (!h) {
        delete args;
        logger_logf("ERROR", "[OVERLAY] Failed to spawn hook discovery thread");
        return;
    }
    hook_thread_ = h;
#else
    (void)hooks;
#endif
}

bool OverlayRuntime::shutdown(bool in_loader_lock) {
    stop_hook_thread_.store(true, std::memory_order_release);
    enabled_.store(false, std::memory_order_release);
#if defined(_WIN32)
    if (in_loader_lock) {
        // Under LdrpLoaderLock (DllMain DLL_PROCESS_DETACH), never wait on worker threads,
        // call SendMessageW/SetWindowLongPtrW, or run hook teardown (SuspendThread).
        backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
        initialized_.store(false, std::memory_order_release);
        return false;
    }
    if (hook_thread_ != nullptr) {
        HANDLE h = static_cast<HANDLE>(hook_thread_);
        const DWORD wait_rc = WaitForSingleObject(h, hook_shutdown_wait_ms_);
        if (wait_rc != WAIT_OBJECT_0) {
            HMODULE pinned = nullptr;
            (void)GetModuleHandleExA(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCSTR>(&overlay_hook_discovery_thread),
                &pinned);
            // Discovery thread is still running and may still touch hooks_ref_ / backends;
            // keep hook_thread_ and hooks_ref_ intact and skip backend teardown to avoid races/UAF.
            backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
            initialized_.store(false, std::memory_order_release);
            return false;
        }
        CloseHandle(h);
        hook_thread_ = nullptr;
    }
    detach_window();
    dx12_shutdown(hooks_ref_);
    vulkan_shutdown();
#else
    if (in_loader_lock) {
        backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
        initialized_.store(false, std::memory_order_release);
        return false;
    }
#endif
    hooks_ref_ = nullptr;
    {
        std::lock_guard<std::mutex> lock(shot_mutex_);
        pending_shots_.clear();
        completed_shots_.clear();
        completed_shot_bytes_ = 0u;
        in_flight_shot_id_ = 0u;
    }
    destroy_imgui_context();
    backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
    initialized_.store(false, std::memory_order_release);
    enabled_.store(true, std::memory_order_release);
    return true;
}

#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
void OverlayRuntime::set_hook_thread_for_tests(void* thread_handle, uint32_t shutdown_wait_ms) {
    hook_thread_ = thread_handle;
    hook_shutdown_wait_ms_ = shutdown_wait_ms;
}
#endif

void OverlayRuntime::reset_for_tests() {
    destroy_imgui_context();
    backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
    initialized_.store(false, std::memory_order_release);
    failed_.store(false, std::memory_order_release);
    enabled_.store(true, std::memory_order_release);
    visible_.store(false, std::memory_order_release);
    opaque_bg_.store(true, std::memory_order_release);
    has_modal_alerts_.store(false, std::memory_order_release);
    has_interactive_windows_.store(false, std::memory_order_release);
    want_mouse_.store(false, std::memory_order_release);
    want_keyboard_.store(false, std::memory_order_release);
    want_text_input_.store(false, std::memory_order_release);
    capturing_hotkey_.store(false, std::memory_order_release);
    virtual_focus_wanted_.store(false, std::memory_order_release);
    toggle_vk_.store(0x2Du, std::memory_order_release);
    snapshot_vk_.store(0x24u, std::memory_order_release);
    scale_override_.store(0.0f, std::memory_order_release);
    effective_scale_.store(1.0f, std::memory_order_release);
    fps_.store(0.0f, std::memory_order_release);
    frame_ms_.store(0.0f, std::memory_order_release);
    display_width_.store(0, std::memory_order_release);
    display_height_.store(0, std::memory_order_release);
    texture_count_.store(0, std::memory_order_release);
    rendered_frames_.store(0, std::memory_order_release);
    hwnd_.store(0, std::memory_order_release);
    dropped_events_.store(0, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(send_input_mutex_);
        synthetic_mods_ = 0;
        synthetic_mods_hwnd_ = 0;
    }
    {
        std::lock_guard<std::mutex> lock(cmd_mutex_);
        submitted_cmds_.clear();
        render_cmds_.clear();
        submitted_seq_ = 0;
        last_replayed_seq_ = UINT64_MAX;
    }
    {
        std::lock_guard<std::mutex> lock(evt_mutex_);
        event_buf_.clear();
    }
    {
        std::lock_guard<std::mutex> lock(input_mutex_);
        input_queue_.clear();
    }
    {
        std::lock_guard<std::mutex> lock(hotkey_mutex_);
        passthrough_vks_.clear();
    }
    {
        std::lock_guard<std::mutex> lock(tex_mutex_);
        pending_textures_.clear();
        tracked_texture_ids_.clear();
    }
    {
        std::lock_guard<std::mutex> lock(shot_mutex_);
        pending_shots_.clear();
        completed_shots_.clear();
        completed_shot_bytes_ = 0u;
        in_flight_shot_id_ = 0u;
    }
    {
        std::lock_guard<std::mutex> lock(config_mutex_);
        ini_path_.clear();
        ini_path_dirty_ = false;
    }
    input_text_buffers_.clear();
    input_text_use_seq_ = 0;
    canvas_sizes_.clear();
    layout_cache_.clear();
    clipper_heights_.clear();
    clipper_ranges_.clear();
    staging_font_chunks_.clear();
    registered_fonts_.clear();
    active_input_widget_id_ = 0;
    mouse_cursor_.store(0, std::memory_order_relaxed);
}

bool OverlayRuntime::materialize_font_in_atlas(RegisteredFont& rf) {
    if (!imgui_ctx_ || !rf.committed || rf.font_ptr != nullptr) return rf.font_ptr != nullptr;
    if (!is_valid_ttf_or_otf(rf.ttf_bytes)) return false;

    ImGuiIO& io = ImGui::GetIO();
    if (io.Fonts->Locked) return false;

    ImFontConfig cfg{};
    cfg.FontDataOwnedByAtlas = false;
    cfg.PixelSnapH = true;
    cfg.MergeMode = rf.merge_mode && (io.Fonts->Fonts.Size > 0);

    static const ImWchar kIconRanges[] = {0xE000u, 0xF8FFu, 0u};
    const ImWchar* ranges = nullptr;
    if (rf.custom_ranges[0] != 0 && rf.custom_ranges[1] >= rf.custom_ranges[0]) {
        ranges = reinterpret_cast<const ImWchar*>(rf.custom_ranges);
    } else {
        switch (static_cast<FontGlyphRange>(rf.glyph_range)) {
            case FontGlyphRange::Latin:             ranges = io.Fonts->GetGlyphRangesDefault(); break;
            case FontGlyphRange::Cyrillic:          ranges = io.Fonts->GetGlyphRangesCyrillic(); break;
            case FontGlyphRange::Greek:             ranges = io.Fonts->GetGlyphRangesGreek(); break;
            case FontGlyphRange::Japanese:          ranges = io.Fonts->GetGlyphRangesJapanese(); break;
            case FontGlyphRange::Korean:            ranges = io.Fonts->GetGlyphRangesKorean(); break;
            case FontGlyphRange::ChineseSimplified: ranges = io.Fonts->GetGlyphRangesChineseFull(); break;
            case FontGlyphRange::ChineseFull:       ranges = io.Fonts->GetGlyphRangesChineseFull(); break;
            case FontGlyphRange::Thai:              ranges = io.Fonts->GetGlyphRangesThai(); break;
            case FontGlyphRange::Vietnamese:        ranges = io.Fonts->GetGlyphRangesVietnamese(); break;
            case FontGlyphRange::Icons:             ranges = kIconRanges; break;
            case FontGlyphRange::Default:
            default:                                ranges = nullptr; break;
        }
    }

    float sz = std::clamp(rf.size_pixels > 0.0f ? rf.size_pixels : 16.0f, 6.0f, 128.0f);
    if (cfg.MergeMode && !io.Fonts->Fonts.empty() &&
        (io.Fonts->Fonts.back()->Flags & ImFontFlags_ImplicitRefSize) != 0) {
        sz = 0.0f;
    }
    rf.font_ptr = io.Fonts->AddFontFromMemoryTTF(
        rf.ttf_bytes.data(),
        static_cast<int>(rf.ttf_bytes.size()),
        sz,
        &cfg,
        ranges);
    return rf.font_ptr != nullptr;
}

void OverlayRuntime::rebuild_registered_fonts() {
    if (!imgui_ctx_) return;
    ImGuiIO& io = ImGui::GetIO();
    if (io.Fonts->Locked) return;
    // Materialize in deterministic font_id order so MergeMode fonts attach predictably.
    std::vector<uint32_t> ids;
    ids.reserve(registered_fonts_.size());
    for (const auto& kv : registered_fonts_) {
        if (kv.second.committed && kv.second.font_ptr == nullptr) ids.push_back(kv.first);
    }
    std::sort(ids.begin(), ids.end());
    for (uint32_t id : ids) {
        auto it = registered_fonts_.find(id);
        if (it != registered_fonts_.end()) materialize_font_in_atlas(it->second);
    }
}

void OverlayRuntime::sync_font_atlas_before_new_frame() {
    if (!imgui_ctx_) return;
    ImGuiIO& io = ImGui::GetIO();
    if (io.Fonts->Locked) return;

    if (font_atlas_dirty_) {
        // Rebuild atlas cleanly before NewFrame() so no font is currently bound,
        // MergeMode fonts never remove the host/default font, and retired TTF buffers
        // stay alive until io.Fonts->Clear() drops every source pointer referencing them.
        io.Fonts->Clear();
        io.FontDefault = nullptr;

        ImFontConfig font_cfg{};
        font_cfg.PixelSnapH = true;
        font_cfg.SizePixels = 13.0f;
        io.Fonts->AddFontDefaultVector(&font_cfg);

        for (auto& kv : registered_fonts_) {
            kv.second.font_ptr = nullptr;
        }
        font_atlas_dirty_ = false;
        rebuild_registered_fonts();
        retired_font_bytes_.clear();
        return;
    }

    rebuild_registered_fonts();
}

void OverlayRuntime::process_font_op_commit(
    uint32_t font_id,
    float size_px,
    uint8_t glyph_range,
    bool merge_mode,
    uint32_t custom_min,
    uint32_t custom_max) {
    if (font_id == 0) return;
    auto sit = staging_font_chunks_.find(font_id);
    if (sit == staging_font_chunks_.end()) {
        push_event(EvtKind::FontFailed, 2u, font_id);
        return;
    }
    std::vector<uint8_t> bytes = std::move(sit->second);
    staging_font_chunks_.erase(sit);
    if (!is_valid_ttf_or_otf(bytes)) {
        logger_logf("WARN", "[OVERLAY] Font %u rejected: invalid TTF/OTF data or size (%zu bytes)",
                    font_id, bytes.size());
        push_event(EvtKind::FontFailed, 2u, font_id);
        return;
    }
    if (registered_fonts_.find(font_id) == registered_fonts_.end() && registered_fonts_.size() >= kMaxRegisteredFonts) {
        logger_logf("WARN", "[OVERLAY] Font limit reached (%u). Font %u refused.", kMaxRegisteredFonts, font_id);
        push_event(EvtKind::FontFailed, 1u, font_id);
        return;
    }

    auto& existing = registered_fonts_[font_id];
    const bool replacing = existing.committed;
    if (replacing && !existing.ttf_bytes.empty()) {
        // Retain old font bytes until sync_font_atlas_before_new_frame() clears io.Fonts.
        retired_font_bytes_.push_back(std::move(existing.ttf_bytes));
    }
    existing.ttf_bytes = std::move(bytes);
    existing.size_pixels = std::clamp(size_px > 0.0f ? size_px : 16.0f, 6.0f, 128.0f);
    existing.glyph_range = glyph_range;
    existing.merge_mode = merge_mode;
    if (custom_min > 0u && custom_max >= custom_min && custom_max <= 0xFFFFu) {
        existing.custom_ranges[0] = static_cast<uint16_t>(custom_min);
        existing.custom_ranges[1] = static_cast<uint16_t>(custom_max);
        existing.custom_ranges[2] = 0u;
    } else {
        existing.custom_ranges[0] = existing.custom_ranges[1] = existing.custom_ranges[2] = 0u;
    }
    existing.committed = true;

    if (replacing) {
        // Never RemoveFont() mid-frame or on a borrowed MergeMode ImFont*; defer full rebuild.
        existing.font_ptr = nullptr;
        font_atlas_dirty_ = true;
    } else if (!font_atlas_dirty_ && imgui_ctx_ && !ImGui::GetIO().Fonts->Locked) {
        materialize_font_in_atlas(existing);
    }
}

void OverlayRuntime::process_font_op_file(
    uint32_t font_id,
    float size_px,
    uint8_t glyph_range,
    bool merge_mode,
    uint32_t custom_min,
    uint32_t custom_max,
    const std::string& utf8_path) {
    if (font_id == 0 || utf8_path.empty()) return;
    if (registered_fonts_.find(font_id) == registered_fonts_.end() && registered_fonts_.size() >= kMaxRegisteredFonts) {
        logger_logf("WARN", "[OVERLAY] Font limit reached (%u). Font %u ('%s') refused.",
                    kMaxRegisteredFonts, font_id, utf8_path.c_str());
        push_event(EvtKind::FontFailed, 1u, font_id);
        return;
    }

    std::error_code ec;
    const std::filesystem::path fpath(std::u8string_view(
        reinterpret_cast<const char8_t*>(utf8_path.data()), utf8_path.size()));
    const auto fsize = std::filesystem::file_size(fpath, ec);
    if (ec || fsize <= 100u || fsize > kMaxFontBytes) {
        logger_logf("WARN", "[OVERLAY] Font %u file invalid or unreadable: '%s'", font_id, utf8_path.c_str());
        push_event(EvtKind::FontFailed, ec ? 3u : 2u, font_id);
        return;
    }

    std::ifstream ifs(fpath, std::ios::binary);
    if (!ifs) {
        logger_logf("WARN", "[OVERLAY] Font %u failed to open file: '%s'", font_id, utf8_path.c_str());
        push_event(EvtKind::FontFailed, 3u, font_id);
        return;
    }
    std::vector<uint8_t> bytes(static_cast<size_t>(fsize));
    if (!ifs.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()))) {
        logger_logf("WARN", "[OVERLAY] Font %u failed to read file: '%s'", font_id, utf8_path.c_str());
        push_event(EvtKind::FontFailed, 3u, font_id);
        return;
    }

    staging_font_chunks_[font_id] = std::move(bytes);
    process_font_op_commit(font_id, size_px, glyph_range, merge_mode, custom_min, custom_max);
}

void OverlayRuntime::process_font_op_destroy(uint32_t font_id) {
    staging_font_chunks_.erase(font_id);
    auto it = registered_fonts_.find(font_id);
    if (it == registered_fonts_.end()) return;
    if (!it->second.ttf_bytes.empty()) {
        // Keep font bytes alive until sync_font_atlas_before_new_frame() clears io.Fonts (prevents UAF).
        retired_font_bytes_.push_back(std::move(it->second.ttf_bytes));
    }
    registered_fonts_.erase(it);
    font_atlas_dirty_ = true;
}

void OverlayRuntime::ensure_imgui_context() {
    if (imgui_ctx_) {
        ImGui::SetCurrentContext(imgui_ctx_);
        if (implot_ctx_) ImPlot::SetCurrentContext(implot_ctx_);
        return;
    }
    IMGUI_CHECKVERSION();
    imgui_ctx_ = ImGui::CreateContext();
    ImGui::SetCurrentContext(imgui_ctx_);
    implot_ctx_ = ImPlot::CreateContext();
    ImPlot::SetCurrentContext(implot_ctx_);

    ImGuiIO& io = ImGui::GetIO();
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard;
    io.IniFilename = nullptr; // Managed explicitly once ini_path_ is configured.
    io.LogFilename = nullptr;

    // U5 crispness: embedded scalable ProggyForever vector font with explicit 13px ref size
    // (avoids ImFontFlags_ImplicitRefSize so MergeMode custom fonts merge cleanly).
    ImFontConfig font_cfg{};
    font_cfg.PixelSnapH = true;
    font_cfg.SizePixels = 13.0f;
    io.Fonts->AddFontDefaultVector(&font_cfg);

    applied_scale_ = 0.0f;
    apply_theme_and_scale(1.0f, opaque_bg_.load(std::memory_order_acquire));
    rebuild_registered_fonts();
}

void OverlayRuntime::destroy_imgui_context() {
    if (implot_ctx_) {
        ImPlot::DestroyContext(implot_ctx_);
        implot_ctx_ = nullptr;
    }
    if (imgui_ctx_) {
        ImGui::DestroyContext(imgui_ctx_);
        imgui_ctx_ = nullptr;
    }
    for (auto& kv : registered_fonts_) {
        kv.second.font_ptr = nullptr;
    }
    staging_font_chunks_.clear();
    retired_font_bytes_.clear();
    font_atlas_dirty_ = false;
    applied_scale_ = 0.0f;
    render_ini_path_.clear();
    {
        std::lock_guard<std::mutex> lock(config_mutex_);
        if (!ini_path_.empty()) ini_path_dirty_ = true;
    }
    input_text_buffers_.clear();
    input_text_use_seq_ = 0;
    canvas_sizes_.clear();
    layout_cache_.clear();
    clipper_ranges_.clear();
    active_input_widget_id_ = 0;
    last_replayed_seq_ = UINT64_MAX;
}

std::string& OverlayRuntime::acquire_input_text_buffer(uint32_t id) {
    const uint64_t seq = ++input_text_use_seq_;
    auto it = input_text_buffers_.find(id);
    if (it != input_text_buffers_.end()) {
        it->second.last_use = seq;
        return it->second.text;
    }

    if (input_text_buffers_.size() >= kMaxInputTextBuffers) {
        auto evict_it = input_text_buffers_.end();
        uint64_t oldest_seq = UINT64_MAX;
        for (auto cur = input_text_buffers_.begin(); cur != input_text_buffers_.end(); ++cur) {
            if (cur->first == active_input_widget_id_) continue;
            if (evict_it == input_text_buffers_.end() || cur->second.last_use < oldest_seq) {
                oldest_seq = cur->second.last_use;
                evict_it = cur;
            }
        }
        if (evict_it != input_text_buffers_.end()) {
            input_text_buffers_.erase(evict_it);
        }
    }

    auto [inserted, _] = input_text_buffers_.emplace(id, InputTextBufferEntry{{}, seq});
    return inserted->second.text;
}

void OverlayRuntime::set_backend_info(nm_overlay_backend_t backend, uint64_t hwnd, bool initialized, bool failed) {
    backend_.store(static_cast<int32_t>(backend), std::memory_order_release);
    hwnd_.store(hwnd, std::memory_order_release);
    initialized_.store(initialized, std::memory_order_release);
    failed_.store(failed, std::memory_order_release);
}

void OverlayRuntime::set_texture_count(uint32_t count) {
    texture_count_.store(count, std::memory_order_relaxed);
}

void OverlayRuntime::notify_texture_failed(uint32_t texture_id, uint8_t reason, bool had_live_texture) {
    bool retained = had_live_texture;
    if (texture_id != 0) {
        std::lock_guard<std::mutex> lock(tex_mutex_);
        const bool has_newer_upload = std::any_of(
            pending_textures_.begin(), pending_textures_.end(),
            [texture_id](const PendingTextureOp& p) {
                return p.texture_id == texture_id && !p.destroy;
            });
        if (has_newer_upload) {
            retained = true;
        } else if (!had_live_texture) {
            tracked_texture_ids_.erase(texture_id);
        }
    }
    const uint8_t ev_flags = static_cast<uint8_t>((reason & 0x7Fu) | (retained ? kTexFailedRetainedLiveFlag : 0u));
    push_event(EvtKind::TextureFailed, ev_flags, texture_id);
}

void OverlayRuntime::notify_textures_invalidated() {
    {
        std::lock_guard<std::mutex> lock(tex_mutex_);
        pending_textures_.clear();
        tracked_texture_ids_.clear();
    }
    set_texture_count(0);
    push_event(EvtKind::TexturesInvalidated, 0u, 0u);
}

uint32_t OverlayRuntime::tracked_texture_count() const {
    std::lock_guard<std::mutex> lock(tex_mutex_);
    return static_cast<uint32_t>(tracked_texture_ids_.size());
}

std::vector<PendingTextureOp> OverlayRuntime::take_pending_textures() {
    std::lock_guard<std::mutex> lock(tex_mutex_);
    std::vector<PendingTextureOp> out;
    out.swap(pending_textures_);
    return out;
}

void OverlayRuntime::requeue_pending_textures(std::vector<PendingTextureOp>&& ops) {
    if (ops.empty()) return;
    std::lock_guard<std::mutex> lock(tex_mutex_);
    // Preserve newer queued ops for the same texture_id; prepend older unprocessed ones.
    std::vector<PendingTextureOp> merged;
    merged.reserve(ops.size() + pending_textures_.size());
    for (auto& old_op : ops) {
        const uint32_t tid = old_op.texture_id;
        const bool superseded = std::any_of(
            pending_textures_.begin(), pending_textures_.end(),
            [tid](const PendingTextureOp& newer) { return newer.texture_id == tid; });
        if (!superseded) merged.push_back(std::move(old_op));
    }
    for (auto& newer : pending_textures_) {
        merged.push_back(std::move(newer));
    }
    pending_textures_.swap(merged);
}

bool OverlayRuntime::try_take_screenshot_request(ScreenshotRequest& out_req) {
    std::lock_guard<std::mutex> lock(shot_mutex_);
    if (pending_shots_.empty()) return false;
    out_req = pending_shots_.front();
    pending_shots_.pop_front();
    in_flight_shot_id_ = out_req.request_id;
    return true;
}

void OverlayRuntime::complete_screenshot(
    uint64_t request_id,
    uint32_t width,
    uint32_t height,
    std::vector<uint8_t> rgba,
    bool ok) {
    const auto now = std::chrono::steady_clock::now();
    bool oversized = false;
    {
        std::lock_guard<std::mutex> lock(shot_mutex_);
        if (in_flight_shot_id_ == request_id) {
            in_flight_shot_id_ = 0u;
        }
        prune_expired_completed_shots_locked();
        for (auto it = completed_shots_.begin(); it != completed_shots_.end();) {
            if (it->id == request_id) {
                const size_t sz = it->rgba.size();
                completed_shot_bytes_ = (completed_shot_bytes_ >= sz) ? (completed_shot_bytes_ - sz) : 0u;
                it = completed_shots_.erase(it);
            } else {
                ++it;
            }
        }
        if (ok && rgba.size() > kMaxSingleScreenshotBytes) {
            oversized = true;
            ok = false;
            width = 0u;
            height = 0u;
            rgba.clear();
        }
        const size_t add_bytes = rgba.size();
        while (!completed_shots_.empty() &&
               (completed_shots_.size() >= kMaxCompletedScreenshots ||
                completed_shot_bytes_ + add_bytes > kMaxCompletedScreenshotBytes)) {
            const size_t sz = completed_shots_.front().rgba.size();
            completed_shot_bytes_ = (completed_shot_bytes_ >= sz) ? (completed_shot_bytes_ - sz) : 0u;
            completed_shots_.pop_front();
        }
        completed_shot_bytes_ += add_bytes;
        completed_shots_.push_back(CompletedScreenshot{request_id, ok, width, height, std::move(rgba), now});
    }
    if (oversized) {
        logger_logf("WARN", "[OVERLAY] Screenshot %llu exceeded %zu bytes; rejected.",
                    static_cast<unsigned long long>(request_id), kMaxSingleScreenshotBytes);
    }
}

void OverlayRuntime::push_event(
    EvtKind kind,
    uint8_t flags,
    uint32_t widget_id,
    const void* payload,
    uint16_t payload_len) {
    const size_t record_size = 8u + static_cast<size_t>(payload_len);
    std::lock_guard<std::mutex> lock(evt_mutex_);
    if (event_buf_.size() + record_size > kMaxEventBytes) {
        dropped_events_.fetch_add(1u, std::memory_order_relaxed);
        return;
    }
    const size_t base = event_buf_.size();
    event_buf_.resize(base + record_size);
    event_buf_[base + 0] = static_cast<uint8_t>(kind);
    event_buf_[base + 1] = flags;
    std::memcpy(event_buf_.data() + base + 2, &payload_len, sizeof(payload_len));
    std::memcpy(event_buf_.data() + base + 4, &widget_id, sizeof(widget_id));
    if (payload_len > 0 && payload != nullptr) {
        std::memcpy(event_buf_.data() + base + 8, payload, payload_len);
    }
}

bool OverlayRuntime::is_passthrough_vk(uint16_t vk) const {
    std::lock_guard<std::mutex> lock(hotkey_mutex_);
    return std::find(passthrough_vks_.begin(), passthrough_vks_.end(), vk) != passthrough_vks_.end();
}

void OverlayRuntime::push_input_event(const InputEvent& ev) {
    std::lock_guard<std::mutex> lock(input_mutex_);
    if (ev.kind == InputEvent::Kind::MousePos && !input_queue_.empty() &&
        input_queue_.back().kind == InputEvent::Kind::MousePos) {
        input_queue_.back() = ev;
        return;
    }
    if (input_queue_.size() < 8192) {
        input_queue_.push_back(ev);
    }
}

void OverlayRuntime::apply_theme_and_scale(float scale, bool opaque_bg) {
    if (std::fabs(scale - applied_scale_) < 0.001f && opaque_bg == applied_opaque_bg_) {
        return;
    }
    ImGuiStyle& style = ImGui::GetStyle();
    // Reset completely before ScaleAllSizes so repeated scale changes never compound.
    style = ImGuiStyle();
    ImGui::StyleColorsDark(&style);
    if (opaque_bg) {
        style.Colors[ImGuiCol_WindowBg].w = 1.0f;
        style.Colors[ImGuiCol_PopupBg].w  = 1.0f;
    }
    style.Colors[ImGuiCol_ChildBg]      = ImVec4(0.0f, 0.0f, 0.0f, 0.25f);
    style.Colors[ImGuiCol_TextDisabled] = ImVec4(0.64f, 0.64f, 0.64f, 1.0f);
    style.WindowRounding    = 3.0f;
    style.FrameRounding     = 2.0f;
    style.GrabRounding      = 2.0f;
    style.ScrollbarRounding = 2.0f;
    style.TabRounding       = 2.0f;
    style.ScaleAllSizes(scale);
    if (scale < 1.0f) {
        if (style.WindowBorderSize > 0.0f) style.WindowBorderSize = std::max(style.WindowBorderSize, 1.0f);
        if (style.ChildBorderSize > 0.0f)  style.ChildBorderSize  = std::max(style.ChildBorderSize, 1.0f);
        if (style.PopupBorderSize > 0.0f)  style.PopupBorderSize  = std::max(style.PopupBorderSize, 1.0f);
        if (style.FrameBorderSize > 0.0f)  style.FrameBorderSize  = std::max(style.FrameBorderSize, 1.0f);
        if (style.TabBorderSize > 0.0f)    style.TabBorderSize    = std::max(style.TabBorderSize, 1.0f);
    }
    style.FontScaleMain = scale;

    applied_scale_ = scale;
    applied_opaque_bg_ = opaque_bg;
    effective_scale_.store(scale, std::memory_order_relaxed);
}

ImDrawData* OverlayRuntime::build_frame(
    uint32_t display_width,
    uint32_t display_height,
    float    delta_seconds,
    const TextureLookupFn& resolve_texture) {
    if (!enabled_.load(std::memory_order_acquire) || display_width == 0 || display_height == 0) {
        want_mouse_.store(false, std::memory_order_release);
        want_keyboard_.store(false, std::memory_order_release);
        want_text_input_.store(false, std::memory_order_release);
        return nullptr;
    }

    ensure_imgui_context();
    display_width_.store(display_width, std::memory_order_relaxed);
    display_height_.store(display_height, std::memory_order_relaxed);

    const float clamped_dt = (delta_seconds > 0.0001f && delta_seconds < 1.0f) ? delta_seconds : (1.0f / 60.0f);
    frame_ms_.store(clamped_dt * 1000.0f, std::memory_order_relaxed);
    const float prev_fps = fps_.load(std::memory_order_relaxed);
    const float inst_fps = 1.0f / clamped_dt;
    fps_.store(prev_fps <= 0.1f ? inst_fps : (prev_fps * 0.9f + inst_fps * 0.1f), std::memory_order_relaxed);

    ImGuiIO& io = ImGui::GetIO();
    io.DisplaySize = ImVec2(static_cast<float>(display_width), static_cast<float>(display_height));
    io.DisplayFramebufferScale = ImVec2(1.0f, 1.0f);
    io.DeltaTime = clamped_dt;

    // Apply optional imgui.ini path once configured from managed host (owned on render thread).
    {
        bool dirty = false;
        {
            std::lock_guard<std::mutex> lock(config_mutex_);
            if (ini_path_dirty_) {
                ini_path_dirty_ = false;
                render_ini_path_ = ini_path_;
                dirty = true;
            }
        }
        if (dirty) {
            io.IniFilename = render_ini_path_.empty() ? nullptr : render_ini_path_.c_str();
            if (!render_ini_path_.empty()) {
                ImGui::LoadIniSettingsFromDisk(render_ini_path_.c_str());
            }
        }
    }

    const float override_s = scale_override_.load(std::memory_order_acquire);
    const float target_s = (override_s > 0.0f) ? override_s : compute_auto_scale(display_height);
    apply_theme_and_scale(target_s, opaque_bg_.load(std::memory_order_acquire));

    // Drain WndProc input queue safely on the render thread.
    std::vector<InputEvent> local_input;
    {
        std::lock_guard<std::mutex> lock(input_mutex_);
        local_input.swap(input_queue_);
    }
    for (const auto& ev : local_input) {
        switch (ev.kind) {
            case InputEvent::Kind::MousePos:
                io.AddMousePosEvent(ev.x, ev.y);
                break;
            case InputEvent::Kind::MouseButton:
                io.AddMouseButtonEvent(ev.code, ev.down);
                break;
            case InputEvent::Kind::MouseWheel:
                io.AddMouseWheelEvent(ev.x, ev.y);
                break;
            case InputEvent::Kind::Key:
                io.AddKeyEvent(static_cast<ImGuiKey>(ev.code), ev.down);
                break;
            case InputEvent::Kind::Char:
                io.AddInputCharacter(ev.ch);
                break;
            case InputEvent::Kind::FocusLost:
                io.AddFocusEvent(false);
                break;
            case InputEvent::Kind::FocusGained:
                io.AddFocusEvent(true);
                break;
        }
    }

    // Grab snapshot of latest managed command stream.
    uint64_t snap_seq = 0;
    {
        std::lock_guard<std::mutex> lock(cmd_mutex_);
        render_cmds_ = submitted_cmds_;
        snap_seq = submitted_seq_;
    }

    if (render_cmds_.size() < 8) {
        if (font_atlas_dirty_) {
            sync_font_atlas_before_new_frame();
        }
        has_interactive_windows_.store(false, std::memory_order_release);
        want_mouse_.store(false, std::memory_order_release);
        want_keyboard_.store(false, std::memory_order_release);
        want_text_input_.store(false, std::memory_order_release);
        mouse_cursor_.store(static_cast<int32_t>(ImGuiMouseCursor_Arrow), std::memory_order_relaxed);
        {
            std::lock_guard<std::mutex> lock(hotkey_mutex_);
            passthrough_vks_.clear();
        }
        return nullptr;
    }

    const bool fresh_frame = (snap_seq != last_replayed_seq_);
    last_replayed_seq_ = snap_seq;
    sync_font_atlas_before_new_frame();

    ImGui::NewFrame();
    replay_command_buffer(render_cmds_.data(), render_cmds_.size(), fresh_frame, resolve_texture);

    const bool active = is_input_active();
    want_mouse_.store(active && io.WantCaptureMouse, std::memory_order_release);
    want_keyboard_.store(active && io.WantCaptureKeyboard, std::memory_order_release);
    want_text_input_.store(active && io.WantTextInput, std::memory_order_release);
    mouse_cursor_.store(static_cast<int32_t>(ImGui::GetMouseCursor()), std::memory_order_relaxed);

    ImGui::Render();
    rendered_frames_.fetch_add(1u, std::memory_order_relaxed);
    return ImGui::GetDrawData();
}

bool OverlayRuntime::execute_commands_headless(
    uint32_t display_width,
    uint32_t display_height,
    const uint8_t* cmd_bytes,
    uint32_t cmd_len,
    uint32_t* out_executed_ops) {
    if (!cmd_bytes || cmd_len < 8 || display_width == 0 || display_height == 0) return false;
    uint32_t magic = 0;
    std::memcpy(&magic, cmd_bytes, sizeof(magic));
    if (magic != kCmdMagic) return false;

    ensure_imgui_context();
    ImGuiIO& io = ImGui::GetIO();
    io.DisplaySize = ImVec2(static_cast<float>(display_width), static_cast<float>(display_height));
    io.DisplayFramebufferScale = ImVec2(1.0f, 1.0f);
    io.DeltaTime = 1.0f / 60.0f;
    io.BackendFlags |= ImGuiBackendFlags_RendererHasTextures;

    const float override_s = scale_override_.load(std::memory_order_acquire);
    const float target_s = (override_s > 0.0f) ? override_s : compute_auto_scale(display_height);
    apply_theme_and_scale(target_s, opaque_bg_.load(std::memory_order_acquire));
    sync_font_atlas_before_new_frame();

    ImGui::NewFrame();
    const uint32_t ops = replay_command_buffer(cmd_bytes, cmd_len, true, [](uint32_t id) -> uint64_t {
        return static_cast<uint64_t>(id);
    });
    const bool active = is_input_active();
    want_mouse_.store(active && io.WantCaptureMouse, std::memory_order_release);
    want_keyboard_.store(active && io.WantCaptureKeyboard, std::memory_order_release);
    want_text_input_.store(active && io.WantTextInput, std::memory_order_release);
    ImGui::Render();
    if (out_executed_ops) *out_executed_ops = ops;
    return true;
}

uint32_t OverlayRuntime::replay_command_buffer(
    const uint8_t* data,
    size_t         len,
    bool           fresh_frame,
    const TextureLookupFn& resolve_texture) {
    CmdReader r{data, len, 0};
    uint32_t magic = 0;
    uint32_t declared_count = 0;
    if (!r.read(magic) || !r.read(declared_count) || magic != kCmdMagic) return 0;

    std::string& s1 = replay_s1_;
    std::string& s2 = replay_s2_;
    std::string& s3 = replay_s3_;
    std::string& s4 = replay_s4_;
    std::vector<std::string>& combo_items = replay_combo_items_;
    std::vector<const char*>& combo_ptrs = replay_combo_ptrs_;
    std::vector<float>& plot_xs = replay_plot_xs_;
    std::vector<float>& plot_ys = replay_plot_ys_;
    std::vector<float>& plot_ys2 = replay_plot_ys2_;
    std::vector<uint8_t>& dnd_buf = replay_dnd_payload_;
    std::vector<CanvasScope> canvas_stack;
    std::vector<ClipperScope> clipper_stack;
    std::vector<bool> tree_pushed_stack;
    std::vector<ImVec2> poly_pts;

    // LIFO scope stack so truncated or unbalanced streams always unwind in reverse push order.
    std::vector<uint8_t>& scopes = replay_scopes_;
    scopes.clear();
    replay_frame_vks_.clear();
    bool saw_passthrough_cmd = false;
    bool frame_has_interactive_win = false;
    int open_windows = 0;
    int open_tables = 0;
    int open_popups = 0;
    int open_plots = 0;
    int open_dnd_sources = 0;
    int open_dnd_targets = 0;
    bool active_input_seen = false;

    auto push_scope = [&](ScopeKind k) {
        scopes.push_back(static_cast<uint8_t>(k));
        if (k == ScopeKind::Window || k == ScopeKind::Child || k == ScopeKind::Popup) ++open_windows;
        if (k == ScopeKind::Table) ++open_tables;
        else if (k == ScopeKind::Popup) ++open_popups;
        else if (k == ScopeKind::Plot) ++open_plots;
        else if (k == ScopeKind::DragDropSource) ++open_dnd_sources;
        else if (k == ScopeKind::DragDropTarget) ++open_dnd_targets;
    };
    auto close_scope = [&](ScopeKind k) {
        switch (k) {
            case ScopeKind::Window:         ImGui::End(); --open_windows; break;
            case ScopeKind::Child:          ImGui::EndChild(); --open_windows; break;
            case ScopeKind::TabBar:         ImGui::EndTabBar(); break;
            case ScopeKind::TabItem:        ImGui::EndTabItem(); break;
            case ScopeKind::Table:          ImGui::EndTable(); --open_tables; break;
            case ScopeKind::Group:          ImGui::EndGroup(); break;
            case ScopeKind::Popup:          ImGui::EndPopup(); --open_popups; --open_windows; break;
            case ScopeKind::Tooltip:        ImGui::EndTooltip(); break;
            case ScopeKind::Disabled:       ImGui::EndDisabled(); break;
            case ScopeKind::Plot:           ImPlot::EndPlot(); --open_plots; break;
            case ScopeKind::Id:             ImGui::PopID(); break;
            case ScopeKind::Color:          ImGui::PopStyleColor(); break;
            case ScopeKind::Var:            ImGui::PopStyleVar(); break;
            case ScopeKind::Font:           ImGui::PopFont(); break;
            case ScopeKind::MenuBar:        ImGui::EndMenuBar(); break;
            case ScopeKind::MainMenuBar:    ImGui::EndMainMenuBar(); break;
            case ScopeKind::Menu:           ImGui::EndMenu(); break;
            case ScopeKind::TreeNode:
                if (!tree_pushed_stack.empty()) {
                    if (tree_pushed_stack.back()) ImGui::TreePop();
                    tree_pushed_stack.pop_back();
                }
                break;
            case ScopeKind::DragDropSource: ImGui::EndDragDropSource(); --open_dnd_sources; break;
            case ScopeKind::DragDropTarget: ImGui::EndDragDropTarget(); --open_dnd_targets; break;
            case ScopeKind::Canvas:
                if (!canvas_stack.empty()) {
                    if (canvas_stack.back().dl && canvas_stack.back().clipped) canvas_stack.back().dl->PopClipRect();
                    canvas_stack.pop_back();
                }
                break;
            case ScopeKind::ScreenDraw:
                if (!canvas_stack.empty()) {
                    canvas_stack.pop_back();
                }
                break;
            case ScopeKind::ListClipper:
                if (!clipper_stack.empty()) {
                    const ClipperScope cs = clipper_stack.back();
                    clipper_stack.pop_back();
                    if (cs.submitted_end > cs.submitted_start) {
                        const float dy = ImGui::GetCursorScreenPos().y - cs.cursor_y_after_top;
                        if (dy > 1.0f) {
                            clipper_heights_[cs.id] = dy / static_cast<float>(cs.submitted_end - cs.submitted_start);
                        }
                    }
                    if (cs.submitted_end < cs.item_count) {
                        const float bot_h = static_cast<float>(cs.item_count - cs.submitted_end) * cs.item_height;
                        if (cs.in_table && open_tables > 0) ImGui::TableNextRow(0, bot_h);
                        else ImGui::Dummy(ImVec2(0.0f, bot_h));
                    }
                }
                break;
        }
    };
    auto pop_scope = [&](ScopeKind expected) {
        if (scopes.empty()) return;
        const auto raw = static_cast<uint8_t>(expected);
        if (scopes.back() == raw) {
            close_scope(expected);
            scopes.pop_back();
            return;
        }
        auto it = std::find(scopes.rbegin(), scopes.rend(), raw);
        if (it == scopes.rend()) return;
        if (expected == ScopeKind::Color || expected == ScopeKind::Var || expected == ScopeKind::Font) {
            scopes.erase(std::next(it).base());
            close_scope(expected);
            return;
        }
        while (!scopes.empty()) {
            const auto top = static_cast<ScopeKind>(scopes.back());
            close_scope(top);
            scopes.pop_back();
            if (top == expected) break;
        }
    };

    uint32_t executed = 0;
    static constexpr uint32_t kMaxExecutedOpsPerFrame = 1000000u;
    while (r.pos < r.len && executed < kMaxExecutedOpsPerFrame) {
        uint8_t op_raw = 0, flags_byte = 0;
        uint16_t reserved = 0;
        if (!r.read(op_raw) || !r.read(flags_byte) || !r.read(reserved)) break;
        (void)flags_byte;
        (void)reserved;
        ++executed;

        switch (static_cast<CmdOp>(op_raw)) {
            case CmdOp::SetPassthroughHotkeys: {
                uint8_t count = 0;
                if (!r.read(count)) goto done;
                replay_vks_.resize(count);
                for (uint8_t i = 0; i < count; ++i) {
                    if (!r.read(replay_vks_[i])) goto done;
                }
                saw_passthrough_cmd = true;
                for (uint16_t vk : replay_vks_) {
                    if (replay_frame_vks_.size() < 255u &&
                        std::find(replay_frame_vks_.begin(), replay_frame_vks_.end(), vk) == replay_frame_vks_.end()) {
                        replay_frame_vks_.push_back(vk);
                    }
                }
                break;
            }
            case CmdOp::SetHotkeyCapture: {
                uint8_t cap = 0;
                if (!r.read(cap)) goto done;
                capturing_hotkey_.store(cap != 0, std::memory_order_release);
                break;
            }
            case CmdOp::SetNextWindowPos: {
                float x = 0, y = 0, px = 0, py = 0;
                uint8_t cond = 0;
                if (!r.read(x) || !r.read(y) || !r.read(cond) || !r.read(px) || !r.read(py)) goto done;
                ImGui::SetNextWindowPos(ImVec2(x, y), static_cast<ImGuiCond>(cond), ImVec2(px, py));
                break;
            }
            case CmdOp::SetNextWindowSize: {
                float w = 0, h = 0;
                uint8_t cond = 0;
                if (!r.read(w) || !r.read(h) || !r.read(cond)) goto done;
                ImGui::SetNextWindowSize(ImVec2(w, h), static_cast<ImGuiCond>(cond));
                break;
            }
            case CmdOp::SetNextWindowConstraints: {
                float min_w = 0, min_h = 0, max_w = 0, max_h = 0;
                if (!r.read(min_w) || !r.read(min_h) || !r.read(max_w) || !r.read(max_h)) goto done;
                ImGui::SetNextWindowSizeConstraints(ImVec2(min_w, min_h), ImVec2(max_w, max_h));
                break;
            }
            case CmdOp::SetNextWindowBgAlpha: {
                float a = 1.0f;
                if (!r.read(a)) goto done;
                ImGui::SetNextWindowBgAlpha(a);
                break;
            }
            case CmdOp::SetNextItemWidth: {
                float w = 0;
                if (!r.read(w)) goto done;
                ImGui::SetNextItemWidth(w);
                break;
            }
            case CmdOp::SetKeyboardFocusHere: {
                int32_t off = 0;
                if (!r.read(off)) goto done;
                if (fresh_frame) ImGui::SetKeyboardFocusHere(off);
                break;
            }
            case CmdOp::SetScrollHereY: {
                float ratio = 1.0f;
                if (!r.read(ratio)) goto done;
                if (fresh_frame) ImGui::SetScrollHereY(ratio);
                break;
            }

            case CmdOp::BeginWindow: {
                uint32_t skip_to = 0, id = 0, wflags = 0;
                uint8_t closable = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(wflags) || !r.read(closable) || !r.read_str(s1)) goto done;
                if ((wflags & ImGuiWindowFlags_NoMouseInputs) == 0u) {
                    frame_has_interactive_win = true;
                }
                bool open = true;
                const bool visible_body = ImGui::Begin(
                    s1.c_str(),
                    closable ? &open : nullptr,
                    static_cast<ImGuiWindowFlags>(wflags));
                if (closable && !open) {
                    push_event(EvtKind::WindowClosed, 0, id);
                }
                if (!visible_body) {
                    ImGui::End();
                    if (!r.jump(skip_to)) goto done;
                } else {
                    push_scope(ScopeKind::Window);
                }
                break;
            }
            case CmdOp::EndWindow:
                pop_scope(ScopeKind::Window);
                break;

            case CmdOp::BeginChild: {
                uint32_t skip_to = 0, id = 0, cflags = 0, wflags = 0;
                float w = 0, h = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(w) || !r.read(h) ||
                    !r.read(cflags) || !r.read(wflags) || !r.read_str(s1)) goto done;
                (void)id;
                const bool visible_body = ImGui::BeginChild(
                    s1.c_str(),
                    ImVec2(w, h),
                    static_cast<ImGuiChildFlags>(cflags),
                    static_cast<ImGuiWindowFlags>(wflags));
                if (!visible_body) {
                    ImGui::EndChild();
                    if (!r.jump(skip_to)) goto done;
                } else {
                    push_scope(ScopeKind::Child);
                }
                break;
            }
            case CmdOp::EndChild:
                pop_scope(ScopeKind::Child);
                break;

            case CmdOp::BeginTabBar: {
                uint32_t skip_to = 0, tflags = 0;
                if (!r.read(skip_to) || !r.read(tflags) || !r.read_str(s1)) goto done;
                if (ImGui::BeginTabBar(s1.c_str(), static_cast<ImGuiTabBarFlags>(tflags))) {
                    push_scope(ScopeKind::TabBar);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndTabBar:
                pop_scope(ScopeKind::TabBar);
                break;

            case CmdOp::BeginTabItem: {
                uint32_t skip_to = 0, id = 0, tflags = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(tflags) || !r.read_str(s1)) goto done;
                if (ImGui::BeginTabItem(s1.c_str(), nullptr, static_cast<ImGuiTabItemFlags>(tflags))) {
                    push_scope(ScopeKind::TabItem);
                    if (ImGui::IsItemActivated()) {
                        push_event(EvtKind::TabSelected, 0, id);
                    }
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndTabItem:
                pop_scope(ScopeKind::TabItem);
                break;

            case CmdOp::BeginTable: {
                uint32_t skip_to = 0, id = 0, tflags = 0;
                int32_t cols = 0;
                float ow = 0, oh = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(cols) || !r.read(tflags) ||
                    !r.read(ow) || !r.read(oh) || !r.read_str(s1)) goto done;
                (void)id;
                if (cols > 0 && cols <= 511 &&
                    ImGui::BeginTable(s1.c_str(), cols, static_cast<ImGuiTableFlags>(tflags), ImVec2(ow, oh))) {
                    push_scope(ScopeKind::Table);
                } else {
                    if (cols <= 0 || cols > 511) {
                        static std::atomic<uint32_t> s_tbl_warns{0};
                        if (s_tbl_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                            logger_logf("WARN", "[OVERLAY] BeginTable '%s' invalid columns %d (max 511); skipping.",
                                        s1.c_str(), cols);
                        }
                    }
                    if (!r.jump(skip_to)) {
                        goto done;
                    }
                }
                break;
            }
            case CmdOp::EndTable:
                pop_scope(ScopeKind::Table);
                break;

            case CmdOp::TableSetupColumn: {
                uint32_t cflags = 0;
                float w = 0;
                if (!r.read(cflags) || !r.read(w) || !r.read_str(s1)) goto done;
                if (open_tables > 0) {
                    ImGui::TableSetupColumn(s1.c_str(), static_cast<ImGuiTableColumnFlags>(cflags), w);
                }
                break;
            }
            case CmdOp::TableSetupScrollFreeze: {
                int32_t cols = 0, rows = 0;
                if (!r.read(cols) || !r.read(rows)) goto done;
                if (open_tables > 0) ImGui::TableSetupScrollFreeze(cols, rows);
                break;
            }
            case CmdOp::TableHeadersRow:
                if (open_tables > 0) ImGui::TableHeadersRow();
                break;
            case CmdOp::TableNextRow: {
                uint32_t rflags = 0;
                float minh = 0;
                if (!r.read(rflags) || !r.read(minh)) goto done;
                if (open_tables > 0) ImGui::TableNextRow(static_cast<ImGuiTableRowFlags>(rflags), minh);
                break;
            }
            case CmdOp::TableNextColumn:
                if (open_tables > 0) ImGui::TableNextColumn();
                break;
            case CmdOp::TableSetColumnIndex: {
                int32_t col = 0;
                if (!r.read(col)) goto done;
                if (open_tables > 0) ImGui::TableSetColumnIndex(col);
                break;
            }

            case CmdOp::BeginCollapsingHeader: {
                uint32_t skip_to = 0, id = 0, hflags = 0;
                int8_t force_open = -1;
                if (!r.read(skip_to) || !r.read(id) || !r.read(hflags) || !r.read(force_open) || !r.read_str(s1)) goto done;
                if (force_open >= 0) {
                    ImGui::SetNextItemOpen(force_open != 0, ImGuiCond_Always);
                }
                const bool is_open = ImGui::CollapsingHeader(s1.c_str(), static_cast<ImGuiTreeNodeFlags>(hflags));
                if (ImGui::IsItemToggledOpen()) {
                    const uint8_t v = is_open ? 1u : 0u;
                    push_event(EvtKind::CollapsingState, 0, id, &v, 1);
                }
                if (!is_open && !r.jump(skip_to)) goto done;
                break;
            }
            case CmdOp::EndCollapsingHeader:
                break;

            case CmdOp::BeginGroup:
                ImGui::BeginGroup();
                push_scope(ScopeKind::Group);
                break;
            case CmdOp::EndGroup:
                pop_scope(ScopeKind::Group);
                break;

            case CmdOp::BeginPopupModal: {
                uint32_t skip_to = 0, id = 0, pflags = 0;
                uint8_t open_now = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(pflags) || !r.read(open_now) || !r.read_str(s1)) goto done;
                if (open_now && fresh_frame) ImGui::OpenPopup(s1.c_str());
                bool open = true;
                if (ImGui::BeginPopupModal(s1.c_str(), &open, static_cast<ImGuiWindowFlags>(pflags))) {
                    frame_has_interactive_win = true;
                    push_scope(ScopeKind::Popup);
                    if (!open) {
                        ImGui::CloseCurrentPopup();
                        push_event(EvtKind::WindowClosed, 0, id);
                    }
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndPopup:
                pop_scope(ScopeKind::Popup);
                break;
            case CmdOp::CloseCurrentPopup:
                if (open_popups > 0) ImGui::CloseCurrentPopup();
                break;

            case CmdOp::BeginItemTooltip: {
                uint32_t skip_to = 0;
                if (!r.read(skip_to)) goto done;
                if (ImGui::BeginItemTooltip()) {
                    push_scope(ScopeKind::Tooltip);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndTooltip:
                pop_scope(ScopeKind::Tooltip);
                break;

            case CmdOp::BeginDisabled: {
                uint8_t dis = 0;
                if (!r.read(dis)) goto done;
                ImGui::BeginDisabled(dis != 0);
                push_scope(ScopeKind::Disabled);
                break;
            }
            case CmdOp::EndDisabled:
                pop_scope(ScopeKind::Disabled);
                break;

            case CmdOp::SameLine: {
                float off = 0, sp = -1.0f;
                if (!r.read(off) || !r.read(sp)) goto done;
                ImGui::SameLine(off, sp);
                break;
            }
            case CmdOp::Separator:
                ImGui::Separator();
                break;
            case CmdOp::SeparatorText:
                if (!r.read_str(s1)) goto done;
                ImGui::SeparatorText(s1.c_str());
                break;
            case CmdOp::Spacing:
                ImGui::Spacing();
                break;
            case CmdOp::Dummy: {
                float w = 0, h = 0;
                if (!r.read(w) || !r.read(h)) goto done;
                ImGui::Dummy(ImVec2(w, h));
                break;
            }
            case CmdOp::Indent: {
                float w = 0;
                if (!r.read(w)) goto done;
                ImGui::Indent(w);
                break;
            }
            case CmdOp::Unindent: {
                float w = 0;
                if (!r.read(w)) goto done;
                ImGui::Unindent(w);
                break;
            }
            case CmdOp::PushId: {
                uint32_t id = 0;
                if (!r.read(id)) goto done;
                ImGui::PushID(static_cast<int>(id));
                push_scope(ScopeKind::Id);
                break;
            }
            case CmdOp::PopId:
                pop_scope(ScopeKind::Id);
                break;
            case CmdOp::PushStyleColor: {
                int32_t idx = 0;
                uint32_t abgr = 0;
                if (!r.read(idx) || !r.read(abgr)) goto done;
                if (idx >= 0 && idx < ImGuiCol_COUNT) {
                    ImGui::PushStyleColor(idx, abgr);
                    push_scope(ScopeKind::Color);
                }
                break;
            }
            case CmdOp::PopStyleColor: {
                int32_t cnt = 1;
                if (!r.read(cnt)) goto done;
                cnt = std::clamp<int32_t>(cnt, 0, static_cast<int32_t>(scopes.size()));
                for (int32_t i = 0; i < cnt; ++i) pop_scope(ScopeKind::Color);
                break;
            }
            case CmdOp::PushStyleVarFloat: {
                int32_t idx = 0;
                float val = 0;
                if (!r.read(idx) || !r.read(val)) goto done;
                if (idx >= 0 && idx < ImGuiStyleVar_COUNT) {
                    ImGui::PushStyleVar(idx, val);
                    push_scope(ScopeKind::Var);
                }
                break;
            }
            case CmdOp::PushStyleVarVec2: {
                int32_t idx = 0;
                float x = 0, y = 0;
                if (!r.read(idx) || !r.read(x) || !r.read(y)) goto done;
                if (idx >= 0 && idx < ImGuiStyleVar_COUNT) {
                    ImGui::PushStyleVar(idx, ImVec2(x, y));
                    push_scope(ScopeKind::Var);
                }
                break;
            }
            case CmdOp::PopStyleVar: {
                int32_t cnt = 1;
                if (!r.read(cnt)) goto done;
                cnt = std::clamp<int32_t>(cnt, 0, static_cast<int32_t>(scopes.size()));
                for (int32_t i = 0; i < cnt; ++i) pop_scope(ScopeKind::Var);
                break;
            }
            case CmdOp::SetCursorPosX: {
                float x = 0;
                if (!r.read(x)) goto done;
                ImGui::SetCursorPosX(x);
                break;
            }
            case CmdOp::SetCursorPosY: {
                float y = 0;
                if (!r.read(y)) goto done;
                ImGui::SetCursorPosY(y);
                break;
            }

            case CmdOp::Text:
                if (!r.read_str(s1)) goto done;
                ImGui::TextUnformatted(s1.data(), s1.data() + s1.size());
                break;
            case CmdOp::TextColored: {
                uint32_t abgr = 0xFFFFFFFFu;
                if (!r.read(abgr) || !r.read_str(s1)) goto done;
                ImGui::PushStyleColor(ImGuiCol_Text, abgr);
                ImGui::TextUnformatted(s1.data(), s1.data() + s1.size());
                ImGui::PopStyleColor();
                break;
            }
            case CmdOp::TextWrapped: {
                uint32_t abgr = 0xFFFFFFFFu;
                uint8_t has_col = 0;
                if (!r.read(abgr) || !r.read(has_col) || !r.read_str(s1)) goto done;
                if (has_col) ImGui::PushStyleColor(ImGuiCol_Text, abgr);
                ImGui::PushTextWrapPos(0.0f);
                ImGui::TextUnformatted(s1.data(), s1.data() + s1.size());
                ImGui::PopTextWrapPos();
                if (has_col) ImGui::PopStyleColor();
                break;
            }
            case CmdOp::TextDisabled:
                if (!r.read_str(s1)) goto done;
                ImGui::PushStyleColor(ImGuiCol_Text, ImGui::GetStyleColorVec4(ImGuiCol_TextDisabled));
                ImGui::TextUnformatted(s1.data(), s1.data() + s1.size());
                ImGui::PopStyleColor();
                break;
            case CmdOp::BulletText:
                if (!r.read_str(s1)) goto done;
                ImGui::Bullet();
                ImGui::SameLine();
                ImGui::TextUnformatted(s1.data(), s1.data() + s1.size());
                break;
            case CmdOp::ProgressBar: {
                float frac = 0, w = -1.0f, h = 0.0f;
                if (!r.read(frac) || !r.read(w) || !r.read(h) || !r.read_str(s1)) goto done;
                ImGui::ProgressBar(frac, ImVec2(w, h), s1.empty() ? nullptr : s1.c_str());
                break;
            }
            case CmdOp::BadgeChip: {
                uint32_t bg = 0, fg = 0xFFFFFFFFu;
                if (!r.read(bg) || !r.read(fg) || !r.read_str(s1)) goto done;
                const float pad_x = 6.0f * applied_scale_;
                const float pad_y = 2.0f * applied_scale_;
                const ImVec2 tsz = ImGui::CalcTextSize(s1.data(), s1.data() + s1.size());
                const ImVec2 p0 = ImGui::GetCursorScreenPos();
                const ImVec2 p1(p0.x + tsz.x + pad_x * 2.0f, p0.y + tsz.y + pad_y * 2.0f);
                ImDrawList* dl = ImGui::GetWindowDrawList();
                dl->AddRectFilled(p0, p1, bg, 3.0f * applied_scale_);
                dl->AddText(ImVec2(p0.x + pad_x, p0.y + pad_y), fg, s1.data(), s1.data() + s1.size());
                ImGui::Dummy(ImVec2(p1.x - p0.x, p1.y - p0.y));
                break;
            }

            case CmdOp::Button: {
                uint32_t id = 0;
                float w = 0, h = 0;
                if (!r.read(id) || !r.read(w) || !r.read(h) || !r.read_str(s1)) goto done;
                if (ImGui::Button(s1.c_str(), ImVec2(w, h))) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::SmallButton: {
                uint32_t id = 0;
                if (!r.read(id) || !r.read_str(s1)) goto done;
                if (ImGui::SmallButton(s1.c_str())) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::Checkbox: {
                uint32_t id = 0;
                uint8_t val = 0;
                if (!r.read(id) || !r.read(val) || !r.read_str(s1)) goto done;
                bool b = (val != 0);
                if (ImGui::Checkbox(s1.c_str(), &b)) {
                    const uint8_t nb = b ? 1u : 0u;
                    push_event(EvtKind::Bool, 0, id, &nb, 1);
                }
                break;
            }
            case CmdOp::Selectable: {
                uint32_t id = 0, sflags = 0;
                uint8_t sel = 0;
                float w = 0, h = 0;
                if (!r.read(id) || !r.read(sel) || !r.read(sflags) || !r.read(w) || !r.read(h) || !r.read_str(s1)) goto done;
                const bool clicked = ImGui::Selectable(s1.c_str(), sel != 0, static_cast<ImGuiSelectableFlags>(sflags), ImVec2(w, h));
                const bool rclick = ImGui::IsItemClicked(ImGuiMouseButton_Right);
                const bool dclick = ImGui::IsItemHovered() && ImGui::IsMouseDoubleClicked(ImGuiMouseButton_Left);
                if (clicked || rclick || dclick) {
                    const uint8_t cf = static_cast<uint8_t>((clicked ? 1u : 0u) | (rclick ? 2u : 0u) | (dclick ? 4u : 0u));
                    push_event(EvtKind::Click, cf, id);
                }
                break;
            }
            case CmdOp::InputText: {
                uint32_t id = 0, iflags = 0;
                uint16_t max_len = 256;
                uint8_t force_set = 0;
                if (!r.read(id) || !r.read(iflags) || !r.read(max_len) || !r.read(force_set) ||
                    !r.read_str(s1) || !r.read_str(s2) || !r.read_str(s3)) goto done;
                if (max_len == 0) max_len = 256;

                const size_t fixed_cap = static_cast<size_t>(max_len) + 1u;
                auto& buf = acquire_input_text_buffer(id);
                const bool is_active = (active_input_widget_id_ == id);
                const bool do_force = (force_set != 0 && fresh_frame);
                const size_t copy_len = utf8_clamp_len(s3, max_len);
                if (buf.empty() || !is_active) {
                    if (buf.size() != fixed_cap) {
                        buf.assign(fixed_cap, '\0');
                    }
                    if (copy_len > 0) std::memcpy(buf.data(), s3.data(), copy_len);
                    buf[copy_len] = '\0';
                } else if (buf.size() != fixed_cap) {
                    const void* nul = std::memchr(buf.data(), '\0', buf.size());
                    size_t existing = nul ? static_cast<size_t>(static_cast<const char*>(nul) - buf.data()) : buf.size();
                    existing = std::min<size_t>(existing, max_len);
                    buf.resize(fixed_cap, '\0');
                    buf[existing] = '\0';
                }

                // Fixed pre-sized buffer: strip CallbackResize so ImGui enforces max_len strictly without overflow.
                // When forcing an active widget, leave `buf` untouched and feed `s3` via callback (avoids TextSrc revert & ReadOnly aliasing).
                auto final_flags = static_cast<ImGuiInputTextFlags>(iflags) &
                    ~(ImGuiInputTextFlags_CallbackResize | ImGuiInputTextFlags_CallbackAlways);
                InputTextCbState cb_state{};
                cb_state.runtime = this;
                cb_state.widget_id = id;
                if (do_force && is_active) {
                    cb_state.force_text = s3.data();
                    cb_state.force_text_len = static_cast<int>(copy_len);
                    cb_state.apply_force = true;
                    final_flags |= ImGuiInputTextFlags_CallbackAlways;
                }
                const bool has_enter = (final_flags & ImGuiInputTextFlags_EnterReturnsTrue) != 0;
                const bool ret = s2.empty()
                    ? ImGui::InputText(s1.c_str(), buf.data(), buf.size(), final_flags, input_text_callback, &cb_state)
                    : ImGui::InputTextWithHint(s1.c_str(), s2.c_str(), buf.data(), buf.size(), final_flags, input_text_callback, &cb_state);

                const bool now_active = ImGui::IsItemActive();
                if (do_force && !cb_state.applied_force && !now_active) {
                    if (copy_len > 0) std::memcpy(buf.data(), s3.data(), copy_len);
                    buf[copy_len] = '\0';
                }

                if (now_active) {
                    active_input_widget_id_ = id;
                    active_input_seen = true;
                } else if (active_input_widget_id_ == id) {
                    active_input_widget_id_ = 0;
                }

                const void* nul = std::memchr(buf.data(), '\0', buf.size());
                const size_t cur_len = nul ? static_cast<size_t>(static_cast<const char*>(nul) - buf.data()) : (buf.size() - 1u);
                const uint16_t emit_len = static_cast<uint16_t>(std::min<size_t>(cur_len, 0xFFFFu));
                if (has_enter && ret) {
                    push_event(EvtKind::TextSubmit, 0, id, buf.data(), emit_len);
                } else if (ImGui::IsItemEdited() && !cb_state.applied_force) {
                    push_event(EvtKind::TextChanged, 0, id, buf.data(), emit_len);
                }
                break;
            }
            case CmdOp::SliderFloat: {
                uint32_t id = 0;
                float val = 0, vmin = 0, vmax = 1;
                if (!r.read(id) || !r.read(val) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::SliderFloat(s1.c_str(), &val, vmin, vmax, s2.empty() ? "%.2f" : s2.c_str())) {
                    push_event(EvtKind::Float, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::SliderInt: {
                uint32_t id = 0;
                int32_t val = 0, vmin = 0, vmax = 100;
                if (!r.read(id) || !r.read(val) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::SliderInt(s1.c_str(), &val, vmin, vmax, s2.empty() ? "%d" : s2.c_str())) {
                    push_event(EvtKind::Int, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::InputInt: {
                uint32_t id = 0;
                int32_t val = 0, step = 1;
                if (!r.read(id) || !r.read(val) || !r.read(step) || !r.read_str(s1)) goto done;
                if (ImGui::InputInt(s1.c_str(), &val, step)) {
                    push_event(EvtKind::Int, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::Combo: {
                uint32_t id = 0;
                int32_t cur = 0;
                uint16_t cnt = 0;
                if (!r.read(id) || !r.read(cur) || !r.read_str(s1) || !r.read(cnt)) goto done;
                combo_items.resize(cnt);
                combo_ptrs.resize(cnt);
                for (uint16_t i = 0; i < cnt; ++i) {
                    if (!r.read_str(combo_items[i])) goto done;
                    combo_ptrs[i] = combo_items[i].c_str();
                }
                if (cnt > 0 && ImGui::Combo(s1.c_str(), &cur, combo_ptrs.data(), static_cast<int>(cnt))) {
                    push_event(EvtKind::Int, 0, id, &cur, sizeof(cur));
                }
                break;
            }
            case CmdOp::CopyButton: {
                uint32_t id = 0;
                if (!r.read(id) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::SmallButton(s1.c_str())) {
                    ImGui::SetClipboardText(s2.c_str());
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }

            case CmdOp::Image: {
                uint32_t tid = 0;
                float w = 0, h = 0, u0 = 0, v0 = 0, u1 = 1, v1 = 1;
                if (!r.read(tid) || !r.read(w) || !r.read(h) ||
                    !r.read(u0) || !r.read(v0) || !r.read(u1) || !r.read(v1)) goto done;
                const uint64_t handle = resolve_texture ? resolve_texture(tid) : 0ull;
                if (handle != 0ull) {
                    ImGui::Image(ImTextureRef(static_cast<ImTextureID>(handle)), ImVec2(w, h), ImVec2(u0, v0), ImVec2(u1, v1));
                } else {
                    ImGui::Dummy(ImVec2(w, h));
                }
                break;
            }
            case CmdOp::BeginCanvas: {
                uint32_t skip_to = 0, id = 0, bg = 0;
                float w = 0, h = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(w) || !r.read(h) || !r.read(bg)) goto done;
                ImVec2 avail = ImGui::GetContentRegionAvail();
                if (w <= 0.0f) w = std::max(1.0f, avail.x + w);
                if (h <= 0.0f) h = std::max(1.0f, avail.y + h);
                const ImVec2 origin = ImGui::GetCursorScreenPos();
                const ImVec2 p1(origin.x + w, origin.y + h);
                ImDrawList* dl = ImGui::GetWindowDrawList();
                dl->AddRectFilled(origin, p1, bg);
                dl->PushClipRect(origin, p1, true);
                canvas_stack.push_back(CanvasScope{dl, origin, true});
                push_scope(ScopeKind::Canvas);

                char cid[32];
                std::snprintf(cid, sizeof(cid), "##cv_%u", id);
                ImGui::InvisibleButton(cid, ImVec2(w, h),
                    ImGuiButtonFlags_MouseButtonLeft | ImGuiButtonFlags_MouseButtonRight | ImGuiButtonFlags_MouseButtonMiddle);
                const bool hovered   = ImGui::IsItemHovered();
                const bool active_cv = ImGui::IsItemActive();
                const bool dragging  = active_cv && ImGui::IsMouseDragging(ImGuiMouseButton_Left, 1.0f);
                const bool rdragging = active_cv && ImGui::IsMouseDragging(ImGuiMouseButton_Right, 1.0f);
                const bool mdragging = active_cv && ImGui::IsMouseDragging(ImGuiMouseButton_Middle, 1.0f);
                const bool lclick    = hovered && ImGui::IsMouseClicked(ImGuiMouseButton_Left);
                const bool rclick    = hovered && ImGui::IsMouseClicked(ImGuiMouseButton_Right);
                const bool mclick    = hovered && ImGui::IsMouseClicked(ImGuiMouseButton_Middle);
                const bool dclick    = hovered && ImGui::IsMouseDoubleClicked(ImGuiMouseButton_Left);
                const ImGuiIO& io = ImGui::GetIO();
                const float wheel = hovered ? io.MouseWheel : 0.0f;
                const ImVec2 delta  = dragging  ? io.MouseDelta : ImVec2(0.0f, 0.0f);
                const ImVec2 rdelta = rdragging ? io.MouseDelta : ImVec2(0.0f, 0.0f);
                const ImVec2 mdelta = mdragging ? io.MouseDelta : ImVec2(0.0f, 0.0f);
                const uint8_t mods  = static_cast<uint8_t>(
                    (io.KeyCtrl  ? 1u : 0u) |
                    (io.KeyShift ? 2u : 0u) |
                    (io.KeyAlt   ? 4u : 0u) |
                    (io.KeySuper ? 8u : 0u));
                const uint64_t size_key =
                    (static_cast<uint64_t>(static_cast<uint32_t>(std::max(1L, std::lround(w)))) << 32) |
                    static_cast<uint64_t>(static_cast<uint32_t>(std::max(1L, std::lround(h))));
                auto cs_it = canvas_sizes_.find(id);
                const bool size_changed = (cs_it == canvas_sizes_.end() || cs_it->second != size_key);
                if (size_changed) canvas_sizes_[id] = size_key;

                if (size_changed || hovered || dragging || rdragging || mdragging ||
                    lclick || rclick || mclick || dclick || std::fabs(wheel) > 0.001f) {
                    uint8_t ce[53]{};
                    const float mx = io.MousePos.x - origin.x;
                    const float my = io.MousePos.y - origin.y;
                    std::memcpy(ce + 0,  &mx,       4);
                    std::memcpy(ce + 4,  &my,       4);
                    std::memcpy(ce + 8,  &delta.x,  4);
                    std::memcpy(ce + 12, &delta.y,  4);
                    std::memcpy(ce + 16, &wheel,    4);
                    std::memcpy(ce + 20, &w,        4);
                    std::memcpy(ce + 24, &h,        4);
                    ce[28] = static_cast<uint8_t>(hovered ? 1u : 0u);
                    ce[29] = static_cast<uint8_t>(lclick ? 1u : 0u);
                    ce[30] = static_cast<uint8_t>(rclick ? 1u : 0u);
                    ce[31] = static_cast<uint8_t>(dragging ? 1u : 0u);
                    std::memcpy(ce + 32, &rdelta.x, 4);
                    std::memcpy(ce + 36, &rdelta.y, 4);
                    std::memcpy(ce + 40, &mdelta.x, 4);
                    std::memcpy(ce + 44, &mdelta.y, 4);
                    ce[48] = static_cast<uint8_t>(mclick ? 1u : 0u);
                    ce[49] = static_cast<uint8_t>(dclick ? 1u : 0u);
                    ce[50] = static_cast<uint8_t>(rdragging ? 1u : 0u);
                    ce[51] = static_cast<uint8_t>(mdragging ? 1u : 0u);
                    ce[52] = mods;
                    push_event(EvtKind::CanvasInput, 0, id, ce, static_cast<uint16_t>(sizeof(ce)));
                }
                (void)skip_to;
                break;
            }
            case CmdOp::CanvasImage: {
                uint32_t tid = 0, tint = 0xFFFFFFFFu;
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, u0 = 0, v0 = 0, u1 = 1, v1 = 1;
                if (!r.read(tid) || !r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) ||
                    !r.read(u0) || !r.read(v0) || !r.read(u1) || !r.read(v1) || !r.read(tint)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const uint64_t handle = resolve_texture ? resolve_texture(tid) : 0ull;
                    if (handle != 0ull) {
                        cv.dl->AddImage(
                            ImTextureRef(static_cast<ImTextureID>(handle)),
                            ImVec2(cv.origin.x + x0, cv.origin.y + y0),
                            ImVec2(cv.origin.x + x1, cv.origin.y + y1),
                            ImVec2(u0, v0), ImVec2(u1, v1), tint);
                    }
                }
                break;
            }
            case CmdOp::CanvasLine: {
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, th = 1.0f;
                uint32_t col = 0xFFFFFFFFu;
                if (!r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) || !r.read(col) || !r.read(th)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    cv.dl->AddLine(
                        ImVec2(cv.origin.x + x0, cv.origin.y + y0),
                        ImVec2(cv.origin.x + x1, cv.origin.y + y1), col, th);
                }
                break;
            }
            case CmdOp::CanvasRect: {
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, th = 1.0f;
                uint32_t col = 0xFFFFFFFFu;
                uint8_t filled = 0;
                if (!r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) || !r.read(col) || !r.read(filled) || !r.read(th)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const ImVec2 a(cv.origin.x + x0, cv.origin.y + y0);
                    const ImVec2 b(cv.origin.x + x1, cv.origin.y + y1);
                    if (filled) cv.dl->AddRectFilled(a, b, col);
                    else cv.dl->AddRect(a, b, col, 0.0f, 0, th);
                }
                break;
            }
            case CmdOp::CanvasCircle: {
                float cx = 0, cy = 0, rad = 1.0f, th = 1.0f;
                uint32_t col = 0xFFFFFFFFu;
                uint8_t filled = 0;
                if (!r.read(cx) || !r.read(cy) || !r.read(rad) || !r.read(col) || !r.read(filled) || !r.read(th)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const ImVec2 c(cv.origin.x + cx, cv.origin.y + cy);
                    if (filled) cv.dl->AddCircleFilled(c, rad, col);
                    else cv.dl->AddCircle(c, rad, col, 0, th);
                }
                break;
            }
            case CmdOp::CanvasTriangle: {
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, x2 = 0, y2 = 0;
                uint32_t col = 0xFFFFFFFFu;
                uint8_t filled = 1;
                if (!r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) || !r.read(x2) || !r.read(y2) ||
                    !r.read(col) || !r.read(filled)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const ImVec2 a(cv.origin.x + x0, cv.origin.y + y0);
                    const ImVec2 b(cv.origin.x + x1, cv.origin.y + y1);
                    const ImVec2 c(cv.origin.x + x2, cv.origin.y + y2);
                    if (filled) cv.dl->AddTriangleFilled(a, b, c, col);
                    else cv.dl->AddTriangle(a, b, c, col, 1.5f);
                }
                break;
            }
            case CmdOp::CanvasText: {
                float x = 0, y = 0;
                uint32_t col = 0xFFFFFFFFu;
                if (!r.read(x) || !r.read(y) || !r.read(col) || !r.read_str(s1)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    cv.dl->AddText(ImVec2(cv.origin.x + x, cv.origin.y + y), col, s1.data(), s1.data() + s1.size());
                }
                break;
            }
            case CmdOp::EndCanvas:
                pop_scope(ScopeKind::Canvas);
                break;

            case CmdOp::BeginPlot: {
                uint32_t skip_to = 0, pflags = 0;
                float w = -1.0f, h = 160.0f;
                uint8_t auto_fit = 1;
                double ymin = 0.0, ymax = 0.0;
                if (!r.read(skip_to) || !r.read(w) || !r.read(h) || !r.read(pflags) ||
                    !r.read(auto_fit) || !r.read(ymin) || !r.read(ymax) ||
                    !r.read_str(s1) || !r.read_str(s2) || !r.read_str(s3)) goto done;
                if (ImPlot::BeginPlot(s1.c_str(), ImVec2(w, h), static_cast<ImPlotFlags>(pflags))) {
                    const ImPlotAxisFlags af = auto_fit ? ImPlotAxisFlags_AutoFit : ImPlotAxisFlags_None;
                    ImPlot::SetupAxes(s2.empty() ? nullptr : s2.c_str(), s3.empty() ? nullptr : s3.c_str(), af, af);
                    if (ymax > ymin) {
                        ImPlot::SetupAxisLimits(ImAxis_Y1, ymin, ymax, auto_fit ? ImPlotCond_Once : ImPlotCond_Always);
                    }
                    push_scope(ScopeKind::Plot);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::PlotLine: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                uint8_t shaded = 0;
                float x_start = 0.0f, x_step = 1.0f;
                if (!r.read(abgr) || !r.read(shaded) || !r.read(count) || !r.read(x_start) || !r.read(x_step)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_pl_warns{0};
                    if (s_pl_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotLine '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.LineColor = c;
                    if (shaded) {
                        spec.FillColor = c;
                        spec.FillAlpha = 0.22f;
                        spec.Flags = ImPlotLineFlags_Shaded;
                    }
                    ImPlot::PlotLine(s1.c_str(), plot_ys.data(), static_cast<int>(count),
                                     static_cast<double>(x_step), static_cast<double>(x_start), spec);
                }
                break;
            }
            case CmdOp::PlotLineXY: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                if (!r.read(abgr) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float) * 2u)) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float) * 2u;
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_plxy_warns{0};
                    if (s_plxy_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotLineXY '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_xs.resize(count);
                plot_ys.resize(count);
                if (count > 0) {
                    const size_t bytes = static_cast<size_t>(count) * sizeof(float);
                    std::memcpy(plot_xs.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                    std::memcpy(plot_ys.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    spec.LineColor = abgr_to_vec4(abgr);
                    ImPlot::PlotLine(s1.c_str(), plot_xs.data(), plot_ys.data(), static_cast<int>(count), spec);
                }
                break;
            }
            case CmdOp::PlotHLine: {
                uint32_t abgr = 0xFFFFFFFFu;
                double yval = 0.0;
                if (!r.read(abgr) || !r.read(yval) || !r.read_str(s1)) goto done;
                if (open_plots > 0) {
                    ImPlotSpec spec{};
                    spec.LineColor = abgr_to_vec4(abgr);
                    spec.Flags = ImPlotInfLinesFlags_Horizontal;
                    ImPlot::PlotInfLines(s1.c_str(), &yval, 1, spec);
                }
                break;
            }
            case CmdOp::EndPlot:
                pop_scope(ScopeKind::Plot);
                break;

            // ── LECE 1.6.0: Menus, Trees, Popups, Tooltips, DragDrop, Clipper & Tables ──
            case CmdOp::BeginMenuBar: {
                uint32_t skip_to = 0;
                if (!r.read(skip_to)) goto done;
                if (ImGui::BeginMenuBar()) {
                    push_scope(ScopeKind::MenuBar);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndMenuBar:
                pop_scope(ScopeKind::MenuBar);
                break;
            case CmdOp::BeginMainMenuBar: {
                uint32_t skip_to = 0;
                if (!r.read(skip_to)) goto done;
                if (ImGui::BeginMainMenuBar()) {
                    frame_has_interactive_win = true;
                    push_scope(ScopeKind::MainMenuBar);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndMainMenuBar:
                pop_scope(ScopeKind::MainMenuBar);
                break;
            case CmdOp::BeginMenu: {
                uint32_t skip_to = 0;
                uint8_t en = 1;
                if (!r.read(skip_to) || !r.read(en) || !r.read_str(s1)) goto done;
                if (ImGui::BeginMenu(s1.c_str(), en != 0)) {
                    push_scope(ScopeKind::Menu);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndMenu:
                pop_scope(ScopeKind::Menu);
                break;
            case CmdOp::MenuItem: {
                uint32_t id = 0;
                uint8_t sel = 0, en = 1;
                if (!r.read(id) || !r.read(sel) || !r.read(en) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::MenuItem(s1.c_str(), s2.empty() ? nullptr : s2.c_str(), sel != 0, en != 0)) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::BeginTreeNode: {
                uint32_t skip_to = 0, id = 0, tflags = 0;
                int8_t force_open = -1;
                if (!r.read(skip_to) || !r.read(id) || !r.read(tflags) || !r.read(force_open) || !r.read_str(s1)) goto done;
                if (force_open >= 0) {
                    ImGui::SetNextItemOpen(force_open != 0, ImGuiCond_Always);
                }
                const bool is_open = ImGui::TreeNodeEx(s1.c_str(), static_cast<ImGuiTreeNodeFlags>(tflags));
                if (ImGui::IsItemToggledOpen()) {
                    const uint8_t v = is_open ? 1u : 0u;
                    push_event(EvtKind::CollapsingState, 0, id, &v, 1);
                }
                if (is_open) {
                    const bool pushed = (tflags & ImGuiTreeNodeFlags_NoTreePushOnOpen) == 0u;
                    tree_pushed_stack.push_back(pushed);
                    push_scope(ScopeKind::TreeNode);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndTreeNode:
                pop_scope(ScopeKind::TreeNode);
                break;
            case CmdOp::OpenPopup: {
                uint32_t pflags = 0;
                if (!r.read(pflags) || !r.read_str(s1)) goto done;
                if (fresh_frame && !s1.empty()) {
                    ImGui::OpenPopup(s1.c_str(), static_cast<ImGuiPopupFlags>(pflags));
                }
                break;
            }
            case CmdOp::BeginPopup: {
                uint32_t skip_to = 0, id = 0, wflags = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(wflags) || !r.read_str(s1)) goto done;
                (void)id;
                if (ImGui::BeginPopup(s1.c_str(), static_cast<ImGuiWindowFlags>(wflags))) {
                    frame_has_interactive_win = true;
                    push_scope(ScopeKind::Popup);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::BeginPopupContextItem: {
                uint32_t skip_to = 0, id = 0, pflags = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(pflags) || !r.read_str(s1)) goto done;
                (void)id;
                if (ImGui::BeginPopupContextItem(s1.empty() ? nullptr : s1.c_str(), static_cast<ImGuiPopupFlags>(pflags))) {
                    frame_has_interactive_win = true;
                    push_scope(ScopeKind::Popup);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::BeginPopupContextWindow: {
                uint32_t skip_to = 0, id = 0, pflags = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(pflags) || !r.read_str(s1)) goto done;
                (void)id;
                if (ImGui::BeginPopupContextWindow(s1.empty() ? nullptr : s1.c_str(), static_cast<ImGuiPopupFlags>(pflags))) {
                    frame_has_interactive_win = true;
                    push_scope(ScopeKind::Popup);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::BeginTooltip: {
                uint32_t skip_to = 0;
                if (!r.read(skip_to)) goto done;
                if (ImGui::BeginTooltip()) {
                    push_scope(ScopeKind::Tooltip);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::BeginDragDropSource: {
                uint32_t skip_to = 0, dflags = 0;
                if (!r.read(skip_to) || !r.read(dflags)) goto done;
                if (ImGui::BeginDragDropSource(static_cast<ImGuiDragDropFlags>(dflags))) {
                    push_scope(ScopeKind::DragDropSource);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::SetDragDropPayload: {
                static_assert(kMaxDndPayloadBytes == UINT16_MAX);
                uint16_t plen = 0;
                if (!r.read_str(s1) || !r.read(plen)) goto done;
                if (!r.has(plen)) goto done;
                dnd_buf.resize(plen);
                if (plen > 0) {
                    std::memcpy(dnd_buf.data(), r.data + r.pos, plen);
                    r.pos += plen;
                }
                if (open_dnd_sources > 0 && !s1.empty()) {
                    ImGui::SetDragDropPayload(s1.c_str(), plen > 0 ? dnd_buf.data() : nullptr, plen);
                }
                break;
            }
            case CmdOp::EndDragDropSource:
                pop_scope(ScopeKind::DragDropSource);
                break;
            case CmdOp::BeginDragDropTarget: {
                uint32_t skip_to = 0;
                if (!r.read(skip_to)) goto done;
                if (ImGui::BeginDragDropTarget()) {
                    push_scope(ScopeKind::DragDropTarget);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::AcceptDragDropPayload: {
                uint32_t id = 0, dflags = 0;
                if (!r.read(id) || !r.read(dflags) || !r.read_str(s1)) goto done;
                if (open_dnd_targets > 0 && !s1.empty()) {
                    if (const ImGuiPayload* payload = ImGui::AcceptDragDropPayload(s1.c_str(), static_cast<ImGuiDragDropFlags>(dflags))) {
                        const uint8_t pf = static_cast<uint8_t>((payload->IsDelivery() ? 1u : 0u) | (payload->IsPreview() ? 2u : 0u));
                        const uint16_t sz = static_cast<uint16_t>(std::min<int>(std::max(0, payload->DataSize), static_cast<int>(kMaxDndPayloadBytes)));
                        push_event(EvtKind::DragDropPayload, pf, id, payload->Data, sz);
                    }
                }
                break;
            }
            case CmdOp::EndDragDropTarget:
                pop_scope(ScopeKind::DragDropTarget);
                break;
            case CmdOp::BeginListClipper: {
                uint32_t id = 0;
                int32_t item_count = 0, sub_start = 0, sub_end = 0;
                float item_h = 0.0f;
                if (!r.read(id) || !r.read(item_count) || !r.read(sub_start) || !r.read(sub_end) || !r.read(item_h)) goto done;
                item_count = std::max<int32_t>(0, item_count);
                sub_start = std::clamp<int32_t>(sub_start, 0, item_count);
                sub_end = std::clamp<int32_t>(sub_end, sub_start, item_count);
                float row_h = (item_h > 0.0f) ? item_h : 0.0f;
                if (row_h <= 0.0f) {
                    auto hit = clipper_heights_.find(id);
                    row_h = (hit != clipper_heights_.end() && hit->second > 1.0f)
                        ? hit->second
                        : std::max(1.0f, ImGui::GetTextLineHeightWithSpacing());
                }
                const float start_y = ImGui::GetCursorScreenPos().y;
                const ImVec2 wpos = ImGui::GetWindowPos();
                const ImVec2 wsz = ImGui::GetWindowSize();
                const float vis_min_y = wpos.y;
                const float vis_max_y = wpos.y + std::max(wsz.y, row_h);
                int32_t vis_start = static_cast<int32_t>(std::floor((vis_min_y - start_y) / row_h)) - 4;
                int32_t vis_end   = static_cast<int32_t>(std::ceil((vis_max_y - start_y) / row_h)) + 4;
                vis_start = std::clamp<int32_t>(vis_start, 0, item_count);
                vis_end   = std::clamp<int32_t>(vis_end, vis_start, item_count);

                const uint64_t rng_key =
                    (static_cast<uint64_t>(static_cast<uint32_t>(vis_start)) << 32) |
                    static_cast<uint64_t>(static_cast<uint32_t>(vis_end));
                auto rit = clipper_ranges_.find(id);
                if (rit == clipper_ranges_.end() || rit->second != rng_key) {
                    clipper_ranges_[id] = rng_key;
                    uint8_t ev[12]{};
                    std::memcpy(ev + 0, &vis_start, 4);
                    std::memcpy(ev + 4, &vis_end, 4);
                    std::memcpy(ev + 8, &row_h, 4);
                    push_event(EvtKind::ListClipperRange, 0, id, ev, 12);
                }

                const bool in_tbl = open_tables > 0;
                if (sub_start > 0) {
                    const float top_h = static_cast<float>(sub_start) * row_h;
                    if (in_tbl) ImGui::TableNextRow(0, top_h);
                    else ImGui::Dummy(ImVec2(0.0f, top_h));
                }
                clipper_stack.push_back(ClipperScope{
                    id, item_count, sub_start, sub_end, row_h, ImGui::GetCursorScreenPos().y, in_tbl
                });
                push_scope(ScopeKind::ListClipper);
                break;
            }
            case CmdOp::EndListClipper:
                pop_scope(ScopeKind::ListClipper);
                break;
            case CmdOp::TableSetupColumnEx: {
                uint32_t cflags = 0, user_id = 0;
                float w = 0.0f;
                if (!r.read(cflags) || !r.read(w) || !r.read(user_id) || !r.read_str(s1)) goto done;
                if (open_tables > 0) {
                    ImGui::TableSetupColumn(s1.c_str(), static_cast<ImGuiTableColumnFlags>(cflags), w, static_cast<ImGuiID>(user_id));
                }
                break;
            }
            case CmdOp::TableGetSortSpecs: {
                uint32_t tid = 0;
                if (!r.read(tid)) goto done;
                if (open_tables > 0) {
                    ImGuiTableSortSpecs* ss = ImGui::TableGetSortSpecs();
                    if (ss && ss->SpecsDirty) {
                        const uint8_t cnt = static_cast<uint8_t>(std::min<int>(std::max(0, ss->SpecsCount), 64));
                        uint8_t buf[1 + 64 * 9]{};
                        buf[0] = cnt;
                        for (uint8_t i = 0; i < cnt; ++i) {
                            const auto& sp = ss->Specs[i];
                            const size_t off = 1u + static_cast<size_t>(i) * 9u;
                            const int16_t ci = sp.ColumnIndex;
                            const int16_t so = sp.SortOrder;
                            const uint8_t dir = static_cast<uint8_t>(sp.SortDirection);
                            const uint32_t uid = static_cast<uint32_t>(sp.ColumnUserID);
                            std::memcpy(buf + off + 0, &ci, 2);
                            std::memcpy(buf + off + 2, &so, 2);
                            buf[off + 4] = dir;
                            std::memcpy(buf + off + 5, &uid, 4);
                        }
                        push_event(EvtKind::TableSortSpecs, 0, tid, buf, static_cast<uint16_t>(1u + static_cast<size_t>(cnt) * 9u));
                        ss->SpecsDirty = false;
                    }
                }
                break;
            }
            case CmdOp::TableSetBgColor: {
                int32_t target = 0, col_idx = -1;
                uint32_t abgr = 0;
                if (!r.read(target) || !r.read(abgr) || !r.read(col_idx)) goto done;
                if (open_tables > 0 && target >= ImGuiTableBgTarget_None && target <= ImGuiTableBgTarget_CellBg) {
                    ImGui::TableSetBgColor(static_cast<ImGuiTableBgTarget>(target), abgr, col_idx);
                }
                break;
            }

            // ── LECE 1.6.0: Interactive Widgets & Queries ──
            case CmdOp::RadioButton: {
                uint32_t id = 0;
                uint8_t act = 0;
                if (!r.read(id) || !r.read(act) || !r.read_str(s1)) goto done;
                if (ImGui::RadioButton(s1.c_str(), act != 0)) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::InputFloat: {
                uint32_t id = 0, iflags = 0;
                float val = 0, step = 0, step_fast = 0;
                if (!r.read(id) || !r.read(val) || !r.read(step) || !r.read(step_fast) ||
                    !r.read(iflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::InputFloat(s1.c_str(), &val, step, step_fast, s2.empty() ? "%.3f" : s2.c_str(), static_cast<ImGuiInputTextFlags>(iflags))) {
                    push_event(EvtKind::Float, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::InputDouble: {
                uint32_t id = 0, iflags = 0;
                double val = 0, step = 0, step_fast = 0;
                if (!r.read(id) || !r.read(val) || !r.read(step) || !r.read(step_fast) ||
                    !r.read(iflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::InputDouble(s1.c_str(), &val, step, step_fast, s2.empty() ? "%.6f" : s2.c_str(), static_cast<ImGuiInputTextFlags>(iflags))) {
                    push_event(EvtKind::Double, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::InputTextMultiline: {
                uint32_t id = 0, iflags = 0;
                uint16_t max_len = 4096;
                uint8_t force_set = 0;
                float w = 0.0f, h = 0.0f;
                if (!r.read(id) || !r.read(iflags) || !r.read(max_len) || !r.read(force_set) ||
                    !r.read(w) || !r.read(h) || !r.read_str(s1) || !r.read_str(s3)) goto done;
                if (max_len == 0) max_len = 1024;

                const size_t fixed_cap = static_cast<size_t>(max_len) + 1u;
                auto& buf = acquire_input_text_buffer(id);
                const bool is_active = (active_input_widget_id_ == id);
                const bool do_force = (force_set != 0 && fresh_frame);
                const size_t copy_len = utf8_clamp_len(s3, max_len);
                if (buf.empty() || !is_active) {
                    if (buf.size() != fixed_cap) buf.assign(fixed_cap, '\0');
                    if (copy_len > 0) std::memcpy(buf.data(), s3.data(), copy_len);
                    buf[copy_len] = '\0';
                } else if (buf.size() != fixed_cap) {
                    const void* nul = std::memchr(buf.data(), '\0', buf.size());
                    size_t existing = nul ? static_cast<size_t>(static_cast<const char*>(nul) - buf.data()) : buf.size();
                    existing = std::min<size_t>(existing, max_len);
                    buf.resize(fixed_cap, '\0');
                    buf[existing] = '\0';
                }

                auto final_flags = static_cast<ImGuiInputTextFlags>(iflags) &
                    ~(ImGuiInputTextFlags_CallbackResize | ImGuiInputTextFlags_CallbackAlways);
                InputTextCbState cb_state{};
                cb_state.runtime = this;
                cb_state.widget_id = id;
                if (do_force && is_active) {
                    cb_state.force_text = s3.data();
                    cb_state.force_text_len = static_cast<int>(copy_len);
                    cb_state.apply_force = true;
                    final_flags |= ImGuiInputTextFlags_CallbackAlways;
                }
                const bool has_enter = (final_flags & ImGuiInputTextFlags_EnterReturnsTrue) != 0;
                const bool ret = ImGui::InputTextMultiline(
                    s1.c_str(), buf.data(), buf.size(), ImVec2(w, h), final_flags, input_text_callback, &cb_state);

                const bool now_active = ImGui::IsItemActive();
                if (do_force && !cb_state.applied_force && !now_active) {
                    if (copy_len > 0) std::memcpy(buf.data(), s3.data(), copy_len);
                    buf[copy_len] = '\0';
                }
                if (now_active) {
                    active_input_widget_id_ = id;
                    active_input_seen = true;
                } else if (active_input_widget_id_ == id) {
                    active_input_widget_id_ = 0;
                }
                const void* nul = std::memchr(buf.data(), '\0', buf.size());
                const size_t cur_len = nul ? static_cast<size_t>(static_cast<const char*>(nul) - buf.data()) : (buf.size() - 1u);
                const uint16_t emit_len = static_cast<uint16_t>(std::min<size_t>(cur_len, 0xFFFFu));
                if (has_enter && ret) {
                    push_event(EvtKind::TextSubmit, 0, id, buf.data(), emit_len);
                } else if (ImGui::IsItemEdited() && !cb_state.applied_force) {
                    push_event(EvtKind::TextChanged, 0, id, buf.data(), emit_len);
                }
                break;
            }
            case CmdOp::DragFloat: {
                uint32_t id = 0, sflags = 0;
                float val = 0, speed = 1.0f, vmin = 0, vmax = 0;
                if (!r.read(id) || !r.read(val) || !r.read(speed) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read(sflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::DragFloat(s1.c_str(), &val, speed, vmin, vmax, s2.empty() ? "%.3f" : s2.c_str(), static_cast<ImGuiSliderFlags>(sflags))) {
                    push_event(EvtKind::Float, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::DragInt: {
                uint32_t id = 0, sflags = 0;
                int32_t val = 0, vmin = 0, vmax = 0;
                float speed = 1.0f;
                if (!r.read(id) || !r.read(val) || !r.read(speed) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read(sflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::DragInt(s1.c_str(), &val, speed, vmin, vmax, s2.empty() ? "%d" : s2.c_str(), static_cast<ImGuiSliderFlags>(sflags))) {
                    push_event(EvtKind::Int, 0, id, &val, sizeof(val));
                }
                break;
            }
            case CmdOp::DragFloat2: {
                uint32_t id = 0, sflags = 0;
                float v[2]{}, speed = 1.0f, vmin = 0, vmax = 0;
                if (!r.read(id) || !r.read(v[0]) || !r.read(v[1]) || !r.read(speed) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read(sflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::DragFloat2(s1.c_str(), v, speed, vmin, vmax, s2.empty() ? "%.3f" : s2.c_str(), static_cast<ImGuiSliderFlags>(sflags))) {
                    push_event(EvtKind::Vec2, 0, id, v, sizeof(v));
                }
                break;
            }
            case CmdOp::DragFloat3: {
                uint32_t id = 0, sflags = 0;
                float v[3]{}, speed = 1.0f, vmin = 0, vmax = 0;
                if (!r.read(id) || !r.read(v[0]) || !r.read(v[1]) || !r.read(v[2]) || !r.read(speed) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read(sflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::DragFloat3(s1.c_str(), v, speed, vmin, vmax, s2.empty() ? "%.3f" : s2.c_str(), static_cast<ImGuiSliderFlags>(sflags))) {
                    push_event(EvtKind::Vec3, 0, id, v, sizeof(v));
                }
                break;
            }
            case CmdOp::SliderFloat2: {
                uint32_t id = 0, sflags = 0;
                float v[2]{}, vmin = 0, vmax = 1;
                if (!r.read(id) || !r.read(v[0]) || !r.read(v[1]) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read(sflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::SliderFloat2(s1.c_str(), v, vmin, vmax, s2.empty() ? "%.2f" : s2.c_str(), static_cast<ImGuiSliderFlags>(sflags))) {
                    push_event(EvtKind::Vec2, 0, id, v, sizeof(v));
                }
                break;
            }
            case CmdOp::SliderFloat3: {
                uint32_t id = 0, sflags = 0;
                float v[3]{}, vmin = 0, vmax = 1;
                if (!r.read(id) || !r.read(v[0]) || !r.read(v[1]) || !r.read(v[2]) || !r.read(vmin) || !r.read(vmax) ||
                    !r.read(sflags) || !r.read_str(s1) || !r.read_str(s2)) goto done;
                if (ImGui::SliderFloat3(s1.c_str(), v, vmin, vmax, s2.empty() ? "%.2f" : s2.c_str(), static_cast<ImGuiSliderFlags>(sflags))) {
                    push_event(EvtKind::Vec3, 0, id, v, sizeof(v));
                }
                break;
            }
            case CmdOp::ColorEdit3: {
                uint32_t id = 0, cflags = 0;
                float c[3]{};
                if (!r.read(id) || !r.read(c[0]) || !r.read(c[1]) || !r.read(c[2]) || !r.read(cflags) || !r.read_str(s1)) goto done;
                if (ImGui::ColorEdit3(s1.c_str(), c, static_cast<ImGuiColorEditFlags>(cflags))) {
                    push_event(EvtKind::Vec3, 0, id, c, sizeof(c));
                }
                break;
            }
            case CmdOp::ColorEdit4: {
                uint32_t id = 0, cflags = 0;
                float c[4]{};
                if (!r.read(id) || !r.read(c[0]) || !r.read(c[1]) || !r.read(c[2]) || !r.read(c[3]) || !r.read(cflags) || !r.read_str(s1)) goto done;
                if (ImGui::ColorEdit4(s1.c_str(), c, static_cast<ImGuiColorEditFlags>(cflags))) {
                    push_event(EvtKind::Vec4, 0, id, c, sizeof(c));
                }
                break;
            }
            case CmdOp::ColorPicker4: {
                uint32_t id = 0, cflags = 0;
                float c[4]{};
                if (!r.read(id) || !r.read(c[0]) || !r.read(c[1]) || !r.read(c[2]) || !r.read(c[3]) || !r.read(cflags) || !r.read_str(s1)) goto done;
                if (ImGui::ColorPicker4(s1.c_str(), c, static_cast<ImGuiColorEditFlags>(cflags))) {
                    push_event(EvtKind::Vec4, 0, id, c, sizeof(c));
                }
                break;
            }
            case CmdOp::ColorButton: {
                uint32_t id = 0, cflags = 0;
                float cr = 0, cg = 0, cb = 0, ca = 1, w = 0, h = 0;
                if (!r.read(id) || !r.read(cr) || !r.read(cg) || !r.read(cb) || !r.read(ca) ||
                    !r.read(cflags) || !r.read(w) || !r.read(h) || !r.read_str(s1)) goto done;
                if (ImGui::ColorButton(s1.c_str(), ImVec4(cr, cg, cb, ca), static_cast<ImGuiColorEditFlags>(cflags), ImVec2(w, h))) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::ImageButton: {
                uint32_t id = 0, tid = 0, bg = 0, tint = 0xFFFFFFFFu;
                float w = 0, h = 0, u0 = 0, v0 = 0, u1 = 1, v1 = 1;
                if (!r.read(id) || !r.read(tid) || !r.read(w) || !r.read(h) ||
                    !r.read(u0) || !r.read(v0) || !r.read(u1) || !r.read(v1) ||
                    !r.read(bg) || !r.read(tint) || !r.read_str(s1)) goto done;
                const uint64_t handle = resolve_texture ? resolve_texture(tid) : 0ull;
                if (handle != 0ull) {
                    if (ImGui::ImageButton(
                            s1.c_str(),
                            ImTextureRef(static_cast<ImTextureID>(handle)),
                            ImVec2(w, h),
                            ImVec2(u0, v0),
                            ImVec2(u1, v1),
                            abgr_to_vec4(bg),
                            abgr_to_vec4(tint))) {
                        push_event(EvtKind::Click, 1u, id);
                    }
                } else if (ImGui::Button(s1.c_str(), ImVec2(w, h))) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::ArrowButton: {
                uint32_t id = 0;
                int32_t dir = ImGuiDir_Right;
                if (!r.read(id) || !r.read(dir) || !r.read_str(s1)) goto done;
                if (dir < ImGuiDir_Left || dir > ImGuiDir_Down) dir = ImGuiDir_Right;
                if (ImGui::ArrowButton(s1.c_str(), static_cast<ImGuiDir>(dir))) {
                    push_event(EvtKind::Click, 1u, id);
                }
                break;
            }
            case CmdOp::ImageTinted: {
                uint32_t tid = 0, bg = 0, tint = 0xFFFFFFFFu;
                float w = 0, h = 0, u0 = 0, v0 = 0, u1 = 1, v1 = 1;
                if (!r.read(tid) || !r.read(w) || !r.read(h) ||
                    !r.read(u0) || !r.read(v0) || !r.read(u1) || !r.read(v1) ||
                    !r.read(bg) || !r.read(tint)) goto done;
                const uint64_t handle = resolve_texture ? resolve_texture(tid) : 0ull;
                if (handle != 0ull) {
                    ImGui::ImageWithBg(
                        ImTextureRef(static_cast<ImTextureID>(handle)),
                        ImVec2(w, h),
                        ImVec2(u0, v0),
                        ImVec2(u1, v1),
                        abgr_to_vec4(bg),
                        abgr_to_vec4(tint));
                } else {
                    ImGui::Dummy(ImVec2(w, h));
                }
                break;
            }
            case CmdOp::ProbeItemState: {
                uint32_t pid = 0, hflags = 0;
                if (!r.read(pid) || !r.read(hflags)) goto done;
                uint8_t bits = 0;
                if (ImGui::IsItemHovered(static_cast<ImGuiHoveredFlags>(hflags))) bits |= 1u << 0;
                if (ImGui::IsItemActive()) bits |= 1u << 1;
                if (ImGui::IsItemEdited()) bits |= 1u << 2;
                if (ImGui::IsItemClicked(ImGuiMouseButton_Left)) bits |= 1u << 3;
                if (ImGui::IsItemClicked(ImGuiMouseButton_Right)) bits |= 1u << 4;
                if (ImGui::IsItemClicked(ImGuiMouseButton_Middle)) bits |= 1u << 5;
                if (bits != 0u) {
                    push_event(EvtKind::ItemState, 0, pid, &bits, 1);
                }
                break;
            }
            case CmdOp::QueryLayout: {
                uint32_t qid = 0;
                uint8_t kind = 0;
                if (!r.read(qid) || !r.read(kind)) goto done;
                ImVec2 v(0.0f, 0.0f);
                if (kind == 0u) v = ImGui::GetContentRegionAvail();
                else if (kind == 1u) v = ImGui::GetWindowPos();
                else if (kind == 2u) v = ImGui::GetWindowSize();
                const uint64_t key = pack_vec2_key(v.x, v.y);
                auto lit = layout_cache_.find(qid);
                if (lit == layout_cache_.end() || lit->second != key) {
                    layout_cache_[qid] = key;
                    float out[2]{v.x, v.y};
                    push_event(EvtKind::LayoutVec2, 0, qid, out, sizeof(out));
                }
                break;
            }
            case CmdOp::QueryTextSize: {
                uint32_t qid = 0;
                float wrap_w = 0.0f;
                if (!r.read(qid) || !r.read(wrap_w) || !r.read_str(s1)) goto done;
                const ImVec2 sz = ImGui::CalcTextSize(s1.data(), s1.data() + s1.size(), false, wrap_w);
                const uint64_t key = pack_vec2_key(sz.x, sz.y);
                auto lit = layout_cache_.find(qid);
                if (lit == layout_cache_.end() || lit->second != key) {
                    layout_cache_[qid] = key;
                    float out[2]{sz.x, sz.y};
                    push_event(EvtKind::LayoutVec2, 0, qid, out, sizeof(out));
                }
                break;
            }

            // ── LECE 1.6.0: Screen DrawList & Shared Primitives ──
            case CmdOp::BeginScreenDraw: {
                uint32_t skip_to = 0;
                uint8_t layer = 0;
                if (!r.read(skip_to) || !r.read(layer)) goto done;
                ImDrawList* dl = (layer == 1u) ? ImGui::GetForegroundDrawList() : ImGui::GetBackgroundDrawList();
                if (dl) {
                    canvas_stack.push_back(CanvasScope{dl, ImVec2(0.0f, 0.0f), false});
                    push_scope(ScopeKind::ScreenDraw);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::EndScreenDraw:
                pop_scope(ScopeKind::ScreenDraw);
                break;
            case CmdOp::DrawRectEx: {
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, th = 1.0f, rounding = 0.0f;
                uint32_t col = 0xFFFFFFFFu;
                uint8_t filled = 0;
                if (!r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) ||
                    !r.read(col) || !r.read(filled) || !r.read(th) || !r.read(rounding)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const ImVec2 a(cv.origin.x + x0, cv.origin.y + y0);
                    const ImVec2 b(cv.origin.x + x1, cv.origin.y + y1);
                    if (filled) cv.dl->AddRectFilled(a, b, col, rounding);
                    else cv.dl->AddRect(a, b, col, rounding, 0, th);
                }
                break;
            }
            case CmdOp::DrawCircleEx: {
                float cx = 0, cy = 0, rad = 1.0f, th = 1.0f;
                uint32_t col = 0xFFFFFFFFu;
                uint8_t filled = 0;
                int32_t segs = 0;
                if (!r.read(cx) || !r.read(cy) || !r.read(rad) || !r.read(col) ||
                    !r.read(filled) || !r.read(th) || !r.read(segs)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const ImVec2 c(cv.origin.x + cx, cv.origin.y + cy);
                    const int clamped_segs = std::clamp<int>(segs, 0, 256);
                    if (filled) cv.dl->AddCircleFilled(c, rad, col, clamped_segs);
                    else cv.dl->AddCircle(c, rad, col, clamped_segs, th);
                }
                break;
            }
            case CmdOp::DrawTriangleEx: {
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, x2 = 0, y2 = 0, th = 1.5f;
                uint32_t col = 0xFFFFFFFFu;
                uint8_t filled = 1;
                if (!r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) || !r.read(x2) || !r.read(y2) ||
                    !r.read(col) || !r.read(filled) || !r.read(th)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const ImVec2 a(cv.origin.x + x0, cv.origin.y + y0);
                    const ImVec2 b(cv.origin.x + x1, cv.origin.y + y1);
                    const ImVec2 c(cv.origin.x + x2, cv.origin.y + y2);
                    if (filled) cv.dl->AddTriangleFilled(a, b, c, col);
                    else cv.dl->AddTriangle(a, b, c, col, th);
                }
                break;
            }
            case CmdOp::DrawPolyline: {
                uint32_t count = 0, col = 0xFFFFFFFFu;
                float th = 1.0f;
                uint8_t closed = 0;
                if (!r.read(count) || !r.read(col) || !r.read(th) || !r.read(closed)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float) * 2u)) goto done;
                if (count > 16384u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float) * 2u;
                    static std::atomic<uint32_t> s_dpl_warns{0};
                    if (s_dpl_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] DrawPolyline count %u exceeds 16384; skipping.", count);
                    }
                    break;
                }
                plot_xs.resize(count);
                plot_ys.resize(count);
                if (count > 0) {
                    const size_t bytes = static_cast<size_t>(count) * sizeof(float);
                    std::memcpy(plot_xs.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                    std::memcpy(plot_ys.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                }
                if (count >= 2u && !canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    poly_pts.resize(count);
                    for (uint32_t i = 0; i < count; ++i) {
                        poly_pts[i] = ImVec2(cv.origin.x + plot_xs[i], cv.origin.y + plot_ys[i]);
                    }
                    cv.dl->AddPolyline(poly_pts.data(), static_cast<int>(count), col, th, closed ? ImDrawFlags_Closed : ImDrawFlags_None);
                }
                break;
            }
            case CmdOp::DrawConvexPolyFilled: {
                uint32_t count = 0, col = 0xFFFFFFFFu;
                if (!r.read(count) || !r.read(col)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float) * 2u)) goto done;
                if (count > 16384u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float) * 2u;
                    static std::atomic<uint32_t> s_dcpf_warns{0};
                    if (s_dcpf_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] DrawConvexPolyFilled count %u exceeds 16384; skipping.", count);
                    }
                    break;
                }
                plot_xs.resize(count);
                plot_ys.resize(count);
                if (count > 0) {
                    const size_t bytes = static_cast<size_t>(count) * sizeof(float);
                    std::memcpy(plot_xs.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                    std::memcpy(plot_ys.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                }
                if (count >= 3u && !canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    poly_pts.resize(count);
                    for (uint32_t i = 0; i < count; ++i) {
                        poly_pts[i] = ImVec2(cv.origin.x + plot_xs[i], cv.origin.y + plot_ys[i]);
                    }
                    cv.dl->AddConvexPolyFilled(poly_pts.data(), static_cast<int>(count), col);
                }
                break;
            }
            case CmdOp::DrawBezierCubic: {
                float x0 = 0, y0 = 0, x1 = 0, y1 = 0, x2 = 0, y2 = 0, x3 = 0, y3 = 0, th = 1.0f;
                uint32_t col = 0xFFFFFFFFu;
                int32_t segs = 0;
                if (!r.read(x0) || !r.read(y0) || !r.read(x1) || !r.read(y1) ||
                    !r.read(x2) || !r.read(y2) || !r.read(x3) || !r.read(y3) ||
                    !r.read(col) || !r.read(th) || !r.read(segs)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    cv.dl->AddBezierCubic(
                        ImVec2(cv.origin.x + x0, cv.origin.y + y0),
                        ImVec2(cv.origin.x + x1, cv.origin.y + y1),
                        ImVec2(cv.origin.x + x2, cv.origin.y + y2),
                        ImVec2(cv.origin.x + x3, cv.origin.y + y3),
                        col, th, std::clamp<int>(segs, 0, 256));
                }
                break;
            }
            case CmdOp::DrawTextScaled: {
                float x = 0, y = 0, fscale = 1.0f;
                uint32_t col = 0xFFFFFFFFu;
                if (!r.read(x) || !r.read(y) || !r.read(col) || !r.read(fscale) || !r.read_str(s1)) goto done;
                if (!canvas_stack.empty() && canvas_stack.back().dl) {
                    const auto& cv = canvas_stack.back();
                    const float sc = (fscale > 0.05f && fscale <= 8.0f) ? fscale : 1.0f;
                    cv.dl->AddText(
                        ImGui::GetFont(),
                        ImGui::GetFontSize() * sc,
                        ImVec2(cv.origin.x + x, cv.origin.y + y),
                        col,
                        s1.data(),
                        s1.data() + s1.size());
                }
                break;
            }

            // ── LECE 1.6.0: Fonts ──
            case CmdOp::RegisterFontChunk: {
                uint32_t fid = 0, total = 0, off = 0, clen = 0;
                if (!r.read(fid) || !r.read(total) || !r.read(off) || !r.read(clen)) goto done;
                if (clen > kMaxFontChunkBytes) {
                    if (!r.has(clen)) goto done;
                    r.pos += clen;
                    static std::atomic<uint32_t> s_rfc_warns{0};
                    if (s_rfc_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] RegisterFontChunk font %u chunk %u exceeds %u; skipping.",
                                    fid, clen, kMaxFontChunkBytes);
                    }
                    break;
                }
                if (!r.has(clen)) goto done;
                if (fresh_frame && fid != 0 && total > 100u && total <= kMaxFontBytes &&
                    static_cast<uint64_t>(off) + static_cast<uint64_t>(clen) <= static_cast<uint64_t>(total)) {
                    auto sit = staging_font_chunks_.find(fid);
                    if (sit == staging_font_chunks_.end() && staging_font_chunks_.size() >= 64u) {
                        static std::atomic<uint32_t> s_fst_warns{0};
                        if (s_fst_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                            logger_logf("WARN", "[OVERLAY] Font staging table full (64). Dropping font %u.", fid);
                        }
                        push_event(EvtKind::FontFailed, 1u, fid);
                    } else {
                        auto& buf = staging_font_chunks_[fid];
                        if (buf.size() != total) buf.assign(total, 0u);
                        if (clen > 0) {
                            std::memcpy(buf.data() + off, r.data + r.pos, clen);
                        }
                    }
                }
                r.pos += clen;
                break;
            }
            case CmdOp::CommitFont: {
                uint32_t fid = 0, cmin = 0, cmax = 0;
                float sz = 16.0f;
                uint8_t range = 0, merge = 0;
                if (!r.read(fid) || !r.read(sz) || !r.read(range) || !r.read(merge) || !r.read(cmin) || !r.read(cmax)) goto done;
                if (fresh_frame) {
                    process_font_op_commit(fid, sz, range, merge != 0, cmin, cmax);
                }
                break;
            }
            case CmdOp::RegisterFontFile: {
                uint32_t fid = 0, cmin = 0, cmax = 0;
                float sz = 16.0f;
                uint8_t range = 0, merge = 0;
                if (!r.read(fid) || !r.read(sz) || !r.read(range) || !r.read(merge) ||
                    !r.read(cmin) || !r.read(cmax) || !r.read_str(s1)) goto done;
                if (fresh_frame) {
                    process_font_op_file(fid, sz, range, merge != 0, cmin, cmax, s1);
                }
                break;
            }
            case CmdOp::DestroyFont: {
                uint32_t fid = 0;
                if (!r.read(fid)) goto done;
                if (fresh_frame) {
                    process_font_op_destroy(fid);
                }
                break;
            }
            case CmdOp::PushFont: {
                uint32_t fid = 0;
                float sz = 0.0f;
                if (!r.read(fid) || !r.read(sz)) goto done;
                ImFont* fp = nullptr;
                if (fid != 0u) {
                    auto fit = registered_fonts_.find(fid);
                    if (fit != registered_fonts_.end() && fit->second.font_ptr != nullptr) {
                        fp = fit->second.font_ptr;
                    }
                }
                const float use_sz = (sz > 0.0f) ? std::clamp(sz, 4.0f, 128.0f) : (fp ? fp->LegacySize : 0.0f);
                ImGui::PushFont(fp, use_sz);
                push_scope(ScopeKind::Font);
                break;
            }
            case CmdOp::PopFont:
                pop_scope(ScopeKind::Font);
                break;
            case CmdOp::SetWindowFontScale: {
                float sc = 1.0f;
                if (!r.read(sc)) goto done;
                if (open_windows > 0) {
                    ImGui::SetWindowFontScale(std::clamp(sc, 0.25f, 4.0f));
                }
                break;
            }

            // ── LECE 1.6.0: ImPlot Extensions ──
            case CmdOp::BeginPlotEx: {
                uint32_t skip_to = 0, id = 0, pflags = 0;
                float w = -1.0f, h = 160.0f;
                uint8_t auto_fit = 1, xscale = 0, yscale = 0, has_y2 = 0, y2scale = 0;
                double xmin = 0, xmax = 0, ymin = 0, ymax = 0, y2min = 0, y2max = 0;
                if (!r.read(skip_to) || !r.read(id) || !r.read(w) || !r.read(h) || !r.read(pflags) ||
                    !r.read(auto_fit) || !r.read(xmin) || !r.read(xmax) || !r.read(ymin) || !r.read(ymax) ||
                    !r.read(xscale) || !r.read(yscale) || !r.read(has_y2) ||
                    !r.read(y2min) || !r.read(y2max) || !r.read(y2scale) ||
                    !r.read_str(s1) || !r.read_str(s2) || !r.read_str(s3) || !r.read_str(s4)) goto done;
                (void)id;
                if (ImPlot::BeginPlot(s1.c_str(), ImVec2(w, h), static_cast<ImPlotFlags>(pflags))) {
                    const ImPlotAxisFlags af = auto_fit ? ImPlotAxisFlags_AutoFit : ImPlotAxisFlags_None;
                    ImPlot::SetupAxes(s2.empty() ? nullptr : s2.c_str(), s3.empty() ? nullptr : s3.c_str(), af, af);
                    if (xscale <= 3u && xscale != 0u) ImPlot::SetupAxisScale(ImAxis_X1, static_cast<ImPlotScale>(xscale));
                    if (yscale <= 3u && yscale != 0u) ImPlot::SetupAxisScale(ImAxis_Y1, static_cast<ImPlotScale>(yscale));
                    const ImPlotCond cond = auto_fit ? ImPlotCond_Once : ImPlotCond_Always;
                    if (xmax > xmin) ImPlot::SetupAxisLimits(ImAxis_X1, xmin, xmax, cond);
                    if (ymax > ymin) ImPlot::SetupAxisLimits(ImAxis_Y1, ymin, ymax, cond);
                    if (has_y2) {
                        ImPlot::SetupAxis(ImAxis_Y2, s4.empty() ? nullptr : s4.c_str(), ImPlotAxisFlags_AuxDefault | af);
                        if (y2scale <= 3u && y2scale != 0u) ImPlot::SetupAxisScale(ImAxis_Y2, static_cast<ImPlotScale>(y2scale));
                        if (y2max > y2min) ImPlot::SetupAxisLimits(ImAxis_Y2, y2min, y2max, cond);
                    }
                    push_scope(ScopeKind::Plot);
                } else if (!r.jump(skip_to)) {
                    goto done;
                }
                break;
            }
            case CmdOp::PlotSetupAxis: {
                uint8_t axis = 0, scale = 0;
                uint32_t aflags = 0;
                if (!r.read(axis) || !r.read(aflags) || !r.read(scale) || !r.read_str(s1)) goto done;
                if (open_plots > 0 && axis < ImAxis_COUNT) {
                    ImPlot::SetupAxis(static_cast<ImAxis>(axis), s1.empty() ? nullptr : s1.c_str(), static_cast<ImPlotAxisFlags>(aflags));
                    if (scale <= 3u) ImPlot::SetupAxisScale(static_cast<ImAxis>(axis), static_cast<ImPlotScale>(scale));
                }
                break;
            }
            case CmdOp::PlotSetupAxisLimits: {
                uint8_t axis = 0, cond = 0;
                double vmin = 0.0, vmax = 0.0;
                if (!r.read(axis) || !r.read(vmin) || !r.read(vmax) || !r.read(cond)) goto done;
                if (open_plots > 0 && axis < ImAxis_COUNT && vmax > vmin) {
                    const ImPlotCond pc = (cond == ImPlotCond_Always) ? ImPlotCond_Always : ImPlotCond_Once;
                    ImPlot::SetupAxisLimits(static_cast<ImAxis>(axis), vmin, vmax, pc);
                }
                break;
            }
            case CmdOp::PlotSetAxis: {
                uint8_t axis = 0;
                if (!r.read(axis)) goto done;
                if (open_plots > 0 && axis < ImAxis_COUNT) {
                    ImPlot::SetAxis(static_cast<ImAxis>(axis));
                }
                break;
            }
            case CmdOp::PlotLineEx: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                uint8_t shaded = 0;
                int8_t marker = ImPlotMarker_None;
                float fill_alpha = 0.25f, weight = 1.0f, marker_sz = 4.0f, x_start = 0.0f, x_step = 1.0f;
                if (!r.read(abgr) || !r.read(shaded) || !r.read(fill_alpha) || !r.read(weight) ||
                    !r.read(marker) || !r.read(marker_sz) || !r.read(count) || !r.read(x_start) || !r.read(x_step)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_plex_warns{0};
                    if (s_plex_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotLineEx '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.LineColor = c;
                    if (weight > 0.0f) spec.LineWeight = weight;
                    if (marker >= ImPlotMarker_None && marker < ImPlotMarker_COUNT) {
                        spec.Marker = marker;
                        if (marker_sz > 0.0f) spec.MarkerSize = marker_sz;
                        spec.MarkerFillColor = c;
                        spec.MarkerLineColor = c;
                    }
                    if (shaded) {
                        spec.FillColor = c;
                        spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                        spec.Flags = ImPlotLineFlags_Shaded;
                    }
                    ImPlot::PlotLine(s1.c_str(), plot_ys.data(), static_cast<int>(count),
                                     static_cast<double>(x_step), static_cast<double>(x_start), spec);
                }
                break;
            }
            case CmdOp::PlotBars: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                float fill_alpha = 0.85f;
                uint8_t horiz = 0;
                double bar_sz = 0.67, shift = 0.0;
                if (!r.read(abgr) || !r.read(fill_alpha) || !r.read(horiz) || !r.read(bar_sz) || !r.read(shift) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_pb_warns{0};
                    if (s_pb_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotBars '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.FillColor = c;
                    spec.LineColor = c;
                    spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                    if (horiz) spec.Flags = ImPlotBarsFlags_Horizontal;
                    ImPlot::PlotBars(s1.c_str(), plot_ys.data(), static_cast<int>(count), bar_sz, shift, spec);
                }
                break;
            }
            case CmdOp::PlotBarsXY: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                float fill_alpha = 0.85f;
                uint8_t horiz = 0;
                double bar_sz = 0.67;
                if (!r.read(abgr) || !r.read(fill_alpha) || !r.read(horiz) || !r.read(bar_sz) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float) * 2u)) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float) * 2u;
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_pbxy_warns{0};
                    if (s_pbxy_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotBarsXY '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_xs.resize(count);
                plot_ys.resize(count);
                if (count > 0) {
                    const size_t bytes = static_cast<size_t>(count) * sizeof(float);
                    std::memcpy(plot_xs.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                    std::memcpy(plot_ys.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.FillColor = c;
                    spec.LineColor = c;
                    spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                    if (horiz) spec.Flags = ImPlotBarsFlags_Horizontal;
                    ImPlot::PlotBars(s1.c_str(), plot_xs.data(), plot_ys.data(), static_cast<int>(count), bar_sz, spec);
                }
                break;
            }
            case CmdOp::PlotScatter: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                float fill_alpha = 1.0f, marker_sz = 4.0f;
                int8_t marker = ImPlotMarker_Circle;
                if (!r.read(abgr) || !r.read(fill_alpha) || !r.read(marker) || !r.read(marker_sz) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float) * 2u)) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float) * 2u;
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_psc_warns{0};
                    if (s_psc_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotScatter '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_xs.resize(count);
                plot_ys.resize(count);
                if (count > 0) {
                    const size_t bytes = static_cast<size_t>(count) * sizeof(float);
                    std::memcpy(plot_xs.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                    std::memcpy(plot_ys.data(), r.data + r.pos, bytes);
                    r.pos += bytes;
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.LineColor = c;
                    spec.MarkerFillColor = c;
                    spec.MarkerLineColor = c;
                    spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                    spec.Marker = (marker >= ImPlotMarker_None && marker < ImPlotMarker_COUNT)
                        ? static_cast<ImPlotMarker>(marker)
                        : ImPlotMarker_Circle;
                    if (marker_sz > 0.0f) spec.MarkerSize = marker_sz;
                    ImPlot::PlotScatter(s1.c_str(), plot_xs.data(), plot_ys.data(), static_cast<int>(count), spec);
                }
                break;
            }
            case CmdOp::PlotHistogram: {
                uint32_t abgr = 0xFFFFFFFFu, hflags = 0, count = 0;
                float fill_alpha = 0.75f;
                int32_t bins = ImPlotBin_Sturges;
                double bar_scale = 1.0, rmin = 0.0, rmax = 0.0;
                if (!r.read(abgr) || !r.read(fill_alpha) || !r.read(bins) || !r.read(bar_scale) ||
                    !r.read(rmin) || !r.read(rmax) || !r.read(hflags) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_ph_warns{0};
                    if (s_ph_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotHistogram '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.FillColor = c;
                    spec.LineColor = c;
                    spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                    spec.Flags = static_cast<ImPlotHistogramFlags>(hflags);
                    const ImPlotRange pr = (rmax > rmin) ? ImPlotRange(rmin, rmax) : ImPlotRange();
                    const int use_bins = (bins < -4 || bins == 0) ? ImPlotBin_Sturges : std::min<int>(bins, 4096);
                    ImPlot::PlotHistogram(s1.c_str(), plot_ys.data(), static_cast<int>(count), use_bins, bar_scale, pr, spec);
                }
                break;
            }
            case CmdOp::PlotHeatmap: {
                int32_t rows = 0, cols = 0, cmap = ImPlotColormap_Viridis;
                double smin = 0, smax = 0, bminx = 0, bminy = 0, bmaxx = 1, bmaxy = 1;
                uint32_t count = 0;
                if (!r.read(rows) || !r.read(cols) || !r.read(smin) || !r.read(smax) ||
                    !r.read(bminx) || !r.read(bminy) || !r.read(bmaxx) || !r.read(bmaxy) ||
                    !r.read(cmap) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1) || !r.read_str(s2)) goto done;
                    static std::atomic<uint32_t> s_phm_warns{0};
                    if (s_phm_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotHeatmap '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1) || !r.read_str(s2)) goto done;
                if (open_plots > 0 && rows > 0 && cols > 0 &&
                    static_cast<uint64_t>(rows) * static_cast<uint64_t>(cols) == static_cast<uint64_t>(count)) {
                    const int clamped_cmap = std::clamp<int>(cmap, ImPlotColormap_Deep, ImPlotColormap_Greys);
                    ImPlot::PushColormap(static_cast<ImPlotColormap>(clamped_cmap));
                    ImPlot::PlotHeatmap(
                        s1.c_str(), plot_ys.data(), rows, cols, smin, smax,
                        s2.empty() ? nullptr : s2.c_str(),
                        ImPlotPoint(bminx, bminy), ImPlotPoint(bmaxx, bmaxy));
                    ImPlot::PopColormap();
                }
                break;
            }
            case CmdOp::PlotStairs: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                uint8_t shaded = 0, pre_step = 0;
                float fill_alpha = 0.25f, x_start = 0.0f, x_step = 1.0f;
                if (!r.read(abgr) || !r.read(shaded) || !r.read(pre_step) || !r.read(fill_alpha) ||
                    !r.read(count) || !r.read(x_start) || !r.read(x_step)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_pst_warns{0};
                    if (s_pst_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotStairs '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    const ImVec4 c = abgr_to_vec4(abgr);
                    spec.LineColor = c;
                    if (shaded) {
                        spec.FillColor = c;
                        spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                        spec.Flags |= ImPlotStairsFlags_Shaded;
                    }
                    if (pre_step) spec.Flags |= ImPlotStairsFlags_PreStep;
                    ImPlot::PlotStairs(s1.c_str(), plot_ys.data(), static_cast<int>(count),
                                       static_cast<double>(x_step), static_cast<double>(x_start), spec);
                }
                break;
            }
            case CmdOp::PlotShaded: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                float fill_alpha = 0.25f;
                if (!r.read(abgr) || !r.read(fill_alpha) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float) * 3u)) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float) * 3u;
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_psh_warns{0};
                    if (s_psh_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotShaded '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_xs.resize(count);
                plot_ys.resize(count);
                plot_ys2.resize(count);
                if (count > 0) {
                    const size_t bytes = static_cast<size_t>(count) * sizeof(float);
                    std::memcpy(plot_xs.data(), r.data + r.pos, bytes);  r.pos += bytes;
                    std::memcpy(plot_ys.data(), r.data + r.pos, bytes);  r.pos += bytes;
                    std::memcpy(plot_ys2.data(), r.data + r.pos, bytes); r.pos += bytes;
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    spec.FillColor = abgr_to_vec4(abgr);
                    spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                    ImPlot::PlotShaded(s1.c_str(), plot_xs.data(), plot_ys.data(), plot_ys2.data(), static_cast<int>(count), spec);
                }
                break;
            }
            case CmdOp::PlotShadedRef: {
                uint32_t abgr = 0xFFFFFFFFu, count = 0;
                float fill_alpha = 0.25f, x_start = 0.0f, x_step = 1.0f;
                double y_ref = 0.0;
                if (!r.read(abgr) || !r.read(fill_alpha) || !r.read(y_ref) || !r.read(x_start) || !r.read(x_step) || !r.read(count)) goto done;
                if (!r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
                if (count > 100000u) {
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                    if (!r.read_str(s1)) goto done;
                    static std::atomic<uint32_t> s_pshr_warns{0};
                    if (s_pshr_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
                        logger_logf("WARN", "[OVERLAY] PlotShadedRef '%s' count %u exceeds 100000; skipping.",
                                    s1.c_str(), count);
                    }
                    break;
                }
                plot_ys.resize(count);
                if (count > 0) {
                    std::memcpy(plot_ys.data(), r.data + r.pos, static_cast<size_t>(count) * sizeof(float));
                    r.pos += static_cast<size_t>(count) * sizeof(float);
                }
                if (!r.read_str(s1)) goto done;
                if (open_plots > 0 && count > 0) {
                    ImPlotSpec spec{};
                    spec.FillColor = abgr_to_vec4(abgr);
                    spec.FillAlpha = std::clamp(fill_alpha, 0.0f, 1.0f);
                    ImPlot::PlotShaded(s1.c_str(), plot_ys.data(), static_cast<int>(count),
                                       y_ref, static_cast<double>(x_step), static_cast<double>(x_start), spec);
                }
                break;
            }
            case CmdOp::PlotVLine: {
                uint32_t abgr = 0xFFFFFFFFu;
                double xval = 0.0;
                if (!r.read(abgr) || !r.read(xval) || !r.read_str(s1)) goto done;
                if (open_plots > 0) {
                    ImPlotSpec spec{};
                    spec.LineColor = abgr_to_vec4(abgr);
                    spec.Flags = ImPlotInfLinesFlags_None;
                    ImPlot::PlotInfLines(s1.c_str(), &xval, 1, spec);
                }
                break;
            }
            case CmdOp::PlotText: {
                double x = 0, y = 0;
                float ox = 0, oy = 0;
                uint8_t vert = 0, has_col = 0;
                uint32_t abgr = 0xFFFFFFFFu;
                if (!r.read(x) || !r.read(y) || !r.read(ox) || !r.read(oy) ||
                    !r.read(vert) || !r.read(has_col) || !r.read(abgr) || !r.read_str(s1)) goto done;
                if (open_plots > 0) {
                    ImPlotSpec spec{};
                    if (vert) spec.Flags = ImPlotTextFlags_Vertical;
                    if (has_col) ImPlot::PushStyleColor(ImPlotCol_InlayText, abgr_to_vec4(abgr));
                    ImPlot::PlotText(s1.c_str(), x, y, ImVec2(ox, oy), spec);
                    if (has_col) ImPlot::PopStyleColor();
                }
                break;
            }
            case CmdOp::PlotAnnotation: {
                double x = 0, y = 0;
                uint32_t abgr = 0xFFFFFFFFu;
                float ox = 0, oy = 0;
                uint8_t clamp = 1;
                if (!r.read(x) || !r.read(y) || !r.read(abgr) || !r.read(ox) || !r.read(oy) ||
                    !r.read(clamp) || !r.read_str(s1)) goto done;
                if (open_plots > 0) {
                    ImPlot::Annotation(x, y, abgr_to_vec4(abgr), ImVec2(ox, oy), clamp != 0, "%s", s1.c_str());
                }
                break;
            }
            case CmdOp::QueryPlotState: {
                uint32_t pid = 0;
                uint8_t xa = ImAxis_X1, ya = ImAxis_Y1;
                if (!r.read(pid) || !r.read(xa) || !r.read(ya)) goto done;
                if (open_plots > 0) {
                    const bool hovered = ImPlot::IsPlotHovered();
                    if (hovered) {
                        const ImAxis x_ax = (xa < ImAxis_Y1) ? static_cast<ImAxis>(xa) : ImAxis_X1;
                        const ImAxis y_ax = (ya >= ImAxis_Y1 && ya < ImAxis_COUNT) ? static_cast<ImAxis>(ya) : ImAxis_Y1;
                        const ImPlotPoint mp = ImPlot::GetPlotMousePos(x_ax, y_ax);
                        uint8_t ev[17]{};
                        ev[0] = 1u;
                        std::memcpy(ev + 1, &mp.x, 8);
                        std::memcpy(ev + 9, &mp.y, 8);
                        push_event(EvtKind::PlotMouseState, 0, pid, ev, 17);
                    }
                }
                break;
            }

            default:
                goto done;
        }
    }

done:
    has_interactive_windows_.store(frame_has_interactive_win, std::memory_order_release);
    if (saw_passthrough_cmd) {
        std::lock_guard<std::mutex> lock(hotkey_mutex_);
        if (passthrough_vks_ != replay_frame_vks_) {
            passthrough_vks_ = replay_frame_vks_;
        }
    }
    if (!active_input_seen) {
        active_input_widget_id_ = 0;
    }
    while (!scopes.empty()) {
        close_scope(static_cast<ScopeKind>(scopes.back()));
        scopes.pop_back();
    }
    return executed;
}

#if defined(_WIN32)

void OverlayRuntime::release_synthetic_mods_locked() {
    // Held control-plane modifiers end with their window (detach, shutdown, switch): release them in that window
    // thread's key state while our subclass is still in place (sent, bounded wait; a direct call on that thread), and
    // forget them. Callers hold send_input_mutex_ so no new modifier slips in, and not yet g_wndproc_mutex, which the
    // window procedure takes for every message (the sent message would otherwise wait out the timeout).
    auto* held_hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(synthetic_mods_hwnd_.load()));
    const uint32_t held = synthetic_mods_.load();
    if (held != 0u && held_hwnd && IsWindow(held_hwnd)) {
        DWORD_PTR ignored = 0;
        SendMessageTimeoutW(held_hwnd, kWmLeceKeyState, held, 0, SMTO_ABORTIFHUNG | SMTO_BLOCK, 200, &ignored);
    }
    synthetic_mods_ = 0;
    synthetic_mods_hwnd_ = 0;
}

void OverlayRuntime::release_synthetic_mods_on_destroy(void* hwnd) {
    // The window is going away with modifiers held: release them in this (its) thread's key state, so a later window
    // on the thread does not inherit them. The record is left to send_input/detach, which find the window gone.
    const uint32_t held = synthetic_mods_.load();
    if (held == 0u || synthetic_mods_hwnd_.load() != static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd))) return;
    BYTE keys[256];
    if (GetKeyboardState(keys)) {
        apply_synthetic_modifiers(keys, held, 0u);
        SetKeyboardState(keys);
    }
}

namespace {
// Turns virtual focus off. Returns the restored slot count; *was_active tells whether it was on.
std::size_t stop_virtual_focus(const char* why, bool* was_active) {
    *was_active = virtual_focus_active();
    const std::size_t restored = virtual_focus_disable();
    if (*was_active) logger_logf("INFO", "[OVERLAY] virtual focus %s (import slots restored=%zu)", why, restored);
    return restored;
}

// Tells the game window about the deactivation it did not see while virtual focus was on, only for what is really
// the case now. WM_KILLFOCUS is not made up: it carries real focus state. `sync` (window thread only, no lock held)
// delivers at once so a later real activation can't be overtaken by a stale posted deactivation.
void tell_deactivated(HWND hwnd, bool sync) {
    if (!hwnd || !IsWindow(hwnd)) return;
    HWND fg = GetForegroundWindow();
    if (fg == hwnd) return;
    DWORD fg_pid = 0;
    const DWORD fg_tid = fg ? GetWindowThreadProcessId(fg, &fg_pid) : 0;
    const bool same_app = fg && fg_pid == GetCurrentProcessId();
    auto deliver = [&](UINT msg, WPARAM wp, LPARAM lp) {
        if (sync) SendMessageW(hwnd, msg, wp, lp); else PostMessageW(hwnd, msg, wp, lp);
    };
    deliver(WM_ACTIVATE, WA_INACTIVE, reinterpret_cast<LPARAM>(fg)); // also when fg is one of the game's own popups
    if (!same_app) deliver(WM_ACTIVATEAPP, FALSE, static_cast<LPARAM>(fg_tid));
}

// Off the window thread (attach/detach): the messages are posted.
void end_virtual_focus(HWND hwnd, const char* why) {
    bool was_active = false;
    stop_virtual_focus(why, &was_active);
    if (was_active) tell_deactivated(hwnd, false);
}
} // namespace
void OverlayRuntime::attach_window(void* hwnd_ptr) {
    auto* hwnd = static_cast<HWND>(hwnd_ptr);
    if (!hwnd || !IsWindow(hwnd)) return;
    // send_input_mutex_ for the whole switch (taken before g_wndproc_mutex, as in send_input): no input can start a
    // new held modifier on a window between its release and the subclass change.
    std::lock_guard<std::mutex> input_lock(send_input_mutex_);
    if (synthetic_mods_hwnd_ != static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd))) release_synthetic_mods_locked();
    std::lock_guard<std::mutex> lock(g_wndproc_mutex);
    if (g_subclassed_wndprocs.find(hwnd) != g_subclassed_wndprocs.end()) {
        if (g_vf_window != hwnd) {
            // Kept in the chain after a detach (third-party subclass above ours) and attached again.
            virtual_focus_wanted_.store(false, std::memory_order_release);
            end_virtual_focus(static_cast<HWND>(virtual_focus_window()), "off (window replaced)");
            g_vf_window = hwnd;
        }
        hwnd_.store(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd)), std::memory_order_release);
        return;
    }
    // If a destroyed window's HWND value was reused by a new window before send_input/detach cleared it,
    // WM_NCDESTROY already cleared the thread key state; drop the stale record so the new window starts clean.
    synthetic_mods_ = 0;
    synthetic_mods_hwnd_ = 0;
    // Virtual focus answers with the old window: end it rather than tell the game its new window is never foreground.
    // Clearing the request first keeps a late queued request from turning it on again.
    virtual_focus_wanted_.store(false, std::memory_order_release);
    g_vf_window = nullptr;
    end_virtual_focus(static_cast<HWND>(virtual_focus_window()), "off (window replaced)");
    // Unhook any older window only if our WndProc is still at the top of its chain.
    for (auto it = g_subclassed_wndprocs.begin(); it != g_subclassed_wndprocs.end(); ) {
        if (!IsWindow(it->first)) {
            it = g_subclassed_wndprocs.erase(it);
        } else if (GetWindowLongPtrW(it->first, GWLP_WNDPROC) == reinterpret_cast<LONG_PTR>(overlay_wndproc)) {
            SetWindowLongPtrW(it->first, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(it->second));
            it = g_subclassed_wndprocs.erase(it);
        } else {
            ++it;
        }
    }
    auto* prev = reinterpret_cast<WNDPROC>(
        SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(overlay_wndproc)));
    if (prev && prev != overlay_wndproc) {
        g_subclassed_wndprocs.emplace(hwnd, prev);
        g_vf_window = hwnd;
        hwnd_.store(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd)), std::memory_order_release);
        logger_logf("INFO", "[OVERLAY] Subclassed game window HWND=0x%llX",
                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(hwnd)));
    }
}

void OverlayRuntime::detach_window() {
    bool still_chained = false;
    {
        std::lock_guard<std::mutex> input_lock(send_input_mutex_);  // whole detach, see attach_window
        release_synthetic_mods_locked();
        std::lock_guard<std::mutex> lock(g_wndproc_mutex);
        // Without our subclass nothing could turn it off again or keep real deactivations from the game.
        virtual_focus_wanted_.store(false, std::memory_order_release);
        g_vf_window = nullptr; // also after shutdown, when a third-party subclass keeps our entry in the chain
        end_virtual_focus(static_cast<HWND>(virtual_focus_window()), "off (window detached)");
        for (auto it = g_subclassed_wndprocs.begin(); it != g_subclassed_wndprocs.end(); ) {
            if (!IsWindow(it->first)) {
                it = g_subclassed_wndprocs.erase(it);
            } else if (GetWindowLongPtrW(it->first, GWLP_WNDPROC) == reinterpret_cast<LONG_PTR>(overlay_wndproc)) {
                SetWindowLongPtrW(it->first, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(it->second));
                it = g_subclassed_wndprocs.erase(it);
            } else {
                // Keep chain entry when a third-party overlay subclass sits above ours.
                still_chained = true;
                ++it;
            }
        }
    }
    if (still_chained) {
        // Pin DLL outside our locks so dynamic FreeLibrary cannot unmap overlay_wndproc while chained.
        HMODULE pinned = nullptr;
        (void)GetModuleHandleExA(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCSTR>(&overlay_wndproc),
            &pinned);
    }
}

std::size_t OverlayRuntime::handle_virtual_focus_message(void* hwnd_ptr) {
    HWND hwnd = static_cast<HWND>(hwnd_ptr);
    bool on = false;
    bool was_active = false;
    std::size_t slots = 0;
    {
        // Same lock as attach/detach (then g_vf_mutex inside), so a late request can't turn it on for a window
        // that is no longer ours. Released before delivering messages: they re-enter overlay_wndproc.
        std::lock_guard<std::mutex> lock(g_wndproc_mutex);
        const bool current = hwnd == g_vf_window &&
                             reinterpret_cast<uintptr_t>(hwnd) == hwnd_.load(std::memory_order_acquire);
        if (!current) return 0; // a late message for a window we no longer subclass: attach/detach ended it already
        on = virtual_focus_wanted_.load(std::memory_order_acquire);
        if (on) {
            // Only the game's own imports: the rest of the process and the user's real foreground stay untouched.
            slots = virtual_focus_enable(GetModuleHandleW(nullptr), hwnd);
            logger_logf("INFO", "[OVERLAY] virtual focus on (import slots=%zu)", slots);
        } else {
            slots = stop_virtual_focus("off", &was_active);
        }
    }
    if (on && slots > 0) SendMessageW(hwnd, WM_ACTIVATEAPP, TRUE, 0);
    if (was_active) tell_deactivated(hwnd, true);
    return kVfHandled | (on ? (slots | kVfAppliedOn) : 0);
}
void OverlayRuntime::handle_window_ctl_message(void* hwnd_ptr) {
    auto* hwnd = static_cast<HWND>(hwnd_ptr);
    if (!hwnd || !IsWindow(hwnd)) return;
    int32_t mode = 0, w = 0, h = 0;
    {
        std::lock_guard<std::mutex> lock(win_ctl_mutex_);
        mode = pending_win_mode_;
        w = pending_win_w_;
        h = pending_win_h_;
    }

    auto save_if_needed = [&]() {
        if (has_saved_win_rect_) return;
        RECT r{};
        if (GetWindowRect(hwnd, &r)) {
            saved_win_style_ = GetWindowLongPtrW(hwnd, GWL_STYLE);
            saved_win_ex_style_ = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            saved_win_rect_[0] = r.left;
            saved_win_rect_[1] = r.top;
            saved_win_rect_[2] = r.right - r.left;
            saved_win_rect_[3] = r.bottom - r.top;
            has_saved_win_rect_ = true;
        }
    };

    switch (static_cast<nm_overlay_window_mode_t>(mode)) {
        case NM_OVERLAY_WIN_FOCUS:
            ShowWindow(hwnd, SW_RESTORE);
            SetForegroundWindow(hwnd);
            break;
        case NM_OVERLAY_WIN_WINDOWED: {
            save_if_needed();
            const int cw = (w > 100) ? w : 1600;
            const int ch = (h > 100) ? h : 900;
            const LONG_PTR style = (WS_OVERLAPPEDWINDOW | WS_VISIBLE) & ~WS_MAXIMIZE;
            RECT r{0, 0, cw, ch};
            AdjustWindowRectEx(&r, static_cast<DWORD>(style), FALSE, 0);
            SetWindowLongPtrW(hwnd, GWL_STYLE, style);
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, WS_EX_APPWINDOW);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 40, 40, r.right - r.left, r.bottom - r.top,
                         SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            break;
        }
        case NM_OVERLAY_WIN_FULLSCREEN: {
            save_if_needed();
            HMONITOR mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            MONITORINFO mi{};
            mi.cbSize = sizeof(mi);
            if (GetMonitorInfoW(mon, &mi)) {
                SetWindowLongPtrW(hwnd, GWL_STYLE, WS_POPUP | WS_VISIBLE);
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, WS_EX_APPWINDOW);
                SetWindowPos(hwnd, HWND_TOP,
                             mi.rcMonitor.left, mi.rcMonitor.top,
                             mi.rcMonitor.right - mi.rcMonitor.left,
                             mi.rcMonitor.bottom - mi.rcMonitor.top,
                             SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            }
            break;
        }
        default: // the virtual focus modes go through kWmLeceVirtualFocus
            break;
        case NM_OVERLAY_WIN_RESTORE:
            if (has_saved_win_rect_) {
                SetWindowLongPtrW(hwnd, GWL_STYLE, static_cast<LONG_PTR>(saved_win_style_));
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, static_cast<LONG_PTR>(saved_win_ex_style_));
                SetWindowPos(hwnd, HWND_NOTOPMOST,
                             saved_win_rect_[0], saved_win_rect_[1],
                             saved_win_rect_[2], saved_win_rect_[3],
                             SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            }
            break;
    }
}

#endif // _WIN32

int run_overlay_160_selftests() {
    auto fail = [](int line, const char* expr) -> int {
        std::fprintf(stderr, "OVERLAY 1.6.0 SELFTEST FAILED at line %d: %s\n", line, expr);
        return 1;
    };
#define OV_CHECK(cond) do { if (!(cond)) return fail(__LINE__, #cond); } while (0)

    // 1. Texture and font caps upgraded
    OV_CHECK(kMaxTextureCount == 2048u);
    OV_CHECK(kMaxRegisteredFonts == 256u);

    // 2. UTF-16 surrogate pair decoding (BMP, emoji U+1F600, CJK Ext B U+20000, U+10FFFF, orphaned surrogates)
    {
        Utf16SurrogateDecoder dec{};
        OV_CHECK(dec.feed(static_cast<uint16_t>('A')) == static_cast<uint32_t>('A'));
        OV_CHECK(dec.feed(0x4E2Du) == 0x4E2Du);          // BMP CJK '中'
        OV_CHECK(dec.feed(0xD83Du) == 0u);               // High surrogate of U+1F600
        OV_CHECK(dec.feed(0xDE00u) == 0x1F600u);         // Low surrogate -> U+1F600 😀
        OV_CHECK(dec.feed(0xD840u) == 0u);               // High surrogate of U+20000 (CJK Ext B)
        OV_CHECK(dec.feed(0xDC00u) == 0x20000u);
        OV_CHECK(dec.feed(0xDBFFu) == 0u);               // High surrogate of U+10FFFF
        OV_CHECK(dec.feed(0xDFFFu) == 0x10FFFFu);
        OV_CHECK(dec.feed(0xDC00u) == 0u);               // Orphaned low surrogate ignored
        OV_CHECK(dec.feed(0xD83Du) == 0u);               // Orphaned high surrogate...
        OV_CHECK(dec.feed(static_cast<uint16_t>('Z')) == static_cast<uint32_t>('Z')); // ...reset cleanly on BMP
        OV_CHECK(dec.feed(0xD83Du) == 0u);               // Consecutive high surrogates -> second pairs with low
        OV_CHECK(dec.feed(0xD83Du) == 0u);
        OV_CHECK(dec.feed(0xDE80u) == 0x1F680u);         // 🚀
    }

    // 3. Extended VK -> ImGuiKey mapping (F13-F24, VK_APPS, Browser Back/Fwd, OEM_102, Numpad Enter)
    {
        OV_CHECK(map_win32_vk_to_imgui_key(0x7Cu, false) == ImGuiKey_F13);
        OV_CHECK(map_win32_vk_to_imgui_key(0x87u, false) == ImGuiKey_F24);
        OV_CHECK(map_win32_vk_to_imgui_key(0x5Du, false) == ImGuiKey_Menu);        // VK_APPS
        OV_CHECK(map_win32_vk_to_imgui_key(0xA6u, false) == ImGuiKey_AppBack);     // VK_BROWSER_BACK
        OV_CHECK(map_win32_vk_to_imgui_key(0xA7u, false) == ImGuiKey_AppForward);  // VK_BROWSER_FORWARD
        OV_CHECK(map_win32_vk_to_imgui_key(0xE2u, false) == ImGuiKey_Oem102);
        OV_CHECK(map_win32_vk_to_imgui_key(0x0Du, false) == ImGuiKey_Enter);
        OV_CHECK(map_win32_vk_to_imgui_key(0x0Du, true)  == ImGuiKey_KeypadEnter);
        OV_CHECK(map_win32_vk_to_imgui_key(0xA1u, false) == ImGuiKey_RightShift);
        OV_CHECK(map_win32_vk_to_imgui_key(0xA3u, true)  == ImGuiKey_RightCtrl);
        OV_CHECK(map_win32_vk_to_imgui_key(0xA5u, true)  == ImGuiKey_RightAlt);
    }

    auto& rt = OverlayRuntime::instance();
    rt.reset_for_tests();

    struct Builder {
        std::vector<uint8_t> buf;
        uint32_t count = 0;
        Builder() { u32(kCmdMagic); u32(0); }
        void raw(const void* p, size_t n) {
            const auto* b = static_cast<const uint8_t*>(p);
            buf.insert(buf.end(), b, b + n);
        }
        void u8(uint8_t v) { raw(&v, sizeof(v)); }
        void i8(int8_t v) { raw(&v, sizeof(v)); }
        void u16(uint16_t v) { raw(&v, sizeof(v)); }
        void u32(uint32_t v) { raw(&v, sizeof(v)); }
        void i32(int32_t v) { raw(&v, sizeof(v)); }
        void f32(float v) { raw(&v, sizeof(v)); }
        void f64(double v) { raw(&v, sizeof(v)); }
        void str(const char* s) {
            const uint16_t n = static_cast<uint16_t>(std::strlen(s));
            u16(n);
            buf.insert(buf.end(), reinterpret_cast<const uint8_t*>(s), reinterpret_cast<const uint8_t*>(s) + n);
        }
        void hdr(CmdOp op) { u8(static_cast<uint8_t>(op)); u8(0); u16(0); ++count; }
        size_t skip() { const size_t off = buf.size(); u32(0); return off; }
        void patch(size_t off) {
            const uint32_t target = static_cast<uint32_t>(buf.size());
            std::memcpy(buf.data() + off, &target, 4);
        }
        void finalize() { std::memcpy(buf.data() + 4, &count, 4); }
    };

    // 4. Interactive always-on HUD vs click-through HUD while main overlay is hidden
    {
        OV_CHECK(!rt.is_visible());
        // Click-through BackgroundDrawList + NoMouseInputs HUD -> is_input_active() MUST stay false
        Builder ct;
        ct.hdr(CmdOp::BeginScreenDraw); const size_t sd = ct.skip(); ct.u8(0);
        ct.hdr(CmdOp::DrawRectEx); ct.f32(10); ct.f32(10); ct.f32(100); ct.f32(40); ct.u32(0xAA000000u); ct.u8(1); ct.f32(1.0f); ct.f32(6.0f);
        ct.hdr(CmdOp::DrawTextScaled); ct.f32(16); ct.f32(16); ct.u32(0xFFFFFFFFu); ct.f32(1.25f); ct.str("Click-through");
        ct.hdr(CmdOp::EndScreenDraw); ct.patch(sd);
        ct.hdr(CmdOp::BeginWindow); const size_t ws = ct.skip(); ct.u32(1); ct.u32(ImGuiWindowFlags_NoInputs); ct.u8(0); ct.str("HudNoInput##1");
        ct.hdr(CmdOp::Text); ct.str("Passive");
        ct.hdr(CmdOp::EndWindow); ct.patch(ws);
        ct.finalize();

        uint32_t ops = 0;
        OV_CHECK(rt.execute_commands_headless(1920, 1080, ct.buf.data(), static_cast<uint32_t>(ct.buf.size()), &ops));
        OV_CHECK(ops == 7u);
        OV_CHECK(!rt.has_interactive_windows());
        OV_CHECK(!rt.is_input_active());

        // Interactive always-on HUD (DrawWhenHidden without NoMouseInputs) -> is_input_active() MUST become true!
        Builder ih;
        ih.hdr(CmdOp::BeginWindow); const size_t iws = ih.skip(); ih.u32(2); ih.u32(ImGuiWindowFlags_NoTitleBar); ih.u8(0); ih.str("InteractiveHud##1");
        ih.hdr(CmdOp::SmallButton); ih.u32(3); ih.str("Toggle");
        ih.hdr(CmdOp::EndWindow); ih.patch(iws);
        ih.finalize();
        OV_CHECK(rt.execute_commands_headless(1920, 1080, ih.buf.data(), static_cast<uint32_t>(ih.buf.size()), &ops));
        OV_CHECK(rt.has_interactive_windows());
        OV_CHECK(rt.is_input_active());

        // Empty submitted frame resets has_interactive_windows to false
        OV_CHECK(rt.submit_frame(nullptr, 0, 99u) == NM_OK);
        OV_CHECK(rt.build_frame(1920, 1080, 1.0f / 60.0f, nullptr) == nullptr);
        OV_CHECK(!rt.has_interactive_windows());
        OV_CHECK(!rt.is_input_active());
    }

    // 5. Multi-renderer SetPassthroughHotkeys aggregation (no clobbering!)
    {
        Builder hk;
        hk.hdr(CmdOp::SetPassthroughHotkeys); hk.u8(2); hk.u16(0x75); hk.u16(0x76);
        hk.hdr(CmdOp::SetPassthroughHotkeys); hk.u8(2); hk.u16(0x76); hk.u16(0x77);
        hk.finalize();
        uint32_t ops = 0;
        OV_CHECK(rt.execute_commands_headless(1280, 720, hk.buf.data(), static_cast<uint32_t>(hk.buf.size()), &ops));
        OV_CHECK(rt.is_passthrough_vk(0x75));
        OV_CHECK(rt.is_passthrough_vk(0x76));
        OV_CHECK(rt.is_passthrough_vk(0x77));
        OV_CHECK(!rt.is_passthrough_vk(0x78));

        // Explicit clear with count=0
        Builder clr;
        clr.hdr(CmdOp::SetPassthroughHotkeys); clr.u8(0);
        clr.finalize();
        OV_CHECK(rt.execute_commands_headless(1280, 720, clr.buf.data(), static_cast<uint32_t>(clr.buf.size()), &ops));
        OV_CHECK(!rt.is_passthrough_vk(0x75));
        OV_CHECK(!rt.is_passthrough_vk(0x77));
    }

    // 6. Full 1.6.0 opcode sweep: ScreenDraw primitives, menus, trees, all widgets, clipper, sortable table, queries, fonts, ImPlot
    {
        // Drain any prior events
        uint8_t drain[4096];
        uint32_t dlen = 0;
        rt.poll_events(drain, sizeof(drain), &dlen);

        Builder b;
        // Screen draw (Foreground) with all new DrawList primitives
        b.hdr(CmdOp::BeginScreenDraw); const size_t sfg = b.skip(); b.u8(1);
        b.hdr(CmdOp::DrawRectEx); b.f32(5); b.f32(5); b.f32(80); b.f32(30); b.u32(0xFF00FF00u); b.u8(0); b.f32(2.0f); b.f32(4.0f);
        b.hdr(CmdOp::DrawCircleEx); b.f32(50); b.f32(50); b.f32(12); b.u32(0xFFFF0000u); b.u8(1); b.f32(1.5f); b.i32(24);
        b.hdr(CmdOp::DrawTriangleEx); b.f32(10); b.f32(10); b.f32(20); b.f32(30); b.f32(0); b.f32(30); b.u32(0xFF0000FFu); b.u8(0); b.f32(2.0f);
        b.hdr(CmdOp::DrawPolyline); b.u32(3); b.u32(0xFFFFFFFFu); b.f32(2.0f); b.u8(1);
        b.f32(0); b.f32(10); b.f32(20); b.f32(0); b.f32(15); b.f32(0);
        b.hdr(CmdOp::DrawConvexPolyFilled); b.u32(3); b.u32(0x80FFFFFFu);
        b.f32(100); b.f32(120); b.f32(110); b.f32(100); b.f32(100); b.f32(120);
        b.hdr(CmdOp::DrawBezierCubic); b.f32(0); b.f32(0); b.f32(10); b.f32(40); b.f32(50); b.f32(40); b.f32(60); b.f32(0); b.u32(0xFFFFFF00u); b.f32(2.0f); b.i32(16);
        b.hdr(CmdOp::DrawTextScaled); b.f32(12); b.f32(12); b.u32(0xFFFFFFFFu); b.f32(1.5f); b.str("Scaled");
        b.hdr(CmdOp::EndScreenDraw); b.patch(sfg);

        // Corrupt font chunk must be rejected cleanly without crashing
        b.hdr(CmdOp::RegisterFontChunk); b.u32(99); b.u32(120); b.u32(0); b.u32(8);
        for (int i = 0; i < 8; ++i) b.u8(0xAA);
        b.hdr(CmdOp::CommitFont); b.u32(99); b.f32(16.0f); b.u8(0); b.u8(0); b.u32(0); b.u32(0);

        // Window with MenuBar + all new widgets + queries + table + clipper + ImPlot
        b.hdr(CmdOp::BeginWindow); const size_t ws = b.skip(); b.u32(100); b.u32(ImGuiWindowFlags_MenuBar); b.u8(0); b.str("Full160##w");
        b.hdr(CmdOp::BeginMenuBar); const size_t mbs = b.skip();
        b.hdr(CmdOp::BeginMenu); const size_t ms = b.skip(); b.u8(1); b.str("File");
        b.hdr(CmdOp::MenuItem); b.u32(101); b.u8(0); b.u8(1); b.str("Reset"); b.str("Ctrl+R");
        b.hdr(CmdOp::EndMenu); b.patch(ms);
        b.hdr(CmdOp::EndMenuBar); b.patch(mbs);

        b.hdr(CmdOp::PushFont); b.u32(0); b.f32(18.0f);
        b.hdr(CmdOp::SetWindowFontScale); b.f32(1.1f);
        b.hdr(CmdOp::SetWindowFontScale); b.f32(1.0f);
        b.hdr(CmdOp::PopFont);

        // Nested TreeNode (both pushed and NoTreePushOnOpen)
        b.hdr(CmdOp::BeginTreeNode); const size_t tn1 = b.skip(); b.u32(110); b.u32(ImGuiTreeNodeFlags_DefaultOpen); b.i8(-1); b.str("RootTree");
        b.hdr(CmdOp::BeginTreeNode); const size_t tn2 = b.skip(); b.u32(111); b.u32(ImGuiTreeNodeFlags_DefaultOpen | ImGuiTreeNodeFlags_NoTreePushOnOpen); b.i8(-1); b.str("FlatLeaf");
        b.hdr(CmdOp::Text); b.str("Inside flat");
        b.hdr(CmdOp::EndTreeNode); b.patch(tn2);
        b.hdr(CmdOp::EndTreeNode); b.patch(tn1);

        // Widgets
        b.hdr(CmdOp::RadioButton); b.u32(120); b.u8(1); b.str("OptA");
        b.hdr(CmdOp::InputFloat); b.u32(121); b.f32(1.5f); b.f32(0.1f); b.f32(1.0f); b.u32(0); b.str("InF"); b.str("%.2f");
        b.hdr(CmdOp::InputDouble); b.u32(122); b.f64(2.5); b.f64(0.1); b.f64(1.0); b.u32(0); b.str("InD"); b.str("%.4f");
        b.hdr(CmdOp::InputTextMultiline); b.u32(123); b.u32(0); b.u16(256); b.u8(1); b.f32(200); b.f32(60); b.str("##ml"); b.str("Line1\nLine2");
        b.hdr(CmdOp::DragFloat); b.u32(124); b.f32(1.0f); b.f32(0.1f); b.f32(0.0f); b.f32(10.0f); b.u32(0); b.str("DF"); b.str("%.2f");
        b.hdr(CmdOp::DragInt); b.u32(125); b.i32(5); b.f32(1.0f); b.i32(0); b.i32(100); b.u32(0); b.str("DI"); b.str("%d");
        b.hdr(CmdOp::DragFloat2); b.u32(126); b.f32(1); b.f32(2); b.f32(0.1f); b.f32(0); b.f32(10); b.u32(0); b.str("DF2"); b.str("%.1f");
        b.hdr(CmdOp::DragFloat3); b.u32(127); b.f32(1); b.f32(2); b.f32(3); b.f32(0.1f); b.f32(0); b.f32(10); b.u32(0); b.str("DF3"); b.str("%.1f");
        b.hdr(CmdOp::SliderFloat2); b.u32(128); b.f32(0.2f); b.f32(0.8f); b.f32(0); b.f32(1); b.u32(0); b.str("SF2"); b.str("%.2f");
        b.hdr(CmdOp::SliderFloat3); b.u32(129); b.f32(0.1f); b.f32(0.5f); b.f32(0.9f); b.f32(0); b.f32(1); b.u32(0); b.str("SF3"); b.str("%.2f");
        b.hdr(CmdOp::ColorEdit3); b.u32(130); b.f32(1); b.f32(0.5f); b.f32(0); b.u32(0); b.str("CE3");
        b.hdr(CmdOp::ColorEdit4); b.u32(131); b.f32(1); b.f32(0.5f); b.f32(0); b.f32(1); b.u32(0); b.str("CE4");
        b.hdr(CmdOp::ColorPicker4); b.u32(132); b.f32(0); b.f32(1); b.f32(0); b.f32(1); b.u32(0); b.str("CP4");
        b.hdr(CmdOp::ColorButton); b.u32(133); b.f32(0.2f); b.f32(0.4f); b.f32(0.8f); b.f32(1); b.u32(0); b.f32(20); b.f32(20); b.str("CB");
        b.hdr(CmdOp::ImageTinted); b.u32(1); b.f32(32); b.f32(32); b.f32(0); b.f32(0); b.f32(1); b.f32(1); b.u32(0); b.u32(0xFFFFAA88u);
        b.hdr(CmdOp::ImageButton); b.u32(134); b.u32(1); b.f32(24); b.f32(24); b.f32(0); b.f32(0); b.f32(1); b.f32(1); b.u32(0); b.u32(0xFFFFFFFFu); b.str("ib1");
        b.hdr(CmdOp::ArrowButton); b.u32(135); b.i32(ImGuiDir_Right); b.str("ab1");
        b.hdr(CmdOp::ProbeItemState); b.u32(136); b.u32(0);

        // Non-modal popups, context menus, DragDrop
        b.hdr(CmdOp::OpenPopup); b.u32(0); b.str("mypop");
        b.hdr(CmdOp::BeginPopup); const size_t ps = b.skip(); b.u32(140); b.u32(0); b.str("mypop");
        b.hdr(CmdOp::Text); b.str("PopupBody");
        b.hdr(CmdOp::EndPopup); b.patch(ps);
        b.hdr(CmdOp::BeginPopupContextItem); const size_t pci = b.skip(); b.u32(141); b.u32(0); b.str("ctx_item");
        b.hdr(CmdOp::EndPopup); b.patch(pci);
        b.hdr(CmdOp::BeginPopupContextWindow); const size_t pcw = b.skip(); b.u32(142); b.u32(0); b.str("ctx_win");
        b.hdr(CmdOp::EndPopup); b.patch(pcw);
        b.hdr(CmdOp::BeginDragDropSource); const size_t dds = b.skip(); b.u32(0);
        b.hdr(CmdOp::SetDragDropPayload); b.str("ITEM"); b.u16(4); b.u32(42);
        b.hdr(CmdOp::EndDragDropSource); b.patch(dds);
        b.hdr(CmdOp::BeginDragDropTarget); const size_t ddt = b.skip();
        b.hdr(CmdOp::AcceptDragDropPayload); b.u32(143); b.u32(0); b.str("ITEM");
        b.hdr(CmdOp::EndDragDropTarget); b.patch(ddt);

        // Queries
        b.hdr(CmdOp::QueryLayout); b.u32(150); b.u8(0); // ContentRegionAvail
        b.hdr(CmdOp::QueryLayout); b.u32(151); b.u8(1); // WindowPos
        b.hdr(CmdOp::QueryLayout); b.u32(152); b.u8(2); // WindowSize
        b.hdr(CmdOp::QueryTextSize); b.u32(153); b.f32(0.0f); b.str("Hello World");

        // Sortable table + TableSetBgColor + virtualized ListClipper (100,000 rows!)
        b.hdr(CmdOp::BeginTable); const size_t tbs = b.skip(); b.u32(160); b.i32(2); b.u32(ImGuiTableFlags_Sortable | ImGuiTableFlags_RowBg); b.f32(300); b.f32(150); b.str("sort_tbl");
        b.hdr(CmdOp::TableSetupColumnEx); b.u32(ImGuiTableColumnFlags_DefaultSort); b.f32(0); b.u32(10); b.str("Name");
        b.hdr(CmdOp::TableSetupColumnEx); b.u32(0); b.f32(0); b.u32(20); b.str("DPS");
        b.hdr(CmdOp::TableHeadersRow);
        b.hdr(CmdOp::TableGetSortSpecs); b.u32(160);
        b.hdr(CmdOp::BeginListClipper); b.u32(161); b.i32(100000); b.i32(0); b.i32(3); b.f32(0.0f);
        for (int row = 0; row < 3; ++row) {
            b.hdr(CmdOp::TableNextRow); b.u32(0); b.f32(0);
            b.hdr(CmdOp::TableSetBgColor); b.i32(ImGuiTableBgTarget_RowBg1); b.u32(0x3000FF00u); b.i32(-1);
            b.hdr(CmdOp::TableNextColumn); b.hdr(CmdOp::Text); b.str("Row");
            b.hdr(CmdOp::TableNextColumn); b.hdr(CmdOp::Text); b.str("1234");
        }
        b.hdr(CmdOp::EndListClipper);
        b.hdr(CmdOp::EndTable); b.patch(tbs);

        // Full ImPlot 1.6.0 suite
        b.hdr(CmdOp::BeginPlotEx); const size_t pl = b.skip(); b.u32(170); b.f32(400); b.f32(200); b.u32(ImPlotFlags_Crosshairs);
        b.u8(1); b.f64(0); b.f64(10); b.f64(1); b.f64(1000); b.u8(0); b.u8(2); // Y1 Log10
        b.u8(1); b.f64(0); b.f64(100); b.u8(0); // Y2 enabled
        b.str("Plot160##p"); b.str("Time"); b.str("DPS"); b.str("FPS");
        b.hdr(CmdOp::PlotLineEx); b.u32(0xFF66D966u); b.u8(1); b.f32(0.35f); b.f32(2.0f); b.i8(0); b.f32(3.0f); b.u32(3); b.f32(0); b.f32(1); b.f32(10); b.f32(50); b.f32(120); b.str("LineEx");
        b.hdr(CmdOp::PlotSetAxis); b.u8(ImAxis_Y2);
        b.hdr(CmdOp::PlotBars); b.u32(0xFFFFB86Au); b.f32(0.8f); b.u8(0); b.f64(0.5); b.f64(0); b.u32(3); b.f32(30); b.f32(60); b.f32(55); b.str("Bars");
        b.hdr(CmdOp::PlotSetAxis); b.u8(ImAxis_Y1);
        b.hdr(CmdOp::PlotBarsXY); b.u32(0xFFAA88FFu); b.f32(0.7f); b.u8(0); b.f64(0.4); b.u32(2); b.f32(1); b.f32(2); b.f32(15); b.f32(25); b.str("BarsXY");
        b.hdr(CmdOp::PlotScatter); b.u32(0xFFFF6666u); b.f32(1.0f); b.i8(2); b.f32(5.0f); b.u32(2); b.f32(1); b.f32(3); b.f32(20); b.f32(80); b.str("Scat");
        b.hdr(CmdOp::PlotHistogram); b.u32(0xFF44AAFFu); b.f32(0.6f); b.i32(-2); b.f64(1.0); b.f64(0); b.f64(0); b.u32(0); b.u32(4); b.f32(1); b.f32(2); b.f32(2); b.f32(5); b.str("Hist");
        b.hdr(CmdOp::PlotHeatmap); b.i32(2); b.i32(2); b.f64(0); b.f64(1); b.f64(0); b.f64(0); b.f64(1); b.f64(1); b.i32(4); b.u32(4); b.f32(0.1f); b.f32(0.5f); b.f32(0.8f); b.f32(0.9f); b.str("Heat"); b.str("%.1f");
        b.hdr(CmdOp::PlotStairs); b.u32(0xFF88FF88u); b.u8(1); b.u8(1); b.f32(0.25f); b.u32(3); b.f32(0); b.f32(1); b.f32(5); b.f32(10); b.f32(7); b.str("Stairs");
        b.hdr(CmdOp::PlotShaded); b.u32(0xFF33AAFFu); b.f32(0.3f); b.u32(2); b.f32(0); b.f32(1); b.f32(1); b.f32(2); b.f32(5); b.f32(8); b.str("Band");
        b.hdr(CmdOp::PlotShadedRef); b.u32(0xFFAAFF33u); b.f32(0.2f); b.f64(0.0); b.f32(0); b.f32(1); b.u32(2); b.f32(3); b.f32(6); b.str("BandRef");
        b.hdr(CmdOp::PlotVLine); b.u32(0xFFFFFF00u); b.f64(2.5); b.str("Now");
        b.hdr(CmdOp::PlotText); b.f64(1.0); b.f64(50.0); b.f32(0); b.f32(0); b.u8(0); b.u8(1); b.u32(0xFFFFFFFFu); b.str("Peak");
        b.hdr(CmdOp::PlotAnnotation); b.f64(2.0); b.f64(80.0); b.u32(0xFFFFD940u); b.f32(10); b.f32(-10); b.u8(1); b.str("100% %s safe");
        b.hdr(CmdOp::QueryPlotState); b.u32(170); b.u8(ImAxis_X1); b.u8(ImAxis_Y1);
        b.hdr(CmdOp::EndPlot); b.patch(pl);

        b.hdr(CmdOp::EndWindow); b.patch(ws);
        b.finalize();

        uint32_t ops = 0;
        OV_CHECK(rt.execute_commands_headless(1920, 1080, b.buf.data(), static_cast<uint32_t>(b.buf.size()), &ops));
        OV_CHECK(ops >= 55u);

        // Verify LayoutVec2, TableSortSpecs, and ListClipperRange events were emitted!
        uint8_t ev_buf[4096]{};
        uint32_t ev_len = 0;
        OV_CHECK(rt.poll_events(ev_buf, sizeof(ev_buf), &ev_len) == NM_OK && ev_len > 0u);
        bool saw_layout = false, saw_sort = false, saw_clipper = false;
        size_t pos = 0;
        while (pos + 8u <= ev_len) {
            const auto kind = static_cast<EvtKind>(ev_buf[pos]);
            uint16_t plen = 0;
            std::memcpy(&plen, ev_buf + pos + 2, 2);
            pos += 8u;
            if (pos + plen > ev_len) break;
            if (kind == EvtKind::LayoutVec2) saw_layout = true;
            if (kind == EvtKind::TableSortSpecs) saw_sort = true;
            if (kind == EvtKind::ListClipperRange) saw_clipper = true;
            pos += plen;
        }
        OV_CHECK(saw_layout);
        OV_CHECK(saw_sort);
        OV_CHECK(saw_clipper);
    }

    // 7. Strict bounds check & LIFO unwind across all new 1.6.0 scopes when truncated mid-stream!
    {
        Builder tr;
        tr.hdr(CmdOp::BeginWindow); tr.u32(99999); tr.u32(200); tr.u32(ImGuiWindowFlags_MenuBar); tr.u8(0); tr.str("Unwind160##u");
        tr.hdr(CmdOp::BeginMenuBar); tr.u32(99999);
        tr.hdr(CmdOp::EndMenuBar); // close menubar before body
        tr.hdr(CmdOp::PushFont); tr.u32(0); tr.f32(16.0f);
        tr.hdr(CmdOp::BeginTreeNode); tr.u32(99999); tr.u32(201); tr.u32(ImGuiTreeNodeFlags_DefaultOpen); tr.i8(-1); tr.str("UnwindTree");
        tr.hdr(CmdOp::BeginTable); tr.u32(99999); tr.u32(202); tr.i32(2); tr.u32(0); tr.f32(0); tr.f32(0); tr.str("utbl");
        tr.hdr(CmdOp::BeginListClipper); tr.u32(203); tr.i32(500); tr.i32(0); tr.i32(1); tr.f32(18.0f);
        tr.hdr(CmdOp::BeginScreenDraw); tr.u32(99999); tr.u8(0);
        // Oversized polyline count -> must abort cleanly and unwind ALL 6 open scopes LIFO!
        tr.hdr(CmdOp::DrawPolyline); tr.u32(0xFFFFFFFFu); tr.u32(0xFFFFFFFFu); tr.f32(1.0f); tr.u8(0);
        tr.finalize();

        uint32_t ops = 0;
        OV_CHECK(rt.execute_commands_headless(1280, 720, tr.buf.data(), static_cast<uint32_t>(tr.buf.size()), &ops));
        // Subsequent clean frame must succeed with zero ImGui assertion failures
        Builder ok;
        ok.hdr(CmdOp::BeginWindow); const size_t ow = ok.skip(); ok.u32(210); ok.u32(0); ok.u8(0); ok.str("AfterUnwind");
        ok.hdr(CmdOp::Text); ok.str("Healthy");
        ok.hdr(CmdOp::EndWindow); ok.patch(ow);
        ok.finalize();
        OV_CHECK(rt.execute_commands_headless(1280, 720, ok.buf.data(), static_cast<uint32_t>(ok.buf.size()), &ops));
        OV_CHECK(ops == 3u);
    }

    // 8. MergeMode custom font commit + replace + destroy + !fresh_frame idempotence
    {
        rt.reset_for_tests();
        rt.ensure_imgui_context();
        ImGuiIO& io = ImGui::GetIO();
        io.BackendFlags |= ImGuiBackendFlags_RendererHasTextures;
        OV_CHECK(io.Fonts->Fonts.Size == 1);
        OV_CHECK(io.Fonts->Sources.Size >= 1);
        // Copy valid uncompressed ProggyForever.ttf bytes directly from the default font source.
        const auto* src_bytes = static_cast<const uint8_t*>(io.Fonts->Sources[0].FontData);
        const uint32_t src_len = static_cast<uint32_t>(io.Fonts->Sources[0].FontDataSize);
        OV_CHECK(src_bytes != nullptr && src_len > 100u);
        std::vector<uint8_t> ttf(src_bytes, src_bytes + src_len);

        // 8a. Commit a MergeMode=true font (id=10) onto the default font + a standalone font (id=11) + a sibling merged font (id=12)
        Builder fadd;
        fadd.hdr(CmdOp::RegisterFontChunk); fadd.u32(10); fadd.u32(src_len); fadd.u32(0); fadd.u32(src_len); fadd.raw(ttf.data(), ttf.size());
        fadd.hdr(CmdOp::CommitFont); fadd.u32(10); fadd.f32(16.0f); fadd.u8(static_cast<uint8_t>(FontGlyphRange::Latin)); fadd.u8(1); fadd.u32(0); fadd.u32(0);
        fadd.hdr(CmdOp::RegisterFontChunk); fadd.u32(11); fadd.u32(src_len); fadd.u32(0); fadd.u32(src_len); fadd.raw(ttf.data(), ttf.size());
        fadd.hdr(CmdOp::CommitFont); fadd.u32(11); fadd.f32(18.0f); fadd.u8(static_cast<uint8_t>(FontGlyphRange::Latin)); fadd.u8(0); fadd.u32(0); fadd.u32(0);
        fadd.hdr(CmdOp::RegisterFontChunk); fadd.u32(12); fadd.u32(src_len); fadd.u32(0); fadd.u32(src_len); fadd.raw(ttf.data(), ttf.size());
        fadd.hdr(CmdOp::CommitFont); fadd.u32(12); fadd.f32(18.0f); fadd.u8(static_cast<uint8_t>(FontGlyphRange::Latin)); fadd.u8(1); fadd.u32(0); fadd.u32(0);
        fadd.hdr(CmdOp::BeginWindow); const size_t w1 = fadd.skip(); fadd.u32(300); fadd.u32(0); fadd.u8(0); fadd.str("FontMerge");
        fadd.hdr(CmdOp::PushFont); fadd.u32(11); fadd.f32(18.0f);
        fadd.hdr(CmdOp::Text); fadd.str("Custom+Merged");
        fadd.hdr(CmdOp::PopFont);
        fadd.hdr(CmdOp::EndWindow); fadd.patch(w1);
        fadd.finalize();

        rt.set_visible(true);
        OV_CHECK(rt.submit_frame(fadd.buf.data(), static_cast<uint32_t>(fadd.buf.size()), 1) == NM_OK);
        ImDrawData* dd1 = rt.build_frame(1280, 720, 1.0f / 60.0f, [](uint32_t) -> uint64_t { return 0; });
        OV_CHECK(dd1 != nullptr);
        // Default font (index 0, with id=10 merged) + standalone font id=11 (with id=12 merged) => 2 ImFonts in atlas
        OV_CHECK(io.Fonts->Fonts.Size == 2);

        // 8b. Re-rendering the SAME sequence (!fresh_frame) MUST be a no-op for font ops (no duplicate sources/rebuilds)
        const int sources_before = io.Fonts->Sources.Size;
        ImDrawData* dd1_repeat = rt.build_frame(1280, 720, 1.0f / 60.0f, [](uint32_t) -> uint64_t { return 0; });
        OV_CHECK(dd1_repeat != nullptr);
        OV_CHECK(io.Fonts->Sources.Size == sources_before);

        // 8c. Destroying the MergeMode font (id=10) MUST NOT delete the host default font;
        //     atlas rebuilds cleanly on the next frame with default + id=11 + id=12 intact!
        Builder fdel;
        fdel.hdr(CmdOp::DestroyFont); fdel.u32(10);
        fdel.hdr(CmdOp::BeginWindow); const size_t w2 = fdel.skip(); fdel.u32(301); fdel.u32(0); fdel.u8(0); fdel.str("AfterDestroyMerge");
        fdel.hdr(CmdOp::Text); fdel.str("DefaultStillAlive");
        fdel.hdr(CmdOp::EndWindow); fdel.patch(w2);
        fdel.finalize();

        OV_CHECK(rt.submit_frame(fdel.buf.data(), static_cast<uint32_t>(fdel.buf.size()), 2) == NM_OK);
        OV_CHECK(rt.build_frame(1280, 720, 1.0f / 60.0f, [](uint32_t) -> uint64_t { return 0; }) != nullptr);

        // Frame 3 triggers sync_font_atlas_before_new_frame() cleanly rebuilding atlas without id=10!
        Builder fafter;
        fafter.hdr(CmdOp::BeginWindow); const size_t w3 = fafter.skip(); fafter.u32(302); fafter.u32(0); fafter.u8(0); fafter.str("RebuiltAtlas");
        fafter.hdr(CmdOp::PushFont); fafter.u32(11); fafter.f32(18.0f);
        fafter.hdr(CmdOp::Text); fafter.str("Survived");
        fafter.hdr(CmdOp::PopFont);
        fafter.hdr(CmdOp::EndWindow); fafter.patch(w3);
        fafter.finalize();

        OV_CHECK(rt.submit_frame(fafter.buf.data(), static_cast<uint32_t>(fafter.buf.size()), 3) == NM_OK);
        OV_CHECK(rt.build_frame(1280, 720, 1.0f / 60.0f, [](uint32_t) -> uint64_t { return 0; }) != nullptr);
        OV_CHECK(io.Fonts->Fonts.Size == 2); // default font + surviving id=11!
        OV_CHECK(io.Fonts->Sources.Size == 3); // default + id=11 + id=12 (id=10 gone cleanly!)
    }

    // 9. Synchronous texture admission, coalescing, destroy+create at limit, double-destroy, failure & invalidation
    {
        rt.reset_for_tests();
        const uint8_t px[4] = {0xFF, 0x00, 0x00, 0xFF};
        for (uint32_t i = 1; i <= kMaxTextureCount; ++i) {
            OV_CHECK(rt.upload_texture(i, 1, 1, px) == NM_OK);
        }
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount);

        // Past limit: refused synchronously, no pending op added
        OV_CHECK(rt.upload_texture(kMaxTextureCount + 1u, 1, 1, px) == NM_ERR_QUEUE_FULL);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount);

        // Updating an existing texture at the limit succeeds
        const uint8_t px2[4] = {0x00, 0xFF, 0x00, 0xFF};
        OV_CHECK(rt.upload_texture(1u, 1, 1, px2) == NM_OK);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount);

        // Destroy one + create one in the same frame succeeds (double-destroy keeps slot free)
        OV_CHECK(rt.destroy_texture(2u) == NM_OK);
        OV_CHECK(rt.destroy_texture(2u) == NM_OK);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount - 1u);
        OV_CHECK(rt.upload_texture(kMaxTextureCount + 1u, 1, 1, px) == NM_OK);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount);

        // Drain pending queue: contains the queued destroy(2) plus kMaxTextureCount uploads
        auto drained = rt.take_pending_textures();
        OV_CHECK(drained.size() == kMaxTextureCount + 1u);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount);

        // notify_texture_failed frees the slot for non-live textures and emits EvtKind::TextureFailed
        rt.notify_texture_failed(3u, 2u, false);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount - 1u);
        uint8_t evbuf[256];
        uint32_t evlen = 0;
        OV_CHECK(rt.poll_events(evbuf, sizeof(evbuf), &evlen) == NM_OK);
        OV_CHECK(evlen >= 8u);
        OV_CHECK(evbuf[0] == static_cast<uint8_t>(EvtKind::TextureFailed));
        OV_CHECK(evbuf[1] == 2u);
        uint32_t ev_tid = 0;
        std::memcpy(&ev_tid, evbuf + 4, 4);
        OV_CHECK(ev_tid == 3u);

        // notify_texture_failed with had_live_texture=true sets retained_live flag and keeps slot
        rt.notify_texture_failed(4u, 3u, true);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount - 1u);
        evlen = 0;
        OV_CHECK(rt.poll_events(evbuf, sizeof(evbuf), &evlen) == NM_OK);
        OV_CHECK(evlen >= 8u);
        OV_CHECK(evbuf[0] == static_cast<uint8_t>(EvtKind::TextureFailed));
        OV_CHECK(evbuf[1] == (3u | kTexFailedRetainedLiveFlag));

        // notify_texture_failed with newer pending upload sets retained_live flag and keeps slot
        OV_CHECK(rt.upload_texture(3u, 1, 1, px) == NM_OK);
        rt.notify_texture_failed(3u, 2u, false);
        OV_CHECK(rt.tracked_texture_count() == kMaxTextureCount);
        evlen = 0;
        OV_CHECK(rt.poll_events(evbuf, sizeof(evbuf), &evlen) == NM_OK);
        OV_CHECK(evlen >= 8u);
        OV_CHECK(evbuf[0] == static_cast<uint8_t>(EvtKind::TextureFailed));
        OV_CHECK(evbuf[1] == (2u | kTexFailedRetainedLiveFlag));

        // notify_textures_invalidated clears both pending ops and tracked IDs, emitting TexturesInvalidated
        rt.notify_textures_invalidated();
        OV_CHECK(rt.tracked_texture_count() == 0u);
        OV_CHECK(rt.take_pending_textures().empty());
        evlen = 0;
        OV_CHECK(rt.poll_events(evbuf, sizeof(evbuf), &evlen) == NM_OK);
        OV_CHECK(evlen >= 8u);
        OV_CHECK(evbuf[0] == static_cast<uint8_t>(EvtKind::TexturesInvalidated));

        // Invalid font emits EvtKind::FontFailed instead of silently dropping
        rt.ensure_imgui_context();
        ImGui::GetIO().BackendFlags |= ImGuiBackendFlags_RendererHasTextures;
        std::vector<uint8_t> bad_font(200, 0xAA);
        Builder bfont;
        bfont.hdr(CmdOp::RegisterFontChunk);
        bfont.u32(77u);
        bfont.u32(static_cast<uint32_t>(bad_font.size()));
        bfont.u32(0u);
        bfont.u32(static_cast<uint32_t>(bad_font.size()));
        bfont.raw(bad_font.data(), bad_font.size());
        bfont.hdr(CmdOp::CommitFont);
        bfont.u32(77u); bfont.f32(16.0f); bfont.u8(0); bfont.u8(0); bfont.u32(0); bfont.u32(0);
        bfont.finalize();
        rt.set_visible(true);
        evlen = 0;
        OV_CHECK(rt.poll_events(evbuf, sizeof(evbuf), &evlen) == NM_OK); // drain VisibilityChanged
        OV_CHECK(rt.submit_frame(bfont.buf.data(), static_cast<uint32_t>(bfont.buf.size()), 50u) == NM_OK);
        (void)rt.build_frame(1280, 720, 1.0f / 60.0f, [](uint32_t) -> uint64_t { return 0; });
        evlen = 0;
        OV_CHECK(rt.poll_events(evbuf, sizeof(evbuf), &evlen) == NM_OK);
        OV_CHECK(evlen >= 8u);
        OV_CHECK(evbuf[0] == static_cast<uint8_t>(EvtKind::FontFailed));
        OV_CHECK(evbuf[1] == 2u);
        uint32_t ev_fid = 0;
        std::memcpy(&ev_fid, evbuf + 4, 4);
        OV_CHECK(ev_fid == 77u);
    }

    // 10. Batch 2: LOV1 safe skip, 100-col BeginTable, screenshot FIFO queue, MousePos coalescing
    {
        rt.reset_for_tests();
        // Oversized DrawPolyline skips cleanly without dropping a subsequent window command
        Builder skip;
        skip.hdr(CmdOp::BeginCanvas);
        const size_t cv = skip.skip();
        skip.u32(500); skip.f32(100); skip.f32(100); skip.u32(0);
        skip.hdr(CmdOp::DrawPolyline);
        const uint32_t bad_pts = 16385u;
        skip.u32(bad_pts); skip.u32(0xFFFFFFFFu); skip.f32(1.0f); skip.u8(0);
        skip.buf.resize(skip.buf.size() + static_cast<size_t>(bad_pts) * sizeof(float) * 2u, 0);
        skip.hdr(CmdOp::EndCanvas); skip.patch(cv);
        skip.hdr(CmdOp::BeginWindow);
        const size_t aw = skip.skip();
        skip.u32(501); skip.u32(ImGuiWindowFlags_NoInputs); skip.u8(0); skip.str("AfterSkip##1");
        skip.hdr(CmdOp::Text); skip.str("SurvivedSkip");
        skip.hdr(CmdOp::EndWindow); skip.patch(aw);
        skip.finalize();
        uint32_t ops = 0;
        OV_CHECK(rt.execute_commands_headless(
            1280, 720, skip.buf.data(), static_cast<uint32_t>(skip.buf.size()), &ops));
        OV_CHECK(ops == 6u);

        // BeginTable with 100 columns (> old 64 cap, <= 511 cap) succeeds
        Builder tbl;
        tbl.hdr(CmdOp::BeginWindow);
        const size_t tw = tbl.skip();
        tbl.u32(510); tbl.u32(0); tbl.u8(0); tbl.str("WideTable##1");
        tbl.hdr(CmdOp::BeginTable);
        const size_t ts = tbl.skip();
        tbl.u32(511); tbl.i32(100); tbl.u32(0); tbl.f32(0); tbl.f32(0); tbl.str("T100");
        tbl.hdr(CmdOp::TableNextRow); tbl.u32(0); tbl.f32(0);
        tbl.hdr(CmdOp::TableNextColumn);
        tbl.hdr(CmdOp::Text); tbl.str("Cell0");
        tbl.hdr(CmdOp::EndTable); tbl.patch(ts);
        tbl.hdr(CmdOp::EndWindow); tbl.patch(tw);
        tbl.finalize();
        ops = 0;
        OV_CHECK(rt.execute_commands_headless(1280, 720, tbl.buf.data(), static_cast<uint32_t>(tbl.buf.size()), &ops));
        OV_CHECK(ops == 7u);

        // Screenshot FIFO queue preserves multiple concurrent requests and reads out-of-order
        uint64_t sid1 = 0, sid2 = 0;
        OV_CHECK(rt.request_screenshot(1, &sid1) == NM_OK);
        OV_CHECK(rt.request_screenshot(0, &sid2) == NM_OK);
        OV_CHECK(sid1 != 0 && sid2 != 0 && sid1 != sid2);
        uint32_t sw = 0, sh = 0, slen = 0;
        uint8_t sbuf[16]{};
        // Still pending returns NM_ERR_NOT_FOUND
        OV_CHECK(rt.read_screenshot(sid1, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_ERR_NOT_FOUND);
        ScreenshotRequest r1{}, r2{};
        OV_CHECK(rt.try_take_screenshot_request(r1) && r1.request_id == sid1 && r1.include_overlay);
        // In-flight returns NM_ERR_NOT_FOUND
        OV_CHECK(rt.read_screenshot(sid1, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_ERR_NOT_FOUND);
        OV_CHECK(rt.try_take_screenshot_request(r2) && r2.request_id == sid2 && !r2.include_overlay);
        rt.complete_screenshot(sid1, 1, 1, {1, 2, 3, 255}, true);
        rt.complete_screenshot(sid2, 1, 1, {4, 5, 6, 255}, true);
        OV_CHECK(rt.read_screenshot(sid2, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_OK && slen == 4 && sbuf[0] == 4);
        OV_CHECK(rt.read_screenshot(sid1, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_OK && slen == 4 && sbuf[0] == 1);
        // Consumed/unknown IDs return NM_ERR_INVALID_ARG (terminal)
        OV_CHECK(rt.read_screenshot(sid1, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_ERR_INVALID_ARG);

        // Completed queue holds all 8 concurrent screenshots
        std::vector<uint64_t> cids;
        for (int i = 0; i < 8; ++i) {
            uint64_t qid = 0;
            OV_CHECK(rt.request_screenshot(1, &qid) == NM_OK);
            cids.push_back(qid);
        }
        uint64_t qover = 0;
        OV_CHECK(rt.request_screenshot(1, &qover) == NM_ERR_QUEUE_FULL);
        for (uint64_t qid : cids) {
            ScreenshotRequest rq{};
            OV_CHECK(rt.try_take_screenshot_request(rq) && rq.request_id == qid);
            rt.complete_screenshot(qid, 1, 1, {7, 8, 9, 255}, true);
        }
        for (uint64_t qid : cids) {
            OV_CHECK(rt.read_screenshot(qid, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_OK && slen == 4);
        }

        // shutdown(false) clears pending and completed queues
        uint64_t shut_id = 0;
        OV_CHECK(rt.request_screenshot(1, &shut_id) == NM_OK);
        (void)rt.shutdown(false);
        OV_CHECK(rt.read_screenshot(shut_id, &sw, &sh, sbuf, sizeof(sbuf), &slen) == NM_ERR_INVALID_ARG);

        // Consecutive MousePos events coalesce to a single queued event
        InputEvent m1{};
        m1.kind = InputEvent::Kind::MousePos;
        m1.x = 10.0f; m1.y = 20.0f;
        InputEvent m2{};
        m2.kind = InputEvent::Kind::MousePos;
        m2.x = 30.0f; m2.y = 40.0f;
        rt.push_input_event(m1);
        rt.push_input_event(m2);
        OV_CHECK(rt.input_queue_size_for_tests() == 1u);

        // InputText buffer LRU eviction preserves active_input_widget_id_ and refreshed entries.
        for (uint32_t id = 1u; id <= 512u; ++id) {
            rt.acquire_input_text_buffer_for_tests(id) = "v";
        }
        OV_CHECK(rt.input_text_buffer_count_for_tests() == 512u);
        rt.set_active_input_widget_for_tests(1u);
        rt.acquire_input_text_buffer_for_tests(513u) = "v";
        OV_CHECK(rt.input_text_buffer_count_for_tests() == 512u);
        OV_CHECK(rt.has_input_text_buffer_for_tests(1u));
        OV_CHECK(!rt.has_input_text_buffer_for_tests(2u));
        OV_CHECK(rt.has_input_text_buffer_for_tests(513u));

        // Refreshing ID 3 promotes it past ID 4 so inserting ID 514 evicts ID 4 instead.
        (void)rt.acquire_input_text_buffer_for_tests(3u);
        rt.acquire_input_text_buffer_for_tests(514u) = "v";
        OV_CHECK(rt.input_text_buffer_count_for_tests() == 512u);
        OV_CHECK(rt.has_input_text_buffer_for_tests(3u));
        OV_CHECK(!rt.has_input_text_buffer_for_tests(4u));
        OV_CHECK(rt.has_input_text_buffer_for_tests(514u));
        rt.set_active_input_widget_for_tests(0u);
    }

    rt.reset_for_tests();
#undef OV_CHECK
    return 0;
}

} // namespace nativemods::overlay
