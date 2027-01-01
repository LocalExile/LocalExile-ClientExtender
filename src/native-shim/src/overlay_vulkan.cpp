#include "overlay_vulkan.hpp"

#include "extreme_trace.hpp"
#include "overlay_dx12.hpp"
#include "overlay_runtime.hpp"
#include "shim_logger.hpp"

#if defined(_WIN32)

#  define WIN32_LEAN_AND_MEAN
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  define VK_USE_PLATFORM_WIN32_KHR
#  ifndef VK_NO_PROTOTYPES
#    define VK_NO_PROTOTYPES
#  endif
#  ifndef IMGUI_IMPL_VULKAN_NO_PROTOTYPES
#    define IMGUI_IMPL_VULKAN_NO_PROTOTYPES
#  endif
#  include <windows.h>
#  include <vulkan/vulkan.h>

#  include "imgui.h"
#  include "backends/imgui_impl_vulkan.h"

#  include <algorithm>
#  include <atomic>
#  include <cmath>
#  include <cstring>
#  include <mutex>
#  include <string>
#  include <type_traits>
#  include <unordered_map>
#  include <vector>

namespace nativemods::overlay {

namespace {

constexpr uint32_t kVkSlots = 3;

struct VkFrameSlot {
    VkCommandPool   pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkFence         fence = VK_NULL_HANDLE;
    bool            submitted = false;
    bool            fence_signaled = true;
};

struct VkPendingBuffer {
    VkBuffer       buf = VK_NULL_HANDLE;
    VkDeviceMemory mem = VK_NULL_HANDLE;
    VkFence        fence = VK_NULL_HANDLE;
    VkCommandPool  pool = VK_NULL_HANDLE;
    VkImage        img = VK_NULL_HANDLE;
    VkDeviceMemory img_mem = VK_NULL_HANDLE;
};

struct VkDeviceDispatch {
    PFN_vkGetDeviceProcAddr     gdpa = nullptr;
    PFN_vkDestroyDevice         destroy_device = nullptr;
    PFN_vkGetDeviceQueue        get_queue = nullptr;
    PFN_vkGetDeviceQueue2       get_queue2 = nullptr;
    PFN_vkCreateSwapchainKHR    create_swapchain = nullptr;
    PFN_vkDestroySwapchainKHR   destroy_swapchain = nullptr;
    PFN_vkQueuePresentKHR       queue_present = nullptr;
};

struct PatchedExport {
    HMODULE   module = nullptr;
    uint32_t* slot = nullptr;
    uint32_t  orig_rva = 0;
    void*     stub = nullptr;
};

struct PatchedIat {
    HMODULE module = nullptr;
    void**  slot = nullptr;
    void*   orig = nullptr;
};

struct VkUserTexture {
    VkImage         image = VK_NULL_HANDLE;
    VkDeviceMemory  memory = VK_NULL_HANDLE;
    VkImageView     view = VK_NULL_HANDLE;
    VkDescriptorSet desc_set = VK_NULL_HANDLE;
    uint32_t        width = 0;
    uint32_t        height = 0;
};

// Dynamic Vulkan device/instance entry points resolved through the real unpatched resolver.
struct VkProcs {
    PFN_vkGetInstanceProcAddr                    gipa = nullptr;
    PFN_vkGetDeviceProcAddr                      gdpa = nullptr;
    PFN_vkGetPhysicalDeviceMemoryProperties      get_mem_props = nullptr;
    PFN_vkGetPhysicalDeviceQueueFamilyProperties get_qfam_props = nullptr;
    PFN_vkGetSwapchainImagesKHR                  get_swapchain_images = nullptr;
    PFN_vkCreateImageView                        create_image_view = nullptr;
    PFN_vkDestroyImageView                       destroy_image_view = nullptr;
    PFN_vkCreateRenderPass                       create_render_pass = nullptr;
    PFN_vkDestroyRenderPass                      destroy_render_pass = nullptr;
    PFN_vkCreateFramebuffer                      create_framebuffer = nullptr;
    PFN_vkDestroyFramebuffer                     destroy_framebuffer = nullptr;
    PFN_vkCreateCommandPool                      create_cmd_pool = nullptr;
    PFN_vkDestroyCommandPool                     destroy_cmd_pool = nullptr;
    PFN_vkResetCommandPool                       reset_cmd_pool = nullptr;
    PFN_vkAllocateCommandBuffers                 alloc_cmd_bufs = nullptr;
    PFN_vkBeginCommandBuffer                     begin_cmd_buf = nullptr;
    PFN_vkEndCommandBuffer                       end_cmd_buf = nullptr;
    PFN_vkCmdBeginRenderPass                     cmd_begin_rp = nullptr;
    PFN_vkCmdEndRenderPass                       cmd_end_rp = nullptr;
    PFN_vkCmdPipelineBarrier                     cmd_barrier = nullptr;
    PFN_vkCmdCopyBufferToImage                   cmd_copy_buf_to_img = nullptr;
    PFN_vkCmdCopyImageToBuffer                   cmd_copy_img_to_buf = nullptr;
    PFN_vkCreateFence                            create_fence = nullptr;
    PFN_vkDestroyFence                           destroy_fence = nullptr;
    PFN_vkWaitForFences                          wait_fences = nullptr;
    PFN_vkResetFences                            reset_fences = nullptr;
    PFN_vkCreateSemaphore                        create_semaphore = nullptr;
    PFN_vkDestroySemaphore                       destroy_semaphore = nullptr;
    PFN_vkQueueSubmit                            queue_submit = nullptr;
    PFN_vkQueueWaitIdle                          queue_wait_idle = nullptr;
    PFN_vkDeviceWaitIdle                         device_wait_idle = nullptr;
    PFN_vkCreateBuffer                           create_buffer = nullptr;
    PFN_vkDestroyBuffer                          destroy_buffer = nullptr;
    PFN_vkGetBufferMemoryRequirements            get_buf_mem_req = nullptr;
    PFN_vkCreateImage                            create_image = nullptr;
    PFN_vkDestroyImage                           destroy_image = nullptr;
    PFN_vkGetImageMemoryRequirements             get_img_mem_req = nullptr;
    PFN_vkAllocateMemory                         alloc_mem = nullptr;
    PFN_vkFreeMemory                             free_mem = nullptr;
    PFN_vkBindBufferMemory                       bind_buf_mem = nullptr;
    PFN_vkBindImageMemory                        bind_img_mem = nullptr;
    PFN_vkMapMemory                              map_mem = nullptr;
    PFN_vkUnmapMemory                            unmap_mem = nullptr;
};

struct VkOverlayState {
    std::mutex mutex;
    bool exports_patched = false;
    bool winevulkan_exports_patched = false;
    bool exe_iat_patched = false;
    bool streamline_iat_patched = false;
    bool initialized = false;
    bool failed = false;
    bool imgui_vk_inited = false;
    bool logged_unknown_queue = false;
    bool logged_init_wait = false;

    // Tracked game Vulkan handles
    VkInstance       instance = VK_NULL_HANDLE;
    uint32_t         api_version = VK_API_VERSION_1_1;
    VkPhysicalDevice phys_dev = VK_NULL_HANDLE;
    VkDevice         device = VK_NULL_HANDLE;
    VkSwapchainKHR   swapchain = VK_NULL_HANDLE;
    VkFormat         format = VK_FORMAT_UNDEFINED;
    VkExtent2D       extent{0, 0};
    uint32_t         min_image_count = 2;
    VkImageUsageFlags swapchain_usage = 0;
    HWND             hwnd = nullptr;
    uint32_t         queue_family = 0;

    std::unordered_map<uint64_t, uint32_t> queue_families;
    std::unordered_map<uint64_t, HWND>     surface_hwnds;
    std::unordered_map<uint64_t, VkDevice> swapchain_devices;
    std::unordered_map<uint64_t, VkPhysicalDevice> device_phys;

    std::mutex dispatch_mutex;
    std::unordered_map<uint64_t, VkDeviceDispatch> device_dispatch;
    std::unordered_map<uint64_t, VkDevice>         queue_devices;
    std::vector<PatchedExport>                     patched_exports;
    std::vector<PatchedIat>                        patched_iat;

    // Real original pointers captured when game resolves functions
    std::atomic<void*> real_gipa{nullptr};
    std::atomic<void*> real_gdpa{nullptr};
    std::atomic<void*> real_create_instance{nullptr};
    std::atomic<void*> real_create_device{nullptr};
    std::atomic<void*> real_destroy_device{nullptr};
    std::atomic<void*> real_get_device_queue{nullptr};
    std::atomic<void*> real_get_device_queue2{nullptr};
    std::atomic<void*> real_create_win32_surface{nullptr};
    std::atomic<void*> real_destroy_surface{nullptr};
    std::atomic<void*> real_surface_caps{nullptr};
    std::atomic<void*> real_create_swapchain{nullptr};
    std::atomic<void*> real_destroy_swapchain{nullptr};
    std::atomic<void*> real_queue_present{nullptr};

    VkProcs procs{};

    // Overlay GPU objects
    VkRenderPass               render_pass = VK_NULL_HANDLE;
    std::vector<VkImage>       swap_images;
    std::vector<VkImageView>   swap_views;
    std::vector<VkFramebuffer> framebuffers;
    std::vector<VkSemaphore>   image_done_sems;
    std::vector<VkSemaphore>   image_copy_sems;
    std::vector<VkFence>       image_in_flight_fences;
    VkFrameSlot                slots[kVkSlots]{};
    uint32_t                   slot_cursor = 0;
    VkCommandPool              upload_pool = VK_NULL_HANDLE;
    VkCommandBuffer            upload_cmd = VK_NULL_HANDLE;
    VkFence                    upload_fence = VK_NULL_HANDLE;
    std::vector<VkPendingBuffer> pending_buffers;
    std::unordered_map<uint32_t, VkUserTexture> textures;

