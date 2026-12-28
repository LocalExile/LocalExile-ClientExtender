using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Owns the optional Simplified Chinese font used by host-rendered Dear ImGui UI.
/// Loading is lazy (only when Chinese text is actually drawn), serialized with disposal, and
/// retried at most once per <see cref="RetryIntervalMs"/> when the game font is unavailable.
/// </summary>
internal sealed class LeceCjkFont : IDisposable
{
    internal const string FontVirtualPath = "Art/2DArt/Fonts/hkyt.ttf";
    internal const float FontSizePixels = 13f;
    internal const long RetryIntervalMs = 5_000;

    private readonly Func<string, float, OverlayFontGlyphRange, OverlayFontHandle> _load;
    private readonly Action<OverlayFontHandle> _destroy;
    private readonly Action<string, string, string>? _log;
    private readonly Func<long> _getTick;
    private readonly Lock _gate = new();

    private OverlayFontHandle _handle;
    private bool _disposed;
    private bool _failureLogged;
    private long _nextRetryAtTick;
    private int _loadAttempts;

    internal LeceCjkFont(OverlayService overlay, Action<string, string, string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        _load = (path, sizePixels, glyphRange) => overlay.LoadFontFromFile(path, sizePixels, glyphRange);
        _destroy = overlay.DestroyFont;
        _log = log;
        _getTick = static () => Environment.TickCount64;
    }

    internal LeceCjkFont(
        Func<string, float, OverlayFontGlyphRange, OverlayFontHandle> load,
        Action<OverlayFontHandle> destroy,
        Action<string, string, string>? log = null,
        Func<long>? tickProvider = null)
    {
        _load = load ?? throw new ArgumentNullException(nameof(load));
        _destroy = destroy ?? throw new ArgumentNullException(nameof(destroy));
        _log = log;
        _getTick = tickProvider ?? (static () => Environment.TickCount64);
    }

    internal int LoadAttempts
    {
        get { lock (_gate) { return _loadAttempts; } }
    }

    internal bool HasFont
    {
        get { lock (_gate) { return _handle.IsValid; } }
    }

    /// <summary>Loads the font when Chinese is active and a retry is due. Returns whether a valid font is available.</summary>
    internal bool EnsureFont()
    {
        if (!LeceText.IsZh)
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            return EnsureFontLocked();
        }
    }

    /// <summary>Pushes the Chinese font for one host UI scope; the caller must PopFont when this returns true.</summary>
    internal bool Push(IOverlayDraw ui)
    {
        ArgumentNullException.ThrowIfNull(ui);
        if (!LeceText.IsZh)
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || !EnsureFontLocked())
            {
                return false;
            }

            ui.PushFont(_handle, FontSizePixels);
            return true;
        }
    }

    private bool EnsureFontLocked()
    {
        if (_handle.IsValid)
        {
            return true;
        }

        long now = _getTick();
        if (now < _nextRetryAtTick)
        {
            return false;
        }

        _loadAttempts++;
        try
        {
            OverlayFontHandle loaded = _load(FontVirtualPath, FontSizePixels, OverlayFontGlyphRange.ChineseSimplified);
            if (loaded.IsValid)
            {
                _handle = loaded;
                _failureLogged = false;
                _log?.Invoke("INFO", "mcm", "MCM Chinese font loaded (ChineseSimplified glyph range).");
                return true;
            }

            BackoffAfterFailure(now, "INFO", "MCM Chinese font is not available; keeping the stock font and retrying later.");
            return false;
        }
        catch (Exception e)
        {
            BackoffAfterFailure(now, "WARN", $"MCM Chinese font unavailable; keeping the stock font and retrying later: {e.Message}");
            return false;
        }
    }

    private void BackoffAfterFailure(long now, string level, string message)
    {
        _nextRetryAtTick = now + RetryIntervalMs;
        if (_failureLogged)
        {
            return;
        }

        _failureLogged = true;
        _log?.Invoke(level, "mcm", message);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        OverlayFontHandle handle;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handle = _handle;
            _handle = default;
        }

        if (!handle.IsValid)
        {
            return;
        }

        try
        {
            _destroy(handle);
        }
        catch
        {
        }
    }
}
