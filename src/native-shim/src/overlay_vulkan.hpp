#pragma once

namespace nativemods::overlay {

// Installs PE export-table patches on vulkan-1.dll (vkGetInstanceProcAddr / vkGetDeviceProcAddr)
// using a <2 GB jump stub and resolving Wine/Proton forwarders (winevulkan.*).
// Returns true if patched (or already patched). Safe to call even if the game uses DX12.
bool vulkan_try_install_hooks();

// Tears down Vulkan overlay GPU resources (export patches remain safely passthrough).
void vulkan_shutdown();

// Returns true if a live Vulkan swapchain is currently hosted by the overlay.
bool vulkan_is_active() noexcept;

} // namespace nativemods::overlay
