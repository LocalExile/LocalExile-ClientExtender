#include "passive_tree_patch.hpp"
#include "atlas_cluster_jewels.hpp"

#include "hook_engine.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <thread>

#if defined(_WIN32)
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#endif

namespace nativemods::passive_tree_patch {

namespace {

// Pattern element: negative value means wildcard byte ('??').
struct Pattern {
    const int16_t* bytes;
    size_t         len;
};

bool matches_at(const uint8_t* buf, size_t offset, const Pattern& pat) noexcept {
    for (size_t i = 0; i < pat.len; ++i) {
        const int16_t expected = pat.bytes[i];
        if (expected >= 0 && buf[offset + i] != static_cast<uint8_t>(expected)) {
            return false;
        }
    }
    return true;
}

// Finds all occurrences in [start, end). Returns count (capped at 2) and writes the first offset to out_first.
size_t find_unique_in_range(
    const uint8_t* buf,
    size_t         start,
    size_t         end,
    const Pattern& pat,
    size_t&        out_first) noexcept {
    if (!buf || pat.len == 0 || end <= start || (end - start) < pat.len) {
        return 0;
    }
    const size_t limit = end - pat.len;
    size_t count = 0;
    const int16_t first_byte = pat.bytes[0];
    for (size_t i = start; i <= limit; ++i) {
        if (first_byte >= 0 && buf[i] != static_cast<uint8_t>(first_byte)) {
            continue;
        }
        if (matches_at(buf, i, pat)) {
            if (count == 0) {
                out_first = i;
            }
            ++count;
            if (count > 1) {
                return count;
            }
        }
    }
    return count;
}

// Bug 1: 54-byte raw PassiveSkills.dat row-index calculation + trailing `cmp r9, [r15 + 0x18]; jae ...`
// Verified at 0x141f02101..0x141f0213c in Game.patched.exe 3.29.3d (unique in .text).
constexpr int16_t kBug1PatternBytes[] = {
    0x49, 0x8D, 0x4E, 0x08,                         // lea rcx, [r14 + 8]
    0xE8, -1,   -1,   -1,   -1,                     // call dat_ensure_loaded
    0x49, 0x8B, 0x46, 0x08,                         // mov rax, [r14 + 8]
    0x48, 0x8B, 0x48, 0x28,                         // mov rcx, [rax + 0x28]
    0x4D, 0x8B, 0x06,                               // mov r8, [r14]
    0x4C, 0x2B, 0x01,                               // sub r8, [rcx]
    0x48, 0xB8, 0x2F, 0xE0, 0xF5, 0x36, 0xFA, 0x43, 0x21, 0xB9, // movabs rax, 0xb92143fa36f5e02f
    0x49, 0xF7, 0xE8,                               // imul r8
    0x4D, 0x8D, 0x0C, 0x10,                         // lea r9, [r8 + rdx]
    0x49, 0xC1, 0xF9, 0x08,                         // sar r9, 8
    0x49, 0x8B, 0xC1,                               // mov rax, r9
    0x48, 0xC1, 0xE8, 0x3F,                         // shr rax, 0x3f
    0x4C, 0x03, 0xC8,                               // add r9, rax
    0x4D, 0x3B, 0x4F, 0x18,                         // cmp r9, [r15 + 0x18]
    0x73, -1,                                       // jae skip
};
constexpr Pattern kBug1Pattern{kBug1PatternBytes, sizeof(kBug1PatternBytes) / sizeof(kBug1PatternBytes[0])};
static_assert(kBug1PatchSize == 54u, "Bug 1 replacement covers bytes [0..54) before `cmp r9, [r15 + 0x18]`");

// Bug 2 context: mainGraph load + FindConnectedMainNodes call + `mov edx, 0xea; mov rcx, r13; call resize; mov rsi, [rsi + 0x2a0]`
// Immediate `0xea` starts at offset +10 within this pattern.
constexpr int16_t kBug2PatternBytes[] = {
    0x48, 0x8B, 0x48, 0x28,                         // mov rcx, [rax + 0x28]  (mainGraph)
    0xE8, -1,   -1,   -1,   -1,                     // call FindConnectedMainNodes
    0xBA, 0xEA, 0x00, 0x00, 0x00,                   // mov edx, 0xea  (6 * 39)
    0x49, 0x8B, 0xCD,                               // mov rcx, r13   (visitedCluster)
    0xE8, -1,   -1,   -1,   -1,                     // call BitVector::resize
    0x48, 0x8B, 0xB6, 0xA0, 0x02, 0x00, 0x00,       // mov rsi, [rsi + 0x2a0]
};
constexpr Pattern kBug2Pattern{kBug2PatternBytes, sizeof(kBug2PatternBytes) / sizeof(kBug2PatternBytes[0])};
constexpr size_t  kBug2ImmOffsetInPattern = 10u;

// PassiveSkillTree::FindConnectedNodes entry prologue (31 bytes).
constexpr int16_t kEntryPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x10,                   // mov [rsp + 0x10], rbx
    0x48, 0x89, 0x6C, 0x24, 0x18,                   // mov [rsp + 0x18], rbp
    0x48, 0x89, 0x74, 0x24, 0x20,                   // mov [rsp + 0x20], rsi
    0x57,                                           // push rdi
    0x41, 0x54,                                     // push r12
    0x41, 0x55,                                     // push r13
    0x41, 0x56,                                     // push r14
    0x41, 0x57,                                     // push r15
    0x48, 0x83, 0xEC, 0x60,                         // sub rsp, 0x60
    0x4D, 0x8B, 0xE1,                               // mov r12, r9
};
constexpr Pattern kEntryPattern{kEntryPatternBytes, sizeof(kEntryPatternBytes) / sizeof(kEntryPatternBytes[0])};

// Structural verification that `[rsi + 0x160]` is loaded before FindConnectedMainNodes.
constexpr int16_t kLoadHolderPatternBytes[] = {
    0x48, 0x8B, 0x86, 0x60, 0x01, 0x00, 0x00,       // mov rax, [rsi + 0x160]
};
constexpr Pattern kLoadHolderPattern{kLoadHolderPatternBytes, sizeof(kLoadHolderPatternBytes) / sizeof(kLoadHolderPatternBytes[0])};

// mainGraph->nodeMap.find (0x140833450 in 3.29.3d; unique across entire .text with wildcarded hash rel32).
constexpr int16_t kNodeMapFindPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18,                   // mov [rsp + 0x18], rbx
    0x48, 0x89, 0x74, 0x24, 0x20,                   // mov [rsp + 0x20], rsi
    0x57,                                           // push rdi
    0x48, 0x83, 0xEC, 0x20,                         // sub rsp, 0x20
    0x48, 0x8B, 0x41, 0x08,                         // mov rax, [rcx + 8]
    0x49, 0x8B, 0xF0,                               // mov rsi, r8
    0x48, 0x8B, 0xDA,                               // mov rbx, rdx
    0x48, 0x8B, 0xF9,                               // mov rdi, rcx
    0x48, 0x39, 0x01,                               // cmp [rcx], rax
    0x75, 0x16,                                     // jne +0x16
    0x48, 0x89, 0x02,                               // mov [rdx], rax
    0x48, 0x8B, 0xC2,                               // mov rax, rdx
    0x48, 0x8B, 0x5C, 0x24, 0x40,                   // mov rbx, [rsp + 0x40]
    0x48, 0x8B, 0x74, 0x24, 0x48,                   // mov rsi, [rsp + 0x48]
    0x48, 0x83, 0xC4, 0x20,                         // add rsp, 0x20
    0x5F,                                           // pop rdi
    0xC3,                                           // ret
    0x48, 0x89, 0x6C, 0x24, 0x38,                   // mov [rsp + 0x38], rbp
    0x48, 0x8B, 0xD6,                               // mov rdx, rsi
    0x48, 0xBD, 0x15, 0x7C, 0x4A, 0x7F, 0xB9, 0x79, 0x37, 0x9E, // movabs rbp, 0x9e3779b97f4a7c15
    0xE8, -1,   -1,   -1,   -1,                     // call hash_key
    0x4C, 0x8B, 0x57, 0x18,                         // mov r10, [rdi + 0x18]
    0x48, 0x8B, 0xC8,                               // mov rcx, rax
    0x48, 0x8B, 0xC5,                               // mov rax, rbp
    0x48, 0x8B, 0x6C, 0x24, 0x38,                   // mov rbp, [rsp + 0x38]
    0x48, 0xF7, 0xE1,                               // mul rcx
    0x0F, 0xB6, 0x4F, 0x3E,                         // movzx ecx, byte ptr [rdi + 0x3e]
    0x4C, 0x8B, 0xC0,                               // mov r8, rax
    0x4C, 0x33, 0xC2,                               // xor r8, rdx
    0x45, 0x0F, 0xB6, 0xC8,                         // movzx r9d, r8b
    0x49, 0xD3, 0xE8,                               // shr r8, cl
    0x41, 0x0F, 0xBA, 0xE9, 0x08,                   // bts r9d, 8
    0x41, 0x8B, 0xC0,                               // mov eax, r8d
    0x45, 0x3B, 0x0C, 0xC2,                         // cmp r9d, [r10 + rax*8]
    0x75, 0x2F,                                     // jne +0x2f
    0x41, 0x8B, 0x44, 0xC2, 0x04,                   // mov eax, [r10 + rax*8 + 4]
    0x48, 0x8D, 0x0C, 0x40,                         // lea rcx, [rax + rax*2] (24B entry stride)
    0x48, 0x8B, 0x07,                               // mov rax, [rdi]
    0x48, 0x8D, 0x14, 0xC8,                         // lea rdx, [rax + rcx*8]
    0x48, 0x8B, 0x04, 0xC8,                         // mov rax, [rax + rcx*8]
    0x48, 0x39, 0x06,                               // cmp [rsi], rax
};
constexpr Pattern kNodeMapFindPattern{
    kNodeMapFindPatternBytes, sizeof(kNodeMapFindPatternBytes) / sizeof(kNodeMapFindPatternBytes[0])};

constexpr size_t kMaxWindowBeforeBug1 = 0x120u;
constexpr size_t kMaxWindowBeforeBug2 = 0x120u;

// AtlasPassiveTreeMasteryClick unchecked AtlasSubTree lookup (0x1409a0f75 in 3.29.3d; unique in .text).
constexpr int16_t kAtlasMasteryCrashPatternBytes[] = {
    0x48, 0x8B, 0x86, 0x98, 0x02, 0x00, 0x00,       // mov rax, [rsi + 0x298]
    0x48, 0x8B, 0x58, 0x08,                         // mov rbx, [rax + 8]
    0x48, 0x8D, 0x8B, 0xD4, 0x00, 0x00, 0x00,       // lea rcx, [rbx + 0xd4]
    0xE8, -1,   -1,   -1,   -1,                     // call dat_ensure_loaded
    0x4C, 0x8B, 0xA3, 0xCC, 0x00, 0x00, 0x00,       // mov r12, [rbx + 0xcc]
    0x4C, 0x2B, 0x20,                               // sub r12, [rax]
    0x49, 0xC1, 0xFC, 0x03,                         // sar r12, 3
};
constexpr Pattern kAtlasMasteryCrashPattern{
    kAtlasMasteryCrashPatternBytes,
    sizeof(kAtlasMasteryCrashPatternBytes) / sizeof(kAtlasMasteryCrashPatternBytes[0])};

// AtlasPassiveTreeMasteryClick entry prologue (0x1409a0e40 in 3.29.3d; unique in .text, delta 0x135 before crash site).
constexpr int16_t kAtlasMasteryEntryPatternBytes[] = {
    0x48, 0x8B, 0xC4,                               // mov rax, rsp
    0x48, 0x89, 0x58, 0x18,                         // mov [rax + 0x18], rbx
    0x48, 0x89, 0x50, 0x10,                         // mov [rax + 0x10], rdx
    0x48, 0x89, 0x48, 0x08,                         // mov [rax + 8], rcx
    0x55,                                           // push rbp
    0x56,                                           // push rsi
    0x57,                                           // push rdi
    0x41, 0x54,                                     // push r12
    0x41, 0x55,                                     // push r13
    0x41, 0x56,                                     // push r14
    0x41, 0x57,                                     // push r15
    0x48, 0x8D, 0x6C, 0x24, 0x90,                   // lea rbp, [rsp - 0x70]
    0x48, 0x81, 0xEC, 0x70, 0x01, 0x00, 0x00,       // sub rsp, 0x170
    0x0F, 0x29, 0x70, 0xB8,                         // movaps [rax - 0x48], xmm6
    0x49, 0x8B, 0xD8,                               // mov rbx, r8
    0x48, 0x8B, 0xF2,                               // mov rsi, rdx
    0x48, 0x8B, 0xF9,                               // mov rdi, rcx
};
constexpr Pattern kAtlasMasteryEntryPattern{
    kAtlasMasteryEntryPatternBytes,
    sizeof(kAtlasMasteryEntryPatternBytes) / sizeof(kAtlasMasteryEntryPatternBytes[0])};
constexpr size_t kMaxWindowBeforeAtlasMasteryCrash = 0x200u;

