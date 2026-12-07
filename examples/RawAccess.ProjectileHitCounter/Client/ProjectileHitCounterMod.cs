using System.Runtime.InteropServices;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;

namespace RawAccess.ProjectileHitCounter.Client;

/// <summary>
/// Example 3: FindPattern + InstallHook(address, ..., HookOriginal) raw detour + GameAlloc/GameFree.
/// Detours ActionProjectile::CollideWith with an unmanaged C# function that calls the original
/// through a <see cref="HookOriginal"/> trampoline slot and counts calls and collisions in a block
/// from the game's allocator. Alt+P shows the counts.
/// </summary>
public sealed unsafe class ProjectileHitCounterMod : IClientMod
{
    // Prologue of ActionProjectile::CollideWith (RVA 0x1BAA5C0 in 3.29.3d), unique in the executable's code.
    private const string CollideWithPattern = "40 55 53 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 58 FF FF FF 48 81 EC A8 01 00 00 4C 8B F2 48";

    // char __fastcall ActionProjectile::CollideWith(void* projectile, void* target)
    private static readonly HookOriginal s_original = new();
    private static long* s_counts; // [0] calls, [1] calls that returned true

    private IClientContext? _context;
    private IDisposable? _hook;

    public void Load(IClientContext context)
    {
        _context = context;
        IRawMemory raw = context.Raw;
        IReadOnlyList<nint> found = raw.FindPattern(CollideWithPattern, maxResults: 2);
        if (found.Count != 1)
        {
            context.Logger.Warn($"CollideWith pattern matched {found.Count} time(s); the counter is off for this build.");
            return;
        }

        s_counts = (long*)raw.GameAlloc(16);
        s_counts[0] = s_counts[1] = 0;
        try
        {
            // HookOriginal publishes the trampoline into its native slot before the detour goes live,
            // so a thread entering Detour before InstallHook returns already reads a valid pointer.
            _hook = raw.InstallHook(found[0], CollideWithPattern, (nint)(delegate* unmanaged<nint, nint, byte>)&Detour, s_original);
            context.TrackDisposable(context.Game.Input.Keybinds.Register(
                "projectilehitcounter.show", "Show projectile collisions", KeyChord.FromKey('P', KeyModifiers.Alt), Show));
        }
        catch
        {
            Unload(); // the loader does not call Unload when Load throws, so free the block here
            throw;
        }
    }

    public void Unload()
    {
        // Remove the detour before freeing the block it writes to.
        _hook?.Dispose();
        _hook = null;
        if (s_counts != null && _context is not null)
        {
            _context.Raw.GameFree((nint)s_counts);
            s_counts = null;
        }
    }

    [UnmanagedCallersOnly]
    private static byte Detour(nint projectile, nint target)
    {
        // Read HookOriginal.Value on every call (acquire read) so a thread entering Detour at once sees the trampoline.
        var original = (delegate* unmanaged<nint, nint, byte>)s_original.Value;
        if (original == null) return 0;
        byte result = original(projectile, target);
        long* counts = s_counts;
        if (counts != null)
        {
            // Defensive: one thread needs no Interlocked, but it stays correct if the game ever calls from another.
            Interlocked.Increment(ref counts[0]);
            if (result != 0) Interlocked.Increment(ref counts[1]);
        }

        return result;
    }

    private void Show()
    {
        long calls = s_counts == null ? 0 : Interlocked.Read(ref s_counts[0]);
        long hits = s_counts == null ? 0 : Interlocked.Read(ref s_counts[1]);
        Report("Projectile collisions", $"{calls:N0} checks, {hits:N0} returned true");
    }

    private void Report(string title, string message)
    {
        _context!.Game.Toasts.Show(title, message);
        _context.Logger.Info($"{title}: {message}");
    }
}
