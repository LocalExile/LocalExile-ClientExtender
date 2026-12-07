#include "overlay_dx12.hpp"

#include "hook_engine.hpp"
#include "overlay_runtime.hpp"
#include "shim_logger.hpp"

#if defined(_WIN32)

#  define WIN32_LEAN_AND_MEAN
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <windows.h>
#  include <d3d12.h>
#  include <dxgi1_4.h>

#  include "imgui.h"
#  include "backends/imgui_impl_dx12.h"

#  include <algorithm>
#  include <atomic>
#  include <cstring>
#  include <mutex>
#  include <unordered_map>
#  include <vector>

namespace nativemods::overlay {

namespace {

constexpr UINT kSrvHeapCapacity = 256;

using PresentFn            = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT);
using Present1Fn           = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
using ResizeBuffersFn      = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
using ResizeBuffers1Fn     = HRESULT(STDMETHODCALLTYPE*)(IDXGISwapChain3*, UINT, UINT, UINT, DXGI_FORMAT, UINT, const UINT*, IUnknown* const*);
using ExecuteCmdListsFn    = void(STDMETHODCALLTYPE*)(ID3D12CommandQueue*, UINT, ID3D12CommandList* const*);
using CreateSwapChainForHwndFn = HRESULT(STDMETHODCALLTYPE*)(
    IDXGIFactory2*, IUnknown*, HWND, const DXGI_SWAP_CHAIN_DESC1*,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC*, IDXGIOutput*, IDXGISwapChain1**);

using CreateDxgiFactory1Fn = HRESULT(WINAPI*)(REFIID, void**);
using D3D12CreateDeviceFn  = HRESULT(WINAPI*)(IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);

struct FrameSlot {
    ID3D12CommandAllocator* allocator = nullptr;
    ID3D12Resource*         backbuffer = nullptr;
    D3D12_CPU_DESCRIPTOR_HANDLE rtv{};
    UINT64                  fence_value = 0;
};

struct UserTexture {
    ID3D12Resource*             resource = nullptr;
    UINT                        srv_index = UINT_MAX;
    D3D12_CPU_DESCRIPTOR_HANDLE cpu{};
    D3D12_GPU_DESCRIPTOR_HANDLE gpu{};
    uint32_t                    width = 0;
    uint32_t                    height = 0;
};

struct SrvPool {
    ID3D12DescriptorHeap* heap = nullptr;
    UINT                  inc = 0;
    std::vector<UINT>     free_indices;

    void init(ID3D12Device* device, ID3D12DescriptorHeap* h, UINT cap) {
        heap = h;
        inc = device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        free_indices.clear();
        free_indices.reserve(cap);
        for (UINT i = cap; i > 0; --i) {
            free_indices.push_back(i - 1);
        }
    }

    bool alloc(UINT& out_idx, D3D12_CPU_DESCRIPTOR_HANDLE& out_cpu, D3D12_GPU_DESCRIPTOR_HANDLE& out_gpu) {
        if (!heap || free_indices.empty()) return false;
        out_idx = free_indices.back();
        free_indices.pop_back();
        out_cpu = heap->GetCPUDescriptorHandleForHeapStart();
        out_cpu.ptr += static_cast<SIZE_T>(out_idx) * inc;
        out_gpu = heap->GetGPUDescriptorHandleForHeapStart();
        out_gpu.ptr += static_cast<UINT64>(out_idx) * inc;
        return true;
    }

    void free_by_cpu(D3D12_CPU_DESCRIPTOR_HANDLE cpu) {
        if (!heap || inc == 0) return;
        const SIZE_T base = heap->GetCPUDescriptorHandleForHeapStart().ptr;
        if (cpu.ptr < base) return;
        const UINT idx = static_cast<UINT>((cpu.ptr - base) / inc);
        if (idx < kSrvHeapCapacity) {
            free_indices.push_back(idx);
        }
    }

    void free_index(UINT idx) {
        if (idx < kSrvHeapCapacity) free_indices.push_back(idx);
    }

    void reset() {
        heap = nullptr;
        inc = 0;
        free_indices.clear();
    }
};

struct Dx12State {
    std::mutex mutex;
    HookEngine* hooks = nullptr;
    bool hooks_installed = false;
    bool initialized = false;
    bool failed = false;
    bool exec_alt_tried = false;
    bool logged_waiting_queue = false;
    uint64_t exec_addr = 0;

    nm_hook_handle_t h_present = NM_HOOK_INVALID;
    nm_hook_handle_t h_present1 = NM_HOOK_INVALID;
    nm_hook_handle_t h_resize = NM_HOOK_INVALID;
    nm_hook_handle_t h_resize1 = NM_HOOK_INVALID;
    nm_hook_handle_t h_exec = NM_HOOK_INVALID;
    nm_hook_handle_t h_exec_alt = NM_HOOK_INVALID;
    nm_hook_handle_t h_create_sc_hwnd = NM_HOOK_INVALID;

    PresentFn                orig_present = nullptr;
    Present1Fn               orig_present1 = nullptr;
    ResizeBuffersFn          orig_resize = nullptr;
    ResizeBuffers1Fn         orig_resize1 = nullptr;
    ExecuteCmdListsFn        orig_exec = nullptr;
    ExecuteCmdListsFn        orig_exec_alt = nullptr;
    CreateSwapChainForHwndFn orig_create_sc_hwnd = nullptr;

    // Observed DIRECT command queues keyed by canonical COM IUnknown identity (non-owning until adopted).
    std::mutex queue_mutex;
    std::unordered_map<uintptr_t, ID3D12CommandQueue*> direct_queues;
    std::unordered_map<uintptr_t, ID3D12CommandQueue*> swapchain_queues;

    IDXGISwapChain3*            swapchain = nullptr; // non-owning (game owns it)
    ID3D12Device*               device = nullptr;    // AddRef'd
    ID3D12CommandQueue*         queue = nullptr;     // AddRef'd
    HWND                        hwnd = nullptr;
    DXGI_FORMAT                 format = DXGI_FORMAT_UNKNOWN;
    UINT                        width = 0;
    UINT                        height = 0;
    UINT                        buffer_count = 0;

