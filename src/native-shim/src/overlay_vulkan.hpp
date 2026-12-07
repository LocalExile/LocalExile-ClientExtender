#pragma once

#include <atomic>

namespace nativemods::overlay {

// Installs PE export-table patches on vulkan-1.dll (vkGetInstanceProcAddr / vkGetDeviceProcAddr)
// using a <2 GB jump stub and resolving Wine/Proton forwarders (winevulkan.*).
// Returns true if patched (or already patched). Safe to call even if the game uses DX12.
bool vulkan_try_install_hooks();

// Tears down Vulkan overlay GPU resources (export patches remain safely passthrough).
void vulkan_shutdown();

// Returns true if a live Vulkan swapchain is currently hosted by the overlay.
bool vulkan_is_active() noexcept;

// Test seam: redirects export_name of the PE image at module to replacement, storing the original in real_out first.
bool vulkan_patch_pe_export_for_test(void* module, const char* export_name, void* replacement, std::atomic<void*>& real_out);

} // namespace nativemods::overlay
