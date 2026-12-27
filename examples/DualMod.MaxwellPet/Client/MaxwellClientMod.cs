using System.Globalization;
using DualMod.MaxwellPet.Shared;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

namespace DualMod.MaxwellPet.Client;

/// <summary>
/// Per-area client ruleset registered for Maxwell pet client updates (ruleset id <see cref="MaxwellProtocol.MaxwellRulesetId"/>).
/// </summary>
public sealed class MaxwellRuleset : IClientRuleset
{
    public byte RulesetId => MaxwellProtocol.MaxwellRulesetId;
    public string Name => "MaxwellPetRuleset";
    public int UpdatesReceived { get; private set; }
    public int AreaEntries { get; private set; }

    public void OnAreaEntered(AreaEventArgs area) => AreaEntries++;

    public void OnRulesetUpdate(ReadOnlySpan<byte> payload) => UpdatesReceived++;

    public void OnFrame(float deltaSeconds) { }

    public void OnAreaLeft() { }
}

/// <summary>
/// Client half of the Maxwell the Cat Pet MTX dual-side mod, running inside the 3.29.3d client via
/// <c>LocalExile.Client.Host</c> inside a collectible <c>AssemblyLoadContext</c>.
/// Demonstrates:
/// - Appended brand-new Pet MTX content declarations (<c>MtxTypes</c>, <c>MtxTypeGameSpecific</c>, <c>Pet</c>)
/// - File/asset/dat64 overlay registration (<c>IFileOverlayService</c>)
/// - Native <c>MaxwellPanel.ui</c> control window (Summon/Dismiss, Spin Speed, Float Height, Stock Market Music Play/Mute/Volume)
/// - Looping <c>Audio/Mods/Maxwell/stock_market.ogg</c> playback via <c>IAudioService</c>
/// - Custom GEAL built-in <c>MaxwellDance</c>
/// - Smooth client-side spinning &amp; floating per-frame simulation (<c>IGameLifecycle.Frame</c>)
/// </summary>
public sealed class MaxwellClientMod : IClientMod
{
    private const float HoverFrequencyRadPerSec = 2.5f;
    private const float HoverAmplitude = 4.0f;
    private const float SpinStepDegPerSec = 30f;
    private const float FloatStep = 5f;
    private const float VolumeStep = 0.1f;
    private const int MaxAudioSyncPasses = 8;
    // A gain queued inside a host frame may drain in that frame and retry on three more.
    private const int ResumeCheckFrames = 4;
    private const float AudioRetrySeconds = 1f;

    private readonly Lock _audioGate = new();
    private IClientContext? _context;
    private IUiWindow? _window;
    private MaxwellStateSync? _lastState;
    private int? _activeAudioHandle;
    private Func<int, bool?>? _queryPlayback;
    private bool _syncingAudio;
    private int _nestedStops;
    private int _resumeChecksLeft;
    private bool _needsPlaybackConfirmation;
    private long _lastResumeCheckFrame = -1;
    private float? _audioRetrySeconds;
    private float _currentYawDegrees;
    private float _hoverPhaseRadians;
    private float _currentFloatOffset;
    private int _frameCount;
    private int _danceCalls;
    private bool _suppressUiEvents;
    private bool _unloading;

    public IUiWindow? Window => _window;
    public MaxwellStateSync? LastState => _lastState;
    public int? ActiveAudioHandle => _activeAudioHandle;
    public float CurrentYawDegrees => _currentYawDegrees;
    public float CurrentFloatOffset => _currentFloatOffset;
    public int FrameCount => _frameCount;
    public int DanceCalls => _danceCalls;

