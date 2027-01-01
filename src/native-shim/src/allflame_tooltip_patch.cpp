#include "allflame_tooltip_patch.hpp"

#include "address_table.hpp"
#include "hook_engine.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <cctype>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>

#if defined(_WIN32)
#  ifndef WIN32_LEAN_AND_MEAN
#    define WIN32_LEAN_AND_MEAN
#  endif
#  include <windows.h>
#endif

namespace nativemods::allflame_tooltip_patch {

namespace {

constexpr const char* kDisableEnvName = "LECE_DISABLE_ALLFLAME_TOOLTIP_FIX";

std::mutex g_mutex;
uint64_t   g_patched_addr = 0ull;
uint8_t    g_orig_bytes[HookEngine::kMaxCodePatchLength] = {};
uint8_t    g_patched_bytes[HookEngine::kMaxCodePatchLength] = {};
uint32_t   g_patch_len = 0u;

enum class ApplyResult {
    Ok,
    InvalidArgs,
    ExpectedByteInvalid,
    Unreadable,
    BytesMismatch,
    PatchFailed,
    NotSupported,
};

template <typename... Args>
void safe_logf(const char* level, const char* fmt, Args... args) noexcept {
    try {
        logger_logf(level, fmt, args...);
    } catch (...) {
    }
}

const char* apply_result_reason(ApplyResult r) noexcept {
    switch (r) {
    case ApplyResult::Ok:                  return "ok";
    case ApplyResult::InvalidArgs:         return "invalid target or address overflow";
    case ApplyResult::ExpectedByteInvalid: return "expected bytes pattern invalid";
    case ApplyResult::Unreadable:          return "target memory unreadable";
    case ApplyResult::BytesMismatch:       return "expected bytes mismatch";
    case ApplyResult::PatchFailed:         return "HookEngine::patch_code failed";
    case ApplyResult::NotSupported:        return "code patching not supported on platform";
    }
    return "unknown error";
}

bool env_truthy(const char* raw) noexcept {
    if (!raw) return false;
    while (*raw != '\0' && std::isspace(static_cast<unsigned char>(*raw))) {
        ++raw;
    }
    const char* end = raw + std::strlen(raw);
    while (end > raw && std::isspace(static_cast<unsigned char>(end[-1]))) {
        --end;
    }
    const size_t len = static_cast<size_t>(end - raw);
    if (len == 0u) return false;
    if (len == 1u) return raw[0] == '1';
    auto eq_ci = [raw, len](std::string_view lit) noexcept -> bool {
        if (len != lit.size()) return false;
        for (size_t i = 0; i < len; ++i) {
            if (std::tolower(static_cast<unsigned char>(raw[i])) != lit[i]) {
                return false;
            }
        }
        return true;
    };
    return eq_ci("true") || eq_ci("on") || eq_ci("yes");
}

int hex_nibble(char c) noexcept {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

bool decode_expected_bytes(
    const char* expected_bytes_hex,
    uint8_t     (&out_orig)[HookEngine::kMaxCodePatchLength],
    uint32_t&   out_len) noexcept {
    if (!expected_bytes_hex) return false;
    const size_t hex_len = std::strlen(expected_bytes_hex);
    if (hex_len < (kPatchByteOffset + 1u) * 2u || (hex_len % 2u) != 0u) {
        return false;
    }
    const size_t byte_len = hex_len / 2u;
    if (byte_len > HookEngine::kMaxCodePatchLength) {
        return false;
    }
    for (size_t i = 0; i < byte_len; ++i) {
        const int hi = hex_nibble(expected_bytes_hex[i * 2u]);
        const int lo = hex_nibble(expected_bytes_hex[i * 2u + 1u]);
        if (hi < 0 || lo < 0) return false;
        out_orig[i] = static_cast<uint8_t>((hi << 4) | lo);
    }
    if (out_orig[kPatchByteOffset] != kExpectedOrigByte) {
        return false;
    }
    out_len = static_cast<uint32_t>(byte_len);
    return true;
}

ApplyResult apply_patch_at_detail(
    uint64_t    target,
    const char* expected_bytes_hex,
    uint8_t     (&out_orig)[HookEngine::kMaxCodePatchLength],
    uint8_t     (&out_patched)[HookEngine::kMaxCodePatchLength],
    uint32_t&   out_len) noexcept {
    if (target == 0ull || !expected_bytes_hex) {
        return ApplyResult::InvalidArgs;
    }
    if (!decode_expected_bytes(expected_bytes_hex, out_orig, out_len)) {
        return ApplyResult::ExpectedByteInvalid;
    }
    if (out_len > UINT64_MAX - target || kPatchByteOffset > UINT64_MAX - target) {
        return ApplyResult::InvalidArgs;
    }
    std::memcpy(out_patched, out_orig, out_len);
    out_patched[kPatchByteOffset] = kPatchedSignedByte;

    if (!ptr_readable_cached(reinterpret_cast<const void*>(static_cast<uintptr_t>(target)), out_len)) {
        return ApplyResult::Unreadable;
    }
    nm_status_t verify_status = NM_ERR_BYTE_MISMATCH;
    const bool guarded_ok = guarded_access([&] {
        verify_status = verify_memory_bytes(target, expected_bytes_hex);
    });
    if (!guarded_ok) {
        return ApplyResult::Unreadable;
    }
    if (verify_status != NM_OK) {
        return ApplyResult::BytesMismatch;
    }
#if defined(_WIN32)
    nm_code_patch_t patch{};
    patch.address = target;
    patch.expected = out_orig;
    patch.bytes = out_patched;
    patch.length = out_len;
    // Wine/Proton clients fail closed: HookEngine::patch_code returns NM_ERR_NOT_SUPPORTED_ON_PLATFORM,
    // so the runtime patch is skipped cleanly with a warning log.
    const nm_status_t patch_status = HookEngine::patch_code(&patch, 1u);
    if (patch_status == NM_ERR_BYTE_MISMATCH) {
        return ApplyResult::BytesMismatch;
    }
    if (patch_status == NM_ERR_NOT_SUPPORTED_ON_PLATFORM) {
        return ApplyResult::NotSupported;
    }
    if (patch_status != NM_OK) {
        return ApplyResult::PatchFailed;
    }
    return ApplyResult::Ok;
#else
    // Host-side Linux tests use writable buffers; HookEngine::patch_code is Windows-only.
    auto* patch_dst = reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(target + kPatchByteOffset));
    if (!guarded_access([patch_dst] { *patch_dst = kPatchedSignedByte; })) {
        return ApplyResult::PatchFailed;
    }
    __builtin___clear_cache(reinterpret_cast<char*>(patch_dst), reinterpret_cast<char*>(patch_dst) + 1u);
    return ApplyResult::Ok;
#endif
}

bool install_at_locked(uint64_t target, const char* expected_bytes_hex, uint64_t log_rva) noexcept {
    if (g_patched_addr != 0ull) {
        return true;
    }
    uint8_t orig_bytes[HookEngine::kMaxCodePatchLength] = {};
    uint8_t patched_bytes[HookEngine::kMaxCodePatchLength] = {};
    uint32_t patch_len = 0u;
    const ApplyResult res = apply_patch_at_detail(
        target, expected_bytes_hex, orig_bytes, patched_bytes, patch_len);
    if (res != ApplyResult::Ok) {
        safe_logf(
            "WARN",
            "[TOOLTIP] Allflame Ember tooltip fix skipped (%s at RVA 0x%llx)",
            apply_result_reason(res),
            static_cast<unsigned long long>(log_rva));
        return false;
    }
    g_patched_addr = target + kPatchByteOffset;
    std::memcpy(g_orig_bytes, orig_bytes, patch_len);
    std::memcpy(g_patched_bytes, patched_bytes, patch_len);
    g_patch_len = patch_len;
    safe_logf(
        "INFO",
        "[TOOLTIP] Allflame Ember tooltip fix applied at RVA 0x%llx "
        "(0x%02x -> 0x%02x; %s=1 to opt out)",
        static_cast<unsigned long long>(log_rva + kPatchByteOffset),
        static_cast<unsigned>(kExpectedOrigByte),
        static_cast<unsigned>(kPatchedSignedByte),
        kDisableEnvName);
    return true;
}

void clear_patch_state_locked() noexcept {
    g_patched_addr = 0ull;
    std::memset(g_orig_bytes, 0, sizeof(g_orig_bytes));
    std::memset(g_patched_bytes, 0, sizeof(g_patched_bytes));
    g_patch_len = 0u;
}

} // namespace

bool disabled_by_env() noexcept {
#if defined(_WIN32)
    char stack_buf[64] = {};
    const DWORD n = GetEnvironmentVariableA(
        kDisableEnvName, stack_buf, static_cast<DWORD>(sizeof(stack_buf)));
    if (n == 0u) return false;
    if (n < sizeof(stack_buf)) {
        return env_truthy(stack_buf);
    }
    try {
        std::string heap_buf(n, '\0');
        const DWORD n2 = GetEnvironmentVariableA(kDisableEnvName, heap_buf.data(), n);
        if (n2 == 0u || n2 >= n) return false;
        return env_truthy(heap_buf.c_str());
    } catch (...) {
        return false;
    }
#else
    return env_truthy(std::getenv(kDisableEnvName));
#endif
}

bool apply_patch_at(uint64_t target, const char* expected_bytes_hex) noexcept {
    uint8_t orig_bytes[HookEngine::kMaxCodePatchLength] = {};
    uint8_t patched_bytes[HookEngine::kMaxCodePatchLength] = {};
    uint32_t patch_len = 0u;
    return apply_patch_at_detail(
               target, expected_bytes_hex, orig_bytes, patched_bytes, patch_len) == ApplyResult::Ok;
}

bool install(nm_build_id_t build_id, uint64_t image_base) noexcept {
    if (disabled_by_env()) {
        safe_logf(
            "INFO",
            "[TOOLTIP] Allflame Ember tooltip fix disabled via %s",
            kDisableEnvName);
        return false;
    }
    if (build_id == NM_BUILD_UNKNOWN || build_id == NM_BUILD_SYNTHETIC || image_base == 0ull) {
        return false;
    }

    try {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (g_patched_addr != 0ull) {
            return true;
        }

        const EmbeddedSymbol* sym = find_symbol(build_id, kSymbolName);
        if (!sym || sym->rva == 0ull || sym->status == NM_SYM_STATUS_UNVERIFIED || !sym->expected_bytes_hex) {
            safe_logf("INFO", "[TOOLTIP] Allflame Ember tooltip fix skipped (symbol unverified on active build)");
            return false;
        }
        if (sym->rva > UINT64_MAX - image_base) {
            safe_logf(
                "WARN",
                "[TOOLTIP] Allflame Ember tooltip fix skipped (image_base + RVA overflow)");
            return false;
        }

        const uint64_t target = image_base + sym->rva;
        return install_at_locked(target, sym->expected_bytes_hex, sym->rva);
    } catch (...) {
        return false;
    }
}

bool uninstall() noexcept {
    try {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (g_patched_addr == 0ull) {
            return true;
        }
        auto* patch_dst = reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(g_patched_addr));
        if (!ptr_readable_cached(patch_dst, 1u)) {
            safe_logf(
                "WARN",
                "[TOOLTIP] Failed to restore Allflame Ember tooltip byte at 0x%llx (unreadable)",
                static_cast<unsigned long long>(g_patched_addr));
            return false;
        }
        uint8_t cur = 0u;
        if (!guarded_access([patch_dst, &cur] { cur = *patch_dst; })) {
            safe_logf(
                "WARN",
                "[TOOLTIP] Failed to restore Allflame Ember tooltip byte at 0x%llx (read fault)",
                static_cast<unsigned long long>(g_patched_addr));
            return false;
        }
        if (cur == kExpectedOrigByte) {
            clear_patch_state_locked();
            return true;
        }
        if (cur != kPatchedSignedByte) {
            safe_logf(
                "WARN",
                "[TOOLTIP] Refusing to overwrite Allflame Ember tooltip byte at 0x%llx "
                "(found 0x%02x, expected 0x%02x)",
                static_cast<unsigned long long>(g_patched_addr),
                static_cast<unsigned>(cur),
                static_cast<unsigned>(kPatchedSignedByte));
            return false;
        }
#if defined(_WIN32)
        nm_code_patch_t patch{};
        patch.address = g_patched_addr - kPatchByteOffset;
        patch.expected = g_patched_bytes;
        patch.bytes = g_orig_bytes;
        patch.length = g_patch_len;
        const nm_status_t restore_status = HookEngine::patch_code(&patch, 1u);
        if (restore_status != NM_OK) {
            safe_logf(
                "WARN",
                "[TOOLTIP] Failed to restore Allflame Ember tooltip byte at 0x%llx (status=%d)",
                static_cast<unsigned long long>(g_patched_addr),
                static_cast<int>(restore_status));
            return false;
        }
#else
        if (!guarded_access([patch_dst] { *patch_dst = kExpectedOrigByte; })) {
            safe_logf(
                "WARN",
                "[TOOLTIP] Failed to restore Allflame Ember tooltip byte at 0x%llx",
                static_cast<unsigned long long>(g_patched_addr));
            return false;
        }
        __builtin___clear_cache(reinterpret_cast<char*>(patch_dst), reinterpret_cast<char*>(patch_dst) + 1u);
#endif
        clear_patch_state_locked();
        return true;
    } catch (...) {
        return false;
    }
}

bool install_at_for_tests(uint64_t target, const char* expected_bytes_hex) noexcept {
    try {
        std::lock_guard<std::mutex> lock(g_mutex);
        return install_at_locked(target, expected_bytes_hex, 0ull);
    } catch (...) {
        return false;
    }
}

} // namespace nativemods::allflame_tooltip_patch
