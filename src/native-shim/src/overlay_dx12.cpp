#include "overlay_dx12.hpp"

#include "extreme_trace.hpp"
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
#  include <cmath>
#  include <cstring>
#  include <mutex>
#  include <unordered_map>
#  include <vector>

namespace nativemods::overlay {

namespace {

constexpr UINT kSrvHeapCapacity = 4096;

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

struct PendingRelease {
    ID3D12Resource* resource = nullptr;
    UINT64          fence_value = 0;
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
    // Acquire mutex before queue_mutex when both are needed. Never hold either across DXGI creation.
    std::mutex mutex;
    HWND replacing_hwnd = nullptr;
    unsigned replacements_in_flight = 0;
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

    HookOriginal<PresentFn>                orig_present;
    HookOriginal<Present1Fn>               orig_present1;
    HookOriginal<ResizeBuffersFn>          orig_resize;
    HookOriginal<ResizeBuffers1Fn>         orig_resize1;
    HookOriginal<ExecuteCmdListsFn>        orig_exec;
    HookOriginal<ExecuteCmdListsFn>        orig_exec_alt;
    HookOriginal<CreateSwapChainForHwndFn> orig_create_sc_hwnd;

    // Observed DIRECT command queues keyed by canonical COM IUnknown identity (strong AddRef'd refs).
    std::mutex queue_mutex;
    uintptr_t retiring_device_id = 0;
    std::unordered_map<uintptr_t, ID3D12CommandQueue*> direct_queues;
    std::unordered_map<uintptr_t, ID3D12CommandQueue*> swapchain_queues;

    IDXGISwapChain3*            swapchain = nullptr; // non-owning (game owns it)
    uintptr_t                   swapchain_id = 0;  // Never query the borrowed pointer during teardown.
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
    UINT64                      upload_fence_value = 0;
    bool                        imgui_dx12_inited = false;

    std::vector<FrameSlot>                    frames;
    std::vector<PendingRelease>               pending_releases;
    std::unordered_map<uint32_t, UserTexture> textures;