    public void Load(IClientContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        var game = context.Game;

        // 1. Register optional external Maxwell generated asset overlay directory (dist/maxwell-assets or env var)
        string? externalAssetsDir = Environment.GetEnvironmentVariable("NATIVEMODS_MAXWELL_ASSETS_DIR");
        if (!string.IsNullOrWhiteSpace(externalAssetsDir) && Directory.Exists(externalAssetsDir))
        {
            context.TrackDisposable(game.Files.RegisterDirectory(externalAssetsDir, priority: 25));
        }

        // Ensure MaxwellPet.ot is always resolvable through IFileOverlayService even when running without loose files.
        if (!game.Files.Exists(MaxwellProtocol.PetOtPath))
        {
            context.TrackDisposable(game.Files.RegisterVirtualTextFile(
                MaxwellProtocol.PetOtPath,
                BuildFallbackPetOt(),
                priority: 50));
        }

        // 2. Register append-only content declarations for the brand-new Pet MTX (never replacing a stock pet)
        context.TrackDisposable(game.Content.DeclareDatRow(new DatRowDeclaration(
            TableName: "MtxTypes",
            EntryKey: MaxwellProtocol.MtxTypeId,
            Fields: new Dictionary<string, object?>
            {
                ["Id"] = MaxwellProtocol.MtxTypeId,
                ["HASH32"] = MaxwellProtocol.MtxTypeHash,
                ["Name"] = MaxwellProtocol.MtxDisplayName,
                ["Description1"] = MaxwellProtocol.MtxDescription
            })));

        context.TrackDisposable(game.Content.DeclareDatRow(new DatRowDeclaration(
            TableName: "MtxTypeGameSpecific",
            EntryKey: MaxwellProtocol.MtxTypeId,
            Fields: new Dictionary<string, object?>
            {
                ["Type"] = MaxwellProtocol.MtxTypesAppendedRow,
                ["HASH32"] = MaxwellProtocol.MtxTypeHash,
                ["DDSFile"] = MaxwellProtocol.PetIconPath,
                ["Category"] = MaxwellProtocol.MtxPetCategory
            })));

        context.TrackDisposable(game.Content.DeclareDatRow(new DatRowDeclaration(
            TableName: "Pet",
            EntryKey: MaxwellProtocol.PetMetadataPath,
            Fields: new Dictionary<string, object?>
            {
                ["Id"] = MaxwellProtocol.PetMetadataPath,
                ["MtxTypeGameSpecificKey"] = MaxwellProtocol.MtxTypeGameSpecificAppendedRow,
                ["HASH32"] = MaxwellProtocol.PetObjectTypeHash,
                ["HASH16"] = MaxwellProtocol.PetHash16
            })));

        context.TrackDisposable(game.Content.DeclareWorldObject(new WorldObjectDeclaration(
            MetadataPath: MaxwellProtocol.PetMetadataPath,
            CarrierTable: "Pet",
            ScriptPath: MaxwellProtocol.PetOtPath)));

        // 3. Register custom GEAL built-in 'MaxwellDance'
        context.TrackDisposable(game.GealBuiltins.Register(MaxwellProtocol.GealDanceBuiltin, (objectId, args) =>
        {
            int boost = args.Count > 0 ? Math.Clamp(args.Int(0), 1, 8) : 1;
            _danceCalls++;
            _currentYawDegrees = (_currentYawDegrees + 45f * boost) % 360f;
            DispatchOnGameThread(() =>
            {
                if (_window is { IsOpen: true } window)
                {
                    window.SetProperty("maxwell_dance_calls", _danceCalls.ToString(CultureInfo.InvariantCulture));
                    window.SetProperty("maxwell_dance_object", $"0x{objectId:X}");
                    RefreshTelemetryLabel();
                }
            });

            context.Logger.Info($"GEAL {MaxwellProtocol.GealDanceBuiltin} triggered on object 0x{objectId:X} (boost={boost}, total={_danceCalls}).");
            return GealValue.FromInt(_danceCalls);
        }));

        // 4. Register per-area custom ruleset and opcode handler
        context.TrackDisposable(game.Rulesets.Register<MaxwellRuleset>());
        context.TrackDisposable(game.Opcodes.RegisterHandler(
            MaxwellProtocol.OpcodeStateSync,
            payload => context.Logger.Debug($"Received raw MaxwellStateSync opcode ({payload.Length} bytes)."),
            MaxwellProtocol.ModId));

        // 5. Subscribe to server-pushed messages over context.Net (marshaling onto game thread via IModScheduler)
        context.TrackDisposable(context.Net.On<OpenMaxwellPanel>(cmd => DispatchOnGameThread(() =>
        {
            EnsureWindowLoaded();
            ApplyState(cmd.InitialState, forceShowWindow: true);
        })));

        context.TrackDisposable(context.Net.On<MaxwellStateSync>(state => DispatchOnGameThread(() =>
        {
            ApplyState(state, forceShowWindow: false);
        })));

        // 6. Per-frame spinning & floating tick and disconnect cleanup on the game thread
        game.Frame += OnFrame;
        game.Lifecycle.Disconnected += OnDisconnected;
    }

