#pragma once

#include "nativemods_abi.h"

#include <cstddef>
#include <cstdint>
#include <string_view>

namespace nativemods {

struct EmbeddedSymbol {
    const char*        name;
    const char*        category;
    nm_symbol_kind_t   kind;
    nm_symbol_status_t status;
    uint64_t           rva;
    const char*        expected_bytes_hex;
};

struct EmbeddedOffset {
    const char* name;
    size_t      offset;
};

struct EmbeddedConstant {
    const char* name;
    int64_t     int_value;
    const char* str_value;
    bool        is_string;
};

struct BuildDescriptor {
    nm_build_id_t build_id;
    const char*   version;
    const char*   sha256;
    uint32_t      build_number;
    uint32_t      pe_time_date_stamp;
    uint64_t      app_global_rva;
};

// Known 3.29.3c / 3.29.3d unpatched executable builds (from LocalExile ClientBuilds.cs).
nm_build_id_t identify_build_by_sha256(std::string_view sha256_hex);

// Decodes the target RVA from a 7-byte x64 RIP-relative instruction (3-byte opcode + little-endian int32 disp32).
bool decode_rip_relative_target_rva(
    uint64_t       instr_rva,
    const uint8_t* bytes,
    size_t         len,
    uint64_t&      out_target_rva);

// Fallback build recognition for key-patched / loose-files / .nmimp executables whose SHA-256 differs per install.
// Requires verified shared 3.29 code anchors plus matching PE TimeDateStamp and network.app_global_ref target RVA.
nm_build_id_t identify_build_by_signature(
    uint32_t     pe_time_date_stamp,
    uint64_t     app_global_rva,
    bool         core_signatures_ok,
    const char** out_match_source = nullptr);

const char*   build_version_string(nm_build_id_t build_id);

// Address table accessors for the active build.
const EmbeddedSymbol* get_symbol_table(nm_build_id_t build_id, uint32_t& out_count);
const EmbeddedSymbol* find_symbol(nm_build_id_t build_id, std::string_view name);
const EmbeddedOffset*   get_offset_table(nm_build_id_t build_id, uint32_t& out_count);
const EmbeddedOffset*   find_offset(nm_build_id_t build_id, std::string_view name);
const EmbeddedConstant* get_constant_table(nm_build_id_t build_id, uint32_t& out_count);
const EmbeddedConstant* find_constant(nm_build_id_t build_id, std::string_view name);

// Verifies bytes in memory at `address` against a hex pattern (supports '??' wildcards).
nm_status_t verify_memory_bytes(uint64_t address, const char* expected_bytes_hex);

} // namespace nativemods