    ID3D12DescriptorHeap*       rtv_heap = nullptr;
    ID3D12DescriptorHeap*       srv_heap = nullptr;
    SrvPool                     srv_pool;
    ID3D12GraphicsCommandList*  cmd_list = nullptr;
    ID3D12CommandAllocator*     upload_alloc = nullptr;
    ID3D12Fence*                fence = nullptr;
    HANDLE                      fence_event = nullptr;
    UINT64                      fence_value = 0;
    bool                        imgui_dx12_inited = false;

    std::vector<FrameSlot>                  frames;
    std::unordered_map<uint32_t, UserTexture> textures;

    LARGE_INTEGER qpc_freq{};
    LARGE_INTEGER last_qpc{};
};

Dx12State g_dx12;
std::atomic<bool> g_dx12_active{false};
thread_local bool g_in_overlay_exec = false;
thread_local bool g_in_overlay_present = false;
thread_local ID3D12CommandQueue* g_tls_last_direct_queue = nullptr;
thread_local uintptr_t           g_tls_last_direct_dev_id = 0;

uintptr_t com_identity(IUnknown* obj) noexcept {
    if (!obj) return 0;
    IUnknown* unk = nullptr;
    if (SUCCEEDED(obj->QueryInterface(IID_PPV_ARGS(&unk))) && unk) {
        const auto id = reinterpret_cast<uintptr_t>(unk);
        unk->Release();
        return id;
    }
    return reinterpret_cast<uintptr_t>(obj);
}

void record_direct_queue(ID3D12CommandQueue* queue) noexcept {
    if (!queue) return;
    const D3D12_COMMAND_QUEUE_DESC desc = queue->GetDesc();
    if (desc.Type != D3D12_COMMAND_LIST_TYPE_DIRECT) return;
    ID3D12Device* dev = nullptr;
    if (SUCCEEDED(queue->GetDevice(IID_PPV_ARGS(&dev))) && dev) {
        const uintptr_t dev_id = com_identity(dev);
        g_tls_last_direct_queue = queue;
        g_tls_last_direct_dev_id = dev_id;
        {
            std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
            g_dx12.direct_queues[dev_id] = queue;
        }
        dev->Release();
    }
}

void STDMETHODCALLTYPE hook_execute_command_lists_alt(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists);

template <typename FnPtr>
bool install_com_hook(
    HookEngine* hooks,
    void** vtable,
    uint32_t slot,
    void* detour,
    FnPtr& out_orig,
    nm_hook_handle_t& out_handle,
    const char* label);

template <typename T>
void safe_release(T*& p) noexcept {
    if (p) {
        p->Release();
        p = nullptr;
    }
}

void srv_alloc_cb(ImGui_ImplDX12_InitInfo*, D3D12_CPU_DESCRIPTOR_HANDLE* out_cpu, D3D12_GPU_DESCRIPTOR_HANDLE* out_gpu) {
    UINT idx = 0;
    if (!g_dx12.srv_pool.alloc(idx, *out_cpu, *out_gpu)) {
        out_cpu->ptr = 0;
        out_gpu->ptr = 0;
    }
}

void srv_free_cb(ImGui_ImplDX12_InitInfo*, D3D12_CPU_DESCRIPTOR_HANDLE cpu, D3D12_GPU_DESCRIPTOR_HANDLE) {
    g_dx12.srv_pool.free_by_cpu(cpu);
}

void wait_for_fence_value(UINT64 value) {
    if (!g_dx12.fence || !g_dx12.fence_event || value == 0) return;
    if (g_dx12.fence->GetCompletedValue() >= value) return;
    if (SUCCEEDED(g_dx12.fence->SetEventOnCompletion(value, g_dx12.fence_event))) {
        WaitForSingleObject(g_dx12.fence_event, 2000);
    }
}

void wait_for_gpu_idle() {
    if (!g_dx12.queue || !g_dx12.fence) return;
    const UINT64 target = ++g_dx12.fence_value;
    if (SUCCEEDED(g_dx12.queue->Signal(g_dx12.fence, target))) {
        wait_for_fence_value(target);
    }
}

void release_backbuffers_locked() {
    for (auto& f : g_dx12.frames) {
        safe_release(f.backbuffer);
    }
}

void create_backbuffers_locked() {
    if (!g_dx12.swapchain || !g_dx12.device || !g_dx12.rtv_heap) return;
    DXGI_SWAP_CHAIN_DESC1 desc{};
    if (FAILED(g_dx12.swapchain->GetDesc1(&desc))) return;
    g_dx12.width = desc.Width;
    g_dx12.height = desc.Height;
    g_dx12.format = desc.Format;
    const UINT rtv_inc = g_dx12.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
    D3D12_CPU_DESCRIPTOR_HANDLE h = g_dx12.rtv_heap->GetCPUDescriptorHandleForHeapStart();
    for (UINT i = 0; i < g_dx12.frames.size(); ++i) {
        safe_release(g_dx12.frames[i].backbuffer);
        if (SUCCEEDED(g_dx12.swapchain->GetBuffer(i, IID_PPV_ARGS(&g_dx12.frames[i].backbuffer)))) {
            g_dx12.device->CreateRenderTargetView(g_dx12.frames[i].backbuffer, nullptr, h);
            g_dx12.frames[i].rtv = h;
        }
        h.ptr += rtv_inc;
    }
}

void teardown_device_locked(bool device_lost) {
    if (!device_lost) {
        wait_for_gpu_idle();
    }
    for (auto& kv : g_dx12.textures) {
        safe_release(kv.second.resource);
    }
    g_dx12.textures.clear();
    OverlayRuntime::instance().set_texture_count(0);

    if (g_dx12.imgui_dx12_inited) {
        ImGui_ImplDX12_Shutdown();
        g_dx12.imgui_dx12_inited = false;
    }
    for (auto& f : g_dx12.frames) {
        safe_release(f.backbuffer);
        safe_release(f.allocator);
    }
    g_dx12.frames.clear();
    safe_release(g_dx12.cmd_list);
    safe_release(g_dx12.upload_alloc);
    safe_release(g_dx12.rtv_heap);
    safe_release(g_dx12.srv_heap);
    g_dx12.srv_pool.reset();
    safe_release(g_dx12.fence);
    if (g_dx12.fence_event) {
        CloseHandle(g_dx12.fence_event);
        g_dx12.fence_event = nullptr;
    }
    safe_release(g_dx12.queue);
    safe_release(g_dx12.device);
    g_dx12.swapchain = nullptr;
    g_dx12.hwnd = nullptr;
    g_dx12.width = 0;
    g_dx12.height = 0;
    g_dx12.buffer_count = 0;
    g_dx12.format = DXGI_FORMAT_UNKNOWN;
    g_dx12.initialized = false;
    g_dx12_active.store(false, std::memory_order_release);
}

void process_pending_textures_locked() {
    auto ops = OverlayRuntime::instance().take_pending_textures();
    if (ops.empty() || !g_dx12.device || !g_dx12.queue || !g_dx12.upload_alloc || !g_dx12.cmd_list) return;

    wait_for_gpu_idle();

    for (const auto& op : ops) {
        auto it = g_dx12.textures.find(op.texture_id);
        if (op.destroy) {
            if (it != g_dx12.textures.end()) {
                safe_release(it->second.resource);
                g_dx12.srv_pool.free_index(it->second.srv_index);
                g_dx12.textures.erase(it);
            }
            continue;
        }

        if (op.rgba.size() < static_cast<size_t>(op.width) * static_cast<size_t>(op.height) * 4u) continue;
        if (it == g_dx12.textures.end() && g_dx12.textures.size() >= kMaxTextureCount) continue;

        UINT srv_idx = UINT_MAX;
        D3D12_CPU_DESCRIPTOR_HANDLE cpu{};
        D3D12_GPU_DESCRIPTOR_HANDLE gpu{};
        if (it != g_dx12.textures.end()) {
            safe_release(it->second.resource);
            srv_idx = it->second.srv_index;
            cpu = it->second.cpu;
            gpu = it->second.gpu;
        } else if (!g_dx12.srv_pool.alloc(srv_idx, cpu, gpu)) {
            continue;
        }

        D3D12_HEAP_PROPERTIES default_heap{};
        default_heap.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC tex_desc{};
        tex_desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        tex_desc.Width = op.width;
        tex_desc.Height = op.height;
        tex_desc.DepthOrArraySize = 1;
        tex_desc.MipLevels = 1;
        tex_desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        tex_desc.SampleDesc.Count = 1;
        tex_desc.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;

        ID3D12Resource* tex = nullptr;
        if (FAILED(g_dx12.device->CreateCommittedResource(
                &default_heap, D3D12_HEAP_FLAG_NONE, &tex_desc,
                D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&tex)))) {
            if (it == g_dx12.textures.end()) g_dx12.srv_pool.free_index(srv_idx);
            continue;
        }

        const UINT row_pitch = (op.width * 4u + D3D12_TEXTURE_DATA_PITCH_ALIGNMENT - 1u) &
                               ~(D3D12_TEXTURE_DATA_PITCH_ALIGNMENT - 1u);
        const UINT64 upload_size = static_cast<UINT64>(row_pitch) * op.height;

        D3D12_HEAP_PROPERTIES up_heap{};
        up_heap.Type = D3D12_HEAP_TYPE_UPLOAD;
        D3D12_RESOURCE_DESC up_desc{};
        up_desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        up_desc.Width = upload_size;
        up_desc.Height = 1;
        up_desc.DepthOrArraySize = 1;
        up_desc.MipLevels = 1;
        up_desc.Format = DXGI_FORMAT_UNKNOWN;
        up_desc.SampleDesc.Count = 1;
        up_desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;

        ID3D12Resource* upload_buf = nullptr;
        if (FAILED(g_dx12.device->CreateCommittedResource(
                &up_heap, D3D12_HEAP_FLAG_NONE, &up_desc,
                D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&upload_buf)))) {
            tex->Release();
            if (it == g_dx12.textures.end()) g_dx12.srv_pool.free_index(srv_idx);
            continue;
        }

