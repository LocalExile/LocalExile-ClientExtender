#pragma once

namespace nativemods {

class HookEngine;

namespace overlay {

// Attempts to hook DirectX 12 (IDXGISwapChain::Present/Present1/ResizeBuffers/ResizeBuffers1
// and ID3D12CommandQueue::ExecuteCommandLists) once d3d12.dll is loaded by the game.
// Returns true if hooks were successfully armed (or already armed).
bool dx12_try_install_hooks(HookEngine* hooks);

// Releases DX12 GPU objects and removes installed DX12 hooks.
void dx12_shutdown(HookEngine* hooks);

// Returns true if the DX12 backend has initialized against a live game swapchain.
bool dx12_is_active() noexcept;

} // namespace overlay
} // namespace nativemods