    public void Unload()
    {
        _unloading = true;
        if (_context is not null)
        {
            _context.Game.Frame -= OnFrame;
            _context.Game.Lifecycle.Disconnected -= OnDisconnected;
        }

        SyncLoopingAudio();
        if (_window is { } window)
        {
            window.Closed -= OnWindowClosed;
            window.Close();
        }

        _window = null;
        _lastState = null;
        _queryPlayback = null;
        _context = null;
    }

    private void DispatchOnGameThread(Action action)
    {
        IClientContext? context = _context;
        if (_unloading || context is null)
            return;

        if (context.Scheduler.IsOnGameThread)
        {
            action();
            return;
        }

        context.Scheduler.RunOnGameThread(() =>
        {
            if (_unloading || _context is null)
                return;
            action();
        });
    }

    private void OnDisconnected(string? reason) => DispatchOnGameThread(() =>
    {
        // A failed stop schedules a retry against the latest state.
        if (_lastState is { } prev)
            _lastState = prev with { IsSummoned = false, PetEntityId = 0, MusicPlaying = false };

        SyncLoopingAudio();
        RefreshPanel(forceShowWindow: false);
    });

    private void OnFrame(float deltaSeconds)
    {
        if (deltaSeconds <= 0f)
            return;

        _frameCount++;
        if (!_syncingAudio && _lastState is not null)
        {
            if (_resumeChecksLeft > 0 && _context is { } context)
            {
                // Only a new host frame can have performed another gain retry.
                long frame = context.Game.Lifecycle.FrameCount;
                if (frame != _lastResumeCheckFrame)
                {
                    _lastResumeCheckFrame = frame;
                    SyncLoopingAudio(verifyResume: true);
                }
            }
            else if (_audioRetrySeconds is float remaining)
            {
                if (remaining <= deltaSeconds)
                    SyncLoopingAudio();
                else
                    _audioRetrySeconds = remaining - deltaSeconds;
            }
        }

        if (_lastState is { IsSummoned: true } state)
        {
            _currentYawDegrees = (_currentYawDegrees + state.SpinSpeedDegPerSec * deltaSeconds) % 360f;
            if (_currentYawDegrees < 0f)
                _currentYawDegrees += 360f;

            _hoverPhaseRadians = (_hoverPhaseRadians + HoverFrequencyRadPerSec * deltaSeconds) % (MathF.PI * 2f);
            _currentFloatOffset = MathF.Max(0f, state.FloatHeight + MathF.Sin(_hoverPhaseRadians) * HoverAmplitude);
        }
        else
        {
            _currentFloatOffset = 0f;
        }

        if (_window is { IsOpen: true } window)
        {
            window.SetProperty("maxwell_yaw", _currentYawDegrees.ToString("0.0", CultureInfo.InvariantCulture));
            window.SetProperty("maxwell_float", _currentFloatOffset.ToString("0.0", CultureInfo.InvariantCulture));
            window.SetProperty("frame_ticks", _frameCount.ToString(CultureInfo.InvariantCulture));
            RefreshTelemetryLabel();
        }
    }