// PassiveSkillTreeUI::RenderAscendancyPanels (0x14099b090 in 3.29.3d; unique in .text).
// Draws opaque Ascendancy wheel panels between RenderGroups(0) and RenderGroups(1).
constexpr int16_t kRenderAscendancyPanelsPatternBytes[] = {
    0x48, 0x8B, 0xC4,                               // mov rax, rsp
    0x48, 0x89, 0x58, 0x10,                         // mov [rax + 0x10], rbx
    0x48, 0x89, 0x70, 0x18,                         // mov [rax + 0x18], rsi
    0x55,                                           // push rbp
    0x57,                                           // push rdi
    0x41, 0x54,                                     // push r12
    0x41, 0x56,                                     // push r14
    0x41, 0x57,                                     // push r15
    0x48, 0x8D, 0xA8, 0x18, 0xFC, 0xFF, 0xFF,       // lea rbp, [rax - 0x3e8]
    0x48, 0x81, 0xEC, 0xC0, 0x04, 0x00, 0x00,       // sub rsp, 0x4c0
};
constexpr Pattern kRenderAscendancyPanelsPattern{
    kRenderAscendancyPanelsPatternBytes,
    sizeof(kRenderAscendancyPanelsPatternBytes) / sizeof(kRenderAscendancyPanelsPatternBytes[0])};

// PassiveSkillTreeUI::DrawJewelRadii (0x1409816d0 in 3.29.3d; unique in .text).
constexpr int16_t kDrawJewelRadiiPatternBytes[] = {
    0x48, 0x8B, 0xC4,                               // mov rax, rsp
    0x44, 0x89, 0x40, 0x18,                         // mov [rax + 0x18], r8d
    0x55,                                           // push rbp
    0x53,                                           // push rbx
    0x56,                                           // push rsi
    0x57,                                           // push rdi
    0x41, 0x54,                                     // push r12
    0x41, 0x55,                                     // push r13
    0x41, 0x56,                                     // push r14
    0x41, 0x57,                                     // push r15
    0x48, 0x8D, 0x6C, 0x24, 0x88,                   // lea rbp, [rsp - 0x78]
    0x48, 0x81, 0xEC, 0x78, 0x01, 0x00, 0x00,       // sub rsp, 0x178
};
constexpr Pattern kDrawJewelRadiiPattern{
    kDrawJewelRadiiPatternBytes,
    sizeof(kDrawJewelRadiiPatternBytes) / sizeof(kDrawJewelRadiiPatternBytes[0])};

// PassiveSkillTreeUI::DrawJewelRadius (0x1409819c0 in 3.29.3d; unique in .text).
constexpr int16_t kDrawJewelRadiusPatternBytes[] = {
    0x4C, 0x8B, 0xDC,                               // mov r11, rsp
    0x56,                                           // push rsi
    0x48, 0x81, 0xEC, 0x80, 0x00, 0x00, 0x00,       // sub rsp, 0x80
    0x49, 0x89, 0x53, 0x10,                         // mov [r11 + 0x10], rdx
    0x4C, 0x8B, 0xD2,                               // mov r10, rdx
    0x48, 0x83, 0xBA, 0x88, 0x06, 0x00, 0x00, 0x00, // cmp qword ptr [rdx + 0x688], 0
};
constexpr Pattern kDrawJewelRadiusPattern{
    kDrawJewelRadiusPatternBytes,
    sizeof(kDrawJewelRadiusPatternBytes) / sizeof(kDrawJewelRadiusPatternBytes[0])};

// MasteryPopup::OpenMasteryPopup (0x1409b4d00 in 3.29.3d; unique in .text).
// Positions popup from graphNode->group->(x, y), which for Ascendancy masteries is raw unshifted
// group data thousands of pixels off-screen instead of the node's position inside the Ascendancy panel.
constexpr int16_t kOpenMasteryPopupPatternBytes[] = {
    0x48, 0x8B, 0xC4,                               // mov rax, rsp
    0x48, 0x89, 0x58, 0x08,                         // mov [rax + 0x08], rbx
    0x48, 0x89, 0x70, 0x18,                         // mov [rax + 0x18], rsi
    0x48, 0x89, 0x78, 0x20,                         // mov [rax + 0x20], rdi
    0x48, 0x89, 0x50, 0x10,                         // mov [rax + 0x10], rdx
    0x55, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, // push rbp, r12..r15
    0x48, 0x8D, 0xA8, 0x88, 0xFD, 0xFF, 0xFF,       // lea rbp, [rax - 0x278]
    0x48, 0x81, 0xEC, 0x50, 0x03, 0x00, 0x00,       // sub rsp, 0x350
    0x0F, 0x29, 0x70, 0xC8,                         // movaps [rax - 0x38], xmm6
};
constexpr Pattern kOpenMasteryPopupPattern{
    kOpenMasteryPopupPatternBytes,
    sizeof(kOpenMasteryPopupPatternBytes) / sizeof(kOpenMasteryPopupPatternBytes[0])};

// UIElement::GetAbsolutePosition (0x1418b1250 in 3.29.3d; unique in .text).
constexpr int16_t kGetAbsolutePositionPatternBytes[] = {
    0x40, 0x53, 0x56, 0x57,                         // push rbx; push rsi; push rdi
    0x48, 0x83, 0xEC, 0x20,                         // sub rsp, 0x20
    0x48, 0x8B, 0xB9, 0xE0, 0x01, 0x00, 0x00,       // mov rdi, [rcx + 0x1e0] (parent)
    0x48, 0x8B, 0xF2,                               // mov rsi, rdx
    0x48, 0x8B, 0xD9,                               // mov rbx, rcx
    0x48, 0x85, 0xFF,                               // test rdi, rdi
    0x75, 0x17,                                     // jne has_parent
    0xF2, 0x0F, 0x10, 0x81, 0x50, 0x01, 0x00, 0x00, // movsd xmm0, [rcx + 0x150]
    0x48, 0x8B, 0xC2,                               // mov rax, rdx
    0xF2, 0x0F, 0x11, 0x02,                         // movsd [rdx], xmm0
    0x48, 0x83, 0xC4, 0x20,                         // add rsp, 0x20
    0x5F, 0x5E, 0x5B,                               // pop rdi; pop rsi; pop rbx
};
constexpr Pattern kGetAbsolutePositionPattern{
    kGetAbsolutePositionPatternBytes,
    sizeof(kGetAbsolutePositionPatternBytes) / sizeof(kGetAbsolutePositionPatternBytes[0])};

// Player::GetMainPassiveTreeState (0x1415e2170 in 3.29.3d; unique in .text).
// Reads Player->ClientData (+0x320) -> Main PassiveTreeState* (+0xc2e0).
constexpr int16_t kGetMainPassiveTreeStatePatternBytes[] = {
    0x48, 0x8B, 0x81, 0x20, 0x03, 0x00, 0x00,       // mov rax, [rcx + 0x320]
    0x48, 0x85, 0xC0,                               // test rax, rax
    0x74, 0x08,                                     // jz +8
    0x48, 0x8B, 0x80, 0xE0, 0xC2, 0x00, 0x00,       // mov rax, [rax + 0xc2e0]
    0xC3,                                           // ret
};
constexpr Pattern kGetMainPassiveTreeStatePattern{
    kGetMainPassiveTreeStatePatternBytes,
    sizeof(kGetMainPassiveTreeStatePatternBytes) / sizeof(kGetMainPassiveTreeStatePatternBytes[0])};

// Inventory::CanPlaceItem PassiveTreeState::IsAllocated call site (0x141d69594 in 3.29.3d; unique in .text).
// Call instruction at +22 resolves directly to PassiveTreeState::IsAllocated (0x141efc8d0).
constexpr int16_t kCanPlaceItemIsAllocatedCallPatternBytes[] = {
    0x48, 0x8B, 0xD0,                               // mov rdx, rax
    0x48, 0x8D, 0x4D, 0xB0,                         // lea rcx, [rbp - 0x50]
    0xE8, -1,   -1,   -1,   -1,                     // call lookup_passive_row
    0x90,                                           // nop
    0x48, 0x8D, 0x55, 0xB0,                         // lea rdx, [rbp - 0x50]
    0x48, 0x8B, 0x4C, 0x24, 0x70,                   // mov rcx, [rsp + 0x70]
    0xE8, -1,   -1,   -1,   -1,                     // call PassiveTreeState::IsAllocated
    0x0F, 0xB6, 0xD8,                               // movzx ebx, al
    0x48, 0x8D, 0x4D, 0xB0,                         // lea rcx, [rbp - 0x50]
    0xE8, -1,   -1,   -1,   -1,                     // call release_passive_row
    0x84,                                           // test bl, bl (first byte)
};
constexpr Pattern kCanPlaceItemIsAllocatedCallPattern{
    kCanPlaceItemIsAllocatedCallPatternBytes,
    sizeof(kCanPlaceItemIsAllocatedCallPatternBytes) / sizeof(kCanPlaceItemIsAllocatedCallPatternBytes[0])};
constexpr size_t kCanPlaceItemIsAllocatedCallOffset = 22u;

// PassiveTreeState::IsAllocated entry prologue prefix (0x141efc8d0 in 3.29.3d).
constexpr int16_t kIsAllocatedProloguePatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08,                   // mov [rsp + 8], rbx
    0x55,                                           // push rbp
    0x56,                                           // push rsi
    0x57,                                           // push rdi
    0x41, 0x54,                                     // push r12
    0x41, 0x55,                                     // push r13
    0x41, 0x56,                                     // push r14
    0x41, 0x57,                                     // push r15
};
constexpr Pattern kIsAllocatedProloguePattern{
    kIsAllocatedProloguePatternBytes,
    sizeof(kIsAllocatedProloguePatternBytes) / sizeof(kIsAllocatedProloguePatternBytes[0])};

// BasePassiveTreeState::IsAllocated (0x141ef4ab0 in 3.29.3d; unique in .text).
// Atlas and Genesis tree states inherit BasePassiveTreeState whose allocated_nodes vector
// sits at +0x178..+0x180 (8 bytes earlier than Main PassiveTreeState's +0x180..+0x188).
constexpr int16_t kBasePassiveTreeStateIsAllocatedPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08,                   // mov [rsp + 8], rbx
    0x57,                                           // push rdi
    0x48, 0x83, 0xEC, 0x20,                         // sub rsp, 0x20
    0x48, 0x83, 0x3A, 0x00,                         // cmp qword ptr [rdx], 0
    0x48, 0x8B, 0xFA,                               // mov rdi, rdx
    0x48, 0x8B, 0xD9,                               // mov rbx, rcx
    0x74, 0x47,                                     // je +0x47
    0x4C, 0x8D, 0x42, 0x10,                         // lea r8, [rdx + 0x10]
    0x48, 0x8B, 0x91, 0x80, 0x01, 0x00, 0x00,       // mov rdx, [rcx + 0x180]
    0x48, 0x8B, 0x89, 0x78, 0x01, 0x00, 0x00,       // mov rcx, [rcx + 0x178]
    0xE8,                                           // call binary_search<uint16_t>
};
constexpr Pattern kBasePassiveTreeStateIsAllocatedPattern{
    kBasePassiveTreeStateIsAllocatedPatternBytes,
    sizeof(kBasePassiveTreeStateIsAllocatedPatternBytes) /
        sizeof(kBasePassiveTreeStateIsAllocatedPatternBytes[0])};

// BrequelSkillTreeCanvas::UpdateNode (0x1403cc370 in 3.29.3d; unique in .text).
// BrequelSkillTreeCanvas::ctor calls BuildNodes before canvas->m_clientData (+0x640) is set,
// so Genesis jewel sockets never receive PassiveSkillNodeUI::SetClientData(node, client_data)
// and therefore never create their child JewelSlotUI (+0x688).
constexpr int16_t kBrequelUpdateNodePatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x10,                   // mov [rsp + 0x10], rbx
    0x48, 0x89, 0x74, 0x24, 0x18,                   // mov [rsp + 0x18], rsi
    0x55,                                           // push rbp
    0x57,                                           // push rdi
    0x41, 0x56,                                     // push r14
    0x48, 0x8B, 0xEC,                               // mov rbp, rsp
    0x48, 0x83, 0xEC, 0x60,                         // sub rsp, 0x60
    0x49, 0x8B, 0xD8,                               // mov rbx, r8
    0x48, 0x8B, 0xF2,                               // mov rsi, rdx
    0x48, 0x8B, 0xF9,                               // mov rdi, rcx
    0x48, 0x83,                                     // cmp qword ptr [rcx + 0x640], 0 (prefix)
};
constexpr Pattern kBrequelUpdateNodePattern{
    kBrequelUpdateNodePatternBytes,
    sizeof(kBrequelUpdateNodePatternBytes) / sizeof(kBrequelUpdateNodePatternBytes[0])};