    LARGE_INTEGER qpc_freq{};
    LARGE_INTEGER last_qpc{};
};

VkOverlayState g_vk;
std::mutex            g_vk_lifecycle_mutex;
std::atomic<bool>     g_vk_shutting_down{false};
std::atomic<bool>     g_vk_active{false};
std::atomic<bool>     g_vk_stopping{false};
std::atomic<uint32_t> g_vk_present_inflight{0};
std::atomic<bool>     g_vk_wrappers_handed_out{false};
std::once_flag        g_vk_pin_once;

constexpr size_t kMaxTrackedStubs = 64;
std::atomic<uintptr_t> g_vk_stubs[kMaxTrackedStubs]{};
std::atomic<size_t>    g_vk_stub_count{0};

std::atomic<bool> g_vk_logged_gipa{false};
std::atomic<bool> g_vk_logged_create_inst{false};
std::atomic<bool> g_vk_logged_create_dev{false};
std::atomic<bool> g_vk_logged_queue{false};
std::atomic<bool> g_vk_logged_surface{false};
std::atomic<bool> g_vk_logged_swapchain{false};
std::atomic<bool> g_vk_logged_present{false};

void track_stub_address(uintptr_t stub) noexcept {
    const size_t idx = g_vk_stub_count.fetch_add(1, std::memory_order_acq_rel);
    if (idx < kMaxTrackedStubs) {
        g_vk_stubs[idx].store(stub, std::memory_order_release);
    }
}

bool is_tracked_stub(const void* addr) noexcept {
    if (!addr) return false;
    const auto p = reinterpret_cast<uintptr_t>(addr);
    const size_t count = std::min(g_vk_stub_count.load(std::memory_order_acquire), kMaxTrackedStubs);
    for (size_t i = 0; i < count; ++i) {
        const uintptr_t s = g_vk_stubs[i].load(std::memory_order_acquire);
        if (s != 0 && p >= s && p < s + 16u) {
            return true;
        }
    }
    return false;
}

struct MainHwndSearch {
    DWORD pid = 0;
    HWND  best = nullptr;
    int   best_area = 0;
};

BOOL CALLBACK enum_process_windows_cb(HWND hwnd, LPARAM lparam) {
    auto* ctx = reinterpret_cast<MainHwndSearch*>(lparam);
    DWORD wpid = 0;
    GetWindowThreadProcessId(hwnd, &wpid);
    if (wpid != ctx->pid || !IsWindowVisible(hwnd)) return TRUE;
    if (GetWindow(hwnd, GW_OWNER) != nullptr) return TRUE;
    RECT r{};
    if (!GetClientRect(hwnd, &r)) return TRUE;
    const int w = r.right - r.left;
    const int h = r.bottom - r.top;
    if (w >= 64 && h >= 64 && w * h > ctx->best_area) {
        ctx->best_area = w * h;
        ctx->best = hwnd;
    }
    return TRUE;
}

HWND find_process_main_hwnd() noexcept {
    MainHwndSearch ctx{};
    ctx.pid = GetCurrentProcessId();
    EnumWindows(enum_process_windows_cb, reinterpret_cast<LPARAM>(&ctx));
    return ctx.best;
}

void store_real_if_null(std::atomic<void*>& slot, void* candidate) noexcept {
    if (!candidate || is_tracked_stub(candidate)) return;
    void* expected = nullptr;
    slot.compare_exchange_strong(expected, candidate, std::memory_order_acq_rel, std::memory_order_acquire);
}

void pin_self_module_once() noexcept {
    g_vk_wrappers_handed_out.store(true, std::memory_order_release);
    std::call_once(g_vk_pin_once, []() {
        HMODULE self = nullptr;
        GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(&pin_self_module_once),
            &self);
    });
}

uint8_t vk_half_to_srgb8(uint16_t h) noexcept {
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

uint32_t vk_shot_bpp(VkFormat fmt) noexcept {
    switch (fmt) {
        case VK_FORMAT_R8G8B8A8_UNORM:
        case VK_FORMAT_R8G8B8A8_SRGB:
        case VK_FORMAT_B8G8R8A8_UNORM:
        case VK_FORMAT_B8G8R8A8_SRGB:
        case VK_FORMAT_A2B10G10R10_UNORM_PACK32:
        case VK_FORMAT_A2R10G10B10_UNORM_PACK32:
            return 4u;
        case VK_FORMAT_R16G16B16A16_SFLOAT:
            return 8u;
        default:
            return 0u;
    }
}

uint64_t handle_key(const void* h) noexcept {
    return static_cast<uint64_t>(reinterpret_cast<uintptr_t>(h));
}

template <typename T>
uint64_t nd_handle_key(T h) noexcept {
    if constexpr (std::is_pointer_v<T>) {
        return static_cast<uint64_t>(reinterpret_cast<uintptr_t>(h));
    } else {
        return static_cast<uint64_t>(h);
    }
}

PFN_vkVoidFunction VKAPI_CALL imgui_vk_loader(const char* name, void*) {
    if (!name) return nullptr;
    if (g_vk.procs.gdpa && g_vk.device != VK_NULL_HANDLE) {
        if (PFN_vkVoidFunction fn = g_vk.procs.gdpa(g_vk.device, name)) {
            return fn;
        }
    }
    if (g_vk.procs.gipa) {
        return g_vk.procs.gipa(g_vk.instance, name);
    }
    return nullptr;
}

template <typename Fn>
bool load_dev_proc(Fn& dst, const char* name) {
    dst = reinterpret_cast<Fn>(g_vk.procs.gdpa ? g_vk.procs.gdpa(g_vk.device, name) : nullptr);
    if (!dst && g_vk.procs.gipa) {
        dst = reinterpret_cast<Fn>(g_vk.procs.gipa(g_vk.instance, name));
    }
    return dst != nullptr;
}

bool resolve_procs_locked() {
    auto& p = g_vk.procs;
    p = VkProcs{};
    p.gipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(g_vk.real_gipa.load(std::memory_order_acquire));
    p.gdpa = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto it = g_vk.device_dispatch.find(handle_key(g_vk.device));
        if (it != g_vk.device_dispatch.end()) p.gdpa = it->second.gdpa;
    }
    if (!p.gdpa) {
        p.gdpa = reinterpret_cast<PFN_vkGetDeviceProcAddr>(g_vk.real_gdpa.load(std::memory_order_acquire));
    }
    if (!p.gipa || !g_vk.instance || !g_vk.device) return false;
    if (!p.gdpa) {
        p.gdpa = reinterpret_cast<PFN_vkGetDeviceProcAddr>(p.gipa(g_vk.instance, "vkGetDeviceProcAddr"));
    }
    p.get_mem_props = reinterpret_cast<PFN_vkGetPhysicalDeviceMemoryProperties>(
        p.gipa(g_vk.instance, "vkGetPhysicalDeviceMemoryProperties"));
    p.get_qfam_props = reinterpret_cast<PFN_vkGetPhysicalDeviceQueueFamilyProperties>(
        p.gipa(g_vk.instance, "vkGetPhysicalDeviceQueueFamilyProperties"));
    if (!p.gdpa || !p.get_mem_props || !p.get_qfam_props) return false;

    return load_dev_proc(p.get_swapchain_images, "vkGetSwapchainImagesKHR") &&
           load_dev_proc(p.create_image_view, "vkCreateImageView") &&
           load_dev_proc(p.destroy_image_view, "vkDestroyImageView") &&
           load_dev_proc(p.create_render_pass, "vkCreateRenderPass") &&
           load_dev_proc(p.destroy_render_pass, "vkDestroyRenderPass") &&
           load_dev_proc(p.create_framebuffer, "vkCreateFramebuffer") &&
           load_dev_proc(p.destroy_framebuffer, "vkDestroyFramebuffer") &&
           load_dev_proc(p.create_cmd_pool, "vkCreateCommandPool") &&
           load_dev_proc(p.destroy_cmd_pool, "vkDestroyCommandPool") &&
           load_dev_proc(p.reset_cmd_pool, "vkResetCommandPool") &&
           load_dev_proc(p.alloc_cmd_bufs, "vkAllocateCommandBuffers") &&
           load_dev_proc(p.begin_cmd_buf, "vkBeginCommandBuffer") &&
           load_dev_proc(p.end_cmd_buf, "vkEndCommandBuffer") &&
           load_dev_proc(p.cmd_begin_rp, "vkCmdBeginRenderPass") &&
           load_dev_proc(p.cmd_end_rp, "vkCmdEndRenderPass") &&
           load_dev_proc(p.cmd_barrier, "vkCmdPipelineBarrier") &&
           load_dev_proc(p.cmd_copy_buf_to_img, "vkCmdCopyBufferToImage") &&
           load_dev_proc(p.cmd_copy_img_to_buf, "vkCmdCopyImageToBuffer") &&
           load_dev_proc(p.create_fence, "vkCreateFence") &&
           load_dev_proc(p.destroy_fence, "vkDestroyFence") &&
           load_dev_proc(p.wait_fences, "vkWaitForFences") &&
           load_dev_proc(p.reset_fences, "vkResetFences") &&
           load_dev_proc(p.create_semaphore, "vkCreateSemaphore") &&
           load_dev_proc(p.destroy_semaphore, "vkDestroySemaphore") &&
           load_dev_proc(p.queue_submit, "vkQueueSubmit") &&
           load_dev_proc(p.queue_wait_idle, "vkQueueWaitIdle") &&
           load_dev_proc(p.device_wait_idle, "vkDeviceWaitIdle") &&
           load_dev_proc(p.create_buffer, "vkCreateBuffer") &&
           load_dev_proc(p.destroy_buffer, "vkDestroyBuffer") &&
           load_dev_proc(p.get_buf_mem_req, "vkGetBufferMemoryRequirements") &&
           load_dev_proc(p.create_image, "vkCreateImage") &&
           load_dev_proc(p.destroy_image, "vkDestroyImage") &&
           load_dev_proc(p.get_img_mem_req, "vkGetImageMemoryRequirements") &&
           load_dev_proc(p.alloc_mem, "vkAllocateMemory") &&
           load_dev_proc(p.free_mem, "vkFreeMemory") &&
           load_dev_proc(p.bind_buf_mem, "vkBindBufferMemory") &&
           load_dev_proc(p.bind_img_mem, "vkBindImageMemory") &&
           load_dev_proc(p.map_mem, "vkMapMemory") &&
           load_dev_proc(p.unmap_mem, "vkUnmapMemory");
}

uint32_t find_memory_type(uint32_t type_bits, VkMemoryPropertyFlags props) {
    VkPhysicalDeviceMemoryProperties mp{};
    g_vk.procs.get_mem_props(g_vk.phys_dev, &mp);
    for (uint32_t i = 0; i < mp.memoryTypeCount; ++i) {
        if ((type_bits & (1u << i)) != 0 && (mp.memoryTypes[i].propertyFlags & props) == props) {
            return i;
        }
    }
    return UINT32_MAX;
}

void drain_pending_buffers_locked(bool force, bool device_lost) {
    if (g_vk.pending_buffers.empty()) return;
    auto& list = g_vk.pending_buffers;
    size_t write = 0;
    for (size_t i = 0; i < list.size(); ++i) {
        auto& pb = list[i];
        bool ready = force || device_lost;
        if (!ready && g_vk.device && g_vk.procs.wait_fences && pb.fence) {
            ready = (g_vk.procs.wait_fences(g_vk.device, 1, &pb.fence, VK_TRUE, 0) == VK_SUCCESS);
        }
        if (ready) {
            if (!device_lost && g_vk.device) {
                if (pb.buf && g_vk.procs.destroy_buffer) g_vk.procs.destroy_buffer(g_vk.device, pb.buf, nullptr);
                if (pb.mem && g_vk.procs.free_mem) g_vk.procs.free_mem(g_vk.device, pb.mem, nullptr);
                if (pb.img && g_vk.procs.destroy_image) g_vk.procs.destroy_image(g_vk.device, pb.img, nullptr);
                if (pb.img_mem && g_vk.procs.free_mem) g_vk.procs.free_mem(g_vk.device, pb.img_mem, nullptr);
                if (pb.fence && g_vk.procs.destroy_fence) g_vk.procs.destroy_fence(g_vk.device, pb.fence, nullptr);
                if (pb.pool && g_vk.procs.destroy_cmd_pool) g_vk.procs.destroy_cmd_pool(g_vk.device, pb.pool, nullptr);
            }
        } else {
            list[write++] = pb;
        }
    }
    list.resize(write);
}

bool ensure_upload_resources_locked() {
    if (g_vk.upload_pool && g_vk.upload_cmd && g_vk.upload_fence) return true;
    if (!g_vk.device) return false;
    VkCommandPoolCreateInfo upi{};
    upi.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
    upi.flags = VK_COMMAND_POOL_CREATE_TRANSIENT_BIT | VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    upi.queueFamilyIndex = g_vk.queue_family;
    VkCommandBufferAllocateInfo uai{};
    uai.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
    uai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    uai.commandBufferCount = 1;
    VkFenceCreateInfo ufi{};
    ufi.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
    if (g_vk.procs.create_cmd_pool(g_vk.device, &upi, nullptr, &g_vk.upload_pool) != VK_SUCCESS) {
        g_vk.upload_pool = VK_NULL_HANDLE;
        return false;
    }
    uai.commandPool = g_vk.upload_pool;
    if (g_vk.procs.alloc_cmd_bufs(g_vk.device, &uai, &g_vk.upload_cmd) != VK_SUCCESS ||
        g_vk.procs.create_fence(g_vk.device, &ufi, nullptr, &g_vk.upload_fence) != VK_SUCCESS) {
        if (g_vk.upload_fence) g_vk.procs.destroy_fence(g_vk.device, g_vk.upload_fence, nullptr);
        g_vk.procs.destroy_cmd_pool(g_vk.device, g_vk.upload_pool, nullptr);
        g_vk.upload_pool = VK_NULL_HANDLE;
        g_vk.upload_cmd = VK_NULL_HANDLE;
        g_vk.upload_fence = VK_NULL_HANDLE;
        return false;
    }
    return true;
}

void destroy_swapchain_targets_locked(bool device_lost) {
    if (!device_lost && g_vk.device != VK_NULL_HANDLE) {
        if (g_vk.procs.device_wait_idle) g_vk.procs.device_wait_idle(g_vk.device);
        for (VkFramebuffer fb : g_vk.framebuffers) {
            if (fb && g_vk.procs.destroy_framebuffer) g_vk.procs.destroy_framebuffer(g_vk.device, fb, nullptr);
        }
        for (VkImageView iv : g_vk.swap_views) {
            if (iv && g_vk.procs.destroy_image_view) g_vk.procs.destroy_image_view(g_vk.device, iv, nullptr);
        }
        for (VkSemaphore sem : g_vk.image_done_sems) {
            if (sem && g_vk.procs.destroy_semaphore) g_vk.procs.destroy_semaphore(g_vk.device, sem, nullptr);
        }
        for (VkSemaphore sem : g_vk.image_copy_sems) {
            if (sem && g_vk.procs.destroy_semaphore) g_vk.procs.destroy_semaphore(g_vk.device, sem, nullptr);
        }
    }
    g_vk.framebuffers.clear();
    g_vk.swap_views.clear();
    g_vk.swap_images.clear();
    g_vk.image_done_sems.clear();
    g_vk.image_copy_sems.clear();
    g_vk.image_in_flight_fences.clear();
}

void teardown_device_locked(bool device_lost) {
    if (!device_lost && g_vk.device != VK_NULL_HANDLE && g_vk.procs.device_wait_idle) {
        g_vk.procs.device_wait_idle(g_vk.device);
    }
    drain_pending_buffers_locked(true, device_lost);

    const bool had_textures = !g_vk.textures.empty();
    if (!device_lost && g_vk.device != VK_NULL_HANDLE) {
        for (auto& kv : g_vk.textures) {
            if (kv.second.desc_set && g_vk.imgui_vk_inited) ImGui_ImplVulkan_RemoveTexture(kv.second.desc_set);
            if (kv.second.view && g_vk.procs.destroy_image_view) g_vk.procs.destroy_image_view(g_vk.device, kv.second.view, nullptr);
            if (kv.second.image && g_vk.procs.destroy_image) g_vk.procs.destroy_image(g_vk.device, kv.second.image, nullptr);
            if (kv.second.memory && g_vk.procs.free_mem) g_vk.procs.free_mem(g_vk.device, kv.second.memory, nullptr);
        }
    }
    g_vk.textures.clear();
    if (had_textures) {
        OverlayRuntime::instance().notify_textures_invalidated();
    } else {
        OverlayRuntime::instance().set_texture_count(0);
    }

    if (g_vk.imgui_vk_inited) {
        g_vk.imgui_vk_inited = false;
        // Vulkan allows vkDestroy*/vkFree* after VK_ERROR_DEVICE_LOST; always run ImGui backend shutdown to avoid dangling BackendRendererUserData.
        ImGui_ImplVulkan_Shutdown();
    }

    destroy_swapchain_targets_locked(device_lost);

    if (!device_lost && g_vk.device != VK_NULL_HANDLE) {
        if (g_vk.render_pass && g_vk.procs.destroy_render_pass) {
            g_vk.procs.destroy_render_pass(g_vk.device, g_vk.render_pass, nullptr);
        }
        for (auto& s : g_vk.slots) {
            if (s.fence && g_vk.procs.destroy_fence) g_vk.procs.destroy_fence(g_vk.device, s.fence, nullptr);
            if (s.pool && g_vk.procs.destroy_cmd_pool) g_vk.procs.destroy_cmd_pool(g_vk.device, s.pool, nullptr);
        }
        if (g_vk.upload_fence && g_vk.procs.destroy_fence) g_vk.procs.destroy_fence(g_vk.device, g_vk.upload_fence, nullptr);
        if (g_vk.upload_pool && g_vk.procs.destroy_cmd_pool) g_vk.procs.destroy_cmd_pool(g_vk.device, g_vk.upload_pool, nullptr);
    }

    g_vk.render_pass = VK_NULL_HANDLE;
    for (auto& s : g_vk.slots) s = VkFrameSlot{};
    g_vk.slot_cursor = 0;
    g_vk.upload_pool = VK_NULL_HANDLE;
    g_vk.upload_cmd = VK_NULL_HANDLE;
    g_vk.upload_fence = VK_NULL_HANDLE;
    g_vk.initialized = false;
    g_vk_active.store(false, std::memory_order_release);
}

bool create_swapchain_targets_locked() {
    destroy_swapchain_targets_locked(false);
    if (!g_vk.swapchain || !g_vk.render_pass || g_vk.extent.width == 0 || g_vk.extent.height == 0) return false;

    uint32_t count = 0;
    if (g_vk.procs.get_swapchain_images(g_vk.device, g_vk.swapchain, &count, nullptr) != VK_SUCCESS || count == 0) {
        return false;
    }
    g_vk.swap_images.resize(count);
    if (g_vk.procs.get_swapchain_images(g_vk.device, g_vk.swapchain, &count, g_vk.swap_images.data()) != VK_SUCCESS) {
        g_vk.swap_images.clear();
        return false;
    }

    g_vk.swap_views.resize(count, VK_NULL_HANDLE);
    g_vk.framebuffers.resize(count, VK_NULL_HANDLE);
    g_vk.image_done_sems.resize(count, VK_NULL_HANDLE);
    g_vk.image_copy_sems.resize(count, VK_NULL_HANDLE);
    g_vk.image_in_flight_fences.assign(count, VK_NULL_HANDLE);
    for (uint32_t i = 0; i < count; ++i) {
        VkImageViewCreateInfo vi{};
        vi.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        vi.image = g_vk.swap_images[i];
        vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vi.format = g_vk.format;
        vi.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        vi.subresourceRange.levelCount = 1;
        vi.subresourceRange.layerCount = 1;
        if (g_vk.procs.create_image_view(g_vk.device, &vi, nullptr, &g_vk.swap_views[i]) != VK_SUCCESS) {
            destroy_swapchain_targets_locked(false);
            return false;
        }

        VkFramebufferCreateInfo fi{};
        fi.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO;
        fi.renderPass = g_vk.render_pass;
        fi.attachmentCount = 1;
        fi.pAttachments = &g_vk.swap_views[i];
        fi.width = g_vk.extent.width;
        fi.height = g_vk.extent.height;
        fi.layers = 1;
        VkSemaphoreCreateInfo si{};
        si.sType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO;
        if (g_vk.procs.create_framebuffer(g_vk.device, &fi, nullptr, &g_vk.framebuffers[i]) != VK_SUCCESS ||
            g_vk.procs.create_semaphore(g_vk.device, &si, nullptr, &g_vk.image_done_sems[i]) != VK_SUCCESS ||
            g_vk.procs.create_semaphore(g_vk.device, &si, nullptr, &g_vk.image_copy_sems[i]) != VK_SUCCESS) {
            destroy_swapchain_targets_locked(false);
            return false;
        }
    }
    return true;
}

bool ensure_initialized_locked(VkQueue queue) {
    if (g_vk.failed || dx12_is_active()) return false;
    if (!g_vk.instance || !g_vk.phys_dev || !g_vk.device || !g_vk.swapchain || !g_vk.hwnd) {
        if (!g_vk.logged_init_wait) {
            g_vk.logged_init_wait = true;
            logger_logf("WARN",
                        "[OVERLAY] Vulkan init waiting on missing handles: inst=%d phys=%d dev=%d sc=%d hwnd=%d",
                        g_vk.instance ? 1 : 0,
                        g_vk.phys_dev ? 1 : 0,
                        g_vk.device ? 1 : 0,
                        g_vk.swapchain ? 1 : 0,
                        g_vk.hwnd ? 1 : 0);
        }
        return false;
    }
    if (g_vk.extent.width < 16 || g_vk.extent.height < 16) return false;

    auto qit = g_vk.queue_families.find(handle_key(queue));
    if (qit == g_vk.queue_families.end()) {
        if (!g_vk.logged_unknown_queue) {
            g_vk.logged_unknown_queue = true;
            logger_logf("WARN", "[OVERLAY] Vulkan queue 0x%llX not captured via vkGetDeviceQueue; skipping overlay init",
                        static_cast<unsigned long long>(handle_key(queue)));
        }
        return false;
    }

    if (g_vk.initialized) {
        if (qit->second != g_vk.queue_family) return false;
        if (g_vk.framebuffers.empty()) {
            return create_swapchain_targets_locked();
        }
        return true;
    }

    if (!resolve_procs_locked()) return false;

    uint32_t qfam_count = 0;
    g_vk.procs.get_qfam_props(g_vk.phys_dev, &qfam_count, nullptr);
    if (qit->second >= qfam_count) return false;
    std::vector<VkQueueFamilyProperties> qprops(qfam_count);
    g_vk.procs.get_qfam_props(g_vk.phys_dev, &qfam_count, qprops.data());
    if ((qprops[qit->second].queueFlags & VK_QUEUE_GRAPHICS_BIT) == 0) {
        return false; // Present-only or compute/transfer queue cannot execute graphics render passes.
    }
    g_vk.queue_family = qit->second;

    // LOAD_OP_LOAD render pass preserving PRESENT_SRC_KHR before and after overlay draw.
    VkAttachmentDescription att{};
    att.format = g_vk.format;
    att.samples = VK_SAMPLE_COUNT_1_BIT;
    att.loadOp = VK_ATTACHMENT_LOAD_OP_LOAD;
    att.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    att.stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE;
    att.stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE;
    att.initialLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    att.finalLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;

    VkAttachmentReference ref{};
    ref.attachment = 0;
    ref.layout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;

    VkSubpassDescription sub{};
    sub.pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS;
    sub.colorAttachmentCount = 1;
    sub.pColorAttachments = &ref;

    VkSubpassDependency dep{};
    dep.srcSubpass = VK_SUBPASS_EXTERNAL;
    dep.dstSubpass = 0;
    dep.srcStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dep.dstStageMask = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
    dep.srcAccessMask = 0;
    dep.dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;

    VkRenderPassCreateInfo rpi{};
    rpi.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO;
    rpi.attachmentCount = 1;
    rpi.pAttachments = &att;
    rpi.subpassCount = 1;
    rpi.pSubpasses = &sub;
    rpi.dependencyCount = 1;
    rpi.pDependencies = &dep;
    if (g_vk.procs.create_render_pass(g_vk.device, &rpi, nullptr, &g_vk.render_pass) != VK_SUCCESS) {
        g_vk.failed = true;
        teardown_device_locked(false);
        return false;
    }

    if (!create_swapchain_targets_locked()) {
        g_vk.failed = true;
        teardown_device_locked(false);
        return false;
    }

    for (auto& s : g_vk.slots) {
        VkCommandPoolCreateInfo pi{};
        pi.sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO;
        pi.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        pi.queueFamilyIndex = g_vk.queue_family;
        if (g_vk.procs.create_cmd_pool(g_vk.device, &pi, nullptr, &s.pool) != VK_SUCCESS) {
            g_vk.failed = true;
            teardown_device_locked(false);
            return false;
        }
        VkCommandBufferAllocateInfo ai{};
        ai.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO;
        ai.commandPool = s.pool;
        ai.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
        ai.commandBufferCount = 1;
        if (g_vk.procs.alloc_cmd_bufs(g_vk.device, &ai, &s.cmd) != VK_SUCCESS) {
            g_vk.failed = true;
            teardown_device_locked(false);
            return false;
        }
        VkFenceCreateInfo fi{};
        fi.sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO;
        fi.flags = VK_FENCE_CREATE_SIGNALED_BIT;
        if (g_vk.procs.create_fence(g_vk.device, &fi, nullptr, &s.fence) != VK_SUCCESS) {
            g_vk.failed = true;
            teardown_device_locked(false);
            return false;
        }
        s.submitted = false;
        s.fence_signaled = true;
    }

    if (!ensure_upload_resources_locked()) {
        g_vk.failed = true;
        teardown_device_locked(false);
        return false;
    }

    auto& rt = OverlayRuntime::instance();
    rt.ensure_imgui_context();
    if (!ImGui_ImplVulkan_LoadFunctions(g_vk.api_version, imgui_vk_loader, nullptr)) {
        logger_logf("ERROR", "[OVERLAY] ImGui_ImplVulkan_LoadFunctions failed");
        g_vk.failed = true;
        teardown_device_locked(false);
        rt.set_backend_info(NM_OVERLAY_BACKEND_VULKAN, 0, false, true);
        return false;
    }

    ImGui_ImplVulkan_InitInfo info{};
    info.ApiVersion = g_vk.api_version;
    info.Instance = g_vk.instance;
    info.PhysicalDevice = g_vk.phys_dev;
    info.Device = g_vk.device;
    info.QueueFamily = g_vk.queue_family;
    info.Queue = queue;
    info.DescriptorPoolSize = 4096;
    info.CheckVkResultFn = [](VkResult err) {
        if (err != VK_SUCCESS) {
            logger_logf("WARN", "[OVERLAY] ImGui Vulkan backend returned VkResult=%d", static_cast<int>(err));
        }
    };
    info.MinImageCount = std::max<uint32_t>(2u, g_vk.min_image_count);
    info.ImageCount = std::max<uint32_t>(info.MinImageCount, static_cast<uint32_t>(g_vk.swap_images.size()));
    info.PipelineInfoMain.RenderPass = g_vk.render_pass;
    info.PipelineInfoMain.Subpass = 0;
    info.PipelineInfoMain.MSAASamples = VK_SAMPLE_COUNT_1_BIT;
    if (!ImGui_ImplVulkan_Init(&info)) {
        logger_logf("ERROR", "[OVERLAY] ImGui_ImplVulkan_Init failed");
        g_vk.failed = true;
        teardown_device_locked(false);
        rt.set_backend_info(NM_OVERLAY_BACKEND_VULKAN, 0, false, true);
        return false;
    }
    g_vk.imgui_vk_inited = true;

    QueryPerformanceFrequency(&g_vk.qpc_freq);
    QueryPerformanceCounter(&g_vk.last_qpc);

    rt.attach_window(g_vk.hwnd);
    rt.set_backend_info(
        NM_OVERLAY_BACKEND_VULKAN,
        static_cast<uint64_t>(reinterpret_cast<uintptr_t>(g_vk.hwnd)),
        true,
        false);
    g_vk.initialized = true;
    g_vk_active.store(true, std::memory_order_release);

    logger_logf("INFO", "[OVERLAY] Vulkan ImGui initialized (%ux%u, format=%d, images=%zu, qfam=%u)",
                g_vk.extent.width, g_vk.extent.height, static_cast<int>(g_vk.format),
                g_vk.swap_images.size(), g_vk.queue_family);
    return true;
}

void process_pending_textures_locked(VkQueue queue) {
    if (!g_vk.initialized) return;
    auto ops = OverlayRuntime::instance().take_pending_textures();
    if (ops.empty()) return;

    if (g_vk.procs.queue_wait_idle(queue) != VK_SUCCESS) {
        OverlayRuntime::instance().requeue_pending_textures(std::move(ops));
        return;
    }
    // Pass 1: process all destroys first so freed descriptor slots and capacity are available to uploads.
    for (const auto& op : ops) {
        if (!op.destroy) continue;
        auto it = g_vk.textures.find(op.texture_id);
        if (it != g_vk.textures.end()) {
            if (it->second.desc_set) ImGui_ImplVulkan_RemoveTexture(it->second.desc_set);
            if (it->second.view) g_vk.procs.destroy_image_view(g_vk.device, it->second.view, nullptr);
            if (it->second.image) g_vk.procs.destroy_image(g_vk.device, it->second.image, nullptr);
            if (it->second.memory) g_vk.procs.free_mem(g_vk.device, it->second.memory, nullptr);
            g_vk.textures.erase(it);
        }
    }

    // Pass 2: process uploads.
    for (size_t oi = 0; oi < ops.size(); ++oi) {
        const auto& op = ops[oi];
        if (op.destroy) continue;
        auto it = g_vk.textures.find(op.texture_id);
        const bool replacing = (it != g_vk.textures.end());
        if (!replacing && g_vk.textures.size() >= kMaxTextureCount) {
            logger_logf("WARN", "[OVERLAY] Vulkan texture limit reached (%u). Texture %u (%ux%u) refused.",
                        kMaxTextureCount, op.texture_id, op.width, op.height);
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 1u, false);
            continue;
        }
        if (!ensure_upload_resources_locked()) {
            std::vector<PendingTextureOp> rem;
            for (size_t r = oi; r < ops.size(); ++r) {
                if (!ops[r].destroy) rem.push_back(std::move(ops[r]));
            }
            OverlayRuntime::instance().requeue_pending_textures(std::move(rem));
            break;
        }
        const VkDeviceSize byte_sz = static_cast<VkDeviceSize>(op.width) * op.height * 4ull;
        if (op.rgba.size() < static_cast<size_t>(byte_sz)) {
            logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed: RGBA buffer too small (%zu bytes)",
                        op.texture_id, op.width, op.height, op.rgba.size());
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 3u, replacing);
            continue;
        }

        VkBuffer staging = VK_NULL_HANDLE;
        VkDeviceMemory staging_mem = VK_NULL_HANDLE;
        VkBufferCreateInfo bi{};
        bi.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
        bi.size = byte_sz;
        bi.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        bi.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        VkResult vr = g_vk.procs.create_buffer(g_vk.device, &bi, nullptr, &staging);
        if (vr != VK_SUCCESS) {
            logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed: vkCreateBuffer rc=%d",
                        op.texture_id, op.width, op.height, static_cast<int>(vr));
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, replacing);
            continue;
        }
        VkMemoryRequirements breq{};
        g_vk.procs.get_buf_mem_req(g_vk.device, staging, &breq);
        const uint32_t st_idx = find_memory_type(breq.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
        VkMemoryAllocateInfo bai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, breq.size, st_idx};
        if (st_idx == UINT32_MAX || g_vk.procs.alloc_mem(g_vk.device, &bai, nullptr, &staging_mem) != VK_SUCCESS ||
            g_vk.procs.bind_buf_mem(g_vk.device, staging, staging_mem, 0) != VK_SUCCESS) {
            if (staging_mem) g_vk.procs.free_mem(g_vk.device, staging_mem, nullptr);
            g_vk.procs.destroy_buffer(g_vk.device, staging, nullptr);
            logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed: staging memory allocation failed",
                        op.texture_id, op.width, op.height);
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, replacing);
            continue;
        }
        void* mapped = nullptr;
        vr = g_vk.procs.map_mem(g_vk.device, staging_mem, 0, byte_sz, 0, &mapped);
        if (vr != VK_SUCCESS || !mapped) {
            g_vk.procs.free_mem(g_vk.device, staging_mem, nullptr);
            g_vk.procs.destroy_buffer(g_vk.device, staging, nullptr);
            logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed: vkMapMemory rc=%d",
                        op.texture_id, op.width, op.height, static_cast<int>(vr));
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, 3u, replacing);
            continue;
        }
        std::memcpy(mapped, op.rgba.data(), static_cast<size_t>(byte_sz));
        g_vk.procs.unmap_mem(g_vk.device, staging_mem);

        VkUserTexture ut{};
        ut.width = op.width;
        ut.height = op.height;
        VkImageCreateInfo ii{};
        ii.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
        ii.imageType = VK_IMAGE_TYPE_2D;
        ii.format = VK_FORMAT_R8G8B8A8_UNORM;
        ii.extent = {op.width, op.height, 1};
        ii.mipLevels = 1;
        ii.arrayLayers = 1;
        ii.samples = VK_SAMPLE_COUNT_1_BIT;
        ii.tiling = VK_IMAGE_TILING_OPTIMAL;
        ii.usage = VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT;
        ii.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
        bool ok = (g_vk.procs.create_image(g_vk.device, &ii, nullptr, &ut.image) == VK_SUCCESS);
        if (ok) {
            VkMemoryRequirements ireq{};
            g_vk.procs.get_img_mem_req(g_vk.device, ut.image, &ireq);
            const uint32_t it_idx = find_memory_type(ireq.memoryTypeBits, VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT);
            VkMemoryAllocateInfo iai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, ireq.size, it_idx};
            ok = (it_idx != UINT32_MAX &&
                  g_vk.procs.alloc_mem(g_vk.device, &iai, nullptr, &ut.memory) == VK_SUCCESS &&
                  g_vk.procs.bind_img_mem(g_vk.device, ut.image, ut.memory, 0) == VK_SUCCESS);
        }
        bool deferred = false;
        uint8_t fail_reason = 2u;
        if (ok) {
            g_vk.procs.reset_cmd_pool(g_vk.device, g_vk.upload_pool, 0);
            VkCommandBufferBeginInfo cbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, nullptr, VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT, nullptr};
            g_vk.procs.begin_cmd_buf(g_vk.upload_cmd, &cbi);

            VkImageMemoryBarrier b1{};
            b1.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
            b1.dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            b1.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            b1.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            b1.image = ut.image;
            b1.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            g_vk.procs.cmd_barrier(g_vk.upload_cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &b1);

            VkBufferImageCopy reg{};
            reg.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
            reg.imageExtent = {op.width, op.height, 1};
            g_vk.procs.cmd_copy_buf_to_img(g_vk.upload_cmd, staging, ut.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &reg);

            VkImageMemoryBarrier b2 = b1;
            b2.srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
            b2.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
            b2.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
            b2.newLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
            g_vk.procs.cmd_barrier(g_vk.upload_cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT, 0, 0, nullptr, 0, nullptr, 1, &b2);

            g_vk.procs.end_cmd_buf(g_vk.upload_cmd);
            g_vk.procs.reset_fences(g_vk.device, 1, &g_vk.upload_fence);
            VkSubmitInfo sub{};
            sub.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
            sub.commandBufferCount = 1;
            sub.pCommandBuffers = &g_vk.upload_cmd;
            if (g_vk.procs.queue_submit(queue, 1, &sub, g_vk.upload_fence) == VK_SUCCESS) {
                const VkResult wr = g_vk.procs.wait_fences(g_vk.device, 1, &g_vk.upload_fence, VK_TRUE, 2000000000ull);
                if (wr != VK_SUCCESS) {
                    // Keep staging buffer, image, command pool, and fence alive until GPU completes.
                    g_vk.pending_buffers.push_back(VkPendingBuffer{
                        staging, staging_mem, g_vk.upload_fence, g_vk.upload_pool, ut.image, ut.memory});
                    g_vk.upload_pool = VK_NULL_HANDLE;
                    g_vk.upload_cmd = VK_NULL_HANDLE;
                    g_vk.upload_fence = VK_NULL_HANDLE;
                    deferred = true;
                    ok = false;
                    fail_reason = 3u;
                }
            } else {
                ok = false;
                fail_reason = 3u;
            }
        }
        if (!deferred) {
            g_vk.procs.destroy_buffer(g_vk.device, staging, nullptr);
            g_vk.procs.free_mem(g_vk.device, staging_mem, nullptr);
        }

        if (ok) {
            VkImageViewCreateInfo vi{};
            vi.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
            vi.image = ut.image;
            vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
            vi.format = VK_FORMAT_R8G8B8A8_UNORM;
            vi.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
            if (g_vk.procs.create_image_view(g_vk.device, &vi, nullptr, &ut.view) == VK_SUCCESS) {
                ut.desc_set = ImGui_ImplVulkan_AddTexture(ut.view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
                if (ut.desc_set != VK_NULL_HANDLE) {
                    if (replacing) {
                        if (it->second.desc_set) ImGui_ImplVulkan_RemoveTexture(it->second.desc_set);
                        if (it->second.view) g_vk.procs.destroy_image_view(g_vk.device, it->second.view, nullptr);
                        if (it->second.image) g_vk.procs.destroy_image(g_vk.device, it->second.image, nullptr);
                        if (it->second.memory) g_vk.procs.free_mem(g_vk.device, it->second.memory, nullptr);
                    }
                    g_vk.textures[op.texture_id] = ut;
                } else {
                    g_vk.procs.destroy_image_view(g_vk.device, ut.view, nullptr);
                    g_vk.procs.destroy_image(g_vk.device, ut.image, nullptr);
                    g_vk.procs.free_mem(g_vk.device, ut.memory, nullptr);
                    logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed: descriptor set allocation failed",
                                op.texture_id, op.width, op.height);
                    OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, replacing);
                }
            } else {
                g_vk.procs.destroy_image(g_vk.device, ut.image, nullptr);
                g_vk.procs.free_mem(g_vk.device, ut.memory, nullptr);
                logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed: vkCreateImageView failed",
                            op.texture_id, op.width, op.height);
                OverlayRuntime::instance().notify_texture_failed(op.texture_id, 2u, replacing);
            }
        } else {
            if (!deferred) {
                if (ut.image) g_vk.procs.destroy_image(g_vk.device, ut.image, nullptr);
                if (ut.memory) g_vk.procs.free_mem(g_vk.device, ut.memory, nullptr);
            }
            const char* stage = deferred
                ? "fence wait timeout"
                : (fail_reason == 3u ? "queue submit" : "image allocation");
            logger_logf("WARN", "[OVERLAY] Vulkan texture %u (%ux%u) failed during %s",
                        op.texture_id, op.width, op.height, stage);
            OverlayRuntime::instance().notify_texture_failed(op.texture_id, fail_reason, replacing);
        }
    }
    OverlayRuntime::instance().set_texture_count(static_cast<uint32_t>(g_vk.textures.size()));
}

