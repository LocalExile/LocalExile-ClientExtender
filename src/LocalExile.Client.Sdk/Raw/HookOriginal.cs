using System.Runtime.InteropServices;

namespace LocalExile.Client.Sdk.Raw;

/// <summary>
/// Stable native storage for a raw hook's original-function pointer (inline trampoline or previous vtable entry).
/// </summary>
/// <remarks>
/// <para>
/// Pass it to <see cref="IRawMemory.InstallHook(string, nint, HookOriginal, HookType)"/>,
/// <see cref="IRawMemory.InstallHook(nint, string, nint, HookOriginal)"/>,
/// <see cref="IRawMemory.InstallHookAt(nint, string?, nint, HookOriginal)"/>, or
/// <see cref="IRawMemory.InstallVtableHook(nint, uint, nint, HookOriginal)"/>. The shim writes the original into this
/// slot <em>before</em> the detour goes live, so a game thread that enters the detour while the install call is still
/// running already reads a valid pointer from <see cref="Value"/>. The <c>out nint</c> overloads only give that
/// guarantee when the <c>out</c> argument is the very field the detour reads; copying it afterwards
/// (<c>out var t; s_orig = t;</c>) leaves a window in which the detour calls a null or stale original.
/// </para>
/// <para>
/// Create it once before installing (typically a <c>static readonly</c> field) and use one instance per live hook.
/// Reuse an instance only to hook the same target again: a detour of the old hook that runs late would otherwise read
/// the new target's original.
/// </para>
/// <para>
/// The native slot itself is never freed or cleared, so reading <see cref="Value"/> is always safe: after removal or
/// <see cref="Dispose"/> it keeps returning the last original. Each instance therefore costs one pointer-sized native
/// allocation for the life of the process; do not create them per call. The pointer it holds is the shim's per-hook
/// stub, which stays callable while the hook is installed and for at least the shim's retire grace period (50 ms)
/// after the hook is removed; after that the shim may free it. A detour entered just before the removal must
/// therefore call the original within that period: do not block or wait in a detour before calling the original.
/// (A thread preempted for longer than the grace period at that exact moment is not covered; the same retire policy
/// applies to every hook the shim removes.)
/// </para>
/// </remarks>
public sealed unsafe class HookOriginal : IDisposable
{
    private readonly Lock _gate = new();

    // Intentionally never freed (see remarks): a late-running detour may read it after its hook is removed.
    private readonly nint _slot;
    private bool _bound;
    private volatile bool _disposed;

    /// <summary>Allocates a zeroed, pointer-aligned native slot.</summary>
    public HookOriginal()
    {
        nint* slot = (nint*)NativeMemory.AlignedAlloc((nuint)sizeof(nint), (nuint)sizeof(nint));
        *slot = 0;
        _slot = (nint)slot;
    }

    /// <summary>
    /// The original-function pointer (acquire read), or <c>0</c> before the first successful install. It is never
    /// reset: after the hook is removed or the slot disposed it still returns the last original.
    /// Read it on every detour call rather than caching it.
    /// </summary>
    public nint Value => Volatile.Read(ref *(nint*)_slot);

    /// <summary>
    /// Native address of the slot (a <c>void**</c>), for detours that read it through an unmanaged pointer.
    /// Valid for the life of the process.
    /// </summary>
    public nint SlotAddress => _slot;

    /// <summary>Whether <see cref="Dispose"/> was called. A disposed slot accepts no new installs.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>The slot as a writable reference: hook installs hand this storage itself to the native shim.</summary>
    internal ref nint Slot => ref *(nint*)_slot;

    /// <summary>
    /// Runs <paramref name="install"/> with this slot reserved for the resulting hook. The returned handle removes the
    /// hook and then releases the reservation. Throws if the slot already serves a live hook or has been disposed.
    /// </summary>
    internal IDisposable Bind(Func<IDisposable> install)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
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
        }
    }

    /// <summary>
    /// Retires the slot: no further installs are accepted. The native memory is not freed and <see cref="Value"/> keeps
    /// its last original, so a detour still running reads a valid slot (see the remarks for how long the original it
    /// points to stays callable after removal). It does not remove a hook installed with this slot. Repeated calls do
    /// nothing.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private sealed class Binding(HookOriginal owner, IDisposable hook) : IDisposable
    {
        private int _released;

        // The hook is removed first; the reservation is released only once that succeeded, so a hook that failed to
        // come off cannot have its original overwritten by a new install.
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