        void* mapped = nullptr;
        D3D12_RANGE zero_range{0, 0};
        if (SUCCEEDED(upload_buf->Map(0, &zero_range, &mapped))) {
            auto* dst = static_cast<uint8_t*>(mapped);
            const size_t src_stride = static_cast<size_t>(op.width) * 4u;
            for (uint32_t y = 0; y < op.height; ++y) {
                std::memcpy(dst + static_cast<size_t>(y) * row_pitch, op.rgba.data() + static_cast<size_t>(y) * src_stride, src_stride);
            }
            upload_buf->Unmap(0, nullptr);
        }

        g_dx12.upload_alloc->Reset();
        g_dx12.cmd_list->Reset(g_dx12.upload_alloc, nullptr);

        D3D12_TEXTURE_COPY_LOCATION src_loc{};
        src_loc.pResource = upload_buf;
        src_loc.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        src_loc.PlacedFootprint.Footprint.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        src_loc.PlacedFootprint.Footprint.Width = op.width;
        src_loc.PlacedFootprint.Footprint.Height = op.height;
        src_loc.PlacedFootprint.Footprint.Depth = 1;
        src_loc.PlacedFootprint.Footprint.RowPitch = row_pitch;

        D3D12_TEXTURE_COPY_LOCATION dst_loc{};
        dst_loc.pResource = tex;
        dst_loc.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        dst_loc.SubresourceIndex = 0;

        g_dx12.cmd_list->CopyTextureRegion(&dst_loc, 0, 0, 0, &src_loc, nullptr);