    LARGE_INTEGER qpc_freq{};
    LARGE_INTEGER last_qpc{};
};

Dx12State g_dx12;
std::atomic<bool> g_dx12_active{false};
std::atomic<bool> g_dx12_stopping{false};
std::atomic<int>  g_dx12_inflight{0};
thread_local bool g_in_overlay_exec = false;
thread_local bool g_in_overlay_present = false;

// COM calls (including Release) can re-enter a detour while this thread owns an overlay lock.
struct OverlayExecScope {
    bool previous = g_in_overlay_exec;
    OverlayExecScope() noexcept { g_in_overlay_exec = true; }
    ~OverlayExecScope() noexcept { g_in_overlay_exec = previous; }
};

struct RenderLock {
    OverlayExecScope scope;
    std::lock_guard<std::mutex> lock{g_dx12.mutex};
};

struct InflightGuard {
    InflightGuard() noexcept { g_dx12_inflight.fetch_add(1, std::memory_order_acq_rel); }
    ~InflightGuard() noexcept { g_dx12_inflight.fetch_sub(1, std::memory_order_release); }
};

void store_queue_ref(std::unordered_map<uintptr_t, ID3D12CommandQueue*>& map, uintptr_t key, ID3D12CommandQueue* q) noexcept {
    if (!q) return;
    auto it = map.find(key);
    if (it != map.end()) {
        if (it->second == q) return;
        if (it->second) it->second->Release();
        it->second = q;
    } else {
        map.emplace(key, q);
    }
    q->AddRef();
}

void clear_queue_map(std::unordered_map<uintptr_t, ID3D12CommandQueue*>& map) noexcept {
    for (auto& kv : map) {
        if (kv.second) kv.second->Release();
    }
    map.clear();
}

uintptr_t queue_device_identity(ID3D12CommandQueue* q) noexcept {
    if (!q) return 0;
    ID3D12Device* d = nullptr;
    if (SUCCEEDED(q->GetDevice(IID_PPV_ARGS(&d))) && d) {
        IUnknown* unk = nullptr;
        uintptr_t id = reinterpret_cast<uintptr_t>(d);
        if (SUCCEEDED(d->QueryInterface(IID_PPV_ARGS(&unk))) && unk) {
            id = reinterpret_cast<uintptr_t>(unk);
            unk->Release();
        }
        d->Release();
        return id;
    }
    return 0;
}

void purge_queues_for_device(uintptr_t dev_id, uintptr_t sc_id) noexcept {
    std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
    if (g_dx12.replacing_hwnd) g_dx12.retiring_device_id = dev_id;
    if (auto dit = g_dx12.direct_queues.find(dev_id); dit != g_dx12.direct_queues.end()) {
        if (dit->second) dit->second->Release();
        g_dx12.direct_queues.erase(dit);
    }
    for (auto it = g_dx12.swapchain_queues.begin(); it != g_dx12.swapchain_queues.end(); ) {
        if (it->first == sc_id || !it->second || (dev_id && queue_device_identity(it->second) == dev_id)) {
            if (it->second) it->second->Release();
            it = g_dx12.swapchain_queues.erase(it);
        } else {
            ++it;
        }
    }
}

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

void record_direct_queue(ID3D12CommandQueue* queue, uintptr_t sc_id = 0) noexcept {
    if (!queue || g_dx12_stopping.load(std::memory_order_acquire)) return;
    const D3D12_COMMAND_QUEUE_DESC desc = queue->GetDesc();
    if (desc.Type != D3D12_COMMAND_LIST_TYPE_DIRECT) return;
    ID3D12Device* dev = nullptr;
    if (SUCCEEDED(queue->GetDevice(IID_PPV_ARGS(&dev))) && dev) {
        const uintptr_t dev_id = com_identity(dev);
        {
            std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
            // Re-check stopping under queue_mutex so dx12_shutdown()'s clear_queue_map cannot leak COM refs.
            if (!g_dx12_stopping.load(std::memory_order_acquire) &&
                (sc_id || dev_id != g_dx12.retiring_device_id)) {
                store_queue_ref(g_dx12.direct_queues, dev_id, queue);
                if (sc_id) store_queue_ref(g_dx12.swapchain_queues, sc_id, queue);
            }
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
    HookOriginal<FnPtr>& out_orig,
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

bool wait_for_fence_value(UINT64 value) {
    if (value == 0) return true;
    if (!g_dx12.fence || !g_dx12.fence_event) return false;
    UINT64 completed = g_dx12.fence->GetCompletedValue();
    if (completed == UINT64_MAX) return false; // Device removed.
    if (completed >= value) return true;
    if (FAILED(g_dx12.fence->SetEventOnCompletion(value, g_dx12.fence_event))) return false;
    if (WaitForSingleObject(g_dx12.fence_event, 2000) != WAIT_OBJECT_0) return false;
    completed = g_dx12.fence->GetCompletedValue();
    return completed != UINT64_MAX && completed >= value;
}

bool wait_for_gpu_idle(UINT64* out_target = nullptr) {
    if (!g_dx12.queue || !g_dx12.fence) return false;
    const UINT64 target = ++g_dx12.fence_value;
    if (out_target) *out_target = target;
    if (FAILED(g_dx12.queue->Signal(g_dx12.fence, target))) return false;
    return wait_for_fence_value(target);
}

void drain_pending_releases_locked(bool force) {
    if (g_dx12.pending_releases.empty()) return;
    const UINT64 completed = (!force && g_dx12.fence) ? g_dx12.fence->GetCompletedValue() : UINT64_MAX;
    auto& list = g_dx12.pending_releases;
    size_t write = 0;
    for (size_t i = 0; i < list.size(); ++i) {
        const bool ready = force || (completed != UINT64_MAX && completed >= list[i].fence_value);
        if (ready) {
            if (list[i].resource) list[i].resource->Release();
        } else {
            list[write++] = list[i];
        }
    }
    list.resize(write);
}

uint8_t half_to_srgb8(uint16_t h) noexcept {
    const uint32_t sign = (h >> 15) & 1u;
    const uint32_t exp  = (h >> 10) & 0x1Fu;
    const uint32_t mant = h & 0x3FFu;
    if (sign != 0 || exp == 31u) return (sign == 0 && mant == 0) ? 255u : 0u;
    float lin = 0.0f;
    if (exp == 0u) {
        lin = std::ldexp(static_cast<float>(mant), -24);
    } else {
        lin = std::ldexp(static_cast<float>(mant | 0x400u), static_cast<int>(exp) - 25);
    }
    lin = std::clamp(lin, 0.0f, 1.0f);
    const float srgb = (lin <= 0.0031308f) ? (lin * 12.92f) : (1.055f * std::pow(lin, 1.0f / 2.4f) - 0.055f);
    return static_cast<uint8_t>(std::clamp(std::lround(srgb * 255.0f), 0L, 255L));
}

bool is_supported_dx12_shot_format(DXGI_FORMAT fmt) noexcept {
    switch (fmt) {
        case DXGI_FORMAT_R8G8B8A8_UNORM:
        case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
        case DXGI_FORMAT_B8G8R8A8_UNORM:
        case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
        case DXGI_FORMAT_R10G10B10A2_UNORM:
        case DXGI_FORMAT_R16G16B16A16_FLOAT:
            return true;
        default:
            return false;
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

enum class Teardown { Reset, DeviceLost, ReplaceWindowSwapchain };

void teardown_device_locked(Teardown reason = Teardown::Reset) {
    if (reason != Teardown::DeviceLost && g_dx12.device && SUCCEEDED(g_dx12.device->GetDeviceRemovedReason())) {
        wait_for_gpu_idle();
    }
    drain_pending_releases_locked(true);
    const bool had_textures = !g_dx12.textures.empty();
    for (auto& kv : g_dx12.textures) {
        safe_release(kv.second.resource);
    }
    g_dx12.textures.clear();
    if (had_textures) {
        OverlayRuntime::instance().notify_textures_invalidated();
    } else {
        OverlayRuntime::instance().set_texture_count(0);
    }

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
    g_dx12.fence_value = 0;
    g_dx12.upload_fence_value = 0;
    // A resize may reuse the captured queues. A renderer restart must drop their strong refs too.
    if (reason != Teardown::Reset) {
        purge_queues_for_device(com_identity(g_dx12.device), g_dx12.swapchain_id);
    }
    safe_release(g_dx12.queue);
    safe_release(g_dx12.device);
    g_dx12.swapchain = nullptr;
    g_dx12.swapchain_id = 0;
    g_dx12.hwnd = nullptr;
    g_dx12.width = 0;
    g_dx12.height = 0;
    g_dx12.buffer_count = 0;
    g_dx12.format = DXGI_FORMAT_UNKNOWN;
    g_dx12.initialized = false;
    g_dx12_active.store(false, std::memory_order_release);
}

void process_pending_textures_locked() {
    if (!g_dx12.device || !g_dx12.queue || !g_dx12.upload_alloc || !g_dx12.cmd_list) return;
    if (!wait_for_fence_value(g_dx12.upload_fence_value)) return;

    auto ops = OverlayRuntime::instance().take_pending_textures();
    if (ops.empty()) return;

    UINT64 idle_fv = 0;
    if (!wait_for_gpu_idle(&idle_fv)) {
        OverlayRuntime::instance().requeue_pending_textures(std::move(ops));
        return;
    }

    // Pass 1: process all destroys first so freed SRV slots and capacity are available to uploads in the same batch.
    for (const auto& op : ops) {
        if (!op.destroy) continue;
        auto it = g_dx12.textures.find(op.texture_id);
        if (it != g_dx12.textures.end()) {
            safe_release(it->second.resource);
            g_dx12.srv_pool.free_index(it->second.srv_index);
            g_dx12.textures.erase(it);
        }
    }

    // Pass 2: process uploads.
    for (size_t oi = 0; oi < ops.size(); ++oi) {
        const auto& op = ops[oi];
        if (op.destroy) continue;
        auto it = g_dx12.textures.find(op.texture_id);
        const bool replacing = (it != g_dx12.textures.end());

        if (op.rgba.size() < static_cast<size_t>(op.width) * static_cast<size_t>(op.height) * 4u) {
            logger_logf("WARN", "[OVERLAY] DX12 texture %u (%ux%u) failed: RGBA buffer too small (%zu bytes)",
                        op.texture_id, op.width, op.height, op.rgba.size());
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 3u, replacing);
            continue;
        }
        if (!replacing && g_dx12.textures.size() >= kMaxTextureCount) {
            logger_logf("WARN", "[OVERLAY] DX12 texture limit reached (%u). Texture %u (%ux%u) refused.",
                        kMaxTextureCount, op.texture_id, op.width, op.height);
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 1u, false);
            continue;
        }

        UINT srv_idx = UINT_MAX;
        D3D12_CPU_DESCRIPTOR_HANDLE cpu{};
        D3D12_GPU_DESCRIPTOR_HANDLE gpu{};
        if (replacing) {
            // Keep existing resource alive until replacement succeeds.
            srv_idx = it->second.srv_index;
            cpu = it->second.cpu;
            gpu = it->second.gpu;
        } else if (!g_dx12.srv_pool.alloc(srv_idx, cpu, gpu)) {
            logger_logf("WARN", "[OVERLAY] DX12 texture %u (%ux%u) failed: SRV heap full (cap=%u)",
                        op.texture_id, op.width, op.height, kSrvHeapCapacity);
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, false);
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
        HRESULT hr = g_dx12.device->CreateCommittedResource(
                &default_heap, D3D12_HEAP_FLAG_NONE, &tex_desc,
                D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&tex));
        if (FAILED(hr)) {
            if (!replacing) g_dx12.srv_pool.free_index(srv_idx);
            logger_logf("WARN", "[OVERLAY] DX12 texture %u (%ux%u) failed: CreateCommittedResource(DEFAULT) hr=0x%08lX",
                        op.texture_id, op.width, op.height, static_cast<unsigned long>(hr));
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, replacing);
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
        hr = g_dx12.device->CreateCommittedResource(
                &up_heap, D3D12_HEAP_FLAG_NONE, &up_desc,
                D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&upload_buf));
        if (FAILED(hr)) {
            tex->Release();
            if (!replacing) g_dx12.srv_pool.free_index(srv_idx);
            logger_logf("WARN", "[OVERLAY] DX12 texture %u (%ux%u) failed: CreateCommittedResource(UPLOAD) hr=0x%08lX",
                        op.texture_id, op.width, op.height, static_cast<unsigned long>(hr));
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, replacing);
            continue;
        }

        void* mapped = nullptr;
        D3D12_RANGE zero_range{0, 0};
        hr = upload_buf->Map(0, &zero_range, &mapped);
        if (FAILED(hr)) {
            upload_buf->Release();
            tex->Release();
            if (!replacing) g_dx12.srv_pool.free_index(srv_idx);
            logger_logf("WARN", "[OVERLAY] DX12 texture %u (%ux%u) failed: upload buffer Map hr=0x%08lX",
                        op.texture_id, op.width, op.height, static_cast<unsigned long>(hr));
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 3u, replacing);
            continue;
        }
        auto* dst = static_cast<uint8_t*>(mapped);
        const size_t src_stride = static_cast<size_t>(op.width) * 4u;
        for (uint32_t y = 0; y < op.height; ++y) {
            std::memcpy(dst + static_cast<size_t>(y) * row_pitch, op.rgba.data() + static_cast<size_t>(y) * src_stride, src_stride);
        }
        upload_buf->Unmap(0, nullptr);

        if (FAILED(g_dx12.upload_alloc->Reset()) || FAILED(g_dx12.cmd_list->Reset(g_dx12.upload_alloc, nullptr))) {
            upload_buf->Release();
            tex->Release();
            if (!replacing) g_dx12.srv_pool.free_index(srv_idx);
            std::vector<PendingTextureOp> rem;
            for (size_t r = oi; r < ops.size(); ++r) {
                if (!ops[r].destroy) rem.push_back(std::move(ops[r]));
            }
            OverlayRuntime::instance().requeue_pending_textures(std::move(rem));
            break;
        }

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
        g_dx12.queue->ExecuteCommandLists(1, lists);

        UINT64 up_fv = 0;
        const bool completed = wait_for_gpu_idle(&up_fv);
        g_dx12.upload_fence_value = up_fv;
        if (!completed) {
            // Defer release until GPU finishes or device teardown; requeue this and remaining ops.
            g_dx12.pending_releases.push_back(PendingRelease{upload_buf, up_fv});
            g_dx12.pending_releases.push_back(PendingRelease{tex, up_fv});
            if (!replacing) g_dx12.srv_pool.free_index(srv_idx);
            std::vector<PendingTextureOp> rem;
            for (size_t r = oi; r < ops.size(); ++r) {
                if (!ops[r].destroy) rem.push_back(std::move(ops[r]));
            }
            OverlayRuntime::instance().requeue_pending_textures(std::move(rem));
            break;
        }
        upload_buf->Release();

        if (replacing) {
            safe_release(it->second.resource);
        }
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
    if (w == 0 || h == 0 || !is_supported_dx12_shot_format(bb_desc.Format)) {
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return;
    }
    if (!wait_for_fence_value(g_dx12.upload_fence_value) || !wait_for_gpu_idle()) {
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

    if (FAILED(g_dx12.upload_alloc->Reset()) || FAILED(g_dx12.cmd_list->Reset(g_dx12.upload_alloc, nullptr))) {
        rb->Release();
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return;
    }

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
    g_dx12.queue->ExecuteCommandLists(1, lists);

    UINT64 rb_fv = 0;
    const bool completed = wait_for_gpu_idle(&rb_fv);
    g_dx12.upload_fence_value = rb_fv;
    if (!completed) {
        g_dx12.pending_releases.push_back(PendingRelease{rb, rb_fv});
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return;
    }

    std::vector<uint8_t> rgba(static_cast<size_t>(w) * static_cast<size_t>(h) * 4u);
    void* mapped = nullptr;
    D3D12_RANGE read_range{0, static_cast<SIZE_T>(total_bytes)};
    bool ok = false;
    if (SUCCEEDED(rb->Map(0, &read_range, &mapped))) {
        const auto* src = static_cast<const uint8_t*>(mapped);
        const bool is_bgra = (bb_desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM || bb_desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB);
        const bool is_r10  = (bb_desc.Format == DXGI_FORMAT_R10G10B10A2_UNORM);
        const bool is_fp16 = (bb_desc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT);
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
            } else if (is_fp16) {
                for (uint32_t x = 0; x < w; ++x) {
                    uint16_t px[4]{};
                    std::memcpy(px, row + static_cast<size_t>(x) * 8u, 8);
                    out_row[x * 4 + 0] = half_to_srgb8(px[0]);
                    out_row[x * 4 + 1] = half_to_srgb8(px[1]);
                    out_row[x * 4 + 2] = half_to_srgb8(px[2]);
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
            if (sit->second && queue_device_identity(sit->second) == dev_id) {
                chosen_queue = sit->second;
            } else {
                if (sit->second) sit->second->Release();
                g_dx12.swapchain_queues.erase(sit);
            }
        }
        if (!chosen_queue) {
            if (auto dit = g_dx12.direct_queues.find(dev_id); dit != g_dx12.direct_queues.end()) {
                if (dit->second && queue_device_identity(dit->second) == dev_id) {
                    chosen_queue = dit->second;
                } else {
                    if (dit->second) dit->second->Release();
                    g_dx12.direct_queues.erase(dit);
                }
            }
        }
        if (chosen_queue) chosen_queue->AddRef();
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
            chosen_queue->Release();
            dev->Release();
            sc3->Release();
            return true;
        }
        const bool lost = (g_dx12.device != dev);
        teardown_device_locked(lost ? Teardown::DeviceLost : Teardown::Reset);
    }

    // Transfers chosen_queue's AddRef taken under queue_mutex above.
    g_dx12.swapchain = sc3;
    g_dx12.swapchain_id = sc_id;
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
        teardown_device_locked();
        return false;
    }

