#include "hook_engine.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <limits>
#include <new>
#include <string>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#else
#  include <fstream>
#  include <sys/mman.h>
#  include <unistd.h>
extern "C" void __register_frame(const void* begin);
extern "C" void __deregister_frame(const void* begin);
#endif

// clang-cl defines _MSC_VER but takes this GNU-style thunk too: the plain C call below drops float args/return.
#if defined(_WIN32) && defined(__x86_64__) && (defined(__GNUC__) || defined(__clang__))
extern "C" {
void nm_hook_invoke_original(void* orig_fn, nm_hook_context_t* ctx);
__asm__(
    ".att_syntax\n"
    ".text\n"
    ".globl nm_hook_invoke_original\n"
    ".def nm_hook_invoke_original; .scl 2; .type 32; .endef\n"
    ".seh_proc nm_hook_invoke_original\n"
    "nm_hook_invoke_original:\n"
    "    pushq %rbx\n"
    "    .seh_pushreg %rbx\n"
    "    subq $0x40, %rsp\n"
    "    .seh_stackalloc 0x40\n"
    "    .seh_endprologue\n"
    "    movq %rdx, %rbx\n"
    "    movq %rcx, %r10\n"
    "    movq 0x20(%rbx), %rax\n"
    "    movq %rax, 0x20(%rsp)\n"
    "    movq 0x28(%rbx), %rax\n"
    "    movq %rax, 0x28(%rsp)\n"
    "    movq 0x30(%rbx), %rax\n"
    "    movq %rax, 0x30(%rsp)\n"
    "    movq 0x38(%rbx), %rax\n"
    "    movq %rax, 0x38(%rsp)\n"
    "    movq 0x40(%rbx), %xmm0\n"
    "    movq 0x48(%rbx), %xmm1\n"
    "    movq 0x50(%rbx), %xmm2\n"
    "    movq 0x58(%rbx), %xmm3\n"
    "    movq 0x00(%rbx), %rcx\n"
    "    movq 0x08(%rbx), %rdx\n"
    "    movq 0x10(%rbx), %r8\n"
    "    movq 0x18(%rbx), %r9\n"
    "    callq *%r10\n"
    "    movq %rax, 0x60(%rbx)\n"
    "    movq %xmm0, 0x68(%rbx)\n"
    "    addq $0x40, %rsp\n"
    "    popq %rbx\n"
    "    retq\n"
    ".seh_endproc\n"
);
} // extern "C"
#elif !defined(_WIN32) && defined(__x86_64__)
extern "C" {
void nm_hook_invoke_original(void* orig_fn, nm_hook_context_t* ctx);
__asm__(
    ".text\n"
    ".globl nm_hook_invoke_original\n"
    ".type nm_hook_invoke_original, @function\n"
    "nm_hook_invoke_original:\n"
    "    .cfi_startproc\n"
    "    pushq %rbp\n"
    "    .cfi_def_cfa_offset 16\n"
    "    .cfi_offset %rbp, -16\n"
    "    movq %rsp, %rbp\n"
    "    .cfi_def_cfa_register %rbp\n"
    "    pushq %rbx\n"
    "    .cfi_offset %rbx, -24\n"
    "    subq $8, %rsp\n"
    "    movq %rsi, %rbx\n"
    "    movq %rdi, %r10\n"
    "    pushq 0x38(%rbx)\n"
    "    pushq 0x30(%rbx)\n"
    "    movq 0x40(%rbx), %xmm0\n"
    "    movq 0x48(%rbx), %xmm1\n"
    "    movq 0x50(%rbx), %xmm2\n"
    "    movq 0x58(%rbx), %xmm3\n"
    "    movq 0x00(%rbx), %rdi\n"
    "    movq 0x08(%rbx), %rsi\n"
    "    movq 0x10(%rbx), %rdx\n"
    "    movq 0x18(%rbx), %rcx\n"
    "    movq 0x20(%rbx), %r8\n"
    "    movq 0x28(%rbx), %r9\n"
    "    movl $4, %eax\n"
    "    callq *%r10\n"
    "    movq %rax, 0x60(%rbx)\n"
    "    movq %xmm0, 0x68(%rbx)\n"
    "    leaq -8(%rbp), %rsp\n"
    "    popq %rbx\n"
    "    popq %rbp\n"
    "    .cfi_def_cfa %rsp, 8\n"
    "    retq\n"
    "    .cfi_endproc\n"
    ".size nm_hook_invoke_original, .-nm_hook_invoke_original\n"
);
} // extern "C"
#endif

