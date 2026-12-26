using System.Globalization;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Immutable diagnostic record for a local client-side startup chat banner emitted by <see cref="StartupChatBannerService"/>.
/// </summary>
/// <param name="Text">Formatted local chat line written to PoE's chat box.</param>
/// <param name="Sender">Optional chat sender prefix (<c>null</c> or empty for system/local line).</param>
/// <param name="ColorArgb">Packed ARGB text color (<c>0xAARRGGBB</c>).</param>
/// <param name="AreaId">World area identifier where the greeting was emitted.</param>
/// <param name="EmittedAtUtc">UTC timestamp when the greeting was delivered.</param>
public sealed record StartupChatBannerRecord(
    string Text,
    string? Sender,
    uint ColorArgb,
    string AreaId,
    DateTimeOffset EmittedAtUtc);

/// <summary>
/// Event payload raised when <see cref="StartupChatBannerService"/> emits a local startup chat banner.
/// </summary>
/// <param name="Text">Formatted local chat line.</param>
/// <param name="Sender">Optional chat sender prefix.</param>
/// <param name="ColorArgb">Packed ARGB text color.</param>
/// <param name="AreaId">World area identifier where the greeting was emitted.</param>
/// <param name="LoadedModCount">Active non-disabled loaded client mod count reported in the banner.</param>
public sealed record StartupChatBannerEventArgs(
    string Text,
    string? Sender,
    uint ColorArgb,
    string AreaId,
    int LoadedModCount);

/// <summary>
/// Emits a strictly local client-side startup greeting into Path of Exile's in-game chat box
/// once per connection session upon first world entry (<see cref="IGameLifecycle.AreaEntered"/>),
/// resetting cleanly on <see cref="IGameLifecycle.Disconnected"/> and never sending <c>C→S 0x15</c> traffic.
/// </summary>
public sealed class StartupChatBannerService : IDisposable
{
    /// <summary>Environment variable controlling default banner enablement (<c>0</c>/<c>false</c>/<c>off</c> disables).</summary>
    public const string EnvVarName = "LECE_STARTUP_CHAT_BANNER";

    /// <summary>Default PoE-gold ARGB text color (<c>0xFFDAB268</c>) for local LECE notices.</summary>
    public const uint DefaultBannerColorArgb = 0xFFDAB268u;

    /// <summary>Default maximum game-thread frames to wait for PoE's <c>ChatBox</c> control after <c>AreaEntered</c>.</summary>
    public const int DefaultMaxRetryFrames = 300;

    private const int MaxHistoryEntries = 32;

    private readonly IGameLifecycle _lifecycle;
    private readonly Func<int> _activeModCountProvider;
    private readonly Func<string, string?, uint, bool> _localChatEmitter;
    private readonly Action<string, string, string>? _log;
    private readonly string? _versionOverride;
    private readonly int _maxRetryFrames;
    private readonly bool _hasExplicitEnableOverride;
    private readonly Lock _gate = new();
    private readonly Queue<StartupChatBannerRecord> _history = new(MaxHistoryEntries);

    private bool _enabled;
    private uint _colorArgb;
    private string? _sender;
    private bool _emittedThisSession;
    private bool _pendingEmit;
    private string _pendingAreaId = string.Empty;
    private int _retryFramesRemaining;
    private int _emitCount;
    private string? _lastBannerText;
    private bool _disposed;