    private void EnsureWindowLoaded()
    {
        if (_unloading || _context is null || _window is { IsOpen: true })
            return;

        if (_window is { } stale)
        {
            stale.Closed -= OnWindowClosed;
            _window = null;
        }

        _window = _context.Game.Ui.Load(MaxwellProtocol.PanelUiPath, MaxwellProtocol.PanelWindowId);
        _window.Closed += OnWindowClosed;

        var spinBox = _window.Require<ITextBox>("spin_box");
        var floatBox = _window.Require<ITextBox>("float_box");
        var muteBox = _window.Require<ICheckBox>("music_mute_checkbox");

        spinBox.MaxLength = 6;
        floatBox.MaxLength = 6;

        _window.Require<IButton>("summon_button").Clicked += () =>
        {
            bool currentlySummoned = _lastState?.IsSummoned ?? false;
            _context.Net.Send(new ToggleMaxwellRequest(Summon: !currentlySummoned));
        };

        _window.Require<IButton>("spin_slower_button").Clicked += () =>
        {
            float next = Math.Clamp((_lastState?.SpinSpeedDegPerSec ?? MaxwellProtocol.DefaultSpinSpeedDegPerSec) - SpinStepDegPerSec,
                MaxwellProtocol.MinSpinSpeedDegPerSec, MaxwellProtocol.MaxSpinSpeedDegPerSec);
            _context.Net.Send(new ToggleMaxwellRequest(SpinSpeedDegPerSec: next));
        };

        _window.Require<IButton>("spin_faster_button").Clicked += () =>
        {
            float next = Math.Clamp((_lastState?.SpinSpeedDegPerSec ?? MaxwellProtocol.DefaultSpinSpeedDegPerSec) + SpinStepDegPerSec,
                MaxwellProtocol.MinSpinSpeedDegPerSec, MaxwellProtocol.MaxSpinSpeedDegPerSec);
            _context.Net.Send(new ToggleMaxwellRequest(SpinSpeedDegPerSec: next));
        };

        spinBox.Submitted += text =>
        {
            if (float.TryParse(text, CultureInfo.InvariantCulture, out float parsed))
            {
                _context.Net.Send(new ToggleMaxwellRequest(SpinSpeedDegPerSec: parsed));
            }
        };

        _window.Require<IButton>("float_lower_button").Clicked += () =>
        {
            float next = Math.Clamp((_lastState?.FloatHeight ?? MaxwellProtocol.DefaultFloatHeight) - FloatStep,
                MaxwellProtocol.MinFloatHeight, MaxwellProtocol.MaxFloatHeight);
            _context.Net.Send(new ToggleMaxwellRequest(FloatHeight: next));
        };

        _window.Require<IButton>("float_higher_button").Clicked += () =>
        {
            float next = Math.Clamp((_lastState?.FloatHeight ?? MaxwellProtocol.DefaultFloatHeight) + FloatStep,
                MaxwellProtocol.MinFloatHeight, MaxwellProtocol.MaxFloatHeight);
            _context.Net.Send(new ToggleMaxwellRequest(FloatHeight: next));
        };

        floatBox.Submitted += text =>
        {
            if (float.TryParse(text, CultureInfo.InvariantCulture, out float parsed))
            {
                _context.Net.Send(new ToggleMaxwellRequest(FloatHeight: parsed));
            }
        };

        _window.Require<IButton>("music_play_button").Clicked += () =>
        {
            bool playing = _lastState?.MusicPlaying ?? false;
            _context.Net.Send(new MaxwellAudioControl(Play: !playing));
        };

        muteBox.CheckedChanged += isMuted =>
        {
            if (_suppressUiEvents)
                return;

            _context.Net.Send(new MaxwellAudioControl(Muted: isMuted));
        };

        _window.Require<IButton>("vol_down_button").Clicked += () =>
        {
            float next = MathF.Round(Math.Clamp((_lastState?.MusicVolume ?? MaxwellProtocol.DefaultMusicVolume) - VolumeStep, 0f, 1f) * 100f) / 100f;
            _context.Net.Send(new MaxwellAudioControl(Volume: next));
        };

        _window.Require<IButton>("vol_up_button").Clicked += () =>
        {
            float next = MathF.Round(Math.Clamp((_lastState?.MusicVolume ?? MaxwellProtocol.DefaultMusicVolume) + VolumeStep, 0f, 1f) * 100f) / 100f;
            _context.Net.Send(new MaxwellAudioControl(Volume: next));
        };

        _window.Require<IButton>("dance_button").Clicked += () =>
        {
            uint targetId = _lastState?.PetEntityId ?? 0u;
            _context.Game.GealBuiltins.Invoke(MaxwellProtocol.GealDanceBuiltin, targetId, GealValue.FromInt(2));
        };

        _window.Require<IButton>("close_button").Clicked += () =>
        {
            if (_window is { IsOpen: true } window)
                window.Visible = false;
        };
    }