        D3D12_RESOURCE_BARRIER barrier{};
        barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        barrier.Transition.pResource = tex;
        barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        barrier.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST;
        barrier.Transition.StateAfter = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
        g_dx12.cmd_list->ResourceBarrier(1, &barrier);
        g_dx12.cmd_list->Close();

        ID3D12CommandList* lists[] = {g_dx12.cmd_list};
        g_in_overlay_exec = true;
        g_dx12.queue->ExecuteCommandLists(1, lists);
        g_in_overlay_exec = false;
        wait_for_gpu_idle();
        upload_buf->Release();

        D3D12_SHADER_RESOURCE_VIEW_DESC srv_desc{};
        srv_desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        srv_desc.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
        srv_desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        srv_desc.Texture2D.MipLevels = 1;
        g_dx12.device->CreateShaderResourceView(tex, &srv_desc, cpu);

        g_dx12.textures[op.texture_id] = UserTexture{tex, srv_idx, cpu, gpu, op.width, op.height};
    }

    OverlayRuntime::instance().set_texture_count(static_cast<uint32_t>(g_dx12.textures.size()));
}

void capture_backbuffer_locked(ID3D12Resource* backbuffer, uint64_t request_id) {
    if (!backbuffer || !g_dx12.device || !g_dx12.queue || !g_dx12.upload_alloc || !g_dx12.cmd_list) {
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return;
    }
    const D3D12_RESOURCE_DESC bb_desc = backbuffer->GetDesc();
    const uint32_t w = static_cast<uint32_t>(bb_desc.Width);
    const uint32_t h = bb_desc.Height;
    if (w == 0 || h == 0) {
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return;
    }

    D3D12_PLACED_SUBRESOURCE_FOOTPRINT fp{};
    UINT num_rows = 0;
    UINT64 row_bytes = 0, total_bytes = 0;
    g_dx12.device->GetCopyableFootprints(&bb_desc, 0, 1, 0, &fp, &num_rows, &row_bytes, &total_bytes);

    D3D12_HEAP_PROPERTIES rb_heap{};
    rb_heap.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC rb_desc{};
    rb_desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    rb_desc.Width = total_bytes;
    rb_desc.Height = 1;
    rb_desc.DepthOrArraySize = 1;
    rb_desc.MipLevels = 1;
    rb_desc.Format = DXGI_FORMAT_UNKNOWN;
    rb_desc.SampleDesc.Count = 1;
    rb_desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;

    ID3D12Resource* rb = nullptr;
    if (FAILED(g_dx12.device->CreateCommittedResource(
            &rb_heap, D3D12_HEAP_FLAG_NONE, &rb_desc,
            D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&rb)))) {
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return;
    }

    wait_for_gpu_idle();
    g_dx12.upload_alloc->Reset();
    g_dx12.cmd_list->Reset(g_dx12.upload_alloc, nullptr);

    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = backbuffer;
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT;
    b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_SOURCE;
    g_dx12.cmd_list->ResourceBarrier(1, &b);

    D3D12_TEXTURE_COPY_LOCATION src_loc{};
    src_loc.pResource = backbuffer;
    src_loc.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
    src_loc.SubresourceIndex = 0;
    D3D12_TEXTURE_COPY_LOCATION dst_loc{};
    dst_loc.pResource = rb;
    dst_loc.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
    dst_loc.PlacedFootprint = fp;
    g_dx12.cmd_list->CopyTextureRegion(&dst_loc, 0, 0, 0, &src_loc, nullptr);

    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_SOURCE;
    b.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
    g_dx12.cmd_list->ResourceBarrier(1, &b);
    g_dx12.cmd_list->Close();

    ID3D12CommandList* lists[] = {g_dx12.cmd_list};
    g_in_overlay_exec = true;
    g_dx12.queue->ExecuteCommandLists(1, lists);
    g_in_overlay_exec = false;
    wait_for_gpu_idle();

    std::vector<uint8_t> rgba(static_cast<size_t>(w) * static_cast<size_t>(h) * 4u);
    void* mapped = nullptr;
    D3D12_RANGE read_range{0, static_cast<SIZE_T>(total_bytes)};
    bool ok = false;
    if (SUCCEEDED(rb->Map(0, &read_range, &mapped))) {
        const auto* src = static_cast<const uint8_t*>(mapped);
        const bool is_bgra = (bb_desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM || bb_desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB);
        const bool is_r10  = (bb_desc.Format == DXGI_FORMAT_R10G10B10A2_UNORM);
        for (uint32_t y = 0; y < h; ++y) {
            const uint8_t* row = src + fp.Offset + static_cast<size_t>(y) * fp.Footprint.RowPitch;
            uint8_t* out_row = rgba.data() + static_cast<size_t>(y) * w * 4u;
            if (is_bgra) {
                for (uint32_t x = 0; x < w; ++x) {
                    out_row[x * 4 + 0] = row[x * 4 + 2];
                    out_row[x * 4 + 1] = row[x * 4 + 1];
                    out_row[x * 4 + 2] = row[x * 4 + 0];
                    out_row[x * 4 + 3] = 255;
                }
            } else if (is_r10) {
                for (uint32_t x = 0; x < w; ++x) {
                    uint32_t p = 0;
                    std::memcpy(&p, row + x * 4u, 4);
                    out_row[x * 4 + 0] = static_cast<uint8_t>(((p >> 0) & 0x3FFu) >> 2);
                    out_row[x * 4 + 1] = static_cast<uint8_t>(((p >> 10) & 0x3FFu) >> 2);
                    out_row[x * 4 + 2] = static_cast<uint8_t>(((p >> 20) & 0x3FFu) >> 2);
                    out_row[x * 4 + 3] = 255;
                }
            } else {
                std::memcpy(out_row, row, static_cast<size_t>(w) * 4u);
                for (uint32_t x = 0; x < w; ++x) out_row[x * 4 + 3] = 255;
            }
        }
        D3D12_RANGE zero{0, 0};
        rb->Unmap(0, &zero);
        ok = true;
    }
    rb->Release();
    OverlayRuntime::instance().complete_screenshot(request_id, w, h, std::move(rgba), ok);
}