namespace nativemods {

namespace {

static_assert(offsetof(nm_hook_context_t, args) == 0x00, "nm_hook_context_t::args offset");
static_assert(offsetof(nm_hook_context_t, float_args) == 0x40, "nm_hook_context_t::float_args offset");
static_assert(offsetof(nm_hook_context_t, return_value) == 0x60, "nm_hook_context_t::return_value offset");
static_assert(offsetof(nm_hook_context_t, return_float) == 0x68, "nm_hook_context_t::return_float offset");
static_assert(offsetof(nm_hook_context_t, target_address) == 0x70, "nm_hook_context_t::target_address offset");
static_assert(offsetof(nm_hook_context_t, skip_original) == 0x78, "nm_hook_context_t::skip_original offset");
static_assert(sizeof(nm_hook_context_t) == 0x80, "nm_hook_context_t size");

constexpr uint64_t kMaxNearDelta = 0x7FFF0000ull;

bool is_legacy_prefix(uint8_t b) noexcept {
    switch (b) {
        case 0x26:
        case 0x2E:
        case 0x36:
        case 0x3E:
        case 0x64:
        case 0x65:
        case 0x66:
        case 0x67:
        case 0xF0:
        case 0xF2:
        case 0xF3:
            return true;
        default:
            return false;
    }
}

bool decode_modrm(
    const uint8_t* p,
    size_t         max_len,
    size_t         base_offset,
    DecodedX64Insn& out,
    size_t&        out_modrm_len,
    uint8_t&       out_reg) {
    if (max_len < 1) return false;
    const uint8_t modrm = p[0];
    const uint8_t mod = (modrm >> 6) & 3u;
    const uint8_t reg = (modrm >> 3) & 7u;
    const uint8_t rm  = modrm & 7u;

    out.has_modrm = true;
    out.modrm_offset = static_cast<uint8_t>(base_offset);
    out_reg = reg;

    size_t len = 1;
    if (mod == 3u) {
        out_modrm_len = len;
        return true;
    }

    bool has_sib = (rm == 4u);
    uint8_t sib_base = 0;
    if (has_sib) {
        if (len + 1 > max_len) return false;
        sib_base = p[len] & 7u;
        ++len;
    }

    if (mod == 0u) {
        if (rm == 5u) {
            if (len + 4 > max_len) return false;
            out.is_rip_relative = true;
            out.disp_offset = static_cast<uint8_t>(base_offset + len);
            out.disp_size = 4;
            len += 4;
        } else if (has_sib && sib_base == 5u) {
            if (len + 4 > max_len) return false;
            len += 4;
        }
    } else if (mod == 1u) {
        if (len + 1 > max_len) return false;
        len += 1;
    } else if (mod == 2u) {
        if (len + 4 > max_len) return false;
        len += 4;
    }

    out_modrm_len = len;
    return true;
}

void emit_u32(std::vector<uint8_t>& out, uint32_t v) {
    const size_t pos = out.size();
    out.resize(pos + 4);
    std::memcpy(out.data() + pos, &v, 4);
}

void emit_u64(std::vector<uint8_t>& out, uint64_t v) {
    const size_t pos = out.size();
    out.resize(pos + 8);
    std::memcpy(out.data() + pos, &v, 8);
}

void emit_call_abs64(std::vector<uint8_t>& out, uint64_t target) {
    // call qword ptr [rip+2] ; jmp short +8 ; <u64 target>
    out.push_back(0xFFu);
    out.push_back(0x15u);
    out.push_back(0x02u);
    out.push_back(0x00u);
    out.push_back(0x00u);
    out.push_back(0x00u);
    out.push_back(0xEBu);
    out.push_back(0x08u);
    emit_u64(out, target);
}

void emit_jmp_abs64(std::vector<uint8_t>& out, uint64_t target) {
    out.push_back(0xFFu);
    out.push_back(0x25u);
    out.push_back(0x00u);
    out.push_back(0x00u);
    out.push_back(0x00u);
    out.push_back(0x00u);
    emit_u64(out, target);
}

bool fits_i32(int64_t v) noexcept {
    return v >= std::numeric_limits<int32_t>::min() && v <= std::numeric_limits<int32_t>::max();
}

bool fits_i8(int64_t v) noexcept {
    return v >= std::numeric_limits<int8_t>::min() && v <= std::numeric_limits<int8_t>::max();
}

} // namespace

DecodedX64Insn HookEngine::decode_x64_insn(const uint8_t* p, size_t max_len) {
    DecodedX64Insn insn{};
    if (!p || max_len == 0) return insn;

    const size_t limit = std::min<size_t>(max_len, 15u);
    size_t i = 0;
    bool has_66 = false;
    bool has_67 = false;
    bool rex_w = false;

    // 1. Legacy prefixes
    while (i < limit && is_legacy_prefix(p[i])) {
        if (p[i] == 0x66u) has_66 = true;
        if (p[i] == 0x67u) has_67 = true;
        ++i;
    }
    if (i >= limit) return DecodedX64Insn{};

    // 2. VEX2 (0xC5), VEX3 (0xC4), EVEX (0x62), or REX (0x40..0x4F)
    const uint8_t b = p[i];
    if (b == 0xC5u) {
        // VEX2: C5 [RvvvvLpp] <opcode> ...
        if (i + 2 >= limit) return DecodedX64Insn{};
        i += 2;
        const uint8_t op = p[i++];
        insn.is_0f = true;
        insn.opcode_byte1 = 0x0Fu;
        insn.opcode_byte2 = op;
        if (op == 0x77u) {
            // vzeroupper / vzeroall: no ModR/M
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        const size_t imm = (op == 0xC2u || op == 0xC4u || op == 0xC5u || op == 0xC6u ||
                            (op >= 0x70u && op <= 0x73u)) ? 1u : 0u;
        if (i + imm > limit) return DecodedX64Insn{};
        i += imm;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    if (b == 0xC4u) {
        // VEX3: C4 [RXBmmmmm] [WvvvvLpp] <opcode> ...
        if (i + 3 >= limit) return DecodedX64Insn{};
        const uint8_t mmmmm = p[i + 1] & 0x1Fu;
        const uint8_t ppw = p[i + 2];
        (void)ppw;
        if (mmmmm < 1u || mmmmm > 3u) return DecodedX64Insn{};
        i += 3;
        const uint8_t op = p[i++];
        insn.is_0f = true;
        insn.opcode_byte1 = 0x0Fu;
        insn.opcode_byte2 = op;
        if (mmmmm == 1u && op == 0x77u) {
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        size_t imm = 0;
        if (mmmmm == 3u) {
            imm = 1u; // 0F 3A map always has imm8
        } else if (mmmmm == 1u) {
            if (op == 0xC2u || op == 0xC4u || op == 0xC5u || op == 0xC6u || (op >= 0x70u && op <= 0x73u)) {
                imm = 1u;
            }
        }
        if (i + imm > limit) return DecodedX64Insn{};
        i += imm;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    if (b == 0x62u) {
        // EVEX: 62 [P0] [P1] [P2] <opcode> ModRM ...
        if (i + 4 >= limit) return DecodedX64Insn{};
        const uint8_t p0 = p[i + 1];
        const uint8_t p1 = p[i + 2];
        const uint8_t map = p0 & 0x07u;
        if ((p1 & 0x04u) == 0u || map < 1u || map > 3u) return DecodedX64Insn{};
        i += 4;
        const uint8_t op = p[i++];
        insn.is_0f = true;
        insn.opcode_byte1 = 0x0Fu;
        insn.opcode_byte2 = op;
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        size_t imm = 0;
        if (map == 3u) {
            imm = 1u;
        } else if (map == 1u) {
            if (op == 0xC2u || op == 0xC4u || op == 0xC5u || op == 0xC6u || (op >= 0x70u && op <= 0x73u)) {
                imm = 1u;
            }
        }
        if (i + imm > limit) return DecodedX64Insn{};
        i += imm;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    if ((b & 0xF0u) == 0x40u) {
        rex_w = (b & 0x08u) != 0;
        ++i;
        if (i >= limit) return DecodedX64Insn{};
    }

    // 3. Primary opcode
    const uint8_t op = p[i++];
    insn.opcode_byte1 = op;

    // 3a. 2-byte (0x0F) and 3-byte (0F 38 / 0F 3A) opcodes
    if (op == 0x0Fu) {
        if (i >= limit) return DecodedX64Insn{};
        const uint8_t op2 = p[i++];
        insn.is_0f = true;
        insn.opcode_byte2 = op2;

        if (op2 >= 0x80u && op2 <= 0x8Fu) {
            // Near conditional branch jcc rel32
            if (i + 4 > limit) return DecodedX64Insn{};
            insn.is_rel_branch = true;
            insn.disp_offset = static_cast<uint8_t>(i);
            insn.disp_size = 4;
            i += 4;
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }

        if (op2 == 0x38u) {
            if (i >= limit) return DecodedX64Insn{};
            ++i; // 3rd opcode byte
            size_t m = 0;
            uint8_t reg = 0;
            if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
            i += m;
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }

        if (op2 == 0x3Au) {
            if (i >= limit) return DecodedX64Insn{};
            ++i; // 3rd opcode byte
            size_t m = 0;
            uint8_t reg = 0;
            if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
            i += m;
            if (i + 1 > limit) return DecodedX64Insn{};
            i += 1;
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }

        // No-ModR/M 0x0F opcodes
        if (op2 == 0x05u || op2 == 0x06u || op2 == 0x07u || op2 == 0x08u || op2 == 0x09u ||
            op2 == 0x0Bu || (op2 >= 0x30u && op2 <= 0x35u) || op2 == 0x77u ||
            op2 == 0xA0u || op2 == 0xA1u || op2 == 0xA2u || op2 == 0xA8u || op2 == 0xA9u ||
            op2 == 0xAAu || (op2 >= 0xC8u && op2 <= 0xCFu)) {
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }

        // ModR/M + imm8 0x0F opcodes
        if ((op2 >= 0x70u && op2 <= 0x73u) || op2 == 0xA4u || op2 == 0xACu ||
            op2 == 0xBAu || op2 == 0xC2u || (op2 >= 0xC4u && op2 <= 0xC6u)) {
            size_t m = 0;
            uint8_t reg = 0;
            if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
            i += m;
            if (i + 1 > limit) return DecodedX64Insn{};
            i += 1;
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }

        // ModR/M + 0 imm 0x0F opcodes
        if (op2 <= 0x03u || op2 == 0x0Du || (op2 >= 0x10u && op2 <= 0x1Fu) ||
            (op2 >= 0x20u && op2 <= 0x23u) || (op2 >= 0x28u && op2 <= 0x2Fu) ||
            (op2 >= 0x40u && op2 <= 0x6Fu) || (op2 >= 0x74u && op2 <= 0x76u) ||
            op2 == 0x7Eu || op2 == 0x7Fu || (op2 >= 0x90u && op2 <= 0x9Fu) ||
            op2 == 0xA3u || op2 == 0xA5u || op2 == 0xABu || op2 == 0xADu ||
            op2 == 0xAEu || op2 == 0xAFu || (op2 >= 0xB0u && op2 <= 0xBFu) ||
            op2 == 0xC0u || op2 == 0xC1u || op2 == 0xC3u || op2 == 0xC7u ||
            op2 >= 0xD0u) {
            size_t m = 0;
            uint8_t reg = 0;
            if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
            i += m;
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }

        return DecodedX64Insn{};
    }

    // 3b. 1-byte opcodes invalid in 64-bit long mode
    switch (op) {
        case 0x06: case 0x07: case 0x0E: case 0x16: case 0x17: case 0x1E: case 0x1F:
        case 0x27: case 0x2F: case 0x37: case 0x3F: case 0x60: case 0x61: case 0x82:
        case 0x9A: case 0xCE: case 0xD4: case 0xD5: case 0xD6: case 0xEA:
            return DecodedX64Insn{};
        default:
            break;
    }

    // 3c. Single-byte opcodes without ModR/M & 0 immediate
    if ((op >= 0x50u && op <= 0x5Fu) || (op >= 0x6Cu && op <= 0x6Fu) ||
        (op >= 0x90u && op <= 0x99u) || (op >= 0x9Bu && op <= 0x9Fu) ||
        (op >= 0xA4u && op <= 0xA7u) || (op >= 0xAAu && op <= 0xAFu) ||
        op == 0xC3u || op == 0xC9u || op == 0xCBu || op == 0xCCu || op == 0xCFu ||
        op == 0xD7u || (op >= 0xECu && op <= 0xEFu) || op == 0xF1u ||
        op == 0xF4u || op == 0xF5u || op >= 0xF8u) {
        if (op == 0xF6u || op == 0xF7u || op == 0xFEu || op == 0xFFu) {
            // Fall through to ModR/M handlers below
        } else {
            insn.length = static_cast<uint8_t>(i);
            return insn;
        }
    }

    // 3d. Short branches (rel8)
    if ((op >= 0x70u && op <= 0x7Fu) || (op >= 0xE0u && op <= 0xE3u) || op == 0xEBu) {
        if (i + 1 > limit) return DecodedX64Insn{};
        insn.is_rel_branch = true;
        insn.disp_offset = static_cast<uint8_t>(i);
        insn.disp_size = 1;
        i += 1;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3e. Near branches E8/E9 (rel32 in 64-bit mode)
    if (op == 0xE8u || op == 0xE9u) {
        if (i + 4 > limit) return DecodedX64Insn{};
        insn.is_rel_branch = true;
        insn.disp_offset = static_cast<uint8_t>(i);
        insn.disp_size = 4;
        i += 4;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3f. No-ModR/M opcodes with imm8
    if ((op <= 0x3Cu && (op & 7u) == 4u) || op == 0x6Au || op == 0xA8u ||
        (op >= 0xB0u && op <= 0xB7u) || op == 0xCDu || (op >= 0xE4u && op <= 0xE7u)) {
        if (i + 1 > limit) return DecodedX64Insn{};
        i += 1;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3g. No-ModR/M opcodes with imm16 / imm32
    if ((op <= 0x3Du && (op & 7u) == 5u) || op == 0x68u || op == 0xA9u) {
        const size_t imm = (has_66 && !rex_w) ? 2u : 4u;
        if (i + imm > limit) return DecodedX64Insn{};
        i += imm;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3h. MOV r64/32/16, imm (B8..BF)
    if (op >= 0xB8u && op <= 0xBFu) {
        const size_t imm = rex_w ? 8u : (has_66 ? 2u : 4u);
        if (i + imm > limit) return DecodedX64Insn{};
        i += imm;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3i. moffs A0..A3
    if (op >= 0xA0u && op <= 0xA3u) {
        const size_t moffs = has_67 ? 4u : 8u;
        if (i + moffs > limit) return DecodedX64Insn{};
        i += moffs;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3j. RET imm16 (C2/CA), ENTER imm16,imm8 (C8)
    if (op == 0xC2u || op == 0xCAu) {
        if (i + 2 > limit) return DecodedX64Insn{};
        i += 2;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }
    if (op == 0xC8u) {
        if (i + 3 > limit) return DecodedX64Insn{};
        i += 3;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3k. ModR/M + 0 imm
    if ((op <= 0x3Bu && (op & 7u) <= 3u) || op == 0x63u ||
        (op >= 0x84u && op <= 0x8Eu) || (op >= 0xD0u && op <= 0xD3u) ||
        (op >= 0xD8u && op <= 0xDFu) || op == 0xFEu || op == 0xFFu) {
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    if (op == 0x8Fu) {
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg) || reg != 0u) return DecodedX64Insn{};
        i += m;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3l. ModR/M + imm8
    if (op == 0x6Bu || op == 0x80u || op == 0x83u || op == 0xC0u || op == 0xC1u || op == 0xC6u) {
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        if (i + 1 > limit) return DecodedX64Insn{};
        i += 1;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3m. ModR/M + imm16/32
    if (op == 0x69u || op == 0x81u || op == 0xC7u) {
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        const size_t imm = (has_66 && !rex_w) ? 2u : 4u;
        if (i + imm > limit) return DecodedX64Insn{};
        i += imm;
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    // 3n. Group 3 (F6/F7): /0 and /1 (TEST) carry imm8 / imm16/32; /2../7 have no imm.
    if (op == 0xF6u || op == 0xF7u) {
        size_t m = 0;
        uint8_t reg = 0;
        if (!decode_modrm(p + i, limit - i, i, insn, m, reg)) return DecodedX64Insn{};
        i += m;
        if (reg <= 1u) {
            const size_t imm = (op == 0xF6u) ? 1u : ((has_66 && !rex_w) ? 2u : 4u);
            if (i + imm > limit) return DecodedX64Insn{};
            i += imm;
        }
        insn.length = static_cast<uint8_t>(i);
        return insn;
    }

    return DecodedX64Insn{};
}

size_t HookEngine::compute_stolen_length(const uint8_t* code, size_t min_len) {
    if (!code || min_len == 0) return 0;
    constexpr size_t kMaxScan = 64;
    size_t offset = 0;
    size_t max_forward_branch_target = 0;
    while (offset < min_len && offset < kMaxScan) {
        const DecodedX64Insn insn = decode_x64_insn(code + offset, kMaxScan - offset);
        if (insn.length == 0) {
            return 0; // Fail safely instead of splitting an unknown/invalid instruction
        }
        const size_t next_offset = offset + insn.length;

        // Track forward conditional branches so an early-return pattern like:
        //   test rcx, rcx ; jnz +3 ; xor eax, eax ; ret ; <rest of prologue>
        // can continue decoding past the guarded ret.
        const bool is_cond_branch =
            (!insn.is_0f && ((insn.opcode_byte1 >= 0x70u && insn.opcode_byte1 <= 0x7Fu) ||
                             (insn.opcode_byte1 >= 0xE0u && insn.opcode_byte1 <= 0xE3u))) ||
            (insn.is_0f && insn.opcode_byte2 >= 0x80u && insn.opcode_byte2 <= 0x8Fu);
        if (is_cond_branch) {
            int64_t rel = 0;
            if (insn.disp_size == 1) {
                rel = static_cast<int8_t>(code[offset + insn.disp_offset]);
            } else if (insn.disp_size == 4) {
                int32_t r32 = 0;
                std::memcpy(&r32, code + offset + insn.disp_offset, 4);
                rel = r32;
            }
            const int64_t target = static_cast<int64_t>(next_offset) + rel;
            if (target > static_cast<int64_t>(next_offset) && target <= static_cast<int64_t>(kMaxScan)) {
                max_forward_branch_target = std::max(max_forward_branch_target, static_cast<size_t>(target));
            }
        }

        // Stop/reject if a function-terminating instruction is hit before min_len
        // unless an earlier conditional/forward branch targets at or past it.
        const uint8_t op = insn.opcode_byte1;
        const bool is_int3 = (!insn.is_0f && op == 0xCCu);
        const bool is_ret = (!insn.is_0f && (op == 0xC3u || op == 0xC2u || op == 0xCBu || op == 0xCAu));
        const bool is_ud2 = (insn.is_0f && insn.opcode_byte2 == 0x0Bu);
        const bool is_uncond_jmp =
            (!insn.is_0f && (op == 0xE9u || op == 0xEBu ||
                             (op == 0xFFu && insn.has_modrm &&
                              ((code[offset + insn.modrm_offset] >> 3) & 7u) == 4u)));

        if (is_int3) {
            if (max_forward_branch_target < next_offset) {
                return 0;
            }
        } else if ((is_ret || is_ud2 || is_uncond_jmp) && next_offset < min_len) {
            if (max_forward_branch_target < next_offset) {
                return 0;
            }
        }

        offset = next_offset;
    }
    return (offset >= min_len && offset <= kMaxScan) ? offset : 0;
}

HookEngine::PrologueCalls HookEngine::classify_prologue_calls(const uint8_t* code, size_t len) {
    PrologueCalls result = PrologueCalls::None;
    for (size_t off = 0; off < len;) {
        const DecodedX64Insn insn = decode_x64_insn(code + off, len - off);
        if (insn.length == 0) return PrologueCalls::Unsafe;
        if (!insn.is_0f) {
            const uint8_t op = insn.opcode_byte1;
            const uint8_t reg = insn.has_modrm ? static_cast<uint8_t>((code[off + insn.modrm_offset] >> 3) & 7u) : 0u;
            if (op == 0xFFu && insn.has_modrm && (reg == 2u || reg == 3u)) return PrologueCalls::Unsafe;
            if (op == 0xE8u) {
                if (off + insn.length != len) return PrologueCalls::Unsafe;
                int32_t rel = 0;
                std::memcpy(&rel, code + len - 4, sizeof(rel));
                if (rel < 0 && static_cast<uint64_t>(-static_cast<int64_t>(rel)) <= len) {
                    return PrologueCalls::Unsafe; // calls back into the overwritten bytes
                }
                result = PrologueCalls::FinalRelCall;
            }
        }
        off += insn.length;
    }
    return result;
}

bool HookEngine::relocate_instructions(
    uint64_t              orig_base,
    const uint8_t*        orig_code,
    size_t                stolen_len,
    uint64_t              tramp_base,
    std::vector<uint8_t>& out_bytes,
    std::vector<std::pair<uint16_t, uint16_t>>* out_insn_map,
    bool                  final_call_returns_to_original) {
    out_bytes.clear();
    if (out_insn_map) out_insn_map->clear();
    if (!orig_code || stolen_len == 0) return false;

    struct StolenInsn {
        size_t         orig_off = 0;
        DecodedX64Insn dec;
        uint64_t       abs_target = 0;
        bool           internal_target = false;
        size_t         tramp_off = 0;
    };

    std::vector<StolenInsn> insns;
    size_t off = 0;
    while (off < stolen_len) {
        DecodedX64Insn dec = decode_x64_insn(orig_code + off, stolen_len - off);
        if (dec.length == 0) {
            return false;
        }
        StolenInsn si;
        si.orig_off = off;
        si.dec = dec;
        if (dec.is_rel_branch) {
            int64_t rel = 0;
            if (dec.disp_size == 1) {
                rel = static_cast<int8_t>(orig_code[off + dec.disp_offset]);
            } else {
                int32_t r32 = 0;
                std::memcpy(&r32, orig_code + off + dec.disp_offset, 4);
                rel = r32;
            }
            const uint64_t orig_next = orig_base + off + dec.length;
            si.abs_target = static_cast<uint64_t>(static_cast<int64_t>(orig_next) + rel);
            si.internal_target = (si.abs_target >= orig_base && si.abs_target < orig_base + stolen_len);
        }
        insns.push_back(si);
        off += dec.length;
    }
    if (off != stolen_len) {
        return false;
    }

    auto find_internal_target = [&](const StolenInsn& si) -> const StolenInsn* {
        if (si.internal_target) {
            const size_t target_orig_off = static_cast<size_t>(si.abs_target - orig_base);
            for (const auto& candidate : insns) {
                if (candidate.orig_off == target_orig_off) {
                    return &candidate;
                }
            }
        }
        return nullptr;
    };

    // Pass 1: compute initial relocated offsets (using near encoding when in +-2GB or internal, else far expansion).
    auto encode_all = [&](bool write_output) -> bool {
        if (write_output) {
            out_bytes.clear();
        }
        size_t cursor = 0;
        for (size_t idx = 0; idx < insns.size(); ++idx) {
            auto& si = insns[idx];
            if (!write_output) {
                si.tramp_off = cursor;
            }
            const uint64_t orig_ip = orig_base + si.orig_off;
            const uint64_t tramp_ip = tramp_base + si.tramp_off;
            const uint8_t* src = orig_code + si.orig_off;

            if (si.dec.is_rip_relative) {
                int32_t orig_disp = 0;
                std::memcpy(&orig_disp, src + si.dec.disp_offset, 4);
                const uint64_t abs_addr = static_cast<uint64_t>(
                    static_cast<int64_t>(orig_ip + si.dec.length) + orig_disp);
                const int64_t new_disp = static_cast<int64_t>(abs_addr) -
                                         static_cast<int64_t>(tramp_ip + si.dec.length);
                if (!fits_i32(new_disp)) {
                    return false;
                }
                if (write_output) {
                    const size_t base = out_bytes.size();
                    out_bytes.insert(out_bytes.end(), src, src + si.dec.length);
                    const int32_t d32 = static_cast<int32_t>(new_disp);
                    std::memcpy(out_bytes.data() + base + si.dec.disp_offset, &d32, 4);
                }
                cursor += si.dec.length;
                continue;
            }

            if (!si.dec.is_rel_branch) {
                if (write_output) {
                    out_bytes.insert(out_bytes.end(), src, src + si.dec.length);
                }
                cursor += si.dec.length;
                continue;
            }

            const StolenInsn* internal_insn = find_internal_target(si);
            if (si.internal_target && internal_insn == nullptr) {
                return false;
            }
            const bool force_near = (!write_output && internal_insn != nullptr);
            const uint64_t target = write_output
                ? (internal_insn ? (tramp_base + internal_insn->tramp_off) : si.abs_target)
                : si.abs_target;
            const uint8_t op = si.dec.opcode_byte1;

            if (op == 0xE8u && final_call_returns_to_original && idx + 1 == insns.size()) {
                // lea rsp, [rsp-8] ; mov dword [rsp], lo ; mov dword [rsp+4], hi ; jmp target. The callee returns to
                // the original instruction after the call, which the hook does not overwrite; leaves flags alone.
                if (internal_insn) return false;
                const uint64_t ret_addr = orig_ip + si.dec.length;
                const int64_t rel32 = static_cast<int64_t>(target) - static_cast<int64_t>(tramp_ip + 20 + 5);
                if (write_output) {
                    const uint8_t push_ret[] = {0x48, 0x8D, 0x64, 0x24, 0xF8, 0xC7, 0x04, 0x24};
                    out_bytes.insert(out_bytes.end(), push_ret, push_ret + sizeof(push_ret));
                    emit_u32(out_bytes, static_cast<uint32_t>(ret_addr));
                    const uint8_t hi_prefix[] = {0xC7, 0x44, 0x24, 0x04};
                    out_bytes.insert(out_bytes.end(), hi_prefix, hi_prefix + sizeof(hi_prefix));
                    emit_u32(out_bytes, static_cast<uint32_t>(ret_addr >> 32));
                    if (fits_i32(rel32)) {
                        out_bytes.push_back(0xE9u);
                        emit_u32(out_bytes, static_cast<uint32_t>(static_cast<int32_t>(rel32)));
                    } else {
                        emit_jmp_abs64(out_bytes, target);
                    }
                }
                cursor += 20 + (fits_i32(rel32) ? 5 : 14);
            } else if (op == 0xE8u) {
                const int64_t rel32 = static_cast<int64_t>(target) - static_cast<int64_t>(tramp_ip + 5);
                if (force_near || fits_i32(rel32)) {
                    if (write_output) {
                        out_bytes.push_back(0xE8u);
                        emit_u32(out_bytes, static_cast<uint32_t>(static_cast<int32_t>(rel32)));
                    }
                    cursor += 5;
                } else {
                    if (write_output) {
                        emit_call_abs64(out_bytes, target);
                    }
                    cursor += 16;
                }
            } else if (op == 0xE9u || op == 0xEBu) {
                const int64_t rel32 = static_cast<int64_t>(target) - static_cast<int64_t>(tramp_ip + 5);
                if (force_near || fits_i32(rel32)) {
                    if (write_output) {
                        out_bytes.push_back(0xE9u);
                        emit_u32(out_bytes, static_cast<uint32_t>(static_cast<int32_t>(rel32)));
                    }
                    cursor += 5;
                } else {
                    if (write_output) {
                        emit_jmp_abs64(out_bytes, target);
                    }
                    cursor += 14;
                }
            } else if ((op >= 0x70u && op <= 0x7Fu) || (si.dec.is_0f && si.dec.opcode_byte2 >= 0x80u && si.dec.opcode_byte2 <= 0x8Fu)) {
                const uint8_t cc = si.dec.is_0f ? (si.dec.opcode_byte2 & 0x0Fu) : (op & 0x0Fu);
                const int64_t rel32 = static_cast<int64_t>(target) - static_cast<int64_t>(tramp_ip + 6);
                if (force_near || fits_i32(rel32)) {
                    if (write_output) {
                        out_bytes.push_back(0x0Fu);
                        out_bytes.push_back(static_cast<uint8_t>(0x80u | cc));
                        emit_u32(out_bytes, static_cast<uint32_t>(static_cast<int32_t>(rel32)));
                    }
                    cursor += 6;
                } else {
                    if (write_output) {
                        // j!cc short +14 ; jmp qword [rip+0] ; <u64 target>
                        out_bytes.push_back(static_cast<uint8_t>(0x70u | (cc ^ 1u)));
                        out_bytes.push_back(14u);
                        emit_jmp_abs64(out_bytes, target);
                    }
                    cursor += 16;
                }
            } else if (op >= 0xE0u && op <= 0xE3u) {
                const int64_t rel8 = static_cast<int64_t>(target) - static_cast<int64_t>(tramp_ip + 2);
                const int64_t rel32 = static_cast<int64_t>(target) - static_cast<int64_t>(tramp_ip + 9);
                if (fits_i8(rel8) && !internal_insn && !si.internal_target) {
                    if (write_output) {
                        out_bytes.push_back(op);
                        out_bytes.push_back(static_cast<uint8_t>(static_cast<int8_t>(rel8)));
                    }
                    cursor += 2;
                } else if (force_near || fits_i32(rel32)) {
                    if (write_output) {
                        out_bytes.push_back(op);
                        out_bytes.push_back(0x02u);
                        out_bytes.push_back(0xEBu);
                        out_bytes.push_back(0x05u);
                        out_bytes.push_back(0xE9u);
                        emit_u32(out_bytes, static_cast<uint32_t>(static_cast<int32_t>(rel32)));
                    }
                    cursor += 9;
                } else {
                    if (write_output) {
                        out_bytes.push_back(op);
                        out_bytes.push_back(0x02u);
                        out_bytes.push_back(0xEBu);
                        out_bytes.push_back(0x0Eu);
                        emit_jmp_abs64(out_bytes, target);
                    }
                    cursor += 18;
                }
            } else {
                return false;
            }
        }
        return true;
    };

    if (!encode_all(false)) {
        return false;
    }
    if (!encode_all(true)) {
        return false;
    }

    // Trailing jump back to orig_base + stolen_len
    emit_jmp_abs64(out_bytes, orig_base + stolen_len);
    if (out_insn_map) {
        for (const auto& si : insns) {
            out_insn_map->emplace_back(static_cast<uint16_t>(si.orig_off), static_cast<uint16_t>(si.tramp_off));
        }
    }
    return true;
}

HookEngine::~HookEngine() {
    if (remove_all()) sweep_retired_now(true);
}

void* HookEngine::alloc_exec_page(size_t size) {
#if defined(_WIN32)
    return VirtualAlloc(nullptr, size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
#else
    void* p = mmap(nullptr, size, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    return (p == MAP_FAILED) ? nullptr : p;
#endif
}

void* HookEngine::alloc_exec_near(uint64_t target_address, size_t size) {
    if (target_address == 0 || size == 0) {
        return alloc_exec_page(size);
    }

#if defined(_WIN32)
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    const uint64_t gran = si.dwAllocationGranularity ? si.dwAllocationGranularity : 65536ull;
    const uint64_t min_user = reinterpret_cast<uint64_t>(si.lpMinimumApplicationAddress);
    const uint64_t max_user = reinterpret_cast<uint64_t>(si.lpMaximumApplicationAddress);

    const uint64_t lo = (target_address > kMaxNearDelta + min_user) ? (target_address - kMaxNearDelta) : min_user;
    const uint64_t hi = (target_address + kMaxNearDelta < max_user) ? (target_address + kMaxNearDelta) : max_user;

    auto try_range = [&](uint64_t start_addr, uint64_t end_addr) -> void* {
        uint64_t cur = (start_addr + gran - 1) & ~(gran - 1);
        while (cur < end_addr) {
            MEMORY_BASIC_INFORMATION mbi{};
            if (VirtualQuery(reinterpret_cast<LPCVOID>(static_cast<uintptr_t>(cur)), &mbi, sizeof(mbi)) == 0) {
                break;
            }
            const uint64_t reg_base = reinterpret_cast<uint64_t>(mbi.BaseAddress);
            const uint64_t reg_end = reg_base + static_cast<uint64_t>(mbi.RegionSize);
            if (mbi.State == MEM_FREE) {
                const uint64_t aligned = (reg_base + gran - 1) & ~(gran - 1);
                if (aligned >= lo && aligned + size <= reg_end && aligned + size <= hi) {
                    void* p = VirtualAlloc(
                        reinterpret_cast<LPVOID>(static_cast<uintptr_t>(aligned)),
                        size,
                        MEM_COMMIT | MEM_RESERVE,
                        PAGE_EXECUTE_READWRITE);
                    if (p) return p;
                }
            }
            if (reg_end <= cur) break;
            cur = (reg_end + gran - 1) & ~(gran - 1);
        }
        return nullptr;
    };

    if (void* p = try_range(target_address, hi)) return p;
    if (void* p = try_range(lo, target_address)) return p;
    return alloc_exec_page(size);
#else
    const long ps_raw = sysconf(_SC_PAGESIZE);
    const uint64_t ps = (ps_raw > 0) ? static_cast<uint64_t>(ps_raw) : 4096ull;
    const uint64_t lo = (target_address > kMaxNearDelta + ps) ? (target_address - kMaxNearDelta) : ps;
    const uint64_t hi = target_address + kMaxNearDelta;

    auto is_near = [&](void* p) -> bool {
        if (!p || p == MAP_FAILED) return false;
        const uint64_t addr = reinterpret_cast<uint64_t>(p);
        const uint64_t diff = (addr >= target_address) ? (addr - target_address) : (target_address - addr);
        return diff <= kMaxNearDelta;
    };

    // Fast attempt with mmap hint just above target_address
    const uint64_t hint_addr = (target_address + ps) & ~(ps - 1);
    void* hinted = mmap(
        reinterpret_cast<void*>(static_cast<uintptr_t>(hint_addr)),
        size,
        PROT_READ | PROT_WRITE | PROT_EXEC,
        MAP_PRIVATE | MAP_ANONYMOUS,
        -1,
        0);
    if (is_near(hinted)) {
        return hinted;
    }
    if (hinted && hinted != MAP_FAILED) {
        munmap(hinted, size);
    }

    // Parse /proc/self/maps for an unmapped gap within +-2GB
    std::ifstream maps("/proc/self/maps");
    if (maps) {
        std::vector<std::pair<uint64_t, uint64_t>> regions;
        std::string line;
        while (std::getline(maps, line)) {
            uint64_t s = 0, e = 0;
            if (std::sscanf(line.c_str(), "%llx-%llx",
                            reinterpret_cast<unsigned long long*>(&s),
                            reinterpret_cast<unsigned long long*>(&e)) == 2) {
                regions.emplace_back(s, e);
            }
        }
        std::sort(regions.begin(), regions.end());

        uint64_t prev_end = lo & ~(ps - 1);
        for (const auto& r : regions) {
            if (r.first > prev_end) {
                const uint64_t gap_start = std::max(prev_end, lo & ~(ps - 1));
                const uint64_t gap_end = std::min(r.first, hi);
                if (gap_end > gap_start && gap_end - gap_start >= size) {
#ifdef MAP_FIXED_NOREPLACE
                    constexpr int kFlags = MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE;
#else
                    constexpr int kFlags = MAP_PRIVATE | MAP_ANONYMOUS;
#endif
                    void* p = mmap(
                        reinterpret_cast<void*>(static_cast<uintptr_t>(gap_start)),
                        size,
                        PROT_READ | PROT_WRITE | PROT_EXEC,
                        kFlags,
                        -1,
                        0);
                    if (is_near(p)) {
                        return p;
                    }
                    if (p && p != MAP_FAILED) {
                        munmap(p, size);
                    }
                }
            }
            if (r.second > prev_end) {
                prev_end = (r.second + ps - 1) & ~(ps - 1);
            }
        }
    }

    return alloc_exec_page(size);
#endif
}

void HookEngine::free_exec_page(void* ptr, size_t size) {
    if (!ptr) return;
#if defined(_WIN32)
    (void)size;
    VirtualFree(ptr, 0, MEM_RELEASE);
#else
    munmap(ptr, size);
#endif
}

bool HookEngine::write_protected_memory(void* dst, const void* src, size_t len) {
#if defined(_WIN32)
    DWORD old_protect = 0;
    if (!VirtualProtect(dst, len, PAGE_EXECUTE_READWRITE, &old_protect)) {
        return false;
    }
    if (len == sizeof(uint64_t) && (reinterpret_cast<uintptr_t>(dst) & 7u) == 0u) {
        uint64_t v = 0;
        std::memcpy(&v, src, sizeof(v));
#if defined(__GNUC__) && !defined(_MSC_VER)
        __atomic_store_n(static_cast<uint64_t*>(dst), v, __ATOMIC_RELEASE);
#else
        std::atomic_ref<uint64_t>(*static_cast<uint64_t*>(dst)).store(v, std::memory_order_release);
#endif
    } else {
        std::memcpy(dst, src, len);
    }
    FlushInstructionCache(GetCurrentProcess(), dst, len);
    DWORD ignored = 0;
    VirtualProtect(dst, len, old_protect, &ignored);
    return true;
#else
    const long page_size = sysconf(_SC_PAGESIZE);
    if (page_size <= 0) return false;
    const uintptr_t start = reinterpret_cast<uintptr_t>(dst) & ~static_cast<uintptr_t>(page_size - 1);
    const uintptr_t end = reinterpret_cast<uintptr_t>(dst) + len;
    const size_t span = static_cast<size_t>(end - start);
    if (mprotect(reinterpret_cast<void*>(start), span, PROT_READ | PROT_WRITE | PROT_EXEC) != 0) {
        return false;
    }
    if (len == sizeof(uint64_t) && (reinterpret_cast<uintptr_t>(dst) & 7u) == 0u) {
        uint64_t v = 0;
        std::memcpy(&v, src, sizeof(v));
#if defined(__GNUC__) && !defined(_MSC_VER)
        __atomic_store_n(static_cast<uint64_t*>(dst), v, __ATOMIC_RELEASE);
#else
        std::atomic_ref<uint64_t>(*static_cast<uint64_t*>(dst)).store(v, std::memory_order_release);
#endif
    } else {
        std::memcpy(dst, src, len);
    }
    __builtin___clear_cache(static_cast<char*>(dst), static_cast<char*>(dst) + len);
    return true;
#endif
}

#if defined(_WIN32)
namespace {
using NtGetNextThreadFn = LONG(NTAPI*)(HANDLE, HANDLE, ACCESS_MASK, ULONG, ULONG, PHANDLE);
using NtQuerySystemInformationFn = LONG(NTAPI*)(ULONG, PVOID, ULONG, PULONG);
using NtQueryInformationThreadFn = LONG(NTAPI*)(HANDLE, ULONG, PVOID, ULONG, PULONG);

constexpr ACCESS_MASK kFreezeAccess =
    THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_SET_CONTEXT | THREAD_QUERY_LIMITED_INFORMATION;
constexpr LONG kStatusNoMoreEntries = static_cast<LONG>(0x8000001AL);
constexpr LONG kStatusAccessDenied = static_cast<LONG>(0xC0000022L);
constexpr LONG kStatusInfoLengthMismatch = static_cast<LONG>(0xC0000004L);
constexpr ULONG kSystemProcessInformation = 5;
// x64 layouts of SYSTEM_PROCESS_INFORMATION and the SYSTEM_THREAD_INFORMATION array that follows it.
constexpr size_t kSpiNextEntryOffset = 0x00;
constexpr size_t kSpiNumberOfThreads = 0x04;
constexpr size_t kSpiUniqueProcessId = 0x50;
constexpr size_t kSpiSize = 0x100;
constexpr size_t kStiUniqueThread = 0x30;
constexpr size_t kStiThreadState = 0x44;
constexpr size_t kStiSize = 0x50;
constexpr ULONG  kThreadStateTerminated = 4;
constexpr ULONG  kThreadIsTerminated = 20; // THREADINFOCLASS
constexpr int    kMaxMissedThreadRounds = 8;

struct NtApi {
    NtGetNextThreadFn          next_thread = nullptr;
    NtQuerySystemInformationFn query_system = nullptr;
    NtQueryInformationThreadFn query_thread = nullptr;
    bool                       is_wine = false;
};

const NtApi& nt_api() {
    static const NtApi api = [] {
        NtApi a;
        if (HMODULE ntdll = GetModuleHandleW(L"ntdll.dll")) {
            a.next_thread = reinterpret_cast<NtGetNextThreadFn>(reinterpret_cast<void*>(GetProcAddress(ntdll, "NtGetNextThread")));
            a.query_system = reinterpret_cast<NtQuerySystemInformationFn>(
                reinterpret_cast<void*>(GetProcAddress(ntdll, "NtQuerySystemInformation")));
            a.query_thread = reinterpret_cast<NtQueryInformationThreadFn>(
                reinterpret_cast<void*>(GetProcAddress(ntdll, "NtQueryInformationThread")));
            a.is_wine = GetProcAddress(ntdll, "wine_get_version") != nullptr;
        }
        return a;
    }();
    return api;
}

bool take_injected_failure(std::atomic<int>& counter) noexcept {
    int n = counter.load(std::memory_order_relaxed);
    while (n > 0) {
        if (counter.compare_exchange_weak(n, n - 1, std::memory_order_relaxed)) return true;
    }
    return false;
}

struct FrozenThread {
    HANDLE    handle = nullptr;
    DWORD     tid = 0;
    bool      suspended = false; // false: the thread is terminating (SuspendThread failed, see freeze_one)
    uintptr_t old_rip = 0;
    uintptr_t new_rip = 0;       // 0: not moved
};

// Why the last freeze failed, for the log line patch_prologue writes after the threads are resumed (nothing may be
// logged while they are suspended). Written under g_freeze_mutex.
struct FreezeFailure {
    const char* what = nullptr;
    DWORD       tid = 0;
    DWORD       code = 0; // Win32 error or NTSTATUS, per `what`
};
FreezeFailure g_freeze_failure;

size_t count_other_threads(NtGetNextThreadFn next_thread) {
    size_t n = 0;
    HANDLE cur = nullptr;
    HANDLE next = nullptr;
    while (next_thread(GetCurrentProcess(), cur, THREAD_QUERY_LIMITED_INFORMATION, 0, 0, &next) == 0) {
        if (cur) CloseHandle(cur);
        cur = next;
        ++n;
    }
    if (cur) CloseHandle(cur);
    return n;
}

bool is_known(const FrozenThread* threads, size_t count, DWORD tid) noexcept {
    for (size_t i = 0; i < count; ++i) {
        if (threads[i].tid == tid) return true;
    }
    return false;
}

void thaw_threads(FrozenThread* threads, size_t count) noexcept {
    for (size_t i = 0; i < count; ++i) {
        if (threads[i].suspended) ResumeThread(threads[i].handle);
        CloseHandle(threads[i].handle);
    }
}

enum class FreezeResult { Ok, ThreadsTooSmall, InfoTooSmall, Failed };

FreezeResult freeze_failed(const char* what, DWORD tid, DWORD code) noexcept {
    g_freeze_failure = FreezeFailure{what, tid, code};
    return FreezeResult::Failed;
}

// Suspends `h` into threads[count] (the caller checked capacity); on success the entry owns the handle. A failed
// SuspendThread is accepted only for a thread that is terminating: it never runs user code again, so it is kept (to be
// accounted for) but not inspected. Any other failure, such as a suspend count already at MAXIMUM_SUSPEND_COUNT, means
// the thread may run on, so the freeze fails.
FreezeResult freeze_one(const NtApi& nt, FrozenThread* threads, size_t& count, HANDLE h, DWORD tid) {
    const bool suspended = SuspendThread(h) != static_cast<DWORD>(-1);
    if (!suspended) {
        const DWORD err = GetLastError();
        ULONG terminating = 0;
        if (!nt.query_thread || nt.query_thread(h, kThreadIsTerminated, &terminating, sizeof(terminating), nullptr) != 0 ||
            terminating == 0) {
            return freeze_failed("SuspendThread failed on a live thread", tid, err);
        }
    }
    threads[count] = FrozenThread{h, tid, suspended, 0, 0};
    ++count;
    return FreezeResult::Ok;
}

// Freezes every thread of this process in the kernel's list (which ignores thread DACLs) that is not yet frozen: one
// NtGetNextThread silently skipped because it could not open it with kFreezeAccess, or one created after the walk
// passed it (CreateRemoteThread, a thread-pool worker). It is opened by id; only a thread that cannot be opened fails
// the freeze. Sets `added` when it froze any (they may have created threads of their own before being suspended).
FreezeResult freeze_missed_threads(const NtApi& nt, FrozenThread* threads, size_t capacity, size_t& count, uint8_t* info,
                                   size_t info_size, bool& added) {
    added = false;
    ULONG needed = 0;
    const LONG st = nt.query_system(kSystemProcessInformation, info, static_cast<ULONG>(info_size), &needed);
    if (st == kStatusInfoLengthMismatch) return FreezeResult::InfoTooSmall;
    if (st != 0) return freeze_failed("NtQuerySystemInformation failed", 0, static_cast<DWORD>(st));
    const DWORD pid = GetCurrentProcessId();
    const DWORD self = GetCurrentThreadId();
    for (size_t off = 0;;) {
        if (off + kSpiSize > info_size) return freeze_failed("malformed process list", 0, 0);
        const uint8_t* p = info + off;
        uintptr_t entry_pid = 0;
        std::memcpy(&entry_pid, p + kSpiUniqueProcessId, sizeof(entry_pid));
        if (entry_pid == pid) {
            ULONG n = 0;
            std::memcpy(&n, p + kSpiNumberOfThreads, sizeof(n));
            if (off + kSpiSize + static_cast<size_t>(n) * kStiSize > info_size) {
                return freeze_failed("malformed process list", 0, 0);
            }
            for (ULONG i = 0; i < n; ++i) {
                const uint8_t* t = p + kSpiSize + static_cast<size_t>(i) * kStiSize;
                uintptr_t tid64 = 0;
                ULONG state = 0;
                std::memcpy(&tid64, t + kStiUniqueThread, sizeof(tid64));
                std::memcpy(&state, t + kStiThreadState, sizeof(state));
                const auto tid = static_cast<DWORD>(tid64);
                if (tid == self || state == kThreadStateTerminated || is_known(threads, count, tid)) continue;
                HANDLE h = OpenThread(kFreezeAccess, FALSE, tid);
                if (!h) {
                    const DWORD err = GetLastError();
                    if (err == ERROR_INVALID_PARAMETER) continue; // exited since the snapshot
                    return freeze_failed("a thread cannot be opened for suspension", tid, err);
                }
                if (GetProcessIdOfThread(h) != pid) { // exited and its id was reused elsewhere
                    CloseHandle(h);
                    continue;
                }
                if (count == capacity) {
                    CloseHandle(h);
                    return FreezeResult::ThreadsTooSmall;
                }
                const FreezeResult r = freeze_one(nt, threads, count, h, tid);
                if (r != FreezeResult::Ok) {
                    CloseHandle(h);
                    return r;
                }
                added = true;
            }
            return FreezeResult::Ok;
        }
        ULONG next = 0;
        std::memcpy(&next, p + kSpiNextEntryOffset, sizeof(next));
        if (next == 0) return freeze_failed("this process is missing from the process list", 0, 0);
        off += next;
    }
}

// Suspends every other thread of the process into threads[0..count). Anything but Ok leaves nothing suspended.
// Makes no heap allocation and no logging: a suspended thread may hold the heap or logger lock.
FreezeResult freeze_other_threads(const NtApi& nt, FrozenThread* threads, size_t capacity, size_t& count, uint8_t* info,
                                  size_t info_size) {
    const DWORD self = GetCurrentThreadId();
    count = 0;
    auto fail = [&](FreezeResult r) {
        thaw_threads(threads, count);
        count = 0;
        return r;
    };
    // Threads that were running during a pass may have created new ones: repeat until a pass finds none.
    for (bool found_new = true; found_new;) {
        found_new = false;
        HANDLE cur = nullptr;
        bool cur_kept = false;
        HANDLE next = nullptr;
        LONG st = 0;
        while ((st = nt.next_thread(GetCurrentProcess(), cur, kFreezeAccess, 0, 0, &next)) == 0) {
            if (cur && !cur_kept) CloseHandle(cur);
            cur = next;
            cur_kept = false;
            const DWORD tid = GetThreadId(next);
            if (tid == self || (tid != 0 && tid == hook_test::hidden_tid.load(std::memory_order_relaxed))) continue;
            if (tid == 0) {
                const FreezeResult r = freeze_failed("GetThreadId failed", 0, GetLastError());
                CloseHandle(cur);
                return fail(r);
            }
            if (is_known(threads, count, tid)) continue;
            if (count == capacity) {
                CloseHandle(cur);
                return fail(FreezeResult::ThreadsTooSmall);
            }
            const FreezeResult r = freeze_one(nt, threads, count, next, tid);
            if (r != FreezeResult::Ok) {
                CloseHandle(cur);
                return fail(r);
            }
            cur_kept = true;
            found_new = true;
        }
        if (cur && !cur_kept) CloseHandle(cur);
        if (take_injected_failure(hook_test::fail_enumeration)) st = kStatusAccessDenied;
        if (st != kStatusNoMoreEntries) return fail(freeze_failed("NtGetNextThread failed", 0, static_cast<DWORD>(st)));
    }
    // The walk can miss threads (see freeze_missed_threads). Each round freezes the ones it finds; a round that finds
    // none proves every thread is frozen. Only threads started from outside the frozen set can keep appearing.
    for (int round = 0;; ++round) {
        bool added = false;
        const FreezeResult r = freeze_missed_threads(nt, threads, capacity, count, info, info_size, added);
        if (r != FreezeResult::Ok) return fail(r);
        if (!added) return FreezeResult::Ok;
        if (round + 1 == kMaxMissedThreadRounds) return fail(freeze_failed("new threads kept appearing", 0, 0));
    }
}

// Serialises freezes across HookEngine instances (two threads suspending each other would both stay suspended),
// and guards the reusable buffers below.
std::mutex                g_freeze_mutex;
std::vector<FrozenThread> g_freeze_threads;
std::vector<uint64_t>     g_freeze_info; // SYSTEM_PROCESS_INFORMATION buffer, 8-byte aligned

// Called with no thread suspended (the logger takes a lock and allocates).
bool log_rewrite_failure(const void* target, bool installing, const FreezeFailure& f) noexcept {
    try {
        logger_logf("ERROR", "[HOOK] %s the prologue at 0x%llX failed, target left as it was: %s (thread %lu, code 0x%lX)",
                    installing ? "Patching" : "Restoring",
                    static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(target)),
                    f.what ? f.what : "unknown", static_cast<unsigned long>(f.tid), static_cast<unsigned long>(f.code));
    } catch (...) {
    }
    return false;
}
} // namespace
#endif

bool HookEngine::patch_prologue(const TargetChain* chain, const uint8_t* bytes, bool installing) noexcept {
    auto* target = reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(chain->target_address));
    const size_t len = chain->original_bytes.size();
#if defined(_WIN32)
    const NtApi& nt = nt_api();
    const bool skip_freeze_for_wine =
        (nt.is_wine || hook_test::assume_wine.load(std::memory_order_relaxed)) &&
        !hook_test::force_thread_freeze.load(std::memory_order_relaxed);
    if (!nt.next_thread || !nt.query_system || skip_freeze_for_wine) {
        if (chain->body_active) {
            if (!skip_freeze_for_wine) return false;
            const auto& expected = installing ? chain->original_bytes : chain->pending_patch;
            const bool allow_partial_recovery = chain->has_body_edits && !installing;
            if (((!installing || chain->has_body_edits) && chain->body_active->load()) ||
                (!allow_partial_recovery && std::memcmp(target, expected.data(), len) != 0)) {
                return false;
            }
        }
        if (skip_freeze_for_wine) {
            try {
                static std::once_flag wine_bypass_log_once;
                std::call_once(wine_bypass_log_once, [] {
                    logger_logf("INFO",
                                "[HOOK] Wine/Proton detected (ntdll!wine_get_version): bypassing patch_prologue "
                                "thread-freeze to prevent SuspendThread(SIGUSR1) + NtQuerySystemInformation glibc arena deadlock");
                });
            } catch (...) {
            }
        }
        hook_test::last_frozen_threads.store(0, std::memory_order_relaxed);
        hook_test::last_freeze_ns.store(0, std::memory_order_relaxed);
        if (skip_freeze_for_wine && chain->has_body_edits) {
            // Without thread freeze, never rewrite untouched live .text bytes between prologue and body edits.
            const auto& expected = installing ? chain->original_bytes : chain->pending_patch;
            std::vector<uint8_t> live_snapshot;
            const uint8_t* expected_ptr = expected.data();
            if (std::memcmp(target, expected.data(), len) != 0) {
                if (installing) {
                    return false;
                }
                // Recover from a partial Wine/Proton install whose best-effort rollback failed:
                // accept only bytes matching either original_bytes[i] or pending_patch[i].
                if (std::memcmp(target, chain->original_bytes.data(), len) == 0) {
                    chain->target_bytes_touched = false;
                    return true;
                }
                try {
                    live_snapshot.resize(len);
                } catch (...) {
                    return false;
                }
                std::memcpy(live_snapshot.data(), target, len);
                for (size_t i = 0; i < len; ++i) {
                    if (live_snapshot[i] != chain->original_bytes[i] && live_snapshot[i] != chain->pending_patch[i]) {
                        return false;
                    }
                }
                expected_ptr = live_snapshot.data();
            }
            size_t span_count = 0;
            size_t failed_idx = 0;
            size_t rolled_back = 0;
            size_t written_count = 0;
            // Install writes body edits before the entry jump; uninstall restores the entry jump before body edits.
            // Note: without thread freeze under Wine/Proton, each differing span (e.g. +0x80B NOP and entry jump)
            // is written separately and is not globally atomic; concurrent threads entering during this brief window
            // could observe half-patched state. We install body edits first (and uninstall entry jump first) so
            // the detour is never active without its body edits, and record target_bytes_touched on failed rollback.
            if (!apply_diff_spans_with_rollback(
                    target, expected_ptr, bytes, len, installing,
                    [](void* dst, const void* src, size_t sz) { return write_protected_memory(dst, src, sz); },
                    &span_count, &failed_idx, &rolled_back, &written_count)) {
                if (written_count > 0) {
                    chain->target_bytes_touched = true;
                }
                try {
                    logger_logf("ERROR",
                                "[HOOK] Wine/Proton full-body patch failed at span %zu/%zu; rolled back %zu span(s) "
                                "(target=0x%llx, installing=%d)",
                                failed_idx, span_count, rolled_back,
                                static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(target)),
                                installing ? 1 : 0);
                } catch (...) {
                }
                return false;
            }
            try {
                logger_logf("WARN",
                            "[HOOK] Wine/Proton full-body patch applied %zu differing span(s) without thread freeze "
                            "(target=0x%llx, installing=%d)",
                            span_count,
                            static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(target)),
                            installing ? 1 : 0);
            } catch (...) {
            }
            chain->target_bytes_touched = installing;
            return true;
        }
        // Pre-Vista ntdll fallback (or non-body-edit Wine path): single full-range write without thread freeze.
        const bool ok = write_protected_memory(target, bytes, len);
        if (ok) chain->target_bytes_touched = installing;
        return ok; // pre-Vista ntdll or Wine/Proton
    }
    try {
        std::lock_guard<std::mutex> freeze_lock(g_freeze_mutex);
        g_freeze_failure = FreezeFailure{};
        auto failed = [&](const char* what, DWORD tid, DWORD code) {
            return log_rewrite_failure(target, installing, FreezeFailure{what, tid, code});
        };

        // A thread executing the bytes being rewritten would run a torn mix of old and new instructions, so every
        // other thread is suspended and any thread inside the rewritten range is moved to the matching instruction in
        // the trampoline (install) or back in the target (remove). Everything that can fail (allocation,
        // VirtualProtect) happens before the first thread is moved, so a failure never leaves a thread relocated.
        const size_t want = count_other_threads(nt.next_thread) * 2 + 64;
        if (g_freeze_threads.size() < want) g_freeze_threads.resize(want);
        if (g_freeze_info.empty()) g_freeze_info.resize(64 * 1024); // 512 KiB, grows on demand

        uintptr_t function_end = chain->target_address + len;
        uintptr_t detour_begin = 0, detour_end = 0;
        if (chain->body_active) {
            MEMORY_BASIC_INFORMATION text{};
            if (!VirtualQuery(target, &text, sizeof(text)) ||
                reinterpret_cast<uintptr_t>(target) + len > reinterpret_cast<uintptr_t>(text.BaseAddress) + text.RegionSize) {
                return false;
            }
            DWORD64 base = 0;
            if (auto* entry = RtlLookupFunctionEntry(chain->target_address, &base, nullptr)) {
                function_end = base + entry->EndAddress;
                if (function_end < chain->target_address + len) return false;
            }
            if (!installing) {
                // A caller can be between the entry jump and the detour's active counter.
                detour_begin = reinterpret_cast<uintptr_t>(chain->raw_detours.front().detour_fn);
                if (auto* entry = RtlLookupFunctionEntry(detour_begin, &base, nullptr)) {
                    detour_begin = base + entry->BeginAddress;
                    detour_end = base + entry->EndAddress;
                } else {
                    detour_end = detour_begin + 1;
                }
            }
        }
        DWORD old_protect = 0;
        if (take_injected_failure(hook_test::fail_protect) ||
            !VirtualProtect(target, len, PAGE_EXECUTE_READWRITE, &old_protect)) {
            return failed("VirtualProtect failed", 0, GetLastError());
        }
        struct RestoreProtection {
            void* at;
            size_t len;
            DWORD protect;
            ~RestoreProtection() {
                DWORD ignored = 0;
                VirtualProtect(at, len, protect, &ignored);
            }
        } restore_protection{target, len, old_protect};

        size_t count = 0;
        for (;;) {
            const FreezeResult r = freeze_other_threads(nt, g_freeze_threads.data(), g_freeze_threads.size(), count,
                                                        reinterpret_cast<uint8_t*>(g_freeze_info.data()),
                                                        g_freeze_info.size() * sizeof(uint64_t));
            if (r == FreezeResult::Ok) break;
            if (r == FreezeResult::Failed) return log_rewrite_failure(target, installing, g_freeze_failure);
            if (r == FreezeResult::ThreadsTooSmall) g_freeze_threads.resize(g_freeze_threads.size() * 2);
            if (r == FreezeResult::InfoTooSmall) g_freeze_info.resize(g_freeze_info.size() * 2);
        }
        // Other threads are suspended from here to thaw_threads: no allocation, no logging, no throwing call.
        const auto frozen_at = std::chrono::steady_clock::now();
        FrozenThread* threads = g_freeze_threads.data();
        auto finish = [&](bool ok) {
            thaw_threads(threads, count);
            hook_test::last_freeze_ns.store(static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(
                                                std::chrono::steady_clock::now() - frozen_at).count()),
                                            std::memory_order_relaxed);
            hook_test::last_frozen_threads.store(static_cast<uint32_t>(count), std::memory_order_relaxed);
            return ok;
        };

        if (chain->body_active) {
            const auto& expected = installing ? chain->original_bytes : chain->pending_patch;
            if (((!installing || chain->has_body_edits) && chain->body_active->load()) ||
                std::memcmp(target, expected.data(), len) != 0) {
                finish(false);
                return failed("hook target active or bytes changed during rewrite", 0, 0);
            }
        }

        // Pass 1: read every frozen thread's RIP and decide where it goes. Nothing is changed yet, so a thread whose
        // context cannot be read fails the rewrite cleanly.
        const auto target_addr = reinterpret_cast<uintptr_t>(target);
        const auto tramp_addr = reinterpret_cast<uintptr_t>(chain->trampoline_page);
        alignas(16) CONTEXT ctx;
        for (size_t i = 0; i < count; ++i) {
            FrozenThread& t = threads[i];
            t.new_rip = 0;
            if (!t.suspended) continue;
            std::memset(&ctx, 0, sizeof(ctx));
            ctx.ContextFlags = CONTEXT_CONTROL;
            if (take_injected_failure(hook_test::fail_thread_context) || !GetThreadContext(t.handle, &ctx)) {
                const DWORD err = GetLastError();
                finish(false);
                return failed("GetThreadContext failed on a frozen thread", t.tid, err);
            }
            const uintptr_t rip = static_cast<uintptr_t>(ctx.Rip);
            if (chain->body_active) {
                // A body rewrite cannot relocate a partially executed function. Also reject
                // stock calls parked in a callee with a return address in this function.
                auto inside = [&](uintptr_t ip) { return ip > target_addr && ip < function_end; };
                if ((chain->has_body_edits && inside(rip)) || (rip >= detour_begin && rip < detour_end) ||
                    (rip >= tramp_addr && rip < tramp_addr + chain->trampoline_page_size) ||
                    (rip >= reinterpret_cast<uintptr_t>(chain->head_stub_page) &&
                     rip < reinterpret_cast<uintptr_t>(chain->head_stub_page) + chain->head_stub_size)) {
                    finish(false);
                    return failed("frozen thread RIP inside hooked function/detour", t.tid, 0);
                }
                // A non-inlined guard can be suspended before incrementing the active count.
                if (!installing || chain->has_body_edits) {
                    MEMORY_BASIC_INFORMATION stack{};
                    if (!VirtualQuery(reinterpret_cast<void*>(ctx.Rsp), &stack, sizeof(stack)) ||
                        stack.State != MEM_COMMIT || (stack.Protect & (PAGE_GUARD | PAGE_NOACCESS))) {
                        const DWORD err = GetLastError();
                        finish(false);
                        return failed("VirtualQuery failed on frozen thread stack", t.tid, err);
                    }
                    const auto end = reinterpret_cast<uintptr_t>(stack.BaseAddress) + stack.RegionSize;
                    uintptr_t words[256];
                    const uintptr_t raw_sp = static_cast<uintptr_t>(ctx.Rsp);
                    const uintptr_t aligned_sp = (raw_sp + sizeof(uintptr_t) - 1u) & ~(sizeof(uintptr_t) - 1u);
                    if (aligned_sp >= raw_sp) {
                        for (auto sp = aligned_sp; sp < end && (end - sp) >= sizeof(uintptr_t);) {
                            const size_t avail = (end - sp) & ~(sizeof(uintptr_t) - 1u);
                            const size_t size = std::min<size_t>(avail, sizeof(words));
                            if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(sp), words, size, nullptr)) {
                                const DWORD err = GetLastError();
                                finish(false);
                                return failed("ReadProcessMemory failed on frozen thread stack", t.tid, err);
                            }
                            for (size_t j = 0; j < size / sizeof(uintptr_t); ++j) {
                                const auto ret = words[j];
                                if (installing ? inside(ret) : (ret > detour_begin && ret < detour_end)) {
                                    finish(false);
                                    return failed("frozen thread stack references hooked function/detour", t.tid, 0);
                                }
                            }
                            sp += size;
                        }
                    }
                }
            }
            t.old_rip = rip;
            if (installing) {
                // RIP == target is fine: the thread will execute the new jump.
                if (rip > target_addr && rip < target_addr + len) {
                    for (const auto& m : chain->insn_map) {
                        if (target_addr + m.first == rip) t.new_rip = tramp_addr + m.second;
                    }
                }
            } else if (rip >= tramp_addr && rip < tramp_addr + chain->relocated_size) {
                // shortcut: a RIP inside a multi-instruction expansion of a relocated branch has no 1:1 original
                // instruction and is left in the (retired, still mapped) trampoline, which finishes it and jumps back.
                for (const auto& m : chain->insn_map) {
                    if (tramp_addr + m.second == rip) t.new_rip = target_addr + m.first;
                }
            }
        }

        // Pass 2: move the threads. If one cannot be moved, the ones already moved are put back.
        uint64_t moved = 0;
        for (size_t i = 0; i < count; ++i) {
            FrozenThread& t = threads[i];
            if (t.new_rip == 0) continue;
            std::memset(&ctx, 0, sizeof(ctx));
            ctx.ContextFlags = CONTEXT_CONTROL;
            bool ok = GetThreadContext(t.handle, &ctx) != FALSE;
            if (ok && static_cast<int64_t>(moved) == hook_test::fail_move_after.load(std::memory_order_relaxed)) {
                hook_test::fail_move_after.store(-1, std::memory_order_relaxed);
                SetLastError(ERROR_ACCESS_DENIED);
                ok = false;
            } else if (ok) {
                ctx.Rip = static_cast<DWORD64>(t.new_rip);
                ok = SetThreadContext(t.handle, &ctx) != FALSE;
            }
            if (!ok) {
                const DWORD err = GetLastError();
                for (size_t j = 0; j < i; ++j) {
                    if (threads[j].new_rip == 0) continue;
                    std::memset(&ctx, 0, sizeof(ctx));
                    ctx.ContextFlags = CONTEXT_CONTROL;
                    if (GetThreadContext(threads[j].handle, &ctx)) {
                        ctx.Rip = static_cast<DWORD64>(threads[j].old_rip);
                        SetThreadContext(threads[j].handle, &ctx);
                    }
                }
                finish(false);
                return failed("moving a frozen thread failed", t.tid, err);
            }
            ++moved;
        }

        // Nothing below can fail: the page is already writable and all other threads are frozen,
        // so writing the full buffer here is atomic with respect to concurrent execution.
        std::memcpy(target, bytes, len);
        chain->target_bytes_touched = installing;
        FlushInstructionCache(GetCurrentProcess(), target, len);
        finish(true);
        hook_test::threads_relocated.fetch_add(moved, std::memory_order_relaxed);
        return true;
    } catch (...) {
        // The lock or a buffer allocation failed; nothing was suspended or changed.
        return log_rewrite_failure(target, installing, FreezeFailure{"lock or allocation failed", 0, 0});
    }
#else
    (void)installing;
    // shortcut: no thread freeze off Windows (tests only; the shim ships on Windows).
    return write_protected_memory(target, bytes, len);
#endif
}

nm_status_t HookEngine::patch_code(const nm_code_patch_t* patches, uint32_t count) noexcept {
#if defined(_WIN32)
    // Never without the freeze: under Wine/Proton, where patch_prologue does without it, a write across a cache line could
    // be run half done.
    const NtApi& nt = nt_api();
    if (!nt.next_thread || !nt.query_system ||
        ((nt.is_wine || hook_test::assume_wine.load(std::memory_order_relaxed)) &&
         !hook_test::force_thread_freeze.load(std::memory_order_relaxed))) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    if (!patches || count == 0 || count > kMaxCodePatches) return NM_ERR_INVALID_ARG;
    // The caller's memory is read only here, so a bad pointer cannot fault while the threads are suspended.
    nm_code_patch_t own[kMaxCodePatches];
    std::copy_n(patches, count, own);
    patches = own;
    for (uint32_t i = 0; i < count; ++i) {
        const nm_code_patch_t& p = patches[i];
        if (p.address == 0 || !p.expected || !p.bytes || p.length == 0 || p.length > kMaxCodePatchLength ||
            p.length > UINT64_MAX - p.address) {
            return NM_ERR_INVALID_ARG;
        }
        for (uint32_t j = 0; j < i; ++j) {
            if (p.address < patches[j].address + patches[j].length && patches[j].address < p.address + p.length) {
                return NM_ERR_INVALID_ARG; // overlapping
            }
        }
    }
    uint8_t expected[kMaxCodePatches][kMaxCodePatchLength];
    uint8_t bytes[kMaxCodePatches][kMaxCodePatchLength];
    for (uint32_t i = 0; i < count; ++i) {
        std::memcpy(expected[i], patches[i].expected, patches[i].length);
        std::memcpy(bytes[i], patches[i].bytes, patches[i].length);
    }
    auto at = [](const nm_code_patch_t& p) { return reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(p.address)); };
    auto all_expected = [&] {
        for (uint32_t i = 0; i < count; ++i) {
            if (std::memcmp(at(patches[i]), expected[i], patches[i].length) != 0) return false;
        }
        return true;
    };
    auto failed = [&](const char* what, uint64_t address, DWORD tid, DWORD code) {
        try {
            logger_logf("ERROR", "[HOOK] Patching %u code range(s) failed, all left as they were: %s (0x%llX, thread %lu, code 0x%lX)",
                        count, what ? what : "unknown", static_cast<unsigned long long>(address),
                        static_cast<unsigned long>(tid), static_cast<unsigned long>(code));
        } catch (...) {
        }
        return NM_ERR_ALLOC_FAILED;
    };
    try {
        std::lock_guard<std::mutex> freeze_lock(g_freeze_mutex);
        g_freeze_failure = FreezeFailure{};
        const size_t want = count_other_threads(nt.next_thread) * 2 + 64;
        if (g_freeze_threads.size() < want) g_freeze_threads.resize(want);
        if (g_freeze_info.empty()) g_freeze_info.resize(64 * 1024);

        // Page by page: VirtualProtect reports only the first page's old protection, and patches can share or cross pages.
        struct Protections {
            uint64_t page[kMaxCodePatches * 2]; // a patch is shorter than a page, so it touches two at most
            DWORD    old[kMaxCodePatches * 2];
            uint32_t done = 0;
            ~Protections() {
                bool restored = true;
                DWORD code = 0;
                while (done > 0) {
                    --done;
                    DWORD ignored = 0;
                    if (!VirtualProtect(reinterpret_cast<void*>(static_cast<uintptr_t>(page[done])), 1, old[done], &ignored)) {
                        code = GetLastError();
                        restored = false;
                    }
                }
                if (restored) return;
                try {
                    logger_logf("WARN", "[HOOK] A patched code page keeps its write access (code 0x%lX)",
                                static_cast<unsigned long>(code));
                } catch (...) {
                }
            }
        } protections;
        for (uint32_t i = 0; i < count; ++i) {
            const uint64_t last = (patches[i].address + patches[i].length - 1) & ~uint64_t{0xFFF};
            for (uint64_t page = patches[i].address & ~uint64_t{0xFFF};; page += 0x1000) {
                const uint32_t n = protections.done;
                if (std::find(protections.page, protections.page + n, page) == protections.page + n) {
                    if (take_injected_failure(hook_test::fail_protect) ||
                        !VirtualProtect(reinterpret_cast<void*>(static_cast<uintptr_t>(page)), 1, PAGE_EXECUTE_READWRITE,
                                        &protections.old[n])) {
                        return failed("VirtualProtect failed", patches[i].address, 0, GetLastError());
                    }
                    protections.page[n] = page;
                    ++protections.done;
                }
                if (page == last) break;
            }
        }

        size_t frozen = 0;
        for (;;) {
            const FreezeResult r = freeze_other_threads(nt, g_freeze_threads.data(), g_freeze_threads.size(), frozen,
                                                        reinterpret_cast<uint8_t*>(g_freeze_info.data()),
                                                        g_freeze_info.size() * sizeof(uint64_t));
            if (r == FreezeResult::Ok) break;
            if (r == FreezeResult::Failed) return failed(g_freeze_failure.what, 0, g_freeze_failure.tid, g_freeze_failure.code);
            if (r == FreezeResult::ThreadsTooSmall) g_freeze_threads.resize(g_freeze_threads.size() * 2);
            if (r == FreezeResult::InfoTooSmall) g_freeze_info.resize(g_freeze_info.size() * 2);
        }
        // Other threads are suspended from here to thaw_threads: no allocation, no logging, no throwing call.
        const auto frozen_at = std::chrono::steady_clock::now();
        auto thaw = [&] {
            thaw_threads(g_freeze_threads.data(), frozen);
            hook_test::last_freeze_ns.store(static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(
                                                std::chrono::steady_clock::now() - frozen_at).count()),
                                            std::memory_order_relaxed);
            hook_test::last_frozen_threads.store(static_cast<uint32_t>(frozen), std::memory_order_relaxed);
        };
        // First the registers: reading them waits until a thread really stands still.
        alignas(16) CONTEXT ctx;
        for (size_t i = 0; i < frozen; ++i) {
            const FrozenThread& t = g_freeze_threads[i];
            if (!t.suspended) continue;
            std::memset(&ctx, 0, sizeof(ctx));
            ctx.ContextFlags = CONTEXT_CONTROL;
            if (take_injected_failure(hook_test::fail_thread_context) || !GetThreadContext(t.handle, &ctx)) {
                const DWORD err = GetLastError(), tid = t.tid;
                thaw();
                return failed("GetThreadContext failed on a suspended thread", 0, tid, err);
            }
            // A thread at the first byte runs the new instruction; one further in stands between two replaced ones.
            for (uint32_t j = 0; j < count; ++j) {
                if (ctx.Rip > patches[j].address && ctx.Rip < patches[j].address + patches[j].length) {
                    const DWORD tid = t.tid;
                    thaw();
                    return failed("a thread stands inside a range", patches[j].address, tid, 0);
                }
            }
        }
        // Another thread may have put a page's protection back before it was suspended.
        for (uint32_t i = 0; i < count; ++i) {
            for (uint64_t from = patches[i].address, end = from + patches[i].length; from < end;) {
                MEMORY_BASIC_INFORMATION info;
                if (take_injected_failure(hook_test::fail_protect_check) ||
                    VirtualQuery(reinterpret_cast<const void*>(static_cast<uintptr_t>(from)), &info, sizeof(info)) == 0 ||
                    (info.Protect != PAGE_EXECUTE_READWRITE && info.Protect != PAGE_EXECUTE_WRITECOPY)) {
                    thaw();
                    return failed("a page lost its write access", patches[i].address, 0, 0);
                }
                from = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(info.BaseAddress)) + info.RegionSize;
            }
        }
        if (!all_expected()) {
            thaw();
            return NM_ERR_BYTE_MISMATCH;
        }
        for (uint32_t i = 0; i < count; ++i) {
            std::memcpy(at(patches[i]), bytes[i], patches[i].length);
            FlushInstructionCache(GetCurrentProcess(), at(patches[i]), patches[i].length);
        }
        thaw();
        return NM_OK;
    } catch (...) {
        return failed("lock or allocation failed", 0, 0, 0); // nothing was suspended or changed
    }
#else
    (void)patches;
    (void)count;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM; // no thread freeze off Windows (tests only; the shim ships on Windows)
#endif
}

void HookEngine::emit_abs_jmp_x64(uint8_t* dst, uint64_t target) {
    dst[0] = 0xFF;
    dst[1] = 0x25;
    dst[2] = 0x00;
    dst[3] = 0x00;
    dst[4] = 0x00;
    dst[5] = 0x00;
    std::memcpy(dst + 6, &target, sizeof(target));
}

void HookEngine::emit_aligned_indirect_jmp_x64(uint8_t* dst, uint64_t target) {
    // jmp qword ptr [rip+2] ; int3 ; int3 ; <aligned u64 target at +8>
    dst[0] = 0xFF;
    dst[1] = 0x25;
    dst[2] = 0x02;
    dst[3] = 0x00;
    dst[4] = 0x00;
    dst[5] = 0x00;
    dst[6] = 0xCC;
    dst[7] = 0xCC;
    std::memcpy(dst + 8, &target, sizeof(target));
}

void HookEngine::update_indirect_slot(void* stub16, uint64_t target) {
    if (!stub16) return;
    auto* bytes = static_cast<uint8_t*>(stub16);
#if defined(__GNUC__) && !defined(_MSC_VER)
    __atomic_store_n(reinterpret_cast<uint64_t*>(bytes + 8), target, __ATOMIC_RELEASE);
#else
    std::atomic_ref<uint64_t>(*reinterpret_cast<uint64_t*>(bytes + 8)).store(target, std::memory_order_release);
#endif
}

uint64_t HookEngine::make_chain_key(nm_hook_kind_t kind, uint64_t target_address) {
    return target_address ^ ((kind == NM_HOOK_VTABLE_SLOT) ? 0x9E3779B97F4A7C15ull : 0ull);
}

void HookEngine::publish_views_locked(TargetChain* chain) {
    // Strong guarantee: every allocation happens before the first store, so a throw leaves both views as they were.
    using View = std::unique_ptr<const std::vector<ChainNode>>;
    auto prepare = [](const std::vector<ChainNode>& hooks, const std::atomic<const std::vector<ChainNode>*>& slot,
                      bool& changed) -> View {
        const std::vector<ChainNode>* current = slot.load(std::memory_order_relaxed);
        changed = !(current ? (*current == hooks) : hooks.empty());
        if (!changed || hooks.empty()) return nullptr;
        return std::make_unique<const std::vector<ChainNode>>(hooks);
    };
    bool pre_changed = false;
    bool post_changed = false;
    View pre = prepare(chain->pre_hooks, chain->pre_view, pre_changed);
    View post = prepare(chain->post_hooks, chain->post_view, post_changed);
    chain->views.reserve(chain->views.size() + 2);

    auto commit = [chain](View v, bool changed, std::atomic<const std::vector<ChainNode>*>& slot) {
        if (!changed) return;
        const std::vector<ChainNode>* raw = v.get();
        if (v) chain->views.push_back(std::move(v)); // cannot throw: capacity reserved above
        slot.store(raw, std::memory_order_release);
    };
    commit(std::move(pre), pre_changed, chain->pre_view);
    commit(std::move(post), post_changed, chain->post_view);
}

void HookEngine::dispatch_pre(TargetChain* chain, nm_hook_context_t* ctx) {
    if (!chain || !ctx) return;

    const std::vector<ChainNode>* view = chain->pre_view.load(std::memory_order_acquire);
    if (!view) return;

    for (const auto& node : *view) {
        if (!node.cb) continue;
        node.cb(ctx, node.user_data);
    }
}

void HookEngine::dispatch_post(TargetChain* chain, nm_hook_context_t* ctx) {
    if (!chain || !ctx) return;

    const std::vector<ChainNode>* view = chain->post_view.load(std::memory_order_acquire);
    if (!view) return;

    for (const auto& node : *view) {
        if (!node.cb) continue;
        node.cb(ctx, node.user_data);
    }
}

void HookEngine::dispatch_chain_body(TargetChain* chain, nm_hook_context_t* ctx) {
    struct ActiveCallGuard {
        TargetChain* c;
        ~ActiveCallGuard() {
            if (c) {
                c->active_calls.fetch_sub(1, std::memory_order_acq_rel);
            }
        }
    } guard{chain};

    if (!chain || !ctx) {
        return;
    }

    dispatch_pre(chain, ctx);
    if (!ctx->skip_original && chain->original_callable != nullptr) {
#if (defined(_WIN32) && defined(__x86_64__) && (defined(__GNUC__) || defined(__clang__))) || (!defined(_WIN32) && defined(__x86_64__))
        nm_hook_invoke_original(chain->original_callable, ctx);
#elif defined(_WIN32) && defined(_MSC_VER)
        using OrigFn = uint64_t(NM_CALL*)(uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t, uint64_t);
        auto fn = reinterpret_cast<OrigFn>(chain->original_callable);
        ctx->return_value = fn(
            ctx->args[0], ctx->args[1], ctx->args[2], ctx->args[3],
            ctx->args[4], ctx->args[5], ctx->args[6], ctx->args[7]);
#endif
    }
    dispatch_post(chain, ctx);
}

void* HookEngine::build_dispatcher_stub(TargetChain* chain, size_t& out_size) {
    out_size = 4096;
    void* page = alloc_exec_page(out_size);
    if (!page) return nullptr;

    static_assert(sizeof(std::atomic<uint32_t>) == sizeof(uint32_t), "atomic<uint32_t> must be 4 bytes");
    static_assert(std::atomic<uint32_t>::is_always_lock_free, "atomic<uint32_t> must be lock-free");

    std::vector<uint8_t> code;
    try {
        code.reserve(512); // the stub is < 512 bytes, so the pushes below never reallocate
    } catch (...) {
        free_exec_page(page, out_size);
        return nullptr;
    }

    const uint64_t chain_ptr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(chain));
    const ptrdiff_t active_calls_diff =
        reinterpret_cast<const uint8_t*>(&chain->active_calls) - reinterpret_cast<const uint8_t*>(chain);
    const int32_t active_calls_off = static_cast<int32_t>(active_calls_diff);
    const uint64_t body_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&HookEngine::dispatch_chain_body));

    auto push_bytes = [&](std::initializer_list<uint8_t> bs) {
        code.insert(code.end(), bs.begin(), bs.end());
    };
    auto emit_mov_rax_u64 = [&](uint64_t v) {
        code.push_back(0x48u); code.push_back(0xB8u);
        emit_u64(code, v);
    };
    auto emit_mov_rbx_u64 = [&](uint64_t v) {
        code.push_back(0x48u); code.push_back(0xBBu);
        emit_u64(code, v);
    };

#if defined(_WIN32)
    static_assert(sizeof(Win64RuntimeFunction) == sizeof(RUNTIME_FUNCTION), "RUNTIME_FUNCTION size mismatch");
    // Win64 ABI dispatcher stub (Prolog = 8 bytes: push rbx ; sub rsp, 0xB0)
    // Stack layout inside stub:
    //   [rsp+0x00..0x1F]: 32B shadow space for dispatch_chain_body
    //   [rsp+0x20..0x9F]: nm_hook_context_t ctx (0x80 bytes)
    //   [rsp+0xE0..0xF8]: caller stack args 4..7 (0xB0 + 0x08 rbx + 0x08 ret + 0x20 shadow)
    push_bytes({0x53});
    push_bytes({0x48, 0x81, 0xEC, 0xB0, 0x00, 0x00, 0x00});

    // mov rbx, chain_ptr ; lock add dword ptr [rbx + active_calls_off], 1
    emit_mov_rbx_u64(chain_ptr);
    push_bytes({0xF0, 0x83, 0x83});
    emit_u32(code, static_cast<uint32_t>(active_calls_off));
    code.push_back(0x01u);

    // Save rcx, rdx, r8, r9 -> ctx.args[0..3] ([rsp+0x20..0x38])
    push_bytes({0x48, 0x89, 0x4C, 0x24, 0x20});
    push_bytes({0x48, 0x89, 0x54, 0x24, 0x28});
    push_bytes({0x4C, 0x89, 0x44, 0x24, 0x30});
    push_bytes({0x4C, 0x89, 0x4C, 0x24, 0x38});

    // Copy caller stack args 4..7 ([rsp+0xE0..0xF8]) -> ctx.args[4..7] ([rsp+0x40..0x58])
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0xE0, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x40});
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0xE8, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x48});
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0xF0, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x50});
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0xF8, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x58});

    // Save xmm0..xmm3 -> ctx.float_args[0..3] ([rsp+0x60..0x78])
    push_bytes({0x66, 0x0F, 0xD6, 0x44, 0x24, 0x60});
    push_bytes({0x66, 0x0F, 0xD6, 0x4C, 0x24, 0x68});
    push_bytes({0x66, 0x0F, 0xD6, 0x54, 0x24, 0x70});
    push_bytes({0x66, 0x0F, 0xD6, 0x5C, 0x24, 0x78});

    // Zero return_value (0x80), return_float (0x88), skip_original+reserved (0x98)
    push_bytes({0x33, 0xC0});
    push_bytes({0x48, 0x89, 0x84, 0x24, 0x80, 0x00, 0x00, 0x00});
    push_bytes({0x48, 0x89, 0x84, 0x24, 0x88, 0x00, 0x00, 0x00});
    push_bytes({0x48, 0x89, 0x84, 0x24, 0x98, 0x00, 0x00, 0x00});

    // ctx.target_address (0x90)
    emit_mov_rax_u64(chain->target_address);
    push_bytes({0x48, 0x89, 0x84, 0x24, 0x90, 0x00, 0x00, 0x00});

    // dispatch_chain_body(rcx=chain, rdx=&ctx) — ActiveCallGuard decrements active_calls on return or unwind
    push_bytes({0x48, 0x89, 0xD9});             // mov rcx, rbx
    push_bytes({0x48, 0x8D, 0x54, 0x24, 0x20}); // lea rdx, [rsp+0x20]
    emit_mov_rax_u64(body_addr);
    push_bytes({0xFF, 0xD0});                   // call rax

    // Restore RAX, XMM0
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0x80, 0x00, 0x00, 0x00});
    push_bytes({0xF3, 0x0F, 0x7E, 0x84, 0x24, 0x88, 0x00, 0x00, 0x00});

    push_bytes({0x48, 0x81, 0xC4, 0xB0, 0x00, 0x00, 0x00});
    push_bytes({0x5B, 0xC3});

    std::memcpy(page, code.data(), code.size());

    // Emit Win64 UNWIND_INFO at offset 0x200 on the same executable page and register RUNTIME_FUNCTION
    constexpr uint32_t kUnwindOff = 0x200u;
    auto* uw = static_cast<uint8_t*>(page) + kUnwindOff;
    uw[0] = 0x01u; // Version 1, Flags 0
    uw[1] = 0x08u; // SizeOfProlog = 8 (1B push rbx + 7B sub rsp, 0xB0)
    uw[2] = 0x03u; // CountOfCodes = 3
    uw[3] = 0x00u; // FrameRegister = 0, FrameOffset = 0
    const uint16_t codes[4] = {
        0x0108u, // offset 8: UWOP_ALLOC_LARGE (op=1, info=0)
        0x0016u, // 0xB0 / 8 = 22 (0x16)
        0x3001u, // offset 1: UWOP_PUSH_NONVOL (op=0, reg=3 RBX)
        0x0000u, // alignment padding
    };
    std::memcpy(uw + 4, codes, sizeof(codes));

    chain->win64_rt_fn.begin_address = 0u;
    chain->win64_rt_fn.end_address = static_cast<uint32_t>(code.size());
    chain->win64_rt_fn.unwind_data = kUnwindOff;
    if (RtlAddFunctionTable(
            reinterpret_cast<PRUNTIME_FUNCTION>(&chain->win64_rt_fn),
            1u,
            reinterpret_cast<DWORD64>(page))) {
        chain->win64_rt_registered = true;
    }
    FlushInstructionCache(GetCurrentProcess(), page, code.size());