// PassiveSkillNodeUI::SetClientData (0x1409a9480 in 3.29.3d; unique in .text).
// Handles SkillType == 2 (Genesis) natively and creates JewelSlotUI when slot_idx != -1.
constexpr int16_t kNodeSetClientDataPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18,                   // mov [rsp + 0x18], rbx
    0x57,                                           // push rdi
    0x48, 0x83, 0xEC, 0x20,                         // sub rsp, 0x20
    0x48, 0x83, 0xB9, 0x78, 0x07, 0x00, 0x00, 0x00, // cmp qword ptr [rcx + 0x778], 0
    0x48, 0x8B, 0xFA,                               // mov rdi, rdx
    0x48, 0x8B, 0xD9,                               // mov rbx, rcx
    0x0F, 0x84, 0x9C, 0x00, 0x00, 0x00,             // je +0x9c
    0x48, 0x8B,                                     // mov rdx, ...
};
constexpr Pattern kNodeSetClientDataPattern{
    kNodeSetClientDataPatternBytes,
    sizeof(kNodeSetClientDataPatternBytes) / sizeof(kNodeSetClientDataPatternBytes[0])};

// MainInventoryGridUI::SendPickUpItem (0x14030da60 in 3.29.3d; unique in .text).
// When BrequelSkillTreeWindow (Genesis Tree) is open, InGameUI::vt[+0x878] returns true and
// SendPickUpItem diverts clicks into client-side virtual cursor (tag = 3) without sending
// C->S 0x0028 PickUpItem. For Jewels we bypass the virtual cursor and call ClientConn::SendPickUpItem
// directly so JewelSlotUI::TryPlaceItem (0x002a) succeeds on Genesis Tree jewel sockets.
constexpr int16_t kMainInvSendPickUpPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08,                   // mov [rsp + 0x08], rbx
    0x48, 0x89, 0x74, 0x24, 0x10,                   // mov [rsp + 0x10], rsi
    0x48, 0x89, 0x7C, 0x24, 0x18,                   // mov [rsp + 0x18], rdi
    0x55,                                           // push rbp
    0x41, 0x54,                                     // push r12
    0x41, 0x55,                                     // push r13
    0x41, 0x56,                                     // push r14
    0x41, 0x57,                                     // push r15
    0x48, 0x8D, 0x6C, 0x24, 0xD0,                   // lea rbp, [rsp - 0x30]
    0x48, 0x81, 0xEC, 0x30, 0x01, 0x00, 0x00,       // sub rsp, 0x130
    0x41, 0x0F, 0xB7, 0xD8,                         // movzx ebx, r8w
    0x44, 0x8B, 0xE2,                               // mov r12d, edx
    0x48, 0x8B, 0xF1,                               // mov rsi, rcx
    0x48, 0x8D,                                     // lea ...
};
constexpr Pattern kMainInvSendPickUpPattern{
    kMainInvSendPickUpPatternBytes,
    sizeof(kMainInvSendPickUpPatternBytes) / sizeof(kMainInvSendPickUpPatternBytes[0])};
constexpr size_t kMainInvLookupItemCallOffset       = 0xA4u;
constexpr size_t kMainInvClientSendPickUpCallOffset = 0x2B5u;

// GetInGameUI() (0x140175fb0 in 3.29.3d; unique in .text).
constexpr int16_t kGetInGameUiPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08,                   // mov [rsp + 0x08], rbx
    0x48, 0x89, 0x74, 0x24, 0x10,                   // mov [rsp + 0x10], rsi
    0x48, 0x89, 0x7C, 0x24, 0x18,                   // mov [rsp + 0x18], rdi
    0x41, 0x56,                                     // push r14
    0x48, 0x83, 0xEC, 0x40,                         // sub rsp, 0x40
    0x48, 0x8D, 0x4C, 0x24, 0x30,                   // lea rcx, [rsp + 0x30]
    0xE8, 0xC1, 0xC8, 0xF7, 0xFF,                   // call get_state_stack
    0x48,                                           // ...
};
constexpr Pattern kGetInGameUiPattern{
    kGetInGameUiPatternBytes,
    sizeof(kGetInGameUiPatternBytes) / sizeof(kGetInGameUiPatternBytes[0])};

// Entity::GetComponent<Base>() (0x140140f90 in 3.29.3d; unique in .text).
constexpr int16_t kGetBaseComponentPatternBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18,                   // mov [rsp + 0x18], rbx
    0x57,                                           // push rdi
    0x48, 0x83, 0xEC, 0x20,                         // sub rsp, 0x20
    0x48, 0x8B, 0xF9,                               // mov rdi, rcx
    0x48, 0x83, 0xC1, 0x08,                         // add rcx, 8
    0xE8, 0x1A, 0x88, 0xFE, 0xFF,                   // call lookup_component
    0x48, 0x8B, 0xD8,                               // mov rbx, rax
    0x4C, 0x8D, 0x44, 0x24, 0x30,                   // lea r8, [rsp + 0x30]
    0x48, 0x8D,                                     // lea ...
};
constexpr Pattern kGetBaseComponentPattern{
    kGetBaseComponentPatternBytes,
    sizeof(kGetBaseComponentPatternBytes) / sizeof(kGetBaseComponentPatternBytes[0])};

#if defined(_WIN32)

using FindConnectedNodesFn = void (*)(
    void* tree_this,
    void* visited_main,
    void* visited_cluster,
    void* out_nodes,
    void* start_node,
    void* predicate);

using AtlasMasteryClickFn      = void (*)(void* tree_ui, void* node_ui, void* event_arg);
using RenderAscendancyPanelsFn = void (*)(void* tree_ui, void* render_ctx);
using DrawJewelRadiiFn         = void (*)(void* render_ctx, void* tree_ui, uint32_t pass_idx);
using DrawJewelRadiusFn        = void (*)(void* ctx, void* node_ui);
using OpenMasteryPopupFn       = void (*)(void* popup, void* tree, void* node_ui, void* effects, void* arg4);
using GetAbsolutePositionFn    = float* (*)(const void* ui_elem, float out_xy[2]);
using UiElementNotifyFn        = void (*)(void* ui_elem);
using GetMainPassiveTreeStateFn = void* (*)(void* player);
using PassiveTreeStateIsAllocatedFn = uint8_t (*)(void* tree_state, const void* node_ref);
using BrequelUpdateNodeFn = void (*)(void* canvas, void* tree_state, void* node_ui);
using NodeSetClientDataFn = void (*)(void* node_ui, void* client_data);
using MainInvSendPickUpFn = void (*)(void* inv_ui, uint32_t item_id, uint16_t flags);
using MainInvLookupItemFn = void* (*)(void* inv_ui, uint32_t item_id);
using ClientSendPickUpFn  = void (*)(void* client_data, uint32_t inv_id, uint32_t item_id, uint16_t mode, uint16_t flags);
using GetInGameUiFn       = void* (*)();
using GetBaseComponentFn  = void* (*)(void* entity);
using InGameUiBoolFn      = uint8_t (*)(void* ingame_ui);
using InGameUiPtrFn       = void* (*)(void* ingame_ui);

HookOriginal<FindConnectedNodesFn>          g_orig_find_connected_nodes;
HookOriginal<AtlasMasteryClickFn>           g_orig_atlas_mastery_click;
HookOriginal<RenderAscendancyPanelsFn>      g_orig_render_ascendancy_panels;
HookOriginal<DrawJewelRadiiFn>              g_orig_draw_jewel_radii;
HookOriginal<DrawJewelRadiusFn>             g_orig_draw_jewel_radius;
HookOriginal<OpenMasteryPopupFn>            g_orig_open_mastery_popup;
std::atomic<PassiveTreeStateIsAllocatedFn>  g_base_passive_tree_state_is_allocated{nullptr};
HookOriginal<GetMainPassiveTreeStateFn>     g_orig_get_main_passive_tree_state;
HookOriginal<PassiveTreeStateIsAllocatedFn> g_orig_passive_tree_state_is_allocated;
std::atomic<NodeSetClientDataFn>            g_node_set_client_data{nullptr};
HookOriginal<BrequelUpdateNodeFn>           g_orig_brequel_update_node;
std::atomic<MainInvLookupItemFn>            g_main_inv_lookup_item{nullptr};
std::atomic<ClientSendPickUpFn>             g_client_send_pickup{nullptr};
std::atomic<GetInGameUiFn>                  g_get_ingame_ui{nullptr};
std::atomic<GetBaseComponentFn>             g_get_base_component{nullptr};
HookOriginal<MainInvSendPickUpFn>           g_orig_main_inv_send_pickup;
std::atomic<GetAbsolutePositionFn>     g_get_absolute_position{nullptr};
std::atomic<NodeMapFindFn>             g_node_map_find{nullptr};
std::atomic<uint32_t>                  g_active_calls{0};
thread_local const void*               t_active_passive_tree = nullptr;
thread_local bool                      t_in_ascendancy_jewel_pass = false;
thread_local const void*               t_last_client_data = nullptr;
thread_local const void*               t_last_main_tree_state = nullptr;

struct AscendancyJewelPassScope {
    bool prev;
    explicit AscendancyJewelPassScope(bool value) noexcept : prev(t_in_ascendancy_jewel_pass) {
        t_in_ascendancy_jewel_pass = value;
    }
    ~AscendancyJewelPassScope() noexcept {
        t_in_ascendancy_jewel_pass = prev;
    }
    AscendancyJewelPassScope(const AscendancyJewelPassScope&) = delete;
    AscendancyJewelPassScope& operator=(const AscendancyJewelPassScope&) = delete;
};

struct ActiveTreeScope {
    const void* prev;
    explicit ActiveTreeScope(const void* tree) noexcept : prev(t_active_passive_tree) {
        g_active_calls.fetch_add(1u, std::memory_order_acq_rel);
        t_active_passive_tree = tree;
    }
    ~ActiveTreeScope() noexcept {
        t_active_passive_tree = prev;
        g_active_calls.fetch_sub(1u, std::memory_order_release);
    }
    ActiveTreeScope(const ActiveTreeScope&) = delete;
    ActiveTreeScope& operator=(const ActiveTreeScope&) = delete;
};

void detour_find_connected_nodes(
    void* tree_this,
    void* visited_main,
    void* visited_cluster,
    void* out_nodes,
    void* start_node,
    void* predicate) {
    ActiveTreeScope scope(tree_this);
    FindConnectedNodesFn orig = g_orig_find_connected_nodes.load();
    if (orig) {
        orig(tree_this, visited_main, visited_cluster, out_nodes, start_node, predicate);
    }
}

void detour_atlas_mastery_click(void* tree_ui, void* node_ui, void* event_arg) {
    if (!atlas_mastery_node_has_subtree(node_ui)) {
        return;
    }
    AtlasMasteryClickFn orig = g_orig_atlas_mastery_click.load();
    if (orig) {
        orig(tree_ui, node_ui, event_arg);
    }
}

void detour_draw_jewel_radius(void* ctx, void* node_ui) {
    DrawJewelRadiusFn orig = g_orig_draw_jewel_radius.load();
    if (!orig) {
        return;
    }
    if (ctx && node_ui && ptr_readable_cached(static_cast<const uint8_t*>(ctx) + kJewelRadiusCtxPassPtr, sizeof(void*))) {
        const uint32_t* pass_ptr = nullptr;
        std::memcpy(&pass_ptr, static_cast<const uint8_t*>(ctx) + kJewelRadiusCtxPassPtr, sizeof(pass_ptr));
        if (pass_ptr && ptr_readable_cached(pass_ptr, sizeof(uint32_t))) {
            uint32_t pass_idx = 0;
            std::memcpy(&pass_idx, pass_ptr, sizeof(pass_idx));
            if (pass_idx == 1u) {
                const bool is_asc = jewel_radius_node_is_ascendancy(node_ui);
                if (!should_draw_jewel_radius_for_pass(pass_idx, is_asc, t_in_ascendancy_jewel_pass)) {
                    return;
                }
            }
        }
    }
    orig(ctx, node_ui);
}

void detour_draw_jewel_radii(void* render_ctx, void* tree_ui, uint32_t pass_idx) {
    DrawJewelRadiiFn orig = g_orig_draw_jewel_radii.load();
    if (!orig) {
        return;
    }
    // DrawJewelRadii subtracts tree_ui->(+0x668, +0x66c) from render_ctx->(x, y) before drawing,
    // which is a no-op on the main tree (offset = 0) but shifts Ascendancy jewel radii off-screen
    // because Ascendancy socket positions inside DrawJewelRadius are already in ascPanel-local
    // coordinates. Pre-add tree_off so orig lands on the incoming panel screen origin for both
    // pass 0 (hovered jewel) and pass 1 (always-on radii).
    if (render_ctx && tree_ui &&
        ptr_readable_cached(render_ctx, sizeof(float) * 2u) &&
        ptr_readable_cached(static_cast<const uint8_t*>(tree_ui) + kTreeUiRenderOffsetX, sizeof(float) * 2u)) {
        float tree_off[2]{};
        std::memcpy(tree_off, static_cast<const uint8_t*>(tree_ui) + kTreeUiRenderOffsetX, sizeof(tree_off));
        if (tree_off[0] != 0.0f || tree_off[1] != 0.0f) {
            struct RenderCtxGuard {
                void* ctx;
                float saved[2];
                ~RenderCtxGuard() { std::memcpy(ctx, saved, sizeof(saved)); }
            } guard{render_ctx, {}};
            std::memcpy(guard.saved, render_ctx, sizeof(guard.saved));
            const float adjusted_xy[2] = {guard.saved[0] + tree_off[0], guard.saved[1] + tree_off[1]};
            std::memcpy(render_ctx, adjusted_xy, sizeof(adjusted_xy));
            orig(render_ctx, tree_ui, pass_idx);
            return;
        }
    }
    orig(render_ctx, tree_ui, pass_idx);
}

