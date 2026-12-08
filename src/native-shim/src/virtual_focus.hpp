#pragma once

#include <cstddef>
#include <cstdint>

namespace nativemods::overlay {

// Virtual focus: makes one module (the game exe) believe its window is the foreground, active and focused window,
// so control-plane input (PostMessage WM_KEYDOWN/WM_CHAR) is accepted while the user works in another window.
// Only that module's static USER32 imports are redirected (GetForegroundWindow, GetActiveWindow, GetFocus answer the
// game window; SetForegroundWindow is a no-op returning TRUE). The real foreground window never changes.
// Call enable/disable from the game window thread. enable returns the import slots now redirected (0: nothing to
// patch, virtual focus stays off); disable returns the slots restored. A slot someone else re-hooked after us is left
// in place and keeps forwarding to the real function once virtual focus is off.
std::size_t virtual_focus_enable(void* module, void* hwnd);
std::size_t virtual_focus_disable();
bool virtual_focus_active();
// The window virtual focus answers with while it is on (nullptr when off).
void* virtual_focus_window();

// For the game window's subclass proc while virtual focus is on: a real deactivation would tell the game it lost the
// focus, so WM_ACTIVATEAPP(FALSE) is rewritten to TRUE and the function returns true (swallow) for WM_KILLFOCUS and
// WM_ACTIVATE(WA_INACTIVE), which the game must not see. Returns false and leaves wparam alone otherwise.
bool virtual_focus_filter_message(void* hwnd, unsigned msg, std::uintptr_t* wparam);

// The window virtual focus answers with is being destroyed: turn virtual focus off.
void virtual_focus_window_destroyed(void* hwnd);

} // namespace nativemods::overlay