bool try_init_for_swapchain_locked(IDXGISwapChain* sc_raw) {
    IDXGISwapChain3* sc3 = nullptr;
    if (FAILED(sc_raw->QueryInterface(IID_PPV_ARGS(&sc3)))) return false;

    DXGI_SWAP_CHAIN_DESC1 desc{};
    HWND hwnd = nullptr;
    if (FAILED(sc3->GetDesc1(&desc)) || FAILED(sc3->GetHwnd(&hwnd)) || !hwnd || desc.Width < 16 || desc.Height < 16) {
        sc3->Release();
        return false;
    }

    ID3D12Device* dev = nullptr;
    if (FAILED(sc3->GetDevice(IID_PPV_ARGS(&dev)))) {
        // Not a D3D12 swapchain (e.g. D3D11 or DXGI interop).
        sc3->Release();
        return false;
    }

    const uintptr_t dev_id = com_identity(dev);
    const uintptr_t sc_id = com_identity(sc3);
    ID3D12CommandQueue* chosen_queue = nullptr;
    {
        std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
        if (auto sit = g_dx12.swapchain_queues.find(sc_id); sit != g_dx12.swapchain_queues.end()) {
            chosen_queue = sit->second;
        } else if (g_tls_last_direct_queue != nullptr && g_tls_last_direct_dev_id == dev_id) {
            chosen_queue = g_tls_last_direct_queue;
        } else if (auto dit = g_dx12.direct_queues.find(dev_id); dit != g_dx12.direct_queues.end()) {
            chosen_queue = dit->second;
        }
    }
    if (!chosen_queue) {
        // Games shipping DX12 Agility SDK load a private D3D12Core.dll whose ExecuteCommandLists
        // differs from System32\D3D12Core.dll probed during startup. Hook the live device's queue vtable once.
        if (!g_dx12.exec_alt_tried && g_dx12.hooks) {
            g_dx12.exec_alt_tried = true;
            D3D12_COMMAND_QUEUE_DESC qd{};
            qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
            ID3D12CommandQueue* probe_q = nullptr;
            if (SUCCEEDED(dev->CreateCommandQueue(&qd, IID_PPV_ARGS(&probe_q))) && probe_q) {
                void** q_vtbl = *reinterpret_cast<void***>(probe_q);
                const auto alt_addr = q_vtbl ? reinterpret_cast<uint64_t>(q_vtbl[10]) : 0ull;
                if (alt_addr != 0 && alt_addr != g_dx12.exec_addr) {
                    install_com_hook(
                        g_dx12.hooks, q_vtbl, 10,
                        reinterpret_cast<void*>(&hook_execute_command_lists_alt),
                        g_dx12.orig_exec_alt, g_dx12.h_exec_alt, "ExecuteCommandLists(AgilitySDK)");
                }
                probe_q->Release();
            }
        }
        if (!g_dx12.logged_waiting_queue) {
            g_dx12.logged_waiting_queue = true;
            logger_logf("INFO", "[OVERLAY] DX12 Present() seen (%ux%u, fmt=%u, dev=0x%llX); awaiting command queue capture",
                        static_cast<unsigned>(desc.Width), static_cast<unsigned>(desc.Height),
                        static_cast<unsigned>(desc.Format), static_cast<unsigned long long>(dev_id));
        }
        dev->Release();
        sc3->Release();
        return false;
    }

    // Re-init cleanly if PoE replaced its swapchain or device.
    if (g_dx12.initialized) {
        if (g_dx12.swapchain == sc3 && g_dx12.device == dev && g_dx12.format == desc.Format && g_dx12.buffer_count == desc.BufferCount) {
            dev->Release();
            sc3->Release();
            return true;
        }
        const bool lost = (g_dx12.device != dev);
        teardown_device_locked(lost);
    }

    chosen_queue->AddRef();
    g_dx12.swapchain = sc3;
    g_dx12.device = dev;
    g_dx12.queue = chosen_queue;
    g_dx12.hwnd = hwnd;
    g_dx12.format = desc.Format;
    g_dx12.width = desc.Width;
    g_dx12.height = desc.Height;
    g_dx12.buffer_count = std::max<UINT>(1u, desc.BufferCount);
    sc3->Release(); // Non-owning pointer; game holds the swapchain.

    D3D12_DESCRIPTOR_HEAP_DESC rtv_desc{};
    rtv_desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
    rtv_desc.NumDescriptors = g_dx12.buffer_count;
    if (FAILED(dev->CreateDescriptorHeap(&rtv_desc, IID_PPV_ARGS(&g_dx12.rtv_heap)))) {
        teardown_device_locked(false);
        return false;
    }

    D3D12_DESCRIPTOR_HEAP_DESC srv_desc{};
    srv_desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
    srv_desc.NumDescriptors = kSrvHeapCapacity;
    srv_desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
    if (FAILED(dev->CreateDescriptorHeap(&srv_desc, IID_PPV_ARGS(&g_dx12.srv_heap)))) {
        teardown_device_locked(false);
        return false;
    }
    g_dx12.srv_pool.init(dev, g_dx12.srv_heap, kSrvHeapCapacity);

    g_dx12.frames.resize(g_dx12.buffer_count);
    for (UINT i = 0; i < g_dx12.buffer_count; ++i) {
        if (FAILED(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&g_dx12.frames[i].allocator)))) {
            teardown_device_locked(false);
            return false;
        }
    }
    if (FAILED(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&g_dx12.upload_alloc)))) {
        teardown_device_locked(false);
        return false;
    }
    if (FAILED(dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, g_dx12.frames[0].allocator, nullptr, IID_PPV_ARGS(&g_dx12.cmd_list)))) {
        teardown_device_locked(false);
        return false;
    }
    g_dx12.cmd_list->Close();

    if (FAILED(dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&g_dx12.fence)))) {
        teardown_device_locked(false);
        return false;
    }
    g_dx12.fence_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_dx12.fence_value = 0;

    create_backbuffers_locked();

    auto& rt = OverlayRuntime::instance();
    rt.ensure_imgui_context();
    ImGui_ImplDX12_InitInfo init_info{};
    init_info.Device = dev;
    init_info.CommandQueue = chosen_queue;
    init_info.NumFramesInFlight = static_cast<int>(g_dx12.buffer_count);
    init_info.RTVFormat = desc.Format;
    init_info.DSVFormat = DXGI_FORMAT_UNKNOWN;
    init_info.SrvDescriptorHeap = g_dx12.srv_heap;
    init_info.SrvDescriptorAllocFn = srv_alloc_cb;
    init_info.SrvDescriptorFreeFn = srv_free_cb;

    if (!ImGui_ImplDX12_Init(&init_info)) {
        logger_logf("ERROR", "[OVERLAY] ImGui_ImplDX12_Init failed (format=%u, buffers=%u)",
                    static_cast<unsigned>(desc.Format), static_cast<unsigned>(g_dx12.buffer_count));
        g_dx12.failed = true;
        teardown_device_locked(false);
        rt.set_backend_info(NM_OVERLAY_BACKEND_DX12, 0, false, true);
        return false;
    }
    g_dx12.imgui_dx12_inited = true;

    QueryPerformanceFrequency(&g_dx12.qpc_freq);
    QueryPerformanceCounter(&g_dx12.last_qpc);

    rt.attach_window(hwnd);
    rt.set_backend_info(
        NM_OVERLAY_BACKEND_DX12,
        static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd)),
        true,
        false);
    g_dx12.initialized = true;
    g_dx12_active.store(true, std::memory_order_release);

    logger_logf("INFO", "[OVERLAY] DX12 ImGui initialized (%ux%u, format=%u, buffers=%u, hwnd=0x%llX)",
                static_cast<unsigned>(desc.Width),
                static_cast<unsigned>(desc.Height),
                static_cast<unsigned>(desc.Format),
                static_cast<unsigned>(g_dx12.buffer_count),
                static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(hwnd)));
    return true;
}