void detour_render_ascendancy_panels(void* tree_ui, void* render_ctx) {
    RenderAscendancyPanelsFn orig = g_orig_render_ascendancy_panels.load();
    if (orig) {
        orig(tree_ui, render_ctx);
    }
    if (!g_orig_draw_jewel_radii.load() || !tree_ui || !render_ctx || t_in_ascendancy_jewel_pass) {
        return;
    }
    // RenderSelf subtracted tree_ui->(+0x668, +0x66c) from render_ctx->(x, y) before calling
    // RenderAscendancyPanels; restore panel screen origin and delegate to detour_draw_jewel_radii.
    if (!ptr_readable_cached(render_ctx, sizeof(float) * 2u) ||
        !ptr_readable_cached(static_cast<const uint8_t*>(tree_ui) + kTreeUiRenderOffsetX, sizeof(float) * 2u)) {
        return;
    }
    struct RenderCtxGuard {
        void* ctx;
        float saved[2];
        ~RenderCtxGuard() { std::memcpy(ctx, saved, sizeof(saved)); }
    } guard{render_ctx, {}};
    float tree_off[2]{};
    std::memcpy(guard.saved, render_ctx, sizeof(guard.saved));
    std::memcpy(tree_off, static_cast<const uint8_t*>(tree_ui) + kTreeUiRenderOffsetX, sizeof(tree_off));
    const float adjusted_xy[2] = {guard.saved[0] + tree_off[0], guard.saved[1] + tree_off[1]};
    std::memcpy(render_ctx, adjusted_xy, sizeof(adjusted_xy));
    AscendancyJewelPassScope scope(true);
    detour_draw_jewel_radii(render_ctx, tree_ui, 1u);
}

void detour_open_mastery_popup(void* popup, void* tree, void* node_ui, void* effects, void* arg4) {
    OpenMasteryPopupFn orig = g_orig_open_mastery_popup.load();
    if (!orig) {
        return;
    }
    orig(popup, tree, node_ui, effects, arg4);

    GetAbsolutePositionFn get_abs = g_get_absolute_position.load(std::memory_order_acquire);
    if (!get_abs || !popup || !node_ui || !jewel_radius_node_is_ascendancy(node_ui)) {
        return;
    }
    auto* popup_bytes = static_cast<uint8_t*>(popup);
    const auto* node_bytes = static_cast<const uint8_t*>(node_ui);
    if (!ptr_readable_cached(popup_bytes, kMasteryPopupNodeUiOffset + sizeof(void*)) ||
        !ptr_readable_cached(node_bytes, kUiElementHeightOffset + sizeof(float))) {
        return;
    }
    uint32_t flags = 0;
    std::memcpy(&flags, popup_bytes + kUiElementFlagsOffset, sizeof(flags));
    const void* cur_node = nullptr;
    std::memcpy(&cur_node, popup_bytes + kMasteryPopupNodeUiOffset, sizeof(cur_node));
    if (((flags >> kUiElementVisibleBit) & 1u) == 0u || cur_node != node_ui) {
        return;
    }

    float node_abs[2]{};
    float popup_abs[2]{};
    get_abs(node_ui, node_abs);
    get_abs(popup, popup_abs);

    float node_scale = 0.0f;
    float node_wh[2]{};
    float popup_scale = 0.0f;
    float popup_h = 0.0f;
    float popup_cur_pos[2]{};
    std::memcpy(&node_scale, node_bytes + kUiElementScaleOffset, sizeof(node_scale));
    std::memcpy(node_wh, node_bytes + kUiElementWidthOffset, sizeof(node_wh));
    std::memcpy(&popup_scale, popup_bytes + kUiElementScaleOffset, sizeof(popup_scale));
    std::memcpy(&popup_h, popup_bytes + kUiElementHeightOffset, sizeof(popup_h));
    std::memcpy(popup_cur_pos, popup_bytes + kUiElementPosXOffset, sizeof(popup_cur_pos));

    // Anchor past the enclosing Ascendancy panel's right edge so the Ascendancy wheel artwork
    // (which renders above MasteryPopup in Z-order) does not obscure the popup's left edge.
    float min_screen_x = 0.0f;
    const void* cur_parent = nullptr;
    std::memcpy(&cur_parent, node_bytes + kUiElementParentOffset, sizeof(cur_parent));
    for (int depth = 0; depth < 2 && cur_parent; ++depth) {
        const auto* pbytes = static_cast<const uint8_t*>(cur_parent);
        if (!ptr_readable_cached(pbytes, kUiElementHeightOffset + sizeof(float))) {
            break;
        }
        float p_scale = 0.0f;
        float p_w = 0.0f;
        std::memcpy(&p_scale, pbytes + kUiElementScaleOffset, sizeof(p_scale));
        std::memcpy(&p_w, pbytes + kUiElementWidthOffset, sizeof(p_w));
        if (p_scale > 0.0f && p_w > node_wh[0]) {
            float p_abs[2]{};
            get_abs(cur_parent, p_abs);
            min_screen_x = (p_abs[0] + p_w) * p_scale;
            break;
        }
        std::memcpy(&cur_parent, pbytes + kUiElementParentOffset, sizeof(cur_parent));
    }

    float new_pos[2]{};
    if (!compute_ascendancy_mastery_popup_pos(
            node_abs, node_scale, node_wh, popup_abs, popup_scale, popup_h, popup_cur_pos, min_screen_x, new_pos)) {
        return;
    }
    std::memcpy(popup_bytes + kUiElementPosXOffset, new_pos, sizeof(new_pos));

    const void* vtable = nullptr;
    std::memcpy(&vtable, popup_bytes, sizeof(vtable));
    if (vtable && ptr_readable_cached(static_cast<const uint8_t*>(vtable) + kUiElementOnPosChangedVOff, sizeof(void*))) {
        UiElementNotifyFn on_pos_changed = nullptr;
        std::memcpy(&on_pos_changed,
                    static_cast<const uint8_t*>(vtable) + kUiElementOnPosChangedVOff,
                    sizeof(on_pos_changed));
        if (on_pos_changed) {
            on_pos_changed(popup);
        }
    }
}

extern "C" uint64_t lece_resolve_cluster_slot_node_index(const void* slot_row) {
    return resolve_cluster_slot_node_index_with(
        t_active_passive_tree,
        g_node_map_find.load(std::memory_order_acquire),
        slot_row);
}

void* detour_get_main_passive_tree_state(void* player) {
    GetMainPassiveTreeStateFn orig = g_orig_get_main_passive_tree_state.load();
    void* result = orig ? orig(player) : nullptr;
    if (player && result) {
        const auto* player_bytes = static_cast<const uint8_t*>(player);
        const void* client_data = nullptr;
        if (ptr_readable_cached(player_bytes + kPlayerClientDataOffset, sizeof(client_data))) {
            std::memcpy(&client_data, player_bytes + kPlayerClientDataOffset, sizeof(client_data));
            if (client_data) {
                t_last_client_data     = client_data;
                t_last_main_tree_state = result;
            }
        }
    }
    return result;
}

uint8_t detour_passive_tree_state_is_allocated(void* tree_state, const void* node_ref) {
    atlas_cluster_observe_main_psg(tree_state);
    PassiveTreeStateIsAllocatedFn orig = g_orig_passive_tree_state_is_allocated.load();
    if (!orig) {
        return 0;
    }
    if (void* redirected = select_tree_state_for_node_ref(
            tree_state, node_ref, t_last_client_data, t_last_main_tree_state)) {
        PassiveTreeStateIsAllocatedFn base_is_alloc =
            g_base_passive_tree_state_is_allocated.load(std::memory_order_acquire);
        if (base_is_alloc) {
            return base_is_alloc(redirected, node_ref);
        }
    }
    uint8_t atlas_allocated = 0;
    if (atlas_cluster_try_redirect_is_allocated(node_ref, atlas_allocated)) {
        return atlas_allocated;
    }
    return orig(tree_state, node_ref);
}

void detour_brequel_update_node(void* canvas, void* tree_state, void* node_ui) {
    void* client_data = nullptr;
    if (should_init_brequel_jewel_slot_client_data(canvas, node_ui, client_data)) {
        NodeSetClientDataFn set_cd = g_node_set_client_data.load(std::memory_order_acquire);
        if (set_cd) {
            set_cd(node_ui, client_data);
        }
    }
    BrequelUpdateNodeFn orig = g_orig_brequel_update_node.load();
    if (orig) {
        orig(canvas, tree_state, node_ui);
    }
}

void detour_main_inv_send_pickup(void* inv_ui, uint32_t item_id, uint16_t flags) {
    MainInvSendPickUpFn orig = g_orig_main_inv_send_pickup.load();
    auto read_checked = [](const void* addr, void* dst, size_t len) noexcept -> bool {
        if (!ptr_readable_cached(addr, len)) {
            return false;
        }
        std::memcpy(dst, addr, len);
        return true;
    };

    GetInGameUiFn       get_ui     = g_get_ingame_ui.load(std::memory_order_acquire);
    MainInvLookupItemFn lookup_ui  = g_main_inv_lookup_item.load(std::memory_order_acquire);
    GetBaseComponentFn  get_base   = g_get_base_component.load(std::memory_order_acquire);
    ClientSendPickUpFn  send_pick  = g_client_send_pickup.load(std::memory_order_acquire);

    if (inv_ui && get_ui && lookup_ui && get_base && send_pick) {
        void* ui = get_ui();
        const uint8_t* vtbl = nullptr;
        if (ui && read_checked(ui, &vtbl, sizeof(vtbl)) && vtbl) {
            InGameUiBoolFn should_virtual_fn = nullptr;
            InGameUiPtrFn  get_brequel_fn    = nullptr;
            if (read_checked(vtbl + kInGameUiShouldVirtualVtblOffset, &should_virtual_fn, sizeof(should_virtual_fn)) &&
                read_checked(vtbl + kInGameUiBrequelWindowVtblOffset, &get_brequel_fn, sizeof(get_brequel_fn)) &&
                should_virtual_fn && get_brequel_fn &&
                should_virtual_fn(ui) != 0 && get_brequel_fn(ui) != nullptr) {
                void* item_ui = lookup_ui(inv_ui, item_id);
                void* item_entity = nullptr;
                if (item_ui &&
                    read_checked(static_cast<const uint8_t*>(item_ui) + kInvItemUiEntityOffset,
                                 &item_entity, sizeof(item_entity)) &&
                    item_entity) {
                    uint8_t lock_a = 1;
                    uint8_t lock_b = 1;
                    if (read_checked(static_cast<const uint8_t*>(item_entity) + kItemEntityLockedFlagAOffset,
                                     &lock_a, sizeof(lock_a)) &&
                        read_checked(static_cast<const uint8_t*>(item_entity) + kItemEntityLockedFlagBOffset,
                                     &lock_b, sizeof(lock_b)) &&
                        lock_a == 0 && lock_b == 0) {
                        void* base_comp = get_base(item_entity);
                        const void* base_info = nullptr;
                        const void* bit_row = nullptr;
                        const uint16_t* base_id = nullptr;
                        if (base_comp &&
                            read_checked(static_cast<const uint8_t*>(base_comp) + kBaseCompInfoOffset,
                                         &base_info, sizeof(base_info)) &&
                            base_info &&
                            read_checked(static_cast<const uint8_t*>(base_info) + kBaseInfoBaseItemTypeRowOffset,
                                         &bit_row, sizeof(bit_row)) &&
                            bit_row &&
                            read_checked(bit_row, &base_id, sizeof(base_id)) &&
                            base_id &&
                            is_jewel_base_item_id(base_id)) {
                            void* client_data = nullptr;
                            uint32_t inv_id = 0;
                            if (read_checked(static_cast<const uint8_t*>(inv_ui) + kMainInvClientDataOffset,
                                             &client_data, sizeof(client_data)) &&
                                client_data &&
                                read_checked(static_cast<const uint8_t*>(inv_ui) + kMainInvInventoryIdOffset,
                                             &inv_id, sizeof(inv_id))) {
                                send_pick(client_data, inv_id, item_id, 0u, flags);
                                return;
                            }
                        }
                    }
                }
            }
        }
    }

    if (orig) {
        orig(inv_ui, item_id, flags);
    }
}

bool is_range_readable(const void* ptr, size_t len) noexcept {
    if (!ptr || len == 0) {
        return false;
    }
    uintptr_t cur = reinterpret_cast<uintptr_t>(ptr);
    if (cur > std::numeric_limits<uintptr_t>::max() - len) {
        return false;
    }
    const uintptr_t end = cur + len;
    while (cur < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(reinterpret_cast<const void*>(cur), &mbi, sizeof(mbi)) == 0) {
            return false;
        }
        if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0) {
            return false;
        }
        const DWORD prot = mbi.Protect & 0xFFu;
        if (prot != PAGE_READONLY && prot != PAGE_READWRITE && prot != PAGE_WRITECOPY &&
            prot != PAGE_EXECUTE_READ && prot != PAGE_EXECUTE_READWRITE && prot != PAGE_EXECUTE_WRITECOPY) {
            return false;
        }
        const uintptr_t region_end = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
        if (region_end <= cur) {
            return false;
        }
        cur = region_end;
    }
    return true;
}

