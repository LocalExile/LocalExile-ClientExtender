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
    private bool _loading;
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

        return TryGetOrLoadHandle(out _);
    }

    /// <summary>Pushes the Chinese font for one host UI scope; the caller must PopFont when this returns true.</summary>
    internal bool Push(IOverlayDraw ui)
    {
        ArgumentNullException.ThrowIfNull(ui);
        if (!LeceText.IsZh)
        {
            return false;
        }

        if (!TryGetOrLoadHandle(out OverlayFontHandle handle))
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || !_handle.IsValid || _handle != handle)
            {
                return false;
            }

            ui.PushFont(handle, FontSizePixels);
            return true;
        }
    }

    private bool TryGetOrLoadHandle(out OverlayFontHandle handle)
    {
        long now;
        lock (_gate)
        {
            if (_disposed)
            {
                handle = default;
                return false;
            }

            if (_handle.IsValid)
            {
                handle = _handle;
                return true;
            }

            if (_loading)
            {
                handle = default;
                return false;
            }

            now = _getTick();
            if (now < _nextRetryAtTick)
            {
                handle = default;
                return false;
            }

            _loading = true;
            _loadAttempts++;
        }

        OverlayFontHandle loaded = default;
        Exception? loadError = null;
        try
        {
            loaded = _load(FontVirtualPath, FontSizePixels, OverlayFontGlyphRange.ChineseSimplified);
        }
        catch (Exception e)
        {
            loadError = e;
        }

        now = _getTick();

        bool destroyOrphan = false;
        string? logLevel = null;
        string? logMessage = null;
        bool success = false;
        lock (_gate)
        {
            _loading = false;
            if (_disposed)
            {
                destroyOrphan = loaded.IsValid;
                handle = default;
            }
            else if (loadError is not null)
            {
                BackoffAfterFailureLocked(now, "WARN",
                    $"MCM Chinese font unavailable; keeping the stock font and retrying later: {loadError.Message}",
                    out logLevel, out logMessage);
                handle = default;
            }
            else if (loaded.IsValid)
            {
                _handle = loaded;
                _failureLogged = false;
                logLevel = "INFO";
                logMessage = "MCM Chinese font loaded (queued for atlas commit; ChineseSimplified glyph range).";
                handle = loaded;
                success = true;
            }
            else
            {
                BackoffAfterFailureLocked(now, "INFO",
                    "MCM Chinese font is not available; keeping the stock font and retrying later.",
                    out logLevel, out logMessage);
                handle = default;
            }
        }

        if (destroyOrphan)
        {
            try { _destroy(loaded); }
            catch { }
            return false;
        }

        if (logLevel is not null && logMessage is not null)
        {
            _log?.Invoke(logLevel, "mcm", logMessage);
        }

        return success;
    }

    private void BackoffAfterFailureLocked(long now, string level, string message, out string? logLevel, out string? logMessage)
    {
        _nextRetryAtTick = now + RetryIntervalMs;
        if (_failureLogged)
        {
            logLevel = null;
            logMessage = null;
            return;
        }

        _failureLogged = true;
        logLevel = level;
        logMessage = message;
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