// Returns true when `wait_sems` were consumed and `signal_sem` was submitted for signaling.
bool capture_swapchain_image_locked(
    VkQueue queue,
    VkImage image,
    uint64_t request_id,
    uint32_t wait_count,
    const VkSemaphore* wait_sems,
    VkSemaphore signal_sem) {
    const uint32_t bpp = vk_shot_bpp(g_vk.format);
    if (bpp == 0 ||
        (g_vk.swapchain_usage & VK_IMAGE_USAGE_TRANSFER_SRC_BIT) == 0 ||
        g_vk.extent.width == 0 || g_vk.extent.height == 0 ||
        !ensure_upload_resources_locked()) {
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return false;
    }
    const uint32_t w = g_vk.extent.width;
    const uint32_t h = g_vk.extent.height;
    const VkDeviceSize byte_sz = static_cast<VkDeviceSize>(w) * h * bpp;

    VkBuffer rb = VK_NULL_HANDLE;
    VkDeviceMemory rb_mem = VK_NULL_HANDLE;
    VkBufferCreateInfo bi{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, nullptr, 0, byte_sz, VK_BUFFER_USAGE_TRANSFER_DST_BIT, VK_SHARING_MODE_EXCLUSIVE, 0, nullptr};
    if (g_vk.procs.create_buffer(g_vk.device, &bi, nullptr, &rb) != VK_SUCCESS) {
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return false;
    }
    VkMemoryRequirements req{};
    g_vk.procs.get_buf_mem_req(g_vk.device, rb, &req);
    const uint32_t idx = find_memory_type(req.memoryTypeBits, VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
    VkMemoryAllocateInfo ai{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, nullptr, req.size, idx};
    if (idx == UINT32_MAX || g_vk.procs.alloc_mem(g_vk.device, &ai, nullptr, &rb_mem) != VK_SUCCESS ||
        g_vk.procs.bind_buf_mem(g_vk.device, rb, rb_mem, 0) != VK_SUCCESS) {
        if (rb_mem) g_vk.procs.free_mem(g_vk.device, rb_mem, nullptr);
        g_vk.procs.destroy_buffer(g_vk.device, rb, nullptr);
        OverlayRuntime::instance().complete_screenshot(request_id, 0, 0, {}, false);
        return false;
    }

    g_vk.procs.reset_cmd_pool(g_vk.device, g_vk.upload_pool, 0);
    VkCommandBufferBeginInfo cbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, nullptr, VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT, nullptr};
    g_vk.procs.begin_cmd_buf(g_vk.upload_cmd, &cbi);

    VkImageMemoryBarrier b{};
    b.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    b.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    b.oldLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    b.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    b.image = image;
    b.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    g_vk.procs.cmd_barrier(g_vk.upload_cmd, VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0, nullptr, 0, nullptr, 1, &b);

    VkBufferImageCopy reg{};
    reg.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    reg.imageExtent = {w, h, 1};
    g_vk.procs.cmd_copy_img_to_buf(g_vk.upload_cmd, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, rb, 1, &reg);

    b.srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    b.dstAccessMask = 0;
    b.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    b.newLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    g_vk.procs.cmd_barrier(g_vk.upload_cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, 0, 0, nullptr, 0, nullptr, 1, &b);

    g_vk.procs.end_cmd_buf(g_vk.upload_cmd);
    g_vk.procs.reset_fences(g_vk.device, 1, &g_vk.upload_fence);

    std::vector<VkPipelineStageFlags> stages(wait_count, VK_PIPELINE_STAGE_TRANSFER_BIT);
    VkSubmitInfo sub{};
    sub.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
    sub.waitSemaphoreCount = wait_count;
    sub.pWaitSemaphores = (wait_count > 0) ? wait_sems : nullptr;
    sub.pWaitDstStageMask = stages.empty() ? nullptr : stages.data();
    sub.commandBufferCount = 1;
    sub.pCommandBuffers = &g_vk.upload_cmd;
    if (signal_sem != VK_NULL_HANDLE) {
        sub.signalSemaphoreCount = 1;
        sub.pSignalSemaphores = &signal_sem;
    }

    bool ok = false;
    bool submitted = false;
    bool deferred = false;
    std::vector<uint8_t> rgba;
    if (g_vk.procs.queue_submit(queue, 1, &sub, g_vk.upload_fence) == VK_SUCCESS) {
        submitted = true;
        if (g_vk.procs.wait_fences(g_vk.device, 1, &g_vk.upload_fence, VK_TRUE, 2000000000ull) == VK_SUCCESS) {
            void* mapped = nullptr;
            if (g_vk.procs.map_mem(g_vk.device, rb_mem, 0, byte_sz, 0, &mapped) == VK_SUCCESS) {
                const size_t pixels = static_cast<size_t>(w) * h;
                rgba.resize(pixels * 4u);
                const auto* src = static_cast<const uint8_t*>(mapped);
                if (g_vk.format == VK_FORMAT_B8G8R8A8_UNORM || g_vk.format == VK_FORMAT_B8G8R8A8_SRGB) {
                    for (size_t i = 0; i < pixels; ++i) {
                        rgba[i * 4 + 0] = src[i * 4 + 2];
                        rgba[i * 4 + 1] = src[i * 4 + 1];
                        rgba[i * 4 + 2] = src[i * 4 + 0];
                        rgba[i * 4 + 3] = 255;
                    }
                } else if (g_vk.format == VK_FORMAT_A2B10G10R10_UNORM_PACK32) {
                    for (size_t i = 0; i < pixels; ++i) {
                        uint32_t p = 0;
                        std::memcpy(&p, src + i * 4u, 4);
                        rgba[i * 4 + 0] = static_cast<uint8_t>(((p >> 0) & 0x3FFu) >> 2);
                        rgba[i * 4 + 1] = static_cast<uint8_t>(((p >> 10) & 0x3FFu) >> 2);
                        rgba[i * 4 + 2] = static_cast<uint8_t>(((p >> 20) & 0x3FFu) >> 2);
                        rgba[i * 4 + 3] = 255;
                    }
                } else if (g_vk.format == VK_FORMAT_A2R10G10B10_UNORM_PACK32) {
                    for (size_t i = 0; i < pixels; ++i) {
                        uint32_t p = 0;
                        std::memcpy(&p, src + i * 4u, 4);
                        rgba[i * 4 + 0] = static_cast<uint8_t>(((p >> 20) & 0x3FFu) >> 2);
                        rgba[i * 4 + 1] = static_cast<uint8_t>(((p >> 10) & 0x3FFu) >> 2);
                        rgba[i * 4 + 2] = static_cast<uint8_t>(((p >> 0) & 0x3FFu) >> 2);
                        rgba[i * 4 + 3] = 255;
                    }
                } else if (g_vk.format == VK_FORMAT_R16G16B16A16_SFLOAT) {
                    for (size_t i = 0; i < pixels; ++i) {
                        uint16_t px[4]{};
                        std::memcpy(px, src + i * 8u, 8);
                        rgba[i * 4 + 0] = vk_half_to_srgb8(px[0]);
                        rgba[i * 4 + 1] = vk_half_to_srgb8(px[1]);
                        rgba[i * 4 + 2] = vk_half_to_srgb8(px[2]);
                        rgba[i * 4 + 3] = 255;
                    }
                } else {
                    std::memcpy(rgba.data(), src, pixels * 4u);
                    for (size_t i = 0; i < pixels; ++i) rgba[i * 4 + 3] = 255;
                }
                g_vk.procs.unmap_mem(g_vk.device, rb_mem);
                ok = true;
            }
        } else {
            g_vk.pending_buffers.push_back(VkPendingBuffer{
                rb, rb_mem, g_vk.upload_fence, g_vk.upload_pool, VK_NULL_HANDLE, VK_NULL_HANDLE});
            g_vk.upload_pool = VK_NULL_HANDLE;
            g_vk.upload_cmd = VK_NULL_HANDLE;
            g_vk.upload_fence = VK_NULL_HANDLE;
            deferred = true;
        }
    }
    if (!deferred) {
        g_vk.procs.destroy_buffer(g_vk.device, rb, nullptr);
        g_vk.procs.free_mem(g_vk.device, rb_mem, nullptr);
    }
    OverlayRuntime::instance().complete_screenshot(request_id, w, h, std::move(rgba), ok);
    return submitted && (signal_sem != VK_NULL_HANDLE);
}

