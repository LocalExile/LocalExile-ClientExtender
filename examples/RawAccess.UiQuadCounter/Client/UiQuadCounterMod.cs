using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;

namespace RawAccess.UiQuadCounter.Client;

/// <summary>
/// Example 2: FindPattern + DeclareSymbolByPattern + InstallHookChain.
/// Finds the 2D textured-quad draw function by its prologue bytes instead of a fixed RVA,
/// so the lookup survives the function moving within a build family as long as its code stays the same
/// (supportedBuilds still pins 3.29.3d; a new build has to be tested and added there).
/// Alt+Q shows quads drawn in the last frame and the peak since load.
/// </summary>
public sealed class UiQuadCounterMod : IClientMod
{
    // Prologue of the 2D textured-quad draw (RVA 0x18504B0 in 3.29.3d); unique in the executable's code.
    private const string DrawQuadPattern = "48 8B C4 48 89 58 08 48 89 70 10 48 89 78 18 4C 89 60 20 55 41 56 41 57 48 8D A8 38";

    private long _thisFrame;
    private long _lastFrame;
    private long _peak;
    private IClientContext? _context;

    public void Load(IClientContext context)
    {
        _context = context;
        IRawMemory raw = context.Raw;
        // Check first so a missing or ambiguous pattern turns the counter off; DeclareSymbolByPattern would throw.
        int hits = raw.FindPattern(DrawQuadPattern, maxResults: 2).Count;
        if (hits != 1)
        {
            context.Logger.Warn($"Quad draw pattern matched {hits} time(s); the counter is off for this build.");
            return;
        }
        raw.DeclareSymbolByPattern("uiquadcounter.draw_quad", DrawQuadPattern);
        raw.InstallHookChain("uiquadcounter.draw_quad", HookPhase.Pre, _ => Interlocked.Increment(ref _thisFrame)); // removed by the loader on unload
        context.TrackDisposable(context.Game.Input.Keybinds.Register(
            "uiquadcounter.show", "Show 2D quad count", KeyChord.FromKey('Q', KeyModifiers.Alt), Show));
        context.Game.Frame += OnFrame;
    }

    public void Unload()
    {
        if (_context is not null) _context.Game.Frame -= OnFrame;
    }

    private void OnFrame(float dt)
    {
        _lastFrame = Interlocked.Exchange(ref _thisFrame, 0);
        if (_lastFrame > _peak) _peak = _lastFrame;
    }

    private void Show() =>
        Report("2D quads", $"{_lastFrame:N0} last frame, peak {_peak:N0}");

    private void Report(string title, string message)
    {
        _context!.Game.Toasts.Show(title, message);
        _context.Logger.Info($"{title}: {message}");
    }
}