    private void OnWindowClosed()
    {
        if (_window is { } closedWindow)
        {
            closedWindow.Closed -= OnWindowClosed;
        }

        _window = null;
    }

    private void ApplyState(MaxwellStateSync state, bool forceShowWindow)
    {
        if (_unloading || _context is null)
            return;

        _lastState = state;
        SyncLoopingAudio();
        RefreshPanel(forceShowWindow);
    }

    private void RefreshPanel(bool forceShowWindow)
    {
        if (_unloading) return;
        if (forceShowWindow) EnsureWindowLoaded();

        // Audio callbacks can deliver another sync or disconnect before returning.
        if (_window is not { IsOpen: true } window || _lastState is not { } state)
            return;

        if (forceShowWindow)
            window.Visible = true;

        _suppressUiEvents = true;
        try
        {
            window.Require<ILabel>("status_label").Text = state.StatusMessage;
            window.Require<IButton>("summon_button").Text = state.IsSummoned ? "Dismiss Maxwell" : "Summon Maxwell";
            window.Require<ITextBox>("spin_box").Text = state.SpinSpeedDegPerSec.ToString("0", CultureInfo.InvariantCulture);
            window.Require<ITextBox>("float_box").Text = state.FloatHeight.ToString("0.#", CultureInfo.InvariantCulture);
            window.Require<IButton>("music_play_button").Text = state.MusicPlaying ? "Stop Music" : "Play Music";
            window.Require<ICheckBox>("music_mute_checkbox").IsChecked = state.MusicMuted;
            window.Require<ILabel>("volume_label").Text =
                string.Create(CultureInfo.InvariantCulture, $"Volume: {(int)MathF.Round(state.MusicVolume * 100f)}%");
            RefreshTelemetryLabel();
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void RefreshTelemetryLabel()
    {
        if (_window is not { IsOpen: true } window || window.Find<ILabel>("telemetry_label") is not { } telemetry)
            return;

        var state = _lastState;
        float spin = state?.SpinSpeedDegPerSec ?? MaxwellProtocol.DefaultSpinSpeedDegPerSec;
        float height = state is { IsSummoned: true } ? _currentFloatOffset : state?.FloatHeight ?? MaxwellProtocol.DefaultFloatHeight;
        string music = _audioRetrySeconds.HasValue ? (_activeAudioHandle.HasValue ? "Stopping" : "Restarting")
            : _activeAudioHandle.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"Looping ({(int)MathF.Round((state?.MusicVolume ?? MaxwellProtocol.DefaultMusicVolume) * 100f)}%)")
                : state is { MusicMuted: true } ? "Muted" : "Stopped";

        telemetry.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"Yaw: {_currentYawDegrees:0.0} deg | Spin: {spin:0} deg/s | Float: {height:0.0} | Dances: {_danceCalls} | Music: {music}");
    }

    private float DesiredMusicVolume =>
        !_unloading && _lastState is { IsSummoned: true, MusicPlaying: true, MusicMuted: false, MusicVolume: > 0.001f } state
            ? state.MusicVolume : 0f;

    private void SyncLoopingAudio(bool verifyResume = false)
    {
        lock (_audioGate)
        {
            // The lock permits same-thread callbacks. Only the outer call may
            // change the handle or finish recovery, even during stop or gain.
            if (_syncingAudio)
            {
                // A second callback may re-enable playback before the write returns.
                if (DesiredMusicVolume == 0f)
                {
                    _nestedStops++;
                    _needsPlaybackConfirmation = true;
                }
                return;
            }
            if (_context is not { } context) return;
            _nestedStops = 0;
            _syncingAudio = true;
            try { ReconcileLoopingAudio(context, verifyResume); }
            finally { _syncingAudio = false; }
        }
    }

