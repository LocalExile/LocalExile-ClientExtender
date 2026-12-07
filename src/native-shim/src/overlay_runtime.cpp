#include "overlay_runtime.hpp"

#include "overlay_dx12.hpp"
#include "overlay_vulkan.hpp"
#include "shim_logger.hpp"

#include "imgui.h"
#include "implot.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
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
};

struct CanvasScope {
    ImDrawList* dl = nullptr;
    ImVec2      origin{0.0f, 0.0f};
};

ImVec4 abgr_to_vec4(uint32_t abgr) noexcept {
    return ImVec4(
        static_cast<float>((abgr >> 0) & 0xFFu) / 255.0f,
        static_cast<float>((abgr >> 8) & 0xFFu) / 255.0f,
        static_cast<float>((abgr >> 16) & 0xFFu) / 255.0f,
        static_cast<float>((abgr >> 24) & 0xFFu) / 255.0f);
}

#if defined(_WIN32)

constexpr UINT kWmLeceWindowCtl = WM_APP + 0x43u;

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

thread_local std::array<KeyPressState, 256> g_presses{};
thread_local std::array<KeyRoute, 512>      g_char_routes{};
thread_local bool                           g_tracking_raw = false;
thread_local uint8_t                        g_captured_buttons = 0;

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

ImGuiKey vk_to_imgui_key(WPARAM vk) noexcept {
    switch (vk) {
        case VK_TAB: return ImGuiKey_Tab;
        case VK_LEFT: return ImGuiKey_LeftArrow;
        case VK_RIGHT: return ImGuiKey_RightArrow;
        case VK_UP: return ImGuiKey_UpArrow;
        case VK_DOWN: return ImGuiKey_DownArrow;
        case VK_PRIOR: return ImGuiKey_PageUp;
        case VK_NEXT: return ImGuiKey_PageDown;
        case VK_HOME: return ImGuiKey_Home;
        case VK_END: return ImGuiKey_End;
        case VK_INSERT: return ImGuiKey_Insert;
        case VK_DELETE: return ImGuiKey_Delete;
        case VK_BACK: return ImGuiKey_Backspace;
        case VK_SPACE: return ImGuiKey_Space;
        case VK_RETURN: return ImGuiKey_Enter;
        case VK_ESCAPE: return ImGuiKey_Escape;
        case VK_OEM_7: return ImGuiKey_Apostrophe;
        case VK_OEM_COMMA: return ImGuiKey_Comma;
        case VK_OEM_MINUS: return ImGuiKey_Minus;
        case VK_OEM_PERIOD: return ImGuiKey_Period;
        case VK_OEM_2: return ImGuiKey_Slash;
        case VK_OEM_1: return ImGuiKey_Semicolon;
        case VK_OEM_PLUS: return ImGuiKey_Equal;
        case VK_OEM_4: return ImGuiKey_LeftBracket;
        case VK_OEM_5: return ImGuiKey_Backslash;
        case VK_OEM_6: return ImGuiKey_RightBracket;
        case VK_OEM_3: return ImGuiKey_GraveAccent;
        case VK_CAPITAL: return ImGuiKey_CapsLock;
        case VK_SCROLL: return ImGuiKey_ScrollLock;
        case VK_NUMLOCK: return ImGuiKey_NumLock;
        case VK_SNAPSHOT: return ImGuiKey_PrintScreen;
        case VK_PAUSE: return ImGuiKey_Pause;
        case VK_SHIFT:
        case VK_LSHIFT: return ImGuiKey_LeftShift;
        case VK_RSHIFT: return ImGuiKey_RightShift;
        case VK_CONTROL:
        case VK_LCONTROL: return ImGuiKey_LeftCtrl;
        case VK_RCONTROL: return ImGuiKey_RightCtrl;
        case VK_MENU:
        case VK_LMENU: return ImGuiKey_LeftAlt;
        case VK_RMENU: return ImGuiKey_RightAlt;
        case VK_LWIN: return ImGuiKey_LeftSuper;
        case VK_RWIN: return ImGuiKey_RightSuper;
        case VK_NUMPAD0: return ImGuiKey_Keypad0;
        case VK_NUMPAD1: return ImGuiKey_Keypad1;
        case VK_NUMPAD2: return ImGuiKey_Keypad2;
        case VK_NUMPAD3: return ImGuiKey_Keypad3;
        case VK_NUMPAD4: return ImGuiKey_Keypad4;
        case VK_NUMPAD5: return ImGuiKey_Keypad5;
        case VK_NUMPAD6: return ImGuiKey_Keypad6;
        case VK_NUMPAD7: return ImGuiKey_Keypad7;
        case VK_NUMPAD8: return ImGuiKey_Keypad8;
        case VK_NUMPAD9: return ImGuiKey_Keypad9;
        case VK_DECIMAL: return ImGuiKey_KeypadDecimal;
        case VK_DIVIDE: return ImGuiKey_KeypadDivide;
        case VK_MULTIPLY: return ImGuiKey_KeypadMultiply;
        case VK_SUBTRACT: return ImGuiKey_KeypadSubtract;
        case VK_ADD: return ImGuiKey_KeypadAdd;
        default: break;
    }
    if (vk >= '0' && vk <= '9') return static_cast<ImGuiKey>(ImGuiKey_0 + (vk - '0'));
    if (vk >= 'A' && vk <= 'Z') return static_cast<ImGuiKey>(ImGuiKey_A + (vk - 'A'));
    if (vk >= VK_F1 && vk <= VK_F12) return static_cast<ImGuiKey>(ImGuiKey_F1 + (vk - VK_F1));
    return ImGuiKey_None;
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
                if (GetWindowLongPtrW(hwnd, GWLP_WNDPROC) == reinterpret_cast<LONG_PTR>(overlay_wndproc)) {
                    SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig));
                }
            }
        }
    }
    if (!orig) return DefWindowProcW(hwnd, msg, wparam, lparam);

    if (msg == WM_NCDESTROY) {
        g_captured_buttons = 0;
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }

    if (msg == kWmLeceWindowCtl) {
        rt.handle_window_ctl_message(hwnd);
        return 0;
    }

    if (!rt.is_enabled()) {
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
    }

    const bool active = rt.is_input_active();
    if (!active && g_tracking_raw) {
        g_tracking_raw = false;
        for (auto& p : g_presses) p.raw = KeyRoute::None;
    }

    if (msg == WM_KILLFOCUS) {
        g_presses.fill(KeyPressState{});
        g_char_routes.fill(KeyRoute::Overlay);
        if (g_captured_buttons != 0) {
            g_captured_buttons = 0;
            if (GetCapture() == hwnd) ReleaseCapture();
        }
        InputEvent ev{};
        ev.kind = InputEvent::Kind::FocusLost;
        rt.push_input_event(ev);
        return CallWindowProcW(orig, hwnd, msg, wparam, lparam);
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
        if (active && key_down && !repeat && !pass_passthrough_key) {
            const bool alt  = (GetKeyState(VK_MENU) & 0x8000) != 0;
            const bool ctrl = ((GetKeyState(VK_CONTROL) & 0x8000) != 0) && !alt;
            uint16_t sc = 0;
            if (ctrl && vk == 'P') sc = static_cast<uint16_t>(ShortcutId::CommandPalette);
            else if (ctrl && vk == 'F') sc = static_cast<uint16_t>(ShortcutId::FocusFilter);
            else if (ctrl && vk == VK_PRIOR) sc = static_cast<uint16_t>(ShortcutId::PrevTab);
            else if (ctrl && vk == VK_NEXT) sc = static_cast<uint16_t>(ShortcutId::NextTab);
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
            const ImGuiKey ik = vk_to_imgui_key(wparam);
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
            if (wparam > 0 && wparam < 0x10000u) {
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
    bool vk_armed = vulkan_try_install_hooks();
    bool dx12_armed = false;

    // 2. Poll up to 90 s for dynamically loaded d3d12.dll (or vulkan-1.dll if loaded later).
    for (int i = 0; i < 900; ++i) {
        if (rt->should_stop_hook_thread() || !rt->is_enabled()) break;
        if (dx12_is_active() || vulkan_is_active()) break;

        if (!vk_armed && GetModuleHandleW(L"vulkan-1.dll") != nullptr) {
            if (rt->should_stop_hook_thread()) break;
            vk_armed = vulkan_try_install_hooks();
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
        if (dx12_armed && vk_armed) break;
        Sleep(100);
    }
    return 0;
}

#endif // _WIN32

} // namespace

OverlayRuntime& OverlayRuntime::instance() {
    static OverlayRuntime inst;
    return inst;
}

OverlayRuntime::~OverlayRuntime() {
    shutdown();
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
    pending_textures_.erase(
        std::remove_if(pending_textures_.begin(), pending_textures_.end(),
            [texture_id](const PendingTextureOp& p) { return p.texture_id == texture_id; }),
        pending_textures_.end());
    pending_textures_.push_back(std::move(op));
    return NM_OK;
}

nm_status_t OverlayRuntime::request_screenshot(int32_t include_overlay, uint64_t* out_request_id) {
    if (!out_request_id) return NM_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(shot_mutex_);
    const uint64_t id = next_shot_id_++;
    shot_pending_ = true;
    pending_shot_ = ScreenshotRequest{id, include_overlay != 0};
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
    if (completed_shot_id_ != request_id) {
        *out_len = 0;
        return NM_ERR_NOT_FOUND; // Still pending (or superseded)
    }
    if (!completed_shot_ok_) {
        *out_len = 0;
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    if (out_width) *out_width = completed_shot_w_;
    if (out_height) *out_height = completed_shot_h_;
    const size_t n = completed_shot_rgba_.size();
    *out_len = static_cast<uint32_t>(n);
    if (!out_rgba || capacity < n) {
        return NM_ERR_BUFFER_TOO_SMALL;
    }
    if (n > 0) {
        std::memcpy(out_rgba, completed_shot_rgba_.data(), n);
    }
    completed_shot_rgba_.clear();
    completed_shot_rgba_.shrink_to_fit();
    completed_shot_id_ = 0;
    return NM_OK;
}

nm_status_t OverlayRuntime::set_window_mode(int32_t mode, int32_t width, int32_t height) {
#if defined(_WIN32)
    auto* hwnd = reinterpret_cast<HWND>(static_cast<uintptr_t>(hwnd_.load(std::memory_order_acquire)));
    if (!hwnd || !IsWindow(hwnd)) return NM_ERR_NOT_INITIALIZED;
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

    switch (static_cast<InputSendKind>(kind)) {
        case InputSendKind::KeyDown:
            PostMessageW(hwnd, WM_KEYDOWN, code, key_down_lp);
            return NM_OK;
        case InputSendKind::KeyUp:
            PostMessageW(hwnd, WM_KEYUP, code, key_up_lp);
            return NM_OK;
        case InputSendKind::KeyPress:
            PostMessageW(hwnd, WM_KEYDOWN, code, key_down_lp);
            PostMessageW(hwnd, WM_KEYUP, code, key_up_lp);
            return NM_OK;
        case InputSendKind::Char:
            PostMessageW(hwnd, WM_CHAR, code, 1);
            return NM_OK;
        case InputSendKind::MouseMove:
            PostMessageW(hwnd, WM_MOUSEMOVE, 0, lp);
            return NM_OK;
        case InputSendKind::MouseDown: {
            UINT m = (code == 2) ? WM_RBUTTONDOWN : ((code == 3) ? WM_MBUTTONDOWN : WM_LBUTTONDOWN);
            WPARAM w = (code == 2) ? MK_RBUTTON : ((code == 3) ? MK_MBUTTON : MK_LBUTTON);
            PostMessageW(hwnd, WM_MOUSEMOVE, 0, lp);
            PostMessageW(hwnd, m, w, lp);
            return NM_OK;
        }
        case InputSendKind::MouseUp: {
            UINT m = (code == 2) ? WM_RBUTTONUP : ((code == 3) ? WM_MBUTTONUP : WM_LBUTTONUP);
            PostMessageW(hwnd, WM_MOUSEMOVE, 0, lp);
            PostMessageW(hwnd, m, 0, lp);
            return NM_OK;
        }
        case InputSendKind::MouseClick: {
            UINT md = (code == 2) ? WM_RBUTTONDOWN : ((code == 3) ? WM_MBUTTONDOWN : WM_LBUTTONDOWN);
            UINT mu = (code == 2) ? WM_RBUTTONUP   : ((code == 3) ? WM_MBUTTONUP   : WM_LBUTTONUP);
            WPARAM w = (code == 2) ? MK_RBUTTON : ((code == 3) ? MK_MBUTTON : MK_LBUTTON);
            PostMessageW(hwnd, WM_MOUSEMOVE, 0, lp);
            PostMessageW(hwnd, md, w, lp);
            PostMessageW(hwnd, mu, 0, lp);
            return NM_OK;
        }
        case InputSendKind::MouseWheel: {
            POINT pt{x, y};
            ClientToScreen(hwnd, &pt);
            PostMessageW(hwnd, WM_MOUSEWHEEL, MAKEWPARAM(0, static_cast<int16_t>(delta)), MAKELPARAM(pt.x, pt.y));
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
    if (hook_thread_ != nullptr) return;
    wchar_t env[16] = {};
    if (GetEnvironmentVariableW(L"LECE_DISABLE_OVERLAY", env, 16) > 0 && env[0] == L'1') {
        logger_logf("INFO", "[OVERLAY] LECE_DISABLE_OVERLAY=1; skipping ImGui swapchain hooks");
        enabled_.store(false, std::memory_order_release);
        return;
    }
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

void OverlayRuntime::shutdown() {
    stop_hook_thread_.store(true, std::memory_order_release);
    enabled_.store(false, std::memory_order_release);
#if defined(_WIN32)
    if (hook_thread_ != nullptr) {
        HANDLE h = static_cast<HANDLE>(hook_thread_);
        WaitForSingleObject(h, 5000);
        CloseHandle(h);
        hook_thread_ = nullptr;
    }
    detach_window();
    dx12_shutdown(hooks_ref_);
    vulkan_shutdown();
#endif
    hooks_ref_ = nullptr;
    destroy_imgui_context();
    backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
    initialized_.store(false, std::memory_order_release);
    enabled_.store(true, std::memory_order_release);
}

void OverlayRuntime::reset_for_tests() {
    destroy_imgui_context();
    backend_.store(NM_OVERLAY_BACKEND_NONE, std::memory_order_release);
    initialized_.store(false, std::memory_order_release);
    failed_.store(false, std::memory_order_release);
    enabled_.store(true, std::memory_order_release);
    visible_.store(false, std::memory_order_release);
    opaque_bg_.store(true, std::memory_order_release);
    has_modal_alerts_.store(false, std::memory_order_release);
    want_mouse_.store(false, std::memory_order_release);
    want_keyboard_.store(false, std::memory_order_release);
    want_text_input_.store(false, std::memory_order_release);
    capturing_hotkey_.store(false, std::memory_order_release);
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
    }
    {
        std::lock_guard<std::mutex> lock(shot_mutex_);
        shot_pending_ = false;
        completed_shot_id_ = 0;
        completed_shot_ok_ = false;
        completed_shot_rgba_.clear();
    }
    input_text_buffers_.clear();
    canvas_sizes_.clear();
    active_input_widget_id_ = 0;
    mouse_cursor_.store(0, std::memory_order_relaxed);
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

    // U5 crispness: embedded scalable ProggyForever vector font with horizontal pixel snapping.
    ImFontConfig font_cfg{};
    font_cfg.PixelSnapH = true;
    io.Fonts->AddFontDefaultVector(&font_cfg);

    applied_scale_ = 0.0f;
    apply_theme_and_scale(1.0f, opaque_bg_.load(std::memory_order_acquire));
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
    applied_scale_ = 0.0f;
    render_ini_path_.clear();
    {
        std::lock_guard<std::mutex> lock(config_mutex_);
        if (!ini_path_.empty()) ini_path_dirty_ = true;
    }
    input_text_buffers_.clear();
    canvas_sizes_.clear();
    active_input_widget_id_ = 0;
    last_replayed_seq_ = UINT64_MAX;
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
    if (!shot_pending_) return false;
    out_req = pending_shot_;
    shot_pending_ = false;
    return true;
}

void OverlayRuntime::complete_screenshot(
    uint64_t request_id,
    uint32_t width,
    uint32_t height,
    std::vector<uint8_t> rgba,
    bool ok) {
    std::lock_guard<std::mutex> lock(shot_mutex_);
    completed_shot_id_ = request_id;
    completed_shot_w_ = width;
    completed_shot_h_ = height;
    completed_shot_rgba_ = std::move(rgba);
    completed_shot_ok_ = ok;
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
    if (input_queue_.size() < 2048) {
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
        want_mouse_.store(false, std::memory_order_release);
        want_keyboard_.store(false, std::memory_order_release);
        want_text_input_.store(false, std::memory_order_release);
        mouse_cursor_.store(static_cast<int32_t>(ImGuiMouseCursor_Arrow), std::memory_order_relaxed);
        return nullptr;
    }

    const bool fresh_frame = (snap_seq != last_replayed_seq_);
    last_replayed_seq_ = snap_seq;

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

    ImGui::NewFrame();
    const uint32_t ops = replay_command_buffer(cmd_bytes, cmd_len, true, [](uint32_t id) -> uint64_t {
        return static_cast<uint64_t>(id);
    });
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
    std::vector<std::string>& combo_items = replay_combo_items_;
    std::vector<const char*>& combo_ptrs = replay_combo_ptrs_;
    std::vector<float>& plot_xs = replay_plot_xs_;
    std::vector<float>& plot_ys = replay_plot_ys_;
    std::vector<CanvasScope> canvas_stack;

    // LIFO scope stack so truncated or unbalanced streams always unwind in reverse push order.
    std::vector<uint8_t>& scopes = replay_scopes_;
    scopes.clear();
    int open_tables = 0;
    int open_popups = 0;
    int open_plots = 0;
    bool active_input_seen = false;

    auto push_scope = [&](ScopeKind k) {
        scopes.push_back(static_cast<uint8_t>(k));
        if (k == ScopeKind::Table) ++open_tables;
        else if (k == ScopeKind::Popup) ++open_popups;
        else if (k == ScopeKind::Plot) ++open_plots;
    };
    auto close_scope = [&](ScopeKind k) {
        switch (k) {
            case ScopeKind::Window:   ImGui::End(); break;
            case ScopeKind::Child:    ImGui::EndChild(); break;
            case ScopeKind::TabBar:   ImGui::EndTabBar(); break;
            case ScopeKind::TabItem:  ImGui::EndTabItem(); break;
            case ScopeKind::Table:    ImGui::EndTable(); --open_tables; break;
            case ScopeKind::Group:    ImGui::EndGroup(); break;
            case ScopeKind::Popup:    ImGui::EndPopup(); --open_popups; break;
            case ScopeKind::Tooltip:  ImGui::EndTooltip(); break;
            case ScopeKind::Disabled: ImGui::EndDisabled(); break;
            case ScopeKind::Plot:     ImPlot::EndPlot(); --open_plots; break;
            case ScopeKind::Id:       ImGui::PopID(); break;
            case ScopeKind::Color:    ImGui::PopStyleColor(); break;
            case ScopeKind::Var:      ImGui::PopStyleVar(); break;
            case ScopeKind::Canvas:
                if (!canvas_stack.empty()) {
                    if (canvas_stack.back().dl) canvas_stack.back().dl->PopClipRect();
                    canvas_stack.pop_back();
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
        if (expected == ScopeKind::Color || expected == ScopeKind::Var) {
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
    while (r.pos < r.len && executed < 200000u) {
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
                std::lock_guard<std::mutex> lock(hotkey_mutex_);
                if (passthrough_vks_ != replay_vks_) {
                    passthrough_vks_ = replay_vks_;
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
                if (cols > 0 && cols <= 64 &&
                    ImGui::BeginTable(s1.c_str(), cols, static_cast<ImGuiTableFlags>(tflags), ImVec2(ow, oh))) {
                    push_scope(ScopeKind::Table);
                } else if (!r.jump(skip_to)) {
                    goto done;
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
                if (max_len > 16384) max_len = 16384;

                const size_t fixed_cap = static_cast<size_t>(max_len) + 1u;
                auto& buf = input_text_buffers_[id];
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
                canvas_stack.push_back(CanvasScope{dl, origin});
                push_scope(ScopeKind::Canvas);

                char cid[32];
                std::snprintf(cid, sizeof(cid), "##cv_%u", id);
                ImGui::InvisibleButton(cid, ImVec2(w, h),
                    ImGuiButtonFlags_MouseButtonLeft | ImGuiButtonFlags_MouseButtonRight | ImGuiButtonFlags_MouseButtonMiddle);
                const bool hovered  = ImGui::IsItemHovered();
                const bool dragging = ImGui::IsItemActive() && ImGui::IsMouseDragging(ImGuiMouseButton_Left, 1.0f);
                const bool lclick   = hovered && ImGui::IsMouseClicked(ImGuiMouseButton_Left);
                const bool rclick   = hovered && ImGui::IsMouseClicked(ImGuiMouseButton_Right);
                const ImGuiIO& io = ImGui::GetIO();
                const float wheel = hovered ? io.MouseWheel : 0.0f;
                const ImVec2 delta = dragging ? io.MouseDelta : ImVec2(0.0f, 0.0f);
                const uint64_t size_key =
                    (static_cast<uint64_t>(static_cast<uint32_t>(std::max(1L, std::lround(w)))) << 32) |
                    static_cast<uint64_t>(static_cast<uint32_t>(std::max(1L, std::lround(h))));
                auto cs_it = canvas_sizes_.find(id);
                const bool size_changed = (cs_it == canvas_sizes_.end() || cs_it->second != size_key);
                if (size_changed) canvas_sizes_[id] = size_key;

                if (size_changed || hovered || dragging || lclick || rclick || std::fabs(wheel) > 0.001f) {
                    struct CanvasEvt {
                        float mx, my, dx, dy, wheel, cw, ch;
                        uint8_t hovered, lclick, rclick, dragging;
                    } ce{
                        io.MousePos.x - origin.x,
                        io.MousePos.y - origin.y,
                        delta.x,
                        delta.y,
                        wheel,
                        w,
                        h,
                        static_cast<uint8_t>(hovered ? 1 : 0),
                        static_cast<uint8_t>(lclick ? 1 : 0),
                        static_cast<uint8_t>(rclick ? 1 : 0),
                        static_cast<uint8_t>(dragging ? 1 : 0),
                    };
                    push_event(EvtKind::CanvasInput, 0, id, &ce, static_cast<uint16_t>(sizeof(ce)));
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
                if (count > 100000u || !r.has(static_cast<size_t>(count) * sizeof(float))) goto done;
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
                if (count > 100000u || !r.has(static_cast<size_t>(count) * sizeof(float) * 2u)) goto done;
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

            default:
                goto done;
        }
    }

done:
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

void OverlayRuntime::attach_window(void* hwnd_ptr) {
    auto* hwnd = static_cast<HWND>(hwnd_ptr);
    if (!hwnd || !IsWindow(hwnd)) return;
    std::lock_guard<std::mutex> lock(g_wndproc_mutex);
    if (g_subclassed_wndprocs.find(hwnd) != g_subclassed_wndprocs.end()) {
        hwnd_.store(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd)), std::memory_order_release);
        return;
    }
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
        hwnd_.store(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd)), std::memory_order_release);
        logger_logf("INFO", "[OVERLAY] Subclassed game window HWND=0x%llX",
                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(hwnd)));
    }
}

void OverlayRuntime::detach_window() {
    std::lock_guard<std::mutex> lock(g_wndproc_mutex);
    for (auto it = g_subclassed_wndprocs.begin(); it != g_subclassed_wndprocs.end(); ) {
        if (!IsWindow(it->first)) {
            it = g_subclassed_wndprocs.erase(it);
        } else if (GetWindowLongPtrW(it->first, GWLP_WNDPROC) == reinterpret_cast<LONG_PTR>(overlay_wndproc)) {
            SetWindowLongPtrW(it->first, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(it->second));
            it = g_subclassed_wndprocs.erase(it);
        } else {
            // Keep chain entry when a third-party overlay subclass sits above ours.
            ++it;
        }
    }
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

} // namespace nativemods::overlay