bool write_code_bytes(uint64_t address, const void* bytes, size_t len) noexcept {
    if (address == 0 || !bytes || len == 0) {
        return false;
    }
    void* dst = reinterpret_cast<void*>(static_cast<uintptr_t>(address));
    DWORD old_protect = 0;
    if (!VirtualProtect(dst, len, PAGE_EXECUTE_READWRITE, &old_protect)) {
        return false;
    }
    std::memcpy(dst, bytes, len);
    FlushInstructionCache(GetCurrentProcess(), dst, len);
    DWORD ignored = 0;
    VirtualProtect(dst, len, old_protect, &ignored);
    return true;
}

bool locate_text_section(uint64_t image_base, const uint8_t*& out_ptr, size_t& out_size) noexcept {
    out_ptr = nullptr;
    out_size = 0;
    if (image_base == 0) {
        return false;
    }
    const auto* base = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(image_base));
    if (!is_range_readable(base, sizeof(IMAGE_DOS_HEADER))) {
        return false;
    }
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE ||
        dos->e_lfanew < static_cast<LONG>(sizeof(IMAGE_DOS_HEADER)) ||
        dos->e_lfanew > 0x10000) {
        return false;
    }
    const size_t nt_off = static_cast<size_t>(dos->e_lfanew);
    if (!is_range_readable(base + nt_off, sizeof(IMAGE_NT_HEADERS64))) {
        return false;
    }
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + nt_off);
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        return false;
    }
    const uint16_t opt_size     = nt->FileHeader.SizeOfOptionalHeader;
    const uint16_t num_sections = nt->FileHeader.NumberOfSections;
    const uint32_t size_of_hdrs = nt->OptionalHeader.SizeOfHeaders;
    const uint32_t size_of_img  = nt->OptionalHeader.SizeOfImage;
    if (opt_size < sizeof(IMAGE_OPTIONAL_HEADER64) || size_of_img < size_of_hdrs) {
        return false;
    }
    const uint64_t sec_table_off =
        static_cast<uint64_t>(nt_off) + offsetof(IMAGE_NT_HEADERS64, OptionalHeader) + opt_size;
    const uint64_t sec_table_bytes = static_cast<uint64_t>(num_sections) * sizeof(IMAGE_SECTION_HEADER);
    if (sec_table_off > size_of_hdrs || sec_table_bytes > (size_of_hdrs - sec_table_off)) {
        return false;
    }
    const auto* sections = reinterpret_cast<const IMAGE_SECTION_HEADER*>(base + sec_table_off);
    if (!is_range_readable(sections, static_cast<size_t>(sec_table_bytes))) {
        return false;
    }
    for (uint16_t i = 0; i < num_sections; ++i) {
        if (std::memcmp(sections[i].Name, ".text", 5) == 0 && sections[i].Name[5] == '\0') {
            const uint32_t va    = sections[i].VirtualAddress;
            const uint32_t vsize = sections[i].Misc.VirtualSize;
            const uint32_t rsize = sections[i].SizeOfRawData;
            const size_t   sz    = vsize != 0 ? static_cast<size_t>(vsize) : static_cast<size_t>(rsize);
            if (va == 0 || sz == 0 || va >= size_of_img || sz > (size_of_img - va)) {
                return false;
            }
            if (!is_range_readable(base + va, sz)) {
                return false;
            }
            out_ptr  = base + va;
            out_size = sz;
            return true;
        }
    }
    return false;
}

struct PatchState {
    std::mutex       mutex;
    bool             find_connected_installed           = false;
    bool             atlas_mastery_installed            = false;
    bool             ascendancy_jewel_radius_installed  = false;
    bool             ascendancy_mastery_popup_installed = false;
    bool             atlas_jewel_socket_installed       = false;
    bool             brequel_jewel_slot_installed       = false;
    bool             brequel_jewel_pickup_installed     = false;
    nm_hook_handle_t entry_hook_handle                  = NM_HOOK_INVALID;
    nm_hook_handle_t atlas_mastery_hook_handle          = NM_HOOK_INVALID;
    nm_hook_handle_t render_asc_panels_hook_handle      = NM_HOOK_INVALID;
    nm_hook_handle_t draw_jewel_radii_hook_handle       = NM_HOOK_INVALID;
    nm_hook_handle_t draw_jewel_radius_hook_handle      = NM_HOOK_INVALID;
    nm_hook_handle_t open_mastery_popup_hook_handle     = NM_HOOK_INVALID;
    nm_hook_handle_t get_main_tree_state_hook_handle    = NM_HOOK_INVALID;
    nm_hook_handle_t is_allocated_hook_handle           = NM_HOOK_INVALID;
    nm_hook_handle_t brequel_update_node_hook_handle    = NM_HOOK_INVALID;
    nm_hook_handle_t main_inv_send_pickup_hook_handle   = NM_HOOK_INVALID;
    uint64_t         bug2_imm_addr = 0;
    uint64_t         bug1_addr = 0;
    uint8_t          orig_bug2_bytes[4]{};
    uint8_t          orig_bug1_bytes[kBug1PatchSize]{};
};

PatchState& patch_state() {
    static PatchState s;
    return s;
}

#endif // _WIN32

} // namespace

bool find_patch_locations(const uint8_t* code, size_t code_size, MatchLocations& out) noexcept {
    out = MatchLocations{};
    if (!code || code_size < kNodeMapFindPattern.len) {
        return false;
    }

    size_t bug1_off = 0;
    if (find_unique_in_range(code, 0, code_size, kBug1Pattern, bug1_off) != 1) {
        return false;
    }

    const size_t bug2_window_start = (bug1_off > kMaxWindowBeforeBug1) ? (bug1_off - kMaxWindowBeforeBug1) : 0;
    size_t bug2_off = 0;
    if (find_unique_in_range(code, bug2_window_start, bug1_off, kBug2Pattern, bug2_off) != 1) {
        return false;
    }

    const size_t entry_window_start = (bug2_off > kMaxWindowBeforeBug2) ? (bug2_off - kMaxWindowBeforeBug2) : 0;
    size_t entry_off = 0;
    if (find_unique_in_range(code, entry_window_start, bug2_off, kEntryPattern, entry_off) != 1) {
        return false;
    }

    size_t load_holder_off = 0;
    if (find_unique_in_range(code, entry_off, bug2_off, kLoadHolderPattern, load_holder_off) != 1) {
        return false;
    }

    size_t node_map_find_off = 0;
    if (find_unique_in_range(code, 0, code_size, kNodeMapFindPattern, node_map_find_off) != 1) {
        return false;
    }

    out.entry_offset         = entry_off;
    out.bug2_imm_offset      = bug2_off + kBug2ImmOffsetInPattern;
    out.bug1_offset          = bug1_off;
    out.node_map_find_offset = node_map_find_off;
    return true;
}

bool find_atlas_mastery_click_location(
    const uint8_t*             code,
    size_t                     code_size,
    AtlasMasteryClickLocation& out) noexcept {
    out = AtlasMasteryClickLocation{};
    if (!code || code_size < kAtlasMasteryEntryPattern.len + kAtlasMasteryCrashPattern.len) {
        return false;
    }

    size_t crash_off = 0;
    if (find_unique_in_range(code, 0, code_size, kAtlasMasteryCrashPattern, crash_off) != 1) {
        return false;
    }

    const size_t entry_window_start =
        (crash_off > kMaxWindowBeforeAtlasMasteryCrash) ? (crash_off - kMaxWindowBeforeAtlasMasteryCrash) : 0;
    size_t entry_off = 0;
    if (find_unique_in_range(code, entry_window_start, crash_off, kAtlasMasteryEntryPattern, entry_off) != 1) {
        return false;
    }

    out.entry_offset      = entry_off;
    out.crash_site_offset = crash_off;
    return true;
}

bool atlas_mastery_node_has_subtree(const void* node_ui) noexcept {
    if (!node_ui) {
        return false;
    }

    auto read_ptr = [](const void* addr, const void*& dst) noexcept -> bool {
#if defined(_WIN32)
        if (!ptr_readable_cached(addr, sizeof(dst))) {
            return false;
        }
#endif
        std::memcpy(&dst, addr, sizeof(dst));
        return true;
    };

    const void* graph_node = nullptr;
    if (!read_ptr(static_cast<const uint8_t*>(node_ui) + kNodeUiGraphNodeOffset, graph_node) || !graph_node) {
        return false;
    }

    const void* row = nullptr;
    if (!read_ptr(static_cast<const uint8_t*>(graph_node) + kGraphNodeRowOffset, row) || !row) {
        return false;
    }

    const void* atlas_subtree_row = nullptr;
    const void* atlas_subtree_tbl = nullptr;
    if (!read_ptr(static_cast<const uint8_t*>(row) + kPassiveRowAtlasSubTreeRow, atlas_subtree_row) ||
        !atlas_subtree_row) {
        return false;
    }
    if (!read_ptr(static_cast<const uint8_t*>(row) + kPassiveRowAtlasSubTreeTbl, atlas_subtree_tbl) ||
        !atlas_subtree_tbl) {
        return false;
    }
    return true;
}

bool find_ascendancy_jewel_radius_locations(
    const uint8_t*                  code,
    size_t                          code_size,
    AscendancyJewelRadiusLocations& out) noexcept {
    out = AscendancyJewelRadiusLocations{};
    if (!code || code_size < kRenderAscendancyPanelsPattern.len) {
        return false;
    }
    size_t panels_off = 0;
    if (find_unique_in_range(code, 0, code_size, kRenderAscendancyPanelsPattern, panels_off) != 1) {
        return false;
    }
    size_t radii_off = 0;
    if (find_unique_in_range(code, 0, code_size, kDrawJewelRadiiPattern, radii_off) != 1) {
        return false;
    }
    size_t radius_off = 0;
    if (find_unique_in_range(code, 0, code_size, kDrawJewelRadiusPattern, radius_off) != 1) {
        return false;
    }
    out.render_ascendancy_panels_offset = panels_off;
    out.draw_jewel_radii_offset         = radii_off;
    out.draw_jewel_radius_offset        = radius_off;
    return true;
}

bool find_ascendancy_mastery_popup_locations(
    const uint8_t*                   code,
    size_t                           code_size,
    AscendancyMasteryPopupLocations& out) noexcept {
    out = AscendancyMasteryPopupLocations{};
    if (!code || code_size < kOpenMasteryPopupPattern.len || code_size < kGetAbsolutePositionPattern.len) {
        return false;
    }
    size_t open_off = 0;
    if (find_unique_in_range(code, 0, code_size, kOpenMasteryPopupPattern, open_off) != 1) {
        return false;
    }
    size_t abs_off = 0;
    if (find_unique_in_range(code, 0, code_size, kGetAbsolutePositionPattern, abs_off) != 1) {
        return false;
    }
    out.open_mastery_popup_offset = open_off;
    out.get_abs_pos_offset        = abs_off;
    return true;
}

bool compute_ascendancy_mastery_popup_pos(
    const float node_abs[2],
    float       node_scale,
    const float node_wh[2],
    const float popup_abs[2],
    float       popup_scale,
    float       popup_h,
    const float popup_cur_pos[2],
    float       min_screen_x,
    float       out_pos[2]) noexcept {
    if (!node_abs || !node_wh || !popup_abs || !popup_cur_pos || !out_pos ||
        !std::isfinite(node_abs[0]) || !std::isfinite(node_abs[1]) ||
        !std::isfinite(node_wh[0]) || !std::isfinite(node_wh[1]) ||
        !std::isfinite(popup_abs[0]) || !std::isfinite(popup_abs[1]) ||
        !std::isfinite(popup_cur_pos[0]) || !std::isfinite(popup_cur_pos[1]) ||
        !std::isfinite(node_scale) || !std::isfinite(popup_scale) ||
        !std::isfinite(popup_h) || !std::isfinite(min_screen_x) ||
        !(node_scale > 0.0f) || !(popup_scale > 0.0f)) {
        return false;
    }
    const float node_right_screen = (node_abs[0] + node_wh[0]) * node_scale;
    const float target_screen_x   = min_screen_x > node_right_screen ? min_screen_x : node_right_screen;
    const float target_screen_y =
        node_abs[1] * node_scale + (node_wh[1] * 0.5f * node_scale) - (popup_h * 0.5f * popup_scale);
    const float cur_screen_x = popup_abs[0] * popup_scale;
    const float cur_screen_y = popup_abs[1] * popup_scale;
    const float res_x = popup_cur_pos[0] + (target_screen_x - cur_screen_x) / popup_scale;
    const float res_y = popup_cur_pos[1] + (target_screen_y - cur_screen_y) / popup_scale;
    if (!std::isfinite(res_x) || !std::isfinite(res_y)) {
        return false;
    }
    out_pos[0] = res_x;
    out_pos[1] = res_y;
    return true;
}