#else
    // SysV x64 ABI dispatcher stub (Prolog = 8 bytes: push rbx ; sub rsp, 0x90)
    // Stack layout inside stub:
    //   [rsp+0x00..0x7F]: nm_hook_context_t ctx (0x80 bytes)
    //   [rsp+0xA0..0xA8]: caller stack args 6..7 (0x90 + 0x08 rbx + 0x08 ret)
    push_bytes({0x53});
    push_bytes({0x48, 0x81, 0xEC, 0x90, 0x00, 0x00, 0x00});

    // mov rbx, chain_ptr ; lock add dword ptr [rbx + active_calls_off], 1
    emit_mov_rbx_u64(chain_ptr);
    push_bytes({0xF0, 0x83, 0x83});
    emit_u32(code, static_cast<uint32_t>(active_calls_off));
    code.push_back(0x01u);

    // Save rdi, rsi, rdx, rcx, r8, r9 -> ctx.args[0..5] ([rsp+0x00..0x28])
    push_bytes({0x48, 0x89, 0x3C, 0x24});
    push_bytes({0x48, 0x89, 0x74, 0x24, 0x08});
    push_bytes({0x48, 0x89, 0x54, 0x24, 0x10});
    push_bytes({0x48, 0x89, 0x4C, 0x24, 0x18});
    push_bytes({0x4C, 0x89, 0x44, 0x24, 0x20});
    push_bytes({0x4C, 0x89, 0x4C, 0x24, 0x28});

    // Copy caller stack args 6..7 ([rsp+0xA0..0xA8]) -> ctx.args[6..7] ([rsp+0x30..0x38])
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0xA0, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x30});
    push_bytes({0x48, 0x8B, 0x84, 0x24, 0xA8, 0x00, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x38});

    // Save xmm0..xmm3 -> ctx.float_args[0..3] ([rsp+0x40..0x58])
    push_bytes({0x66, 0x0F, 0xD6, 0x44, 0x24, 0x40});
    push_bytes({0x66, 0x0F, 0xD6, 0x4C, 0x24, 0x48});
    push_bytes({0x66, 0x0F, 0xD6, 0x54, 0x24, 0x50});
    push_bytes({0x66, 0x0F, 0xD6, 0x5C, 0x24, 0x58});

    // Zero return_value (0x60), return_float (0x68), skip_original+reserved (0x78)
    push_bytes({0x33, 0xC0});
    push_bytes({0x48, 0x89, 0x44, 0x24, 0x60});
    push_bytes({0x48, 0x89, 0x44, 0x24, 0x68});
    push_bytes({0x48, 0x89, 0x44, 0x24, 0x78});

    // ctx.target_address (0x70)
    emit_mov_rax_u64(chain->target_address);
    push_bytes({0x48, 0x89, 0x44, 0x24, 0x70});

    // dispatch_chain_body(rdi=chain, rsi=&ctx) — ActiveCallGuard decrements active_calls on return or unwind
    push_bytes({0x48, 0x89, 0xDF}); // mov rdi, rbx
    push_bytes({0x48, 0x89, 0xE6}); // mov rsi, rsp
    emit_mov_rax_u64(body_addr);
    push_bytes({0xFF, 0xD0});

    // Restore RAX, XMM0
    push_bytes({0x48, 0x8B, 0x44, 0x24, 0x60});
    push_bytes({0xF3, 0x0F, 0x7E, 0x44, 0x24, 0x68});

    push_bytes({0x48, 0x81, 0xC4, 0x90, 0x00, 0x00, 0x00});
    push_bytes({0x5B, 0xC3});

    std::memcpy(page, code.data(), code.size());

    // Emit DWARF .eh_frame CIE + FDE + 0 terminator at offset 0x200 on the same page
    constexpr size_t kEhOff = 0x200u;
    uint8_t* eh = static_cast<uint8_t*>(page) + kEhOff;
    size_t ep = 0;

    // CIE
    const size_t cie_start = ep;
    ep += 4; // length placeholder
    const uint32_t cie_id = 0;
    std::memcpy(eh + ep, &cie_id, 4); ep += 4;
    eh[ep++] = 1u;                                     // version
    eh[ep++] = 'z'; eh[ep++] = 'R'; eh[ep++] = 0u;     // augmentation "zR"
    eh[ep++] = 1u;                                     // code_alignment_factor = 1
    eh[ep++] = 0x78u;                                  // data_alignment_factor = -8 (SLEB128)
    eh[ep++] = 16u;                                    // return_address_register = RIP (16)
    eh[ep++] = 1u;                                     // augmentation_data_len = 1
    eh[ep++] = 0x00u;                                  // DW_EH_PE_absptr
    eh[ep++] = 0x0Cu; eh[ep++] = 7u; eh[ep++] = 8u;    // DW_CFA_def_cfa rsp, 8
    eh[ep++] = 0x90u; eh[ep++] = 1u;                   // DW_CFA_offset r16, 1 (-8)
    while ((ep - cie_start) % 8u != 0u) eh[ep++] = 0x00u;
    const uint32_t cie_len = static_cast<uint32_t>(ep - cie_start - 4u);
    std::memcpy(eh + cie_start, &cie_len, 4);

    // FDE
    const size_t fde_start = ep;
    ep += 4; // length placeholder
    const uint32_t cie_ptr = static_cast<uint32_t>(ep - cie_start);
    std::memcpy(eh + ep, &cie_ptr, 4); ep += 4;
    const uint64_t pc_begin = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(page));
    const uint64_t pc_range = static_cast<uint64_t>(code.size());
    std::memcpy(eh + ep, &pc_begin, 8); ep += 8;
    std::memcpy(eh + ep, &pc_range, 8); ep += 8;
    eh[ep++] = 0u;                                     // augmentation_data_len = 0
    eh[ep++] = 0x41u;                                  // DW_CFA_advance_loc 1 (past push rbx)
    eh[ep++] = 0x0Eu; eh[ep++] = 16u;                  // DW_CFA_def_cfa_offset 16
    eh[ep++] = 0x83u; eh[ep++] = 2u;                   // DW_CFA_offset r3 (rbx), 2 (-16)
    eh[ep++] = 0x47u;                                  // DW_CFA_advance_loc 7 (past sub rsp, 0x90)
    eh[ep++] = 0x0Eu; eh[ep++] = 0xA0u; eh[ep++] = 0x01u; // DW_CFA_def_cfa_offset 0xA0 (160)
    while ((ep - fde_start) % 8u != 0u) eh[ep++] = 0x00u;
    const uint32_t fde_len = static_cast<uint32_t>(ep - fde_start - 4u);
    std::memcpy(eh + fde_start, &fde_len, 4);

    const uint32_t terminator = 0u;
    std::memcpy(eh + ep, &terminator, 4);

    chain->eh_frame_fde = eh + fde_start;
    __register_frame(chain->eh_frame_fde);
    __builtin___clear_cache(static_cast<char*>(page), static_cast<char*>(page) + code.size());
