using System.Globalization;
using System.Text;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// NativeMods-owned HUD toast notification overlay anchored to <see cref="ScreenSlot.HudTopRight"/>.
/// Supports queued stacking toasts, severity styling, game-thread auto-dismissal, and clean teardown.
/// </summary>
public sealed class ToastService : IToastService, IDisposable
{
    /// <summary>Virtual path of the NativeMods-owned toast overlay <c>.ui</c> layout.</summary>
    public const string OverlayVirtualPath = "Metadata/UI/Mods/NativeMods/ToastOverlay.ui";

    private const int MaxSupportedSlots = 8;
    private const int DefaultMaxVisibleToasts = 5;
    private const float CardHeight = 88f; // title line + two body lines; a wrapped body overlapped the title at 62
    private const float CardStride = 94f;

    private sealed class ActiveToastState
    {
        public required ulong Id { get; init; }
        public required string Title { get; init; }
        public required string Message { get; init; }
        public required ToastSeverity Severity { get; init; }
        public required TimeSpan Duration { get; init; }
        public required string OwnerModId { get; init; }
        public float RemainingSeconds { get; set; }

        public ToastMessage ToSnapshot() =>
            new(Id, Title, Message, Severity, Duration, RemainingSeconds, OwnerModId);
    }

    private readonly UiService _ui;
    private readonly FileOverlayService _files;
    private readonly ScreensService _screens;
    private readonly Lock _gate = new();
    private readonly Lock _mountGate = new(); // not _gate: SyncOverlayVisuals takes _gate through ActiveToasts
    private readonly List<ActiveToastState> _active = [];
    private readonly Queue<ActiveToastState> _queue = new();
    private readonly IDisposable _overlayRegistration;
    private ISlotAttachment? _slotAttachment;
    private IUiWindow? _fallbackWindow;
    private nint _fallbackRoot;
    private long _nextToastId;
    private int _maxVisibleToasts = DefaultMaxVisibleToasts;
    private int _mountedCards = DefaultMaxVisibleToasts;
    private bool _remountPending;
    private TimeSpan _defaultDuration = TimeSpan.FromSeconds(4);
    private bool _disposed;