bool jewel_radius_node_is_ascendancy(const void* node_ui) noexcept {
    if (!node_ui) {
        return false;
    }
    auto read_checked = [](const void* addr, void* dst, size_t len) noexcept -> bool {
#if defined(_WIN32)
        if (!ptr_readable_cached(addr, len)) {
            return false;
        }
#endif
        std::memcpy(dst, addr, len);
        return true;
    };

    const void* graph_node = nullptr;
    if (!read_checked(static_cast<const uint8_t*>(node_ui) + kNodeUiGraphNodeOffset, &graph_node, sizeof(graph_node)) ||
        !graph_node) {
        return false;
    }

    const void* row = nullptr;
    if (read_checked(static_cast<const uint8_t*>(graph_node) + kGraphNodeRowOffset, &row, sizeof(row)) && row) {
        uint64_t ascendancy_key = 0;
        if (read_checked(static_cast<const uint8_t*>(row) + kPassiveRowAscendancyKey,
                         &ascendancy_key, sizeof(ascendancy_key)) &&
            ascendancy_key != 0) {
            return true;
        }
    }

    const void* group = nullptr;
    if (read_checked(static_cast<const uint8_t*>(graph_node) + kGraphNodeGroupOffset, &group, sizeof(group)) && group) {
        uint8_t is_asc_group = 0;
        if (read_checked(static_cast<const uint8_t*>(group) + kGroupIsAscendancyOffset,
                         &is_asc_group, sizeof(is_asc_group)) &&
            is_asc_group != 0) {
            return true;
        }
    }
    return false;
}

bool should_draw_jewel_radius_for_pass(
    uint32_t pass_idx,
    bool     is_ascendancy,
    bool     in_ascendancy_pass) noexcept {
    if (pass_idx != 1u) {
        return true;
    }
    return in_ascendancy_pass ? is_ascendancy : !is_ascendancy;
}

bool find_atlas_jewel_socket_locations(
    const uint8_t*             code,
    size_t                     code_size,
    AtlasJewelSocketLocations& out) noexcept {
    out = AtlasJewelSocketLocations{};
    if (!code || code_size < kCanPlaceItemIsAllocatedCallPattern.len) {
        return false;
    }
    size_t get_main_off = 0;
    size_t call_site_off = 0;
    size_t base_is_alloc_off = 0;
    if (find_unique_in_range(code, 0, code_size, kGetMainPassiveTreeStatePattern, get_main_off) != 1u ||
        find_unique_in_range(code, 0, code_size, kCanPlaceItemIsAllocatedCallPattern, call_site_off) != 1u ||
        find_unique_in_range(code, 0, code_size, kBasePassiveTreeStateIsAllocatedPattern, base_is_alloc_off) != 1u) {
        return false;
    }
    const size_t call_insn_off = call_site_off + kCanPlaceItemIsAllocatedCallOffset;
    if (call_insn_off + 5u > code_size || code[call_insn_off] != 0xE8u) {
        return false;
    }
    int32_t rel = 0;
    std::memcpy(&rel, code + call_insn_off + 1u, sizeof(rel));
    const int64_t target_signed = static_cast<int64_t>(call_insn_off + 5u) + static_cast<int64_t>(rel);
    if (target_signed < 0 ||
        static_cast<uint64_t>(target_signed) + kIsAllocatedProloguePattern.len > static_cast<uint64_t>(code_size)) {
        return false;
    }
    const size_t is_alloc_off = static_cast<size_t>(target_signed);
    if (!matches_at(code, is_alloc_off, kIsAllocatedProloguePattern)) {
        return false;
    }
    out.get_main_tree_state_offset = get_main_off;
    out.is_allocated_offset        = is_alloc_off;
    out.base_is_allocated_offset   = base_is_alloc_off;
    return true;
}

void* select_tree_state_for_node_ref(
    void*       tree_state,
    const void* node_ref,
    const void* last_client_data,
    const void* last_main_tree_state) noexcept {
    if (!tree_state || !node_ref || !last_client_data || tree_state != last_main_tree_state) {
        return nullptr;
    }
    auto read_checked = [](const void* addr, void* dst, size_t len) noexcept -> bool {
#if defined(_WIN32)
        if (!ptr_readable_cached(addr, len)) {
            return false;
        }
#endif
        std::memcpy(dst, addr, len);
        return true;
    };

    const auto* cd_bytes = static_cast<const uint8_t*>(last_client_data);
    void* current_main = nullptr;
    if (!read_checked(cd_bytes + kClientDataMainTreeOffset, &current_main, sizeof(current_main)) ||
        current_main != tree_state) {
        return nullptr;
    }

    const void* row = nullptr;
    if (!read_checked(node_ref, &row, sizeof(row)) || !row) {
        return nullptr;
    }

    uint32_t skill_type = 0;
    if (!read_checked(static_cast<const uint8_t*>(row) + kPassiveRowSkillTypeOffset, &skill_type, sizeof(skill_type))) {
        return nullptr;
    }

    if (skill_type == kPassiveSkillTypeAtlas) {
        uint8_t active_idx = 0;
        if (!read_checked(cd_bytes + kClientDataActiveAtlasIdxOffset, &active_idx, sizeof(active_idx)) ||
            active_idx >= kClientDataMaxAtlasTreeSlots) {
            return nullptr;
        }
        const size_t atlas_off =
            kClientDataAtlasTreesBaseOffset + static_cast<size_t>(active_idx) * kClientDataAtlasTreeStride;
        void* atlas_tree = nullptr;
        if (!read_checked(cd_bytes + atlas_off, &atlas_tree, sizeof(atlas_tree))) {
            return nullptr;
        }
        return atlas_tree;
    }

    if (skill_type == kPassiveSkillTypeGenesis) {
        void* genesis_tree = nullptr;
        if (!read_checked(cd_bytes + kClientDataGenesisTreeOffset, &genesis_tree, sizeof(genesis_tree))) {
            return nullptr;
        }
        return genesis_tree;
    }

    return nullptr;
}

bool find_brequel_jewel_slot_locations(
    const uint8_t*             code,
    size_t                     code_size,
    BrequelJewelSlotLocations& out) noexcept {
    out = BrequelJewelSlotLocations{};
    if (!code || code_size < kBrequelUpdateNodePattern.len || code_size < kNodeSetClientDataPattern.len) {
        return false;
    }
    size_t update_off = 0;
    size_t set_cd_off = 0;
    if (find_unique_in_range(code, 0, code_size, kBrequelUpdateNodePattern, update_off) != 1u ||
        find_unique_in_range(code, 0, code_size, kNodeSetClientDataPattern, set_cd_off) != 1u) {
        return false;
    }
    out.brequel_update_node_offset  = update_off;
    out.node_set_client_data_offset = set_cd_off;
    return true;
}

bool should_init_brequel_jewel_slot_client_data(
    const void* canvas,
    const void* node_ui,
    void*&      out_client_data) noexcept {
    out_client_data = nullptr;
    if (!canvas || !node_ui) {
        return false;
    }
    auto read_checked = [](const void* addr, void* dst, size_t len) noexcept -> bool {
#if defined(_WIN32)
        if (!ptr_readable_cached(addr, len)) {
            return false;
        }
#endif
        std::memcpy(dst, addr, len);
        return true;
    };

    void* canvas_cd = nullptr;
    if (!read_checked(static_cast<const uint8_t*>(canvas) + kCanvasClientDataOffset, &canvas_cd, sizeof(canvas_cd)) ||
        !canvas_cd) {
        return false;
    }

    const auto* node_bytes = static_cast<const uint8_t*>(node_ui);
    void* node_cd = nullptr;
    if (!read_checked(node_bytes + kNodeUiClientDataOffset, &node_cd, sizeof(node_cd)) || node_cd != nullptr) {
        return false;
    }

    int32_t slot_idx = -1;
    if (!read_checked(node_bytes + kNodeUiJewelSlotIndexOffset, &slot_idx, sizeof(slot_idx)) || slot_idx < 0) {
        return false;
    }

    void* jewel_slot = nullptr;
    if (!read_checked(node_bytes + kNodeUiJewelSlotPtrOffset, &jewel_slot, sizeof(jewel_slot)) ||
        jewel_slot != nullptr) {
        return false;
    }

    out_client_data = canvas_cd;
    return true;
}

bool find_brequel_jewel_pickup_locations(
    const uint8_t*               code,
    size_t                       code_size,
    BrequelJewelPickupLocations& out) noexcept {
    out = BrequelJewelPickupLocations{};
    if (!code || code_size < kMainInvClientSendPickUpCallOffset + 5u) {
        return false;
    }
    size_t send_pickup_off = 0;
    size_t get_ui_off      = 0;
    size_t get_base_off    = 0;
    if (find_unique_in_range(code, 0, code_size, kMainInvSendPickUpPattern, send_pickup_off) != 1u ||
        find_unique_in_range(code, 0, code_size, kGetInGameUiPattern, get_ui_off) != 1u ||
        find_unique_in_range(code, 0, code_size, kGetBaseComponentPattern, get_base_off) != 1u) {
        return false;
    }
    auto resolve_rel_call = [&](size_t call_off, size_t& target_out) noexcept -> bool {
        if (call_off + 5u > code_size || code[call_off] != 0xE8u) {
            return false;
        }
        int32_t rel = 0;
        std::memcpy(&rel, code + call_off + 1u, sizeof(rel));
        const int64_t target = static_cast<int64_t>(call_off + 5u) + static_cast<int64_t>(rel);
        if (target < 0 || static_cast<uint64_t>(target) >= static_cast<uint64_t>(code_size)) {
            return false;
        }
        target_out = static_cast<size_t>(target);
        return true;
    };
    size_t lookup_off = 0;
    size_t client_send_off = 0;
    if (!resolve_rel_call(send_pickup_off + kMainInvLookupItemCallOffset, lookup_off) ||
        !resolve_rel_call(send_pickup_off + kMainInvClientSendPickUpCallOffset, client_send_off)) {
        return false;
    }
    out.main_inv_send_pickup_offset = send_pickup_off;
    out.main_inv_lookup_item_offset = lookup_off;
    out.client_send_pickup_offset   = client_send_off;
    out.get_ingame_ui_offset        = get_ui_off;
    out.get_base_comp_offset        = get_base_off;
    return true;
}

bool is_jewel_base_item_id(const uint16_t* utf16_id) noexcept {
    static constexpr char kPrefix[] = "Metadata/Items/Jewels/";
    static constexpr size_t kPrefixLen = sizeof(kPrefix) - 1u;
    if (!utf16_id) {
        return false;
    }
#if defined(_WIN32)
    if (!ptr_readable_cached(utf16_id, kPrefixLen * sizeof(uint16_t))) {
        return false;
    }
#endif
    for (size_t i = 0; i < kPrefixLen; ++i) {
        if (utf16_id[i] != static_cast<uint16_t>(static_cast<uint8_t>(kPrefix[i]))) {
            return false;
        }
    }
    return true;
}

void build_bug1_patch_bytes(uint64_t helper_addr, uint8_t out_bytes[kBug1PatchSize]) noexcept {
    // 4C 89 F1                mov rcx, r14
    // 48 B8 <imm64>           movabs rax, helper_addr
    // FF D0                   call rax
    // 49 89 C1                mov r9, rax
    // 90 ... (36 bytes)       nop padding to `cmp r9, [r15 + 0x18]`
    std::memset(out_bytes, 0x90, kBug1PatchSize);
    out_bytes[0] = 0x4C;
    out_bytes[1] = 0x89;
    out_bytes[2] = 0xF1;
    out_bytes[3] = 0x48;
    out_bytes[4] = 0xB8;
    std::memcpy(out_bytes + 5, &helper_addr, sizeof(helper_addr));
    out_bytes[13] = 0xFF;
    out_bytes[14] = 0xD0;
    out_bytes[15] = 0x49;
    out_bytes[16] = 0x89;
    out_bytes[17] = 0xC1;
}

uint64_t resolve_cluster_slot_node_index_with(
    const void*   tree,
    NodeMapFindFn find_fn,
    const void*   slot_row) {
    constexpr uint64_t kMiss = std::numeric_limits<uint64_t>::max();
    if (!tree || !find_fn || !slot_row) {
        return kMiss;
    }

    auto read_checked = [](const void* addr, void* dst, size_t len) noexcept -> bool {
#if defined(_WIN32)
        if (!ptr_readable_cached(addr, len)) {
            return false;
        }
#endif
        std::memcpy(dst, addr, len);
        return true;
    };

    const void* holder = nullptr;
    if (!read_checked(static_cast<const uint8_t*>(tree) + kTreeMainGraphHolderOffset, &holder, sizeof(holder)) ||
        !holder) {
        return kMiss;
    }

    const void* main_graph = nullptr;
    if (!read_checked(static_cast<const uint8_t*>(holder) + kHolderMainGraphOffset, &main_graph, sizeof(main_graph)) ||
        !main_graph) {
        return kMiss;
    }

    const uint8_t* map = static_cast<const uint8_t*>(main_graph) + kMainGraphNodeMapOffset;
    void* end = nullptr;
    if (!read_checked(map + kNodeMapEndOffset, &end, sizeof(end))) {
        return kMiss;
    }

    void* it = end;
    find_fn(map, &it, slot_row);
    if (!it || it == end) {
        return kMiss;
    }

    const void* node = nullptr;
    if (!read_checked(static_cast<const uint8_t*>(it) + kNodeMapIterNodeOffset, &node, sizeof(node)) || !node) {
        return kMiss;
    }

    uint32_t node_index = 0;
    if (!read_checked(static_cast<const uint8_t*>(node) + kGraphNodeIndexOffset, &node_index, sizeof(node_index))) {
        return kMiss;
    }
    return static_cast<uint64_t>(node_index);
}