// ── Wrapped Vulkan entry points ──────────────────────────────────────────────

VkResult VKAPI_CALL wrap_create_instance(const VkInstanceCreateInfo* ci, const VkAllocationCallbacks* alloc, VkInstance* out) {
    auto fn = reinterpret_cast<PFN_vkCreateInstance>(g_vk.real_create_instance.load(std::memory_order_acquire));
    if (!fn) return VK_ERROR_INITIALIZATION_FAILED;
    const VkResult res = fn(ci, alloc, out);
    if (res == VK_SUCCESS && out && *out) {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        g_vk.instance = *out;
        if (ci && ci->pApplicationInfo && ci->pApplicationInfo->apiVersion != 0) {
            g_vk.api_version = ci->pApplicationInfo->apiVersion;
        }
        if (!g_vk_logged_create_inst.exchange(true, std::memory_order_acq_rel)) {
            logger_logf("INFO", "[OVERLAY] Vulkan vkCreateInstance captured (inst=0x%llX, api=0x%X)",
                        static_cast<unsigned long long>(handle_key(*out)),
                        g_vk.api_version);
        }
    }
    return res;
}

VkResult VKAPI_CALL wrap_create_device(VkPhysicalDevice pd, const VkDeviceCreateInfo* ci, const VkAllocationCallbacks* alloc, VkDevice* out) {
    auto fn = reinterpret_cast<PFN_vkCreateDevice>(g_vk.real_create_device.load(std::memory_order_acquire));
    if (!fn) return VK_ERROR_INITIALIZATION_FAILED;
    const VkResult res = fn(pd, ci, alloc, out);
    if (res == VK_SUCCESS && out && *out) {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        g_vk.device_phys[handle_key(*out)] = pd;
        if (!g_vk_logged_create_dev.exchange(true, std::memory_order_acq_rel)) {
            logger_logf("INFO", "[OVERLAY] Vulkan vkCreateDevice captured (pd=0x%llX, dev=0x%llX)",
                        static_cast<unsigned long long>(handle_key(pd)),
                        static_cast<unsigned long long>(handle_key(*out)));
        }
    }
    return res;
}