    /// <summary>Creates a new <see cref="ToastService"/>.</summary>
    public ToastService(UiService ui, FileOverlayService files, ScreensService screens)
    {
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _screens = screens ?? throw new ArgumentNullException(nameof(screens));
        _overlayRegistration = _files.RegisterVirtualTextFileForMod("nativemods.toasts", OverlayVirtualPath, BuildToastOverlayUi(), priority: 100);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ToastMessage> ActiveToasts
    {
        get
        {
            lock (_gate)
            {
                return [.. _active.Select(t => t.ToSnapshot())];
            }
        }
    }

    /// <inheritdoc/>
    public int QueuedCount
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    /// <inheritdoc/>
    public int MaxVisibleToasts
    {
        get => Volatile.Read(ref _maxVisibleToasts);
        set
        {
            int clamped = Math.Clamp(value, 1, MaxSupportedSlots);
            int previous = Interlocked.Exchange(ref _maxVisibleToasts, clamped);
            lock (_gate)
            {
                if (_active.Count > clamped)
                {
                    // The excess goes back to the front of the queue, so it is shown next instead of expiring unseen.
                    List<ActiveToastState> pending = _active.GetRange(clamped, _active.Count - clamped);
                    _active.RemoveRange(clamped, pending.Count);
                    pending.AddRange(_queue);
                    _queue.Clear();
                    pending.ForEach(_queue.Enqueue);
                }

                PromoteQueuedLocked();
            }

            if (previous != clamped)
            {
                // Tick remounts the overlay at the new height on the game thread.
                Volatile.Write(ref _remountPending, true);
            }

            SyncOverlayVisuals();
        }
    }

    /// <inheritdoc/>
    public TimeSpan DefaultDuration
    {
        get { lock (_gate) { return _defaultDuration; } }
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Default toast duration must be positive.");
            }

            lock (_gate)
            {
                _defaultDuration = value;
            }
        }
    }

    /// <inheritdoc/>
    public ulong Show(string title, string message, ToastSeverity severity = ToastSeverity.Info, TimeSpan? duration = null) =>
        ShowForMod("host", title, message, severity, duration);

    internal ulong ShowForMod(string ownerModId, string title, string message, ToastSeverity severity = ToastSeverity.Info, TimeSpan? duration = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TimeSpan resolvedDuration = duration.HasValue && duration.Value > TimeSpan.Zero ? duration.Value : DefaultDuration;
        ulong id = (ulong)Interlocked.Increment(ref _nextToastId);

        var toast = new ActiveToastState
        {
            Id = id,
            Title = title ?? string.Empty,
            Message = message ?? string.Empty,
            Severity = severity,
            Duration = resolvedDuration,
            RemainingSeconds = (float)resolvedDuration.TotalSeconds,
            OwnerModId = string.IsNullOrWhiteSpace(ownerModId) ? "host" : ownerModId,
        };

        lock (_gate)
        {
            if (_active.Count < Volatile.Read(ref _maxVisibleToasts))
            {
                _active.Add(toast);
            }
            else
            {
                _queue.Enqueue(toast);
            }
        }

        EnsureOverlayMounted();
        SyncOverlayVisuals();
        return id;
    }

    /// <inheritdoc/>
    public bool Dismiss(ulong toastId)
    {
        bool removed = false;
        lock (_gate)
        {
            int idx = _active.FindIndex(t => t.Id == toastId);
            if (idx >= 0)
            {
                _active.RemoveAt(idx);
                removed = true;
                PromoteQueuedLocked();
            }
            else if (_queue.Count > 0)
            {
                int count = _queue.Count;
                for (int i = 0; i < count; i++)
                {
                    ActiveToastState item = _queue.Dequeue();
                    if (item.Id == toastId)
                    {
                        removed = true;
                    }
                    else
                    {
                        _queue.Enqueue(item);
                    }
                }
            }
        }

        if (removed)
        {
            SyncOverlayVisuals();
        }

        return removed;
    }

    /// <inheritdoc/>
    public void Clear()
    {
        lock (_gate)
        {
            _active.Clear();
            _queue.Clear();
        }

        SyncOverlayVisuals();
    }

    /// <summary>Dismisses all active and queued toasts created by <paramref name="ownerModId"/>.</summary>
    public void ClearForMod(string ownerModId)
    {
        if (string.IsNullOrWhiteSpace(ownerModId))
        {
            return;
        }

        bool changed = false;
        lock (_gate)
        {
            if (_active.RemoveAll(t => string.Equals(t.OwnerModId, ownerModId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                changed = true;
            }

            if (_queue.Count > 0)
            {
                int count = _queue.Count;
                for (int i = 0; i < count; i++)
                {
                    ActiveToastState item = _queue.Dequeue();
                    if (string.Equals(item.OwnerModId, ownerModId, StringComparison.OrdinalIgnoreCase))
                    {
                        changed = true;
                    }
                    else
                    {
                        _queue.Enqueue(item);
                    }
                }
            }

            if (changed)
            {
                PromoteQueuedLocked();
            }
        }

        if (changed)
        {
            SyncOverlayVisuals();
        }
    }

    /// <summary>Tears down active toasts and detaches the overlay on server disconnect.</summary>
    public void HandleDisconnected()
    {
        Clear();
        TeardownOverlay();
    }

    /// <summary>Advances toast countdown timers on the game thread and promotes queued toasts as active ones expire.</summary>
    public void Tick(float deltaSeconds)
    {
        if (_disposed)
        {
            return;
        }

        bool changed = false;
        if (Interlocked.Exchange(ref _remountPending, false))
        {
            lock (_mountGate)
            {
                if (_slotAttachment is not null || _fallbackWindow is not null)
                {
                    TeardownOverlay();
                    EnsureOverlayMounted();
                    changed = true;
                }
            }
        }

        lock (_gate)
        {
            for (int i = _active.Count - 1; deltaSeconds > 0f && i >= 0; i--)
            {
                _active[i].RemainingSeconds -= deltaSeconds;
                if (_active[i].RemainingSeconds <= 0f)
                {
                    _active.RemoveAt(i);
                    changed = true;
                }
            }

            if (changed)
            {
                PromoteQueuedLocked();
            }
        }

        if (changed)
        {
            SyncOverlayVisuals();
        }
    }

    /// <summary>Gets the active overlay UI control (for diagnostics and tests).</summary>
    public IUiControl? OverlayControl => _slotAttachment?.Control ?? _fallbackWindow;

    private void PromoteQueuedLocked()
    {
        int max = Volatile.Read(ref _maxVisibleToasts);
        while (_active.Count < max && _queue.Count > 0)
        {
            _active.Add(_queue.Dequeue());
        }
    }

    private void EnsureOverlayMounted()
    {
        // Serialised so concurrent Show calls and the Tick remount can't register the slot twice.
        lock (_mountGate)
        {
            if (_disposed)
            {
                return;
            }

            ForgetStaleOverlay();
            if (_slotAttachment is null)
            {
                Volatile.Write(ref _mountedCards, MaxVisibleToasts);
                _slotAttachment = _screens.RegisterSlot(
                    ScreenSlot.HudTopRight,
                    "nativemods_toasts",
                    OverlayVirtualPath,
                    new SlotAttachmentOptions(Order: -100, Width: 360f, Height: OverlayHeight(_mountedCards), Spacing: 8f));
            }

            if (_slotAttachment.Control is null && (_fallbackWindow is null || !_fallbackWindow.IsOpen))
            {
                // Into the active root by handle, not Load (which uses the shim's last captured root), so
                // ForgetStaleOverlay checks the parent the window really has.
                nint uiRoot = _screens.ActiveUiRoot;
                if (_ui.WrapControl(uiRoot) is { } rootControl)
                {
                    _fallbackRoot = uiRoot;
                    _fallbackWindow = _ui.CreateWindowInto(rootControl, OverlayVirtualPath, "nativemods_toasts_overlay");
                    _fallbackWindow.SetSize(360f, OverlayHeight(_mountedCards));
                }
            }
            else if (_slotAttachment.Control is not null && _fallbackWindow is { IsOpen: true })
            {
                ReleaseFallback();
            }
        }
    }

    private void SyncOverlayVisuals()
    {
        if (_disposed)
        {
            return;
        }

        lock (_mountGate)
        {
            ForgetStaleOverlay();
        }

        IUiControl? root = OverlayControl;
        if (root is null)
        {
            return;
        }

        ToastMessage[] snapshot = ActiveToasts.ToArray();
        root.Visible = snapshot.Length > 0;
        int mountedCards = Volatile.Read(ref _mountedCards);
        float overlayHeight = OverlayHeight(mountedCards);

        for (int i = 0; i < MaxSupportedSlots; i++)
        {
            IUiControl? card = root.Find($"toast_{i}");
            if (card is null)
            {
                continue;
            }

            // Until Tick remounts after MaxVisibleToasts was raised, cards past the mounted height stay hidden.
            if (i < snapshot.Length && i < mountedCards)
            {
                ToastMessage toast = snapshot[i];
                card.Visible = true;
                // SetPosition places a card by its offset from the overlay's centre, not by its top-left corner.
                // The labels inside a card keep their top-left .ui locations (checked in game).
                card.SetPosition(0f, (i * CardStride) - ((overlayHeight - CardHeight) / 2f));
                if (card.Find<ILabel>("title") is { } titleLabel)
                {
                    titleLabel.Text = toast.Title;
                    titleLabel.ForegroundColor = GetSeverityColor(toast.Severity);
                }

                if (card.Find<ILabel>("body") is { } bodyLabel)
                {
                    bodyLabel.Text = toast.Message;
                }
            }
            else
            {
                card.Visible = false;
            }
        }
    }

    private void TeardownOverlay()
    {
        lock (_mountGate)
        {
            ForgetStaleOverlay();
            _slotAttachment?.Dispose();
            _slotAttachment = null;
            ReleaseFallback();
        }
    }

    /// <summary>
    /// Hides and forgets the fallback rather than closing it: Close destroys a CreateWindowInto window natively, which
    /// would leave the shim's per-parent window cache holding a freed pointer. The hidden copy is reused by the next
    /// mount into the same root and goes away with the root.
    /// </summary>
    private void ReleaseFallback()
    {
        if (_fallbackWindow is UiWindowNode { IsOpen: true } fallback)
        {
            fallback.Visible = false;
            ScreensService.ForgetNativeWindow(fallback);
        }

        _fallbackWindow = null;
    }

    /// <summary>
    /// Drops overlay handles whose native parent the game has torn down, without touching them: the slot when the
    /// InGameUI was rebuilt (leaving the game for character select), the fallback when it is no longer a child of the
    /// active UI root. Events such as disconnect or a screen change can show or clear a toast before
    /// ScreensService.Tick notices.
    /// </summary>
    private void ForgetStaleOverlay()
    {
        _screens.RevalidateInGameUi();
        if (_fallbackWindow is UiWindowNode fallback
            && !_screens.IsChildOfActiveUiRoot(_fallbackRoot, fallback, fallback.Find("toast_0") as UiControlNode))
        {
            // shortcut: a fallback whose old root is still alive stays there hidden or showing its last toasts; the
            // game destroys pre-game roots on a screen change, so it isn't drawn again.
            ScreensService.ForgetNativeWindow(fallback);
            _fallbackWindow = null;
        }
    }

    /// <summary>Height of an overlay that fits <paramref name="cards"/> cards, with no gap below the last one.</summary>
    internal static float OverlayHeight(int cards) => (cards * CardStride) - (CardStride - CardHeight);

    private static string GetSeverityColor(ToastSeverity severity) => severity switch
    {
        ToastSeverity.Success => "rgb(130, 230, 140)",
        ToastSeverity.Warning => "rgb(255, 200, 90)",
        ToastSeverity.Error => "rgb(245, 110, 110)",
        _ => "Colours.White",
    };

    private static string BuildToastOverlayUi()
    {
        var sb = new StringBuilder();
        // The game's .ui parser needs the <DEFINITIONS> line (not at byte 0), a semicolon after every property and
        // unquoted ids; without them it throws while loading the window.
        sb.AppendLine("// NativeMods toasts");
        sb.AppendLine("<DEFINITIONS>");
        sb.AppendLine();
        sb.AppendLine("begin Frame");
        // No id on the root: a parent can still hold an earlier copy we only hid or forgot (a released fallback, an old
        // root still alive) when the shim loads the overlay again after a cache flush. A second root id there fails the
        // load ("already exists"), and on a failed load the game destroys every child of the parent, which crashes the
        // client later.
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  size = 360, {OverlayHeight(DefaultMaxVisibleToasts)};"));
        sb.AppendLine("  visible = false;");
        for (int i = 0; i < MaxSupportedSlots; i++)
        {
            sb.AppendLine("  begin Frame");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    id = toast_{i};"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    location = 0, {i * CardStride};"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    size = 360, {CardHeight};"));
            sb.AppendLine("    background_colour = argb( 210, 20, 14, 10 );");
            sb.AppendLine("    visible = false;");
            sb.AppendLine("    begin Label");
            sb.AppendLine("      id = title;");
            AppendLabelLook(sb);
            sb.AppendLine("      location = 10, 6;");
            sb.AppendLine("      size = 340, 22;");
            sb.AppendLine("      text = \"\";");
            sb.AppendLine("    end");
            sb.AppendLine("    begin Label");
            sb.AppendLine("      id = body;");
            AppendLabelLook(sb);
            sb.AppendLine("      location = 10, 34;");
            sb.AppendLine("      size = 340, 48;");
            sb.AppendLine("      text = \"\";");
            sb.AppendLine("    end");
            sb.AppendLine("  end");
        }

        sb.AppendLine("end");
        return sb.ToString();
    }

    // Without a fixed size and a font the game sizes a label to 0x0 and it draws nothing.
    private static void AppendLabelLook(StringBuilder sb)
    {
        sb.AppendLine("      auto_size = false;");
        sb.AppendLine("      text_align = MiddleLeft;");
        sb.AppendLine("      font = Fonts.Normal;");
        sb.AppendLine("      foreground_colour = Colours.White;");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
        TeardownOverlay();
        _overlayRegistration.Dispose();
    }
}
