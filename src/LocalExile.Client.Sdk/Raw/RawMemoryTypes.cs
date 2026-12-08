namespace LocalExile.Client.Sdk.Raw;

/// <summary>
/// Specifies the native hook installation mechanism.
/// </summary>
public enum HookType
{
    /// <summary>Byte-verified inline detour trampoline at a function entry point.</summary>
    InlineDetour = 0,

    /// <summary>Virtual method table slot swap.</summary>
    VtableSlot = 1,
}

/// <summary>
/// Specifies when a chained hook callback executes relative to the original target function.
/// </summary>
public enum HookPhase
{
    /// <summary>Executes before the original function; can inspect/modify arguments or set <see cref="HookContext.SkipOriginal"/>.</summary>
    Pre = 0,

    /// <summary>Executes after the original function; can inspect/modify the return value.</summary>
    Post = 1,
}

/// <summary>
/// Shared register/argument context passed to managed pre/post hook-chain callbacks (<c>nm_hook_context_t</c>).
/// </summary>
public sealed class HookContext
{
    /// <summary>Creates a new hook context for <paramref name="targetAddress"/>.</summary>
    public HookContext(nint targetAddress)
    {
        TargetAddress = targetAddress;
    }

    /// <summary>Positional integer/pointer arguments <c>0..7</c> (<c>RCX..R9</c> + stack).</summary>
    public ulong[] Args { get; } = new ulong[8];

    /// <summary>Raw 64-bit IEEE-754 bits of floating-point register arguments <c>XMM0..XMM3</c>.</summary>
    public ulong[] FloatArgs { get; } = new ulong[4];

    /// <summary>Integer/pointer return register (<c>RAX</c>), editable by pre-skip or post hooks.</summary>
    public ulong ReturnValue { get; set; }

    /// <summary>Raw 64-bit bits of floating-point return register (<c>XMM0</c>).</summary>
    public ulong ReturnFloatBits { get; set; }

    /// <summary>Floating-point return value interpreted as <see cref="double"/>.</summary>
    public double ReturnDouble
    {
        get => BitConverter.UInt64BitsToDouble(ReturnFloatBits);
        set => ReturnFloatBits = BitConverter.DoubleToUInt64Bits(value);
    }

    /// <summary>Floating-point return value interpreted as <see cref="float"/>.</summary>
    public float ReturnFloat
    {
        get => BitConverter.UInt32BitsToSingle(unchecked((uint)ReturnFloatBits));
        set => ReturnFloatBits = BitConverter.SingleToUInt32Bits(value);
    }

    /// <summary>The hooked native target address.</summary>
    public nint TargetAddress { get; }

    /// <summary>When set to <c>true</c> by a <see cref="HookPhase.Pre"/> callback, skips invoking the original function.</summary>
    public bool SkipOriginal { get; set; }

    /// <summary>Reads <c>XMM[index]</c> (<c>0..3</c>) as a <see cref="double"/>.</summary>
    public double GetDoubleArg(int index) => BitConverter.UInt64BitsToDouble(FloatArgs[index]);

    /// <summary>Writes a <see cref="double"/> into <c>XMM[index]</c> (<c>0..3</c>).</summary>
    public void SetDoubleArg(int index, double value) => FloatArgs[index] = BitConverter.DoubleToUInt64Bits(value);

    /// <summary>Reads <c>XMM[index]</c> (<c>0..3</c>) as a <see cref="float"/>.</summary>
    public float GetFloatArg(int index) => BitConverter.UInt32BitsToSingle(unchecked((uint)FloatArgs[index]));

    /// <summary>Writes a <see cref="float"/> into <c>XMM[index]</c> (<c>0..3</c>).</summary>
    public void SetFloatArg(int index, float value) => FloatArgs[index] = BitConverter.SingleToUInt32Bits(value);
}