void VKAPI_CALL wrap_destroy_device(VkDevice dev, const VkAllocationCallbacks* alloc) {
    PFN_vkDestroyDevice fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto dit = g_vk.device_dispatch.find(handle_key(dev));
        if (dit != g_vk.device_dispatch.end()) {
            fn = dit->second.destroy_device;
            g_vk.device_dispatch.erase(dit);
        }
        for (auto it = g_vk.queue_devices.begin(); it != g_vk.queue_devices.end(); ) {
            if (it->second == dev) it = g_vk.queue_devices.erase(it);
            else ++it;
        }
    }
    {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        if (dev == g_vk.device) {
            teardown_device_locked(false);
            g_vk.device = VK_NULL_HANDLE;
            g_vk.phys_dev = VK_NULL_HANDLE;
            g_vk.swapchain = VK_NULL_HANDLE;
        }
        g_vk.device_phys.erase(handle_key(dev));
    }
    if (!fn) fn = reinterpret_cast<PFN_vkDestroyDevice>(g_vk.real_destroy_device.load(std::memory_order_acquire));
    if (fn) fn(dev, alloc);
}

void VKAPI_CALL wrap_get_device_queue(VkDevice dev, uint32_t qfam, uint32_t qidx, VkQueue* out) {
    PFN_vkGetDeviceQueue fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto it = g_vk.device_dispatch.find(handle_key(dev));
        if (it != g_vk.device_dispatch.end()) fn = it->second.get_queue;
    }
    if (!fn) fn = reinterpret_cast<PFN_vkGetDeviceQueue>(g_vk.real_get_device_queue.load(std::memory_order_acquire));
    if (!fn) return;
    fn(dev, qfam, qidx, out);
    if (out && *out) {
        {
            std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
            g_vk.queue_devices[handle_key(*out)] = dev;
        }
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        g_vk.queue_families[handle_key(*out)] = qfam;
        if (!g_vk_logged_queue.exchange(true, std::memory_order_acq_rel)) {
            logger_logf("INFO", "[OVERLAY] Vulkan vkGetDeviceQueue captured (dev=0x%llX, queue=0x%llX, qfam=%u)",
                        static_cast<unsigned long long>(handle_key(dev)),
                        static_cast<unsigned long long>(handle_key(*out)),
                        qfam);
        }
    }
}

void VKAPI_CALL wrap_get_device_queue2(VkDevice dev, const VkDeviceQueueInfo2* info, VkQueue* out) {
    PFN_vkGetDeviceQueue2 fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto it = g_vk.device_dispatch.find(handle_key(dev));
        if (it != g_vk.device_dispatch.end()) fn = it->second.get_queue2;
    }
    if (!fn) fn = reinterpret_cast<PFN_vkGetDeviceQueue2>(g_vk.real_get_device_queue2.load(std::memory_order_acquire));
    if (!fn) return;
    fn(dev, info, out);
    if (out && *out && info) {
        {
            std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
            g_vk.queue_devices[handle_key(*out)] = dev;
        }
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        g_vk.queue_families[handle_key(*out)] = info->queueFamilyIndex;
        if (!g_vk_logged_queue.exchange(true, std::memory_order_acq_rel)) {
            logger_logf("INFO", "[OVERLAY] Vulkan vkGetDeviceQueue2 captured (dev=0x%llX, queue=0x%llX, qfam=%u)",
                        static_cast<unsigned long long>(handle_key(dev)),
                        static_cast<unsigned long long>(handle_key(*out)),
                        info->queueFamilyIndex);
        }
    }
}

VkResult VKAPI_CALL wrap_create_win32_surface(VkInstance inst, const VkWin32SurfaceCreateInfoKHR* ci, const VkAllocationCallbacks* alloc, VkSurfaceKHR* out) {
    auto fn = reinterpret_cast<PFN_vkCreateWin32SurfaceKHR>(g_vk.real_create_win32_surface.load(std::memory_order_acquire));
    if (!fn) return VK_ERROR_INITIALIZATION_FAILED;
    const VkResult res = fn(inst, ci, alloc, out);
    if (res == VK_SUCCESS && out && *out && ci) {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        if (g_vk.instance == VK_NULL_HANDLE && inst != VK_NULL_HANDLE) {
            g_vk.instance = inst;
        }
        g_vk.surface_hwnds[nd_handle_key(*out)] = ci->hwnd;
        if (!g_vk_logged_surface.exchange(true, std::memory_order_acq_rel)) {
            logger_logf("INFO", "[OVERLAY] Vulkan vkCreateWin32SurfaceKHR captured (surf=0x%llX, hwnd=0x%llX)",
                        static_cast<unsigned long long>(nd_handle_key(*out)),
                        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(ci->hwnd)));
        }
    }
    return res;
}

void VKAPI_CALL wrap_destroy_surface(VkInstance inst, VkSurfaceKHR surf, const VkAllocationCallbacks* alloc) {
    {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        g_vk.surface_hwnds.erase(nd_handle_key(surf));
    }
    auto fn = reinterpret_cast<PFN_vkDestroySurfaceKHR>(g_vk.real_destroy_surface.load(std::memory_order_acquire));
    if (fn) fn(inst, surf, alloc);
}

