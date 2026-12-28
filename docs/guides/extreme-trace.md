# Extreme Trace Flight Recorder

**Extreme Trace** is an opt-in, low-overhead native flight recorder built into `LocalExile.ClientHost.dll`. It captures frame timings, hook events, and privacy-filtered UI input into lock-free per-producer SPSC rings plus a lock-free MPSC `event_ring` and writes newline-delimited JSON (`.ndjson`) either continuously to disk or in **ShadowPlay RAM ring mode** with `F9` manual dumps and automatic crash dumps.

---

## Opt-In Configuration

Extreme Trace is **disabled by default**. When `LECE_TRACE` is unset or empty, no trace state, lock-free rings, RAM ring, or writer thread are allocated, and hot paths execute a fast atomic guard (`acquire` in `record_sim_frame` / `record_present_frame`, `relaxed` in `overlay_wndproc` / `LECE_TRACE_EVENT`).

| Environment Variable | Default | Description |
|---|---|---|
| `LECE_TRACE` | *(unset)* | Comma- or space-separated channel list: `input`, `frame`, `hooks`, `ui`, `net`, or `all` (`1`). |
| `LECE_TRACE_OUT` | `<trace_dir>/lece-trace-<pid>.ndjson` | Explicit output `.ndjson` path. In ring mode without `LECE_TRACE_OUT`, dumps write to `<trace_dir>/lece-trace-dump-YYYYMMDD-HHMMSS.ndjson`. |
| `LECE_TRACE_RING_SEC` | `0` | `0` streams directly to disk. `1..3600` enables ShadowPlay RAM ring mode retaining the last `N` seconds in memory (capped at `64 MiB`). |
| `LECE_TRACE_MAX_MB` | `256` | Maximum output file size in MiB for continuous file streaming mode (`1..16384`). Streaming stops cleanly if the cap is reached or a write error occurs. |
| `LECE_TRACE_MOVE_PX` | `8` | Manhattan-distance pixel threshold for coalescing `mouse_move` events (`0..1024`). Pending cursor position is always flushed immediately before mouse button events. |
| `LECE_TRACE_DUMP_VK` | `0x78` (`VK_F9`) | Virtual-key code (decimal or `0x` hex; no octal prefix) for manual ShadowPlay ring dumps. `0` disables the hotkey. |

`<trace_dir>` resolves to the parent directory of `LECE_LOG_PATH` / `NATIVEMODS_LOG_PATH` if set, or the directory containing `LocalExile.ClientHost.dll`.

### Quick Examples

```powershell
# ShadowPlay mode: keep the last 60 seconds in RAM (<= 64 MiB), press F9 to dump
$env:LECE_TRACE = "all"
$env:LECE_TRACE_RING_SEC = "60"

# Continuous file streaming for frame + hook diagnostics
$env:LECE_TRACE = "frame,hooks"
$env:LECE_TRACE_OUT = "C:\temp\poe-trace.ndjson"
```

---

## Memory Footprint & Architecture

- **Disabled (`LECE_TRACE` unset):** `0 B` allocated; no background thread.
- **Enabled:**
  - 3 fixed-capacity wait-free SPSC producer rings (`UiInput`, `RenderPresent`, `SimHooks`) plus 1 lock-free bounded MPSC `event_ring` for arbitrary hook threads (`LECE_TRACE_EVENT` / `record_event`), `16,384` `TraceSlot` entries each, merged in QPC timestamp order by a single background writer thread.
  - **ShadowPlay RAM ring (`LECE_TRACE_RING_SEC > 0`):** bounded to **`64 MiB`** (`ring_max_bytes = 64 * 1024 * 1024`) and age-evicted by `LECE_TRACE_RING_SEC`.
- **Hot-path safety:** emitters perform zero heap allocations, zero mutexes, and zero disk I/O.

---

## `F9` Manual Dump & Local Chat Confirmation

In ShadowPlay ring mode (`LECE_TRACE_RING_SEC > 0`), pressing **`F9`** (or `LECE_TRACE_DUMP_VK`, provided it does not collide with the overlay toggle or snapshot keys):

1. Sets a non-blocking dump flag consumed by the writer thread.
2. Writes the `meta` header and all buffered RAM ring events to `LECE_TRACE_OUT` or `<trace_dir>/lece-trace-dump-YYYYMMDD-HHMMSS.ndjson`.
3. Queues a local chat confirmation printed on the game UI thread via `nm_chat_add_local`:
   `Trace dumped: <filename> (<N> events)` (or `Trace dump failed: cannot open <filename>` / `Trace dump failed: write error on <filename>`).

