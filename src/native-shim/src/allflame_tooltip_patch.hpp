#pragma once

#include "nativemods_abi.h"

#include <cstddef>
#include <cstdint>

namespace nativemods::allflame_tooltip_patch {

// Verified 3.29.3d (build 328228) Allflame Ember tooltip format helper patch site.
// At RVA 0x2420f69: `mov qword ptr [rsp+0x30], 2` (`fmt::detail::type::uint_type`),
// followed by `lea rax, [rip+0x121ea1f]` pointing at `L"{:+d}%"` (RVA 0x363f998).
// Changing byte +5 (RVA 0x2420f6e) from 0x02 to 0x01 (`int_type`) matches signed sibling
// 0x142420260 and prevents uncaught `fmt::format_error` ("format specifier requires signed argument").
inline constexpr const char* kSymbolName = "patch.allflame_tooltip_signed_arg";
inline constexpr size_t      kPatchByteOffset = 5u;
inline constexpr uint8_t     kExpectedOrigByte = 0x02u;
inline constexpr uint8_t     kPatchedSignedByte = 0x01u;

// Returns true when LECE_DISABLE_ALLFLAME_TOOLTIP_FIX is set to a truthy value (1/true/on/yes).
bool disabled_by_env() noexcept;

// Fail-closed 1-byte patch at `target + kPatchByteOffset` (0x02 -> 0x01) after verifying
// `expected_bytes_hex` verbatim at `target` (via HookEngine::patch_code on Win64).
// Wine/Proton clients fail closed because HookEngine::patch_code returns NM_ERR_NOT_SUPPORTED_ON_PLATFORM.
bool apply_patch_at(uint64_t target, const char* expected_bytes_hex) noexcept;

// Installs the Allflame Ember tooltip fix for the active build when the symbol is verified,
// bytes match, and LECE_DISABLE_ALLFLAME_TOOLTIP_FIX is not set.
// Wine/Proton clients fail closed and skip this runtime patch.
bool install(nm_build_id_t build_id, uint64_t image_base) noexcept;

// Restores the original 0x02 byte if install() previously applied the patch in this process.
bool uninstall() noexcept;

// Test helper exercising the full install() state machine (mutex, g_patched_addr tracking,
// idempotency) against an arbitrary caller-supplied buffer.
bool install_at_for_tests(uint64_t target, const char* expected_bytes_hex) noexcept;

} // namespace nativemods::allflame_tooltip_patch