VkResult VKAPI_CALL wrap_create_swapchain(VkDevice dev, const VkSwapchainCreateInfoKHR* ci, const VkAllocationCallbacks* alloc, VkSwapchainKHR* out) {
    PFN_vkCreateSwapchainKHR fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto it = g_vk.device_dispatch.find(handle_key(dev));
        if (it != g_vk.device_dispatch.end()) fn = it->second.create_swapchain;
    }
    if (!fn) fn = reinterpret_cast<PFN_vkCreateSwapchainKHR>(g_vk.real_create_swapchain.load(std::memory_order_acquire));
    if (!fn) return VK_ERROR_INITIALIZATION_FAILED;
    VkSwapchainCreateInfoKHR patched{};
    const VkSwapchainCreateInfoKHR* use_ci = ci;
    if (ci) {
        patched = *ci;
        VkImageUsageFlags extra = 0;
        auto caps_fn = reinterpret_cast<PFN_vkGetPhysicalDeviceSurfaceCapabilitiesKHR>(
            g_vk.real_surface_caps.load(std::memory_order_acquire));
        VkPhysicalDevice pd = VK_NULL_HANDLE;
        VkInstance inst = VK_NULL_HANDLE;
        {
            std::lock_guard<std::mutex> lock(g_vk.mutex);
            auto pit = g_vk.device_phys.find(handle_key(dev));
            if (pit != g_vk.device_phys.end()) pd = pit->second;
            inst = g_vk.instance;
        }
        if (!caps_fn && inst != VK_NULL_HANDLE) {
            auto gipa = reinterpret_cast<PFN_vkGetInstanceProcAddr>(g_vk.real_gipa.load(std::memory_order_acquire));
            if (gipa) {
                caps_fn = reinterpret_cast<PFN_vkGetPhysicalDeviceSurfaceCapabilitiesKHR>(
                    gipa(inst, "vkGetPhysicalDeviceSurfaceCapabilitiesKHR"));
            }
        }
        if (caps_fn && pd != VK_NULL_HANDLE) {
            VkSurfaceCapabilitiesKHR caps{};
            if (caps_fn(pd, ci->surface, &caps) == VK_SUCCESS) {
                extra = (VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_TRANSFER_SRC_BIT) & caps.supportedUsageFlags;
            }
        }
        patched.imageUsage |= extra;
        use_ci = &patched;
    }

    const VkResult res = fn(dev, use_ci, alloc, out);
    if (res == VK_SUCCESS && out && *out && use_ci) {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        if (g_vk.initialized && (g_vk.device != dev || g_vk.format != use_ci->imageFormat)) {
            teardown_device_locked(false);
        } else if (g_vk.initialized) {
            destroy_swapchain_targets_locked(false);
        }
        g_vk.device = dev;
        auto pit = g_vk.device_phys.find(handle_key(dev));
        if (pit != g_vk.device_phys.end()) g_vk.phys_dev = pit->second;
        auto sit = g_vk.surface_hwnds.find(nd_handle_key(use_ci->surface));
        if (sit != g_vk.surface_hwnds.end()) g_vk.hwnd = sit->second;
        if (!g_vk.hwnd) g_vk.hwnd = find_process_main_hwnd();
        g_vk.swapchain = *out;
        g_vk.format = use_ci->imageFormat;
        g_vk.extent = use_ci->imageExtent;
        g_vk.min_image_count = use_ci->minImageCount;
        g_vk.swapchain_usage = use_ci->imageUsage;
        g_vk.swapchain_devices[nd_handle_key(*out)] = dev;
        g_vk.failed = false;
        g_vk.logged_init_wait = false;
        if (!g_vk_logged_swapchain.exchange(true, std::memory_order_acq_rel)) {
            logger_logf("INFO",
                        "[OVERLAY] Vulkan vkCreateSwapchainKHR captured (dev=0x%llX, sc=0x%llX, %ux%u, fmt=%d, hwnd=0x%llX, pd=0x%llX, inst=0x%llX)",
                        static_cast<unsigned long long>(handle_key(dev)),
                        static_cast<unsigned long long>(nd_handle_key(*out)),
                        g_vk.extent.width,
                        g_vk.extent.height,
                        static_cast<int>(g_vk.format),
                        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(g_vk.hwnd)),
                        static_cast<unsigned long long>(handle_key(g_vk.phys_dev)),
                        static_cast<unsigned long long>(handle_key(g_vk.instance)));
        }
    }
    return res;
}

void VKAPI_CALL wrap_destroy_swapchain(VkDevice dev, VkSwapchainKHR sc, const VkAllocationCallbacks* alloc) {
    PFN_vkDestroySwapchainKHR fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto it = g_vk.device_dispatch.find(handle_key(dev));
        if (it != g_vk.device_dispatch.end()) fn = it->second.destroy_swapchain;
    }
    {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        if (sc == g_vk.swapchain) {
            destroy_swapchain_targets_locked(false);
            g_vk.swapchain = VK_NULL_HANDLE;
        }
        g_vk.swapchain_devices.erase(nd_handle_key(sc));
    }
    if (!fn) fn = reinterpret_cast<PFN_vkDestroySwapchainKHR>(g_vk.real_destroy_swapchain.load(std::memory_order_acquire));
    if (fn) fn(dev, sc, alloc);
}

VkResult VKAPI_CALL wrap_queue_present(VkQueue queue, const VkPresentInfoKHR* info) {
    PFN_vkQueuePresentKHR fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto qit = g_vk.queue_devices.find(handle_key(queue));
        if (qit != g_vk.queue_devices.end()) {
            auto dit = g_vk.device_dispatch.find(handle_key(qit->second));
            if (dit != g_vk.device_dispatch.end()) fn = dit->second.queue_present;
        }
    }
    if (!fn) fn = reinterpret_cast<PFN_vkQueuePresentKHR>(g_vk.real_queue_present.load(std::memory_order_acquire));
    if (!fn) return VK_ERROR_INITIALIZATION_FAILED;
    if (!dx12_is_active()) {
        ::nativemods::trace::record_present_frame(2);
    }
    if (!g_vk_logged_present.exchange(true, std::memory_order_acq_rel)) {
        logger_logf("INFO", "[OVERLAY] Vulkan vkQueuePresentKHR first hit (queue=0x%llX, scCount=%u)",
                    static_cast<unsigned long long>(handle_key(queue)),
                    info ? info->swapchainCount : 0u);
    }
    auto& rt = OverlayRuntime::instance();
    if (!info || info->swapchainCount == 0 || !rt.is_enabled() || dx12_is_active()) {
        return fn(queue, info);
    }

    VkPresentInfoKHR mod_info = *info;
    VkSemaphore chained_sem = VK_NULL_HANDLE;
    struct PresentInflightGuard {
        bool active = false;
        ~PresentInflightGuard() {
            if (active) g_vk_present_inflight.fetch_sub(1, std::memory_order_acq_rel);
        }
    } present_guard;

    {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        if (!g_vk_stopping.load(std::memory_order_acquire) &&
            info->pSwapchains[0] == g_vk.swapchain && ensure_initialized_locked(queue)) {
            drain_pending_buffers_locked(false, false);
            const uint32_t img_idx = info->pImageIndices[0];
            if (img_idx < g_vk.framebuffers.size() && img_idx < g_vk.swap_images.size() &&
                img_idx < g_vk.image_done_sems.size() && img_idx < g_vk.image_copy_sems.size()) {
                uint32_t cur_wait_cnt = info->waitSemaphoreCount;
                const VkSemaphore* cur_wait_ptr = info->pWaitSemaphores;

                ScreenshotRequest shot{};
                const bool want_shot = rt.try_take_screenshot_request(shot);
                if (want_shot && !shot.include_overlay) {
                    const VkSemaphore csem = g_vk.image_copy_sems[img_idx];
                    if (capture_swapchain_image_locked(queue, g_vk.swap_images[img_idx], shot.request_id, cur_wait_cnt, cur_wait_ptr, csem)) {
                        chained_sem = csem;
                        cur_wait_cnt = 1;
                        cur_wait_ptr = &chained_sem;
                        mod_info.waitSemaphoreCount = 1;
                        mod_info.pWaitSemaphores = &chained_sem;
                    }
                }

                process_pending_textures_locked(queue);

                LARGE_INTEGER now{};
                QueryPerformanceCounter(&now);
                float dt = 1.0f / 60.0f;
                if (g_vk.qpc_freq.QuadPart > 0 && g_vk.last_qpc.QuadPart > 0) {
                    dt = static_cast<float>(static_cast<double>(now.QuadPart - g_vk.last_qpc.QuadPart) /
                                            static_cast<double>(g_vk.qpc_freq.QuadPart));
                }
                g_vk.last_qpc = now;

                ImGui_ImplVulkan_NewFrame();
                ImDrawData* draw_data = rt.build_frame(
                    g_vk.extent.width,
                    g_vk.extent.height,
                    dt,
                    [](uint32_t tid) -> uint64_t {
                        auto it = g_vk.textures.find(tid);
                        return (it != g_vk.textures.end()) ? static_cast<uint64_t>(nd_handle_key(it->second.desc_set)) : 0ull;
                    });

                if (draw_data && draw_data->CmdListsCount > 0) {
                    VkFrameSlot& slot = g_vk.slots[g_vk.slot_cursor];
                    bool slot_ready = !slot.submitted;
                    if (slot.submitted &&
                        g_vk.procs.wait_fences(g_vk.device, 1, &slot.fence, VK_TRUE, 2000000000ull) == VK_SUCCESS) {
                        slot.submitted = false;
                        slot.fence_signaled = true;
                        slot_ready = true;
                    }
                    if (slot_ready) {
                        // On double-buffered swapchains (2 images < kVkSlots=3), wait for the previous
                        // submission that signaled image_done_sems[img_idx] before re-signaling it (AUD-N008).
                        if (img_idx < g_vk.image_in_flight_fences.size() &&
                            g_vk.image_in_flight_fences[img_idx] != VK_NULL_HANDLE &&
                            g_vk.image_in_flight_fences[img_idx] != slot.fence) {
                            const VkFence prev_fence = g_vk.image_in_flight_fences[img_idx];
                            if (g_vk.procs.wait_fences(g_vk.device, 1, &prev_fence, VK_TRUE, 2000000000ull) != VK_SUCCESS) {
                                slot_ready = false;
                            } else {
                                g_vk.image_in_flight_fences[img_idx] = VK_NULL_HANDLE;
                            }
                        }
                    }
                    if (slot_ready && g_vk.procs.reset_cmd_pool(g_vk.device, slot.pool, 0) == VK_SUCCESS) {
                        // Clear any image_in_flight_fences referencing slot.fence before resetting it.
                        for (VkFence& f : g_vk.image_in_flight_fences) {
                            if (f == slot.fence) f = VK_NULL_HANDLE;
                        }
                        g_vk.slot_cursor = (g_vk.slot_cursor + 1u) % kVkSlots;
                        VkCommandBufferBeginInfo cbi{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, nullptr, VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT, nullptr};
                        g_vk.procs.begin_cmd_buf(slot.cmd, &cbi);

                        VkRenderPassBeginInfo rbi{};
                        rbi.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO;
                        rbi.renderPass = g_vk.render_pass;
                        rbi.framebuffer = g_vk.framebuffers[img_idx];
                        rbi.renderArea.extent = g_vk.extent;
                        g_vk.procs.cmd_begin_rp(slot.cmd, &rbi, VK_SUBPASS_CONTENTS_INLINE);
                        ImGui_ImplVulkan_RenderDrawData(draw_data, slot.cmd);
                        g_vk.procs.cmd_end_rp(slot.cmd);
                        g_vk.procs.end_cmd_buf(slot.cmd);

                        bool fence_ok = !slot.fence_signaled ||
                            (g_vk.procs.reset_fences(g_vk.device, 1, &slot.fence) == VK_SUCCESS);
                        if (fence_ok) {
                            slot.fence_signaled = false;
                            std::vector<VkPipelineStageFlags> stages(cur_wait_cnt, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT);
                            const VkSemaphore img_sem = g_vk.image_done_sems[img_idx];
                            VkSubmitInfo sub{};
                            sub.sType = VK_STRUCTURE_TYPE_SUBMIT_INFO;
                            sub.waitSemaphoreCount = cur_wait_cnt;
                            sub.pWaitSemaphores = (cur_wait_cnt > 0) ? cur_wait_ptr : nullptr;
                            sub.pWaitDstStageMask = stages.empty() ? nullptr : stages.data();
                            sub.commandBufferCount = 1;
                            sub.pCommandBuffers = &slot.cmd;
                            sub.signalSemaphoreCount = 1;
                            sub.pSignalSemaphores = &img_sem;
                            if (g_vk.procs.queue_submit(queue, 1, &sub, slot.fence) == VK_SUCCESS) {
                                slot.submitted = true;
                                if (img_idx < g_vk.image_in_flight_fences.size()) {
                                    g_vk.image_in_flight_fences[img_idx] = slot.fence;
                                }
                                chained_sem = img_sem;
                                cur_wait_cnt = 1;
                                cur_wait_ptr = &chained_sem;
                                mod_info.waitSemaphoreCount = 1;
                                mod_info.pWaitSemaphores = &chained_sem;
                            }
                        }
                    }
                }

                if (want_shot && shot.include_overlay) {
                    const VkSemaphore post_sig =
                        (cur_wait_cnt == 1 && cur_wait_ptr && cur_wait_ptr[0] == g_vk.image_done_sems[img_idx])
                            ? g_vk.image_copy_sems[img_idx]
                            : g_vk.image_done_sems[img_idx];
                    if (capture_swapchain_image_locked(queue, g_vk.swap_images[img_idx], shot.request_id, cur_wait_cnt, cur_wait_ptr, post_sig)) {
                        chained_sem = post_sig;
                        mod_info.waitSemaphoreCount = 1;
                        mod_info.pWaitSemaphores = &chained_sem;
                    }
                }
                if (chained_sem != VK_NULL_HANDLE) {
                    // Increment while holding g_vk.mutex so vulkan_shutdown() cannot destroy
                    // image_done_sems/image_copy_sems before vkQueuePresentKHR finishes (AUD-N008).
                    g_vk_present_inflight.fetch_add(1, std::memory_order_acq_rel);
                    present_guard.active = true;
                }
            }
        }
    }

    const VkResult res = fn(queue, &mod_info);
    if (res == VK_ERROR_DEVICE_LOST) {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        teardown_device_locked(true);
    }
    return res;
}