    D3D12_DESCRIPTOR_HEAP_DESC srv_desc{};
    srv_desc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
    srv_desc.NumDescriptors = kSrvHeapCapacity;
    srv_desc.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
    if (FAILED(dev->CreateDescriptorHeap(&srv_desc, IID_PPV_ARGS(&g_dx12.srv_heap)))) {
        teardown_device_locked();
        return false;
    }
    g_dx12.srv_pool.init(dev, g_dx12.srv_heap, kSrvHeapCapacity);

    g_dx12.frames.resize(g_dx12.buffer_count);
    for (UINT i = 0; i < g_dx12.buffer_count; ++i) {
        if (FAILED(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&g_dx12.frames[i].allocator)))) {
            teardown_device_locked();
            return false;
        }
    }
    if (FAILED(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&g_dx12.upload_alloc)))) {
        teardown_device_locked();
        return false;
    }
    if (FAILED(dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, g_dx12.frames[0].allocator, nullptr, IID_PPV_ARGS(&g_dx12.cmd_list)))) {
        teardown_device_locked();
        return false;
    }
    g_dx12.cmd_list->Close();

    if (FAILED(dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&g_dx12.fence)))) {
        teardown_device_locked();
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
        teardown_device_locked();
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

    RenderLock lock;
    if (g_dx12_stopping.load(std::memory_order_acquire) || g_dx12.replacements_in_flight) return;
    if (!g_dx12.failed && try_init_for_swapchain_locked(sc)) {
        drain_pending_releases_locked(false);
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
                    if (wait_for_fence_value(slot.fence_value) &&
                        SUCCEEDED(slot.allocator->Reset()) &&
                        SUCCEEDED(g_dx12.cmd_list->Reset(slot.allocator, nullptr))) {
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

                        ImGui_ImplDX12_RenderDrawData(draw_data, g_dx12.cmd_list);

                        b.Transition.StateBefore = D3D12_RESOURCE_STATE_RENDER_TARGET;
                        b.Transition.StateAfter = D3D12_RESOURCE_STATE_PRESENT;
                        g_dx12.cmd_list->ResourceBarrier(1, &b);
                        g_dx12.cmd_list->Close();

                        ID3D12CommandList* lists[] = {g_dx12.cmd_list};
                        g_dx12.queue->ExecuteCommandLists(1, lists);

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
        if (!g_in_overlay_present && !g_in_overlay_exec) {
            g_in_overlay_present = true;
            entered = true;
        }
    }
    ~PresentReentryGuard() noexcept {
        if (entered) g_in_overlay_present = false;
    }
};

HRESULT STDMETHODCALLTYPE hook_present(IDXGISwapChain* sc, UINT sync, UINT flags) {
    InflightGuard inflight;
    PresentReentryGuard guard;
    if (guard.entered) {
        ::nativemods::trace::record_present_frame(1);
    }
    if (guard.entered && !g_dx12_stopping.load(std::memory_order_acquire)) {
        render_on_present(sc, flags);
    }
    const HRESULT hr = g_dx12.orig_present.load()(sc, sync, flags);
    if (guard.entered && (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)) {
        RenderLock lock;
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            teardown_device_locked(Teardown::DeviceLost);
        }
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE hook_present1(IDXGISwapChain1* sc, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* params) {
    InflightGuard inflight;
    PresentReentryGuard guard;
    if (guard.entered) {
        ::nativemods::trace::record_present_frame(1);
    }
    if (guard.entered && !g_dx12_stopping.load(std::memory_order_acquire)) {
        render_on_present(sc, flags);
    }
    const HRESULT hr = g_dx12.orig_present1.load()(sc, sync, flags, params);
    if (guard.entered && (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)) {
        RenderLock lock;
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            teardown_device_locked(Teardown::DeviceLost);
        }
    }
    return hr;
}

HRESULT STDMETHODCALLTYPE hook_resize_buffers(IDXGISwapChain* sc, UINT count, UINT w, UINT h, DXGI_FORMAT fmt, UINT flags) {
    InflightGuard inflight;
    if (g_in_overlay_exec) return g_dx12.orig_resize.load()(sc, count, w, h, fmt, flags);
    {
        RenderLock lock;
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            wait_for_gpu_idle();
            release_backbuffers_locked();
        }
    }
    const HRESULT hr = g_dx12.orig_resize.load()(sc, count, w, h, fmt, flags);
    if (SUCCEEDED(hr)) {
        RenderLock lock;
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            DXGI_SWAP_CHAIN_DESC1 desc{};
            if (SUCCEEDED(g_dx12.swapchain->GetDesc1(&desc)) &&
                (desc.BufferCount != g_dx12.buffer_count || desc.Format != g_dx12.format)) {
                teardown_device_locked();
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
    InflightGuard inflight;
    if (g_in_overlay_exec) return g_dx12.orig_resize1.load()(sc, count, w, h, fmt, flags, node_mask, present_queues);
    {
        RenderLock lock;
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            wait_for_gpu_idle();
            release_backbuffers_locked();
        }
    }
    const HRESULT hr = g_dx12.orig_resize1.load()(sc, count, w, h, fmt, flags, node_mask, present_queues);
    if (SUCCEEDED(hr)) {
        RenderLock lock;
        DXGI_SWAP_CHAIN_DESC1 desc{};
        const bool have_desc = sc && SUCCEEDED(sc->GetDesc1(&desc));
        bool queue_changed = false;
        if (present_queues != nullptr && have_desc && !g_dx12.replacements_in_flight) {
            const UINT n = (count > 0) ? count : desc.BufferCount;
            const uintptr_t sc_id = com_identity(sc);
            ID3D12CommandQueue* first_q = nullptr;
            bool multi_queue = false;
            for (UINT i = 0; i < n; ++i) {
                if (!present_queues[i]) continue;
                ID3D12CommandQueue* q = nullptr;
                if (SUCCEEDED(present_queues[i]->QueryInterface(IID_PPV_ARGS(&q))) && q) {
                    if (!first_q) {
                        first_q = q;
                    } else {
                        if (com_identity(first_q) != com_identity(q)) multi_queue = true;
                        q->Release();
                    }
                }
            }
            {
                std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
                if (!g_dx12_stopping.load(std::memory_order_acquire)) {
                    if (first_q && !multi_queue) {
                        store_queue_ref(g_dx12.swapchain_queues, sc_id, first_q);
                    } else if (multi_queue) {
                        if (auto sit = g_dx12.swapchain_queues.find(sc_id); sit != g_dx12.swapchain_queues.end()) {
                            if (sit->second) sit->second->Release();
                            g_dx12.swapchain_queues.erase(sit);
                        }
                    }
                }
            }
            if (g_dx12.initialized && g_dx12.swapchain == sc) {
                queue_changed = multi_queue || (first_q != nullptr && com_identity(first_q) != com_identity(g_dx12.queue));
            }
            safe_release(first_q);
        }
        if (g_dx12.initialized && g_dx12.swapchain == sc) {
            if (queue_changed || (have_desc && (desc.BufferCount != g_dx12.buffer_count || desc.Format != g_dx12.format))) {
                teardown_device_locked();
            } else {
                create_backbuffers_locked();
            }
        }
    }
    return hr;
}

void STDMETHODCALLTYPE hook_execute_command_lists(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists) {
    InflightGuard inflight;
    if (!g_in_overlay_exec && queue != nullptr) {
        OverlayExecScope scope;
        record_direct_queue(queue);
    }
    g_dx12.orig_exec.load()(queue, count, lists);
}

void STDMETHODCALLTYPE hook_execute_command_lists_alt(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists) {
    InflightGuard inflight;
    if (!g_in_overlay_exec && queue != nullptr) {
        OverlayExecScope scope;
        record_direct_queue(queue);
    }
    g_dx12.orig_exec_alt.load()(queue, count, lists);
}

HRESULT STDMETHODCALLTYPE hook_create_swapchain_for_hwnd(
    IDXGIFactory2* factory,
    IUnknown* device_or_queue,
    HWND hwnd,
    const DXGI_SWAP_CHAIN_DESC1* desc,
    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs_desc,
    IDXGIOutput* restrict_out,
    IDXGISwapChain1** out_sc) {
    InflightGuard inflight;
    const auto create = g_dx12.orig_create_sc_hwnd.load();
    if (g_in_overlay_exec || !hwnd || g_dx12_stopping.load(std::memory_order_acquire)) {
        return create(factory, device_or_queue, hwnd, desc, fs_desc, restrict_out, out_sc);
    }

    OverlayExecScope scope;
    bool replacing = false;
    {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        // DXGI permits only one flip-model swapchain per HWND. Waiting until the next Present
        // leaves the old buffers alive during creation. Do not let a racing Present reacquire them.
        if (g_dx12.hwnd == hwnd && (g_dx12.swapchain || g_dx12.device)) {
            g_dx12.replacing_hwnd = hwnd;
            teardown_device_locked(Teardown::ReplaceWindowSwapchain);
            OverlayRuntime::instance().set_backend_info(NM_OVERLAY_BACKEND_DX12, 0, false, false);
        }
        replacing = g_dx12.replacing_hwnd == hwnd;
        if (replacing) ++g_dx12.replacements_in_flight;
    }

    const HRESULT hr = create(factory, device_or_queue, hwnd, desc, fs_desc, restrict_out, out_sc);
    if (SUCCEEDED(hr) && device_or_queue && out_sc && *out_sc && !g_dx12_stopping.load(std::memory_order_acquire)) {
        ID3D12CommandQueue* q = nullptr;
        if (SUCCEEDED(device_or_queue->QueryInterface(IID_PPV_ARGS(&q))) && q) {
            record_direct_queue(q, com_identity(*out_sc));
            q->Release();
        }
    }
    if (replacing) {
        std::lock_guard<std::mutex> lock(g_dx12.mutex);
        if (--g_dx12.replacements_in_flight == 0) {
            g_dx12.replacing_hwnd = nullptr;
            std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
            g_dx12.retiring_device_id = 0;
        }
    }
    return hr;
}

void remove_all_hooks_locked(HookEngine* hooks) {
    if (!hooks) return;
    auto rm = [hooks](nm_hook_handle_t& h) {
        if (h != NM_HOOK_INVALID) {
            hooks->remove(h);
            h = NM_HOOK_INVALID;
        }
    };
    rm(g_dx12.h_present);
    rm(g_dx12.h_present1);
    rm(g_dx12.h_resize);
    rm(g_dx12.h_resize1);
    rm(g_dx12.h_exec);
    rm(g_dx12.h_exec_alt);
    rm(g_dx12.h_create_sc_hwnd);
}

template <typename FnPtr>
bool install_com_hook(
    HookEngine* hooks,
    void** vtable,
    uint32_t slot,
    void* detour,
    HookOriginal<FnPtr>& out_orig,
    nm_hook_handle_t& out_handle,
    const char* label) {
    if (!hooks || !vtable || !vtable[slot]) return false;
    const auto addr = reinterpret_cast<uint64_t>(vtable[slot]);
    // The detours call out_orig unchecked on the game's render thread, which can enter them as soon as the hook is
    // linked: the engine release-stores the original into out_orig before that, and the detours acquire-load it.
    nm_status_t st = hooks->install_inline(
        addr, nullptr, detour, out_orig.slot(), &out_handle, nullptr, HookEngine::ContinuationLifetime::UntilUnload);
    if (st == NM_OK && out_orig.load() != nullptr) {
        logger_logf("INFO", "[OVERLAY] DX12 inline hook '%s' installed at 0x%llX", label, static_cast<unsigned long long>(addr));
        return true;
    }
    // Fallback to vtable slot patch when a Windows COM wrapper stub is <14 bytes.
    st = hooks->install_vtable(
        vtable, slot, detour, out_orig.slot(), &out_handle, HookEngine::ContinuationLifetime::UntilUnload);
    if (st == NM_OK && out_orig.load() != nullptr) {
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
    RenderLock lock;
    if (g_dx12.hooks_installed) return true;
    if (OverlayRuntime::instance().should_stop_hook_thread()) return false;
    g_dx12_stopping.store(false, std::memory_order_release);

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
                if (!ok) {
                    remove_all_hooks_locked(hooks);
                    g_dx12.hooks = nullptr;
                    g_dx12.exec_addr = 0;
                }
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
    g_dx12_stopping.store(true, std::memory_order_release);
    // Remove hooks first while letting in-flight detours finish before releasing resources.
    {
        RenderLock lock;
        remove_all_hooks_locked(hooks);
    }
    for (int i = 0; i < 200 && g_dx12_inflight.load(std::memory_order_acquire) > 0; ++i) {
        Sleep(1);
    }
    if (g_dx12_inflight.load(std::memory_order_acquire) > 0) {
        // A detour is still executing inside orig_present/orig_resize; pin this DLL so dynamic
        // FreeLibrary cannot unmap its return address (AUD-N007).
        HMODULE pinned = nullptr;
        (void)GetModuleHandleExA(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCSTR>(&hook_present),
            &pinned);
    }
    RenderLock lock;
    teardown_device_locked();
    g_dx12.hooks = nullptr;
    g_dx12.hooks_installed = false;
    g_dx12.failed = false;
    g_dx12.exec_alt_tried = false;
    g_dx12.logged_waiting_queue = false;
    g_dx12.exec_addr = 0;
    {
        std::lock_guard<std::mutex> ql(g_dx12.queue_mutex);
        clear_queue_map(g_dx12.direct_queues);
        clear_queue_map(g_dx12.swapchain_queues);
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