#endif
    return page;
}

void HookEngine::sweep_retired_chains_locked(bool force_quiescent) {
    const auto now = std::chrono::steady_clock::now();
    constexpr auto kGracePeriod = std::chrono::milliseconds(50);
    auto it = retired_chains_.begin();
    while (it != retired_chains_.end()) {
        TargetChain* c = it->chain;
        const bool grace_elapsed = force_quiescent || (!c->retain_until_unload && now - it->retired_at >= kGracePeriod);
        if (grace_elapsed && c->active_calls.load(std::memory_order_acquire) == 0) {
            free_chain_pages(c);
            delete c;
            it = retired_chains_.erase(it);
        } else {
            ++it;
        }
    }
}

void HookEngine::sweep_retired_stubs_locked(bool force_quiescent) {
    const auto now = std::chrono::steady_clock::now();
    constexpr auto kGracePeriod = std::chrono::milliseconds(50);
    auto it = retired_stubs_.begin();
    while (it != retired_stubs_.end()) {
        const bool grace_elapsed = force_quiescent || (!it->retain_until_unload && now - it->retired_at >= kGracePeriod);
        if (grace_elapsed) {
            if (it->ptr) {
                free_exec_page(it->ptr, it->size);
            }
            it = retired_stubs_.erase(it);
        } else {
            ++it;
        }
    }
}