PFN_vkVoidFunction VKAPI_CALL wrap_gdpa(VkDevice dev, const char* name);
PFN_vkVoidFunction VKAPI_CALL wrap_gipa(VkInstance inst, const char* name);

bool is_our_wrapper(const void* addr) noexcept {
    if (!addr) return false;
    return addr == reinterpret_cast<const void*>(&wrap_gipa) ||
           addr == reinterpret_cast<const void*>(&wrap_gdpa) ||
           addr == reinterpret_cast<const void*>(&wrap_create_instance) ||
           addr == reinterpret_cast<const void*>(&wrap_create_device) ||
           addr == reinterpret_cast<const void*>(&wrap_destroy_device) ||
           addr == reinterpret_cast<const void*>(&wrap_get_device_queue) ||
           addr == reinterpret_cast<const void*>(&wrap_get_device_queue2) ||
           addr == reinterpret_cast<const void*>(&wrap_create_win32_surface) ||
           addr == reinterpret_cast<const void*>(&wrap_destroy_surface) ||
           addr == reinterpret_cast<const void*>(&wrap_create_swapchain) ||
           addr == reinterpret_cast<const void*>(&wrap_destroy_swapchain) ||
           addr == reinterpret_cast<const void*>(&wrap_queue_present) ||
           is_tracked_stub(addr);
}

PFN_vkVoidFunction maybe_wrap(VkDevice dev, const char* name, PFN_vkVoidFunction real) {
    if (!name || !real) return real;
    const bool real_is_ours = is_our_wrapper(reinterpret_cast<const void*>(real));
    auto bind = [real, real_is_ours](std::atomic<void*>& slot, PFN_vkVoidFunction wrapper) -> PFN_vkVoidFunction {
        if (!real_is_ours) {
            slot.store(reinterpret_cast<void*>(real), std::memory_order_release);
        }
        pin_self_module_once();
        return wrapper;
    };
    auto bind_dev = [dev, real, real_is_ours](auto member_ptr, std::atomic<void*>& fallback, PFN_vkVoidFunction wrapper) -> PFN_vkVoidFunction {
        if (!real_is_ours) {
            if (dev != VK_NULL_HANDLE) {
                std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
                g_vk.device_dispatch[handle_key(dev)].*member_ptr =
                    reinterpret_cast<std::remove_reference_t<decltype(g_vk.device_dispatch[0].*member_ptr)>>(real);
            } else {
                fallback.store(reinterpret_cast<void*>(real), std::memory_order_release);
            }
        }
        pin_self_module_once();
        return wrapper;
    };
    if (std::strcmp(name, "vkCreateInstance") == 0) return bind(g_vk.real_create_instance, reinterpret_cast<PFN_vkVoidFunction>(&wrap_create_instance));
    if (std::strcmp(name, "vkCreateDevice") == 0) return bind(g_vk.real_create_device, reinterpret_cast<PFN_vkVoidFunction>(&wrap_create_device));
    if (std::strcmp(name, "vkDestroyDevice") == 0) return bind_dev(&VkDeviceDispatch::destroy_device, g_vk.real_destroy_device, reinterpret_cast<PFN_vkVoidFunction>(&wrap_destroy_device));
    if (std::strcmp(name, "vkGetDeviceQueue") == 0) return bind_dev(&VkDeviceDispatch::get_queue, g_vk.real_get_device_queue, reinterpret_cast<PFN_vkVoidFunction>(&wrap_get_device_queue));
    if (std::strcmp(name, "vkGetDeviceQueue2") == 0) return bind_dev(&VkDeviceDispatch::get_queue2, g_vk.real_get_device_queue2, reinterpret_cast<PFN_vkVoidFunction>(&wrap_get_device_queue2));
    if (std::strcmp(name, "vkCreateWin32SurfaceKHR") == 0) return bind(g_vk.real_create_win32_surface, reinterpret_cast<PFN_vkVoidFunction>(&wrap_create_win32_surface));
    if (std::strcmp(name, "vkDestroySurfaceKHR") == 0) return bind(g_vk.real_destroy_surface, reinterpret_cast<PFN_vkVoidFunction>(&wrap_destroy_surface));
    if (std::strcmp(name, "vkGetPhysicalDeviceSurfaceCapabilitiesKHR") == 0) {
        if (!real_is_ours) {
            g_vk.real_surface_caps.store(reinterpret_cast<void*>(real), std::memory_order_release);
        }
        return real;
    }
    if (std::strcmp(name, "vkCreateSwapchainKHR") == 0) return bind_dev(&VkDeviceDispatch::create_swapchain, g_vk.real_create_swapchain, reinterpret_cast<PFN_vkVoidFunction>(&wrap_create_swapchain));
    if (std::strcmp(name, "vkDestroySwapchainKHR") == 0) return bind_dev(&VkDeviceDispatch::destroy_swapchain, g_vk.real_destroy_swapchain, reinterpret_cast<PFN_vkVoidFunction>(&wrap_destroy_swapchain));
    if (std::strcmp(name, "vkQueuePresentKHR") == 0) return bind_dev(&VkDeviceDispatch::queue_present, g_vk.real_queue_present, reinterpret_cast<PFN_vkVoidFunction>(&wrap_queue_present));
    if (std::strcmp(name, "vkGetDeviceProcAddr") == 0) return bind_dev(&VkDeviceDispatch::gdpa, g_vk.real_gdpa, reinterpret_cast<PFN_vkVoidFunction>(&wrap_gdpa));
    if (std::strcmp(name, "vkGetInstanceProcAddr") == 0) {
        pin_self_module_once();
        return reinterpret_cast<PFN_vkVoidFunction>(&wrap_gipa);
    }
    return real;
}

PFN_vkVoidFunction VKAPI_CALL wrap_gipa(VkInstance inst, const char* name) {
    if (inst != VK_NULL_HANDLE) {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        if (g_vk.instance == VK_NULL_HANDLE) {
            g_vk.instance = inst;
        }
    }
    auto fn = reinterpret_cast<PFN_vkGetInstanceProcAddr>(g_vk.real_gipa.load(std::memory_order_acquire));
    PFN_vkVoidFunction res = fn ? maybe_wrap(VK_NULL_HANDLE, name, fn(inst, name)) : nullptr;
    if (res && name && is_our_wrapper(reinterpret_cast<const void*>(res)) &&
        !g_vk_logged_gipa.exchange(true, std::memory_order_acq_rel)) {
        logger_logf("INFO", "[OVERLAY] Vulkan wrap_gipa active (inst=0x%llX, first=%s)",
                    static_cast<unsigned long long>(handle_key(inst)),
                    name);
    }
    return res;
}

PFN_vkVoidFunction VKAPI_CALL wrap_gdpa(VkDevice dev, const char* name) {
    PFN_vkGetDeviceProcAddr fn = nullptr;
    {
        std::lock_guard<std::mutex> dl(g_vk.dispatch_mutex);
        auto it = g_vk.device_dispatch.find(handle_key(dev));
        if (it != g_vk.device_dispatch.end()) fn = it->second.gdpa;
    }
    if (!fn) fn = reinterpret_cast<PFN_vkGetDeviceProcAddr>(g_vk.real_gdpa.load(std::memory_order_acquire));
    return fn ? maybe_wrap(dev, name, fn(dev, name)) : nullptr;
}

// Allocates a `jmp [rip+0]; dq target` stub within +2 GB above `base` (PE export RVAs are 32-bit unsigned).
uintptr_t alloc_near_stub_above(uintptr_t base, uintptr_t target) {
    uintptr_t at = (base + 0x100000ull) & ~0xFFFFull;
    const uintptr_t limit = base + 0x70000000ull;
    while (at < limit) {
        void* p = VirtualAlloc(reinterpret_cast<void*>(at), 0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
        if (p) {
            auto* b = static_cast<uint8_t*>(p);
            b[0] = 0xFF; b[1] = 0x25; b[2] = 0; b[3] = 0; b[4] = 0; b[5] = 0;
            std::memcpy(b + 6, &target, sizeof(target));
            FlushInstructionCache(GetCurrentProcess(), p, 14);
            return reinterpret_cast<uintptr_t>(p);
        }
        at += 0x10000ull;
    }
    return 0;
}

// Redirects a PE export-table entry (Wine's Vulkan thunks are too short for 14-byte inline detours).
// The original is release-stored into real_out (if null) before the entry is redirected: a thread
// can resolve the export and call the wrapper, which acquire-loads it, the moment the entry changes.
bool patch_pe_export(HMODULE mod, const char* export_name, void* replacement, std::atomic<void*>& real_out) {
    const auto base = reinterpret_cast<uintptr_t>(mod);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + static_cast<size_t>(dos->e_lfanew));
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
    const IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    if (dir.VirtualAddress == 0 || dir.Size == 0) return false;

    const auto* exp = reinterpret_cast<const IMAGE_EXPORT_DIRECTORY*>(base + dir.VirtualAddress);
    const auto* names = reinterpret_cast<const uint32_t*>(base + exp->AddressOfNames);
    const auto* ordinals = reinterpret_cast<const uint16_t*>(base + exp->AddressOfNameOrdinals);
    auto* funcs = reinterpret_cast<uint32_t*>(base + exp->AddressOfFunctions);

    for (uint32_t i = 0; i < exp->NumberOfNames; ++i) {
        const auto* n = reinterpret_cast<const char*>(base + names[i]);
        if (std::strcmp(n, export_name) != 0) continue;

        uint32_t* slot = &funcs[ordinals[i]];
        const uint32_t orig_rva = *slot;
        uintptr_t original = base + orig_rva;
        const uintptr_t exp_start = base + dir.VirtualAddress;
        const uintptr_t exp_end = exp_start + dir.Size;
        if (original >= exp_start && original < exp_end) {
            // Wine/Proton forwarder string e.g. "winevulkan.vkGetInstanceProcAddr".
            const std::string fwd(reinterpret_cast<const char*>(original));
            const size_t dot = fwd.find('.');
            if (dot == std::string::npos) return false;
            const std::string dll_name = fwd.substr(0, dot) + ".dll";
            const std::string fn_name = fwd.substr(dot + 1);
            HMODULE target_mod = LoadLibraryA(dll_name.c_str());
            if (!target_mod) return false;
            original = reinterpret_cast<uintptr_t>(GetProcAddress(target_mod, fn_name.c_str()));
            if (!original) return false;
            logger_logf("INFO", "[OVERLAY] Vulkan forwarder %s -> 0x%llX", fwd.c_str(), static_cast<unsigned long long>(original));
        }

        if (is_our_wrapper(reinterpret_cast<const void*>(original))) {
            return false;
        }

        const uintptr_t stub = alloc_near_stub_above(base, reinterpret_cast<uintptr_t>(replacement));
        if (!stub || stub <= base || (stub - base) > 0xFFFFFFFFull) return false;
        const auto rva = static_cast<uint32_t>(stub - base);

        DWORD old_prot = 0;
        if (!VirtualProtect(slot, sizeof(uint32_t), PAGE_READWRITE, &old_prot)) {
            VirtualFree(reinterpret_cast<void*>(stub), 0, MEM_RELEASE);
            return false;
        }
        // Record stub and publish the original before redirecting the export RVA so concurrent
        // resolvers recognize the stub and wrappers never read a null real target.
        track_stub_address(stub);
        store_real_if_null(real_out, reinterpret_cast<void*>(original));
        std::atomic_ref<uint32_t>(*slot).store(rva, std::memory_order_release);
        DWORD ignored = 0;
        VirtualProtect(slot, sizeof(uint32_t), old_prot, &ignored);
        // Pin module immediately because GetProcAddress may hand out the stub before any wrapper executes.
        pin_self_module_once();
        g_vk.patched_exports.push_back(PatchedExport{mod, slot, orig_rva, reinterpret_cast<void*>(stub)});
        return true;
    }
    return false;
}

struct VkHookSpec {
    const char*        name;
    void*              wrapper;
    std::atomic<void*>* real_slot;
};

