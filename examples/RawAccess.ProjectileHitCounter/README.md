# Projectile Hit Counter

Detours `ActionProjectile::CollideWith` (RVA `0x1BAA5C0` in 3.29.3d) with an unmanaged C# function. The detour calls the original through the trampoline, then counts every call and every call that returned true. Press Alt+P to show a toast with both counts. The same line is written to the mod log.

## APIs shown

- `IRawMemory.FindPattern(pattern, maxResults: 2)`: locates the function by its prologue. If the pattern does not match exactly once, the mod logs a warning and stays inactive.
- `IRawMemory.InstallHook(address, expectedBytes, detour, out trampoline)`: a raw inline detour at an address, not a named symbol. The detour is an `[UnmanagedCallersOnly]` method passed as a function pointer, and it calls the original through the returned trampoline.
- `IRawMemory.GameAlloc(16)` / `GameFree`: the two 64-bit counters live in a block from the game's allocator. The block is freed in `Unload`, after the hook is removed; `GameAlloc` blocks are not freed automatically when a mod unloads.

The hook is installed from `Load`, which runs on the game thread where collisions are also processed, so the detour cannot run before the trampoline is stored.

## Hotkey

Alt+P by default (keybind id `projectilehitcounter.show`). It can be rebound in Options > Input.

## Build

```
dotnet build examples/RawAccess.ProjectileHitCounter/Client/RawAccess.ProjectileHitCounter.Client.csproj -c Release
```

The output is `examples/RawAccess.ProjectileHitCounter/Client/bin/Release/net10.0/projectilehitcounter.Client.dll`. To install, copy it with this folder's `mod.json` into `<client>/Mods/projectilehitcounter/`.

## Limitations

- The pattern was taken from client 3.29.3d and is only tested there. The manifest lists 3.29.3d as the only supported build.
- If another mod has already inline-hooked the same function, its first bytes are now a jump (`FF 25 ...`), so the pattern no longer matches and the counter stays off.
- A raw detour is not shared: unlike a hook chain, it takes over the function entry for this mod.
- "Returned true" is the function's return value, counted as is; it is not checked against actual damage or hits shown in game.