void HookEngine::free_chain_pages(TargetChain* chain) {
    if (!chain) return;
    for (auto& rd : chain->raw_detours) {
        if (rd.next_stub) {
            free_exec_page(rd.next_stub, rd.next_stub_size);
            rd.next_stub = nullptr;
        }
    }
#if defined(_WIN32)
    if (chain->win64_rt_registered) {
        RtlDeleteFunctionTable(reinterpret_cast<PRUNTIME_FUNCTION>(&chain->win64_rt_fn));
        chain->win64_rt_registered = false;
    }
#else
    if (chain->eh_frame_fde) {
        __deregister_frame(chain->eh_frame_fde);
        chain->eh_frame_fde = nullptr;
    }
#endif
    if (chain->dispatcher_page) {
        free_exec_page(chain->dispatcher_page, chain->dispatcher_size);
        chain->dispatcher_page = nullptr;
    }
    if (chain->head_stub_page) {
        free_exec_page(chain->head_stub_page, chain->head_stub_size);
        chain->head_stub_page = nullptr;
    }
    if (chain->trampoline_page) {
        free_exec_page(chain->trampoline_page, chain->trampoline_page_size);
        chain->trampoline_page = nullptr;
    }
}

bool HookEngine::user_shadow_stack_enabled() {
#if defined(_WIN32)
    // Resolved at run time: Windows 8+ only, and MinGW's default _WIN32_WINNT does not declare it.
    using GetPolicyFn = BOOL(WINAPI*)(HANDLE, int, PVOID, SIZE_T);
    constexpr int kProcessUserShadowStackPolicy = 15; // PROCESS_MITIGATION_POLICY::ProcessUserShadowStackPolicy
    const auto get_policy = reinterpret_cast<GetPolicyFn>(
        reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "GetProcessMitigationPolicy")));
    DWORD flags = 0; // bit 0: EnableUserShadowStack
    if (get_policy && get_policy(GetCurrentProcess(), kProcessUserShadowStackPolicy, &flags, sizeof(flags))) {
        return (flags & 1u) != 0;
    }