const std::vector<VkHookSpec>& vk_hook_specs() {
    static const std::vector<VkHookSpec> specs = {
        {"vkGetInstanceProcAddr", reinterpret_cast<void*>(&wrap_gipa),                 &g_vk.real_gipa},
        {"vkGetDeviceProcAddr",   reinterpret_cast<void*>(&wrap_gdpa),                 &g_vk.real_gdpa},
        {"vkCreateInstance",      reinterpret_cast<void*>(&wrap_create_instance),      &g_vk.real_create_instance},
        {"vkCreateDevice",        reinterpret_cast<void*>(&wrap_create_device),        &g_vk.real_create_device},
        {"vkDestroyDevice",       reinterpret_cast<void*>(&wrap_destroy_device),       &g_vk.real_destroy_device},
        {"vkGetDeviceQueue",      reinterpret_cast<void*>(&wrap_get_device_queue),     &g_vk.real_get_device_queue},
        {"vkGetDeviceQueue2",     reinterpret_cast<void*>(&wrap_get_device_queue2),    &g_vk.real_get_device_queue2},
        {"vkCreateWin32SurfaceKHR", reinterpret_cast<void*>(&wrap_create_win32_surface), &g_vk.real_create_win32_surface},
        {"vkDestroySurfaceKHR",   reinterpret_cast<void*>(&wrap_destroy_surface),      &g_vk.real_destroy_surface},
        {"vkCreateSwapchainKHR",  reinterpret_cast<void*>(&wrap_create_swapchain),     &g_vk.real_create_swapchain},
        {"vkDestroySwapchainKHR", reinterpret_cast<void*>(&wrap_destroy_swapchain),    &g_vk.real_destroy_swapchain},
        {"vkQueuePresentKHR",     reinterpret_cast<void*>(&wrap_queue_present),        &g_vk.real_queue_present},
    };
    return specs;
}

size_t patch_all_vulkan_exports(HMODULE mod, const char* label) {
    size_t count = 0;
    for (const auto& spec : vk_hook_specs()) {
        if (patch_pe_export(mod, spec.name, spec.wrapper, *spec.real_slot)) {
            ++count;
        }
    }
    if (count > 0) {
        logger_logf("INFO", "[OVERLAY] Vulkan PE export-table hooks armed (%s base=0x%llX, exports=%zu)",
                    label,
                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(mod)),
                    count);
    }
    return count;
}

bool eq_ignore_case(const char* a, const char* b) noexcept {
    if (!a || !b) return false;
    while (*a && *b) {
        const char ca = (*a >= 'A' && *a <= 'Z') ? static_cast<char>(*a + ('a' - 'A')) : *a;
        const char cb = (*b >= 'A' && *b <= 'Z') ? static_cast<char>(*b + ('a' - 'A')) : *b;
        if (ca != cb) return false;
        ++a;
        ++b;
    }
    return *a == '\0' && *b == '\0';
}

size_t patch_module_vulkan_iat(HMODULE mod, const char* label) {
    if (!mod) return 0;
    const auto base = reinterpret_cast<uintptr_t>(mod);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return 0;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + static_cast<size_t>(dos->e_lfanew));
    if (nt->Signature != IMAGE_NT_SIGNATURE) return 0;
    const IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (dir.VirtualAddress == 0 || dir.Size == 0) return 0;

    size_t patched = 0;
    const auto* desc = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
    for (; desc->Name != 0; ++desc) {
        const auto* dll_name = reinterpret_cast<const char*>(base + desc->Name);
        if (!eq_ignore_case(dll_name, "vulkan-1.dll") && !eq_ignore_case(dll_name, "winevulkan.dll")) {
            continue;
        }
        const uint32_t orig_rva = desc->OriginalFirstThunk ? desc->OriginalFirstThunk : desc->FirstThunk;
        if (orig_rva == 0 || desc->FirstThunk == 0) continue;
        const auto* int_thunk = reinterpret_cast<const IMAGE_THUNK_DATA64*>(base + orig_rva);
        auto* iat_thunk = reinterpret_cast<IMAGE_THUNK_DATA64*>(base + desc->FirstThunk);
        for (; int_thunk->u1.AddressOfData != 0; ++int_thunk, ++iat_thunk) {
            if (IMAGE_SNAP_BY_ORDINAL64(int_thunk->u1.Ordinal)) continue;
            const auto* ibn = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + int_thunk->u1.AddressOfData);
            const auto* fn_name = reinterpret_cast<const char*>(ibn->Name);
            for (const auto& spec : vk_hook_specs()) {
                if (std::strcmp(fn_name, spec.name) != 0) continue;
                auto** slot = reinterpret_cast<void**>(&iat_thunk->u1.Function);
                void* cur = *slot;
                if (is_our_wrapper(cur)) break;
                DWORD old_prot = 0;
                if (VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old_prot)) {
                    store_real_if_null(*spec.real_slot, cur);
                    std::atomic_ref<void*>(*slot).store(spec.wrapper, std::memory_order_release);
                    DWORD ignored = 0;
                    VirtualProtect(slot, sizeof(void*), old_prot, &ignored);
                    pin_self_module_once();
                    g_vk.patched_iat.push_back(PatchedIat{mod, slot, cur});
                    ++patched;
                }
                break;
            }
        }
    }
    if (patched > 0) {
        logger_logf("INFO", "[OVERLAY] Vulkan IAT hooks armed (%s, entries=%zu)", label, patched);
    }
    return patched;
}

} // namespace

bool vulkan_patch_pe_export_for_test(void* module, const char* export_name, void* replacement, std::atomic<void*>& real_out) {
    std::lock_guard<std::mutex> lock(g_vk.mutex);
    return patch_pe_export(static_cast<HMODULE>(module), export_name, replacement, real_out);
}

bool vulkan_try_install_hooks() {
    if (g_vk_shutting_down.load(std::memory_order_acquire)) {
        return false;
    }
    std::unique_lock<std::mutex> lifecycle_lock(g_vk_lifecycle_mutex, std::try_to_lock);
    if (!lifecycle_lock.owns_lock() || g_vk_shutting_down.load(std::memory_order_acquire)) {
        return false;
    }
    std::lock_guard<std::mutex> lock(g_vk.mutex);
    g_vk_stopping.store(false, std::memory_order_release);

    if (!g_vk.exports_patched) {
        // Load vulkan-1.dll proactively only if present on system (harmless when PoE chooses DX12).
        HMODULE mod = GetModuleHandleW(L"vulkan-1.dll");
        if (!mod) {
            mod = LoadLibraryW(L"vulkan-1.dll");
        }
        if (!mod) return false;

        if (void* caps = reinterpret_cast<void*>(GetProcAddress(mod, "vkGetPhysicalDeviceSurfaceCapabilitiesKHR"))) {
            store_real_if_null(g_vk.real_surface_caps, caps);
        }

        const size_t n = patch_all_vulkan_exports(mod, "vulkan-1.dll");
        if (n == 0 || g_vk.real_gipa.load(std::memory_order_acquire) == nullptr) {
            return false;
        }
        g_vk.exports_patched = true;
    }

    // Patch winevulkan.dll exports too (after vulkan-1.dll captured the true originals) so direct
    // GetProcAddress(winevulkan.dll, ...) calls are also intercepted without double-hooking.
    if (!g_vk.winevulkan_exports_patched) {
        if (HMODULE wv = GetModuleHandleW(L"winevulkan.dll")) {
            patch_all_vulkan_exports(wv, "winevulkan.dll");
            g_vk.winevulkan_exports_patched = true;
        }
    }

    if (!g_vk.exe_iat_patched) {
        patch_module_vulkan_iat(GetModuleHandleW(nullptr), "Game.exe");
        g_vk.exe_iat_patched = true;
    }

    if (!g_vk.streamline_iat_patched) {
        if (HMODULE sl = GetModuleHandleW(L"sl.interposer.dll")) {
            logger_logf("INFO", "[OVERLAY] Detected NVIDIA Streamline sl.interposer.dll (base=0x%llX)",
                        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(sl)));
            patch_module_vulkan_iat(sl, "sl.interposer.dll");
            g_vk.streamline_iat_patched = true;
        }
    }

    return g_vk.exports_patched;
}

struct ScopedModuleSlotPin {
    HMODULE mod = nullptr;
    bool    valid = false;

    ScopedModuleSlotPin(HMODULE expected_mod, const void* slot, size_t size) noexcept {
        if (!slot || size == 0) return;
        HMODULE cur_mod = nullptr;
        // Acquire a real temporary module reference (without UNCHANGED_REFCOUNT) so the target
        // DLL cannot be unmapped between validation and VirtualProtect/slot restore (AUD-N012).
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                reinterpret_cast<LPCWSTR>(slot),
                &cur_mod) ||
            cur_mod == nullptr) {
            return;
        }
        mod = cur_mod;
        if (expected_mod != nullptr && cur_mod != expected_mod) {
            return;
        }
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(slot, &mbi, sizeof(mbi)) == 0 || mbi.State != MEM_COMMIT) {
            return;
        }
        const auto base = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
        const auto addr = reinterpret_cast<uintptr_t>(slot);
        valid = (addr >= base && (addr - base) + size <= mbi.RegionSize);
    }

    ~ScopedModuleSlotPin() noexcept {
        if (mod != nullptr) {
            FreeLibrary(mod);
        }
    }

    ScopedModuleSlotPin(const ScopedModuleSlotPin&) = delete;
    ScopedModuleSlotPin& operator=(const ScopedModuleSlotPin&) = delete;
};

void vulkan_shutdown() {
    g_vk_shutting_down.store(true, std::memory_order_release);
    std::lock_guard<std::mutex> lifecycle_lock(g_vk_lifecycle_mutex);
    struct ClearShuttingDown {
        ~ClearShuttingDown() noexcept {
            g_vk_shutting_down.store(false, std::memory_order_release);
        }
    } clear_shutting_down;

    std::vector<PatchedIat> iats_to_restore;
    std::vector<PatchedExport> exports_to_restore;
    {
        // Set g_vk_stopping under g_vk.mutex first so any wrap_queue_present() currently
        // inside g_vk.mutex finishes and increments g_vk_present_inflight before we drain,
        // and no later wrap_queue_present() can enter the render path (AUD-N008).
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        g_vk_stopping.store(true, std::memory_order_release);
        iats_to_restore.swap(g_vk.patched_iat);
        exports_to_restore.swap(g_vk.patched_exports);
    }

    // Restore patched IAT/export slots outside g_vk.mutex (and never under LdrpLoaderLock)
    // while holding a real temporary module reference across VirtualProtect + write.
    for (const auto& iat : iats_to_restore) {
        ScopedModuleSlotPin pin(iat.module, iat.slot, sizeof(void*));
        if (pin.valid) {
            DWORD old_prot = 0;
            if (VirtualProtect(iat.slot, sizeof(void*), PAGE_READWRITE, &old_prot)) {
                *iat.slot = iat.orig;
                DWORD ignored = 0;
                VirtualProtect(iat.slot, sizeof(void*), old_prot, &ignored);
            }
        }
    }
    for (const auto& pe : exports_to_restore) {
        ScopedModuleSlotPin pin(pe.module, pe.slot, sizeof(uint32_t));
        if (pin.valid) {
            DWORD old_prot = 0;
            if (VirtualProtect(pe.slot, sizeof(uint32_t), PAGE_READWRITE, &old_prot)) {
                *pe.slot = pe.orig_rva;
                DWORD ignored = 0;
                VirtualProtect(pe.slot, sizeof(uint32_t), old_prot, &ignored);
            }
        }
        // Keep stub pages alive: callers that already resolved GetProcAddress may still jump through them.
    }

    // Drain any in-flight vkQueuePresentKHR that holds our chained wait semaphore before
    // tearing down swapchain semaphores (AUD-N008).
    for (int i = 0; i < 200 && g_vk_present_inflight.load(std::memory_order_acquire) > 0; ++i) {
        Sleep(1);
    }

    bool present_still_inflight = false;
    {
        std::lock_guard<std::mutex> lock(g_vk.mutex);
        // Re-check g_vk_present_inflight after re-acquiring g_vk.mutex so we never act on a stale snapshot.
        present_still_inflight = g_vk_present_inflight.load(std::memory_order_acquire) > 0;
        g_vk.exports_patched = false;
        g_vk.winevulkan_exports_patched = false;
        g_vk.exe_iat_patched = false;
        g_vk.streamline_iat_patched = false;
        g_vk.logged_unknown_queue = false;
        g_vk.logged_init_wait = false;
        g_vk_logged_gipa.store(false, std::memory_order_release);
        g_vk_logged_create_inst.store(false, std::memory_order_release);
        g_vk_logged_create_dev.store(false, std::memory_order_release);
        g_vk_logged_queue.store(false, std::memory_order_release);
        g_vk_logged_surface.store(false, std::memory_order_release);
        g_vk_logged_swapchain.store(false, std::memory_order_release);
        g_vk_logged_present.store(false, std::memory_order_release);
        // If vkQueuePresentKHR is still in flight after the drain window, treat as device_lost so we
        // never vkDestroySemaphore while the driver is still consuming our wait semaphore.
        teardown_device_locked(present_still_inflight);
        g_vk.device = VK_NULL_HANDLE;
        g_vk.phys_dev = VK_NULL_HANDLE;
        g_vk.swapchain = VK_NULL_HANDLE;
        g_vk.instance = VK_NULL_HANDLE;
        g_vk.failed = false;
    }

    if (present_still_inflight) {
        pin_self_module_once();
    }
}

bool vulkan_is_active() noexcept {
    return g_vk_active.load(std::memory_order_acquire);
}

} // namespace nativemods::overlay

#else

namespace nativemods::overlay {
bool vulkan_try_install_hooks() { return false; }
void vulkan_shutdown() {}
bool vulkan_is_active() noexcept { return false; }
bool vulkan_patch_pe_export_for_test(void*, const char*, void*, std::atomic<void*>&) { return false; }
} // namespace nativemods::overlay

#endif
