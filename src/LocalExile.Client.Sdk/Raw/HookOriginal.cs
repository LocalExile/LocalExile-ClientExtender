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
/// removed. Disposing it while its hook is still installed is safe: the slot is freed once that hook is removed.
/// </para>
/// </remarks>
public sealed unsafe class HookOriginal : IDisposable
{
    private readonly Lock _gate = new();
    private nint _slot;
    private bool _bound;
    private bool _disposeRequested;

    /// <summary>Allocates a zeroed, pointer-aligned native slot.</summary>
    public HookOriginal()
    {
        nint* slot = (nint*)NativeMemory.AlignedAlloc((nuint)sizeof(nint), (nuint)sizeof(nint));
        *slot = 0;
        _slot = (nint)slot;
    }

    /// <summary>
    /// The original-function pointer (acquire read), or <c>0</c> before a successful install or once the slot is freed.
    /// Read it on every detour call rather than caching it.
    /// </summary>
    public nint Value
    {
        get
        {
            nint slot = Volatile.Read(ref _slot);
            return slot == 0 ? 0 : Volatile.Read(ref *(nint*)slot);
        }
    }

    /// <summary>
    /// Native address of the slot (a <c>void**</c>), for detours that read it through an unmanaged pointer.
    /// Valid until the slot is freed; <c>0</c> afterwards.
    /// </summary>
    public nint SlotAddress => Volatile.Read(ref _slot);

    /// <summary>
    /// Whether the native slot has been freed. A <see cref="Dispose"/> while a hook is installed only takes effect
    /// once that hook is removed, so this stays <c>false</c> until then.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _slot) == 0;

    /// <summary>The slot as a writable reference: hook installs hand this storage itself to the native shim.</summary>
    internal ref nint Slot
    {
        get
        {
            nint slot = Volatile.Read(ref _slot);
            ObjectDisposedException.ThrowIf(slot == 0, this);
            return ref *(nint*)slot;
        }
    }

    /// <summary>
    /// Runs <paramref name="install"/> with this slot reserved for the resulting hook. The returned handle removes the
    /// hook and then releases the slot. Throws if the slot already serves a live hook or has been disposed.
    /// </summary>
    internal IDisposable Bind(Func<IDisposable> install)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            if (_bound)
            {
                throw new InvalidOperationException(
                    "This HookOriginal already holds the original of an installed hook; use one HookOriginal per live hook.");
            }

            _bound = true;
        }

        IDisposable hook;
        try
        {
            hook = install();
        }
        catch
        {
            Unbind();
            throw;
        }

        return new Binding(this, hook);
    }

    private void Unbind()
    {
        lock (_gate)
        {
            _bound = false;
            if (_disposeRequested)
            {
                Free();
            }
        }
    }

    /// <summary>
    /// Frees the native slot. If a hook installed with this slot is still live, the free is deferred until that hook is
    /// removed, so its detour never reads freed memory. Repeated calls do nothing.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposeRequested = true;
            if (!_bound)
            {
                Free();
            }
        }
    }

    private void Free()
    {
        nint slot = Interlocked.Exchange(ref _slot, 0);
        if (slot != 0)
        {
            NativeMemory.AlignedFree((void*)slot);
        }
    }

    private sealed class Binding(HookOriginal owner, IDisposable hook) : IDisposable
    {
        private int _released;

        // The hook is removed first; the slot is released only once that succeeded, so a hook that failed to come off
        // keeps a valid original.
        public void Dispose()
        {
            hook.Dispose();
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Unbind();
            }
        }
    }
}