#endif
    return false; // older Windows has no user shadow stacks
}

HookEngine::TargetChain* HookEngine::get_or_create_inline_chain_locked(
    uint64_t    target_address,
    const char* expected_bytes_hex,
    nm_status_t& out_status,
    const InlineBody* body) {
    out_status = NM_OK;
    const uint64_t key = make_chain_key(NM_HOOK_INLINE_DETOUR, target_address);
    auto it = chains_.find(key);
    if (it != chains_.end()) {
        if (body || it->second->body_active) {
            out_status = NM_ERR_INVALID_ARG;
            return nullptr;
        }
        if (expected_bytes_hex != nullptr && expected_bytes_hex[0] != '\0') {
            // Verify bytes [0 .. min(N, S)-1] against saved original_bytes (since the
            // stolen prologue at target_address is already patched) and any tail bytes
            // [S .. N-1] directly against live unpatched memory at target_address + S.
            const size_t hex_len = std::strlen(expected_bytes_hex);
            if (hex_len == 0 || (hex_len % 2) != 0) {
                out_status = NM_ERR_INVALID_ARG;
                return nullptr;
            }
            const size_t expected_len = hex_len / 2;
            const size_t stolen_len = it->second->original_bytes.size();
            const size_t prefix_len = std::min(expected_len, stolen_len);

            if (prefix_len > 0) {
                std::string prefix_hex;
                const char* prefix_pattern = expected_bytes_hex;
                if (expected_len > stolen_len) {
                    prefix_hex.assign(expected_bytes_hex, prefix_len * 2);
                    prefix_pattern = prefix_hex.c_str();
                }
                const nm_status_t prefix_st = verify_memory_bytes(
                    static_cast<uint64_t>(reinterpret_cast<uintptr_t>(it->second->original_bytes.data())),
                    prefix_pattern);
                if (prefix_st != NM_OK) {
                    out_status = prefix_st;
                    return nullptr;
                }
            }

            if (expected_len > stolen_len) {
                const nm_status_t tail_st = verify_memory_bytes(
                    target_address + stolen_len,
                    expected_bytes_hex + (stolen_len * 2));
                if (tail_st != NM_OK) {
                    out_status = tail_st;
                    return nullptr;
                }
            }
        }
        return it->second;
    }

    if (expected_bytes_hex != nullptr && expected_bytes_hex[0] != '\0') {
        const nm_status_t verify_st = verify_memory_bytes(target_address, expected_bytes_hex);
        if (verify_st != NM_OK) {
            out_status = verify_st;
            return nullptr;
        }
    }

    auto* target_ptr = reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(target_address));
    size_t stolen_len = compute_stolen_length(target_ptr, kAbsJumpSize);
    if (stolen_len < kAbsJumpSize) {
        out_status = NM_ERR_INVALID_ARG;
        return nullptr;
    }
    // A thread inside a call made from the overwritten bytes returns just past that call; if the hook overwrote that
    // address the thread would resume in the middle of the new jump. Return addresses on other stacks cannot be found
    // reliably, so instead the hook overwrites fewer bytes (5-byte jump) and the relocated call returns to the
    // original code (see relocate_instructions), leaving every return address valid. When that is not possible
    // (indirect or non-final call, CET shadow stacks under which the emulated call's return faults, no trampoline
    // within rel32 reach) the hook is installed as before this change: 14-byte jump, call relocated as a real call.
    constexpr size_t kTrampPageSize = 4096;
    constexpr size_t kHeadStubSize = 4096;
    bool near_jump = false;
    const char* fallback = nullptr;
    if (classify_prologue_calls(target_ptr, stolen_len) != PrologueCalls::None) {
        const size_t near_len = compute_stolen_length(target_ptr, kRelJumpSize);
        const PrologueCalls calls = near_len >= kRelJumpSize ? classify_prologue_calls(target_ptr, near_len)
                                                             : PrologueCalls::Unsafe;
        if (calls == PrologueCalls::Unsafe) {
            fallback = "an indirect call, a call before other instructions or a call into the overwritten bytes";
        } else if (calls == PrologueCalls::FinalRelCall &&
                   (hook_test::assume_shadow_stack.load(std::memory_order_relaxed) || user_shadow_stack_enabled())) {
            fallback = "a call and the process enforces CET shadow stacks";
        } else {
            near_jump = true;
            stolen_len = near_len;
        }
    }

    void* tramp = alloc_exec_near(target_address, kTrampPageSize);
    if (tramp && near_jump &&
        (hook_test::assume_far_trampoline.load(std::memory_order_relaxed) ||
         !fits_i32(static_cast<int64_t>(reinterpret_cast<uintptr_t>(tramp)) - static_cast<int64_t>(target_address + kRelJumpSize)) ||
        !fits_i32(static_cast<int64_t>(reinterpret_cast<uintptr_t>(tramp) + kTrampPageSize) -
                  static_cast<int64_t>(target_address + kRelJumpSize)))) {
        near_jump = false;
        stolen_len = compute_stolen_length(target_ptr, kAbsJumpSize);
        fallback = "a call and no trampoline is within reach of a 5-byte jump";
    }
    if (fallback && tramp) {
        try {
            logger_logf("WARN",
                        "[HOOK] Inline hook at 0x%llX overwrites %s; a thread inside that call while the hook is "
                        "installed or removed may crash",
                        static_cast<unsigned long long>(target_address), fallback);
        } catch (...) {
        }
    }
    if (!tramp) {
        out_status = NM_ERR_ALLOC_FAILED;
        return nullptr;
    }

    // Everything that can fail or throw happens before the target is patched, and is undone here.
    void*        head_stub = nullptr;
    uint8_t*     hop = nullptr;
    TargetChain* chain = nullptr;
    bool         mapped = false;
    auto fail = [&]() -> TargetChain* {
        if (mapped) chains_.erase(key);
        delete chain;
        if (head_stub) free_exec_page(head_stub, kHeadStubSize);
        free_exec_page(tramp, kTrampPageSize);
        out_status = NM_ERR_ALLOC_FAILED;
        return nullptr;
    };

    try {
        std::vector<uint8_t> orig(target_ptr, target_ptr + stolen_len);
        std::vector<uint8_t> relocated;
        std::vector<std::pair<uint16_t, uint16_t>> insn_map;
        if (!relocate_instructions(
                target_address,
                orig.data(),
                stolen_len,
                static_cast<uint64_t>(reinterpret_cast<uintptr_t>(tramp)),
                relocated,
                &insn_map,
                near_jump) ||
            relocated.size() > kTrampPageSize - 16 - kAbsJumpSize) {
            return fail();
        }
        // The trailing jump back maps to the first byte after the stolen prologue.
        insn_map.emplace_back(static_cast<uint16_t>(stolen_len), static_cast<uint16_t>(relocated.size() - kAbsJumpSize));

        std::memcpy(tramp, relocated.data(), relocated.size());
#if defined(_WIN32)
        FlushInstructionCache(GetCurrentProcess(), tramp, relocated.size());
#else
        __builtin___clear_cache(static_cast<char*>(tramp), static_cast<char*>(tramp) + relocated.size());
#endif

        head_stub = alloc_exec_page(kHeadStubSize);
        if (!head_stub) {
            return fail();
        }
        emit_aligned_indirect_jmp_x64(
            static_cast<uint8_t*>(head_stub),
            static_cast<uint64_t>(reinterpret_cast<uintptr_t>(tramp)));
        if (near_jump) {
            // The 5-byte jump at the target reaches this hop after the relocated code, which jumps to head_stub.
            hop = static_cast<uint8_t*>(tramp) + ((relocated.size() + 15u) & ~size_t{15});
            emit_abs_jmp_x64(hop, static_cast<uint64_t>(reinterpret_cast<uintptr_t>(head_stub)));
#if defined(_WIN32)
            FlushInstructionCache(GetCurrentProcess(), hop, kAbsJumpSize);
#else
            __builtin___clear_cache(reinterpret_cast<char*>(hop), reinterpret_cast<char*>(hop) + kAbsJumpSize);
#endif
        }

        chain = new TargetChain();
        chain->kind = NM_HOOK_INLINE_DETOUR;
        chain->target_address = target_address;
        chain->original_bytes = std::move(orig);
        chain->insn_map = std::move(insn_map);
        chain->relocated_size = relocated.size();
        chain->trampoline_page = tramp;
        chain->trampoline_page_size = kTrampPageSize;
        chain->original_callable = tramp;
        chain->head_stub_page = head_stub;
        chain->head_stub_size = kHeadStubSize;

        chains_.emplace(key, chain);
        mapped = true;
    } catch (...) {
        return fail();
    }

    // Patch target: a jump to head_stub (14-byte abs, or 5-byte rel32 via the hop) + NOP padding. head_stub leads to
    // the trampoline, so the target behaves as before until a hook is linked.
    uint8_t patch[64];
    if (stolen_len > sizeof(patch)) {
        return fail(); // unreachable: compute_stolen_length returns at most 64
    }
    std::memset(patch, 0x90, sizeof(patch));
    if (near_jump) {
        const int64_t rel = static_cast<int64_t>(reinterpret_cast<uintptr_t>(hop)) -
                            static_cast<int64_t>(target_address + kRelJumpSize);
        patch[0] = 0xE9u;
        const int32_t rel32 = static_cast<int32_t>(rel); // in range: checked against the whole page above
        std::memcpy(patch + 1, &rel32, sizeof(rel32));
    } else {
        emit_abs_jmp_x64(patch, static_cast<uint64_t>(reinterpret_cast<uintptr_t>(head_stub)));
    }
    if (body) {
        // Defer publication until the detour and its original are linked. The prologue and
        // both body edits then commit (or restore) as a single frozen rewrite.
        try {
            const auto& a = body->first;
            const auto& b = body->second;
            if (!body->active) return fail();
            if (!a.size && !b.size && !a.bytes && !b.bytes && !a.address && !b.address) {
                chain->body_active = body->active;
                chain->pending_patch.assign(patch, patch + stolen_len);
                return chain;
            }
            chain->has_body_edits = true;
            if (!a.bytes || !b.bytes || !a.size || !b.size ||
                a.address < target_address + stolen_len || b.address <= a.address ||
                a.size > b.address - a.address || b.address - target_address > 4096 ||
                b.size > 4096 - (b.address - target_address)) return fail();
            const auto size = b.address - target_address + b.size;
            chain->body_active = body->active;
            chain->original_bytes.assign(target_ptr, target_ptr + size);
            chain->pending_patch = chain->original_bytes;
            std::memcpy(chain->pending_patch.data(), patch, stolen_len);
            for (const auto& edit : {a, b}) {
                std::memcpy(chain->pending_patch.data() + (edit.address - target_address), edit.bytes, edit.size);
            }
            return chain;
        } catch (...) {
            return fail();
        }
    }
    if (!patch_prologue(chain, patch, true)) {
        return fail();
    }
    return chain;
}