void render_on_present(IDXGISwapChain* sc, UINT flags) {
    if ((flags & DXGI_PRESENT_TEST) != 0) return;
    auto& rt = OverlayRuntime::instance();
    if (!rt.is_enabled()) return;

    std::lock_guard<std::mutex> lock(g_dx12.mutex);
    if (!g_dx12.failed && try_init_for_swapchain_locked(sc)) {
        const UINT bb_idx = g_dx12.swapchain->GetCurrentBackBufferIndex();
        if (bb_idx < g_dx12.frames.size()) {
            if (!g_dx12.frames[bb_idx].backbuffer) {
                create_backbuffers_locked();
            }
            FrameSlot& slot = g_dx12.frames[bb_idx];
            if (slot.backbuffer) {
                ScreenshotRequest shot{};
                const bool want_shot = rt.try_take_screenshot_request(shot);
                if (want_shot && !shot.include_overlay) {
                    capture_backbuffer_locked(slot.backbuffer, shot.request_id);
                }

                process_pending_textures_locked();

                LARGE_INTEGER now{};
                QueryPerformanceCounter(&now);
                float dt = 1.0f / 60.0f;
                if (g_dx12.qpc_freq.QuadPart > 0 && g_dx12.last_qpc.QuadPart > 0) {
                    dt = static_cast<float>(static_cast<double>(now.QuadPart - g_dx12.last_qpc.QuadPart) /
                                            static_cast<double>(g_dx12.qpc_freq.QuadPart));
                }
                g_dx12.last_qpc = now;

                ImGui_ImplDX12_NewFrame();
                ImDrawData* draw_data = rt.build_frame(
                    g_dx12.width,
                    g_dx12.height,
                    dt,
                    [](uint32_t tid) -> uint64_t {
                        auto it = g_dx12.textures.find(tid);
                        return (it != g_dx12.textures.end()) ? static_cast<uint64_t>(it->second.gpu.ptr) : 0ull;
                    });

                if (draw_data && draw_data->CmdListsCount > 0) {
                    wait_for_fence_value(slot.fence_value);
                    if (SUCCEEDED(slot.allocator->Reset()) && SUCCEEDED(g_dx12.cmd_list->Reset(slot.allocator, nullptr))) {
                        D3D12_RESOURCE_BARRIER b{};
                        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
                        b.Transition.pResource = slot.backbuffer;
                        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
                        b.Transition.StateBefore = D3D12_RESOURCE_STATE_PRESENT;
                        b.Transition.StateAfter = D3D12_RESOURCE_STATE_RENDER_TARGET;
                        g_dx12.cmd_list->ResourceBarrier(1, &b);

                        g_dx12.cmd_list->OMSetRenderTargets(1, &slot.rtv, FALSE, nullptr);
                        ID3D12DescriptorHeap* heaps[] = {g_dx12.srv_heap};
                        g_dx12.cmd_list->SetDescriptorHeaps(1, heaps);

                        g_in_overlay_exec = true;
                        ImGui_ImplDX12_RenderDrawData(draw_data, g_dx12.cmd_list);
                        g_in_overlay_exec = false;

                        b.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
                        b.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
                        g_dx12.cmd_list->ResourceBarrier(1, &b);
                        g_dx12.cmd_list->Close();

                        ID3D12CommandList* lists[] = {g_dx12.cmd_list};
                        g_in_overlay_exec = true;
                        g_dx12.queue->ExecuteCommandLists(1, lists);
                        g_in_overlay_exec = false;

                        const UINT64 fv = ++g_dx12.fence_value;
                        if (SUCCEEDED(g_dx12.queue->Signal(g_dx12.fence, fv))) {
                            slot.fence_value = fv;
                        }
                    }
                }

                if (want_shot && shot.include_overlay) {
                    capture_backbuffer_locked(slot.backbuffer, shot.request_id);
                }
            }
        }
    }
}