bool install(uint64_t image_base, HookEngine& hooks) noexcept {
#if defined(_WIN32)
    auto& st = patch_state();
    std::lock_guard<std::mutex> lock(st.mutex);
    if (st.find_connected_installed && st.atlas_mastery_installed &&
        st.ascendancy_jewel_radius_installed && st.ascendancy_mastery_popup_installed &&
        st.atlas_jewel_socket_installed && st.brequel_jewel_slot_installed &&
        st.brequel_jewel_pickup_installed) {
        return true;
    }

    const uint8_t* text_ptr = nullptr;
    size_t         text_size = 0;
    if (!locate_text_section(image_base, text_ptr, text_size)) {
        logger_logf("WARN", "[PASSIVE_TREE] .text section not found; passive tree patches skipped");
        return false;
    }

    const uint64_t text_base = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(text_ptr));

    if (!st.find_connected_installed) {
        MatchLocations loc{};
        if (!find_patch_locations(text_ptr, text_size, loc)) {
            logger_logf("WARN", "[PASSIVE_TREE] FindConnectedNodes signature mismatch; patch skipped (fail-closed)");
        } else {
            const uint64_t entry_addr    = text_base + loc.entry_offset;
            const uint64_t bug2_imm_addr = text_base + loc.bug2_imm_offset;
            const uint64_t bug1_addr     = text_base + loc.bug1_offset;
            const uint64_t find_addr     = text_base + loc.node_map_find_offset;

            g_node_map_find.store(reinterpret_cast<NodeMapFindFn>(static_cast<uintptr_t>(find_addr)),
                                  std::memory_order_release);

            nm_hook_handle_t hook_handle = NM_HOOK_INVALID;
            const nm_status_t hook_st = hooks.install_inline(
                entry_addr,
                "48895c241048896c2418488974242057",
                reinterpret_cast<void*>(&detour_find_connected_nodes),
                g_orig_find_connected_nodes.slot(),
                &hook_handle);
            if (hook_st != NM_OK || hook_handle == NM_HOOK_INVALID) {
                g_node_map_find.store(nullptr, std::memory_order_release);
                g_orig_find_connected_nodes.reset();
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook FindConnectedNodes entry (status=%d)",
                            static_cast<int>(hook_st));
            } else {
                std::memcpy(st.orig_bug2_bytes,
                            reinterpret_cast<const void*>(static_cast<uintptr_t>(bug2_imm_addr)), 4);
                std::memcpy(st.orig_bug1_bytes,
                            reinterpret_cast<const void*>(static_cast<uintptr_t>(bug1_addr)), kBug1PatchSize);

                const uint32_t patched_bits = kPatchedClusterBitsetBits;
                if (!write_code_bytes(bug2_imm_addr, &patched_bits, sizeof(patched_bits))) {
                    (void)hooks.remove(hook_handle);
                    g_orig_find_connected_nodes.reset();
                    g_node_map_find.store(nullptr, std::memory_order_release);
                    logger_logf("WARN", "[PASSIVE_TREE] Failed to patch visitedCluster capacity");
                } else {
                    uint8_t bug1_patch[kBug1PatchSize];
                    build_bug1_patch_bytes(
                        static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&lece_resolve_cluster_slot_node_index)),
                        bug1_patch);
                    if (!write_code_bytes(bug1_addr, bug1_patch, sizeof(bug1_patch))) {
                        (void)write_code_bytes(bug2_imm_addr, st.orig_bug2_bytes, sizeof(st.orig_bug2_bytes));
                        (void)hooks.remove(hook_handle);
                        g_orig_find_connected_nodes.reset();
                        g_node_map_find.store(nullptr, std::memory_order_release);
                        logger_logf("WARN", "[PASSIVE_TREE] Failed to patch slotRow node->index lookup");
                    } else {
                        st.entry_hook_handle        = hook_handle;
                        st.bug2_imm_addr            = bug2_imm_addr;
                        st.bug1_addr                = bug1_addr;
                        st.find_connected_installed = true;

                        logger_logf(
                            "INFO",
                            "[PASSIVE_TREE] Patched FindConnectedNodes (entry=+0x%llx bug2=+0x%llx [%u->%u] bug1=+0x%llx nodeMapFind=+0x%llx)",
                            static_cast<unsigned long long>(entry_addr - image_base),
                            static_cast<unsigned long long>(bug2_imm_addr - image_base),
                            kStockClusterBitsetBits,
                            kPatchedClusterBitsetBits,
                            static_cast<unsigned long long>(bug1_addr - image_base),
                            static_cast<unsigned long long>(find_addr - image_base));
                    }
                }
            }
        }
    }

    if (!st.atlas_mastery_installed) {
        AtlasMasteryClickLocation atlas_loc{};
        if (!find_atlas_mastery_click_location(text_ptr, text_size, atlas_loc)) {
            logger_logf("WARN", "[PASSIVE_TREE] AtlasPassiveTreeMasteryClick signature mismatch; guard skipped (fail-closed)");
        } else {
            const uint64_t entry_addr = text_base + atlas_loc.entry_offset;
            nm_hook_handle_t atlas_hook = NM_HOOK_INVALID;
            const nm_status_t hook_st = hooks.install_inline(
                entry_addr,
                "488bc448895818488950104889480855",
                reinterpret_cast<void*>(&detour_atlas_mastery_click),
                g_orig_atlas_mastery_click.slot(),
                &atlas_hook);
            if (hook_st != NM_OK || atlas_hook == NM_HOOK_INVALID) {
                g_orig_atlas_mastery_click.reset();
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook AtlasPassiveTreeMasteryClick (status=%d)",
                            static_cast<int>(hook_st));
            } else {
                st.atlas_mastery_hook_handle = atlas_hook;
                st.atlas_mastery_installed   = true;
                logger_logf(
                    "INFO",
                    "[PASSIVE_TREE] Guarded AtlasPassiveTreeMasteryClick against NULL AtlasSubTree (entry=+0x%llx crashSite=+0x%llx)",
                    static_cast<unsigned long long>(entry_addr - image_base),
                    static_cast<unsigned long long>((text_base + atlas_loc.crash_site_offset) - image_base));
            }
        }
    }

    if (!st.ascendancy_jewel_radius_installed) {
        AscendancyJewelRadiusLocations asc_loc{};
        if (!find_ascendancy_jewel_radius_locations(text_ptr, text_size, asc_loc)) {
            logger_logf("WARN", "[PASSIVE_TREE] Ascendancy jewel radius signature mismatch; patch skipped (fail-closed)");
        } else {
            const uint64_t panels_addr = text_base + asc_loc.render_ascendancy_panels_offset;
            const uint64_t radii_addr  = text_base + asc_loc.draw_jewel_radii_offset;
            const uint64_t radius_addr = text_base + asc_loc.draw_jewel_radius_offset;

            nm_hook_handle_t radii_hook = NM_HOOK_INVALID;
            const nm_status_t radii_st = hooks.install_inline(
                radii_addr,
                "488bc4448940185553565741544155",
                reinterpret_cast<void*>(&detour_draw_jewel_radii),
                g_orig_draw_jewel_radii.slot(),
                &radii_hook);
            if (radii_st != NM_OK || radii_hook == NM_HOOK_INVALID) {
                g_orig_draw_jewel_radii.reset();
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook DrawJewelRadii (status=%d)",
                            static_cast<int>(radii_st));
            } else {
                nm_hook_handle_t radius_hook = NM_HOOK_INVALID;
                const nm_status_t radius_st = hooks.install_inline(
                    radius_addr,
                    "4c8bdc564881ec8000000049895310",
                    reinterpret_cast<void*>(&detour_draw_jewel_radius),
                    g_orig_draw_jewel_radius.slot(),
                    &radius_hook);
                if (radius_st != NM_OK || radius_hook == NM_HOOK_INVALID) {
                    (void)hooks.remove(radii_hook);
                    g_orig_draw_jewel_radii.reset();
                    g_orig_draw_jewel_radius.reset();
                    logger_logf("WARN", "[PASSIVE_TREE] Failed to hook DrawJewelRadius (status=%d)",
                                static_cast<int>(radius_st));
                } else {
                    nm_hook_handle_t panels_hook = NM_HOOK_INVALID;
                    const nm_status_t panels_st = hooks.install_inline(
                        panels_addr,
                        "488bc4488958104889701855574154",
                        reinterpret_cast<void*>(&detour_render_ascendancy_panels),
                        g_orig_render_ascendancy_panels.slot(),
                        &panels_hook);
                    if (panels_st != NM_OK || panels_hook == NM_HOOK_INVALID) {
                        (void)hooks.remove(radius_hook);
                        (void)hooks.remove(radii_hook);
                        g_orig_draw_jewel_radius.reset();
                        g_orig_draw_jewel_radii.reset();
                        g_orig_render_ascendancy_panels.reset();
                        logger_logf("WARN", "[PASSIVE_TREE] Failed to hook RenderAscendancyPanels (status=%d)",
                                    static_cast<int>(panels_st));
                    } else {
                        st.draw_jewel_radii_hook_handle      = radii_hook;
                        st.draw_jewel_radius_hook_handle     = radius_hook;
                        st.render_asc_panels_hook_handle     = panels_hook;
                        st.ascendancy_jewel_radius_installed = true;
                        logger_logf(
                            "INFO",
                            "[PASSIVE_TREE] Patched Ascendancy jewel radius layering (panels=+0x%llx radii=+0x%llx radius=+0x%llx)",
                            static_cast<unsigned long long>(panels_addr - image_base),
                            static_cast<unsigned long long>(radii_addr - image_base),
                            static_cast<unsigned long long>(radius_addr - image_base));
                    }
                }
            }
        }
    }

    if (!st.ascendancy_mastery_popup_installed) {
        AscendancyMasteryPopupLocations popup_loc{};
        if (!find_ascendancy_mastery_popup_locations(text_ptr, text_size, popup_loc)) {
            logger_logf("WARN", "[PASSIVE_TREE] Ascendancy mastery popup signature mismatch; patch skipped (fail-closed)");
        } else {
            const uint64_t open_addr = text_base + popup_loc.open_mastery_popup_offset;
            const uint64_t abs_addr  = text_base + popup_loc.get_abs_pos_offset;
            g_get_absolute_position.store(reinterpret_cast<GetAbsolutePositionFn>(static_cast<uintptr_t>(abs_addr)),
                                          std::memory_order_release);

            nm_hook_handle_t popup_hook = NM_HOOK_INVALID;
            const nm_status_t popup_st = hooks.install_inline(
                open_addr,
                "488bc4488958084889701848897820",
                reinterpret_cast<void*>(&detour_open_mastery_popup),
                g_orig_open_mastery_popup.slot(),
                &popup_hook);
            if (popup_st != NM_OK || popup_hook == NM_HOOK_INVALID) {
                g_orig_open_mastery_popup.reset();
                g_get_absolute_position.store(nullptr, std::memory_order_release);
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook OpenMasteryPopup (status=%d)",
                            static_cast<int>(popup_st));
            } else {
                st.open_mastery_popup_hook_handle     = popup_hook;
                st.ascendancy_mastery_popup_installed = true;
                logger_logf(
                    "INFO",
                    "[PASSIVE_TREE] Patched Ascendancy mastery popup positioning (open=+0x%llx getAbsPos=+0x%llx)",
                    static_cast<unsigned long long>(open_addr - image_base),
                    static_cast<unsigned long long>(abs_addr - image_base));
            }
        }
    }

    if (!st.atlas_jewel_socket_installed) {
        AtlasJewelSocketLocations atlas_sock_loc{};
        if (!find_atlas_jewel_socket_locations(text_ptr, text_size, atlas_sock_loc)) {
            logger_logf("WARN", "[PASSIVE_TREE] Atlas jewel socket signature mismatch; patch skipped (fail-closed)");
        } else {
            const uint64_t get_main_addr      = text_base + atlas_sock_loc.get_main_tree_state_offset;
            const uint64_t is_alloc_addr      = text_base + atlas_sock_loc.is_allocated_offset;
            const uint64_t base_is_alloc_addr = text_base + atlas_sock_loc.base_is_allocated_offset;

            g_base_passive_tree_state_is_allocated.store(
                reinterpret_cast<PassiveTreeStateIsAllocatedFn>(static_cast<uintptr_t>(base_is_alloc_addr)),
                std::memory_order_release);

            nm_hook_handle_t get_main_hook = NM_HOOK_INVALID;
            const nm_status_t get_main_st = hooks.install_inline(
                get_main_addr,
                "488b8120030000",
                reinterpret_cast<void*>(&detour_get_main_passive_tree_state),
                g_orig_get_main_passive_tree_state.slot(),
                &get_main_hook);
            if (get_main_st != NM_OK || get_main_hook == NM_HOOK_INVALID) {
                g_orig_get_main_passive_tree_state.reset();
                g_base_passive_tree_state_is_allocated.store(nullptr, std::memory_order_release);
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook Player::GetMainPassiveTreeState (status=%d)",
                            static_cast<int>(get_main_st));
            } else {
                nm_hook_handle_t is_alloc_hook = NM_HOOK_INVALID;
                const nm_status_t is_alloc_st = hooks.install_inline(
                    is_alloc_addr,
                    "48895c24085556574154415541564157",
                    reinterpret_cast<void*>(&detour_passive_tree_state_is_allocated),
                    g_orig_passive_tree_state_is_allocated.slot(),
                    &is_alloc_hook);
                if (is_alloc_st != NM_OK || is_alloc_hook == NM_HOOK_INVALID) {
                    (void)hooks.remove(get_main_hook);
                    g_orig_get_main_passive_tree_state.reset();
                    g_orig_passive_tree_state_is_allocated.reset();
                    g_base_passive_tree_state_is_allocated.store(nullptr, std::memory_order_release);
                    logger_logf("WARN", "[PASSIVE_TREE] Failed to hook PassiveTreeState::IsAllocated (status=%d)",
                                static_cast<int>(is_alloc_st));
                } else {
                    st.get_main_tree_state_hook_handle = get_main_hook;
                    st.is_allocated_hook_handle        = is_alloc_hook;
                    st.atlas_jewel_socket_installed    = true;
                    logger_logf(
                        "INFO",
                        "[PASSIVE_TREE] Patched Atlas/Genesis jewel socket allocation check (getMain=+0x%llx isAlloc=+0x%llx baseIsAlloc=+0x%llx)",
                        static_cast<unsigned long long>(get_main_addr - image_base),
                        static_cast<unsigned long long>(is_alloc_addr - image_base),
                        static_cast<unsigned long long>(base_is_alloc_addr - image_base));
                }
            }
        }
    }

    if (!st.brequel_jewel_slot_installed) {
        BrequelJewelSlotLocations brequel_loc{};
        if (!find_brequel_jewel_slot_locations(text_ptr, text_size, brequel_loc)) {
            logger_logf("WARN", "[PASSIVE_TREE] Genesis jewel slot signature mismatch; patch skipped (fail-closed)");
        } else {
            const uint64_t update_addr = text_base + brequel_loc.brequel_update_node_offset;
            const uint64_t set_cd_addr = text_base + brequel_loc.node_set_client_data_offset;

            g_node_set_client_data.store(
                reinterpret_cast<NodeSetClientDataFn>(static_cast<uintptr_t>(set_cd_addr)),
                std::memory_order_release);

            nm_hook_handle_t brequel_hook = NM_HOOK_INVALID;
            const nm_status_t brequel_st = hooks.install_inline(
                update_addr,
                "48895c2410488974241855574156488b",
                reinterpret_cast<void*>(&detour_brequel_update_node),
                g_orig_brequel_update_node.slot(),
                &brequel_hook);
            if (brequel_st != NM_OK || brequel_hook == NM_HOOK_INVALID) {
                g_orig_brequel_update_node.reset();
                g_node_set_client_data.store(nullptr, std::memory_order_release);
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook BrequelSkillTreeCanvas::UpdateNode (status=%d)",
                            static_cast<int>(brequel_st));
            } else {
                st.brequel_update_node_hook_handle = brequel_hook;
                st.brequel_jewel_slot_installed    = true;
                logger_logf(
                    "INFO",
                    "[PASSIVE_TREE] Patched Genesis jewel slot lazy SetClientData (updateNode=+0x%llx setClientData=+0x%llx)",
                    static_cast<unsigned long long>(update_addr - image_base),
                    static_cast<unsigned long long>(set_cd_addr - image_base));
            }
        }
    }

    if (!st.brequel_jewel_pickup_installed) {
        BrequelJewelPickupLocations pick_locs{};
        if (!find_brequel_jewel_pickup_locations(text_ptr, text_size, pick_locs)) {
            logger_logf("INFO", "[PASSIVE_TREE] Genesis jewel pickup signature not matched; skipping");
        } else {
            const uint64_t send_pickup_addr = text_base + pick_locs.main_inv_send_pickup_offset;
            const uint64_t lookup_addr      = text_base + pick_locs.main_inv_lookup_item_offset;
            const uint64_t client_send_addr = text_base + pick_locs.client_send_pickup_offset;
            const uint64_t get_ui_addr      = text_base + pick_locs.get_ingame_ui_offset;
            const uint64_t get_base_addr    = text_base + pick_locs.get_base_comp_offset;
            g_main_inv_lookup_item.store(
                reinterpret_cast<MainInvLookupItemFn>(static_cast<uintptr_t>(lookup_addr)),
                std::memory_order_release);
            g_client_send_pickup.store(
                reinterpret_cast<ClientSendPickUpFn>(static_cast<uintptr_t>(client_send_addr)),
                std::memory_order_release);
            g_get_ingame_ui.store(
                reinterpret_cast<GetInGameUiFn>(static_cast<uintptr_t>(get_ui_addr)),
                std::memory_order_release);
            g_get_base_component.store(
                reinterpret_cast<GetBaseComponentFn>(static_cast<uintptr_t>(get_base_addr)),
                std::memory_order_release);

            nm_hook_handle_t pick_hook = NM_HOOK_INVALID;
            const nm_status_t pick_st = hooks.install_inline(
                send_pickup_addr,
                "48895c2408488974241048897c241855",
                reinterpret_cast<void*>(&detour_main_inv_send_pickup),
                g_orig_main_inv_send_pickup.slot(),
                &pick_hook);
            if (pick_st != NM_OK || pick_hook == NM_HOOK_INVALID) {
                g_orig_main_inv_send_pickup.reset();
                g_main_inv_lookup_item.store(nullptr, std::memory_order_release);
                g_client_send_pickup.store(nullptr, std::memory_order_release);
                g_get_ingame_ui.store(nullptr, std::memory_order_release);
                g_get_base_component.store(nullptr, std::memory_order_release);
                logger_logf("WARN", "[PASSIVE_TREE] Failed to hook MainInventoryGridUI::SendPickUpItem (status=%d)",
                            static_cast<int>(pick_st));
            } else {
                st.main_inv_send_pickup_hook_handle = pick_hook;
                st.brequel_jewel_pickup_installed   = true;
                logger_logf(
                    "INFO",
                    "[PASSIVE_TREE] Patched Genesis jewel pickup bypass (sendPickUp=+0x%llx clientSend=+0x%llx)",
                    static_cast<unsigned long long>(send_pickup_addr - image_base),
                    static_cast<unsigned long long>(client_send_addr - image_base));
            }
        }
    }

    return st.find_connected_installed || st.atlas_mastery_installed ||
           st.ascendancy_jewel_radius_installed || st.ascendancy_mastery_popup_installed ||
           st.atlas_jewel_socket_installed || st.brequel_jewel_slot_installed ||
           st.brequel_jewel_pickup_installed;
