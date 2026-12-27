#include "action_services.hpp"
#include "address_table.hpp"
#include "exception_wall.hpp"
#include "hook_engine.hpp"
#include "readable_cache.hpp"
#if defined(_MSC_VER)
#include <intrin.h>
#define NM_ACTION_CALLER _ReturnAddress()
#else
#define NM_ACTION_CALLER __builtin_return_address(0)
#endif
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <thread>

static_assert(sizeof(nm_projectile_policy_t) == 16);
static_assert(sizeof(nm_animation_override_t) == 80);
static_assert(sizeof(nm_action_diagnostics_t) == 56);
static_assert(offsetof(nm_action_diagnostics_t, lifecycle_invocations) == 24);
static_assert(offsetof(nm_abi_table_t, action_register_alias) == 8u + 224u * 8u);
static_assert(offsetof(nm_abi_table_t, action_unregister) == 8u + 225u * 8u);
static_assert(offsetof(nm_abi_table_t, action_query_hash) == 8u + 226u * 8u);
static_assert(offsetof(nm_abi_table_t, action_list_registered) == 8u + 227u * 8u);
static_assert(offsetof(nm_abi_table_t, action_subscribe_adapter) == 8u + 228u * 8u);
static_assert(offsetof(nm_abi_table_t, action_set_projectile_policy) == 8u + 229u * 8u);
static_assert(offsetof(nm_abi_table_t, action_set_animation_override) == 8u + 230u * 8u);
static_assert(offsetof(nm_abi_table_t, action_clear_override) == 8u + 231u * 8u);
static_assert(offsetof(nm_abi_table_t, action_get_diagnostics) == 8u + 232u * 8u);

