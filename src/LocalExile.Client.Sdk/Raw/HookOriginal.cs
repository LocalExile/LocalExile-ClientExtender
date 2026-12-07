using System.Runtime.InteropServices;

namespace LocalExile.Client.Sdk.Raw;

/// <summary>
/// Stable native storage for a raw hook's original-function pointer (inline trampoline or previous vtable entry).
/// </summary>
/// <remarks>
/// <para>
/// Pass it to <see cref="IRawMemory.InstallHook(string, nint, HookOriginal, HookType)"/> or
/// <see cref="IRawMemory.InstallVtableHook(nint, uint, nint, HookOriginal)"/>. The shim writes the original into this
/// slot <em>before</em> the detour goes live, so a game thread that enters the detour while the install call is still
/// running already reads a valid pointer from <see cref="Value"/>. The <c>out nint</c> overloads only give that
/// guarantee when the <c>out</c> argument is the very field the detour reads; copying it afterwards
/// (<c>out var t; s_orig = t;</c>) leaves a window in which the detour calls a null or stale original.
/// </para>
/// <para>
/// Create it before installing (typically a <c>static readonly</c> field) and use one instance per live hook.
/// Hooks installed through a mod's <see cref="IRawMemory"/> free the slot when the mod unloads, after its hooks are
/// removed. Call <see cref="Dispose"/> yourself only after every hook using it has been removed.
/// </para>
/// </remarks>
public sealed unsafe class HookOriginal : IDisposable
{
    private nint _slot;

    /// <summary>Allocates a zeroed, pointer-aligned native slot.</summary>
    public HookOriginal()
    {
        nint* slot = (nint*)NativeMemory.AlignedAlloc((nuint)sizeof(nint), (nuint)sizeof(nint));
        *slot = 0;
        _slot = (nint)slot;
    }

    /// <summary>
    /// The original-function pointer (acquire read), or <c>0</c> before a successful install or after <see cref="Dispose"/>.
    /// Read it on every detour call rather than caching it.
    /// </summary>
    public nint Value
    {
        get
        {
            nint slot = _slot;
            return slot == 0 ? 0 : Volatile.Read(ref *(nint*)slot);
        }
    }

    /// <summary>
    /// Native address of the slot (a <c>void**</c>), for detours that read it through an unmanaged pointer.
    /// Valid until <see cref="Dispose"/>; <c>0</c> afterwards.
    /// </summary>
    public nint SlotAddress => _slot;

    /// <summary>Whether the native slot has been freed.</summary>
    public bool IsDisposed => _slot == 0;

    /// <summary>The slot as a writable reference: hook installs hand this storage itself to the native shim.</summary>
    internal ref nint Slot
    {
        get
        {
            nint slot = _slot;
            ObjectDisposedException.ThrowIf(slot == 0, this);
            return ref *(nint*)slot;
        }
    }

    /// <summary>Frees the native slot. Only call this once no installed hook uses it; repeated calls do nothing.</summary>
    public void Dispose()
    {
        nint slot = Interlocked.Exchange(ref _slot, 0);
        if (slot != 0)
        {
            NativeMemory.AlignedFree((void*)slot);
        }
    }
}
