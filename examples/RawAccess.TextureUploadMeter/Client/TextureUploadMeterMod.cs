using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;

namespace RawAccess.TextureUploadMeter.Client;

/// <summary>
/// Example 1: DeclareSymbol by RVA + InstallHookChain.
/// Names TextureD3D12::Upload (not in the Address Library) from its RVA, checks its first bytes,
/// then counts calls with a Pre hook chain. Alt+T shows uploads in the last second and in total.
/// </summary>
public sealed class TextureUploadMeterMod : IClientMod
{
    // TextureD3D12::Upload in 3.29.3d (named from its "GetRequiredIntermediateSize Failed" string).
    private const ulong UploadRva = 0xF3B430;
    private const string UploadBytes = "44 89 4C 24 20 44 89 44 24 18 48 89 54 24 10";

    private long _total;
    private long _lastSecond;
    private long _atSecondStart;
    private float _clock;
    private IClientContext? _context;

    public void Load(IClientContext context)
    {
        _context = context;
        // Throws if the bytes differ, which fails the load on purpose: a fixed RVA is only right for the build it came from.
        context.Raw.DeclareSymbol("textureuploadmeter.upload", UploadRva, UploadBytes);
        // The callback can run on the render thread: only count here. The loader removes the hook on unload.
        context.Raw.InstallHookChain("textureuploadmeter.upload", HookPhase.Pre, _ => Interlocked.Increment(ref _total));
        context.TrackDisposable(context.Game.Input.Keybinds.Register(
            "textureuploadmeter.show", "Show texture uploads", KeyChord.FromKey('T', KeyModifiers.Alt), Show));
        context.Game.Frame += OnFrame;
    }

    public void Unload()
    {
        if (_context is not null) _context.Game.Frame -= OnFrame;
    }

    private void OnFrame(float dt)
    {
        _clock += dt;
        if (_clock < 1) return;
        _clock = 0;
        long now = Interlocked.Read(ref _total);
        _lastSecond = now - _atSecondStart;
        _atSecondStart = now;
    }

    private void Show() =>
        Report("Texture uploads", $"{_lastSecond:N0} in the last second, {Interlocked.Read(ref _total):N0} since load");

    private void Report(string title, string message)
    {
        _context!.Game.Toasts.Show(title, message);
        _context.Logger.Info($"{title}: {message}");
    }
}