#else
    (void)image_base;
    (void)hooks;
    return false;
#endif
}

void uninstall(HookEngine* hooks) noexcept {
#if defined(_WIN32)
    auto& st = patch_state();
    std::lock_guard<std::mutex> lock(st.mutex);
    if (!hooks) {
        return;
    }
    if (st.find_connected_installed) {
        // Wait briefly for any in-flight FindConnectedNodes call to exit before restoring inline code bytes.
        for (int i = 0; i < 100 && g_active_calls.load(std::memory_order_acquire) != 0; ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
        if (g_active_calls.load(std::memory_order_acquire) != 0) {
            logger_logf("WARN", "[PASSIVE_TREE] FindConnectedNodes still active on uninstall; keeping inline patch live");
        } else {
            const bool restored_bug1 = write_code_bytes(st.bug1_addr, st.orig_bug1_bytes, sizeof(st.orig_bug1_bytes));
            const bool restored_bug2 = write_code_bytes(st.bug2_imm_addr, st.orig_bug2_bytes, sizeof(st.orig_bug2_bytes));
            if (!restored_bug1 || !restored_bug2) {
                logger_logf("WARN", "[PASSIVE_TREE] Partial restore failure (bug1=%d bug2=%d); keeping hook state live",
                            restored_bug1 ? 1 : 0, restored_bug2 ? 1 : 0);
            } else {
                if (st.entry_hook_handle != NM_HOOK_INVALID) {
                    (void)hooks->remove(st.entry_hook_handle);
                }
                st.entry_hook_handle        = NM_HOOK_INVALID;
                st.bug2_imm_addr            = 0;
                st.bug1_addr                = 0;
                st.find_connected_installed = false;
                if (g_active_calls.load(std::memory_order_acquire) == 0) {
                    g_orig_find_connected_nodes.reset();
                    g_node_map_find.store(nullptr, std::memory_order_release);
                }
            }
        }
    }
    if (st.atlas_mastery_installed) {
        if (st.atlas_mastery_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.atlas_mastery_hook_handle);
        }
        st.atlas_mastery_hook_handle = NM_HOOK_INVALID;
        st.atlas_mastery_installed   = false;
        g_orig_atlas_mastery_click.reset();
    }
    if (st.ascendancy_jewel_radius_installed) {
        if (st.render_asc_panels_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.render_asc_panels_hook_handle);
        }
        if (st.draw_jewel_radius_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.draw_jewel_radius_hook_handle);
        }
        if (st.draw_jewel_radii_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.draw_jewel_radii_hook_handle);
        }
        st.render_asc_panels_hook_handle     = NM_HOOK_INVALID;
        st.draw_jewel_radius_hook_handle     = NM_HOOK_INVALID;
        st.draw_jewel_radii_hook_handle      = NM_HOOK_INVALID;
        st.ascendancy_jewel_radius_installed = false;
        g_orig_render_ascendancy_panels.reset();
        g_orig_draw_jewel_radius.reset();
        g_orig_draw_jewel_radii.reset();
    }
    if (st.ascendancy_mastery_popup_installed) {
        if (st.open_mastery_popup_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.open_mastery_popup_hook_handle);
        }
        st.open_mastery_popup_hook_handle     = NM_HOOK_INVALID;
        st.ascendancy_mastery_popup_installed = false;
        g_orig_open_mastery_popup.reset();
        g_get_absolute_position.store(nullptr, std::memory_order_release);
    }
    if (st.atlas_jewel_socket_installed) {
        if (st.is_allocated_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.is_allocated_hook_handle);
        }
        if (st.get_main_tree_state_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.get_main_tree_state_hook_handle);
        }
        st.is_allocated_hook_handle        = NM_HOOK_INVALID;
        st.get_main_tree_state_hook_handle = NM_HOOK_INVALID;
        st.atlas_jewel_socket_installed    = false;
        g_orig_passive_tree_state_is_allocated.reset();
        g_orig_get_main_passive_tree_state.reset();
        g_base_passive_tree_state_is_allocated.store(nullptr, std::memory_order_release);
        t_last_client_data     = nullptr;
        t_last_main_tree_state = nullptr;
    }
    if (st.brequel_jewel_slot_installed) {
        if (st.brequel_update_node_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.brequel_update_node_hook_handle);
        }
        st.brequel_update_node_hook_handle = NM_HOOK_INVALID;
        st.brequel_jewel_slot_installed    = false;
        g_orig_brequel_update_node.reset();
        g_node_set_client_data.store(nullptr, std::memory_order_release);
    }
    if (st.brequel_jewel_pickup_installed) {
        if (st.main_inv_send_pickup_hook_handle != NM_HOOK_INVALID) {
            (void)hooks->remove(st.main_inv_send_pickup_hook_handle);
        }
        st.main_inv_send_pickup_hook_handle = NM_HOOK_INVALID;
        st.brequel_jewel_pickup_installed   = false;
        g_orig_main_inv_send_pickup.reset();
        g_main_inv_lookup_item.store(nullptr, std::memory_order_release);
        g_client_send_pickup.store(nullptr, std::memory_order_release);
        g_get_ingame_ui.store(nullptr, std::memory_order_release);
        g_get_base_component.store(nullptr, std::memory_order_release);
    }
#else
    (void)hooks;
#endif
}

bool is_installed() noexcept {
#if defined(_WIN32)
    auto& st = patch_state();
    std::lock_guard<std::mutex> lock(st.mutex);
    return st.find_connected_installed || st.atlas_mastery_installed ||
           st.ascendancy_jewel_radius_installed || st.ascendancy_mastery_popup_installed ||
           st.atlas_jewel_socket_installed || st.brequel_jewel_slot_installed ||
           st.brequel_jewel_pickup_installed;
#else
    return false;
#endif
}

} // namespace nativemods::passive_tree_patch