---

## Crash-Safe Auto-Dump

`exception_wall.cpp` registers a top-level `SetUnhandledExceptionFilter` handler (`TraceUnhandledExceptionFilter`) that runs **only** when a genuine fatal Win32 exception (NTSTATUS Error severity, excluding C++/CoreCLR/debugger/informational exceptions) escapes all VEH, SEH, `DetourCtx`, and managed handlers:

- Runs **at most once per process** (`crash_dumped` atomic exchange).
- Performs **zero heap allocations** and uses owner-tracked spinlocks (`OwnerSpinLock::try_lock_crash_safe`) so it cannot deadlock or hit self-reentrancy UB if the faulting or writer thread held a lock.
- On `EXCEPTION_STACK_OVERFLOW` (`0xC00000FD`), takes a minimal stack-safe static crash record path and skips ring draining to stay within the remaining guard page.
- Writes `meta`, buffered RAM ring lines, any pending SPSC/MPSC ring slots, and a trailing `{"type":"crash","code":"0x...","addr":"0x..."}` record to:
  - `<LECE_TRACE_OUT>.crash.ndjson` when `LECE_TRACE_OUT` is set, or
  - `<trace_dir>/lece_trace_crash_<pid>.ndjson` otherwise.

---

## Input Privacy

The `input` channel is hardened to prevent leaking typed text or passwords:

- `WM_CHAR` (and related character/IME messages) are **never recorded**.
- `WM_KEYDOWN` / `WM_KEYUP` / `WM_SYSKEYDOWN` / `WM_SYSKEYUP` use a strict allowlist of non-printable hotkeys, navigation keys, and modifiers (`F1`–`F24`, `Esc`, `Tab`, `Enter`, `Insert`, `Delete`, `Home`, `End`, `PgUp`/`PgDn`, arrows, `PrintScreen`, `Pause`, lock keys, `Shift`/`Ctrl`/`Alt`/`Win`/`Apps`).
- Letters (`A`–`Z`), digits (`0`–`9`), `Space`, `Backspace`, numpad keys, OEM punctuation, and `VK_PACKET` are dropped before entering the SPSC ring.

---

## Trace Format (`.ndjson`) & Viewing

Output files are **UTF-8 NDJSON** (one JSON object per line; invalid input bytes are replaced with `\ufffd`, and long fields truncate on UTF-8 code-point boundaries). Normal file streams and `F9` dumps are sorted by monotonic `qpc` ticks; crash auto-dumps append buffered RAM ring lines followed by per-ring pending slots without cross-ring sorting to stay zero-allocation:

- **`meta` (first line):** `type` (`"meta"`), `v`, `pid`, `qpc`, `qpc_start`, `qpc_freq`, `utc`, `tz_offset_min`, `channels`, `mode` (`"file"` or `"ring"`), `ring_sec`, `dump_vk`.
- **`frame`:** `qpc`, `t_ms`, `sf` (sim frame), `pf` (present frame), `src` (`"sim"` or `"present"`), `api` (`"dx12"` / `"vulkan"` for present), `dt_ms`, `hitch` (`dt_ms >= 50.0`), `dropped`. Emitted on frame `1`, every 60 frames (heartbeat), on hitches, or when `dropped` increases (sim frame).
- **`input`:** `qpc`, `t_ms`, `sf`, `pf`, `tid`, `ev` (`mouse_move`, `mouse_down`, `mouse_up`, `mouse_wheel`, `mouse_hwheel`, `key_down`, `key_up`, `focus_lost`, `focus_gained`), plus event-specific fields (`x`, `y`, `btn`, `delta`, `vk`, `scan`, `rep`, `overlay_want`).
- **`hook`:** `qpc`, `t_ms`, `sf`, `pf`, `tid`, `cat`, `id`, `result`, `detail` (emitted via `LECE_TRACE_EVENT`, available for native instrumentation; no production callers yet).
- **`crash` (auto-dump trailer):** `code`, `addr`.

Because every line is valid JSON, traces can be inspected directly with `jq`, Python, or PowerShell:

```bash
# List hitches and crash markers
jq 'select(.type == "crash" or (.type == "frame" and .hitch == true))' lece_trace_crash_*.ndjson
```