namespace nativemods::actions {
namespace {
#include "action_catalog.hpp"

uint16_t fold(const char* id) {
    uint32_t h = 0;
    for (; *id; ++id) h = h * 0x1000193u ^ static_cast<uint8_t>(*id);
    return static_cast<uint16_t>(h ^ (h >> 16));
}

template <class F> bool guarded(F call) {
    return invoke_guarded(
               [](void* p) -> int64_t {
                   (*static_cast<F*>(p))();
                   return 0;
               },
               &call, nullptr, nullptr) == NM_OK;
}

bool valid(const char* id) {
    if (!id) return false;
    bool ok = false;
    return guarded([&] {
        const size_t len = ::strnlen(id, 256);
        ok = len > 0 && len < 256 &&
             std::all_of(id, id + len, [](unsigned char c) { return c > 32 && c < 127; });
    }) && ok;
}

struct Alias {
    uint16_t hash, base;
    uint32_t mode;
    std::string name, base_name;
};
struct Adapter {
    uint16_t hash;
    std::string name;
    nm_action_lifecycle_cb_t callback;
    void* context;
};
template <class T> struct Policy {
    std::string id;
    T config;
};
static_assert(sizeof(Factory) == 24 && offsetof(Factory, create) == 8);
struct Identity {
    uint16_t hash{};
    char skill[256]{};
};

std::mutex gate;
// A callback may unregister itself. Serialize callback entry and teardown, never call a mod under gate.
std::recursive_timed_mutex dispatch_gate;
// Give normal callbacks and their original calls time to finish. A callback
// may itself be waiting for shutdown, so a stalled drain must be retryable.
constexpr auto drain_timeout = std::chrono::milliseconds(100);
std::atomic<uint32_t> active_detours{0};
std::atomic<bool> teardown_pending{false};
thread_local uint32_t local_detour_depth = 0;
thread_local uint32_t local_dispatch_depth = 0;
thread_local uint32_t projectile_select_depth = 0;

struct DetourGuard {
    DetourGuard() noexcept {
        ++local_detour_depth;
        active_detours.fetch_add(1, std::memory_order_acq_rel);
    }
    ~DetourGuard() {
        active_detours.fetch_sub(1, std::memory_order_acq_rel);
        --local_detour_depth;
    }
};

struct DepthGuard {
    uint32_t& depth;
    explicit DepthGuard(uint32_t& slot) noexcept : depth(slot) { ++depth; }
    ~DepthGuard() { --depth; }
};
std::map<uint64_t, Alias> aliases;
std::map<uint64_t, Adapter> adapters;
std::map<uint64_t, Policy<nm_projectile_policy_t>> projectiles;
std::map<uint64_t, Policy<nm_animation_override_t>> animations;
nm_action_diagnostics_t diag{};
uint64_t next_handle = 1;
bool live = false;
const FactoryMap* factories = nullptr;

const auto stock = [] {
    std::map<uint16_t, std::string> ids;
    for (auto name : action_factories) ids.emplace(fold(name), name);
    return ids;
}();

bool read_map(FactoryMap& map) {
    if (!factories || !guarded([&] { map = *factories; })) return false;
    auto lo = reinterpret_cast<uintptr_t>(map.begin), hi = reinterpret_cast<uintptr_t>(map.end);
    return lo && hi > lo && (hi - lo) % sizeof(Factory) == 0 && (hi - lo) / sizeof(Factory) <= 131072 &&
           ptr_readable_cached(map.begin, hi - lo);
}

auto find_alias(uint16_t hash) {
    return std::find_if(aliases.begin(), aliases.end(),
                        [=](const auto& item) { return item.second.hash == hash; });
}

// Live entries are sorted by (hash, ranged). Keep aliases in a removable overlay so the
// game always owns the storage and the create/preload pointers, including during unload.
nm_status_t registered(std::set<uint16_t>& keys) {
    if (!live || !factories) {
        for (const auto& [hash, _] : stock) keys.insert(hash);
    } else {
        FactoryMap map{};
        if (!read_map(map)) return NM_ERR_SYMBOL_UNVERIFIED;
        if (!guarded([&] {
                for (auto it = map.begin; it != map.end; ++it)
                    if (it->create) keys.insert(it->hash);
            }))
            return NM_ERR_GAME_EXCEPTION;
    }
    for (const auto& [_, alias] : aliases) keys.insert(alias.hash);
    return NM_OK;
}

void dispatch(uint16_t hash, uint32_t phase, const char* exact_name = nullptr) {
    if (teardown_pending.load(std::memory_order_acquire)) return;
    std::lock_guard serial(dispatch_gate);
    DepthGuard in_dispatch(local_dispatch_depth);
    std::vector<uint64_t> ids;
    {
        std::lock_guard lock(gate);
        if (teardown_pending.load(std::memory_order_acquire)) return;
        ++diag.lifecycle_invocations;
        const std::string* active = nullptr;
        if (!exact_name) {
            if (auto alias = find_alias(hash); alias != aliases.end())
                active = &alias->second.name;
            else if (auto known = stock.find(hash); known != stock.end())
                active = &known->second;
        }
        for (const auto& [id, a] : adapters) {
            if (a.hash != hash) continue;
            if (exact_name ? a.name != exact_name : (active && a.name != *active)) continue;
            ids.push_back(id);
        }
    }
    for (auto id : ids) {
        Adapter a{};
        {
            std::lock_guard lock(gate);
            auto it = adapters.find(id);
            if (it == adapters.end()) continue;
            a = it->second;
        }
        guarded([&] { a.callback(hash, phase, a.context); });
    }
}

template <class T> bool select(const std::map<uint64_t, Policy<T>>& entries, const Identity& key, T& out) {
    std::lock_guard lock(gate);
    const T* fallback = nullptr;
    for (auto it = entries.rbegin(); it != entries.rend(); ++it) {
        auto& p = it->second;
        if (p.id == key.skill) {
            out = p.config;
            return true;
        }
        if (!fallback && key.hash && fold(p.id.c_str()) == key.hash) {
            // A skill string can hash to an unrelated stock action. Only fall back
            // to a factory whose registered name matches the policy ID.
            auto known = stock.find(key.hash);
            auto alias = find_alias(key.hash);
            if ((known != stock.end() && known->second == p.id) ||
                (alias != aliases.end() && alias->second.name == p.id))
                fallback = &p.config;
        }
    }
    if (fallback) out = *fallback;
    return fallback != nullptr;
}

bool in_range(const nm_projectile_policy_t& p, size_t count) {
    return p.mode == NM_PROJ_POLICY_OVERRIDE_ROW && p.projectile_row_index >= 0 &&
           static_cast<size_t>(p.projectile_row_index) < count;
}

bool suppress(const Identity& key) {
    nm_projectile_policy_t p{};
    if (!select(projectiles, key, p) || p.mode != NM_PROJ_POLICY_SUPPRESS_CLIENT_PREDICTED) return false;
    std::lock_guard lock(gate);
    ++diag.suppressed_primary_emissions;
    return true;
}

bool animation(const Identity& key, nm_animation_override_t& cfg) {
    if (!select(animations, key, cfg)) return false;
    std::lock_guard lock(gate);
    ++diag.overridden_animation_selects;
    return true;
}

HookOriginal<const Factory** (*)(const FactoryMap*, const Factory**, const Key*)> find_factory;
HookOriginal<void* (*)(uint16_t, void*, void*, uint8_t)> lookup;
HookOriginal<void (*)(uint16_t, void*, void*, void*)> preload;
HookOriginal<void (*)(Word)> projectile;
HookOriginal<float (*)(Word)> duration, rate;
Word timing_calls{};
HookOriginal<Row* (*)(Word, Row*, Word, Word)> arrow;
HookOriginal<Row* (*)(Word, Row*)> burning;
// Win64 passes the third argument in XMM2. Preserve all four stack arguments too.
HookOriginal<void (*)(void*, uint64_t, float, uint64_t, uint64_t, uint64_t, uint32_t, uint8_t)> emit;
HookOriginal<uint32_t (*)(Word, uint32_t, Word, Word)> animate;
HookOriginal<Row* (*)(Word, Row*, uint32_t, uint8_t, Word)> art;
HookOriginal<Row* (*)(Row*, Word, Word, Word, Word, uint32_t, Word, uint8_t, Word)> proj_art;

template <class T> T read(Word ptr, size_t offset = 0) {
    T result{};
    if (ptr) std::memcpy(&result, reinterpret_cast<const void*>(ptr + offset), sizeof(T));
    return result;
}

Identity identify(Word action) {
    Identity id{};
    // Shared skill, GrantedEffects reference and ActiveSkills.Id (see Phase6Services).
    guarded([&] {
        const auto skill = read<Word>(action, 0xf0);
        id.hash = read<uint16_t>(skill, 0x42);
        auto granted = read<Word>(read<Word>(skill, 0x48));
        auto active = read<Word>(granted, 0x63);
        auto str = read<const char16_t*>(active ? active : granted);
        if (str)
            for (size_t i = 0; i < sizeof(id.skill); ++i) {
                if (!str[i]) break;
                if (str[i] > 127 || i == sizeof(id.skill) - 1) {
                    id.skill[0] = 0;
                    break;
                }
                id.skill[i] = static_cast<char>(str[i]);
            }
    });
    return id;
}

const Factory** detour_find(const FactoryMap* map, const Factory** out, const Key* key) {
    DetourGuard in_flight;
    Key translated{};
    {
        std::lock_guard lock(gate);
        if (map == factories && !aliases.empty() && guarded([&] { translated = *key; })) {
            auto it = find_alias(translated.hash);
            if (it != aliases.end() && (!it->second.mode || it->second.mode == 1u + translated.ranged)) {
                translated.hash = it->second.base;
                key = &translated;
            }
        }
    }
    return find_factory.load()(map, out, key);
}

void* detour_lookup(uint16_t hash, void* ctx, void* skill, uint8_t flag) {
    DetourGuard in_flight;
    dispatch(hash, NM_ACTION_PHASE_CREATE);
    return lookup.load()(hash, ctx, skill, flag);
}
void detour_preload(uint16_t hash, void* a, void* b, void* c) {
    DetourGuard in_flight;
    dispatch(hash, NM_ACTION_PHASE_PRELOAD);
    preload.load()(hash, a, b, c);
}

constexpr size_t kProjectileStride = 234;

bool read_projectile_table(Word owner, Word& start, Word& end) {
    if (!owner) return false;
    auto table = read<Word>(owner, 0x28);
    if (!table) return false;
    start = read<Word>(table);
    end = read<Word>(table, 8);
    return start && end > start && (end - start) % kProjectileStride == 0;
}

// A Projectiles RowRef pins the whole loaded table. Retain that owner, validate the
// existing row and vector stride, and replace only its row pointer. Never fabricate a ref.
void override_row(Word action, Row* row, bool has_initial_flags = false, uint8_t initial_flags = 0) {
    if (!action || !row) return;
    nm_projectile_policy_t p{};
    if (!select(projectiles, identify(action), p) || p.mode != NM_PROJ_POLICY_OVERRIDE_ROW) return;
    bool changed = false;
    if (guarded([&] {
            Word start = 0, end = 0;
            if (!read_projectile_table(row->owner, start, end) || row->value < start || row->value >= end ||
                (row->value - start) % kProjectileStride || !in_range(p, (end - start) / kProjectileStride))
                return;
            auto replacement = start + kProjectileStride * static_cast<size_t>(p.projectile_row_index);
            if (replacement == row->value ||
                !ptr_readable_cached(reinterpret_cast<void*>(replacement), kProjectileStride))
                return;
            // The generic selector has already derived its flags from the stock
            // row. Stock RVA 0x1bb919d leaves action+0x330 untouched when count == 0,
            // so restore the incoming flags for empty replacement arrays.
            if (reinterpret_cast<Word>(row) == action + 0x358) {
                auto count = read<Word>(replacement, 0xd2), values = read<Word>(replacement, 0xda);
                if (count > 65535 ||
                    (count && (!values || !ptr_readable_cached(reinterpret_cast<void*>(values), count * 4))))
                    return;
                if (count) {
                    uint8_t flags = 0;
                    for (size_t i = 0; i < count; ++i) flags |= read<uint8_t>(values, i * 4);
                    *reinterpret_cast<uint8_t*>(action + 0x330) = flags;
                } else if (has_initial_flags) {
                    *reinterpret_cast<uint8_t*>(action + 0x330) = initial_flags;
                }
            }
            row->value = replacement;
            changed = true;
        }) &&
        changed) {
        std::lock_guard lock(gate);
        ++diag.overridden_projectile_selects;
    }
}

void detour_projectile(Word a) {
    DetourGuard in_flight;
    dispatch(identify(a).hash, NM_ACTION_PHASE_SELECT_PROJECTILE);
    uint8_t initial_flags = 0;
    const bool has_initial = a && guarded([&] { initial_flags = read<uint8_t>(a, 0x330); });
    {
        DepthGuard selecting(projectile_select_depth);
        projectile.load()(a);
    }
    override_row(a, reinterpret_cast<Row*>(a + 0x358), has_initial, initial_flags);
}
Row* detour_arrow(Word a, Row* out, Word c, Word d) {
    DetourGuard in_flight;
    Row* row = nullptr;
    {
        DepthGuard selecting(projectile_select_depth);
        row = arrow.load()(a, out, c, d);
    }
    if (row) override_row(a, row);
    return row;
}
Row* detour_burning(Word a, Row* out) {
    DetourGuard in_flight;
    Row* row = nullptr;
    {
        DepthGuard selecting(projectile_select_depth);
        row = burning.load()(a, out);
    }
    if (row) override_row(a, row);
    return row;
}
void detour_emit(void* action, uint64_t b, float c, uint64_t d, uint64_t e, uint64_t f, uint32_t g, uint8_t h) {
    DetourGuard in_flight;
    auto key = identify(reinterpret_cast<Word>(action));
    dispatch(key.hash, NM_ACTION_PHASE_EMIT_PRIMARY);
    if (!suppress(key)) emit.load()(action, b, c, d, e, f, g, h);
}
// The timing methods have other gameplay callers. Only scale the two verified
// virtual calls that populate the animation submit descriptor (+0x44 and +0x48).
float playback(Word action, float value, bool seconds) {
    nm_animation_override_t cfg{};
    if (!select(animations, identify(action), cfg)) return value;
    const auto scaled = seconds ? value / cfg.speed_multiplier : value * cfg.speed_multiplier;
    return std::isfinite(scaled) && scaled > 0 ? scaled : value;
}
float detour_duration(Word action) {
    DetourGuard in_flight;
    auto value = duration.load()(action);
    return reinterpret_cast<Word>(NM_ACTION_CALLER) == timing_calls + 18 ? playback(action, value, true) : value;
}
float detour_rate(Word action) {
    DetourGuard in_flight;
    auto value = rate.load()(action);
    return reinterpret_cast<Word>(NM_ACTION_CALLER) == timing_calls + 6 ? playback(action, value, false) : value;
}

uint32_t detour_animate(Word a, uint32_t default_id, Word c, Word d) {
    DetourGuard in_flight;
    auto key = identify(a);
    dispatch(key.hash, NM_ACTION_PHASE_SELECT_ANIMATION);
    nm_animation_override_t cfg{};
    auto result = animate.load()(a, default_id, c, d);
    if (!animation(key, cfg)) return result;
    if (cfg.animation_id >= 0) return static_cast<uint32_t>(cfg.animation_id);
    if (cfg.flags & NM_ANIMATION_SUPPRESS_STOCK) return default_id;
    if (result >= 179 && cfg.weapon_class_fallback >= 0) return static_cast<uint32_t>(cfg.weapon_class_fallback);
    return result;
}

// The inner resolver takes a result buffer, not an action. Limit the override to the
// current outer call, including nested/reentrant resolution.
thread_local int32_t current_variant = -1;
Row* detour_art(Word a, Row* out, uint32_t variant, uint8_t warn, Word option) {
    DetourGuard in_flight;
    nm_projectile_policy_t p{};
    struct VariantGuard {
        int32_t& slot;
        int32_t prev;
        ~VariantGuard() { slot = prev; }
    } guard{current_variant, current_variant};
    int32_t next_variant = -1;
    if (select(projectiles, identify(a), p)) {
        if (p.mode == NM_PROJ_POLICY_OVERRIDE_ART_VARIATION) {
            next_variant = p.art_variation_index;
        } else if (p.mode == NM_PROJ_POLICY_OVERRIDE_ROW && p.art_variation_index >= 0 &&
                   projectile_select_depth == 0) {
            bool row_in_range = false;
            guarded([&] {
                Word start = 0, end = 0;
                const auto owner = read<Word>(a, 0x360);
                if (read_projectile_table(owner, start, end) && in_range(p, (end - start) / kProjectileStride))
                    row_in_range = true;
            });
            if (row_in_range) next_variant = p.art_variation_index;
        }
    }
    current_variant = next_variant;
    Row* result = nullptr;
    if (current_variant >= 0) {
        guarded([&] { result = art.load()(a, out, static_cast<uint32_t>(current_variant), 0, option); });
    }
    current_variant = -1;
    if (!result || !result->value) result = art.load()(a, out, variant, warn, option);
    return result;
}
Row* detour_proj_art(Row* out, Word b, Word c, Word d, Word e, uint32_t variant, Word g, uint8_t warn, Word i) {
    DetourGuard in_flight;
    return proj_art.load()(out, b, c, d, e, current_variant < 0 ? variant : static_cast<uint32_t>(current_variant),
                           g, warn, i);
}
} // namespace

void bind_sites(const FactoryMap* map, Word timing_site, const BindSite& bind) {
    {
        std::lock_guard lock(gate);
        live = true;
        factories = map;
        timing_calls = timing_site;
    }
    auto arm = [&](unsigned bit, const char* name, auto detour, auto& original) {
        if (bind(name, reinterpret_cast<void*>(detour), original.slot())) {
            std::lock_guard lock(gate);
            diag.hooked_mask |= 1u << bit;
        }
    };
    arm(0, "skills.action_factory_lookup", detour_lookup, lookup);
    arm(1, "skills.action_factory_preload", detour_preload, preload);
    arm(2, "skills.action_select_projectile", detour_projectile, projectile);
    arm(3, "skills.action_proj_arrow_select", detour_arrow, arrow);
    arm(4, "skills.action_burning_arrow_select", detour_burning, burning);
    arm(5, "skills.action_proj_emit_primary", detour_emit, emit);
    arm(6, "skills.action_select_animation", detour_animate, animate);
    arm(7, "skills.action_resolve_art_variation", detour_art, art);
    arm(8, "skills.action_resolve_proj_art", detour_proj_art, proj_art);
    if (factories) arm(9, "skills.action_factory_find", detour_find, find_factory);
    if (timing_site) {
        arm(10, "skills.action_animation_duration", detour_duration, duration);
        arm(11, "skills.action_animation_rate", detour_rate, rate);
    }
}

#if defined(_WIN32)
void install(nm_build_id_t build, uint64_t image, HookEngine& hooks, std::vector<nm_hook_handle_t>& handles) {
    auto verified = [&](const EmbeddedSymbol* site) {
        return site && site->rva && site->expected_bytes_hex && site->status != NM_SYM_STATUS_UNVERIFIED &&
               ptr_readable_cached(reinterpret_cast<void*>(image + site->rva), 32) &&
               verify_memory_bytes(image + site->rva, site->expected_bytes_hex) == NM_OK;
    };
    auto map = find_symbol(build, "skills.action_factory_map");
    auto timing = find_symbol(build, "skills.action_animation_timing_calls");
    const FactoryMap* entries = map && map->rva && map->status != NM_SYM_STATUS_UNVERIFIED
                                    ? reinterpret_cast<const FactoryMap*>(image + map->rva)
                                    : nullptr;
    bind_sites(entries, verified(timing) ? image + timing->rva : 0,
               [&](const char* name, void* detour, void** original) {
                   auto site = find_symbol(build, name);
                   nm_hook_handle_t handle{};
                   if (!verified(site) || hooks.install_inline(image + site->rva, site->expected_bytes_hex, detour,
                                                               original, &handle) != NM_OK)
                       return false;
                   handles.push_back(handle);
                   return true;
               });
}
#endif

bool in_detour() noexcept {
    return local_detour_depth != 0 || local_dispatch_depth != 0;
}

static void clear_registrations() {
    std::lock_guard lock(gate);
    aliases.clear();
    adapters.clear();
    projectiles.clear();
    animations.clear();
}

void begin_teardown() {
    teardown_pending.store(true, std::memory_order_release);
    clear_registrations();
}

static bool wait_for_idle(std::chrono::steady_clock::time_point deadline) {
    while (active_detours.load(std::memory_order_acquire) > local_detour_depth) {
        if (std::chrono::steady_clock::now() >= deadline) return false;
        std::this_thread::yield();
    }
    return true;
}

bool try_drain() {
    const auto deadline = std::chrono::steady_clock::now() + drain_timeout;
    {
        std::unique_lock serial(dispatch_gate, deadline);
        if (!serial.owns_lock()) return false;
    }
    // A callback may already have returned while its caller is still working.
    // Drain both before each cleanup attempt, including retries.
    return wait_for_idle(deadline);
}

void finish_teardown() {
    teardown_pending.store(false, std::memory_order_release);
}

void quiesce() {
    // Clear registrations before unhooking and drain in-flight callbacks while stubs stay executable.
    clear_registrations();
    std::lock_guard serial(dispatch_gate);
}

bool reset() {
    quiesce();
    // Wait for other threads to exit detours (including their original calls) before stub reclamation.
    if (!wait_for_idle(std::chrono::steady_clock::now() + drain_timeout)) return false;
    std::lock_guard serial(dispatch_gate);
    std::lock_guard lock(gate);
    aliases.clear();
    adapters.clear();
    projectiles.clear();
    animations.clear();
    diag = {};
    factories = nullptr;
    timing_calls = 0;
    live = false;
    return true;
}
} // namespace nativemods::actions