struct PresentReentryGuard {
    bool entered = false;
    PresentReentryGuard() noexcept {
        if (!g_in_overlay_present) {
            g_in_overlay_present = true;
            entered = true;
        }
    }
    ~PresentReentryGuard() noexcept {
        if (entered) g_in_overlay_present = false;
    }
};

HRESULT STDMETHODCALLTYPE hook_present(IDXGISwapChain* sc, UINT sync, UINT flags) {
    PresentReentryGuard guard;
    if (guard.entered) {
        render_on_present(sc, flags);
    }
    const HRESULT hr = g_dx12.orig_present(sc, sync, flags);
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            teardown_device_locked(true);
        }
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE hook_present1(IDXGISwapChain1* sc, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* params) {
    PresentReentryGuard guard;
    if (guard.entered) {
        render_on_present(sc, flags);
    }
    const HRESULT hr = g_dx12.orig_present1(sc, sync, flags, params);
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            teardown_device_locked(true);
        }
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE hook_resize_buffers(IDXGISwapChain* sc, UINT count, UINT w, UINT h, DXGI_FORMAT fmt, UINT flags) {
    {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            wait_for_gpu_idle();
            release_backbuffers_locked();
        }
    }
    const HRESULT hr = g_dx12.orig_resize(sc, count, w, h, fmt, flags);
    if (SUCCEEDED(hr)) {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            DXGI_SWAP_CHAIN_DESC1 desc{};
            if (SUCCEEDED(g_dx12.swapchain->GetDesc1(&desc)) &&
                (desc.BufferCount != g_dx12.buffer_count || desc.Format != g_dx12.format)) {
                teardown_device_locked(false);
            } else {
                create_backbuffers_locked();
            }
        }
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE hook_resize_buffers1(
    IDXGISwapChain3* sc, UINT count, UINT w, UINT h, DXGI_FORMAT fmt, UINT flags,
    const UINT* node_mask, IUnknown* const* present_queues) {
    {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            wait_for_gpu_idle();
            release_backbuffers_locked();
        }
    }
    const HRESULT hr = g_dx12.orig_resize1(sc, count, w, h, fmt, flags, node_mask, present_queues);
    if (SUCCEEDED(hr)) {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            DXGI_SWAP_CHAIN_DESC1 desc{};
            if (SUCCEEDED(g_dx12.swapchain->GetDesc1(&desc)) &&
                (desc.BufferCount != g_dx12.buffer_count || desc.Format != g_dx12.format)) {
                teardown_device_locked(false);
            } else {
                create_backbuffers_locked();
            }
        }
    }
    return hr;
}

void STDMETHODCALLTYPE hook_execute_command_lists(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists) {
    if (!g_in_overlay_exec && queue != nullptr) {
        record_direct_queue(queue);
    }
    g_dx12.orig_exec(queue, count, lists);
}

void STDMETHODCALLTYPE hook_execute_command_lists_alt(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists) {
    if (!g_in_overlay_exec && queue != nullptr) {
        record_direct_queue(queue);
    }
    g_dx12.orig_exec_alt(queue, count, lists);
}

HRESULT STDMETHODCALLTYPE hook_create_swapchain_for_hwnd(
    IDXGIFactory2* factory,
    IUnknown* device_or_queue,
    HWND hwnd,
    const DXGI_SWAP_CHAIN_DESC1* desc,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs_desc,
    IDXGIOutput* restrict_out,
    IDXGISwapChain1** out_sc) {
    const HRESULT hr = g_dx12.orig_create_sc_hwnd(factory, device_or_queue, hwnd, desc, fs_desc, restrict_out, out_sc);
    if (SUCCEEDED(hr) && device_or_queue && out_sc && *out_sc) {
        ID3D12CommandQueue* q = nullptr;
        if (SUCCEEDED(device_or_queue->QueryInterface(IID_PPV_ARGS(&q))) && q) {
            record_direct_queue(q);
            const uintptr_t sc_id = com_identity(*out_sc);
            {
                std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
                g_dx12.swapchain_queues[sc_id] = q;
            }
            q->Release();
        }
    }
    return hr;
}

template <typename FnPtr>
bool install_com_hook(
    HookEngine* hooks,
    void** vtable,
    uint32_t slot,
    void* detour,
    FnPtr& out_orig,
    nm_hook_handle_t& out_handle,
    const char* label) {
    if (!hooks || !vtable || !vtable[slot]) return false;
    void* tramp = nullptr;
    const auto addr = reinterpret_cast<uint64_t>(vtable[slot]);
    nm_status_t st = hooks->install_inline(addr, nullptr, detour, &tramp, &out_handle);
    if (st == NM_OK && tramp != nullptr) {
        out_orig = reinterpret_cast<FnPtr>(tramp);
        logger_logf("INFO", "[OVERLAY] DX12 inline hook '%s' installed at 0x%llX", label, static_cast<unsigned long long>(addr));
        return true;
    }
    // Fallback to vtable slot patch when a Windows COM wrapper stub is <14 bytes.
    void* orig = nullptr;
    st = hooks->install_vtable(vtable, slot, detour, &orig, &out_handle);
    if (st == NM_OK && orig != nullptr) {
        out_orig = reinterpret_cast<FnPtr>(orig);
        logger_logf("INFO", "[OVERLAY] DX12 vtable hook '%s' slot=%u installed", label, slot);
        return true;
    }
    logger_logf("WARN", "[OVERLAY] DX12 hook '%s' failed (status=%d, addr=0x%llX)",
                label, static_cast<int>(st), static_cast<unsigned long long>(addr));
    return false;
}

} // namespace

