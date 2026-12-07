# Projectile Hit Counter

Detours `ActionProjectile::CollideWith` (RVA `0x1BAA5C0` in 3.29.3d) with an unmanaged C# function. The detour calls the original through a `HookOriginal` trampoline slot, then counts every call and every call that returned true. Press Alt+P to show a toast with both counts. The same line is written to the mod log.

## APIs shown

- `IRawMemory.FindPattern(pattern, maxResults: 2)`: locates the function by its prologue. If the pattern does not match exactly once, the mod logs a warning and stays inactive.
- `IRawMemory.InstallHook(address, expectedBytes, detour, HookOriginal)`: a raw inline detour at an address, not a named symbol. The detour is an `[UnmanagedCallersOnly]` method passed as a function pointer, and the shim publishes the trampoline into the `HookOriginal` native slot before the detour goes live.
- `IRawMemory.GameAlloc(16)` / `GameFree`: the two 64-bit counters live in a block from the game's allocator. The block is freed in `Unload`, after the hook is removed; `GameAlloc` blocks are not freed automatically when a mod unloads.

Using `HookOriginal` eliminates any window between the detour going live and the trampoline becoming readable, even if another thread invokes the hooked function before `InstallHook` returns. If `Load` fails after allocating, it frees the block itself.

## Hotkey

Alt+P by default (keybind id `projectilehitcounter.show`). It can be rebound in Options > Input.

## Build

```
dotnet build examples/RawAccess.ProjectileHitCounter/Client/RawAccess.ProjectileHitCounter.Client.csproj -c Release
```

The output is `examples/RawAccess.ProjectileHitCounter/Client/bin/Release/net10.0/projectilehitcounter.Client.dll`. To install, copy it with this folder's `mod.json` into `<client>/Mods/projectilehitcounter/`.

The manifest asks for SDK `>=1.6.0 <2.0.0`, the first release with these raw-access APIs. It has no `payloadDir` or `serverHalf` because the mod is client-only: no loose files and no server half.

## Limitations

- The pattern was taken from client 3.29.3d and is only tested there. The manifest lists 3.29.3d as the only supported build.
- Pattern and byte checks read the function's original code, so they still match when another mod has already hooked it (with a shim that exports `nm_read_original_code`; older shims read the live, patched bytes).
- The raw detour joins the function's shared hook chain, so other mods' hooks on `CollideWith` keep working: the trampoline calls the next hook or the original.
- "Returned true" is the function's return value, counted as is; it is not checked against actual damage or hits shown in game.