/// <summary>
/// Represents a single Win64 native call argument (integer/pointer or <c>float</c>/<c>double</c> in <c>XMM0..XMM3</c>).
/// </summary>
/// <param name="RawBits">Raw 64-bit value or IEEE-754 bit pattern.</param>
/// <param name="IsFloat"><c>true</c> if passed in an <c>XMM</c> register when in slots <c>0..3</c>.</param>
public readonly record struct NativeCallArgument(ulong RawBits, bool IsFloat)
{
    /// <summary>Creates an integer/pointer argument.</summary>
    public static NativeCallArgument FromInt(nint value) => new(unchecked((ulong)value), false);

    /// <summary>Creates an unsigned 64-bit integer argument.</summary>
    public static NativeCallArgument FromUInt64(ulong value) => new(value, false);

    /// <summary>Creates a single-precision floating-point argument.</summary>
    public static NativeCallArgument FromFloat(float value) => new(BitConverter.SingleToUInt32Bits(value), true);

    /// <summary>Creates a double-precision floating-point argument.</summary>
    public static NativeCallArgument FromDouble(double value) => new(BitConverter.DoubleToUInt64Bits(value), true);

    /// <summary>Implicitly converts an integer/pointer value to a <see cref="NativeCallArgument"/>.</summary>
    public static implicit operator NativeCallArgument(nint value) => FromInt(value);
}

/// <summary>
/// Captures both integer (<c>RAX</c>) and floating-point (<c>XMM0</c>) return values from a guarded native call.
/// </summary>
/// <param name="RawInt">Raw <c>RAX</c> 64-bit result.</param>
/// <param name="RawFloatBits">Raw <c>XMM0</c> 64-bit IEEE-754 result.</param>
public readonly record struct NativeCallResult(ulong RawInt, ulong RawFloatBits)
{
    /// <summary>Interprets <see cref="RawInt"/> as a native pointer-sized integer.</summary>
    public nint AsIntPtr => unchecked((nint)RawInt);

    /// <summary>Interprets <see cref="RawInt"/> as a signed 64-bit integer.</summary>
    public long AsInt64 => unchecked((long)RawInt);

    /// <summary>Interprets <see cref="RawFloatBits"/> as a <see cref="double"/>.</summary>
    public double AsDouble => BitConverter.UInt64BitsToDouble(RawFloatBits);

    /// <summary>Interprets the low 32 bits of <see cref="RawFloatBits"/> as a <see cref="float"/>.</summary>
    public float AsFloat => BitConverter.UInt32BitsToSingle(unchecked((uint)RawFloatBits));
}

/// <summary>
/// Low-level raw memory, native call, and hook surface.
/// Only accessible to mods that explicitly declare <c>rawAccess: true</c> in their manifest.
/// </summary>
public interface IRawMemory
{
    /// <summary>Resolves a verified runtime address by canonical Address Library symbol name.</summary>
    /// <param name="symbolName">The canonical symbol name in the active 3.29 Address Library.</param>
    nint GetAddress(string symbolName);

    /// <summary>Reads an unmanaged value of type <typeparamref name="T"/> from <paramref name="address"/>.</summary>
    T Read<T>(nint address) where T : unmanaged;

    /// <summary>
    /// Reads an unmanaged value of type <typeparamref name="T"/> from <paramref name="address"/> only if the whole range is
    /// committed, readable memory; returns <c>false</c> instead of faulting on a null, stale or unmapped pointer.
    /// </summary>
    /// <remarks>The client host answers the check from regions it saw readable in the last 5-8 seconds, like the native
    /// services, and copies inside the shim's exception wall (<c>call_native_guarded</c>), so memory released in that window
    /// fails the read instead of crashing the game; the shim may log a <c>[GUARD]</c> warning for it. A page turned into a guard
    /// page within the window is not detected: the read can crash the game or consume the guard. Without the guarded call, the host checks every read with <c>VirtualQuery</c> and copies
    /// directly, so memory freed between the check and the copy can still fault. The default implementation returns
    /// <c>false</c>.</remarks>
    /// <param name="address">The address to read from.</param>
    /// <param name="value">The value read, or <c>default</c> on failure.</param>
    /// <returns><c>true</c> if the value was read; otherwise <c>false</c>.</returns>
    bool TryRead<T>(nint address, out T value) where T : unmanaged
    {
        value = default;
        return false;
    }