bool dx12_try_install_hooks(HookEngine* hooks) {
    if (!hooks) return false;
    std::lock_guard<std::mutex> lock(g_dx12.mutex);
    if (g_dx12.hooks_installed) return true;

    HMODULE dxgi_mod = GetModuleHandleW(L"dxgi.dll");
    HMODULE d3d12_mod = GetModuleHandleW(L"d3d12.dll");
    if (!dxgi_mod || !d3d12_mod) return false;

    auto create_factory = reinterpret_cast<CreateDxgiFactory1Fn>(
        reinterpret_cast<void*>(GetProcAddress(dxgi_mod, "CreateDXGIFactory1")));
    auto create_device = reinterpret_cast<D3D12CreateDeviceFn>(
        reinterpret_cast<void*>(GetProcAddress(d3d12_mod, "D3D12CreateDevice")));
    if (!create_factory || !create_device) return false;

    HWND dummy_hwnd = CreateWindowExW(
        0, L"STATIC", L"LECE_DX12_PROBE", WS_OVERLAPPEDWINDOW,
        0, 0, 100, 100, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!dummy_hwnd) return false;

    IDXGIFactory4* factory = nullptr;
    ID3D12Device* dev = nullptr;
    ID3D12CommandQueue* queue = nullptr;
    IDXGISwapChain1* sc1 = nullptr;
    IDXGISwapChain3* sc3 = nullptr;
    bool ok = false;

    if (SUCCEEDED(create_factory(IID_PPV_ARGS(&factory))) &&
        SUCCEEDED(create_device(nullptr, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&dev)))) {
        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        if (SUCCEEDED(dev->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue)))) {
            DXGI_SWAP_CHAIN_DESC1 sd{};
            sd.BufferCount = 2;
            sd.Width = 64;
            sd.Height = 64;
            sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
            sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
            sd.SampleDesc.Count = 1;
            if (SUCCEEDED(factory->CreateSwapChainForHwnd(queue, dummy_hwnd, &sd, nullptr, nullptr, &sc1)) &&
                SUCCEEDED(sc1->QueryInterface(IID_PPV_ARGS(&sc3)))) {
                void** f_vtbl = *reinterpret_cast<void***>(factory);
                void** q_vtbl = *reinterpret_cast<void***>(queue);
                void** s_vtbl = *reinterpret_cast<void***>(sc3);

                g_dx12.hooks = hooks;
                g_dx12.exec_addr = q_vtbl ? reinterpret_cast<uint64_t>(q_vtbl[10]) : 0ull;
                const bool ok_exec = install_com_hook(
                    hooks, q_vtbl, 10, reinterpret_cast<void*>(&hook_execute_command_lists),
                    g_dx12.orig_exec, g_dx12.h_exec, "ExecuteCommandLists");
                const bool ok_pres = install_com_hook(
                    hooks, s_vtbl, 8, reinterpret_cast<void*>(&hook_present),
                    g_dx12.orig_present, g_dx12.h_present, "Present");
                const bool ok_res = install_com_hook(
                    hooks, s_vtbl, 13, reinterpret_cast<void*>(&hook_resize_buffers),
                    g_dx12.orig_resize, g_dx12.h_resize, "ResizeBuffers");
                // Capture the exact DX12 present queue when armed before swapchain creation.
                install_com_hook(
                    hooks, f_vtbl, 15, reinterpret_cast<void*>(&hook_create_swapchain_for_hwnd),
                    g_dx12.orig_create_sc_hwnd, g_dx12.h_create_sc_hwnd, "CreateSwapChainForHwnd");
                // Optional DXGI 1.2 / 1.4 entry points (best-effort; game may use Present/ResizeBuffers).
                install_com_hook(
                    hooks, s_vtbl, 22, reinterpret_cast<void*>(&hook_present1),
                    g_dx12.orig_present1, g_dx12.h_present1, "Present1");
                install_com_hook(
                    hooks, s_vtbl, 39, reinterpret_cast<void*>(&hook_resize_buffers1),
                    g_dx12.orig_resize1, g_dx12.h_resize1, "ResizeBuffers1");

                ok = ok_exec && ok_pres && ok_res;
                g_dx12.hooks_installed = ok;
            }
        }
    }

    safe_release(sc3);
    safe_release(sc1);
    safe_release(queue);
    safe_release(dev);
    safe_release(factory);
    DestroyWindow(dummy_hwnd);
    return ok;
}

void dx12_shutdown(HookEngine* hooks) {
    std::lock_guard<std::mutex> lock(g_dx12.mutex);
    if (hooks) {
        if (g_dx12.h_present != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_present); g_dx12.h_present = NM_HOOK_INVALID; }
        if (g_dx12.h_present1 != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_present1); g_dx12.h_present1 = NM_HOOK_INVALID; }
        if (g_dx12.h_resize != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_resize); g_dx12.h_resize = NM_HOOK_INVALID; }
        if (g_dx12.h_resize1 != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_resize1); g_dx12.h_resize1 = NM_HOOK_INVALID; }
        if (g_dx12.h_exec != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_exec); g_dx12.h_exec = NM_HOOK_INVALID; }
        if (g_dx12.h_exec_alt != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_exec_alt); g_dx12.h_exec_alt = NM_HOOK_INVALID; }
        if (g_dx12.h_create_sc_hwnd != NM_HOOK_INVALID) { hooks->remove(g_dx12.h_create_sc_hwnd); g_dx12.h_create_sc_hwnd = NM_HOOK_INVALID; }
    }
    teardown_device_locked(false);
    g_dx12.hooks = nullptr;
    g_dx12.hooks_installed = false;
    g_dx12.failed = false;
    g_dx12.exec_alt_tried = false;
    g_dx12.logged_waiting_queue = false;
    g_dx12.exec_addr = 0;
    {
        std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
        g_dx12.direct_queues.clear();
        g_dx12.swapchain_queues.clear();
    }
}

bool dx12_is_active() noexcept {
    return g_dx12_active.load(std::memory_order_acquire);
}

} // namespace nativemods::overlay

#else

namespace nativemods::overlay {
bool dx12_try_install_hooks(HookEngine*) { return false; }
void dx12_shutdown(HookEngine*) {}
bool dx12_is_active() noexcept { return false; }
} // namespace nativemods::overlay

#endif