    private void ReconcileLoopingAudio(IClientContext context, bool verifyResume)
    {
        var audio = context.Game.Audio;
        int resumeChecks = _resumeChecksLeft;
        bool recovering = _audioRetrySeconds.HasValue || resumeChecks > 0;
        bool startedHere = false;
        _resumeChecksLeft = 0;
        for (int pass = 0; ; pass++)
        {
            float volume = DesiredMusicVolume;
            // A callback could keep toggling playback. Always honor a final
            // stop (including unload), but defer further starts or gain changes.
            if (volume > 0f && pass >= MaxAudioSyncPasses)
            {
                _audioRetrySeconds = AudioRetrySeconds;
                return;
            }

            if (_activeAudioHandle is int handle)
            {
                // A previous gain retry may have lost the loop. Recheck retained
                // handles on state sync, even outside the resume window. A new
                // handle may still be inside another play's publication callback.
                int stopsBeforeQuery = _nestedStops;
                if (volume > 0f && (startedHere || CanKeepLoop(handle)))
                {
                    // A mute and resume can invalidate even a positive query
                    // without changing the final requested volume.
                    if (stopsBeforeQuery != _nestedStops || volume != DesiredMusicVolume) continue;
                    if (verifyResume && pass == 0)
                    {
                        _resumeChecksLeft = resumeChecks - 1;
                        break;
                    }

                    // Reapply on each state sync to recover exhausted frame retries.
                    try { audio.SetChannelVolume(handle, volume); }
                    catch (Exception ex)
                    {
                        context.Logger.Warn($"Could not set Maxwell audio channel {handle} volume. {ex.Message}");
                    }

                    // A gain callback may have recycled the handle or requested
                    // another gain. Keep checking ownership until the last write.
                    recovering |= _nestedStops != 0;
                    stopsBeforeQuery = _nestedStops;
                    if (startedHere || CanKeepLoop(handle))
                    {
                        if (stopsBeforeQuery != _nestedStops || volume != DesiredMusicVolume) continue;
                        if (recovering || startedHere) _resumeChecksLeft = ResumeCheckFrames;
                        break;
                    }
                }

                if (!TryStopLoop(context, handle)) return;
                recovering = true;
                continue;
            }

            if (volume == 0f) break;

            _nestedStops = 0;
            // A new channel cannot have been affected by a stop on its predecessor.
            _needsPlaybackConfirmation = false;
            if (!TryStartLoop(context, audio, volume, recovering)) return;
            if (volume == DesiredMusicVolume)
            {
                // A mute and resume during play can end even a same-gain loop.
                if (_nestedStops != 0) _resumeChecksLeft = 1;
                break;
            }
            startedHere = true;
        }

        if (_resumeChecksLeft == 0) _needsPlaybackConfirmation = false;
        _audioRetrySeconds = null;
    }

    private bool TryStartLoop(IClientContext context, IAudioService audio, float volume, bool recovering)
    {
        var request = _lastState;
        bool ShouldRetry() => recovering || _nestedStops != 0 || !ReferenceEquals(request, _lastState);
        int handle;
        try { handle = audio.PlaySoundFile(MaxwellProtocol.MusicOggPath, volume, loop: true); }
        catch (Exception ex) when (ShouldRetry())
        {
            context.Logger.Warn($"Could not start Maxwell audio. {ex.Message}");
            handle = 0;
        }

        if (handle <= 0)
        {
            // Preserve a replacement or a new request received while starting.
            _audioRetrySeconds = ShouldRetry() && DesiredMusicVolume > 0f ? AudioRetrySeconds : null;
            return false;
        }

        _activeAudioHandle = handle;
        // A legacy query may call back into Unload. Do not retain its service afterward.
        Func<int, bool?>? query = null;
        try { query = BindPlaybackQuery(audio, handle); }
        catch (Exception) { /* A missing or incompatible status API leaves playback unknown. */ }
        _queryPlayback = _unloading ? null : query;
        if (_window is { IsOpen: true } window)
            window.SetProperty("maxwell_audio_path", MaxwellProtocol.MusicOggPath);
        context.Logger.Info($"Started looping Maxwell audio '{MaxwellProtocol.MusicOggPath}' (handle={handle}, volume={volume:0.00}).");
        return true;
    }