    /// <summary>Writes an unmanaged value of type <typeparamref name="T"/> to <paramref name="address"/>.</summary>
    void Write<T>(nint address, T value) where T : unmanaged;

    /// <summary>Reads <paramref name="count"/> raw bytes starting at <paramref name="address"/>.</summary>
    byte[] ReadBytes(nint address, int count);

    /// <summary>Writes raw bytes starting at <paramref name="address"/>.</summary>
    void WriteBytes(nint address, ReadOnlySpan<byte> data);

    /// <summary>
    /// Installs a byte-verified native hook at <paramref name="symbolName"/>, returning a disposable handle
    /// that removes the hook when disposed (or when the owning mod unloads).
    /// </summary>
    /// <param name="symbolName">Canonical symbol name to hook.</param>
    /// <param name="detourTarget">Function pointer to the detour callback.</param>
    /// <param name="originalTrampoline">
    /// Receives the trampoline pointer for calling the original function. It is written before the hook goes live,
    /// so pass the static field your detour reads (<c>out s_original</c>): a game thread can enter the detour before
    /// this method returns. Copying it afterwards (<c>out var t; s_original = t;</c>) is racy: the detour can call a
    /// null or stale original. Prefer the <see cref="HookOriginal"/> overload.
    /// </param>
    /// <param name="hookType">Hook installation strategy.</param>
    IDisposable InstallHook(
        string symbolName,
        nint detourTarget,
        out nint originalTrampoline,
        HookType hookType = HookType.InlineDetour);

    /// <summary>
    /// Installs a native hook at <paramref name="symbolName"/> using an explicit <paramref name="vtableSlotIndex"/> when <paramref name="hookType"/> is <see cref="HookType.VtableSlot"/>.
    /// The same race note as <see cref="InstallHook(string, nint, out nint, HookType)"/> applies to <paramref name="originalTrampoline"/>.
    /// </summary>
    IDisposable InstallHook(
        string symbolName,
        nint detourTarget,
        out nint originalTrampoline,
        HookType hookType,
        uint vtableSlotIndex);

    /// <summary>
    /// Installs a raw detour on a vtable slot by vtable address and <paramref name="slotIndex"/>.
    /// The same race note as <see cref="InstallHook(string, nint, out nint, HookType)"/> applies to <paramref name="originalSlot"/>.
    /// </summary>
    IDisposable InstallVtableHook(
        nint vtableAddress,
        uint slotIndex,
        nint detourTarget,
        out nint originalSlot);

    /// <summary>
    /// Installs a byte-verified native hook at <paramref name="symbolName"/> and publishes the original function into
    /// <paramref name="original"/> before the detour goes live. The detour reads <see cref="HookOriginal.Value"/>.
    /// </summary>
    /// <param name="symbolName">Canonical symbol name to hook.</param>
    /// <param name="detourTarget">Function pointer to the detour callback.</param>
    /// <param name="original">Slot that receives the trampoline (inline) or previous vtable entry. A slot serves one live hook at a time; it can be reused for the same target after that hook is removed.</param>
    /// <param name="hookType">Hook installation strategy.</param>
    IDisposable InstallHook(
        string symbolName,
        nint detourTarget,
        HookOriginal original,
        HookType hookType = HookType.InlineDetour) =>
        InstallHook(symbolName, detourTarget, original, hookType, vtableSlotIndex: 0);