    /// <summary>
    /// Creates a new <see cref="StartupChatBannerService"/> bound to explicit lifecycle, mod-count, and local-chat delegates.
    /// </summary>
    /// <param name="lifecycle">Client lifecycle source providing <see cref="IGameLifecycle.AreaEntered"/> and <see cref="IGameLifecycle.Disconnected"/>.</param>
    /// <param name="activeModCountProvider">Provider returning the current count of active (non-disabled) loaded client mods.</param>
    /// <param name="localChatEmitter">
    /// Local client-side chat display sink <c>(text, sender, argbColor) =&gt; delivered</c>.
    /// Must NEVER send <c>C→S 0x15</c> network packets. Returning <c>false</c> defers delivery to <see cref="Tick"/> until the chat box is ready.
    /// </param>
    /// <param name="log">Optional structured host log sink.</param>
    /// <param name="enabled">Optional explicit enablement override; when <c>null</c>, reads <see cref="EnvVarName"/> (default <c>true</c>).</param>
    /// <param name="versionOverride">Optional explicit version string override; defaults to <see cref="SdkVersion.Current"/>.</param>
    /// <param name="colorArgb">Packed ARGB color for the local chat message.</param>
    /// <param name="sender">Optional sender name (<c>null</c> or empty for a clean system-style local notice).</param>
    /// <param name="maxRetryFrames">Maximum frames to retry via <see cref="Tick"/> when the chat box is not ready on the first area-entry frame.</param>
    public StartupChatBannerService(
        IGameLifecycle lifecycle,
        Func<int> activeModCountProvider,
        Func<string, string?, uint, bool> localChatEmitter,
        Action<string, string, string>? log = null,
        bool? enabled = null,
        string? versionOverride = null,
        uint colorArgb = DefaultBannerColorArgb,
        string? sender = null,
        int maxRetryFrames = DefaultMaxRetryFrames)
    {
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _activeModCountProvider = activeModCountProvider ?? throw new ArgumentNullException(nameof(activeModCountProvider));
        _localChatEmitter = localChatEmitter ?? throw new ArgumentNullException(nameof(localChatEmitter));
        _log = log;
        _hasExplicitEnableOverride = enabled.HasValue || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVarName));
        _enabled = enabled ?? IsEnabledByEnvironment();
        _versionOverride = string.IsNullOrWhiteSpace(versionOverride) ? null : versionOverride.Trim();
        _colorArgb = colorArgb;
        _sender = sender;
        _maxRetryFrames = Math.Max(0, maxRetryFrames);

        _lifecycle.AreaEntered += OnAreaEntered;
        _lifecycle.AreaLeft += OnAreaLeft;
        _lifecycle.Disconnected += OnDisconnected;
    }

    /// <summary>
    /// Convenience constructor attaching to a <see cref="ClientHostRuntime"/> with an optional local-chat emitter delegate.
    /// </summary>
    /// <param name="runtime">Active managed client host runtime.</param>
    /// <param name="localChatEmitter">
    /// Local chat sink <c>(text, sender, argbColor) =&gt; delivered</c>.
    /// When <c>null</c>, falls back to host logging only (never sending <c>C→S 0x15</c>).
    /// </param>
    /// <param name="enabled">Optional explicit enablement override; when <c>null</c>, reads <see cref="EnvVarName"/>.</param>
    /// <param name="versionOverride">Optional explicit version override; defaults to <see cref="SdkVersion.Current"/>.</param>
    /// <param name="colorArgb">Packed ARGB color for the local chat message.</param>
    /// <param name="sender">Optional sender prefix.</param>
    public StartupChatBannerService(
        ClientHostRuntime runtime,
        Func<string, string?, uint, bool>? localChatEmitter = null,
        bool? enabled = null,
        string? versionOverride = null,
        uint colorArgb = DefaultBannerColorArgb,
        string? sender = null)
        : this(
            (runtime ?? throw new ArgumentNullException(nameof(runtime))).Lifecycle,
            () => runtime.Loader.LoadedMods.Count(static m => !m.IsDisabled),
            localChatEmitter ?? ((text, _, _) =>
            {
                runtime.Log("INFO", "banner", $"[local-chat-fallback] {text}");
                return true;
            }),
            runtime.Log,
            enabled,
            versionOverride,
            colorArgb,
            sender)
    {
    }

    /// <summary>Gets whether startup enablement was explicitly overridden by constructor option or <see cref="EnvVarName"/>.</summary>
    public bool HasExplicitEnableOverride => _hasExplicitEnableOverride;

    /// <summary>Gets or sets whether the world-entry startup chat banner is enabled.</summary>
    public bool Enabled
    {
        get { lock (_gate) { return _enabled; } }
        set
        {
            lock (_gate)
            {
                _enabled = value;
                if (!value)
                {
                    _pendingEmit = false;
                    _retryFramesRemaining = 0;
                }
            }
        }
    }

    /// <summary>Gets or sets the packed ARGB text color (<c>0xAARRGGBB</c>) used when emitting the banner.</summary>
    public uint ColorArgb
    {
        get { lock (_gate) { return _colorArgb; } }
        set { lock (_gate) { _colorArgb = value; } }
    }

    /// <summary>Gets or sets the optional sender string passed to the local chat emitter.</summary>
    public string? Sender
    {
        get { lock (_gate) { return _sender; } }
        set { lock (_gate) { _sender = value; } }
    }

    /// <summary>Gets whether the greeting has already been emitted during the current connection session.</summary>
    public bool HasEmittedThisSession
    {
        get { lock (_gate) { return _emittedThisSession; } }
    }

    /// <summary>Gets whether a banner emission is queued waiting for the in-game chat panel to initialize.</summary>
    public bool HasPendingEmit
    {
        get { lock (_gate) { return _pendingEmit; } }
    }

    /// <summary>Gets the total number of times this service has delivered a startup banner across all sessions.</summary>
    public int EmitCount
    {
        get { lock (_gate) { return _emitCount; } }
    }

    /// <summary>Gets the most recently delivered startup banner text, or <c>null</c> if none has been emitted yet.</summary>
    public string? LastBannerText
    {
        get { lock (_gate) { return _lastBannerText; } }
    }

    /// <summary>Snapshot of recently emitted local chat banners (newest last).</summary>
    public IReadOnlyList<StartupChatBannerRecord> EmittedHistory
    {
        get { lock (_gate) { return [.. _history]; } }
    }

    /// <summary>Raised on the game thread after the local startup banner is delivered to the chat panel.</summary>
    public event Action<StartupChatBannerEventArgs>? BannerEmitted;

    /// <summary>
    /// Evaluates <see cref="EnvVarName"/> (<c>LECE_STARTUP_CHAT_BANNER</c>) to determine default enablement.
    /// Returns <c>false</c> only when explicitly set to <c>0</c>, <c>false</c>, <c>off</c>, or <c>no</c>.
    /// </summary>
    public static bool IsEnabledByEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable(EnvVarName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        string trimmed = raw.Trim();
        return !trimmed.Equals("0", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("no", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Formats the canonical LECE world-entry startup chat greeting.
    /// </summary>
    /// <param name="sdkVersion">Semantic SDK version string (for example <c>1.6.0</c>).</param>
    /// <param name="activeModCount">Number of active loaded client mods.</param>
    /// <returns>Formatted greeting line such as <c>LECE v1.6.0 Initialized. 3 mod(s) loaded.</c>.</returns>
    public static string FormatBannerMessage(string sdkVersion, int activeModCount)
    {
        string ver = string.IsNullOrWhiteSpace(sdkVersion) ? SdkVersion.Current : sdkVersion.Trim();
        if (ver.StartsWith('v') || ver.StartsWith('V'))
        {
            ver = ver[1..];
        }

        int clampedCount = Math.Max(0, activeModCount);
        return LeceText.IsZh
            ? string.Create(CultureInfo.InvariantCulture, $"LECE v{ver} 已初始化，已加载 {clampedCount} 个模组。")
            : string.Create(CultureInfo.InvariantCulture, $"LECE v{ver} Initialized. {clampedCount} mod(s) loaded.");
    }

    /// <summary>
    /// Retries a deferred banner delivery once per game frame if PoE's <c>ChatBox</c> was not yet ready
    /// on the exact frame <see cref="IGameLifecycle.AreaEntered"/> fired.
    /// </summary>
    public void Tick()
    {
        string areaId;
        lock (_gate)
        {
            if (_disposed || !_pendingEmit)
            {
                return;
            }

            if (!_enabled || _emittedThisSession)
            {
                _pendingEmit = false;
                _retryFramesRemaining = 0;
                return;
            }

            if (_retryFramesRemaining <= 0)
            {
                _pendingEmit = false;
                _log?.Invoke("WARN", "banner", "Startup chat banner timed out waiting for in-game ChatBox initialization.");
                return;
            }

            _retryFramesRemaining--;
            areaId = _pendingAreaId;
        }

        TryDeliverBanner(areaId, queueOnNotReady: false);
    }

    /// <summary>
    /// Resets per-session emission state so the next <see cref="IGameLifecycle.AreaEntered"/> emits the greeting again.
    /// Automatically invoked when <see cref="IGameLifecycle.Disconnected"/> fires.
    /// </summary>
    public void ResetSession()
    {
        lock (_gate)
        {
            _emittedThisSession = false;
            _pendingEmit = false;
            _pendingAreaId = string.Empty;
            _retryFramesRemaining = 0;
        }
    }

    private void OnAreaEntered(AreaEventArgs args)
    {
        string areaId = args?.AreaId ?? string.Empty;
        lock (_gate)
        {
            if (_disposed || !_enabled || _emittedThisSession)
            {
                return;
            }
        }

        TryDeliverBanner(areaId, queueOnNotReady: true);
    }

    private void OnAreaLeft(string areaId)
    {
        lock (_gate)
        {
            // If we left the area before a deferred delivery completed, cancel the stale retry;
            // _emittedThisSession remains false so the next AreaEntered tries cleanly.
            if (!_emittedThisSession && _pendingEmit)
            {
                _pendingEmit = false;
                _pendingAreaId = string.Empty;
                _retryFramesRemaining = 0;
            }
        }
    }

    private void OnDisconnected(string? reason)
    {
        ResetSession();
    }

    private void TryDeliverBanner(string areaId, bool queueOnNotReady)
    {
        uint color;
        string? sender;
        lock (_gate)
        {
            if (_disposed || !_enabled || _emittedThisSession)
            {
                return;
            }

            color = _colorArgb;
            sender = _sender;
        }

        int activeMods;
        try
        {
            activeMods = Math.Max(0, _activeModCountProvider());
        }
        catch (Exception ex)
        {
            _log?.Invoke("WARN", "banner", $"Failed to query loaded mod count for startup banner: {ex.Message}");
            activeMods = 0;
        }

        string text = FormatBannerMessage(_versionOverride ?? SdkVersion.Current, activeMods);
        bool delivered;
        try
        {
            delivered = _localChatEmitter(text, sender, color);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _pendingEmit = false;
                _retryFramesRemaining = 0;
            }

            _log?.Invoke("WARN", "banner", $"Local chat banner emitter failed: {ex.Message}");
            return;
        }

        if (!delivered)
        {
            if (queueOnNotReady && _maxRetryFrames > 0)
            {
                lock (_gate)
                {
                    if (!_disposed && _enabled && !_emittedThisSession)
                    {
                        _pendingEmit = true;
                        _pendingAreaId = areaId;
                        _retryFramesRemaining = _maxRetryFrames;
                    }
                }
            }

            return;
        }

        var record = new StartupChatBannerRecord(text, sender, color, areaId, DateTimeOffset.UtcNow);
        lock (_gate)
        {
            if (_emittedThisSession)
            {
                return;
            }

            _emittedThisSession = true;
            _pendingEmit = false;
            _pendingAreaId = string.Empty;
            _retryFramesRemaining = 0;
            _emitCount++;
            _lastBannerText = text;
            if (_history.Count >= MaxHistoryEntries)
            {
                _history.Dequeue();
            }

            _history.Enqueue(record);
        }

        _log?.Invoke("INFO", "banner", $"Emitted local startup chat banner in '{areaId}': {text}");
        var eventArgs = new StartupChatBannerEventArgs(text, sender, color, areaId, activeMods);
        Action<StartupChatBannerEventArgs>? listeners = BannerEmitted;
        if (listeners is not null)
        {
            foreach (Delegate d in listeners.GetInvocationList())
            {
                try
                {
                    ((Action<StartupChatBannerEventArgs>)d)(eventArgs);
                }
                catch (Exception ex)
                {
                    _log?.Invoke("ERROR", "banner", $"StartupChatBannerService.BannerEmitted listener failed: {ex.Message}");
                }
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingEmit = false;
            _retryFramesRemaining = 0;
        }

        _lifecycle.AreaEntered -= OnAreaEntered;
        _lifecycle.AreaLeft -= OnAreaLeft;
        _lifecycle.Disconnected -= OnDisconnected;
    }
}