using namespace nativemods::actions;

nm_status_t NM_CALL nm_action_register_alias(const char* name, const char* base, uint32_t mode, uint64_t* out) {
    if (!valid(name) || !valid(base) || mode > 2 || !out || !fold(name)) return NM_ERR_INVALID_ARG;
    std::lock_guard lock(gate);
    if (teardown_pending.load(std::memory_order_acquire)) return NM_ERR_NOT_INITIALIZED;
    if (live && (diag.hooked_mask & 0x203) != 0x203) return NM_ERR_SYMBOL_UNVERIFIED;
    std::set<uint16_t> keys;
    auto status = registered(keys);
    if (status != NM_OK) return status;
    auto hash = fold(name), parent = fold(base);
    if (keys.contains(hash) || stock.contains(hash) ||
        std::any_of(std::begin(action_reserved), std::end(action_reserved),
                    [=](auto id) { return hash == fold(id); }))
        return NM_ERR_ALREADY_EXISTS;
    if (!keys.contains(parent)) return NM_ERR_NOT_FOUND;
    if (auto it = find_alias(parent); it != aliases.end()) {
        if (it->second.name != base || (it->second.mode && it->second.mode != mode)) return NM_ERR_INVALID_ARG;
        parent = it->second.base;
    } else if (stock.contains(parent) && stock.at(parent) != base)
        return NM_ERR_NOT_FOUND;
    aliases.emplace(next_handle, Alias{hash, parent, mode, name, base});
    *out = next_handle++;
    return NM_OK;
}
nm_status_t NM_CALL nm_action_unregister(uint64_t handle) {
    std::lock_guard serial(dispatch_gate);
    std::lock_guard lock(gate);
    return aliases.erase(handle) || adapters.erase(handle) ? NM_OK : NM_ERR_NOT_FOUND;
}
nm_status_t NM_CALL nm_action_query_hash(const char* id, uint16_t* hash, uint8_t* found) {
    if (!valid(id) || !hash || !found) return NM_ERR_INVALID_ARG;
    std::lock_guard lock(gate);
    *hash = fold(id);
    std::set<uint16_t> keys;
    auto status = registered(keys);
    *found = keys.contains(*hash);
    return status;
}
nm_status_t NM_CALL nm_action_list_registered(uint16_t* out, uint32_t capacity, uint32_t* count) {
    if (!count || (!out && capacity)) return NM_ERR_INVALID_ARG;
    std::lock_guard lock(gate);
    std::set<uint16_t> keys;
    auto status = registered(keys);
    if (status != NM_OK) return status;
    *count = static_cast<uint32_t>(keys.size());
    if (!out) return NM_OK;
    if (capacity < keys.size()) return NM_ERR_BUFFER_TOO_SMALL;
    std::copy(keys.begin(), keys.end(), out);
    return NM_OK;
}
nm_status_t NM_CALL nm_action_subscribe_adapter(const char* id, nm_action_lifecycle_cb_t cb, void* ctx,
                                                uint64_t* out) {
    if (!valid(id) || !cb || !out) return NM_ERR_INVALID_ARG;
    std::lock_guard lock(gate);
    if (teardown_pending.load(std::memory_order_acquire)) return NM_ERR_NOT_INITIALIZED;
    // This ABI subscribes to all five phases, with no per-phase filter.
    constexpr unsigned phases = (1u << 0) | (1u << 1) | (1u << 2) | (1u << 5) | (1u << 6);
    if (live && (diag.hooked_mask & phases) != phases) return NM_ERR_SYMBOL_UNVERIFIED;
    const uint16_t hash = fold(id);
    if (auto alias = find_alias(hash); alias != aliases.end()) {
        if (alias->second.name != id) return NM_ERR_ALREADY_EXISTS;
    } else if (auto known = stock.find(hash); known != stock.end() && known->second != id) {
        return NM_ERR_ALREADY_EXISTS;
    }
    adapters.emplace(next_handle, Adapter{hash, id, cb, ctx});
    *out = next_handle++;
    return NM_OK;
}
nm_status_t NM_CALL nm_action_set_projectile_policy(const char* id, const nm_projectile_policy_t* p,
                                                    uint64_t* out) {
    if (!valid(id) || !p || !out || p->flags != 0 || p->mode > 3 || p->art_variation_index < -1 ||
        (p->mode == NM_PROJ_POLICY_OVERRIDE_ROW && p->projectile_row_index < 0) ||
        (p->mode == NM_PROJ_POLICY_OVERRIDE_ART_VARIATION && p->art_variation_index < 0))
        return NM_ERR_INVALID_ARG;
    std::lock_guard lock(gate);
    if (teardown_pending.load(std::memory_order_acquire)) return NM_ERR_NOT_INITIALIZED;
    constexpr unsigned required[] = {0, 4, 32, 128};
    if (live && p->mode && !(diag.hooked_mask & required[p->mode])) return NM_ERR_SYMBOL_UNVERIFIED;
    if (live && p->mode == NM_PROJ_POLICY_OVERRIDE_ROW && p->art_variation_index >= 0 && !(diag.hooked_mask & 128))
        return NM_ERR_SYMBOL_UNVERIFIED;
    projectiles.emplace(next_handle, Policy<nm_projectile_policy_t>{id, *p});
    *out = next_handle++;
    return NM_OK;
}
nm_status_t NM_CALL nm_action_set_animation_override(const char* id, const nm_animation_override_t* cfg,
                                                     uint64_t* out) {
    if (!valid(id) || !cfg || !out || (cfg->flags & ~NM_ANIMATION_SUPPRESS_STOCK) != 0 ||
        !std::isfinite(cfg->speed_multiplier) || cfg->speed_multiplier <= 0 ||
        cfg->animation_id < -1 || cfg->animation_id >= 179 || cfg->weapon_class_fallback < -1 ||
        cfg->weapon_class_fallback >= 179 || !std::memchr(cfg->animation_name, 0, sizeof(cfg->animation_name)))
        return NM_ERR_INVALID_ARG;
    auto copy = *cfg;
    if (*copy.animation_name) {
        auto it = std::find_if(std::begin(animation_ids), std::end(animation_ids),
                               [&](auto name) { return std::strcmp(name, copy.animation_name) == 0; });
        if (it == std::end(animation_ids)) return NM_ERR_NOT_FOUND;
        copy.animation_id = static_cast<int32_t>(it - std::begin(animation_ids));
    }
    std::lock_guard lock(gate);
    if (teardown_pending.load(std::memory_order_acquire)) return NM_ERR_NOT_INITIALIZED;
    if (live && (!(diag.hooked_mask & 64) || (copy.speed_multiplier != 1 && (diag.hooked_mask & 0xc00) != 0xc00)))
        return NM_ERR_SYMBOL_UNVERIFIED;
    animations.emplace(next_handle, Policy<nm_animation_override_t>{id, copy});
    *out = next_handle++;
    return NM_OK;
}
nm_status_t NM_CALL nm_action_clear_override(uint64_t handle) {
    std::lock_guard serial(dispatch_gate);
    std::lock_guard lock(gate);
    return projectiles.erase(handle) || animations.erase(handle) ? NM_OK : NM_ERR_NOT_FOUND;
}
nm_status_t NM_CALL nm_action_get_diagnostics(nm_action_diagnostics_t* out) {
    if (!out) return NM_ERR_INVALID_ARG;
    std::lock_guard lock(gate);
    *out = diag;
    out->aliases_registered = static_cast<uint32_t>(aliases.size());
    out->adapters_registered = static_cast<uint32_t>(adapters.size());
    out->projectile_policies = static_cast<uint32_t>(projectiles.size());
    out->animation_overrides = static_cast<uint32_t>(animations.size());
    return NM_OK;
}
nm_status_t NM_CALL nm_test_dispatch_action_lifecycle(const char* id, uint32_t phase) {
    if (!valid(id) || phase > NM_ACTION_PHASE_EMIT_PRIMARY) return NM_ERR_INVALID_ARG;
    dispatch(fold(id), phase, id);
    return NM_OK;
}
nm_status_t NM_CALL nm_test_eval_projectile_policy(const char* id, uint32_t count, nm_projectile_policy_t* out) {
    if (!valid(id) || !out) return NM_ERR_INVALID_ARG;
    Identity key{fold(id)};
    std::memcpy(key.skill, id, ::strnlen(id, sizeof(key.skill) - 1) + 1);
    *out = {NM_PROJ_POLICY_STOCK, -1, -1, 0};
    select(projectiles, key, *out);
    if (out->mode == NM_PROJ_POLICY_OVERRIDE_ROW) {
        if (!in_range(*out, count))
            *out = {NM_PROJ_POLICY_STOCK, -1, -1, 0};
        else {
            std::lock_guard lock(gate);
            ++diag.overridden_projectile_selects;
        }
    } else if (out->mode == NM_PROJ_POLICY_SUPPRESS_CLIENT_PREDICTED)
        suppress(key);
    return NM_OK;
}
nm_status_t NM_CALL nm_test_eval_animation_override(const char* id, nm_animation_override_t* out) {
    if (!valid(id) || !out) return NM_ERR_INVALID_ARG;
    Identity key{fold(id)};
    std::memcpy(key.skill, id, ::strnlen(id, sizeof(key.skill) - 1) + 1);
    *out = {-1, 1, -1, 0, {}};
    return animation(key, *out) ? NM_OK : NM_ERR_NOT_FOUND;
}