    /// <summary>
    /// Installs a native hook at <paramref name="symbolName"/> (explicit <paramref name="vtableSlotIndex"/> for
    /// <see cref="HookType.VtableSlot"/>) and publishes the original into <paramref name="original"/> before the detour goes live.
    /// </summary>
    IDisposable InstallHook(
        string symbolName,
        nint detourTarget,
        HookOriginal original,
        HookType hookType,
        uint vtableSlotIndex)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original.Bind(() => InstallHook(symbolName, detourTarget, out original.Slot, hookType, vtableSlotIndex));
    }

    /// <summary>
    /// Installs a raw detour on a vtable slot and publishes the previous entry into <paramref name="original"/> before
    /// the detour goes live.
    /// </summary>
    IDisposable InstallVtableHook(
        nint vtableAddress,
        uint slotIndex,
        nint detourTarget,
        HookOriginal original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original.Bind(() => InstallVtableHook(vtableAddress, slotIndex, detourTarget, out original.Slot));
    }

    /// <summary>Installs a shared multi-mod pre/post hook-chain callback on a verified symbol.</summary>
    IDisposable InstallHookChain(
        string symbolName,
        HookPhase phase,
        Action<HookContext> callback,
        int priority = 0);

    /// <summary>Installs a shared multi-mod pre/post hook-chain callback at an explicit address.</summary>
    /// <param name="address">Start of the function (or instruction) to hook.</param>
    /// <param name="expectedBytesHex">
    /// Bytes that must be at <paramref name="address"/>: hex pairs with <c>??</c> wildcards, spaces optional, at least one fixed byte,
    /// e.g. <c>"48 89 5C 24 ?? 57"</c>. <see langword="null"/> or empty skips the check; malformed, all-wildcard or whitespace-only
    /// values throw (<see cref="FormatException"/> or <see cref="ArgumentException"/>) before anything is installed.
    /// </param>
    /// <param name="phase">Whether <paramref name="callback"/> runs before or after the original function.</param>
    /// <param name="callback">The hook-chain callback.</param>
    /// <param name="priority">Ordering among callbacks on the same chain.</param>
    IDisposable InstallHookChain(
        nint address,
        string? expectedBytesHex,
        HookPhase phase,
        Action<HookContext> callback,
        int priority = 0);

    /// <summary>Installs a shared multi-mod pre/post hook-chain callback on a vtable slot.</summary>
    IDisposable InstallVtableHookChain(
        nint vtableAddress,
        uint slotIndex,
        HookPhase phase,
        Action<HookContext> callback,
        int priority = 0);

    /// <summary>
    /// Invokes a native Win64 function at <paramref name="symbolName"/> inside the shim's SEH/C++ exception wall.
    /// </summary>
    /// <param name="symbolName">Canonical symbol name to call.</param>
    /// <param name="args">Positional integer/pointer arguments (up to 8).</param>
    /// <returns>The raw 64-bit return register value.</returns>
    nint Call(string symbolName, params nint[] args);

    /// <summary>
    /// Invokes a native Win64 function at <paramref name="symbolName"/> with up to 8 mixed integer/float arguments inside the SEH/C++ exception wall.
    /// </summary>
    NativeCallResult CallEx(string symbolName, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false);

    /// <summary>
    /// Invokes a native Win64 function at <paramref name="targetAddress"/> with up to 8 mixed integer/float arguments inside the SEH/C++ exception wall.
    /// </summary>
    NativeCallResult CallEx(nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false);

    /// <summary>
    /// Allocates <paramref name="size"/> bytes through Path of Exile's native Win64 game allocator (<c>nm_game_alloc</c>) with its 16-byte prefix header (SDK 1.6.0+),
    /// so the game can later free or resize the block itself. Blocks are not freed automatically when the mod unloads.
    /// </summary>
    /// <param name="size">Payload size in bytes (must be positive and not overflow with <paramref name="alignment"/>).</param>
    /// <param name="alignment">Power-of-two alignment in bytes from 16 to 4096 (default <c>16</c>).</param>
    /// <param name="tag">16-bit allocator tag (default <c>0x0500</c>).</param>
    /// <returns>Allocated payload pointer, or <see cref="nint.Zero"/> on failure.</returns>
    nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = 0x0500) =>
        throw new NotSupportedException("GameAlloc is not supported by this IRawMemory implementation.");

    /// <summary>
    /// Releases a pointer previously allocated via <see cref="GameAlloc"/> (or one the game allocated) (<c>nm_game_free</c>) (SDK 1.6.0+).
    /// Passing a different alignment than the block was allocated with throws instead of freeing. Freeing <see cref="nint.Zero"/> is a no-op.
    /// </summary>
    /// <param name="ptr">Payload pointer returned by <see cref="GameAlloc"/>.</param>
    /// <param name="alignment">Power-of-two alignment from 16 to 4096 matching the original allocation (default <c>16</c>).</param>
    void GameFree(nint ptr, nuint alignment = 16) =>
        throw new NotSupportedException("GameFree is not supported by this IRawMemory implementation.");

    /// <summary>
    /// Installs a byte-verified inline detour at an explicit runtime address (SDK 1.6.0+).
    /// Disposing the returned handle removes the hook (also removed automatically on mod unload).
    /// The same race note as <see cref="InstallHook(string, nint, out nint, HookType)"/> applies to <paramref name="originalTrampoline"/>.
    /// </summary>
    /// <param name="address">Target runtime address.</param>
    /// <param name="expectedBytesHex">
    /// Optional expected prologue hex pattern (hex pairs with <c>??</c> wildcards, spaces optional, at least one fixed byte),
    /// or <see langword="null"/> / empty to skip the byte check.
    /// </param>
    /// <param name="detourTarget">Function pointer to the detour callback.</param>
    /// <param name="originalTrampoline">Receives the trampoline pointer for calling the original function before the detour goes live. Prefer the <see cref="HookOriginal"/> overload.</param>
    IDisposable InstallHookAt(
        nint address,
        string? expectedBytesHex,
        nint detourTarget,
        out nint originalTrampoline)
    {
        originalTrampoline = nint.Zero;
        throw new NotSupportedException("InstallHookAt is not supported by this IRawMemory implementation.");
    }

    /// <summary>
    /// Installs a byte-verified inline detour at an explicit runtime <paramref name="address"/> and publishes the trampoline
    /// into <paramref name="original"/> before the detour goes live (SDK 1.6.0+).
    /// </summary>
    /// <param name="address">Target runtime address.</param>
    /// <param name="expectedBytesHex">Optional expected prologue hex pattern (spaces optional, <c>??</c> wildcards), or <see langword="null"/> / empty to skip the check.</param>
    /// <param name="detourTarget">Function pointer to the detour callback.</param>
    /// <param name="original">Slot that receives the trampoline before the detour goes live.</param>
    IDisposable InstallHookAt(
        nint address,
        string? expectedBytesHex,
        nint detourTarget,
        HookOriginal original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original.Bind(() => InstallHookAt(address, expectedBytesHex, detourTarget, out original.Slot));
    }

    /// <summary>
    /// Installs a raw inline detour at any <paramref name="address"/> after checking the bytes there against
    /// <paramref name="expectedBytesHex"/> (hex pairs, <c>??</c> wildcards), so code outside the Address Library can be hooked.
    /// The same race note as <see cref="InstallHook(string, nint, out nint, HookType)"/> applies to <paramref name="originalTrampoline"/>.
    /// </summary>
    /// <param name="address">Start of the function (or instruction) to detour.</param>
    /// <param name="expectedBytesHex">
    /// Bytes that must be at <paramref name="address"/>: hex pairs with <c>??</c> wildcards, spaces optional, at least one fixed byte,
    /// e.g. <c>"48 89 5C 24 ?? 57"</c>. Null, whitespace-only, malformed or all-wildcard values throw
    /// (<see cref="ArgumentException"/> or <see cref="FormatException"/>) before anything is installed.
    /// </param>
    /// <param name="detourTarget">Function pointer to the detour callback.</param>
    /// <param name="originalTrampoline">Receives the trampoline pointer for calling the original function before the detour goes live. Prefer the <see cref="HookOriginal"/> overload.</param>
    IDisposable InstallHook(
        nint address,
        string expectedBytesHex,
        nint detourTarget,
        out nint originalTrampoline)
    {
        originalTrampoline = nint.Zero;
        throw new NotSupportedException("InstallHook(nint, ...) is not supported by this IRawMemory implementation.");
    }

    /// <summary>
    /// Installs a raw inline detour at any <paramref name="address"/> after checking <paramref name="expectedBytesHex"/>
    /// and publishes the trampoline into <paramref name="original"/> before the detour goes live.
    /// </summary>
    /// <param name="address">Start of the function (or instruction) to detour.</param>
    /// <param name="expectedBytesHex">
    /// Bytes that must be at <paramref name="address"/>: hex pairs with <c>??</c> wildcards, spaces optional, at least one fixed byte,
    /// e.g. <c>"48 89 5C 24 ?? 57"</c>. Null, whitespace-only, malformed or all-wildcard values throw
    /// (<see cref="ArgumentException"/> or <see cref="FormatException"/>) before anything is installed.
    /// </param>
    /// <param name="detourTarget">Function pointer to the detour callback.</param>
    /// <param name="original">Slot that receives the trampoline before the detour goes live.</param>
    IDisposable InstallHook(
        nint address,
        string expectedBytesHex,
        nint detourTarget,
        HookOriginal original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original.Bind(() => InstallHook(address, expectedBytesHex, detourTarget, out original.Slot));
    }

    /// <summary>
    /// Finds byte <paramref name="pattern"/> (hex pairs, <c>??</c> wildcards, spaces optional) in the game executable's code sections.
    /// Code under an installed inline hook (from any mod) is matched as it was before the hook patched it.
    /// Each section is scanned separately, so a match spanning two sections is not found.
    /// </summary>
    /// <param name="pattern">The pattern, e.g. <c>"48 8B 05 ?? ?? ?? ?? 48 85 C0"</c>.</param>
    /// <param name="maxResults">Stop after this many matches.</param>
    /// <returns>Matching addresses in ascending order.</returns>
    IReadOnlyList<nint> FindPattern(string pattern, int maxResults = 16) =>
        throw new NotSupportedException("FindPattern is not supported by this IRawMemory implementation.");

    /// <summary>
    /// Declares a mod-owned symbol at executable-relative <paramref name="rva"/> after checking its bytes, so it can be used by name with
    /// <see cref="GetAddress"/>, <c>InstallHook</c>, <c>InstallHookChain</c>, <see cref="Call"/> and <c>CallEx</c> like an Address Library symbol.
    /// Declared symbols are private to the declaring mod and cannot shadow Address Library names.
    /// </summary>
    /// <param name="name">Symbol name, unique within the mod.</param>
    /// <param name="rva">Offset from the executable's image base; the checked bytes must lie in a code section.</param>
    /// <param name="expectedBytesHex">Bytes that must be at the address (hex pairs, <c>??</c> wildcards).</param>
    /// <returns>The resolved runtime address.</returns>
    nint DeclareSymbol(string name, ulong rva, string expectedBytesHex) =>
        throw new NotSupportedException("DeclareSymbol is not supported by this IRawMemory implementation.");

    /// <summary>
    /// Declares a mod-owned symbol found by a byte <paramref name="pattern"/> that must match exactly once in the executable's code;
    /// the symbol is the match plus <paramref name="offset"/>. Survives client builds that move code without changing it.
    /// </summary>
    /// <param name="name">Symbol name, unique within the mod.</param>
    /// <param name="pattern">Byte pattern (hex pairs, <c>??</c> wildcards).</param>
    /// <param name="offset">Bytes from the start of the match to the symbol, which must lie inside a code section.</param>
    /// <returns>The resolved runtime address.</returns>
    nint DeclareSymbolByPattern(string name, string pattern, int offset = 0) =>
        throw new NotSupportedException("DeclareSymbolByPattern is not supported by this IRawMemory implementation.");
}