    private bool CanKeepLoop(int handle)
    {
        bool? playing;
        try { playing = _queryPlayback?.Invoke(handle); }
        catch (Exception) { playing = null; }

        // Gain changes during startup also schedule checks. Only a failed or
        // nested stop makes an unknown result unsafe for the retained channel.
        return playing ?? !_needsPlaybackConfirmation;
    }

    private static Func<int, bool?> BindPlaybackQuery(IAudioService audio, int handle)
    {
        // The SDK default collapses a negative Boolean ownership check to unknown.
        // An implemented nullable query is authoritative even when it returns null.
        var query = BindQuery<bool?>(audio, nameof(IAudioService.QueryOwnedChannelPlaying));
        if (query is not null) return query;

        var owned = BindQuery<bool>(audio, nameof(IAudioService.IsOwnedChannelPlaying));
        // A concrete wrapper can forward an unsupported global query that always returns
        // false. Establish support on this play before treating a later false as loss.
        bool observed = QueryLoop(audio, handle) == true;
        return channel =>
        {
            bool confirmed = owned?.Invoke(channel) == true;
            if (confirmed && observed) return true;
            bool? playing = QueryLoop(audio, channel);
            if (playing == true) observed = true;
            if (confirmed) return true;
            // Global playback alone cannot confirm ownership after a stop.
            return observed && playing == false ? false : null;
        };
    }

    private static Func<int, T>? BindQuery<T>(IAudioService audio, string name)
    {
        // Bind through the loaded interface (including explicit implementations) or a
        // newer host's public method. Neither optional SDK member is a JIT dependency.
        var method = typeof(IAudioService).GetMethod(name, [typeof(int)]) ??
            audio.GetType().GetMethod(name, genericParameterCount: 0, [typeof(int)]);
        if (method?.ReturnType != typeof(T) || method.IsStatic) return null;
        var query = method.CreateDelegate<Func<int, T>>(audio);
        return query.Method.DeclaringType == typeof(IAudioService) ? null : query;
    }

    private static bool? QueryLoop(IAudioService audio, int handle)
    {
        try
        {
            Func<int, bool> global = audio.IsChannelPlaying;
            return global.Method.DeclaringType == typeof(IAudioService) ? null : global(handle);
        }
        catch (Exception) { return null; }
    }

    private bool TryStopLoop(IClientContext context, int handle)
    {
        var audio = context.Game.Audio;
        try
        {
            audio.StopChannel(handle);
        }
        catch (Exception ex)
        {
            // Keep the handle until cleanup succeeds or we resume playback.
            _needsPlaybackConfirmation = true;
            if (!_audioRetrySeconds.HasValue)
                context.Logger.Warn($"Could not stop Maxwell audio channel {handle}. Will retry. {ex.Message}");

            _audioRetrySeconds = AudioRetrySeconds;
            try { audio.SetChannelVolume(handle, 0f); }
            catch (Exception) { /* Still retry the stop if silencing also failed. */ }
            return false;
        }

        _activeAudioHandle = null;
        _queryPlayback = null;
        if (_window is { IsOpen: true } window)
            window.SetProperty("maxwell_audio_path", string.Empty);
        context.Logger.Info($"Stopped Maxwell audio channel {handle}.");
        return true;
    }

    private static string BuildFallbackPetOt() =>
        """
        version 2
        extends "Metadata/Pet/Pet"

        Animated
        {
        	animated_object = "Metadata/Pet/Mods/Maxwell/MaxwellPet.ao"
        }
        """;
}
