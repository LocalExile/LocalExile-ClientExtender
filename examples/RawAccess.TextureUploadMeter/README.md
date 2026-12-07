# Texture Upload Meter

Counts calls to `TextureD3D12::Upload`, the function the client uses to upload a texture to the GPU. Press Alt+T to show a toast with the uploads in the last second and the total since the mod loaded. The same line is written to the mod log.

## APIs shown

- `IRawMemory.DeclareSymbol(name, rva, expectedBytes)`: names a function that is not in the Address Library from its RVA (`0xF3B430`) and checks its first 15 bytes (`44 89 4C 24 20 44 89 44 24 18 48 89 54 24 10`) before use.
- `IRawMemory.InstallHookChain(symbolName, HookPhase.Pre, callback)` on the declared symbol. The callback only increments a counter with `Interlocked`, because it can run on the render thread.

The per-second figure is computed once a second from `Game.Frame`.

## Hotkey

Alt+T by default (keybind id `textureuploadmeter.show`). It can be rebound in Options > Input.

## Build

```
dotnet build examples/RawAccess.TextureUploadMeter/Client/RawAccess.TextureUploadMeter.Client.csproj -c Release
```

The output is `examples/RawAccess.TextureUploadMeter/Client/bin/Release/net10.0/textureuploadmeter.Client.dll`. To install, copy it with this folder's `mod.json` into `<client>/Mods/textureuploadmeter/`.

## Limitations

- The RVA and the expected bytes are for client 3.29.3d only. On any other build the byte check fails, `DeclareSymbol` throws and the mod does not load.
- If another mod has already inline-hooked the same function, its first bytes are now a jump (`FF 25 ...`), so the byte check fails the same way.
- The count is of calls to `Upload`, not of bytes uploaded.