HookEngine::TargetChain* HookEngine::get_or_create_vtable_chain_locked(
    void*       vtable_address,
    uint32_t    slot_index,
    nm_status_t& out_status) {
    out_status = NM_OK;
    auto** slots = static_cast<void**>(vtable_address);
    void** slot_ptr = &slots[slot_index];
    const uint64_t target_key = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(slot_ptr));
    const uint64_t key = make_chain_key(NM_HOOK_VTABLE_SLOT, target_key);

    auto it = chains_.find(key);
    if (it != chains_.end()) {
        return it->second;
    }

    constexpr size_t kHeadStubSize = 4096;
    void* head_stub = alloc_exec_page(kHeadStubSize);
    if (!head_stub) {
        out_status = NM_ERR_ALLOC_FAILED;
        return nullptr;
    }

    void* orig_fn = *slot_ptr;
    emit_aligned_indirect_jmp_x64(
        static_cast<uint8_t*>(head_stub),
        static_cast<uint64_t>(reinterpret_cast<uintptr_t>(orig_fn)));

    // Register the chain before the slot is redirected, so an allocation failure leaves the vtable untouched.
    TargetChain* chain = nullptr;
    try {
        chain = new TargetChain();
        chain->kind = NM_HOOK_VTABLE_SLOT;
        chain->target_address = target_key;
        chain->original_vtable_fn = orig_fn;
        chain->original_callable = orig_fn;
        chain->head_stub_page = head_stub;
        chain->head_stub_size = kHeadStubSize;
        chains_.emplace(key, chain);
    } catch (...) {
        delete chain;
        free_exec_page(head_stub, kHeadStubSize);
        out_status = NM_ERR_ALLOC_FAILED;
        return nullptr;
    }

    if (!write_protected_memory(slot_ptr, &head_stub, sizeof(void*))) {
        chains_.erase(key);
        delete chain;
        free_exec_page(head_stub, kHeadStubSize);
        out_status = NM_ERR_ALLOC_FAILED;
        return nullptr;
    }
    return chain;
}

void HookEngine::relink_chain_locked(TargetChain* chain) {
    if (!chain) return;

    bool has_chain_callbacks = false;
    {
        std::lock_guard<std::mutex> clock(chain->chain_mutex);
        has_chain_callbacks = !chain->pre_hooks.empty() || !chain->post_hooks.empty();
    }

    uint64_t tail_target = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(chain->original_callable));
    if (has_chain_callbacks) {
        if (!chain->dispatcher_page) {
            chain->dispatcher_page = build_dispatcher_stub(chain, chain->dispatcher_size);
        }
        if (chain->dispatcher_page) {
            tail_target = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(chain->dispatcher_page));
        }
    }

    // Link raw detours in reverse installation order: head -> latest -> ... -> oldest -> tail_target
    uint64_t next_target = tail_target;
    for (size_t i = 0; i < chain->raw_detours.size(); ++i) {
        auto& node = chain->raw_detours[i];
        update_indirect_slot(node.next_stub, next_target);
        next_target = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(node.detour_fn));
    }

    update_indirect_slot(chain->head_stub_page, next_target);
}

namespace {
// Release store into the caller's out slot, so a detour that acquire-loads it sees the trampoline it points to.
void publish_out_slot(void** slot, void* value) noexcept {
    if (!slot) return;
    if ((reinterpret_cast<uintptr_t>(slot) % alignof(void*)) == 0) {
        std::atomic_ref<void*>(*slot).store(value, std::memory_order_release);
    } else {
        // shortcut: a misaligned C-ABI slot cannot be stored atomically; callers must align it to read it race-free.
        std::atomic_thread_fence(std::memory_order_release);
        std::memcpy(static_cast<void*>(slot), &value, sizeof(value));
    }
}
} // namespace

void HookEngine::retire_empty_chain_locked(TargetChain* chain) {
    if (!chain->raw_detours.empty()) return;
    {
        std::lock_guard<std::mutex> clock(chain->chain_mutex);
        if (!chain->pre_hooks.empty() || !chain->post_hooks.empty()) return;
    }
    // The head stub must lead to the original before the target is unpatched.
    relink_chain_locked(chain);

    bool restored = false;
    if (chain->kind == NM_HOOK_INLINE_DETOUR) {
        restored = (chain->body_active && !chain->target_bytes_touched) ||
                   patch_prologue(chain, chain->original_bytes.data(), false);
    } else {
        auto* slot_ptr = reinterpret_cast<void**>(static_cast<uintptr_t>(chain->target_address));
        restored = write_protected_memory(slot_ptr, &chain->original_vtable_fn, sizeof(void*));
    }
    if (!restored) {
        // The target still jumps through the head stub to the original, so keeping the empty chain is correct;
        // the next install reuses it.
        return;
    }

    // Never immediately free_chain_pages/delete chain: an in-flight thread may have
    // loaded head_stub or vtable[slot] right before entering dispatcher_page's lock add,
    // or just exited lock sub before ret.
    chains_.erase(make_chain_key(chain->kind, chain->target_address));
    try {
        retired_chains_.push_back(RetiredChain{chain, std::chrono::steady_clock::now()});
    } catch (...) {
        // shortcut: leaks the chain's pages if the retire list cannot grow (freeing now could hit an in-flight call).
    }
}

nm_status_t HookEngine::install_raw_locked(
    TargetChain*      chain,
    nm_hook_kind_t    kind,
    uint64_t          target_key,
    void*             detour_fn,
    void**            out_trampoline,
    nm_hook_handle_t* out_handle,
    ContinuationLifetime lifetime) {
    constexpr size_t kNextStubSize = 4096;
    void* next_stub = alloc_exec_page(kNextStubSize);
    const nm_hook_handle_t handle = next_handle_;
    bool registered = false;
    try {
        if (!next_stub) throw std::bad_alloc();
        // Register the handle and the node while the hook is not live, so a failure here leaves nothing behind.
        handles_.emplace(handle, HandleLocation{kind, target_key, HandleLocation::RawDetour});
        registered = true;
        chain->raw_detours.push_back(RawDetourNode{handle, detour_fn, next_stub, kNextStubSize});
    } catch (...) {
        if (registered) handles_.erase(handle);
        free_exec_page(next_stub, kNextStubSize);
        retire_empty_chain_locked(chain);
        return NM_ERR_ALLOC_FAILED;
    }
    ++next_handle_;
    emit_aligned_indirect_jmp_x64(
        static_cast<uint8_t*>(next_stub),
        static_cast<uint64_t>(reinterpret_cast<uintptr_t>(chain->original_callable)));

    // Publish before relinking: from the relink on, the detour can run on a game thread and call its trampoline.
    publish_out_slot(out_trampoline, next_stub);
    relink_chain_locked(chain);
    if (chain->body_active && !patch_prologue(chain, chain->pending_patch.data(), true)) {
        publish_out_slot(out_trampoline, nullptr);
        handles_.erase(handle);
        chain->raw_detours.pop_back();
        free_exec_page(next_stub, kNextStubSize);
        retire_empty_chain_locked(chain);
        return NM_ERR_ALLOC_FAILED;
    }

    // Raw detours never increment chain->active_calls, so freeing continuation stubs or
    // trampolines after a fixed grace period risks UAF on long-running detours (AUD-N005).
    // Retain raw detour continuation pages until ~HookEngine() / force_quiescent sweep.
    (void)lifetime;
    chain->raw_detours.back().retain_until_unload = true;
    chain->retain_until_unload = true;
    *out_handle = handle;
    return NM_OK;
}

nm_status_t HookEngine::install_inline(
    uint64_t          target_address,
    const char*       expected_bytes_hex,
    void*             detour_fn,
    void**            out_trampoline,
    nm_hook_handle_t* out_handle,
    const InlineBody* body,
    ContinuationLifetime lifetime) noexcept {
    if (target_address == 0 || detour_fn == nullptr || out_handle == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    try {
        std::lock_guard<std::mutex> lock(mutex_);
        sweep_retired_chains_locked(false);
        sweep_retired_stubs_locked(false);

        nm_status_t st = NM_OK;
        TargetChain* chain = get_or_create_inline_chain_locked(target_address, expected_bytes_hex, st, body);
        if (!chain) {
            return st;
        }
        return install_raw_locked(chain, NM_HOOK_INLINE_DETOUR, target_address, detour_fn, out_trampoline, out_handle, lifetime);
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

nm_status_t HookEngine::install_vtable(
    void*             vtable_address,
    uint32_t          slot_index,
    void*             detour_fn,
    void**            out_original_fn,
    nm_hook_handle_t* out_handle,
    ContinuationLifetime lifetime) noexcept {
    if (vtable_address == nullptr || detour_fn == nullptr || out_handle == nullptr) {
        return NM_ERR_INVALID_ARG;
    }

    auto** slots = static_cast<void**>(vtable_address);
    const uint64_t target_key = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&slots[slot_index]));

    try {
        std::lock_guard<std::mutex> lock(mutex_);
        sweep_retired_chains_locked(false);
        sweep_retired_stubs_locked(false);

        nm_status_t st = NM_OK;
        TargetChain* chain = get_or_create_vtable_chain_locked(vtable_address, slot_index, st);
        if (!chain) {
            return st;
        }
        return install_raw_locked(chain, NM_HOOK_VTABLE_SLOT, target_key, detour_fn, out_original_fn, out_handle, lifetime);
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

nm_status_t HookEngine::install_chain_locked(
    TargetChain*             chain,
    nm_hook_kind_t           kind,
    uint64_t                 target_key,
    nm_hook_phase_t          phase,
    int32_t                  priority,
    nm_hook_chain_callback_t cb,
    void*                    user_data,
    nm_hook_handle_t*        out_handle) {
    const nm_hook_handle_t handle = next_handle_;
    const ChainNode node{handle, priority, cb, user_data};
    auto& vec = (phase == NM_HOOK_PHASE_PRE) ? chain->pre_hooks : chain->post_hooks;
    auto drop_node = [&] {
        std::lock_guard<std::mutex> clock(chain->chain_mutex);
        vec.erase(std::remove_if(vec.begin(), vec.end(),
                                 [handle](const ChainNode& n) { return n.handle == handle; }),
                  vec.end());
    };
    const std::vector<ChainNode>* const old_pre = chain->pre_view.load(std::memory_order_relaxed);
    const std::vector<ChainNode>* const old_post = chain->post_view.load(std::memory_order_relaxed);

    bool registered = false;
    bool added = false;
    try {
        handles_.emplace(
            handle,
            HandleLocation{
                kind,
                target_key,
                (phase == NM_HOOK_PHASE_PRE) ? HandleLocation::PreHook : HandleLocation::PostHook,
            });
        registered = true;
        std::lock_guard<std::mutex> clock(chain->chain_mutex);
        vec.push_back(node);
        added = true;
        std::sort(vec.begin(), vec.end(), [](const ChainNode& a, const ChainNode& b) {
            if (a.priority != b.priority) return a.priority < b.priority;
            return a.handle < b.handle;
        });
        publish_views_locked(chain); // strong guarantee: on throw the live views are unchanged
    } catch (...) {
        if (added) drop_node();
        if (registered) handles_.erase(handle);
        retire_empty_chain_locked(chain);
        return NM_ERR_ALLOC_FAILED;
    }
    ++next_handle_;

    relink_chain_locked(chain);
    if (!chain->dispatcher_page) {
        // Dispatcher alloc failed: the node was never reachable; put the previous views back (still owned by chain->views).
        drop_node();
        chain->pre_view.store(old_pre, std::memory_order_release);
        chain->post_view.store(old_post, std::memory_order_release);
        handles_.erase(handle);
        retire_empty_chain_locked(chain);
        return NM_ERR_ALLOC_FAILED;
    }

    *out_handle = handle;
    return NM_OK;
}

nm_status_t HookEngine::install_inline_chain(
    uint64_t                 target_address,
    const char*              expected_bytes_hex,
    nm_hook_phase_t          phase,
    int32_t                  priority,
    nm_hook_chain_callback_t cb,
    void*                    user_data,
    nm_hook_handle_t*        out_handle) noexcept {
    if (target_address == 0 || cb == nullptr || out_handle == nullptr ||
        (phase != NM_HOOK_PHASE_PRE && phase != NM_HOOK_PHASE_POST)) {
        return NM_ERR_INVALID_ARG;
    }

    try {
        std::lock_guard<std::mutex> lock(mutex_);
        sweep_retired_chains_locked(false);
        sweep_retired_stubs_locked(false);

        nm_status_t st = NM_OK;
        TargetChain* chain = get_or_create_inline_chain_locked(target_address, expected_bytes_hex, st);
        if (!chain) {
            return st;
        }
        return install_chain_locked(chain, NM_HOOK_INLINE_DETOUR, target_address, phase, priority, cb, user_data, out_handle);
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

nm_status_t HookEngine::install_vtable_chain(
    void*                    vtable_address,
    uint32_t                 slot_index,
    nm_hook_phase_t          phase,
    int32_t                  priority,
    nm_hook_chain_callback_t cb,
    void*                    user_data,
    nm_hook_handle_t*        out_handle) noexcept {
    if (vtable_address == nullptr || cb == nullptr || out_handle == nullptr ||
        (phase != NM_HOOK_PHASE_PRE && phase != NM_HOOK_PHASE_POST)) {
        return NM_ERR_INVALID_ARG;
    }

    auto** slots = static_cast<void**>(vtable_address);
    const uint64_t target_key = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&slots[slot_index]));

    try {
        std::lock_guard<std::mutex> lock(mutex_);
        sweep_retired_chains_locked(false);
        sweep_retired_stubs_locked(false);

        nm_status_t st = NM_OK;
        TargetChain* chain = get_or_create_vtable_chain_locked(vtable_address, slot_index, st);
        if (!chain) {
            return st;
        }
        return install_chain_locked(chain, NM_HOOK_VTABLE_SLOT, target_key, phase, priority, cb, user_data, out_handle);
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

nm_status_t HookEngine::remove_locked(nm_hook_handle_t handle) {
    auto hit = handles_.find(handle);
    if (hit == handles_.end()) {
        return NM_ERR_HOOK_NOT_FOUND;
    }
    int fail_n = hook_test::fail_remove.load(std::memory_order_relaxed);
    while (fail_n > 0) {
        if (hook_test::fail_remove.compare_exchange_weak(fail_n, fail_n - 1, std::memory_order_relaxed)) {
            return NM_ERR_ALLOC_FAILED;
        }
    }

    const HandleLocation loc = hit->second;
    const uint64_t key = make_chain_key(loc.kind, loc.target_address);
    auto cit = chains_.find(key);
    if (cit == chains_.end()) {
        handles_.erase(hit);
        return NM_ERR_HOOK_NOT_FOUND;
    }

    // Grow the retire lists up front: after the node is unlinked nothing below may fail.
    retired_stubs_.reserve(retired_stubs_.size() + 1);
    retired_chains_.reserve(retired_chains_.size() + 1);

    TargetChain* chain = cit->second;
    if (chain->body_active && !patch_prologue(chain, chain->original_bytes.data(), false)) {
        return NM_ERR_ALLOC_FAILED;
    }
    if (loc.sub_kind == HandleLocation::RawDetour) {
        for (auto it = chain->raw_detours.begin(); it != chain->raw_detours.end(); ++it) {
            if (it->handle == handle) {
                if (it->next_stub) {
                    if (it->retain_until_unload) {
                        // Late callers must reach only the retained original, never a removed peer.
                        update_indirect_slot(it->next_stub, reinterpret_cast<uintptr_t>(chain->original_callable));
                    }
                    retired_stubs_.push_back(RetiredStub{
                        it->next_stub,
                        it->next_stub_size,
                        std::chrono::steady_clock::now(),
                        it->retain_until_unload,
                    });
                    it->next_stub = nullptr;
                    it->next_stub_size = 0;
                }
                chain->raw_detours.erase(it);
                break;
            }
        }
    } else {
        std::lock_guard<std::mutex> clock(chain->chain_mutex);
        auto& vec = (loc.sub_kind == HandleLocation::PreHook) ? chain->pre_hooks : chain->post_hooks;
        const auto nit = std::find_if(vec.begin(), vec.end(), [handle](const ChainNode& n) { return n.handle == handle; });
        if (nit != vec.end()) {
            const ChainNode removed = *nit;
            vec.erase(nit);
            try {
                publish_views_locked(chain);
            } catch (...) {
                // Put the node back (the erase left capacity for it): the hook stays installed and registered.
                vec.push_back(removed);
                std::sort(vec.begin(), vec.end(), [](const ChainNode& a, const ChainNode& b) {
                    if (a.priority != b.priority) return a.priority < b.priority;
                    return a.handle < b.handle;
                });
                return NM_ERR_ALLOC_FAILED;
            }
        }
    }
    handles_.erase(hit);

    relink_chain_locked(chain);
    retire_empty_chain_locked(chain);

    sweep_retired_chains_locked(false);
    sweep_retired_stubs_locked(false);
    return NM_OK;
}

nm_status_t HookEngine::remove(nm_hook_handle_t handle) noexcept {
    if (handle == NM_HOOK_INVALID) {
        return NM_ERR_INVALID_ARG;
    }
    try {
        std::lock_guard<std::mutex> lock(mutex_);
        return remove_locked(handle);
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

bool HookEngine::remove_registered(std::vector<nm_hook_handle_t>& handles) noexcept {
    size_t pending = 0;
    for (nm_hook_handle_t handle : handles) {
        const nm_status_t st = remove(handle);
        if (st != NM_OK && st != NM_ERR_HOOK_NOT_FOUND) handles[pending++] = handle;
    }
    handles.resize(pending);
    return pending == 0;
}

bool HookEngine::remove_all() noexcept {
    try {
        std::lock_guard<std::mutex> lock(mutex_);
        // Neither operation inserts into the map being visited. Advance before the
        // erase so we visit every registration once, even if a removal fails.
        for (auto it = handles_.begin(); it != handles_.end();) {
            const auto handle = (it++)->first;
            try {
                (void)remove_locked(handle);
            } catch (...) {
                // Failed reservations leave the handle registered for retry.
            }
        }
        // An empty chain can still be linked after an unsuccessful restoration.
        for (auto it = chains_.begin(); it != chains_.end();) {
            auto* chain = (it++)->second;
            retire_empty_chain_locked(chain);
        }
        if (!handles_.empty() || !chains_.empty()) return false;
        for (const auto& retired : retired_chains_) {
            if (retired.chain->active_calls.load(std::memory_order_acquire) != 0) return false;
        }
        sweep_retired_chains_locked(false);
        sweep_retired_stubs_locked(false);
        return true;
    } catch (...) {
        return false;
    }
}

void HookEngine::read_original_bytes(uint64_t address, uint8_t* buf, size_t len) const {
    if (buf == nullptr || len == 0) return;
    const uint64_t end = address + len;
    // One critical section: a remove() between the live copy and the overlay would leave jump bytes in buf.
    std::lock_guard<std::mutex> lock(mutex_);
    std::memcpy(buf, reinterpret_cast<const void*>(static_cast<uintptr_t>(address)), len);
    for (const auto& entry : chains_) {
        const TargetChain* chain = entry.second;
        if (chain == nullptr || chain->kind != NM_HOOK_INLINE_DETOUR) continue;
        const uint64_t hook_start = chain->target_address;
        const uint64_t hook_end = hook_start + chain->original_bytes.size();
        const uint64_t from = std::max(address, hook_start);
        const uint64_t to = std::min(end, hook_end);
        if (from >= to) continue;
        std::memcpy(buf + (from - address), chain->original_bytes.data() + (from - hook_start), static_cast<size_t>(to - from));
    }
}

uint32_t HookEngine::chain_active_calls(nm_hook_kind_t kind, uint64_t target_address) const {
    std::lock_guard<std::mutex> lock(mutex_);
    const uint64_t key = make_chain_key(kind, target_address);
    auto it = chains_.find(key);
    if (it != chains_.end() && it->second != nullptr) {
        return it->second->active_calls.load(std::memory_order_acquire);
    }
    return 0;
}

size_t HookEngine::retired_chain_count() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return retired_chains_.size();
}

size_t HookEngine::retired_stub_count() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return retired_stubs_.size();
}

void HookEngine::sweep_retired_now(bool force_quiescent) {
    std::lock_guard<std::mutex> lock(mutex_);
    sweep_retired_chains_locked(force_quiescent);
    sweep_retired_stubs_locked(force_quiescent);
}

} // namespace nativemods
