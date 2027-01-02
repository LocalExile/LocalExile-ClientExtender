using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// Abstraction bridging the managed <see cref="ClientHostRuntime"/> to either the native Win64 C++ shim
/// (<see cref="NativeShimBridge"/>) or the in-memory deterministic simulator (<see cref="SimulatedNativeBridge"/>).
/// </summary>
public interface INativeBridge : IDisposable
{
    /// <summary>Native action factories.</summary>
    IActionRegistry Actions => throw new NotSupportedException();
    /// <summary>Native presentation policies.</summary>
    IActionPresentationService ActionPresentation => throw new NotSupportedException();

    /// <summary>Detected 3.29 client build identifier.</summary>
    ClientBuildId DetectedBuild { get; }

    /// <summary>Human-readable client build version string (for example <c>3.29.3d</c>).</summary>
    string BuildVersion { get; }

    /// <summary>SHA-256 of the running executable, if available.</summary>
    string? ExecutableSha256 { get; }

    /// <summary>Loaded module base address in process memory.</summary>
    nint ImageBase { get; }

    /// <summary>Whether the caller is executing on the game's main frame thread.</summary>
    bool IsOnGameThread { get; }

    /// <summary>Enumerates all symbols exposed by the underlying shim or address table.</summary>
    IReadOnlyCollection<AddressEntry> EnumerateSymbols();

    /// <summary>Resolves a symbol name to its RVA and runtime address.</summary>
    bool ResolveSymbol(string name, out ulong rva, out nint address);

    /// <summary>Verifies expected hex bytes (with optional <c>??</c> wildcards) at a runtime address.</summary>
    bool VerifyExpectedBytes(nint address, string expectedBytesHex);

    /// <summary>
    /// Installs a byte-verified inline detour at a named symbol. Implementations write <paramref name="trampoline"/>
    /// in place (the caller's storage, e.g. a <c>HookOriginal</c> slot) before the detour goes live.
    /// </summary>
    ulong InstallInlineHook(string symbolName, nint detourTarget, out nint trampoline);

    /// <summary>Installs a vtable slot hook; <paramref name="originalSlot"/> is written in place before the hook goes live.</summary>
    ulong InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot);

    /// <summary>Installs a pre/post inline hook chain callback on a named verified symbol.</summary>
    ulong InstallInlineHookChain(string symbolName, HookPhase phase, int priority, Action<HookContext> callback) =>
        throw new NotSupportedException("Hook chains are not supported by this bridge.");

    /// <summary>Installs a pre/post inline hook chain callback at an explicit address.</summary>
    ulong InstallInlineHookChainAt(nint address, string? expectedBytesHex, HookPhase phase, int priority, Action<HookContext> callback) =>
        throw new NotSupportedException("Hook chains are not supported by this bridge.");

    /// <summary>Installs a pre/post vtable hook chain callback on a vtable slot.</summary>
    ulong InstallVtableHookChain(nint vtableAddress, uint slotIndex, HookPhase phase, int priority, Action<HookContext> callback) =>
        throw new NotSupportedException("Hook chains are not supported by this bridge.");

    /// <summary>Removes an installed hook by handle.</summary>
    bool RemoveHook(ulong hookHandle);

    /// <summary>Reads raw bytes from process (or simulated) memory.</summary>
    void ReadMemory(nint address, Span<byte> destination);

    /// <summary>
    /// Reads code bytes as they were before any installed inline hook patched them; bytes no hook covers are read live.
    /// Bridges that cannot tell fall back to <see cref="ReadMemory"/>.
    /// </summary>
    void ReadOriginalCode(nint address, Span<byte> destination) => ReadMemory(address, destination);

    /// <summary>Whether <see cref="PatchCode"/> works on this bridge.</summary>
    bool SupportsCodePatches => false;

    /// <summary>
    /// Replaces instructions in place, all or none, with the process's other threads suspended (not under Wine/Proton).
    /// Callable from any thread. Throws <see cref="InvalidOperationException"/> with nothing changed when it fails.
    /// </summary>
    void PatchCode(IReadOnlyList<CodePatch> patches) =>
        throw new NotSupportedException("Code patches are not supported by this bridge.");

    /// <summary>
    /// Reads raw bytes only if the whole range is committed, readable memory; returns <c>false</c> instead of faulting.
    /// Bridges that cannot check readability return <c>false</c>.
    /// </summary>
    bool TryReadMemory(nint address, Span<byte> destination) => false;

    /// <summary>Writes raw bytes to process (or simulated) memory.</summary>
    void WriteMemory(nint address, ReadOnlySpan<byte> data);

    /// <summary>
    /// Writes raw bytes only if the whole range is committed, writable memory; returns <c>false</c> instead of faulting.
    /// Bridges that cannot check it return <c>false</c>.
    /// </summary>
    bool TryWriteMemory(nint address, ReadOnlySpan<byte> data) => false;

    /// <summary>Invokes a native symbol inside the SEH/C++ exception wall.</summary>
    nint InvokeNative(string symbolName, ReadOnlySpan<nint> args);

    /// <summary>Invokes a native address with up to 8 mixed integer/float arguments inside the SEH/C++ exception wall.</summary>
    NativeCallResult InvokeNativeEx(nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false) =>
        throw new NotSupportedException("Extended native calls are not supported by this bridge.");

    /// <summary>Registers a per-frame callback executed on the game thread.</summary>
    IDisposable RegisterFrameCallback(Action<float> onFrame);

    /// <summary>Enqueues a callback to execute on the next game-thread drain. Returns <c>false</c> when the queue is full or disposed.</summary>
    bool EnqueueGameThread(Action action);

    /// <summary>Drains queued game-thread callbacks.</summary>
    int DrainGameThreadQueue(float deltaSeconds = 0f, int maxItems = 256);

    /// <summary>Registers a managed file overlay resolver callback.</summary>
    IDisposable RegisterFileOverlayResolver(Func<string, byte[]?> resolver);

    /// <summary>
    /// Updates the managed path portion of the native shim's overlay prefilter so requests for
    /// unrelated stock paths can skip the managed resolver.
    /// </summary>
    void SetFileOverlayKnownPaths(IReadOnlyCollection<string> normalizedPaths) { }

    /// <summary>Whether the bridge exposes a live instance-server connection token for reconnect/zone-change detection.</summary>
    bool SupportsConnectionToken => false;

    /// <summary>
    /// Returns a non-zero connection token identifying the current live instance-server TCP socket
    /// (<c>0</c> when disconnected / login / character select). Changes on every zone transition.
    /// </summary>
    ulong GetActiveConnectionToken() => 0;

    /// <summary>Checks whether a stock game file exists in the underlying archive without necessarily decompressing the entire payload (SDK 1.6.0+).</summary>
    bool HasStockGameFile(string virtualPath) => ReadStockGameFile(virtualPath) is not null;

    /// <summary>Reads a file from the underlying game archive (stock fallback when overlays miss).</summary>
    byte[]? ReadStockGameFile(string virtualPath);

    /// <summary>Whether <see cref="DecompressOodle"/> can run (live verified build with the game's decoder).</summary>
    bool SupportsOodleDecompress => false;

    /// <summary>
    /// Decompresses one Oodle block with the game's own decoder into exactly <paramref name="output"/>.Length bytes.
    /// Implementations are the trust boundary: they must reject empty buffers and buffers larger than
    /// <see cref="NativeShimConstants.OodleMaxDecompressedBytes"/> with <see cref="ArgumentOutOfRangeException"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A buffer is empty or over the limit.</exception>
    /// <exception cref="NotSupportedException">The bridge has no game decoder (or it was disabled after a fault).</exception>
    /// <exception cref="InvalidDataException">The data did not decode to exactly the requested size.</exception>
    /// <exception cref="InvalidOperationException">The decoder faulted; decompression is disabled from then on.</exception>
    void DecompressOodle(ReadOnlySpan<byte> compressed, Span<byte> output) =>
        throw new NotSupportedException("Oodle decompression requires the live native shim.");

    /// <summary>Notifies the engine's asset invalidator (<c>0x141010560</c>) that a virtual path changed.</summary>
    void InvalidateCachedAsset(string virtualPath);

    /// <summary>Notifies the engine's asset invalidator (<c>0x141010560</c>) that a virtual path changed and returns the native <see cref="NmStatus"/>.</summary>
    NmStatus InvalidateCachedAssetWithStatus(string virtualPath)
    {
        InvalidateCachedAsset(virtualPath);
        return NmStatus.Ok;
    }

    /// <summary>Invokes the engine's full asset hot-reload routine (<c>files.hot_reload_all</c>, <c>0x1011270</c>; ABI 0.12.0).</summary>
    NmStatus HotReloadAllAssets() => NmStatus.ErrNotSupportedOnPlatform;

    /// <summary>Registers a host ruleset receiver for S→C <c>0x2c9</c> updates.</summary>
    IDisposable RegisterRulesetReceiver(byte rulesetId, Action<ReadOnlyMemory<byte>> onPayload);

    /// <summary>Sends a C→S <c>0x2ca</c> ruleset packet.</summary>
    void SendRulesetPacket(byte rulesetId, ReadOnlySpan<byte> payload);

    /// <summary>Registers a chat channel interceptor for S→C <c>0x17</c> lines.</summary>
    IDisposable RegisterChatInterceptor(Func<string, string, bool> onIncomingChat);

    /// <summary>Sends a C→S <c>0x15</c> chat command line.</summary>
    void SendChatLine(string text);

    /// <summary>Appends a strictly local client-side message to PoE's chat box without sending <c>C→S 0x15</c> (SDK 1.6.0+).</summary>
    void AddLocalChatMessage(string text, string? sender = null, uint argbColor = 0) { }

    /// <summary>
    /// Attempts to append a strictly local client-side message to PoE's chat box without sending <c>C→S 0x15</c>,
    /// returning <c>false</c> when the native chat control is not yet ready so callers can retry on a later frame.
    /// </summary>
    bool TryAddLocalChatMessage(string text, string? sender = null, uint argbColor = 0)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        AddLocalChatMessage(text, sender, argbColor);
        return true;
    }

    /// <summary>Registers a raw opcode handler group (<c>0x2fc+</c>).</summary>
    IDisposable RegisterRawOpcodeReceiver(ushort opcode, Action<ReadOnlyMemory<byte>> onPayload);

    /// <summary>Registers an inclusive raw opcode handler group (<c>0x2fc+</c>).</summary>
    IDisposable RegisterRawOpcodeGroup(ushort minOpcode, ushort maxOpcode, Action<ushort, ReadOnlyMemory<byte>> onPayload) =>
        NoopDisposable.Instance;

    /// <summary>Registers an inclusive stream-reading opcode handler group (<c>0x2fc+</c>).</summary>
    IDisposable RegisterRawOpcodeStreamHandler(ushort minOpcode, ushort maxOpcode, Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool> onStream) =>
        NoopDisposable.Instance;

    /// <summary>Reads <paramref name="destination"/>.Length bytes from a native <c>BufferStreamIn</c> handle.</summary>
    bool StreamRead(nint streamHandle, Span<byte> destination) => false;

    /// <summary>Sends a raw opcode payload.</summary>
    void SendRawPacket(ushort opcode, ReadOnlySpan<byte> payload);

    /// <summary>Invokes a GEAL function or event on a world object.</summary>
    GealInvocationResult InvokeGeal(uint objectId, string entryName, bool isEvent, ReadOnlySpan<GealValue> args);

    /// <summary>Plays an audio event or <c>.ogg</c> file, returning a channel handle.</summary>
    int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume);

    /// <summary>Plays an audio event or <c>.ogg</c> file with optional infinite looping, returning a channel handle.</summary>
    int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume, bool loop) =>
        PlayAudio(pathOrEvent, isFmodEvent, volume);

    /// <summary>
    /// Plays an audio event or <c>.ogg</c> file and atomically returns its channel handle and instance token.
    /// Recycling bridges must issue increasing, nonzero tokens atomically with playback.
    /// </summary>
    int PlayAudioWithToken(string pathOrEvent, bool isFmodEvent, float volume, bool loop, out long channelToken)
    {
        int handle = PlayAudio(pathOrEvent, isFmodEvent, volume, loop);
        channelToken = 0;
        return handle;
    }

    /// <summary>Updates linear volume (0.0 to 1.0) on an active audio channel.</summary>
    void SetAudioVolume(int channelHandle, float volume) { }

    /// <summary>
    /// Updates linear volume (0.0 to 1.0) on an active audio channel and returns whether the update was applied.
    /// The default implementation provides best-effort compatibility for legacy bridges that only implement
    /// <see cref="SetAudioVolume"/>.
    /// </summary>
    bool TrySetAudioVolume(int channelHandle, float volume)
    {
        SetAudioVolume(channelHandle, volume);
        return true;
    }

    /// <summary>Applies volume only to the indicated playback instance on a recycling bridge.</summary>
    bool TrySetAudioVolume(int channelHandle, float volume, long expectedToken) =>
        expectedToken == 0 && TrySetAudioVolume(channelHandle, volume);

    /// <summary>Returns <c>true</c> if the audio channel is currently playing.</summary>
    bool IsAudioPlaying(int channelHandle) => false;

    // Inspect the bound method once, including explicit interface implementations.
    // A weak key lets the bridge and its load context go away together.
    private static readonly ConditionalWeakTable<INativeBridge, Type> AudioQueryImplementations = new();

    /// <summary>
    /// Returns <c>true</c> when playback status is available. Existing bridges implementing
    /// <see cref="IsAudioPlaying"/> support pruning by default. The interface fallback alone
    /// cannot distinguish unsupported queries from completed playback.
    /// </summary>
    bool SupportsAudioPlayingQuery => AudioQueryImplementations.GetValue(this, static bridge =>
        ((Func<int, bool>)bridge.IsAudioPlaying).Method.DeclaringType ?? typeof(INativeBridge)) != typeof(INativeBridge);

    /// <summary>
    /// Queries whether an audio channel is currently playing, distinguishing confirmed completion
    /// (<c>return true, isPlaying == false</c>) from unsupported or failed queries (<c>return false</c>).
    /// </summary>
    bool TryQueryAudioPlaying(int channelHandle, out bool isPlaying)
    {
        if (!SupportsAudioPlayingQuery)
        {
            isPlaying = false;
            return false;
        }

        isPlaying = IsAudioPlaying(channelHandle);
        return true;
    }

    /// <summary>Stops an audio channel.</summary>
    void StopAudio(int channelHandle);

    /// <summary>
    /// Stops an audio channel and returns whether the stop completed cleanly.
    /// Default implementation forwards to <see cref="StopAudio"/> and assumes success for legacy bridges.
    /// </summary>
    bool TryStopAudio(int channelHandle)
    {
        StopAudio(channelHandle);
        return true;
    }

    /// <summary>
    /// Stops an audio channel only if it still matches <paramref name="expectedToken"/> (when non-zero).
    /// Default implementation fails closed for nonzero tokens unless a bridge implements atomic
    /// conditional stopping (preserving binary compatibility with legacy bridges).
    /// </summary>
    bool TryStopAudio(int channelHandle, long expectedToken)
    {
        if (expectedToken != 0)
        {
            return false;
        }

        return TryStopAudio(channelHandle);
    }

    /// <summary>Returns the live native 3.29 UI root control pointer, or <c>0</c> if unavailable.</summary>
    nint GetNativeUiRoot() => nint.Zero;

    /// <summary>Creates and loads a live native 3.29 <c>Frame</c> window from a <c>.ui</c> virtual path (returns 0 when simulated or root not yet captured).</summary>
    nint CreateNativeUiWindow(string virtualPath) => nint.Zero;

    /// <summary>Like <see cref="CreateNativeUiWindow(string)"/>, with the .ui's top-level ids checked first.</summary>
    /// <param name="rootIds">The .ui's top-level control ids, '\n'-separated, or null if unknown. When given, the native side refuses
    /// to load over an id the parent already has (the game would delete every child of the parent).</param>
    nint CreateNativeUiWindow(string virtualPath, string? rootIds) => CreateNativeUiWindow(virtualPath);

    /// <summary>Creates and loads a live native 3.29 <c>Frame</c> window directly under <paramref name="parentControl"/>.</summary>
    nint CreateNativeUiWindowInto(nint parentControl, string virtualPath) => nint.Zero;

    /// <summary>Like <see cref="CreateNativeUiWindowInto(nint, string)"/>, with the .ui's top-level ids checked first.</summary>
    nint CreateNativeUiWindowInto(nint parentControl, string virtualPath, string? rootIds) => CreateNativeUiWindowInto(parentControl, virtualPath);

    /// <summary>Finds a child control by dot-separated id path inside a live native 3.29 UI control.</summary>
    nint FindNativeUiChild(nint parentControl, string dotPath) => nint.Zero;

    /// <summary>Sets visibility on a live native 3.29 UI control.</summary>
    void SetNativeUiVisible(nint control, bool visible) { }

    /// <summary>Sets text on a live native 3.29 Label (<c>isButton=false</c>) or Button (<c>isButton=true</c>).</summary>
    void SetNativeUiText(nint control, string text, bool isButton) { }

    /// <summary>Reads the absolute screen rectangle of a live native 3.29 UI control.</summary>
    bool TryGetNativeUiRect(nint control, out UiRect rect) { rect = default; return false; }

    /// <summary>Sets the relative position of a live native 3.29 UI control.</summary>
    void SetNativeUiPosition(nint control, float x, float y) { }

    /// <summary>Sets the size of a live native 3.29 UI control.</summary>
    void SetNativeUiSize(nint control, float width, float height) { }

    /// <summary>Applies a native UI font face and optional point size (0 = face default) to a live 3.29 UI control.</summary>
    bool SetNativeUiFont(nint control, string fontId, uint fontSize) => false;

    /// <summary>Sets a live native 3.29 UI control's background style color (SDK 0xRRGGBBAA).</summary>
    bool SetNativeUiBackgroundColor(nint control, uint rgba) => false;

    /// <summary>Sets a live native 3.29 UI control's pixel border style color (SDK 0xRRGGBBAA).</summary>
    bool SetNativeUiBorderColor(nint control, uint rgba) => false;

    /// <summary>Sets a live native 3.29 UI control's foreground/text style color (SDK 0xRRGGBBAA).</summary>
    bool SetNativeUiForegroundColor(nint control, uint rgba) => false;

    /// <summary>Sets a live native 3.29 UI control's outline style color (SDK 0xRRGGBBAA).</summary>
    bool SetNativeUiOutlineColor(nint control, uint rgba) => false;

    /// <summary>Sets a live native 3.29 UI control's glow style color (SDK 0xRRGGBBAA).</summary>
    bool SetNativeUiGlowColor(nint control, uint rgba) => false;

    /// <summary>Sets or clears a live native 3.29 UI control's background sprite path.</summary>
    bool SetNativeUiBackgroundTexture(nint control, string texturePath) => false;

    /// <summary>Sets or clears a live native 3.29 UI control's eight border sprite paths.</summary>
    bool SetNativeUiBorderSprites(nint control, IReadOnlyList<string> texturePaths) => false;

    /// <summary>Sets the .ui auto_size layout flags on a live native 3.29 UI control.</summary>
    bool SetNativeUiAutoSize(nint control, bool autoWidth, bool autoHeight) => false;

    /// <summary>Sets the .ui empty_text placeholder on a live native 3.29 TextBox.</summary>
    bool SetNativeUiTextBoxEmptyText(nint control, string text) => false;

    /// <summary>Sets a live native 3.29 Label's text alignment.</summary>
    bool SetNativeUiTextAlign(nint control, UiTextAlign align) => false;

    /// <summary>Replaces a live native 3.29 Button/ImageButton state image from a virtual image path.</summary>
    bool SetNativeUiButtonImage(nint control, UiButtonImageState state, string texturePath) => false;

    /// <summary>Measures UTF-8 text with a live native 3.29 control's current text style.</summary>
    bool TryMeasureNativeUiText(nint control, string text, out float width, out float height) { width = 0f; height = 0f; return false; }

    /// <summary>Sets the enabled state of a live native 3.29 UI control.</summary>
    void SetNativeUiEnabled(nint control, bool enabled) { }

    /// <summary>Reads the enabled state of a live native 3.29 UI control.</summary>
    bool TryGetNativeUiEnabled(nint control, out bool enabled) { enabled = false; return false; }

    /// <summary>Detaches <paramref name="childControl"/> from <paramref name="parentControl"/>.</summary>
    bool RemoveNativeUiChild(nint parentControl, nint childControl) => false;

    /// <summary>Destroys a live native 3.29 UI control.</summary>
    void DestroyNativeUiControl(nint control) { }

    /// <summary>Reads the current UTF-8 text of a live native 3.29 <c>TextBox</c>.</summary>
    string? GetNativeUiTextBoxText(nint textboxControl) => null;

    /// <summary>Sets the text of a live native 3.29 <c>TextBox</c>.</summary>
    void SetNativeUiTextBoxText(nint textboxControl, string text) { }

    /// <summary>Subscribes a managed callback to a live native 3.29 <c>TextBox</c> changed event.</summary>
    IDisposable SubscribeNativeUiTextBoxChanged(nint textboxControl, Action onChanged) => NoopDisposable.Instance;

    /// <summary>Subscribes a managed callback to a live native 3.29 <c>TextBox</c> submitted event.</summary>
    IDisposable SubscribeNativeUiTextBoxSubmitted(nint textboxControl, Action onSubmitted) => NoopDisposable.Instance;

    /// <summary>Reads the checked state of a live native 3.29 <c>CheckBox</c>.</summary>
    bool? GetNativeUiCheckBoxChecked(nint checkboxControl) => null;

    /// <summary>Sets the checked state of a live native 3.29 <c>CheckBox</c>.</summary>
    void SetNativeUiCheckBoxChecked(nint checkboxControl, bool isChecked) { }

    /// <summary>Subscribes a managed callback to a live native 3.29 <c>CheckBox</c> changed event.</summary>
    IDisposable SubscribeNativeUiCheckBoxChanged(nint checkboxControl, Action onChanged) => NoopDisposable.Instance;

    /// <summary>Subscribes a managed callback to a live native 3.29 Button's clicked event list.</summary>
    IDisposable SubscribeNativeUiClick(nint buttonControl, Action onClicked) => NoopDisposable.Instance;

    /// <summary>Reads live visibility of a native 3.29 UI control (including ancestor visibility).</summary>
    bool TryGetNativeUiVisible(nint control, out bool visible) { visible = false; return false; }

    /// <summary>Reads the native <c>id</c> string (<c>Control+0x1b8</c>) of a live 3.29 UI control.</summary>
    string? GetNativeUiId(nint control) => null;

    /// <summary>Reads the primary vtable address (<c>*(uint64_t*)control</c>) of a live 3.29 UI control.</summary>
    ulong GetNativeUiVtable(nint control) => 0;

    /// <summary>Reads the numeric tag (<c>Control+0x1d8</c>) of a live 3.29 UI control.</summary>
    uint GetNativeUiTag(nint control) => 0;

    /// <summary>Reads the parent pointer (<c>Control+0x1e0</c>) of a live 3.29 UI control.</summary>
    nint GetNativeUiParent(nint control) => nint.Zero;

    /// <summary>Enumerates direct native child pointers (<c>Control+0xb8</c>) of a live 3.29 UI control.</summary>
    IReadOnlyList<nint> GetNativeUiChildren(nint control) => [];

    /// <summary>Sets control width via native <c>Control::SetWidth</c>.</summary>
    void SetNativeUiWidth(nint control, float width) { }

    /// <summary>Sets control height via native <c>Control::SetHeight</c>.</summary>
    void SetNativeUiHeight(nint control, float height) { }

    /// <summary>Sets horizontal/vertical layout anchors and offsets on a native 3.29 UI control.</summary>
    void SetNativeUiAnchor(nint control, byte xAnchor, float xOffset, byte yAnchor, float yOffset) { }

    /// <summary>Enables or disables automatic width sizing on a native control.</summary>
    void SetNativeUiAutoWidth(nint control, bool enabled) { }

    /// <summary>Triggers a native <c>Layout::Update</c> recalculation on a control.</summary>
    void UpdateNativeUiLayout(nint control) { }

    /// <summary>Creates a pool-allocated native <c>CheckBox</c> child under <paramref name="parentControl"/>.</summary>
    nint CreateNativeUiCheckBoxChild(nint parentControl, string caption, bool initialChecked) => nint.Zero;

    /// <summary>Returns the current <see cref="PreGameScreen"/> derived from <c>StateStack</c>.</summary>
    PreGameScreen GetPreGameScreen() => PreGameScreen.Unknown;

    /// <summary>
    /// Reads the native screen state once and serves every screen query from that copy until the
    /// returned scope is disposed. Use it around code that asks many screen questions in one frame.
    /// </summary>
    IDisposable? BeginScreensSnapshot() => null;

    /// <summary>Returns the active <c>InGameUI*</c> pointer (changes across every zone transition).</summary>
    nint GetInGameUiHandle() => nint.Zero;

    /// <summary>Returns the bitmask of currently visible stock in-game panels.</summary>
    GamePanel GetActivePanels() => GamePanel.None;

    /// <summary>Returns the live native control handle for a stock panel (or <see cref="nint.Zero"/>).</summary>
    nint GetPanelControlHandle(GamePanel panel) => nint.Zero;

    /// <summary>Returns the preferred native parent control handle for a managed <see cref="ScreenSlot"/> (or <see cref="nint.Zero"/> if inactive).</summary>
    nint GetSlotParentHandle(ScreenSlot slot) => nint.Zero;

    /// <summary>Character creation parent, including while its league overlay covers it.</summary>
    nint GetCreateCharacterFrame() => GetSlotParentHandle(ScreenSlot.CreateCharacterBar);

    /// <summary>Checks a previously filled card against the current overlay before mutating its stack.</summary>
    bool IsLeagueCardLive(nint overlay, LeagueCardInfo card) =>
        GetPreGameScreen() is PreGameScreen.LeagueOverlay or PreGameScreen.CreateCharacter
        && GetNativeUiChildren(card.CardHandle).Contains(card.ModeStackHandle);

    /// <summary>Returns metadata for the currently selected stash tab, or <c>null</c>.</summary>
    StashTabInfo? GetActiveStashTab() => null;

    /// <summary>Returns whether the corner minimap (<c>InGameUI+0x6e0</c>) is currently visible.</summary>
    bool IsMinimapVisible() => false;

    /// <summary>Returns whether a right side panel (<c>InGameUI+0x610</c>) is currently visible.</summary>
    bool IsRightSidePanelOpen() => false;

    /// <summary>Registers a callback fired after <c>LeagueOverlay::Fill</c> rebuilds league cards.</summary>
    IDisposable RegisterLeagueOverlayFilledCallback(Action<nint, IReadOnlyList<LeagueCardInfo>> onFilled) => NoopDisposable.Instance;

    /// <summary>Returns whether a PoE text input control (<c>TextBox</c>, chat, search) currently has keyboard focus.</summary>
    bool IsTextInputFocused() => false;

    /// <summary>Registers a low-level suppressible keyboard hook callback (return <c>true</c> to suppress).</summary>
    IDisposable RegisterKeyCallback(Func<KeyEventArgs, bool> onKey) => NoopDisposable.Instance;

    /// <summary>Registers a low-level suppressible mouse hook callback (return <c>true</c> to suppress).</summary>
    IDisposable RegisterMouseCallback(Func<MouseEventArgs, bool> onMouse) => NoopDisposable.Instance;

    /// <summary>Registers a low-level suppressible character (<c>WM_CHAR</c>) hook callback (return <c>true</c> to suppress) (SDK 1.6.0+).</summary>
    IDisposable RegisterCharCallback(Func<CharEventArgs, bool> onChar) => NoopDisposable.Instance;

    /// <summary>Returns the currently hovered native <c>UI::Control*</c> pointer, or <see cref="nint.Zero"/>.</summary>
    nint GetHoveredControlHandle() => nint.Zero;

    /// <summary>Returns a snapshot of the currently hovered inventory/stash item, or <c>null</c>.</summary>
    HoveredItemInfo? GetHoveredItem() => null;

    /// <summary>Returns a snapshot of the item currently held on the cursor or in currency use mode, or <c>null</c>.</summary>
    CursorItemInfo? GetCursorItem() => null;

    /// <summary>The hovered control, hovered item and cursor item together. A bridge reading them from one native
    /// state answers this with a single read (the default asks the three methods above).</summary>
    (nint Control, HoveredItemInfo? Item, CursorItemInfo? Cursor) GetHoverSnapshot() =>
        (GetHoveredControlHandle(), GetHoveredItem(), GetCursorItem());

    /// <summary>Registers a pre-hook on <c>C→S 0x12</c> (<c>WriteCreateCharacter_0x12</c>); returns modified start-state or <c>null</c> for unchanged.</summary>
    IDisposable RegisterCharacterCreatingCallback(Func<string, string, string, string?> onCreating) => NoopDisposable.Instance;

    /// <summary>Registers a callback fired on <c>S→C 0x13</c> (<c>CreateCharacterState::OnCreateResult</c>).</summary>
    IDisposable RegisterCharacterCreatedCallback(Action<string, string, ushort> onCreated) => NoopDisposable.Instance;

    /// <summary>Reads text from the system clipboard, or <c>null</c> if unavailable.</summary>
    string? GetClipboardText() => null;

    /// <summary>Writes text to the system clipboard.</summary>
    void SetClipboardText(string text) { }

    /// <summary>Reads a client stat.</summary>
    int ReadStat(string statKey, int defaultValue);

    /// <summary>Writes a display-only local client stat.</summary>
    void WriteLocalStat(string statKey, int value);

    /// <summary>Removes a display-only local client stat override if present.</summary>
    void RemoveLocalStat(string statKey) { }

    /// <summary>Returns tracked world objects in the current area.</summary>
    IReadOnlyCollection<WorldObjectInfo> GetWorldObjects();

    /// <summary>
    /// Spawns a client-only world object from an extensionless <c>.ot</c> metadata path
    /// (an optional trailing <c>.ot</c> suffix is normalized; non-<c>.ot</c> asset extensions such as <c>.ao</c> or <c>.epk</c> are rejected).
    /// </summary>
    uint SpawnClientObject(string metadataPath, float x, float y, float z);

    /// <summary>
    /// Spawns a client-only world object with explicit yaw rotation and uniform scale from an extensionless <c>.ot</c> metadata path
    /// (an optional trailing <c>.ot</c> suffix is normalized; non-<c>.ot</c> asset extensions such as <c>.ao</c> or <c>.epk</c> are rejected).
    /// </summary>
    uint SpawnClientObject(string metadataPath, float x, float y, float z, float rotationRadians, float scale) =>
        SpawnClientObject(metadataPath, x, y, z);

    /// <summary>Removes a client-only world object.</summary>
    bool RemoveClientObject(uint objectId);

    /// <summary>
    /// Plays an effect on a world object using an extensionless <c>.ot</c> metadata path (optional <c>.ot</c> suffix),
    /// an <c>.ao</c> asset path, or a bare GEAL entity function name. Other asset paths (such as <c>.epk</c>) are rejected cleanly.
    /// </summary>
    void PlayEffect(uint targetObjectId, string effectPath);

    /// <summary>
    /// Spawns a live <c>.ao</c> effect and returns a handle that can be moved, updated, or stopped (ABI 0.11.0).
    /// Other paths (such as <c>.epk</c>) return <see cref="EffectHandle.Invalid"/>.
    /// </summary>
    EffectHandle PlayEffect(string effectPath, EffectPlacement placement) => EffectHandle.Invalid;

    /// <summary>Updates the transform of a live effect handle (ABI 0.11.0).</summary>
    bool SetEffectTransform(
        EffectHandle effect, WorldPosition3D position, float rotationRadians, float scale = 1f) => false;

    /// <summary>Updates a named <c>custom_parameter</c> on a live effect handle (ABI 0.11.0).</summary>
    bool SetEffectParameter(
        EffectHandle effect, string name, float x, float y = 0f, float z = 0f, float w = 0f) => false;

    /// <summary>Stops a live effect handle (ABI 0.11.0).</summary>
    void StopEffect(EffectHandle effect, bool letParticlesFinish = true) { }

    /// <summary>Preloads an <c>.ao</c> effect asset through the client resource cache; <c>false</c> for other paths (ABI 0.11.0).</summary>
    bool PreloadEffect(string effectPath) => false;

    /// <summary>Subscribes a callback for native shader and effect-graph compile errors (ABI 0.11.0).</summary>
    void SetShaderDiagCallback(Action<uint, uint, string>? callback) { }

    /// <summary>Tries to query the live world position of a named bone on an entity (ABI 0.11.0).</summary>
    bool TryGetBoneWorldPosition(uint entityId, string boneName, out WorldPosition3D position)
    {
        position = default;
        return false;
    }

    /// <summary>Returns the live local player entity snapshot, or <c>null</c> when outside an area.</summary>
    WorldEntitySnapshot? GetLocalPlayerEntity() => null;

    /// <summary>Enumerates live world entities matching <paramref name="query"/> (or all entities when <c>null</c>).</summary>
    IReadOnlyList<WorldEntitySnapshot> GetWorldEntities(WorldEntityQuery? query = null) => [];

    /// <summary>Looks up a single live world entity by its id, or <c>null</c> if absent.</summary>
    WorldEntitySnapshot? GetWorldEntity(uint entityId) => null;

    /// <summary>Reads a numeric stat on an entity (<c>entityId == 0</c> targets the local player).</summary>
    bool TryReadEntityStat(uint entityId, int statId, out int value)
    {
        value = 0;
        return false;
    }

    /// <summary>Sets a display-only local numeric stat on an entity (<c>entityId == 0</c> targets the local player).</summary>
    void SetLocalEntityStat(uint entityId, int statId, int value) { }

    /// <summary>
    /// Removes a display-only local entity stat override if supported by the bridge.
    /// Returns <c>false</c> when the bridge only supports overwriting via <see cref="SetLocalEntityStat"/>.
    /// </summary>
    bool TryRemoveLocalEntityStat(uint entityId, int statId) => false;

    /// <summary>Enumerates all numeric stats on an entity (<c>entityId == 0</c> targets the local player), including high-ID (<c>&gt;= 0x10000</c>) stats.</summary>
    IReadOnlyDictionary<int, int> GetAllEntityStats(uint entityId) => new Dictionary<int, int>();

    /// <summary>Reads the current live area metadata snapshot, or <c>null</c> when outside an area.</summary>
    AreaInfo? GetAreaInfo() => null;

    /// <summary>Registers native area entered/left lifecycle callbacks.</summary>
    IDisposable RegisterAreaLifecycleCallback(Action<AreaInfo> onAreaEntered, Action<string> onAreaLeft) => NoopDisposable.Instance;

    /// <summary>Reads the current active item-filter state snapshot.</summary>
    ItemFilterState GetItemFilterState() => ItemFilterState.Empty;

    /// <summary>Triggers a game-thread reload of the active item filter.</summary>
    bool ReloadItemFilter() => false;

    /// <summary>Reads cached filter visibility/style/label-rect for a ground world-item entity.</summary>
    ItemFilterResult GetWorldItemFilterResult(uint entityId) => ItemFilterResult.Unevaluated;

    /// <summary>Evaluates an item or world-item entity against the active item filter.</summary>
    ItemFilterResult EvaluateItemFilter(uint entityId) => ItemFilterResult.Unevaluated;

    /// <summary>Registers a callback fired when the client finishes loading/reloading/clearing an item filter.</summary>
    IDisposable RegisterItemFilterReloadCallback(Action<bool, string, ItemFilterState?> onReloaded) => NoopDisposable.Instance;

    /// <summary>Reads the current live in-game camera state snapshot.</summary>
    CameraState GetCameraState() => CameraState.Invalid;

    /// <summary>Projects a 3D world point to 2D screen pixel coordinates via the active camera.</summary>
    bool TryCameraWorldToScreen(float worldX, float worldY, float worldZ, out float screenX, out float screenY)
    {
        screenX = 0f;
        screenY = 0f;
        return false;
    }

    /// <summary>Sets the camera zoom override (<c>&lt; 0f</c> clears back to stock <c>-1.0f</c>).</summary>
    void SetCameraZoomOverride(float zoomOverride) { }

    // ── Phase 4 (ABI 0.5.0): Rich dynamic UI controls ──────────────────────────────────────────

    /// <summary>Dynamically creates a slab-pooled native UI control of <paramref name="kind"/> under <paramref name="parentControl"/>.</summary>
    nint CreateNativeUiControl(nint parentControl, UiControlKind kind, string? id = null) => nint.Zero;

    /// <summary>
    /// Dynamically creates a stock or registered native UI control by type name (resolving the plain
    /// <c>nm_ui_create_control_by_name</c> export at runtime; a shim without the export returns zero).
    /// </summary>
    nint CreateNativeUiControlByName(nint parentControl, string controlTypeName, string? id = null) => nint.Zero;

    /// <summary>Loads and binds a virtual texture path onto a native <c>Picture</c> control.</summary>
    void SetNativeUiPictureTexture(nint pictureControl, string texturePath, bool resizeToImage = false) { }

    /// <summary>Reads vertical scroll offset and maximum scroll offset of a native <c>ScrollableFrame</c>.</summary>
    bool TryGetNativeUiScrollState(nint scrollableControl, out float offset, out float maxOffset)
    {
        offset = 0f;
        maxOffset = 0f;
        return false;
    }

    /// <summary>Sets the vertical scroll offset of a native <c>ScrollableFrame</c>.</summary>
    void SetNativeUiScrollOffset(nint scrollableControl, float offset) { }

    /// <summary>Sets the vertical scroll range of a native <c>ScrollableFrame</c>.</summary>
    void SetNativeUiScrollRange(nint scrollableControl, float minOffset, float maxOffset) { }

    /// <summary>Recomputes native content bounds of a <c>ScrollableFrame</c>.</summary>
    void UpdateNativeUiScrollContentBounds(nint scrollableControl) { }

    /// <summary>Appends a tab to a native <c>TabContainer</c>, returning the tab's content container pointer.</summary>
    nint AddNativeUiTab(nint tabContainerControl, string title, string? iconPath = null, bool hidden = false) => nint.Zero;

    /// <summary>Selects a tab by zero-based index on a native <c>TabContainer</c>.</summary>
    void SelectNativeUiTab(nint tabContainerControl, int index) { }

    /// <summary>Clears all tabs from a native <c>TabContainer</c>.</summary>
    void ClearNativeUiTabs(nint tabContainerControl) { }

    /// <summary>
    /// Sets the background/foreground colours of a tab at <paramref name="index"/> in a native <c>TabContainer</c>.
    /// Colours are ARGB packed; <c>null</c> leaves that field unchanged. Returns <c>false</c> if unsupported.
    /// </summary>
    bool TrySetNativeUiTabColors(nint tabContainerControl, int index, uint? backgroundColor, uint? foregroundColor) => false;

    /// <summary>Reads tab count and active tab index from a native <c>TabContainer</c>.</summary>
    bool TryGetNativeUiTabState(nint tabContainerControl, out int count, out int activeIndex)
    {
        count = 0;
        activeIndex = -1;
        return false;
    }

    /// <summary>Subscribes to active tab changes on a native <c>TabContainer</c>.</summary>
    IDisposable SubscribeNativeUiTabChanged(nint tabContainerControl, Action<int> onChanged) => NoopDisposable.Instance;

    /// <summary>Appends an item to a native <c>ComboBox</c>, returning its zero-based index (or <c>-1</c> on failure).</summary>
    int AddNativeUiComboBoxItem(nint comboBoxControl, string text, bool enabled = true, uint tag = 0) => -1;

    /// <summary>Clears all items from a native <c>ComboBox</c>.</summary>
    void ClearNativeUiComboBoxItems(nint comboBoxControl) { }

    /// <summary>Sets the selected index of a native <c>ComboBox</c>.</summary>
    bool SetNativeUiComboBoxSelectedIndex(nint comboBoxControl, int index) => false;

    /// <summary>Reads item count, selected index, and selected text from a native <c>ComboBox</c>.</summary>
    bool TryGetNativeUiComboBoxState(nint comboBoxControl, out int count, out int selectedIndex, out string? selectedText)
    {
        count = 0;
        selectedIndex = -1;
        selectedText = null;
        return false;
    }

    /// <summary>Reads whether a native <c>ComboBox</c>'s dropdown list is open; <c>false</c> when it cannot be read.</summary>
    bool TryGetNativeUiComboBoxOpen(nint comboBoxControl, out bool open)
    {
        open = false;
        return false;
    }

    /// <summary>Closes a native <c>ComboBox</c>'s open dropdown list; <c>false</c> when it was not open or could not be closed.</summary>
    bool TryCloseNativeUiComboBoxDropDown(nint comboBoxControl) => false;

    /// <summary>Reads a native <c>ComboBox</c>'s dropdown list height (virtual UI units); <c>false</c> when it cannot be read.</summary>
    bool TryGetNativeUiComboBoxDropHeight(nint comboBoxControl, out int height)
    {
        height = 0;
        return false;
    }

    /// <summary>Sets a native <c>ComboBox</c>'s dropdown list height (virtual UI units, &gt; 0); <c>false</c> when it cannot be set.</summary>
    bool TrySetNativeUiComboBoxDropHeight(nint comboBoxControl, int height) => false;

    /// <summary>Subscribes to selection changes on a native <c>ComboBox</c>.</summary>
    IDisposable SubscribeNativeUiComboBoxSelectionChanged(nint comboBoxControl, Action<int> onChanged) => NoopDisposable.Instance;

    /// <summary>Inserts a child control row into a native <c>ControlListBox</c> at <paramref name="index"/> with optional <paramref name="userData"/>.</summary>
    bool InsertNativeUiListBoxItem(nint listBoxControl, int index, nint childControl, ulong userData = 0) => false;

    /// <summary>Clears all items from a native <c>ControlListBox</c>.</summary>
    void ClearNativeUiListBoxItems(nint listBoxControl) { }

    /// <summary>Sets the selected index on a native <c>ControlListBox</c>.</summary>
    bool SetNativeUiListBoxSelectedIndex(nint listBoxControl, int index) => false;

    /// <summary>Clears the active selection on a native <c>ControlListBox</c>.</summary>
    void ClearNativeUiListBoxSelection(nint listBoxControl) { }

    /// <summary>Reads item count and selected index from a native <c>ControlListBox</c>.</summary>
    bool TryGetNativeUiListBoxState(nint listBoxControl, out int count, out int selectedIndex)
    {
        count = 0;
        selectedIndex = -1;
        return false;
    }

    /// <summary>Subscribes to selection changes on a native <c>ControlListBox</c>.</summary>
    IDisposable SubscribeNativeUiListBoxSelectionChanged(nint listBoxControl, Action<int> onChanged) => NoopDisposable.Instance;

    // ── Phase 4 (ABI 0.5.0): Stock item tooltip augmentation ───────────────────────────────────

    /// <summary>Registers the host callback invoked on <c>ui.item_popup_rebuild</c> to augment stock item tooltips.</summary>
    IDisposable RegisterItemTooltipBuildCallback(Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> callback) => NoopDisposable.Instance;

    /// <summary>
    /// Marks any currently displayed hovered stock item tooltip(s) dirty so PoE rebuilds them on the next tick.
    /// Safe to call from any thread.
    /// </summary>
    bool InvalidateHoveredItemTooltip() => false;

    // ── Phase 4 (ABI 0.5.0): Custom stash affinity routing & bitset hooks ──────────────────────

    /// <summary>Registers the host callback invoked on <c>ui.stash_get_affinity_targets</c> (<c>0xa83460</c>) for Ctrl+Click routing.</summary>
    IDisposable RegisterStashAffinityRouteCallback(Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>> callback) => NoopDisposable.Instance;

    /// <summary>Registers the host callback invoked on <c>items.compute_affinity_bitset</c> (<c>0x1589b20</c>) for stock affinity bits.</summary>
    IDisposable RegisterStashAffinityBitsetCallback(Func<StashAffinityItemContext, uint> callback) => NoopDisposable.Instance;

    // ── Phase 4 (ABI 0.5.0): Live native Extend registries ─────────────────────────────────────

    /// <summary>Registers a custom GEAL built-in directly in <c>geal.builtin_factory_table</c>.</summary>
    IDisposable RegisterNativeGealBuiltin(string name, bool hasReturnValue, Func<uint, GealArguments, GealValue> handler) => NoopDisposable.Instance;

    /// <summary>Whether the underlying bridge drives native <c>ClientRuleset</c> vtable lifecycle callbacks directly from the engine.</summary>
    bool DrivesNativeRulesetLifecycle => false;

    /// <summary>Registers a native ruleset proxy into an unoccupied slot of <c>rulesets.creator_table</c>.</summary>
    IDisposable RegisterNativeRuleset(
        byte rulesetId,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft) => NoopDisposable.Instance;

    /// <summary>Registers a native ruleset proxy with full 7-callback vtable wiring (<c>OnCreated</c>/<c>OnScriptEvent</c>/<c>OnTick</c>) (SDK 1.6.0+).</summary>
    IDisposable RegisterNativeRuleset(
        byte rulesetId,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft,
        Action<nint>? onCreated,
        Action<uint, string>? onScriptEvent,
        Action<float>? onTick) =>
        RegisterNativeRuleset(rulesetId, onAreaEntered, onRulesetUpdate, onFrame, onAreaLeft);

    /// <summary>Registers a custom UI control kind directly in <c>g_uiControlFactoryMap</c>.</summary>
    IDisposable RegisterNativeCustomUiControlKind(
        string controlTypeName,
        Action<nint> onCreated,
        Action<nint, string, string> onPropertyChanged,
        Action<nint> onDestroyed) => NoopDisposable.Instance;

    // ── Phase 5 (ABI 0.6.0): Extended u32 Stacks & 6-Socket Compact Icons ──────────────────────

    /// <summary>Enables or disables opt-in <c>0xFFFF + u32</c> stack deserialization in <c>Stack::Deserialise</c>.</summary>
    void SetExtendedU32StacksEnabled(bool enabled) { }

    /// <summary>Enables or disables <c>"1M"</c>/<c>"1.2M"</c> formatting for counts &gt;= 1,000,000 in <c>ui.format_stack_count</c>.</summary>
    void SetFormatMillionsEnabled(bool enabled) { }

    /// <summary>Applies a sideband 32-bit stack size override onto a live item entity's <c>Stack + 0x18</c> field.</summary>
    bool SetEntityStackOverride(uint entityId, uint stackSize) => false;

    /// <summary>Enables or disables 6-socket compact icon layout scaling on <c>SocketOverlay</c>.</summary>
    void SetCompactSocketsEnabled(bool enabled) { }

    // ── Phase 6 (ABI 0.7.0 / SDK 1.3.0): Allocation, Life Pools & Quest Flags ──────────────────

    /// <summary>Reads a player's loot allocation key (<c>Player+0x188</c>; <c>entityId == 0</c> targets the local player).</summary>
    uint GetPlayerAllocationKey(uint entityId = 0) => 0;

    /// <summary>Reads live loot allocation metadata for a ground <c>WorldItem</c> entity, or <c>null</c> if unavailable.</summary>
    WorldItemAllocationInfo? GetWorldItemAllocation(uint entityId) => null;

    /// <summary>Reads full Life/Mana/Energy Shield pool snapshots and corpse flags for an entity (<c>entityId == 0</c> targets the local player).</summary>
    EntityLifePoolsSnapshot? GetEntityLifePools(uint entityId = 0) => null;

    /// <summary>Checks whether a quest flag (<c>Player+0x1b8</c>) or league quest flag (<c>Player+0x1d0</c>) is set on a player entity.</summary>
    bool HasPlayerQuestFlag(uint flagId, bool isLeagueFlag = false, uint entityId = 0) => false;

    /// <summary>Returns all active quest flag IDs or league quest flag IDs on a player entity, sorted ascending.</summary>
    IReadOnlyList<uint> GetPlayerQuestFlags(bool isLeagueFlag = false, uint entityId = 0) => [];

    // ── Phase 7 (ABI 0.8.0 / SDK 1.5.0): Generic Dear ImGui + ImPlot Overlay ───────────────────

    /// <summary>Reads the latest native Dear ImGui overlay backend state snapshot.</summary>
    OverlayState OverlayGetState() => OverlayState.Empty;

    /// <summary>Shows or hides the main overlay shell.</summary>
    void OverlaySetVisible(bool visible) { }

    /// <summary>Applies host-level overlay configuration (keys, scale, opacity, <c>imgui.ini</c> path).</summary>
    void OverlaySetConfig(OverlayConfig config) { }

    /// <summary>Submits the next validated <c>LOV1</c> binary command stream for native Present-thread replay.</summary>
    bool OverlaySubmitFrame(ReadOnlySpan<byte> commandBytes, ulong frameSequence) => true;

    /// <summary>Polls queued native widget/hotkey events into <paramref name="buffer"/>, resizing if needed; returns bytes written.</summary>
    int OverlayPollEvents(ref byte[] buffer) => 0;

    /// <summary>Stages a dynamic RGBA32 texture upload for the active graphics backend.</summary>
    bool OverlayUploadTexture(uint textureId, uint width, uint height, ReadOnlySpan<byte> rgba32) => false;

    /// <summary>Stages removal of a previously uploaded dynamic texture.</summary>
    void OverlayDestroyTexture(uint textureId) { }

    /// <summary>Maximum number of dynamic overlay textures supported simultaneously by the backend.</summary>
    int OverlayMaxTextureCount => 2048;

    /// <summary>Maximum number of custom overlay fonts supported simultaneously by the backend.</summary>
    int OverlayMaxFontCount => 256;

    /// <summary>Enqueues a backbuffer screenshot readback request on the next presented frame.</summary>
    bool OverlayRequestScreenshot(bool includeOverlay, out ulong requestId) { requestId = 0; return false; }

    /// <summary>Reads a completed screenshot's RGBA32 pixels; returns <c>false</c> while still pending.</summary>
    bool OverlayTryReadScreenshot(ulong requestId, out uint width, out uint height, out byte[]? rgba)
    {
        width = 0;
        height = 0;
        rgba = null;
        return false;
    }

    /// <summary>Reads new UTF-8 native shim log lines strictly after <paramref name="sinceSeq"/> and advances the cursor.</summary>
    string? OverlayReadLogs(ref ulong sinceSeq) => null;

    /// <summary>Dispatches a window mode change onto the game window thread.</summary>
    bool OverlaySetWindowMode(OverlayWindowMode mode, int width, int height) => false;

    /// <summary>Posts a synthetic keyboard or mouse event onto the game window.</summary>
    bool OverlaySendInput(OverlaySyntheticInputKind kind, uint code, int x, int y, int delta) => false;

    // ── Phase 8 (ABI 0.9.0 / SDK 1.6.0): Allocator, Raw HookAt, Address Lookup, UI Completeness, 3D Audio, Inventory, Buffs, Player, Terrain, Passives, Packet Observer ──

    /// <summary>Allocates memory using the native Win64 game allocator (<c>nm_game_alloc</c>) (SDK 1.6.0+).</summary>
    nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = NativeShimConstants.DefaultAllocTag) =>
        throw new NotSupportedException("GameAlloc is not supported by this bridge.");

    /// <summary>Releases memory allocated via <see cref="GameAlloc"/> (<c>nm_game_free</c>) (SDK 1.6.0+).</summary>
    void GameFree(nint ptr, nuint alignment = 16) =>
        throw new NotSupportedException("GameFree is not supported by this bridge.");

    /// <summary>
    /// Installs a byte-verified inline detour at an explicit runtime address (<c>nm_install_inline_hook_at</c>) (SDK 1.6.0+).
    /// Implementations write <paramref name="trampoline"/> in place (the caller's storage, e.g. a <c>HookOriginal</c> slot)
    /// before the detour goes live.
    /// </summary>
    ulong InstallInlineHookAt(nint address, string? expectedBytesHex, nint detourTarget, out nint trampoline)
    {
        trampoline = nint.Zero;
        throw new NotSupportedException("InstallInlineHookAt is not supported by this bridge.");
    }

    /// <summary>Looks up a verified struct field byte offset by canonical name (<c>lookup_offset</c>) (SDK 1.6.0+).</summary>
    bool LookupOffset(string name, out uint offset)
    {
        offset = 0;
        return false;
    }

    /// <summary>Looks up a protocol or engine constant by name (<c>lookup_constant</c>) (SDK 1.6.0+).</summary>
    bool LookupConstant(string name, out long intValue, out string? stringValue, out bool isString)
    {
        intValue = 0;
        stringValue = null;
        isString = false;
        return false;
    }

    /// <summary>Sets a native <c>Label</c> control's foreground color using a packed <c>0xRRGGBBAA</c> value (SDK 1.6.0+).</summary>
    bool SetNativeUiLabelColor(nint labelControl, uint rgba) => false;

    /// <summary>Reads the UTF-8 display text of a native <c>Label</c>, <c>Button</c>, or <c>TextBox</c> control (SDK 1.6.0+).</summary>
    string? GetNativeUiText(nint control) => null;

    /// <summary>Classifies a native <c>UI::Control*</c> via its vtable into a <see cref="UiControlKind"/> (SDK 1.6.0+).</summary>
    UiControlKind ClassifyNativeUiControl(nint control) => UiControlKind.Unknown;

    /// <summary>Attaches <paramref name="childControl"/> to <paramref name="parentControl"/> at <paramref name="index"/> (<c>-1</c> appends) (SDK 1.6.0+).</summary>
    bool AddNativeUiChild(nint parentControl, nint childControl, int index = -1) => false;

    /// <summary>Closes all currently open in-game panels (<c>ui_ingame_close_all_panels</c>) (SDK 1.6.0+).</summary>
    bool CloseAllInGamePanels() => false;

    /// <summary>Opens the native stack-split window (<c>ui_split_window_show</c>) (SDK 1.6.0+).</summary>
    bool OpenSplitStackDialog(uint inventoryId, uint itemId, uint maxStack, ushort flags = 0, ushort extra = 0) => false;

    /// <summary>Switches the inventory panel between main inventory and cosmetics tab (SDK 1.6.0+).</summary>
    bool SetInventoryCosmeticsTab(bool showCosmetics) => false;

    /// <summary>Plays a 3D world-positioned <c>.ogg</c> sound via native FMOD spatializer (SDK 1.6.0+).</summary>
    int PlayAudio3d(string virtualOrDiskPath, float x, float y, float z, float volume, float minDistance, float maxDistance, bool loop) => 0;

    /// <summary>
    /// Plays a native-3D spatial audio file and atomically returns its channel handle and instance token.
    /// Recycling bridges must issue increasing, nonzero tokens atomically with playback.
    /// </summary>
    int PlayAudio3dWithToken(string virtualOrDiskPath, float x, float y, float z, float volume, float minDistance, float maxDistance, bool loop, out long channelToken)
    {
        int handle = PlayAudio3d(virtualOrDiskPath, x, y, z, volume, minDistance, maxDistance, loop);
        channelToken = 0;
        return handle;
    }

    /// <summary>Updates the 3D world position and attenuation range of an active audio channel (SDK 1.6.0+).</summary>
    bool SetAudioChannel3d(int channelHandle, float x, float y, float z, float minDistance, float maxDistance) => false;

    bool SetAudioChannel3dWithToken(int channelHandle, long expectedToken, float x, float y, float z, float minDistance, float maxDistance) =>
        expectedToken == 0 && SetAudioChannel3d(channelHandle, x, y, z, minDistance, maxDistance);

    /// <summary>Updates the FMOD 3D listener position and orthogonal forward/up vectors (SDK 1.6.0+).</summary>
    bool SetAudioListener3d(float posX, float posY, float posZ, float fwdX, float fwdY, float fwdZ, float upX, float upY, float upZ) => false;

    /// <summary>Reads header metadata and dimensions for an inventory (<c>inv_get_info</c>) (SDK 1.6.0+).</summary>
    InventoryInfo? GetInventoryInfo(uint inventoryId) => null;

    /// <summary>Enumerates all items in an inventory (<c>inv_list_items</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<HoveredItemInfo> GetInventoryItems(uint inventoryId) => [];

    /// <summary>Reads fast enriched metadata for an item entity pointer (<c>item_get_extra</c>) (SDK 1.6.0+).</summary>
    ItemExtraInfo? GetItemExtra(nint itemEntityHandle) => null;

    /// <summary>Reads deep inspection details for an item entity pointer (<c>item_get_details</c> + mods + sockets) (SDK 1.6.0+).</summary>
    ItemDetails? GetItemDetails(nint itemEntityHandle, HoveredItemInfo? baseSnapshot = null) => null;

    /// <summary>Enumerates modifier records on an item entity pointer (<c>item_list_mods</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<ItemModInfo> GetItemMods(nint itemEntityHandle, ItemModKindMask mask = ItemModKindMask.All) => [];

    /// <summary>Reads socket layout and gem handles for an item entity pointer (<c>item_get_sockets</c>) (SDK 1.6.0+).</summary>
    ItemSocketsInfo? GetItemSockets(nint itemEntityHandle, bool inspectGems = true) => null;

    /// <summary>Enumerates stash tabs for the specified stash mode (<c>stash_list_tabs</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<StashTabInfo> GetStashTabs(StashMode mode = StashMode.Personal) => [];

    /// <summary>Selects a stash tab by index (<c>stash_select_tab</c>) (SDK 1.6.0+).</summary>
    bool SelectStashTab(StashMode mode, int tabIndex) => false;

    /// <summary>Reads stock stash tab affinity entries (<c>stash_get_affinities</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<StashAffinityEntry> GetStashAffinities(StashMode mode = StashMode.Personal) => [];

    /// <summary>Whether the loaded shim exposes Path A grid-backed custom stash tab exports.</summary>
    bool SupportsCustomStashTabs => false;

    /// <summary>Reads metadata for the currently visible <c>StashGridPage</c>, if any.</summary>
    bool TryGetActiveCustomStashPage(StashKind stashKind, out CustomStashTabPageInfo info)
    {
        info = default;
        return false;
    }

    /// <summary>Applies a Path A custom slot grid layout and optional DDS backdrop to a live <c>StashGridPage</c>.</summary>
    NmStatus ApplyCustomStashLayout(
        nint pageHandle,
        string? backdropDdsPath,
        ReadOnlySpan<CustomStashTabSlotLayout> slots) => NmStatus.ErrNotSupportedOnPlatform;

    /// <summary>Reverts a previously applied Path A custom layout on <paramref name="pageHandle"/> (or all pages when 0).</summary>
    NmStatus ClearCustomStashLayout(nint pageHandle) => NmStatus.ErrNotSupportedOnPlatform;

    /// <summary>Reads enriched world entity metadata (<c>world_get_entity_extra</c>) (SDK 1.6.0+).</summary>
    WorldEntityExtraInfo? GetWorldEntityExtra(uint entityId) => null;

    /// <summary>Reads live <c>WorldLabelManager</c> hover and highlight state (<c>world_get_label_state</c>) (SDK 1.6.0+).</summary>
    WorldLabelStateInfo GetWorldLabelState() => new(0, nint.Zero, nint.Zero, false);

    /// <summary>Registers a native world entity spawn/remove lifecycle callback (SDK 1.6.0+).</summary>
    IDisposable RegisterEntityLifecycleCallback(Action<EntityLifecycleEventArgs> callback) => NoopDisposable.Instance;

    /// <summary>Reads extended camera matrices, rotation, offset, and clip planes (<c>camera_get_state_ex</c>) (SDK 1.6.0+).</summary>
    CameraStateEx GetCameraStateEx() => CameraStateEx.Invalid;

    /// <summary>Applies or clears native camera overrides (<c>camera_set_overrides</c>) (SDK 1.6.0+).</summary>
    bool SetCameraOverrides(CameraOverrides? overrides) => false;

    /// <summary>Lists all installed local and online item filters (<c>filter_list_installed</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<ItemFilterEntry> ListInstalledItemFilters() => [];

    /// <summary>Selects an installed item filter (<c>filter_select</c>) (SDK 1.6.0+).</summary>
    bool SelectItemFilter(string nameOrPath, uint filterKind = 1) => false;

    /// <summary>Parses an ad-hoc filter snippet and evaluates it against an entity (<c>filter_parse_and_evaluate</c>) (SDK 1.6.0+).</summary>
    ItemFilterResult ParseAndEvaluateItemFilter(string filterText, uint entityId, out string? customSound)
    {
        customSound = null;
        return ItemFilterResult.Unevaluated;
    }

    /// <summary>Reads the custom alert sound path for a ground world item (<c>filter_get_world_item_custom_sound</c>) (SDK 1.6.0+).</summary>
    string? GetWorldItemCustomSound(uint entityId) => null;

    /// <summary>Registers a live native stat-change callback (<c>stats_set_changed_callback</c>) (SDK 1.6.0+).</summary>
    IDisposable RegisterStatChangedCallback(Action<uint, int, int> callback) => NoopDisposable.Instance;

    /// <summary>Enumerates all stock GEAL client built-in names from the native engine (<c>geal_get_stock_builtin_*</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<string> GetStockGealBuiltins() => [];

    /// <summary>Enumerates all active buffs on an entity (<c>world_list_entity_buffs</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<ActiveBuffInfo> GetEntityBuffs(uint entityId = 0) => [];

    /// <summary>Registers a native buff added/removed callback (<c>world_set_buff_callback</c>) (SDK 1.6.0+).</summary>
    IDisposable RegisterBuffCallback(Action<BuffChangedEventArgs> callback) => NoopDisposable.Instance;

    /// <summary>Reads player identity metadata (<c>world_get_player_identity</c>) (SDK 1.6.0+).</summary>
    PlayerIdentityInfo? GetPlayerIdentity(uint entityId = 0) => null;

    /// <summary>Registers a native player death/respawn/level-up lifecycle callback (<c>world_set_player_lifecycle_callback</c>) (SDK 1.6.0+).</summary>
    IDisposable RegisterPlayerLifecycleCallback(Action<int, uint, uint, uint> callback) => NoopDisposable.Instance;

    /// <summary>Reads live actor action/animation state (<c>world_get_actor_state</c>) (SDK 1.6.0+).</summary>
    ActorStateInfo? GetActorState(uint entityId = 0) => null;

    /// <summary>Whether the shim exports action events and installed all of their hooks on this client build.</summary>
    bool ActionEventsAvailable => false;

    /// <summary>Drains local player action events and enables recording on the game thread.</summary>
    IReadOnlyList<PlayerActionEvent> PollActionEvents() => [];

    /// <summary>Turns recording of action events off and clears the buffer.</summary>
    void StopActionEvents() { }

    /// <summary>Enumerates actor skills, cooldowns, and Vaal soul counts (<c>world_list_actor_skills</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<ActorSkillInfo> GetActorSkills(uint entityId = 0) => [];

    /// <summary>Enumerates active deployed objects for an actor (<c>world_list_deployed_objects</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0) => [];

    /// <summary>Reads terrain grid dimensions and tile hash (<c>world_get_terrain_info</c>) (SDK 1.6.0+).</summary>
    TerrainInfo? GetTerrainInfo() => null;

    /// <summary>Reads nibble-packed terrain walkability bytes for <paramref name="layer"/> (<c>0</c>=ground, <c>1</c>=projectile) (SDK 1.6.0+).</summary>
    byte[]? ReadTerrainWalkability(uint layer = 0) => null;

    /// <summary>Queries terrain elevation height at grid or world coordinates (<c>world_get_terrain_height</c>) (SDK 1.6.0+).</summary>
    bool TryGetTerrainHeight(float x, float y, bool isGridCoords, out float height)
    {
        height = 0f;
        return false;
    }

    /// <summary>Enumerates live minimap icons in the active area (<c>world_list_minimap_icons</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<MinimapIconInfo> GetMinimapIcons() => [];

    /// <summary>Reads character or Atlas passive tree summary state (<c>passive_get_tree_state</c>) (SDK 1.6.0+).</summary>
    PassiveTreeStateInfo? GetPassiveTreeState(bool atlasTree = false) => null;

    /// <summary>Lists allocated node ids for the character or Atlas passive tree (<c>passive_list_allocated</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<ushort> GetAllocatedPassives(bool atlasTree = false, bool includeClusters = true) => [];

    /// <summary>Sets the passive or Atlas tree search box highlight query (<c>passive_set_search_text</c>) (SDK 1.6.0+).</summary>
    bool SetPassiveSearchText(bool atlasTree, string query) => false;

    /// <summary>Enumerates modifiers rolled on a world monster entity (<c>world_list_monster_mods</c>) (SDK 1.6.0+).</summary>
    IReadOnlyList<ItemModInfo> GetMonsterMods(uint entityId, ItemModKindMask mask = ItemModKindMask.All) => [];

    /// <summary>Reads <c>GroundEffect</c> metadata for a world entity (<c>world_get_ground_effect</c>) (SDK 1.6.0+).</summary>
    GroundEffectInfo? GetGroundEffect(uint entityId) => null;

    /// <summary>Registers a read-only native stock packet/ruleset observer (<c>net_register_packet_observer</c>) (SDK 1.6.0+).</summary>
    IDisposable RegisterPacketObserver(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback) => NoopDisposable.Instance;

    /// <summary><see langword="true"/> when the bridge supports Central Atlas custom beacons and counter plaques.</summary>
    bool SupportsAtlasWidgets => false;

    /// <summary>Registers a custom Central Atlas widget and returns its native widget id, or <c>0</c> if unavailable.</summary>
    uint RegisterAtlasWidget(
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY) => 0;

    /// <summary>Updates an existing custom Central Atlas widget.</summary>
    bool UpdateAtlasWidget(
        uint widgetId,
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY) => false;

    /// <summary>Unregisters a custom Central Atlas widget by id.</summary>
    bool UnregisterAtlasWidget(uint widgetId) => false;

    /// <summary>Clears all registered custom Central Atlas widgets.</summary>
    void ClearAtlasWidgets() { }

    /// <summary>Registers a click callback for custom Central Atlas widgets.</summary>
    IDisposable RegisterAtlasWidgetClickCallback(Action<uint> onClick) => NoopDisposable.Instance;

    /// <summary><see langword="true"/> when the bridge supports Atlas cluster jewel registration on PoE 3.29.3d.</summary>
    bool SupportsAtlasClusterRegistration => false;

    /// <summary>Registers an Atlas cluster AlsoGrant stat forwarding pair (<c>reusedStatId</c> -&gt; <c>targetStatId</c>).</summary>
    NmStatus RegisterAtlasClusterAlsoGrant(uint reusedStatId, uint targetStatId) => NmStatus.ErrNotInitialized;

    /// <summary>Clears all registered Atlas cluster AlsoGrant stat forwarding pairs.</summary>
    NmStatus ClearAtlasClusterAlsoGrants() => NmStatus.ErrNotInitialized;

    /// <summary>Registers an Atlas cluster empty-node rewrite rule (<c>sourcePrefix</c> -&gt; <c>targetNodeId</c>).</summary>
    NmStatus RegisterAtlasClusterEmptyNodeRewrite(string sourcePrefix, string targetNodeId) => NmStatus.ErrNotInitialized;

    /// <summary>Clears all registered Atlas cluster empty-node rewrite rules.</summary>
    NmStatus ClearAtlasClusterEmptyNodeRewrites() => NmStatus.ErrNotInitialized;

    /// <summary>Sets the custom 1-based Stats.dat marker stat id used to classify Atlas cluster jewels (<c>0</c> is a no-op).</summary>
    NmStatus SetAtlasClusterMarkerStatId(uint statId) => NmStatus.ErrNotInitialized;

    /// <summary>Gets the current Atlas cluster jewel marker stat id (<c>0</c> when disabled or unavailable).</summary>
    uint GetAtlasClusterMarkerStatId() => 0;
}

/// <summary>
/// Native bridge bound to <c>LocalExile.ClientHost.dll</c> via the <see cref="NmAbiTable"/> function-pointer table
/// defined in <c>src/native-shim/include/nativemods_abi.h</c>.
/// </summary>
public sealed unsafe partial class NativeShimBridge : INativeBridge
{
    private enum CallbackKind : byte
    {
        Frame = 0,
        FileOverlay = 1,
        Ruleset = 2,
        Chat = 3,
        UiClick = 4,
        TextBoxChanged = 5,
        TextBoxSubmitted = 6,
        CheckBoxChanged = 7,
        OpcodeRx = 8,
        HookChain = 9,
        UiTabChanged = 10,
        UiComboBoxChanged = 11,
        UiListBoxChanged = 12,
        GealBuiltin = 13,
        NativeRuleset = 14,
        CustomUiControl = 15,
    }

    private sealed class UiIntEventWrapper(NativeShimBridge bridge, Action<int> callback)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action<int> Callback = callback;
    }

    private sealed class GealBuiltinWrapper(NativeShimBridge bridge, bool hasReturn, Func<uint, GealArguments, GealValue> handler)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly bool HasReturn = hasReturn;
        public readonly Func<uint, GealArguments, GealValue> Handler = handler;
    }

    private sealed class NativeRulesetWrapper(
        NativeShimBridge bridge,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft,
        Action<nint>? onCreated = null,
        Action<uint, string>? onScriptEvent = null,
        Action<float>? onTick = null)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action<AreaEventArgs> OnAreaEntered = onAreaEntered;
        public readonly Action<ReadOnlyMemory<byte>> OnRulesetUpdate = onRulesetUpdate;
        public readonly Action<float> OnFrame = onFrame;
        public readonly Action OnAreaLeft = onAreaLeft;
        public readonly Action<nint>? OnCreated = onCreated;
        public readonly Action<uint, string>? OnScriptEvent = onScriptEvent;
        public readonly Action<float>? OnTick = onTick;
    }

    private sealed class CustomUiControlWrapper(
        NativeShimBridge bridge,
        Action<nint> onCreated,
        Action<nint, string, string> onPropertyChanged,
        Action<nint> onDestroyed)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action<nint> OnCreated = onCreated;
        public readonly Action<nint, string, string> OnPropertyChanged = onPropertyChanged;
        public readonly Action<nint> OnDestroyed = onDestroyed;
    }

    private sealed class UiEventSlot(NativeShimBridge bridge, CallbackKind kind)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly CallbackKind Kind = kind;
        public readonly List<Action> Handlers = [];
        public volatile Action[] Snapshot = [];
        public bool NativeSubscribed;
        public bool NativeSubscribing;
        public bool CleanedUp;
        public ulong ActiveToken;
    }

    private sealed class FrameCallbackWrapper(NativeShimBridge bridge, Action<float> callback)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action<float> Callback = callback;
    }

    private sealed class PendingWorkItem(NativeShimBridge bridge, Action work)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action Work = work;
    }

    private sealed class RulesetCallbackWrapper(NativeShimBridge bridge, Action<ReadOnlyMemory<byte>> callback)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action<ReadOnlyMemory<byte>> Callback = callback;
    }

    private sealed class ChatCallbackWrapper(NativeShimBridge bridge, Func<string, string, bool> callback)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Func<string, string, bool> Callback = callback;
    }

    private sealed class HookChainWrapper(Action<HookContext> callback)
    {
        public readonly Action<HookContext> Callback = callback;
    }

    private sealed class OpcodeHandlerWrapper
    {
        public readonly NativeShimBridge Bridge;
        public readonly Action<ushort, ReadOnlyMemory<byte>>? ByteHandler;
        public readonly Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool>? StreamHandler;

        public OpcodeHandlerWrapper(NativeShimBridge bridge, Action<ushort, ReadOnlyMemory<byte>> byteHandler)
        {
            Bridge = bridge;
            ByteHandler = byteHandler;
        }

        public OpcodeHandlerWrapper(NativeShimBridge bridge, Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool> streamHandler)
        {
            Bridge = bridge;
            StreamHandler = streamHandler;
        }
    }

    private sealed unsafe class NativePacketStream(NativeShimBridge bridge, nint streamHandle) : INativePacketStream
    {
        public bool TryRead(Span<byte> destination) => bridge.StreamRead(streamHandle, destination);

        public byte[] ReadBytes(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count == 0)
            {
                return [];
            }

            byte[] buf = new byte[count];
            if (!TryRead(buf))
            {
                throw new EndOfStreamException($"Failed to read {count} byte(s) from native packet stream.");
            }

            return buf;
        }

        public T Read<T>() where T : unmanaged
        {
            Span<byte> buf = stackalloc byte[Unsafe.SizeOf<T>()];
            if (!TryRead(buf))
            {
                throw new EndOfStreamException($"Failed to read {typeof(T).Name} ({buf.Length} bytes) from native packet stream.");
            }

            return MemoryMarshal.Read<T>(buf);
        }
    }

    private readonly struct GameThreadScope(bool prev) : IDisposable
    {
        public void Dispose() => s_inNativeGameFrame = prev;
    }

    private const int MaxMockPendingWork = 4096;
    private const ulong SyntheticStreamMagic = 0x4E4D53545245414Dul;

    [ThreadStatic]
    private static bool s_inNativeGameFrame;

    private readonly NmAbiTable* _table;
    private int _gameThreadId;
    private readonly ConcurrentQueue<Action> _pendingWork = new();
    private int _pendingWorkCount;
    private readonly ConcurrentDictionary<nint, GCHandle> _pendingWorkHandles = new();
    private readonly ConcurrentDictionary<(CallbackKind Kind, ulong Token), GCHandle> _pinnedCallbacks = new();

    private readonly record struct ExtensionKey(CallbackKind Kind, string Name);
    private readonly ConcurrentDictionary<(CallbackKind Kind, ulong Handle), (string Name, GCHandle Pin)> _extensions = new();

    // A failed unregister belongs to the running backend, not to a wrapper.
    // Only the inactive callback slot survives, never the handler or its bridge.
    private static readonly ConcurrentDictionary<(nint Backend, ExtensionKey Key), (ulong Handle, GCHandle Pin)> PendingUnregister = new();
    private readonly ConcurrentDictionary<(CallbackKind Kind, nint Control), UiEventSlot> _uiEventSlots = new();
    private readonly ConcurrentDictionary<string, int> _localStats = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<uint, WorldObjectInfo> _clientObjects = new();
    private readonly ConcurrentDictionary<uint, ulong> _nativeClientObjectHandles = new();
    private readonly ConcurrentDictionary<ushort, List<Action<ReadOnlyMemory<byte>>>> _rawReceivers = new();
    private readonly Lock _phase1Gate = new();
    private readonly List<Action<nint, IReadOnlyList<LeagueCardInfo>>> _leagueFillCallbacks = [];
    private readonly List<Func<KeyEventArgs, bool>> _keyCallbacks = [];
    private readonly List<Func<MouseEventArgs, bool>> _mouseCallbacks = [];
    private readonly List<Func<string, string, string, string?>> _charCreatingCallbacks = [];
    private readonly List<Action<string, string, ushort>> _charCreatedCallbacks = [];
    private readonly List<(Action<AreaInfo> OnEntered, Action<string> OnLeft)> _areaLifecycleCallbacks = [];
    private readonly List<Action<bool, string, ItemFilterState?>> _filterReloadCallbacks = [];
    private readonly List<Func<ItemTooltipContext, IReadOnlyList<TooltipSection>>> _tooltipAugmentCallbacks = [];
    private readonly List<Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>>> _affinityRouteCallbacks = [];
    private readonly List<Func<StashAffinityItemContext, uint>> _affinityBitsetCallbacks = [];
    private GCHandle _selfCallbackHandle;
    private bool _screensNativeHooked;
    private bool _inputNativeHooked;
    private bool _preGameNativeHooked;
    private bool _areaNativeHooked;
    private bool _filterNativeHooked;
    private bool _tooltipNativeHooked;
    private bool _affinityNativeHooked;
    private long _audioStopFailures;
    private long _lastAudioStopLogTickMs = -5000;
    private long _audioSetVolumeFailures;
    private long _lastAudioSetVolumeLogTickMs = -5000;
    private uint _nextClientObjectId = 0x8000_0001u;
    private ulong _managedFileOverlayToken;
    private bool _disposed;

    internal int PendingWorkHandleCount => _pendingWorkHandles.Count;

    internal NmBuildId NativeBuildId { get; }

    /// <inheritdoc/>
    public ClientBuildId DetectedBuild { get; }

    /// <inheritdoc/>
    public string BuildVersion { get; }

    /// <inheritdoc/>
    public string? ExecutableSha256 { get; }

    /// <inheritdoc/>
    public nint ImageBase { get; }

    /// <summary>Whether the host reported that the game reads files through the overlay resolver on every route.</summary>
    internal bool GameReadsOverlays { get; }

    /// <inheritdoc/>
    public bool IsOnGameThread =>
        s_inNativeGameFrame ||
        (Volatile.Read(ref _gameThreadId) is int tid && tid != 0 && Environment.CurrentManagedThreadId == tid);

    /// <summary>Creates a new bridge wrapping a validated <c>nm_abi_table_t*</c> pointer.</summary>
    public NativeShimBridge(nint abiTablePtr)
    {
        if (abiTablePtr == nint.Zero)
        {
            throw new ArgumentNullException(nameof(abiTablePtr));
        }

        _table = (NmAbiTable*)abiTablePtr;
        if (_table->StructSize < (uint)sizeof(NmAbiTable) || _table->AbiVersion != NativeShimConstants.AbiVersion)
        {
            throw new InvalidOperationException($"Unsupported native shim ABI version 0x{_table->AbiVersion:X8} (expected 0x{NativeShimConstants.AbiVersion:X8}).");
        }

        NmHostInfo info = default;
        info.StructSize = (uint)sizeof(NmHostInfo);
        if (_table->GetHostInfo is not null && _table->GetHostInfo(&info) == NmStatus.Ok)
        {
            NativeBuildId = info.BuildId;
            DetectedBuild = info.ToClientBuildId();
            BuildVersion = string.IsNullOrWhiteSpace(info.GetBuildVersion()) ? "unknown" : info.GetBuildVersion();
            string sha = info.GetExeSha256();
            ExecutableSha256 = string.IsNullOrWhiteSpace(sha) ? null : sha;
            ImageBase = checked((nint)info.ImageBase);
            GameReadsOverlays = (info.Flags & NmHostFlags.FileHooksArmed) != 0;
        }
        else
        {
            NativeBuildId = NmBuildId.Unknown;
            DetectedBuild = ClientBuildId.Unknown;
            BuildVersion = "unknown";
            ImageBase = unchecked((nint)NativeShimConstants.NominalImageBase);
        }
    }

    private GameThreadScope EnterNativeGameThreadScope(bool captureGameThreadId)
    {
        if (captureGameThreadId && Volatile.Read(ref _gameThreadId) == 0)
        {
            Interlocked.CompareExchange(ref _gameThreadId, Environment.CurrentManagedThreadId, 0);
        }

        bool prev = s_inNativeGameFrame;
        s_inNativeGameFrame = true;
        return new GameThreadScope(prev);
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<AddressEntry> EnumerateSymbols()
    {
        var list = new List<AddressEntry>();
        if (_table->GetHostInfo is null || _table->GetSymbolAt is null)
        {
            return list;
        }

        NmHostInfo info = default;
        info.StructSize = (uint)sizeof(NmHostInfo);
        if (_table->GetHostInfo(&info) != NmStatus.Ok)
        {
            return list;
        }

        for (uint i = 0; i < info.SymbolCount; i++)
        {
            NmSymbolInfo sym = default;
            if (_table->GetSymbolAt(i, &sym) == NmStatus.Ok)
            {
                list.Add(sym.ToAddressEntry());
            }
        }

        return list;
    }

    /// <inheritdoc/>
    public bool ResolveSymbol(string name, out ulong rva, out nint address)
    {
        rva = 0;
        address = nint.Zero;
        if (_table->LookupSymbol is null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        byte[] utf8 = ToNullTerminatedUtf8(name);
        fixed (byte* pName = utf8)
        {
            NmSymbolInfo sym = default;
            NmStatus status = _table->LookupSymbol(pName, &sym);
            if (status != NmStatus.Ok || sym.Status == NmSymbolStatus.Unverified)
            {
                return false;
            }

            rva = sym.Rva;
            address = checked((nint)sym.RuntimeAddress);
            return true;
        }
    }

    /// <inheritdoc/>
    public bool VerifyExpectedBytes(nint address, string expectedBytesHex)
    {
        if (_table->VerifyBytes is null || string.IsNullOrWhiteSpace(expectedBytesHex))
        {
            return false;
        }

        byte[] utf8 = ToNullTerminatedUtf8(expectedBytesHex);
        fixed (byte* pHex = utf8)
        {
            return _table->VerifyBytes((ulong)address, pHex) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public ulong InstallInlineHook(string symbolName, nint detourTarget, out nint trampoline)
    {
        // No pre-zero: a reused slot may still be read by a detour of its previous hook. The shim writes only on success.
        if (_table->InstallInlineHook is null)
        {
            throw new NotSupportedException("Native shim does not expose install_inline_hook.");
        }

        byte[] utf8 = ToNullTerminatedUtf8(symbolName);

        // The shim writes the trampoline before the detour goes live, so it goes straight into the caller's variable
        // (a mod's static field or HookOriginal slot via the out chain): a detour entered at once already finds it there.
        fixed (byte* pName = utf8)
        fixed (nint* pTramp = &trampoline)
        {
            ulong handle = 0;
            NmStatus status = _table->InstallInlineHook(pName, (void*)detourTarget, (void**)pTramp, &handle);
            if (status != NmStatus.Ok) EnsureOk(status, $"InstallInlineHook({symbolName})");
            return handle;
        }
    }

    /// <inheritdoc/>
    public ulong InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot)
    {
        // No pre-zero, as in InstallInlineHook.
        if (_table->InstallVtableHook is null)
        {
            throw new NotSupportedException("Native shim does not expose install_vtable_hook.");
        }

        // Written by the shim before the hook goes live, as in InstallInlineHook.
        fixed (nint* pOrig = &originalSlot)
        {
            ulong handle = 0;
            NmStatus status = _table->InstallVtableHook((void*)vtableAddress, slotIndex, (void*)detourTarget, (void**)pOrig, &handle);
            if (status != NmStatus.Ok) EnsureOk(status, $"InstallVtableHook(slot={slotIndex})");
            return handle;
        }
    }

    /// <inheritdoc/>
    public ulong InstallInlineHookChain(string symbolName, HookPhase phase, int priority, Action<HookContext> callback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbolName);
        ArgumentNullException.ThrowIfNull(callback);
        if (_table->InstallInlineChainHookSym is null)
        {
            throw new NotSupportedException("Native shim does not expose install_inline_chain_hook_sym.");
        }

        var wrapper = new HookChainWrapper(callback);
        GCHandle gcHandle = GCHandle.Alloc(wrapper);
        byte[] utf8 = ToNullTerminatedUtf8(symbolName);
        ulong handle = 0;
        fixed (byte* pName = utf8)
        {
            NmStatus status = _table->InstallInlineChainHookSym(
                pName,
                (int)phase,
                priority,
                &OnNativeHookChain,
                (void*)GCHandle.ToIntPtr(gcHandle),
                &handle);
            if (status != NmStatus.Ok)
            {
                gcHandle.Free();
                EnsureOk(status, $"InstallInlineHookChain({symbolName})");
            }
        }

        _pinnedCallbacks[(CallbackKind.HookChain, handle)] = gcHandle;
        return handle;
    }

    /// <inheritdoc/>
    public ulong InstallInlineHookChainAt(nint address, string? expectedBytesHex, HookPhase phase, int priority, Action<HookContext> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot install hook chain at null address.", nameof(address));
        }

        if (_table->InstallInlineChainHook is null)
        {
            throw new NotSupportedException("Native shim does not expose install_inline_chain_hook.");
        }

        var wrapper = new HookChainWrapper(callback);
        GCHandle gcHandle = GCHandle.Alloc(wrapper);
        byte[]? hexUtf8 = string.IsNullOrWhiteSpace(expectedBytesHex) ? null : ToNullTerminatedUtf8(expectedBytesHex);
        ulong handle = 0;
        fixed (byte* pHex = hexUtf8)
        {
            NmStatus status = _table->InstallInlineChainHook(
                unchecked((ulong)address),
                pHex,
                (int)phase,
                priority,
                &OnNativeHookChain,
                (void*)GCHandle.ToIntPtr(gcHandle),
                &handle);
            if (status != NmStatus.Ok)
            {
                gcHandle.Free();
                EnsureOk(status, $"InstallInlineHookChainAt(0x{(ulong)address:X})");
            }
        }

        _pinnedCallbacks[(CallbackKind.HookChain, handle)] = gcHandle;
        return handle;
    }

    /// <inheritdoc/>
    public ulong InstallVtableHookChain(nint vtableAddress, uint slotIndex, HookPhase phase, int priority, Action<HookContext> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (vtableAddress == nint.Zero)
        {
            throw new ArgumentException("Cannot install vtable hook chain at null vtable.", nameof(vtableAddress));
        }

        if (_table->InstallVtableChainHook is null)
        {
            throw new NotSupportedException("Native shim does not expose install_vtable_chain_hook.");
        }

        var wrapper = new HookChainWrapper(callback);
        GCHandle gcHandle = GCHandle.Alloc(wrapper);
        ulong handle = 0;
        NmStatus status = _table->InstallVtableChainHook(
            (void*)vtableAddress,
            slotIndex,
            (int)phase,
            priority,
            &OnNativeHookChain,
            (void*)GCHandle.ToIntPtr(gcHandle),
            &handle);
        if (status != NmStatus.Ok)
        {
            gcHandle.Free();
            EnsureOk(status, $"InstallVtableHookChain(slot={slotIndex})");
        }

        _pinnedCallbacks[(CallbackKind.HookChain, handle)] = gcHandle;
        return handle;
    }

    /// <inheritdoc/>
    public bool RemoveHook(ulong hookHandle)
    {
        if (_table->RemoveHook is null || hookHandle == 0)
        {
            return false;
        }

        NmStatus status = _table->RemoveHook(hookHandle);
        bool removed = status == NmStatus.Ok;
        // Retain the pinned GCHandle if native removal failed and the hook remains installed.
        if (status is NmStatus.Ok or NmStatus.ErrNotFound &&
            _pinnedCallbacks.TryRemove((CallbackKind.HookChain, hookHandle), out GCHandle h) &&
            h.IsAllocated)
        {
            h.Free();
        }

        return removed;
    }

    /// <inheritdoc/>
    public void ReadMemory(nint address, Span<byte> destination)
    {
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot read from null address.", nameof(address));
        }

        new ReadOnlySpan<byte>((void*)address, destination.Length).CopyTo(destination);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NmCodePatch
    {
        public ulong Address;
        public byte* Expected;
        public byte* Bytes;
        public uint Length;
    }

    // nm_patch_code is a plain export (no ABI table slot), so an older shim simply lacks it.
    private static readonly delegate* unmanaged[Cdecl]<NmCodePatch*, uint, NmStatus> s_patchCode = ResolvePatchCode();

    private static delegate* unmanaged[Cdecl]<NmCodePatch*, uint, NmStatus> ResolvePatchCode() =>
        NativeLibrary.TryLoad("LocalExile.ClientHost.dll", out nint module) &&
        NativeLibrary.TryGetExport(module, "nm_patch_code", out nint export)
            ? (delegate* unmanaged[Cdecl]<NmCodePatch*, uint, NmStatus>)export
            : null;

    /// <inheritdoc/>
    public bool SupportsCodePatches => s_patchCode is not null && s_patchCode(null, 0) == NmStatus.ErrInvalidArg;

    /// <inheritdoc/>
    public void PatchCode(IReadOnlyList<CodePatch> patches)
    {
        ArgumentNullException.ThrowIfNull(patches);
        if (s_patchCode is null)
        {
            throw new NotSupportedException("The native shim has no nm_patch_code.");
        }

        int size = 0;
        foreach (CodePatch patch in patches)
        {
            if (patch.Expected.Length != patch.Bytes.Length)
            {
                throw new ArgumentException("A code patch keeps its length.", nameof(patches));
            }

            size = checked(size + 2 * patch.Bytes.Length);
        }

        var native = new NmCodePatch[patches.Count];
        byte[] code = new byte[size];
        fixed (NmCodePatch* pNative = native)
        fixed (byte* pCode = code)
        {
            int at = 0;
            for (int i = 0; i < native.Length; i++)
            {
                CodePatch patch = patches[i];
                int length = patch.Bytes.Length;
                patch.Expected.CopyTo(code, at);
                patch.Bytes.CopyTo(code, at + length);
                native[i] = new NmCodePatch
                {
                    Address = unchecked((ulong)patch.Address),
                    Expected = pCode + at,
                    Bytes = pCode + at + length,
                    Length = (uint)length,
                };
                at += 2 * length;
            }

            NmStatus status = s_patchCode(pNative, (uint)native.Length);
            if (status != NmStatus.Ok)
            {
                throw new CodePatchException(status);
            }
        }
    }

    // nm_read_original_code is a plain export (no ABI table slot), so an older shim simply lacks it.
    private static readonly delegate* unmanaged[Cdecl]<ulong, void*, nuint, NmStatus> s_readOriginalCode = ResolveReadOriginalCode();

    private static delegate* unmanaged[Cdecl]<ulong, void*, nuint, NmStatus> ResolveReadOriginalCode() =>
        NativeLibrary.TryLoad("LocalExile.ClientHost.dll", out nint module) &&
        NativeLibrary.TryGetExport(module, "nm_read_original_code", out nint export)
            ? (delegate* unmanaged[Cdecl]<ulong, void*, nuint, NmStatus>)export
            : null;

    /// <inheritdoc/>
    public void ReadOriginalCode(nint address, Span<byte> destination)
    {
        if (s_readOriginalCode is null)
        {
            ReadMemory(address, destination);
            return;
        }

        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot read from null address.", nameof(address));
        }

        if (destination.IsEmpty)
        {
            return;
        }

        fixed (byte* pDest = destination)
        {
            NmStatus status = s_readOriginalCode(unchecked((ulong)address), pDest, (nuint)destination.Length);
            if (status != NmStatus.Ok) EnsureOk(status, $"ReadOriginalCode(0x{(ulong)address:X})");
        }
    }

    /// <inheritdoc/>
    public bool TryReadMemory(nint address, Span<byte> destination)
    {
        nint memmove = s_memmove.Value;
        if (_table->CallNativeGuarded is not null && memmove != nint.Zero && !destination.IsEmpty)
        {
            // VirtualQuery costs 0.3-0.6 ms in the game, so the check is answered from recently seen regions (as the native
            // services do) and the copy runs behind the exception wall: a region freed since it was cached fails the read
            // instead of crashing the game.
            if (!MemoryProbe.IsReadableCached(address, destination.Length))
            {
                return false;
            }

            NmStatus status;
            fixed (byte* pDest = destination)
            {
                status = CopyGuarded(memmove, (nint)pDest, address, destination.Length);
            }

            if (status == NmStatus.Ok)
            {
                return true;
            }

            if (status == NmStatus.ErrGameException)
            {
                MemoryProbe.InvalidateCached(address);
                return false;
            }

            // Any other status means the shim refused the call itself (nothing ran): check uncached and copy below.
        }

        if (!MemoryProbe.IsReadable(address, destination.Length))
        {
            return false;
        }

        new ReadOnlySpan<byte>((void*)address, destination.Length).CopyTo(destination);
        return true;
    }

    private static readonly Lazy<nint> s_memmove = new(() =>
        NativeLibrary.TryLoad("ntdll.dll", out nint ntdll) && NativeLibrary.TryGetExport(ntdll, "memmove", out nint fn) ? fn : nint.Zero);

    /// <inheritdoc/>
    public bool TryWriteMemory(nint address, ReadOnlySpan<byte> data)
    {
        // Uncached, unlike the reads: writes are rare, and a page can be readable without being writable.
        if (data.IsEmpty || !MemoryProbe.IsWritable(address, data.Length))
        {
            return false;
        }

        nint memmove = s_memmove.Value;
        if (_table->CallNativeGuarded is not null && memmove != nint.Zero)
        {
            NmStatus status;
            fixed (byte* pData = data)
            {
                status = CopyGuarded(memmove, address, (nint)pData, data.Length);
            }

            if (status is NmStatus.Ok or NmStatus.ErrGameException)
            {
                return status == NmStatus.Ok;
            }

            // Any other status means the shim refused the call itself (nothing ran).
        }

        data.CopyTo(new Span<byte>((void*)address, data.Length));
        return true;
    }

    private NmStatus CopyGuarded(nint memmove, nint destination, nint source, int length)
    {
        NmNativeCallDesc desc = default;
        desc.TargetAddress = unchecked((ulong)memmove);
        desc.ArgCount = 3;
        desc.Args[0] = unchecked((ulong)destination);
        desc.Args[1] = unchecked((ulong)source);
        desc.Args[2] = (ulong)length;
        NmExceptionInfo exInfo = default;
        return _table->CallNativeGuarded(&desc, &exInfo);
    }

    /// <inheritdoc/>
    public void WriteMemory(nint address, ReadOnlySpan<byte> data)
    {
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot write to null address.", nameof(address));
        }

        data.CopyTo(new Span<byte>((void*)address, data.Length));
    }

    /// <inheritdoc/>
    public nint InvokeNative(string symbolName, ReadOnlySpan<nint> args)
    {
        if (!ResolveSymbol(symbolName, out _, out nint address))
        {
            throw new KeyNotFoundException($"Verified symbol '{symbolName}' was not found in the native shim.");
        }

        if (args.Length > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(args), "Native calls support at most 8 arguments.");
        }

        if (args.Length > 4 || _table->CallGuarded is null)
        {
            if (_table->CallNativeGuarded is null)
            {
                throw new NotSupportedException("Native shim does not expose call_native_guarded.");
            }

            Span<NativeCallArgument> callArgs = stackalloc NativeCallArgument[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                callArgs[i] = NativeCallArgument.FromInt(args[i]);
            }

            return InvokeNativeEx(address, callArgs, returnIsFloat: false).AsIntPtr;
        }

        GuardedInvocationContext ctx = new()
        {
            TargetAddress = address,
            ArgCount = args.Length,
            Arg0 = args.Length > 0 ? args[0] : 0,
            Arg1 = args.Length > 1 ? args[1] : 0,
            Arg2 = args.Length > 2 ? args[2] : 0,
            Arg3 = args.Length > 3 ? args[3] : 0,
        };

        long result = 0;
        NmExceptionInfo exInfo = default;
        NmStatus status = _table->CallGuarded(&InvokeGuardedTrampoline, &ctx, &result, &exInfo);
        if (status == NmStatus.ErrGameException)
        {
            throw new InvalidOperationException(
                $"Native call '{symbolName}' threw native exception 0x{exInfo.ExceptionCode:X8} at 0x{exInfo.ExceptionAddress:X}: {exInfo.GetMessage()}");
        }

        if (status != NmStatus.Ok) EnsureOk(status, $"InvokeNative({symbolName})");
        return (nint)result;
    }

    /// <inheritdoc/>
    public NativeCallResult InvokeNativeEx(nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false)
    {
        if (targetAddress == nint.Zero)
        {
            throw new ArgumentException("Cannot invoke null target address.", nameof(targetAddress));
        }

        if (args.Length > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(args), "Win64 guarded native calls support at most 8 arguments.");
        }

        if (_table->CallNativeGuarded is null)
        {
            throw new NotSupportedException("Native shim does not expose call_native_guarded.");
        }

        NmNativeCallDesc desc = default;
        desc.TargetAddress = unchecked((ulong)targetAddress);
        desc.ArgCount = (uint)args.Length;
        desc.ReturnIsFloat = returnIsFloat ? (byte)1 : (byte)0;

        uint floatMask = 0;
        for (int i = 0; i < args.Length; i++)
        {
            desc.Args[i] = args[i].RawBits;
            if (args[i].IsFloat)
            {
                floatMask |= 1u << i;
            }
        }

        desc.FloatArgMask = floatMask;

        NmExceptionInfo exInfo = default;
        NmStatus status = _table->CallNativeGuarded(&desc, &exInfo);
        if (status == NmStatus.ErrGameException)
        {
            throw new InvalidOperationException(
                $"Native call 0x{(ulong)targetAddress:X} threw native exception 0x{exInfo.ExceptionCode:X8} at 0x{exInfo.ExceptionAddress:X}: {exInfo.GetMessage()}");
        }

        if (status != NmStatus.Ok) EnsureOk(status, $"InvokeNativeEx(0x{(ulong)targetAddress:X})");
        return new NativeCallResult(desc.OutInt, desc.OutFloatBits);
    }

    /// <inheritdoc/>
    public IDisposable RegisterFrameCallback(Action<float> onFrame)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        if (_table->RegisterFrameCallback is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(new FrameCallbackWrapper(this, onFrame));
        ulong token = 0;
        NmStatus status = _table->RegisterFrameCallback(&OnNativeFrame, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            EnsureOk(status, "RegisterFrameCallback");
        }

        var key = (CallbackKind.Frame, token);
        _pinnedCallbacks[key] = handle;
        return new ActionDisposable(() =>
        {
            if (_table->UnregisterFrameCallback is not null)
            {
                _table->UnregisterFrameCallback(key.token);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    /// <inheritdoc/>
    public bool EnqueueGameThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        if (_table->EnqueueMainThread is not null)
        {
            var item = new PendingWorkItem(this, action);
            GCHandle handle = GCHandle.Alloc(item);
            nint ptr = GCHandle.ToIntPtr(handle);
            _pendingWorkHandles[ptr] = handle;

            NmStatus status = _table->EnqueueMainThread(&OnNativeMainThreadDrain, (void*)ptr);
            if (status != NmStatus.Ok)
            {
                if (_pendingWorkHandles.TryRemove(ptr, out GCHandle removed) && removed.IsAllocated)
                {
                    removed.Free();
                }

                if (status == NmStatus.ErrQueueFull)
                {
                    return false;
                }

                EnsureOk(status, "EnqueueMainThread");
            }

            return true;
        }

        while (true)
        {
            int cur = Volatile.Read(ref _pendingWorkCount);
            if (cur >= MaxMockPendingWork)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _pendingWorkCount, cur + 1, cur) == cur)
            {
                break;
            }
        }

        _pendingWork.Enqueue(action);
        return true;
    }

    /// <inheritdoc/>
    public int DrainGameThreadQueue(float deltaSeconds = 0f, int maxItems = 256)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxItems);
        if (maxItems == 0)
        {
            return 0;
        }

        int drained = 0;
        bool prev = s_inNativeGameFrame;
        s_inNativeGameFrame = true;
        try
        {
            while (drained < maxItems && _pendingWork.TryDequeue(out Action? work))
            {
                Interlocked.Decrement(ref _pendingWorkCount);
                work();
                drained++;
            }
        }
        finally
        {
            s_inNativeGameFrame = prev;
        }

        if (_table->DrainMainThreadQueue is not null)
        {
            _table->DrainMainThreadQueue(deltaSeconds, (uint)Math.Max(1, maxItems));
        }

        return drained;
    }

    /// <inheritdoc/>
    public IDisposable RegisterFileOverlayResolver(Func<string, byte[]?> resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        if (_table->RegisterFileOverlay is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(resolver);
        ulong token = 0;
        NmStatus status = _table->RegisterFileOverlay(&OnNativeFileOverlay, &OnNativeFileOverlayFree, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            EnsureOk(status, "RegisterFileOverlay");
        }

        var key = (CallbackKind.FileOverlay, token);
        _pinnedCallbacks[key] = handle;
        Volatile.Write(ref _managedFileOverlayToken, token);
        return new ActionDisposable(() =>
        {
            if (Volatile.Read(ref _managedFileOverlayToken) == key.token)
            {
                Volatile.Write(ref _managedFileOverlayToken, 0);
            }

            if (_table->UnregisterFileOverlay is not null)
            {
                _table->UnregisterFileOverlay(key.token);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    private void PublishOverlayFilter(ulong token, byte** paths, nuint count)
    {
        NmStatus status = _table->SetFileOverlayKnownPaths(token, paths, count);
        if (status == NmStatus.ErrAllocFailed)
        {
            // Retry once after native rollback has released the temporary indexes.
            status = _table->SetFileOverlayKnownPaths(token, paths, count);
        }

        // Throwing after insertion would orphan the managed registration.
        if (status != NmStatus.Ok)
        {
            Console.Error.WriteLine($"Native overlay path publication failed ({status}); managed paths may be unavailable until refresh.");
        }
    }

    /// <inheritdoc/>
    public void SetFileOverlayKnownPaths(IReadOnlyCollection<string> normalizedPaths)
    {
        ArgumentNullException.ThrowIfNull(normalizedPaths);
        ulong token = Volatile.Read(ref _managedFileOverlayToken);
        if (token == 0 || _table->SetFileOverlayKnownPaths is null)
        {
            return;
        }

        int count = normalizedPaths.Count;
        if (count == 0)
        {
            PublishOverlayFilter(token, null, 0);
            return;
        }

        byte** ptrs = (byte**)NativeMemory.Alloc((nuint)count, (nuint)sizeof(byte*));
        int allocated = 0;
        try
        {
            foreach (string path in normalizedPaths)
            {
                int byteLen = Encoding.UTF8.GetByteCount(path);
                byte* buf = (byte*)NativeMemory.Alloc((nuint)(byteLen + 1));
                Encoding.UTF8.GetBytes(path, new Span<byte>(buf, byteLen));
                buf[byteLen] = 0;
                ptrs[allocated++] = buf;
            }

            PublishOverlayFilter(token, ptrs, (nuint)allocated);
        }
        finally
        {
            for (int i = 0; i < allocated; i++)
            {
                NativeMemory.Free(ptrs[i]);
            }

            NativeMemory.Free(ptrs);
        }
    }

    /// <inheritdoc/>
    public bool SupportsConnectionToken => _table->GetActiveConnectionToken is not null;

    /// <inheritdoc/>
    public ulong GetActiveConnectionToken()
    {
        if (_table->GetActiveConnectionToken is null)
        {
            return 0;
        }

        ulong token = 0;
        return _table->GetActiveConnectionToken(&token) == NmStatus.Ok ? token : 0;
    }

    /// <inheritdoc/>
    public byte[]? ReadStockGameFile(string virtualPath)
        => ReadNativeFile(virtualPath, _table->FilesReadStock);

    internal byte[]? ReadNativeOverlay(string virtualPath)
        => ReadNativeFile(virtualPath, _table->ResolveFileOverlay, Services.FileOverlayService.MaxAreaTableBytes);

    private byte[]? ReadNativeFile(
        string virtualPath, delegate* unmanaged[Cdecl]<byte*, byte**, nuint*, NmStatus> read, int maxBytes = int.MaxValue)
    {
        string normalized = NormalizeAndValidateVirtualPath(virtualPath);
        if (read is null)
        {
            return null;
        }

        byte[] utf8 = ToNullTerminatedUtf8(normalized);
        byte* outData = null;
        nuint outSize = 0;
        try
        {
            fixed (byte* pPath = utf8)
            {
                NmStatus status = read(pPath, &outData, &outSize);
                if (status != NmStatus.Ok || outData is null)
                {
                    return null;
                }
            }

            if (outSize > (nuint)maxBytes) throw new OverflowException();
            int len = checked((int)outSize);
            byte[] copy = new byte[len];
            if (len > 0)
            {
                Marshal.Copy((nint)outData, copy, 0, len);
            }

            return copy;
        }
        finally
        {
            if (outData is not null && _table->FreeFileOverlayBuffer is not null)
            {
                _table->FreeFileOverlayBuffer(outData);
            }
        }
    }

    /// <inheritdoc/>
    public bool SupportsOodleDecompress =>
        !_oodleFaulted && _table->FilesOodleDecompress is not null && NativeBuildId is not (NmBuildId.Unknown or NmBuildId.Synthetic);

    // Set once the game's decoder faulted (the native side disables it too).
    private volatile bool _oodleFaulted;

    /// <inheritdoc/>
    public void DecompressOodle(ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        if (compressed.IsEmpty || compressed.Length > NativeShimConstants.OodleMaxDecompressedBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(compressed), compressed.Length, $"Compressed size must be 1..{NativeShimConstants.OodleMaxDecompressedBytes} bytes.");
        }

        if (output.IsEmpty || output.Length > NativeShimConstants.OodleMaxDecompressedBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(output), output.Length, $"Decompressed size must be 1..{NativeShimConstants.OodleMaxDecompressedBytes} bytes.");
        }

        if (_table->FilesOodleDecompress is null)
        {
            throw new NotSupportedException("The native shim does not export files_oodle_decompress.");
        }

        if (!SupportsOodleDecompress)
        {
            throw new NotSupportedException("Oodle decompression is not available on this client.");
        }

        NmStatus status;
        fixed (byte* src = compressed)
        fixed (byte* dst = output)
        {
            status = _table->FilesOodleDecompress(src, (nuint)compressed.Length, dst, (nuint)output.Length);
        }

        switch (status)
        {
            case NmStatus.Ok:
                return;
            case NmStatus.ErrInvalidData:
                throw new InvalidDataException($"Oodle data did not decompress to exactly {output.Length} bytes.");
            case NmStatus.ErrGameException:
                _oodleFaulted = true;
                throw new InvalidOperationException("The game's Oodle decoder faulted (caught by the native wall); Oodle decompression is now disabled for this session.");
            case NmStatus.ErrNotSupportedOnPlatform or NmStatus.ErrSymbolNotFound or NmStatus.ErrByteMismatch or NmStatus.ErrNotInitialized:
                throw new NotSupportedException($"The game's Oodle decoder is unavailable on this client ({status}).");
            default:
                EnsureOk(status, "FilesOodleDecompress");
                return;
        }
    }

    /// <inheritdoc/>
    public void InvalidateCachedAsset(string virtualPath) => _ = InvalidateCachedAssetWithStatus(virtualPath);

    /// <inheritdoc/>
    public NmStatus InvalidateCachedAssetWithStatus(string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        if (Volatile.Read(ref _disposed))
        {
            return NmStatus.ErrNotInitialized;
        }

        if (_table->FilesInvalidate is null)
        {
            return NmStatus.ErrNotSupportedOnPlatform;
        }

        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        byte[] utf8 = ToNullTerminatedUtf8(normalized);
        fixed (byte* pPath = utf8)
        {
            return _table->FilesInvalidate(pPath);
        }
    }

    /// <inheritdoc/>
    public NmStatus HotReloadAllAssets()
    {
        if (Volatile.Read(ref _disposed))
        {
            return NmStatus.ErrNotInitialized;
        }

        if (_table->FilesHotReloadAll is null)
        {
            return NmStatus.ErrNotSupportedOnPlatform;
        }

        return _table->FilesHotReloadAll();
    }

    /// <inheritdoc/>
    public IDisposable RegisterRulesetReceiver(byte rulesetId, Action<ReadOnlyMemory<byte>> onPayload)
    {
        ArgumentNullException.ThrowIfNull(onPayload);
        if (_table->RegisterRulesetHandler is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(new RulesetCallbackWrapper(this, onPayload));
        ulong token = 0;
        NmStatus status = _table->RegisterRulesetHandler(rulesetId, &OnNativeRulesetRx, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            EnsureOk(status, "RegisterRulesetReceiver");
        }

        var key = (CallbackKind.Ruleset, token);
        _pinnedCallbacks[key] = handle;
        return new ActionDisposable(() =>
        {
            if (_table->UnregisterRulesetHandler is not null)
            {
                _table->UnregisterRulesetHandler(key.token);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    /// <inheritdoc/>
    public void SendRulesetPacket(byte rulesetId, ReadOnlySpan<byte> payload)
    {
        if (_table->SendRulesetPacket is null)
        {
            throw new NotSupportedException("Native shim does not expose send_ruleset_packet.");
        }

        fixed (byte* pData = payload)
        {
            NmStatus status = _table->SendRulesetPacket(rulesetId, pData, (uint)payload.Length);
            EnsureOk(status, "SendRulesetPacket");
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterChatInterceptor(Func<string, string, bool> onIncomingChat)
    {
        ArgumentNullException.ThrowIfNull(onIncomingChat);
        if (_table->RegisterChatChannelHandler is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(new ChatCallbackWrapper(this, onIncomingChat));
        ulong token = 0;
        NmStatus status = _table->RegisterChatChannelHandler(&OnNativeChatRx, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            EnsureOk(status, "RegisterChatInterceptor");
        }

        var key = (CallbackKind.Chat, token);
        _pinnedCallbacks[key] = handle;
        return new ActionDisposable(() =>
        {
            if (_table->UnregisterChatChannelHandler is not null)
            {
                _table->UnregisterChatChannelHandler(key.token);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    /// <inheritdoc/>
    public void SendChatLine(string text)
    {
        if (_table->SendChatLine is null)
        {
            throw new NotSupportedException("Native shim does not expose send_chat_line.");
        }

        byte[] utf8 = ToNullTerminatedUtf8(text);
        fixed (byte* pText = utf8)
        {
            NmStatus status = _table->SendChatLine(pText);
            EnsureOk(status, "SendChatLine");
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterRawOpcodeReceiver(ushort opcode, Action<ReadOnlyMemory<byte>> onPayload)
    {
        ArgumentNullException.ThrowIfNull(onPayload);
        if (_table->RegisterOpcodeHandlerGroup is not null)
        {
            return RegisterRawOpcodeGroup(opcode, opcode, (_, payload) => onPayload(payload));
        }

        List<Action<ReadOnlyMemory<byte>>> list = _rawReceivers.GetOrAdd(opcode, _ => []);
        lock (list)
        {
            list.Add(onPayload);
        }

        return new ActionDisposable(() =>
        {
            lock (list)
            {
                list.Remove(onPayload);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterRawOpcodeGroup(ushort minOpcode, ushort maxOpcode, Action<ushort, ReadOnlyMemory<byte>> onPayload)
    {
        ArgumentNullException.ThrowIfNull(onPayload);
        if (_table->RegisterOpcodeHandlerGroup is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(new OpcodeHandlerWrapper(this, onPayload));
        ulong token = 0;
        NmStatus status = _table->RegisterOpcodeHandlerGroup(minOpcode, maxOpcode, &OnNativeOpcodeRx, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            EnsureOk(status, $"RegisterRawOpcodeGroup(0x{minOpcode:X4}..0x{maxOpcode:X4})");
        }

        var key = (CallbackKind.OpcodeRx, token);
        _pinnedCallbacks[key] = handle;
        return new ActionDisposable(() =>
        {
            if (_table->UnregisterOpcodeHandlerGroup is not null)
            {
                _table->UnregisterOpcodeHandlerGroup(key.token);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterRawOpcodeStreamHandler(ushort minOpcode, ushort maxOpcode, Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool> onStream)
    {
        ArgumentNullException.ThrowIfNull(onStream);
        if (_table->RegisterOpcodeHandlerGroup is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(new OpcodeHandlerWrapper(this, onStream));
        ulong token = 0;
        NmStatus status = _table->RegisterOpcodeHandlerGroup(minOpcode, maxOpcode, &OnNativeOpcodeRx, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            EnsureOk(status, $"RegisterRawOpcodeStreamHandler(0x{minOpcode:X4}..0x{maxOpcode:X4})");
        }

        var key = (CallbackKind.OpcodeRx, token);
        _pinnedCallbacks[key] = handle;
        return new ActionDisposable(() =>
        {
            if (_table->UnregisterOpcodeHandlerGroup is not null)
            {
                _table->UnregisterOpcodeHandlerGroup(key.token);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    /// <inheritdoc/>
    public bool StreamRead(nint streamHandle, Span<byte> destination)
    {
        if (streamHandle == nint.Zero || _table->StreamRead is null)
        {
            return false;
        }

        if (destination.IsEmpty)
        {
            return true;
        }

        fixed (byte* pDst = destination)
        {
            return _table->StreamRead((void*)streamHandle, pDst, (ulong)destination.Length) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public void SendRawPacket(ushort opcode, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, "Raw packet payload exceeds 65536 bytes.");
        }

        if (_table->SendRawPacket is null)
        {
            return;
        }

        fixed (byte* pPayload = payload)
        {
            NmStatus status = _table->SendRawPacket(opcode, pPayload, (uint)payload.Length);
            if (status != NmStatus.Ok) EnsureOk(status, $"SendRawPacket(0x{opcode:X4})");
        }
    }

    /// <inheritdoc/>
    public GealInvocationResult InvokeGeal(uint objectId, string entryName, bool isEvent, ReadOnlySpan<GealValue> args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
        if (_table->GealInvokeFunction is null)
        {
            return new(false, GealValue.Null, "Native shim does not expose geal_invoke_function.");
        }

        byte[] fnUtf8 = ToNullTerminatedUtf8(entryName.Trim());
        byte[] argsJsonUtf8 = ToNullTerminatedUtf8(SerializeGealArgumentsJson(args));
        byte[] outBuf = new byte[1024];
        nuint outLen = 0;

        NmStatus status;
        fixed (byte* pFn = fnUtf8)
        fixed (byte* pArgs = argsJsonUtf8)
        fixed (byte* pOut = outBuf)
        {
            status = _table->GealInvokeFunction(objectId, pFn, pArgs, pOut, (nuint)outBuf.Length, &outLen);
        }

        if (status == NmStatus.ErrBufferTooSmall && outLen > 0 && outLen <= 1024u * 1024u)
        {
            outBuf = new byte[(int)outLen + 1];
            fixed (byte* pFn = fnUtf8)
            fixed (byte* pArgs = argsJsonUtf8)
            fixed (byte* pOut = outBuf)
            {
                status = _table->GealInvokeFunction(objectId, pFn, pArgs, pOut, (nuint)outBuf.Length, &outLen);
            }
        }

        if (status != NmStatus.Ok)
        {
            return new GealInvocationResult(false, GealValue.Null, $"geal_invoke_function('{entryName}') failed with status {status}.");
        }

        if (outLen == 0)
        {
            return new GealInvocationResult(true, GealValue.Null);
        }

        int len = (int)Math.Min(outLen, (nuint)outBuf.Length);
        string resultJson = Encoding.UTF8.GetString(outBuf, 0, len).TrimEnd('\0');
        return new GealInvocationResult(true, DeserializeGealValueJson(resultJson));
    }

    // Each running shim exposes one table and allocates monotonic playback handles.
    internal nint BackendId => (nint)_table;

    /// <inheritdoc/>
    public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume) =>
        PlayAudio(pathOrEvent, isFmodEvent, volume, loop: false);

    /// <inheritdoc/>
    public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume, bool loop)
    {
        if (Volatile.Read(ref _disposed))
        {
            return 0;
        }

        byte[] utf8 = ToNullTerminatedUtf8(pathOrEvent);
        fixed (byte* pPath = utf8)
        {
            int handle = 0;
            if (isFmodEvent && _table->AudioPlayEvent is not null)
            {
                if (_table->AudioPlayEvent(pPath, Services.AudioService.ClampVolume(volume), &handle) == NmStatus.Ok && handle > 0)
                {
                    return handle;
                }
            }
            else if (!isFmodEvent && _table->AudioPlayOgg is not null)
            {
                if (_table->AudioPlayOgg(pPath, Services.AudioService.ClampVolume(volume), loop ? 1 : 0, &handle) == NmStatus.Ok && handle > 0)
                {
                    return handle;
                }
            }
        }

        // Return 0 on failure so callers never receive a synthetic ID that collides with real native handles.
        return 0;
    }

    /// <inheritdoc/>
    public void SetAudioVolume(int channelHandle, float volume) =>
        _ = TrySetAudioVolume(channelHandle, volume);

    /// <inheritdoc/>
    public bool TrySetAudioVolume(int channelHandle, float volume)
    {
        if (Volatile.Read(ref _disposed) || _table->AudioSetVolume is null || channelHandle <= 0)
        {
            return false;
        }

        float clamped = Services.AudioService.ClampVolume(volume);
        NmStatus status = _table->AudioSetVolume(channelHandle, clamped);
        if (status != NmStatus.Ok)
        {
            long fails = Interlocked.Increment(ref _audioSetVolumeFailures);
            long nowMs = Environment.TickCount64;
            long lastMs = Volatile.Read(ref _lastAudioSetVolumeLogTickMs);
            if (nowMs - lastMs >= 5000 &&
                Interlocked.CompareExchange(ref _lastAudioSetVolumeLogTickMs, nowMs, lastMs) == lastMs)
            {
                Console.Error.WriteLine($"Native AudioSetVolume failed for channel {channelHandle} ({status}, failures={fails}).");
            }

            return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public bool IsAudioPlaying(int channelHandle) =>
        TryQueryAudioPlaying(channelHandle, out bool playing) && playing;

    /// <inheritdoc/>
    public bool TryQueryAudioPlaying(int channelHandle, out bool isPlaying)
    {
        isPlaying = false;
        if (Volatile.Read(ref _disposed) || _table->AudioIsPlaying is null || channelHandle <= 0)
        {
            return false;
        }

        int playing = 0;
        if (_table->AudioIsPlaying(channelHandle, &playing) != NmStatus.Ok)
        {
            return false;
        }

        isPlaying = playing != 0;
        return true;
    }

    /// <inheritdoc/>
    public bool SupportsAudioPlayingQuery =>
        !Volatile.Read(ref _disposed) && _table->AudioIsPlaying is not null;

    /// <inheritdoc/>
    public void StopAudio(int channelHandle) =>
        _ = TryStopAudio(channelHandle);

    /// <inheritdoc/>
    public bool TryStopAudio(int channelHandle)
    {
        if (Volatile.Read(ref _disposed) || channelHandle <= 0 || _table->AudioStop is null)
        {
            return false;
        }

        NmStatus status = _table->AudioStop(channelHandle);
        if (status != NmStatus.Ok)
        {
            long failures = Interlocked.Increment(ref _audioStopFailures);
            long now = Environment.TickCount64;
            long last = Volatile.Read(ref _lastAudioStopLogTickMs);
            if (now - last >= 5000 && Interlocked.CompareExchange(ref _lastAudioStopLogTickMs, now, last) == last)
            {
                Console.Error.WriteLine($"Native AudioStop failed for channel {channelHandle} ({status}, failures={failures}).");
            }
            return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public nint GetNativeUiRoot()
    {
        if (_table->UiGetActiveRoot is not null)
        {
            void* activeRoot = null;
            if (_table->UiGetActiveRoot(&activeRoot) == NmStatus.Ok && activeRoot is not null)
            {
                return (nint)activeRoot;
            }
        }

        if (_table->UiGetRoot is null)
        {
            return nint.Zero;
        }

        void* root = null;
        return _table->UiGetRoot(&root) == NmStatus.Ok ? (nint)root : nint.Zero;
    }

    /// <inheritdoc/>
    public nint CreateNativeUiWindow(string virtualPath) => CreateNativeUiWindow(virtualPath, null);

    /// <inheritdoc/>
    public nint CreateNativeUiWindow(string virtualPath, string? rootIds)
    {
        if (rootIds is not null && UiCreateWindowWithIdsExport is not null)
        {
            return CreateNativeUiWindowWithIds(nint.Zero, virtualPath, rootIds);
        }

        if (_table->UiCreateWindow is null || string.IsNullOrWhiteSpace(virtualPath))
        {
            return nint.Zero;
        }

        byte[] utf8 = ToNullTerminatedUtf8(virtualPath);
        fixed (byte* pPath = utf8)
        {
            void* ctrl = null;
            return _table->UiCreateWindow(pPath, &ctrl) == NmStatus.Ok ? (nint)ctrl : nint.Zero;
        }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiWindowInto(nint parentControl, string virtualPath) => CreateNativeUiWindowInto(parentControl, virtualPath, null);

    /// <inheritdoc/>
    public nint CreateNativeUiWindowInto(nint parentControl, string virtualPath, string? rootIds)
    {
        if (rootIds is not null && UiCreateWindowWithIdsExport is not null && parentControl != nint.Zero)
        {
            return CreateNativeUiWindowWithIds(parentControl, virtualPath, rootIds);
        }

        if (_table->UiCreateWindowInto is null || parentControl == nint.Zero || string.IsNullOrWhiteSpace(virtualPath))
        {
            return nint.Zero;
        }

        byte[] utf8 = ToNullTerminatedUtf8(virtualPath);
        fixed (byte* pPath = utf8)
        {
            void* ctrl = null;
            return _table->UiCreateWindowInto((void*)parentControl, pPath, &ctrl) == NmStatus.Ok ? (nint)ctrl : nint.Zero;
        }
    }

    // nm_ui_create_window_with_ids is a plain export (no ABI table slot), so an older shim simply lacks it and the
    // mount goes through the old slots, unchecked.
    private static readonly delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus> s_uiCreateWindowWithIds = ResolveUiCreateWindowWithIds();

    // Internal test seam: the resolved export, or a mock, or null for a shim without it.
    internal delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus> UiCreateWindowWithIdsExport { get; set; } = s_uiCreateWindowWithIds;

    private static delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus> ResolveUiCreateWindowWithIds() =>
        NativeLibrary.TryLoad("LocalExile.ClientHost.dll", out nint module) &&
        NativeLibrary.TryGetExport(module, "nm_ui_create_window_with_ids", out nint export)
            ? (delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus>)export
            : null;

    private nint CreateNativeUiWindowWithIds(nint parentControl, string virtualPath, string rootIds)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return nint.Zero;
        }

        byte[] pathUtf8 = ToNullTerminatedUtf8(virtualPath);
        byte[] idsUtf8 = ToNullTerminatedUtf8(rootIds);
        fixed (byte* pPath = pathUtf8)
        fixed (byte* pIds = idsUtf8)
        {
            void* ctrl = null;
            return UiCreateWindowWithIdsExport((void*)parentControl, pPath, pIds, &ctrl) == NmStatus.Ok ? (nint)ctrl : nint.Zero;
        }
    }

    /// <inheritdoc/>
    public nint FindNativeUiChild(nint parentControl, string dotPath)
    {
        if (_table->UiFindChild is null || parentControl == nint.Zero || string.IsNullOrWhiteSpace(dotPath))
        {
            return nint.Zero;
        }

        byte[] utf8 = ToNullTerminatedUtf8(dotPath);
        fixed (byte* pPath = utf8)
        {
            void* child = null;
            return _table->UiFindChild((void*)parentControl, pPath, &child) == NmStatus.Ok ? (nint)child : nint.Zero;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiVisible(nint control, bool visible)
    {
        if (_table->UiSetVisible is not null && control != nint.Zero)
        {
            _table->UiSetVisible((void*)control, visible ? 1 : 0);
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiText(nint control, string text, bool isButton)
    {
        if (_table->UiSetText is not null && control != nint.Zero)
        {
            byte[] utf8 = ToNullTerminatedUtf8(text ?? string.Empty);
            fixed (byte* pText = utf8)
            {
                _table->UiSetText((void*)control, pText, isButton ? 1 : 0);
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiRect(nint control, out UiRect rect)
    {
        rect = default;
        if (_table->UiGetRect is null || control == nint.Zero)
        {
            return false;
        }

        float x = 0f, y = 0f, w = 0f, h = 0f;
        if (_table->UiGetRect((void*)control, &x, &y, &w, &h) != NmStatus.Ok)
        {
            return false;
        }

        rect = new UiRect(x, y, w, h);
        return true;
    }

    /// <inheritdoc/>
    public void SetNativeUiPosition(nint control, float x, float y)
    {
        if (_table->UiSetPosition is not null && control != nint.Zero)
        {
            _table->UiSetPosition((void*)control, x, y);
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiSize(nint control, float width, float height)
    {
        if (_table->UiSetSize is not null && control != nint.Zero)
        {
            _table->UiSetSize((void*)control, width, height);
        }
    }

    // nm_ui_set_font is a plain export (no ABI table slot), so an older shim simply lacks it.
    private static readonly delegate* unmanaged[Cdecl]<void*, byte*, uint, NmStatus> s_uiSetFont =
        (delegate* unmanaged[Cdecl]<void*, byte*, uint, NmStatus>)ResolveClientHostExport("nm_ui_set_font");

    internal delegate* unmanaged[Cdecl]<void*, byte*, uint, NmStatus> UiSetFontOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiFont(nint control, string fontId, uint fontSize)
    {
        if (control == nint.Zero || (string.IsNullOrWhiteSpace(fontId) && fontSize == 0u))
        {
            return false;
        }

        delegate* unmanaged[Cdecl]<void*, byte*, uint, NmStatus> fn = UiSetFontOverride is not null
            ? UiSetFontOverride
            : s_uiSetFont;
        if (fn is null)
        {
            return false;
        }

        byte[] fontUtf8 = string.IsNullOrWhiteSpace(fontId) ? [0] : ToNullTerminatedUtf8(fontId.Trim());
        fixed (byte* pFont = fontUtf8)
        {
            return fn((void*)control, pFont, fontSize) == NmStatus.Ok;
        }
    }

    // nm_ui_set_control_color / nm_ui_measure_text / nm_ui_set_button_state_image are plain exports (no ABI slot).
    private static readonly delegate* unmanaged[Cdecl]<void*, int, uint, NmStatus> s_uiSetControlColor =
        (delegate* unmanaged[Cdecl]<void*, int, uint, NmStatus>)ResolveClientHostExport("nm_ui_set_control_color");

    internal delegate* unmanaged[Cdecl]<void*, int, uint, NmStatus> UiSetControlColorOverride { get; set; }

    private bool SetNativeUiStyleColor(nint control, int colorSlot, uint rgba)
    {
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, int, uint, NmStatus> fn = UiSetControlColorOverride is not null
            ? UiSetControlColorOverride
            : s_uiSetControlColor;
        return fn is not null && fn((void*)control, colorSlot, rgba) == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public bool SetNativeUiBackgroundColor(nint control, uint rgba) => SetNativeUiStyleColor(control, 0, rgba);

    /// <inheritdoc/>
    public bool SetNativeUiBorderColor(nint control, uint rgba) => SetNativeUiStyleColor(control, 1, rgba);

    /// <inheritdoc/>
    public bool SetNativeUiForegroundColor(nint control, uint rgba) => SetNativeUiStyleColor(control, 2, rgba);

    /// <inheritdoc/>
    public bool SetNativeUiOutlineColor(nint control, uint rgba) => SetNativeUiStyleColor(control, 3, rgba);

    /// <inheritdoc/>
    public bool SetNativeUiGlowColor(nint control, uint rgba) => SetNativeUiStyleColor(control, 4, rgba);

    private static readonly delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> s_uiSetBackgroundTexture =
        (delegate* unmanaged[Cdecl]<void*, byte*, NmStatus>)ResolveClientHostExport("nm_ui_set_background_texture");

    internal delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> UiSetBackgroundTextureOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiBackgroundTexture(nint control, string texturePath)
    {
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> fn = UiSetBackgroundTextureOverride is not null
            ? UiSetBackgroundTextureOverride
            : s_uiSetBackgroundTexture;
        if (fn is null) return false;
        string normalized = (texturePath ?? string.Empty).Trim();
        byte[] pathUtf8 = normalized.Length == 0 ? [0] : ToNullTerminatedUtf8(normalized);
        fixed (byte* pPath = pathUtf8)
        {
            return fn((void*)control, pPath) == NmStatus.Ok;
        }
    }

    private static readonly delegate* unmanaged[Cdecl]<void*, byte**, uint, NmStatus> s_uiSetBorderSprites =
        (delegate* unmanaged[Cdecl]<void*, byte**, uint, NmStatus>)ResolveClientHostExport("nm_ui_set_border_sprites");

    internal delegate* unmanaged[Cdecl]<void*, byte**, uint, NmStatus> UiSetBorderSpritesOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiBorderSprites(nint control, IReadOnlyList<string> texturePaths)
    {
        if (control == nint.Zero || texturePaths is null) return false;
        delegate* unmanaged[Cdecl]<void*, byte**, uint, NmStatus> fn = UiSetBorderSpritesOverride is not null
            ? UiSetBorderSpritesOverride
            : s_uiSetBorderSprites;
        if (fn is null) return false;
        int count = texturePaths.Count;
        if (count is not (0 or 1 or 8)) return false;
        if (count == 0)
        {
            return fn((void*)control, null, 0u) == NmStatus.Ok;
        }

        GCHandle[] handles = new GCHandle[count];
        nint[] pointers = new nint[count];
        try
        {
            for (int i = 0; i < count; i++)
            {
                string normalized = (texturePaths[i] ?? string.Empty).Trim();
                byte[] utf8 = normalized.Length == 0 ? [0] : ToNullTerminatedUtf8(normalized);
                handles[i] = GCHandle.Alloc(utf8, GCHandleType.Pinned);
                pointers[i] = handles[i].AddrOfPinnedObject();
            }

            fixed (nint* pPaths = pointers)
            {
                return fn((void*)control, (byte**)pPaths, (uint)count) == NmStatus.Ok;
            }
        }
        finally
        {
            for (int i = 0; i < count; i++)
            {
                if (handles[i].IsAllocated)
                {
                    handles[i].Free();
                }
            }
        }
    }

    private static readonly delegate* unmanaged[Cdecl]<void*, int, int, NmStatus> s_uiSetAutoSize =
        (delegate* unmanaged[Cdecl]<void*, int, int, NmStatus>)ResolveClientHostExport("nm_ui_set_auto_size");

    internal delegate* unmanaged[Cdecl]<void*, int, int, NmStatus> UiSetAutoSizeOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiAutoSize(nint control, bool autoWidth, bool autoHeight)
    {
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, int, int, NmStatus> fn = UiSetAutoSizeOverride is not null
            ? UiSetAutoSizeOverride
            : s_uiSetAutoSize;
        return fn is not null && fn((void*)control, autoWidth ? 1 : 0, autoHeight ? 1 : 0) == NmStatus.Ok;
    }

    private static readonly delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> s_uiTextBoxSetEmptyText =
        (delegate* unmanaged[Cdecl]<void*, byte*, NmStatus>)ResolveClientHostExport("nm_ui_textbox_set_empty_text");

    internal delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> UiSetTextBoxEmptyTextOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiTextBoxEmptyText(nint control, string text)
    {
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, byte*, NmStatus> fn = UiSetTextBoxEmptyTextOverride is not null
            ? UiSetTextBoxEmptyTextOverride
            : s_uiTextBoxSetEmptyText;
        if (fn is null) return false;
        byte[] utf8 = ToNullTerminatedUtf8(text ?? string.Empty);
        fixed (byte* pText = utf8)
        {
            return fn((void*)control, pText) == NmStatus.Ok;
        }
    }

    private static readonly delegate* unmanaged[Cdecl]<void*, int, NmStatus> s_uiSetTextAlign =
        (delegate* unmanaged[Cdecl]<void*, int, NmStatus>)ResolveClientHostExport("nm_ui_set_text_align");

    internal delegate* unmanaged[Cdecl]<void*, int, NmStatus> UiSetTextAlignOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiTextAlign(nint control, UiTextAlign align)
    {
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, int, NmStatus> fn = UiSetTextAlignOverride is not null
            ? UiSetTextAlignOverride
            : s_uiSetTextAlign;
        return fn is not null && fn((void*)control, (int)align) == NmStatus.Ok;
    }

    private static readonly delegate* unmanaged[Cdecl]<void*, int, byte*, NmStatus> s_uiSetButtonStateImage =
        (delegate* unmanaged[Cdecl]<void*, int, byte*, NmStatus>)ResolveClientHostExport("nm_ui_set_button_state_image");

    internal delegate* unmanaged[Cdecl]<void*, int, byte*, NmStatus> UiSetButtonStateImageOverride { get; set; }

    /// <inheritdoc/>
    public bool SetNativeUiButtonImage(nint control, UiButtonImageState state, string texturePath)
    {
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, int, byte*, NmStatus> fn = UiSetButtonStateImageOverride is not null
            ? UiSetButtonStateImageOverride
            : s_uiSetButtonStateImage;
        if (fn is null) return false;
        string normalized = (texturePath ?? string.Empty).Trim();
        byte[] pathUtf8 = normalized.Length == 0 ? [0] : ToNullTerminatedUtf8(normalized);
        fixed (byte* pPath = pathUtf8)
        {
            return fn((void*)control, (int)state, pPath) == NmStatus.Ok;
        }
    }

    private static readonly delegate* unmanaged[Cdecl]<void*, byte*, float*, float*, NmStatus> s_uiMeasureText =
        (delegate* unmanaged[Cdecl]<void*, byte*, float*, float*, NmStatus>)ResolveClientHostExport("nm_ui_measure_text");

    internal delegate* unmanaged[Cdecl]<void*, byte*, float*, float*, NmStatus> UiMeasureTextOverride { get; set; }

    /// <inheritdoc/>
    public bool TryMeasureNativeUiText(nint control, string text, out float width, out float height)
    {
        width = 0f;
        height = 0f;
        if (control == nint.Zero) return false;
        delegate* unmanaged[Cdecl]<void*, byte*, float*, float*, NmStatus> fn = UiMeasureTextOverride is not null
            ? UiMeasureTextOverride
            : s_uiMeasureText;
        if (fn is null) return false;
        byte[] textUtf8 = ToNullTerminatedUtf8(text ?? string.Empty);
        fixed (byte* pText = textUtf8)
        {
            float w = 0f;
            float h = 0f;
            if (fn((void*)control, pText, &w, &h) != NmStatus.Ok) return false;
            width = w;
            height = h;
            return true;
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiEnabled(nint control, bool enabled)
    {
        if (_table->UiSetEnabled is not null && control != nint.Zero)
        {
            _table->UiSetEnabled((void*)control, enabled ? 1 : 0);
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiEnabled(nint control, out bool enabled)
    {
        enabled = false;
        if (_table->UiGetEnabled is null || control == nint.Zero)
        {
            return false;
        }

        int raw = 0;
        if (_table->UiGetEnabled((void*)control, &raw) != NmStatus.Ok)
        {
            return false;
        }

        enabled = raw != 0;
        return true;
    }

    /// <inheritdoc/>
    public bool RemoveNativeUiChild(nint parentControl, nint childControl)
    {
        if (_table->UiRemoveChild is null || parentControl == nint.Zero || childControl == nint.Zero)
        {
            return false;
        }

        return _table->UiRemoveChild((void*)parentControl, (void*)childControl) == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public void DestroyNativeUiControl(nint control)
    {
        if (control == nint.Zero)
        {
            return;
        }

        CleanupUiSlotsForControl(control);
        if (_table->UiDestroyControl is not null)
        {
            _table->UiDestroyControl((void*)control);
        }
    }

    /// <inheritdoc/>
    public string? GetNativeUiTextBoxText(nint textboxControl)
    {
        if (_table->UiTextboxGetText is null || textboxControl == nint.Zero)
        {
            return null;
        }

        nuint length = 0;
        NmStatus st = _table->UiTextboxGetText((void*)textboxControl, null, 0, &length);
        if (st != NmStatus.Ok)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int cap = checked((int)length + 1);
            byte[] buf = new byte[cap];
            fixed (byte* pBuf = buf)
            {
                nuint actual = 0;
                st = _table->UiTextboxGetText((void*)textboxControl, pBuf, (nuint)cap, &actual);
                if (st == NmStatus.Ok)
                {
                    return Encoding.UTF8.GetString(buf, 0, checked((int)actual));
                }

                if (st != NmStatus.ErrBufferTooSmall || actual == 0)
                {
                    return null;
                }

                length = actual;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public void SetNativeUiTextBoxText(nint textboxControl, string text)
    {
        if (_table->UiTextboxSetText is null || textboxControl == nint.Zero)
        {
            return;
        }

        byte[] utf8 = ToNullTerminatedUtf8(text ?? string.Empty);
        fixed (byte* pText = utf8)
        {
            _table->UiTextboxSetText((void*)textboxControl, pText);
        }
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiTextBoxChanged(nint textboxControl, Action onChanged) =>
        SubscribeNativeUiEvent(
            CallbackKind.TextBoxChanged,
            textboxControl,
            onChanged,
            _table->UiTextboxSubscribeChanged);

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiTextBoxSubmitted(nint textboxControl, Action onSubmitted) =>
        SubscribeNativeUiEvent(
            CallbackKind.TextBoxSubmitted,
            textboxControl,
            onSubmitted,
            _table->UiTextboxSubscribeSubmitted);

    /// <inheritdoc/>
    public bool? GetNativeUiCheckBoxChecked(nint checkboxControl)
    {
        if (_table->UiCheckboxGetChecked is null || checkboxControl == nint.Zero)
        {
            return null;
        }

        int value = 0;
        return _table->UiCheckboxGetChecked((void*)checkboxControl, &value) == NmStatus.Ok ? value != 0 : null;
    }

    /// <inheritdoc/>
    public void SetNativeUiCheckBoxChecked(nint checkboxControl, bool isChecked)
    {
        if (_table->UiCheckboxSetChecked is not null && checkboxControl != nint.Zero)
        {
            _table->UiCheckboxSetChecked((void*)checkboxControl, isChecked ? 1 : 0);
        }
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiCheckBoxChanged(nint checkboxControl, Action onChanged) =>
        SubscribeNativeUiEvent(
            CallbackKind.CheckBoxChanged,
            checkboxControl,
            onChanged,
            _table->UiCheckboxSubscribeChanged);

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiClick(nint buttonControl, Action onClicked) =>
        SubscribeNativeUiEvent(
            CallbackKind.UiClick,
            buttonControl,
            onClicked,
            _table->UiSubscribeClick);

    /// <inheritdoc/>
    public bool TryGetNativeUiVisible(nint control, out bool visible)
    {
        visible = false;
        if (_table->UiIsVisible is null || control == nint.Zero)
        {
            return false;
        }

        int raw = 0;
        if (_table->UiIsVisible((void*)control, &raw) != NmStatus.Ok)
        {
            return false;
        }

        visible = raw != 0;
        return true;
    }

    /// <inheritdoc/>
    public string? GetNativeUiId(nint control)
    {
        if (_table->UiGetControlId is null || control == nint.Zero)
        {
            return null;
        }

        nuint length = 0;
        NmStatus st = _table->UiGetControlId((void*)control, null, 0, &length);
        if (st != NmStatus.Ok)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int cap = checked((int)length + 1);
            byte[] buf = new byte[cap];
            fixed (byte* pBuf = buf)
            {
                nuint actual = 0;
                st = _table->UiGetControlId((void*)control, pBuf, (nuint)cap, &actual);
                if (st == NmStatus.Ok)
                {
                    return Encoding.UTF8.GetString(buf, 0, checked((int)actual));
                }

                if (st != NmStatus.ErrBufferTooSmall || actual == 0)
                {
                    return null;
                }

                length = actual;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public ulong GetNativeUiVtable(nint control)
    {
        if (_table->UiGetVtable is null || control == nint.Zero)
        {
            return 0;
        }

        ulong vt = 0;
        return _table->UiGetVtable((void*)control, &vt) == NmStatus.Ok ? vt : 0;
    }

    /// <inheritdoc/>
    public uint GetNativeUiTag(nint control)
    {
        if (_table->UiGetControlTag is null || control == nint.Zero)
        {
            return 0;
        }

        ushort tag = 0;
        return _table->UiGetControlTag((void*)control, &tag) == NmStatus.Ok ? tag : 0u;
    }

    /// <inheritdoc/>
    public nint GetNativeUiParent(nint control)
    {
        if (_table->UiGetControlParent is null || control == nint.Zero)
        {
            return nint.Zero;
        }

        void* parent = null;
        return _table->UiGetControlParent((void*)control, &parent) == NmStatus.Ok ? (nint)parent : nint.Zero;
    }

    /// <inheritdoc/>
    public IReadOnlyList<nint> GetNativeUiChildren(nint control)
    {
        if (_table->UiGetChildCount is null || _table->UiGetChildAt is null || control == nint.Zero)
        {
            return [];
        }

        uint count = 0;
        if (_table->UiGetChildCount((void*)control, &count) != NmStatus.Ok || count == 0)
        {
            return [];
        }

        int capped = (int)Math.Min(count, 4096u);
        var result = new List<nint>(capped);
        for (uint i = 0; i < (uint)capped; i++)
        {
            void* child = null;
            if (_table->UiGetChildAt((void*)control, i, &child) == NmStatus.Ok && child is not null)
            {
                result.Add((nint)child);
            }
        }

        return result;
    }

    /// <inheritdoc/>
    public void SetNativeUiWidth(nint control, float width)
    {
        if (_table->UiSetWidth is not null && control != nint.Zero)
        {
            _table->UiSetWidth((void*)control, width);
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiHeight(nint control, float height)
    {
        if (_table->UiSetHeight is not null && control != nint.Zero)
        {
            _table->UiSetHeight((void*)control, height);
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiAnchor(nint control, byte xAnchor, float xOffset, byte yAnchor, float yOffset)
    {
        if (_table->UiSetAnchor is not null && control != nint.Zero)
        {
            _table->UiSetAnchor((void*)control, xAnchor, xOffset, yAnchor, yOffset);
        }
    }

    /// <inheritdoc/>
    public void SetNativeUiAutoWidth(nint control, bool enabled)
    {
        if (_table->UiSetAutoWidth is not null && control != nint.Zero)
        {
            _table->UiSetAutoWidth((void*)control, enabled ? 1 : 0);
        }
    }

    /// <inheritdoc/>
    public void UpdateNativeUiLayout(nint control)
    {
        if (_table->UiLayoutUpdate is not null && control != nint.Zero)
        {
            _table->UiLayoutUpdate((void*)control);
        }
    }

    /// <inheritdoc/>
    public nint CreateNativeUiCheckBoxChild(nint parentControl, string caption, bool initialChecked)
    {
        if (_table->UiCreateCheckBoxChild is null || parentControl == nint.Zero)
        {
            return nint.Zero;
        }

        byte[] utf8 = ToNullTerminatedUtf8(caption ?? string.Empty);
        fixed (byte* pCaption = utf8)
        {
            void* cb = null;
            if (_table->UiCreateCheckBoxChild((void*)parentControl, pCaption, &cb) != NmStatus.Ok || cb is null)
            {
                return nint.Zero;
            }

            if (initialChecked && _table->UiCheckboxSetChecked is not null)
            {
                _table->UiCheckboxSetChecked(cb, 1);
            }

            return (nint)cb;
        }
    }

    // Screen snapshot: ScreensService.Tick asks ~12 screen questions per frame; each native read walks
    // ~30 game pointers, so one read per tick is served to all of them. Game thread only.
    private bool _screensSnapshotActive;
    private bool _screensSnapshotRead;
    private bool _screensSnapshotOk;
    private NmScreensState _screensSnapshot;
    private NmScreensExtra _screensExtra;
    private static readonly delegate* unmanaged[Cdecl]<NmScreensState*, NmScreensExtra*, NmStatus> s_screensGetStateEx =
        (delegate* unmanaged[Cdecl]<NmScreensState*, NmScreensExtra*, NmStatus>)ResolveClientHostExport("nm_screens_get_state_ex");

    // Optional export keeps the ABI table and the original snapshot size compatible with older hosts and shims.
    internal delegate* unmanaged[Cdecl]<NmScreensState*, NmScreensExtra*, NmStatus> ScreensGetStateExExport { get; set; } = s_screensGetStateEx;

    private ScreensSnapshotScope? _screensSnapshotScope;

    /// <inheritdoc/>
    public IDisposable? BeginScreensSnapshot()
    {
        if (_screensSnapshotActive)
        {
            return null;
        }

        _screensSnapshotActive = true;
        _screensSnapshotRead = false;
        return _screensSnapshotScope ??= new ScreensSnapshotScope(this);
    }

    private sealed class ScreensSnapshotScope(NativeShimBridge owner) : IDisposable
    {
        public void Dispose()
        {
            owner._screensSnapshotActive = false;
            owner._screensSnapshotRead = false;
        }
    }

    private bool TryGetNativeScreensState(out NmScreensState state) => TryGetNativeScreensState(out state, out _);

    private bool TryGetNativeScreensState(out NmScreensState state, out NmScreensExtra extra)
    {
        if (_screensSnapshotActive && _screensSnapshotRead)
        {
            state = _screensSnapshot;
            extra = _screensExtra;
            return _screensSnapshotOk;
        }

        NmScreensState local = new() { StructSize = (uint)sizeof(NmScreensState) };
        NmScreensExtra additional = new() { StructSize = (uint)sizeof(NmScreensExtra) };
        bool ok = ScreensGetStateExExport is not null
            ? ScreensGetStateExExport(&local, &additional) == NmStatus.Ok
            : _table->ScreensGetState is not null && _table->ScreensGetState(&local) == NmStatus.Ok;
        state = ok ? local : default;
        extra = ok ? additional : default;

        if (_screensSnapshotActive)
        {
            _screensSnapshot = state;
            _screensExtra = extra;
            _screensSnapshotOk = ok;
            _screensSnapshotRead = true;
        }

        return ok;
    }

    /// <inheritdoc/>
    public PreGameScreen GetPreGameScreen()
    {
        if (!TryGetNativeScreensState(out NmScreensState state))
        {
            return PreGameScreen.Unknown;
        }

        return (NmPreGameScreen)state.Screen switch
        {
            NmPreGameScreen.Login => PreGameScreen.Login,
            NmPreGameScreen.SelectCharacter => PreGameScreen.SelectCharacter,
            NmPreGameScreen.CreateCharacter => PreGameScreen.CreateCharacter,
            NmPreGameScreen.LeagueOverlay => PreGameScreen.LeagueOverlay,
            NmPreGameScreen.InGame => PreGameScreen.InGame,
            _ => PreGameScreen.Unknown,
        };
    }

    /// <inheritdoc/>
    public nint GetInGameUiHandle() =>
        TryGetNativeScreensState(out NmScreensState state) ? (nint)state.HudRoot : nint.Zero;

    /// <inheritdoc/>
    public GamePanel GetActivePanels()
    {
        GamePanel result = GamePanel.None;
        if (TryGetNativeScreensState(out NmScreensState state))
        {
            result |= MapNmPanelFlags((NmPanelFlags)state.VisiblePanels);
        }

        if (_table->ScreensGetPanelHandles is not null)
        {
            NmScreensPanelsEx ex = default;
            ex.StructSize = (uint)sizeof(NmScreensPanelsEx);
            if (_table->ScreensGetPanelHandles(&ex) == NmStatus.Ok)
            {
                result |= MapNmPanelFlags((NmPanelFlags)ex.VisiblePanels);
            }
        }

        if (_table->ScreensGetP2Panels is not null)
        {
            NmScreensPanelsP2 p2 = default;
            p2.StructSize = (uint)sizeof(NmScreensPanelsP2);
            if (_table->ScreensGetP2Panels(&p2) == NmStatus.Ok)
            {
                var p2Flags = (NmPanelP2Flags)p2.VisibleP2Panels;
                if (p2Flags.HasFlag(NmPanelP2Flags.DeathScreen)) result |= GamePanel.DeathScreen;
                if (p2Flags.HasFlag(NmPanelP2Flags.CharacterPanel)) result |= GamePanel.CharacterSheet;
                if (p2Flags.HasFlag(NmPanelP2Flags.HideoutMapDevice)) result |= GamePanel.MapDevice;
                if (p2Flags.HasFlag(NmPanelP2Flags.MapReceptacle)) result |= GamePanel.MapReceptacle;
                if (p2Flags.HasFlag(NmPanelP2Flags.CraftingBench)) result |= GamePanel.CraftingBench;
                if (p2Flags.HasFlag(NmPanelP2Flags.DynamicCraftBench)) result |= GamePanel.DynamicCraftingBench;
                if (p2Flags.HasFlag(NmPanelP2Flags.TradeMarket)) result |= GamePanel.TradeMarket;
                if (p2Flags.HasFlag(NmPanelP2Flags.CurrencyExchange)) result |= GamePanel.CurrencyExchange;
            }
        }

        return result;
    }

    private static GamePanel MapNmPanelFlags(NmPanelFlags flags)
    {
        GamePanel result = GamePanel.None;
        if (flags.HasFlag(NmPanelFlags.Hud)) result |= GamePanel.Hud;
        if (flags.HasFlag(NmPanelFlags.Inventory)) result |= GamePanel.Inventory;
        if (flags.HasFlag(NmPanelFlags.Stash) || flags.HasFlag(NmPanelFlags.GuildStash) || flags.HasFlag(NmPanelFlags.TradeStash)) result |= GamePanel.Stash;
        if (flags.HasFlag(NmPanelFlags.GuildStash)) result |= GamePanel.GuildStash;
        if (flags.HasFlag(NmPanelFlags.TradeStash)) result |= GamePanel.TradeStash;
        if (flags.HasFlag(NmPanelFlags.MapStash)) result |= GamePanel.MapStash;
        if (flags.HasFlag(NmPanelFlags.BlightStash)) result |= GamePanel.BlightStash;
        if (flags.HasFlag(NmPanelFlags.PassiveTree)) result |= GamePanel.PassiveTree;
        if (flags.HasFlag(NmPanelFlags.AtlasTree)) result |= GamePanel.AtlasPassiveTree;
        if (flags.HasFlag(NmPanelFlags.VendorBuy) || flags.HasFlag(NmPanelFlags.VendorSell)) result |= GamePanel.Vendor;
        if (flags.HasFlag(NmPanelFlags.VendorBuy)) result |= GamePanel.VendorBuy;
        if (flags.HasFlag(NmPanelFlags.VendorSell)) result |= GamePanel.VendorSell;
        if (flags.HasFlag(NmPanelFlags.NpcDialogue)) result |= GamePanel.NpcDialogue;
        if (flags.HasFlag(NmPanelFlags.PlayerTrade)) result |= GamePanel.PlayerTrade;
        if (flags.HasFlag(NmPanelFlags.Cosmetics)) result |= GamePanel.Cosmetics;
        if (flags.HasFlag(NmPanelFlags.Minimap)) result |= GamePanel.Minimap;
        if (flags.HasFlag(NmPanelFlags.LeftSide)) result |= GamePanel.LeftSide;
        if (flags.HasFlag(NmPanelFlags.RightSide)) result |= GamePanel.RightSide;
        if (flags.HasFlag(NmPanelFlags.EscapeMenu)) result |= GamePanel.EscapeMenu;
        if (flags.HasFlag(NmPanelFlags.MercenaryEncounter)) result |= GamePanel.MercenaryEncounter;
        return result;
    }

    /// <inheritdoc/>
    public nint GetPanelControlHandle(GamePanel panel)
    {
        if (TryGetNativeScreensState(out NmScreensState state, out NmScreensExtra extra))
        {
            nint direct = panel switch
            {
                GamePanel.Hud => (nint)state.HudRoot,
                GamePanel.Inventory => (nint)state.InventoryPanel,
                GamePanel.Stash => (nint)state.StashPanel,
                GamePanel.MapStash => (nint)state.MapStashPage,
                GamePanel.BlightStash => (nint)state.BlightStashPage,
                GamePanel.PassiveTree => (nint)state.PassivePanel,
                GamePanel.Vendor => (nint)state.VendorPanel,
                GamePanel.MercenaryEncounter => (nint)extra.MercenaryEncounter,
                _ => nint.Zero,
            };
            if (direct != nint.Zero)
            {
                return direct;
            }
        }

        if (_table->ScreensGetPanelHandles is not null)
        {
            NmScreensPanelsEx ex = default;
            ex.StructSize = (uint)sizeof(NmScreensPanelsEx);
            if (_table->ScreensGetPanelHandles(&ex) == NmStatus.Ok)
            {
                nint extended = panel switch
                {
                    GamePanel.AtlasPassiveTree => (nint)ex.AtlasPassivePanel,
                    GamePanel.NpcDialogue => (nint)ex.NpcDialoguePanel,
                    GamePanel.PlayerTrade => (nint)ex.PlayerTradePanel,
                    GamePanel.VendorBuy => (nint)ex.VendorBuyPanel,
                    GamePanel.VendorSell => (nint)ex.VendorSellPanel,
                    GamePanel.Cosmetics => (nint)ex.CosmeticsPanel,
                    GamePanel.Minimap => (nint)ex.MinimapPanel,
                    GamePanel.LeftSide => (nint)ex.LeftSidePanel,
                    GamePanel.RightSide => (nint)ex.RightSidePanel,
                    GamePanel.GuildStash => (nint)ex.GuildStashPanel,
                    GamePanel.TradeStash => (nint)ex.TradeStashPanel,
                    GamePanel.EscapeMenu => (nint)ex.EscapeMenuPanel,
                    GamePanel.ChatBox => (nint)ex.ChatBoxPanel,
                    _ => nint.Zero,
                };
                if (extended != nint.Zero)
                {
                    return extended;
                }
            }
        }

        if (_table->ScreensGetP2Panels is not null)
        {
            NmScreensPanelsP2 p2 = default;
            p2.StructSize = (uint)sizeof(NmScreensPanelsP2);
            if (_table->ScreensGetP2Panels(&p2) == NmStatus.Ok)
            {
                return panel switch
                {
                    GamePanel.DeathScreen => (nint)p2.DeathScreen,
                    GamePanel.CharacterSheet => (nint)p2.CharacterPanel,
                    GamePanel.MapDevice => (nint)p2.HideoutMapDevice,
                    GamePanel.MapReceptacle => (nint)p2.MapReceptacle,
                    GamePanel.CraftingBench => (nint)p2.CraftingBench,
                    GamePanel.DynamicCraftingBench => (nint)p2.DynamicCraftBench,
                    GamePanel.TradeMarket => (nint)p2.TradeMarket,
                    GamePanel.CurrencyExchange => (nint)p2.CurrencyExchange,
                    _ => nint.Zero,
                };
            }
        }

        return nint.Zero;
    }

    /// <inheritdoc/>
    public nint GetSlotParentHandle(ScreenSlot slot)
    {
        if (!TryGetNativeScreensState(out NmScreensState state, out NmScreensExtra extra))
        {
            return nint.Zero;
        }

        var flags = (NmPanelFlags)state.VisiblePanels;
        return slot switch
        {
            ScreenSlot.InventoryToolbar => flags.HasFlag(NmPanelFlags.Inventory)
                ? (state.InventoryContent is not null ? (nint)state.InventoryContent : (nint)state.InventoryPanel)
                : nint.Zero,
            ScreenSlot.StashHeader or ScreenSlot.StashFooter =>
                (flags.HasFlag(NmPanelFlags.Stash) || flags.HasFlag(NmPanelFlags.GuildStash) || flags.HasFlag(NmPanelFlags.TradeStash))
                    ? (nint)state.StashPanel
                    : nint.Zero,
            ScreenSlot.MapTabBar => flags.HasFlag(NmPanelFlags.MapStash) ? (nint)state.MapStashPage : nint.Zero,
            ScreenSlot.BlightTabBar => flags.HasFlag(NmPanelFlags.BlightStash) ? (nint)state.BlightStashPage : nint.Zero,
            ScreenSlot.PassiveTreeHeader => flags.HasFlag(NmPanelFlags.PassiveTree)
                ? (state.PassiveTitleBar is not null ? (nint)state.PassiveTitleBar : (nint)state.PassivePanel)
                : nint.Zero,
            ScreenSlot.HudTopRight => (nint)state.HudRoot,
            ScreenSlot.MercenaryEncounterActions => flags.HasFlag(NmPanelFlags.MercenaryEncounter)
                ? (nint)extra.MercenaryEncounter : nint.Zero,
            ScreenSlot.CreateCharacterBar => (NmPreGameScreen)state.Screen == NmPreGameScreen.CreateCharacter
                ? (nint)state.CreateCharFrame
                : nint.Zero,
            _ => nint.Zero,
        };
    }

    /// <inheritdoc/>
    public nint GetCreateCharacterFrame() =>
        TryGetNativeScreensState(out NmScreensState state) ? (nint)state.CreateCharFrame : nint.Zero;

    /// <inheritdoc/>
    public bool IsLeagueCardLive(nint overlay, LeagueCardInfo card) =>
        TryGetNativeScreensState(out NmScreensState state) && (nint)state.LeagueOverlay == overlay &&
        state.LeagueCardsFlow is not null && GetNativeUiChildren((nint)state.LeagueCardsFlow).Contains(card.CardHandle) &&
        GetNativeUiChildren(card.CardHandle).Contains(card.ModeStackHandle);

    /// <inheritdoc/>
    public StashTabInfo? GetActiveStashTab()
    {
        if (!TryGetNativeScreensState(out NmScreensState state, out NmScreensExtra extra) || state.ActiveStashTabIndex < 0)
        {
            return null;
        }

        StashTabType type = Enum.IsDefined(typeof(StashTabType), (int)state.ActiveStashTabType)
            ? (StashTabType)(int)state.ActiveStashTabType
            : StashTabType.Unknown;
        int? mapTier = type == StashTabType.Map && state.ActiveMapTier >= 0 ? state.ActiveMapTier : null;
        StashMode mode = (StashMode)state.StashMode;
        return new StashTabInfo(
            Index: state.ActiveStashTabIndex,
            Id: state.ActiveStashTabId,
            Type: type,
            Name: state.GetActiveStashTabName(),
            MapTier: mapTier,
            IsGuild: mode == StashMode.Guild,
            IsRemoveOnly: (extra.ActiveStashTabFlags & 0x08u) != 0)
        {
            Flags = extra.ActiveStashTabFlags,
            Mode = mode,
        };
    }

    /// <inheritdoc/>
    public bool IsMinimapVisible() =>
        TryGetNativeScreensState(out NmScreensState state) && ((NmPanelFlags)state.VisiblePanels).HasFlag(NmPanelFlags.Minimap);

    /// <inheritdoc/>
    public bool IsRightSidePanelOpen() =>
        TryGetNativeScreensState(out NmScreensState state) && ((NmPanelFlags)state.VisiblePanels).HasFlag(NmPanelFlags.RightSide);

    /// <inheritdoc/>
    public IDisposable RegisterLeagueOverlayFilledCallback(Action<nint, IReadOnlyList<LeagueCardInfo>> onFilled)
    {
        ArgumentNullException.ThrowIfNull(onFilled);
        lock (_phase1Gate)
        {
            _leagueFillCallbacks.Add(onFilled);
            if (!_screensNativeHooked && _table->ScreensSetCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->ScreensSetCallback(&OnNativeScreenEvent, ud) == NmStatus.Ok)
                {
                    _screensNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _leagueFillCallbacks.Remove(onFilled);
                if (_leagueFillCallbacks.Count == 0 && _screensNativeHooked && _table->ScreensSetCallback is not null)
                {
                    _table->ScreensSetCallback(null, null);
                    _screensNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public bool IsTextInputFocused()
    {
        if (_table->InputIsTextFocused is null)
        {
            return false;
        }

        int focused = 0;
        return _table->InputIsTextFocused(&focused) == NmStatus.Ok && focused != 0;
    }

    /// <inheritdoc/>
    public IDisposable RegisterKeyCallback(Func<KeyEventArgs, bool> onKey)
    {
        ArgumentNullException.ThrowIfNull(onKey);
        lock (_phase1Gate)
        {
            _keyCallbacks.Add(onKey);
            EnsureInputCallbackHookedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _keyCallbacks.Remove(onKey);
                ReleaseInputCallbackIfUnusedLocked();
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterMouseCallback(Func<MouseEventArgs, bool> onMouse)
    {
        ArgumentNullException.ThrowIfNull(onMouse);
        lock (_phase1Gate)
        {
            _mouseCallbacks.Add(onMouse);
            EnsureInputCallbackHookedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _mouseCallbacks.Remove(onMouse);
                ReleaseInputCallbackIfUnusedLocked();
            }
        });
    }

    private bool TryGetNativeHoverState(out NmHoverState state)
    {
        state = default;
        if (_table->HoverGetState is null)
        {
            return false;
        }

        NmHoverState local = default;
        local.StructSize = (uint)sizeof(NmHoverState);
        if (_table->HoverGetState(&local) != NmStatus.Ok)
        {
            return false;
        }

        state = local;
        return true;
    }

    /// <inheritdoc/>
    public nint GetHoveredControlHandle() =>
        TryGetNativeHoverState(out NmHoverState state) ? (nint)state.HoveredControl : nint.Zero;

    /// <inheritdoc/>
    public (nint Control, HoveredItemInfo? Item, CursorItemInfo? Cursor) GetHoverSnapshot() =>
        TryGetNativeHoverState(out NmHoverState state)
            ? ((nint)state.HoveredControl, HoveredItemFrom(in state), CursorItemFrom(in state))
            : (nint.Zero, null, null);

    /// <inheritdoc/>
    public HoveredItemInfo? GetHoveredItem() =>
        TryGetNativeHoverState(out NmHoverState state) ? HoveredItemFrom(in state) : null;

    private static HoveredItemInfo? HoveredItemFrom(in NmHoverState state)
    {
        if (state.HoveredItem.Present == 0)
        {
            return null;
        }

        NmItemSnapshot snap = state.HoveredItem;
        return new HoveredItemInfo(
            EntityHandle: (nint)snap.ItemEntity,
            ControlHandle: (nint)snap.ItemView,
            ItemId: snap.ItemId,
            InventoryId: snap.InventoryId,
            GridX: snap.GridX,
            GridY: snap.GridY,
            Width: snap.GridW,
            Height: snap.GridH,
            MetadataPath: snap.GetMetadataPath(),
            BaseName: snap.GetBaseName(),
            StackSize: snap.StackSize > 0 ? snap.StackSize : 1u,
            MaxStackSize: snap.MaxStackSize > 0 ? snap.MaxStackSize : 1u,
            Rarity: MapItemRarity(snap.Rarity),
            IsIdentified: snap.Identified != 0,
            IsCorrupted: snap.Corrupted != 0,
            ItemLevel: snap.ItemLevel,
            ItemClassId: snap.ItemClassId);
    }

    /// <inheritdoc/>
    public CursorItemInfo? GetCursorItem() =>
        TryGetNativeHoverState(out NmHoverState state) ? CursorItemFrom(in state) : null;

    private static CursorItemInfo? CursorItemFrom(in NmHoverState state)
    {
        CursorMode mode = (NmCursorMode)state.CursorMode switch
        {
            NmCursorMode.Holding => CursorMode.HoldingItem,
            NmCursorMode.UseMode => CursorMode.UsingItem,
            _ => CursorMode.Empty,
        };
        if (mode == CursorMode.Empty && state.CursorItem.Present == 0)
        {
            return null;
        }

        NmItemSnapshot snap = state.CursorItem;
        uint sourceInvId = mode == CursorMode.UsingItem && state.UseSourceInvId != 0 ? state.UseSourceInvId : snap.InventoryId;
        int sourceX = mode == CursorMode.UsingItem ? state.UseCellX : snap.GridX;
        int sourceY = mode == CursorMode.UsingItem ? state.UseCellY : snap.GridY;
        return new CursorItemInfo(
            Mode: mode == CursorMode.Empty ? CursorMode.HoldingItem : mode,
            EntityHandle: (nint)snap.ItemEntity,
            ItemId: snap.ItemId,
            SourceInventoryId: sourceInvId,
            SourceGridX: sourceX,
            SourceGridY: sourceY,
            Width: snap.GridW,
            Height: snap.GridH,
            MetadataPath: snap.GetMetadataPath(),
            BaseName: snap.GetBaseName(),
            StackSize: snap.StackSize > 0 ? snap.StackSize : 1u,
            MaxStackSize: snap.MaxStackSize > 0 ? snap.MaxStackSize : 1u,
            Rarity: MapItemRarity(snap.Rarity),
            IsIdentified: snap.Identified != 0,
            IsCorrupted: snap.Corrupted != 0);
    }

    /// <inheritdoc/>
    public IDisposable RegisterCharacterCreatingCallback(Func<string, string, string, string?> onCreating)
    {
        ArgumentNullException.ThrowIfNull(onCreating);
        lock (_phase1Gate)
        {
            _charCreatingCallbacks.Add(onCreating);
            EnsurePreGameCallbacksHookedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _charCreatingCallbacks.Remove(onCreating);
                ReleasePreGameCallbacksIfUnusedLocked();
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterCharacterCreatedCallback(Action<string, string, ushort> onCreated)
    {
        ArgumentNullException.ThrowIfNull(onCreated);
        lock (_phase1Gate)
        {
            _charCreatedCallbacks.Add(onCreated);
            EnsurePreGameCallbacksHookedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _charCreatedCallbacks.Remove(onCreated);
                ReleasePreGameCallbacksIfUnusedLocked();
            }
        });
    }

    private void* EnsureSelfCallbackUserDataLocked()
    {
        if (!_selfCallbackHandle.IsAllocated)
        {
            _selfCallbackHandle = GCHandle.Alloc(this);
        }

        return (void*)GCHandle.ToIntPtr(_selfCallbackHandle);
    }

    private void EnsureInputCallbackHookedLocked()
    {
        if (!_inputNativeHooked && _table->InputSetCallback is not null)
        {
            void* ud = EnsureSelfCallbackUserDataLocked();
            if (_table->InputSetCallback(&OnNativeInput, ud) == NmStatus.Ok)
            {
                _inputNativeHooked = true;
            }
        }
    }

    private void ReleaseInputCallbackIfUnusedLocked()
    {
        if (_keyCallbacks.Count == 0 && _mouseCallbacks.Count == 0 && _inputNativeHooked && _table->InputSetCallback is not null)
        {
            _table->InputSetCallback(null, null);
            _inputNativeHooked = false;
        }
    }

    private void EnsurePreGameCallbacksHookedLocked()
    {
        if (!_preGameNativeHooked && _table->PreGameSetCallbacks is not null)
        {
            void* ud = EnsureSelfCallbackUserDataLocked();
            if (_table->PreGameSetCallbacks(&OnNativePreGameCreating, &OnNativePreGameCreated, ud) == NmStatus.Ok)
            {
                _preGameNativeHooked = true;
            }
        }
    }

    private void ReleasePreGameCallbacksIfUnusedLocked()
    {
        if (_charCreatingCallbacks.Count == 0 && _charCreatedCallbacks.Count == 0 && _preGameNativeHooked && _table->PreGameSetCallbacks is not null)
        {
            _table->PreGameSetCallbacks(null, null, null);
            _preGameNativeHooked = false;
        }
    }

    private static ItemRarity MapItemRarity(uint raw) => raw switch
    {
        0u => ItemRarity.Normal,
        1u => ItemRarity.Magic,
        2u => ItemRarity.Rare,
        3u => ItemRarity.Unique,
        _ => ItemRarity.Unknown,
    };

    private List<LeagueCardInfo> CollectActiveLeagueCards(nint overlayHandle)
    {
        var cards = new List<LeagueCardInfo>();
        if (!TryGetNativeScreensState(out NmScreensState state) || state.LeagueCardsFlow is null)
        {
            return cards;
        }

        nint flowHandle = (nint)state.LeagueCardsFlow;
        IReadOnlyList<nint> flowChildren = GetNativeUiChildren(flowHandle);
        ResolveSymbol("ui.vtable_stack_layout", out _, out nint stackLayoutVt);
        ulong stackLayoutVtU64 = unchecked((ulong)stackLayoutVt);

        int cardIndex = 0;
        foreach (nint child in flowChildren)
        {
            if (GetNativeUiTag(child) != NativeShimConstants.TagLeagueCard)
            {
                continue;
            }

            IReadOnlyList<nint> cardChildren = GetNativeUiChildren(child);
            nint modeStack = nint.Zero;
            float descBottomY = 580f;
            float modeStackY = 628f;
            int stockCount = 0;
            float maxStockW = 0f;

            // Rects are in screen space; the card's layout is in its own.
            float cardY = TryGetNativeUiRect(child, out UiRect cardRect) ? cardRect.Y : 0f;

            if (cardChildren.Count >= 4 && TryGetNativeUiRect(cardChildren[3], out UiRect descRect))
            {
                descBottomY = descRect.Y - cardY + descRect.Height;
            }

            foreach (nint cardChild in cardChildren)
            {
                if (stackLayoutVtU64 != 0 && GetNativeUiVtable(cardChild) == stackLayoutVtU64)
                {
                    modeStack = cardChild;
                    break;
                }
            }

            if (modeStack == nint.Zero && cardChildren.Count >= 5)
            {
                modeStack = cardChildren[4];
            }

            if (modeStack != nint.Zero)
            {
                if (TryGetNativeUiRect(modeStack, out UiRect stackRect) && stackRect.Y > cardY)
                {
                    modeStackY = stackRect.Y - cardY;
                }

                IReadOnlyList<nint> stockCheckBoxes = GetNativeUiChildren(modeStack);
                stockCount = stockCheckBoxes.Count;
                foreach (nint cb in stockCheckBoxes)
                {
                    if (TryGetNativeUiRect(cb, out UiRect cbRect) && cbRect.Width > maxStockW)
                    {
                        maxStockW = cbRect.Width;
                    }
                }
            }

            string leagueId = GetNativeUiId(child) is { Length: > 0 } id ? id : $"league_{cardIndex}";
            cards.Add(new LeagueCardInfo(
                CardIndex: cardIndex,
                LeagueId: leagueId,
                CardHandle: child,
                ModeStackHandle: modeStack,
                StockCheckboxCount: stockCount,
                DescBottomY: descBottomY,
                ModeStackY: modeStackY,
                MaxStockCheckboxWidth: maxStockW > 0f ? maxStockW : 220f));
            cardIndex++;
        }

        return cards;
    }

    private IDisposable SubscribeNativeUiEvent(
        CallbackKind kind,
        nint control,
        Action callback,
        delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, void*, void>, void*, ulong*, NmStatus> subscribeFn)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (Volatile.Read(ref _disposed) || subscribeFn is null || control == nint.Zero)
        {
            return NoopDisposable.Instance;
        }

        UiEventSlot slot;
        bool needNativeSubscribe = false;
        while (true)
        {
            slot = _uiEventSlots.GetOrAdd((kind, control), k => new UiEventSlot(this, k.Kind));
            lock (slot)
            {
                if (Volatile.Read(ref _disposed))
                {
                    slot.CleanedUp = true;
                    slot.Handlers.Clear();
                    slot.Snapshot = [];
                    _uiEventSlots.TryRemove(KeyValuePair.Create((kind, control), slot));
                    Monitor.PulseAll(slot);
                    return NoopDisposable.Instance;
                }

                while (slot.NativeSubscribing && !slot.CleanedUp && !Volatile.Read(ref _disposed))
                {
                    Monitor.Wait(slot);
                }

                if (Volatile.Read(ref _disposed))
                {
                    slot.CleanedUp = true;
                    slot.Handlers.Clear();
                    slot.Snapshot = [];
                    _uiEventSlots.TryRemove(KeyValuePair.Create((kind, control), slot));
                    Monitor.PulseAll(slot);
                    return NoopDisposable.Instance;
                }

                if (slot.CleanedUp)
                {
                    continue;
                }

                slot.Handlers.Add(callback);
                slot.Snapshot = [.. slot.Handlers];
                if (!slot.NativeSubscribed)
                {
                    slot.NativeSubscribing = true;
                    needNativeSubscribe = true;
                }
            }

            break;
        }

        if (needNativeSubscribe)
        {
            if (Volatile.Read(ref _disposed))
            {
                lock (slot)
                {
                    slot.NativeSubscribing = false;
                    slot.CleanedUp = true;
                    slot.Handlers.Remove(callback);
                    slot.Snapshot = slot.Handlers.Count > 0 ? [.. slot.Handlers] : [];
                    _uiEventSlots.TryRemove(KeyValuePair.Create((kind, control), slot));
                    Monitor.PulseAll(slot);
                }

                return NoopDisposable.Instance;
            }

            GCHandle handle = GCHandle.Alloc(slot);
            ulong token = 0;
            NmStatus st = NmStatus.ErrNotInitialized;
            bool completed = false;
            bool cleanupOrphan = false;
            try
            {
                st = subscribeFn((void*)control, &OnNativeUiEvent, (void*)GCHandle.ToIntPtr(handle), &token);
                completed = true;
            }
            finally
            {
                lock (slot)
                {
                    slot.NativeSubscribing = false;
                    if (!completed || st != NmStatus.Ok)
                    {
                        slot.Handlers.Remove(callback);
                        slot.Snapshot = slot.Handlers.Count > 0 ? [.. slot.Handlers] : [];
                        if (slot.Handlers.Count == 0)
                        {
                            slot.CleanedUp = true;
                            _uiEventSlots.TryRemove(KeyValuePair.Create((kind, control), slot));
                        }
                    }
                    else if (slot.CleanedUp || slot.Handlers.Count == 0 || Volatile.Read(ref _disposed))
                    {
                        cleanupOrphan = true;
                        slot.CleanedUp = true;
                        slot.Handlers.Clear();
                        slot.Snapshot = [];
                        _uiEventSlots.TryRemove(KeyValuePair.Create((kind, control), slot));
                    }
                    else
                    {
                        slot.NativeSubscribed = true;
                        slot.ActiveToken = token;
                        _pinnedCallbacks[(kind, token)] = handle;
                    }

                    Monitor.PulseAll(slot);
                }

                if (!completed)
                {
                    handle.Free();
                }
            }

            if (st != NmStatus.Ok)
            {
                handle.Free();
                return NoopDisposable.Instance;
            }

            if (cleanupOrphan)
            {
                if (_table->UiUnsubscribe is not null)
                {
                    _table->UiUnsubscribe(token);
                }

                handle.Free();
                return NoopDisposable.Instance;
            }
        }

        int unsubscribed = 0;
        return new ActionDisposable(() =>
        {
            if (Interlocked.Exchange(ref unsubscribed, 1) != 0)
            {
                return;
            }

            ulong tokenToUnsubscribe = 0;
            lock (slot)
            {
                slot.Handlers.Remove(callback);
                slot.Snapshot = slot.Handlers.Count > 0 ? [.. slot.Handlers] : [];
                if (slot.Handlers.Count == 0 && slot.ActiveToken != 0)
                {
                    tokenToUnsubscribe = slot.ActiveToken;
                    slot.ActiveToken = 0;
                    slot.NativeSubscribed = false;
                }
            }

            if (tokenToUnsubscribe != 0)
            {
                if (_table->UiUnsubscribe is not null)
                {
                    _table->UiUnsubscribe(tokenToUnsubscribe);
                }

                if (_pinnedCallbacks.TryRemove((kind, tokenToUnsubscribe), out GCHandle h) && h.IsAllocated)
                {
                    h.Free();
                }
            }
        });
    }

    private void CleanupUiSlotsForControl(nint control)
    {
        foreach (CallbackKind kind in new[]
        {
            CallbackKind.UiClick,
            CallbackKind.TextBoxChanged,
            CallbackKind.TextBoxSubmitted,
            CallbackKind.CheckBoxChanged,
        })
        {
            if (_uiEventSlots.TryRemove((kind, control), out UiEventSlot? slot))
            {
                ulong tokenToUnsubscribe = 0;
                lock (slot)
                {
                    slot.CleanedUp = true;
                    slot.Handlers.Clear();
                    slot.Snapshot = [];
                    if (slot.ActiveToken != 0)
                    {
                        tokenToUnsubscribe = slot.ActiveToken;
                        slot.ActiveToken = 0;
                        slot.NativeSubscribed = false;
                    }

                    Monitor.PulseAll(slot);
                }

                if (tokenToUnsubscribe != 0)
                {
                    if (_table->UiUnsubscribe is not null)
                    {
                        _table->UiUnsubscribe(tokenToUnsubscribe);
                    }

                    if (_pinnedCallbacks.TryRemove((kind, tokenToUnsubscribe), out GCHandle h) && h.IsAllocated)
                    {
                        h.Free();
                    }
                }
            }
        }
    }

    /// <inheritdoc/>
    public string? GetClipboardText()
    {
        if (_table->ClipboardGetText is null)
        {
            return null;
        }

        nuint length = 0;
        NmStatus st = _table->ClipboardGetText(null, 0, &length);
        if (st != NmStatus.Ok)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int cap = checked((int)length + 1);
            byte[] buf = new byte[cap];
            fixed (byte* pBuf = buf)
            {
                nuint actual = 0;
                st = _table->ClipboardGetText(pBuf, (nuint)cap, &actual);
                if (st == NmStatus.Ok)
                {
                    return Encoding.UTF8.GetString(buf, 0, checked((int)actual));
                }

                if (st != NmStatus.ErrBufferTooSmall || actual == 0)
                {
                    return null;
                }

                length = actual;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public void SetClipboardText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_table->ClipboardSetText is null)
        {
            return;
        }

        byte[] utf8 = ToNullTerminatedUtf8(text);
        fixed (byte* pText = utf8)
        {
            NmStatus status = _table->ClipboardSetText(pText);
            EnsureOk(status, "ClipboardSetText");
        }
    }

    /// <inheritdoc/>
    public int ReadStat(string statKey, int defaultValue) =>
        _localStats.TryGetValue(statKey, out int val) ? val : defaultValue;

    /// <inheritdoc/>
    public void WriteLocalStat(string statKey, int value) => _localStats[statKey] = value;

    /// <inheritdoc/>
    public void RemoveLocalStat(string statKey) => _localStats.TryRemove(statKey, out _);

    /// <inheritdoc/>
    public IReadOnlyCollection<WorldObjectInfo> GetWorldObjects() => _clientObjects.Values.ToArray();

    /// <inheritdoc/>
    public uint SpawnClientObject(string metadataPath, float x, float y, float z)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
        if (_table->WorldCreateClientObject is not null)
        {
            byte[] utf8 = ToNullTerminatedUtf8(metadataPath);
            ulong nativeHandle = 0;
            fixed (byte* pMeta = utf8)
            {
                NmStatus status = _table->WorldCreateClientObject(pMeta, x, y, z, &nativeHandle);
                EnsureObjectTypeCallOk(status, $"WorldCreateClientObject({metadataPath})", metadataPath, nameof(metadataPath));
            }

            uint nativeId = unchecked((uint)nativeHandle);
            if (nativeId == 0 || _nativeClientObjectHandles.ContainsKey(nativeId))
            {
                nativeId = Interlocked.Increment(ref _nextClientObjectId);
            }

            _nativeClientObjectHandles[nativeId] = nativeHandle;
            _clientObjects[nativeId] = new WorldObjectInfo(nativeId, metadataPath, x, y, z, true, new Dictionary<string, string>());
            return nativeId;
        }

        uint id = Interlocked.Increment(ref _nextClientObjectId);
        _clientObjects[id] = new WorldObjectInfo(id, metadataPath, x, y, z, true, new Dictionary<string, string>());
        return id;
    }

    /// <inheritdoc/>
    public uint SpawnClientObject(string metadataPath, float x, float y, float z, float rotationRadians, float scale)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
        if (_table->WorldCreateClientObjectEx is not null)
        {
            byte[] utf8 = ToNullTerminatedUtf8(metadataPath);
            ulong nativeHandle = 0;
            fixed (byte* pMeta = utf8)
            {
                NmStatus status = _table->WorldCreateClientObjectEx(pMeta, x, y, z, rotationRadians, scale, &nativeHandle);
                EnsureObjectTypeCallOk(status, $"WorldCreateClientObjectEx({metadataPath})", metadataPath, nameof(metadataPath));
            }

            uint nativeId = unchecked((uint)nativeHandle);
            if (nativeId == 0 || _nativeClientObjectHandles.ContainsKey(nativeId))
            {
                nativeId = Interlocked.Increment(ref _nextClientObjectId);
            }

            _nativeClientObjectHandles[nativeId] = nativeHandle;
            _clientObjects[nativeId] = new WorldObjectInfo(
                nativeId,
                metadataPath,
                x,
                y,
                z,
                true,
                new Dictionary<string, string>
                {
                    ["rotationRadians"] = rotationRadians.ToString(CultureInfo.InvariantCulture),
                    ["scale"] = scale.ToString(CultureInfo.InvariantCulture),
                });
            return nativeId;
        }

        return SpawnClientObject(metadataPath, x, y, z);
    }

    /// <inheritdoc/>
    public bool RemoveClientObject(uint objectId)
    {
        if (_nativeClientObjectHandles.TryRemove(objectId, out ulong nativeHandle) && _table->WorldRemoveClientObject is not null)
        {
            _clientObjects.TryRemove(objectId, out _);
            return _table->WorldRemoveClientObject(nativeHandle) == NmStatus.Ok;
        }

        return _clientObjects.TryRemove(objectId, out _);
    }

    /// <summary>
    /// Plays an effect on <paramref name="targetObjectId"/> using an extensionless <c>.ot</c> metadata path
    /// (optional <c>.ot</c> suffix), an <c>.ao</c> asset path, or a bare GEAL entity function name. Other asset paths
    /// (e.g. <c>.epk</c>) fail cleanly with <see cref="ArgumentException"/>; missing paths or target entities
    /// fail cleanly with <see cref="FileNotFoundException"/>.
    /// </summary>
    public void PlayEffect(uint targetObjectId, string effectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectPath);
        if (_table->WorldPlayEffect is null)
        {
            return;
        }

        byte[] utf8 = ToNullTerminatedUtf8(effectPath);
        fixed (byte* pEffect = utf8)
        {
            NmStatus status = _table->WorldPlayEffect(targetObjectId, pEffect);
            EnsureObjectTypeCallOk(status, $"WorldPlayEffect({targetObjectId}, {effectPath})", effectPath, nameof(effectPath));
        }
    }

    private Action<uint, uint, string>? _instanceShaderDiagCallback;
    private bool _shaderDiagHooked;
    private bool _shaderDiagDrainTimedOut;
    private bool _primaryTeardownComplete;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeShaderDiagCallback(
        uint categoryHash, uint level, byte* messageUtf8, void* userData)
    {
        if (userData is null || messageUtf8 is null)
        {
            return;
        }

        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge ||
                Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            Action<uint, uint, string>? cb = Volatile.Read(ref bridge._instanceShaderDiagCallback);
            if (cb is null)
            {
                return;
            }

            string msg = Marshal.PtrToStringUTF8((nint)messageUtf8) ?? string.Empty;
            cb(categoryHash, level, msg);
        }
        catch { }
    }

    /// <inheritdoc/>
    public EffectHandle PlayEffect(string effectPath, EffectPlacement placement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectPath);
        if (Volatile.Read(ref _disposed) || _table->WorldPlayEffectEx is null)
        {
            return EffectHandle.Invalid;
        }

        byte[] pathUtf8 = ToNullTerminatedUtf8(effectPath);
        byte[]? boneUtf8 = string.IsNullOrWhiteSpace(placement.BoneName)
            ? null
            : ToNullTerminatedUtf8(placement.BoneName);
        fixed (byte* pPath = pathUtf8)
        fixed (byte* pBone = boneUtf8)
        {
            bool atWorld = placement.WorldPosition.HasValue;
            WorldPosition3D pos = atWorld ? placement.WorldPosition!.Value : placement.Offset;
            NmEffectPlacement nativePlacement = new()
            {
                StructSize = (uint)sizeof(NmEffectPlacement),
                Kind = (uint)(atWorld
                    ? NmEffectPlacementKind.AtWorldPoint
                    : NmEffectPlacementKind.AtEntity),
                EntityId = placement.EntityId ?? 0u,
                X = pos.X,
                Y = pos.Y,
                Z = pos.Z,
                RotationRad = placement.RotationRadians,
                Scale = placement.Scale,
                BoneNameUtf8 = pBone,
            };
            ulong handle = 0;
            NmStatus status = _table->WorldPlayEffectEx(pPath, &nativePlacement, &handle);
            return status == NmStatus.Ok ? new EffectHandle(handle) : EffectHandle.Invalid;
        }
    }

    /// <inheritdoc/>
    public bool SetEffectTransform(
        EffectHandle effect, WorldPosition3D position, float rotationRadians, float scale = 1f)
    {
        if (Volatile.Read(ref _disposed) || !effect.IsValid ||
            _table->WorldEffectSetTransform is null)
        {
            return false;
        }

        NmStatus st = _table->WorldEffectSetTransform(
            effect.Value, position.X, position.Y, position.Z, rotationRadians, scale);
        return st == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public bool SetEffectParameter(
        EffectHandle effect, string name, float x, float y = 0f, float z = 0f, float w = 0f)
    {
        if (Volatile.Read(ref _disposed) || !effect.IsValid ||
            string.IsNullOrWhiteSpace(name) || _table->WorldEffectSetParam is null)
        {
            return false;
        }

        byte[] nameUtf8 = ToNullTerminatedUtf8(name);
        fixed (byte* pName = nameUtf8)
        {
            return _table->WorldEffectSetParam(effect.Value, pName, x, y, z, w) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public void StopEffect(EffectHandle effect, bool letParticlesFinish = true)
    {
        if (Volatile.Read(ref _disposed) || !effect.IsValid || _table->WorldEffectStop is null)
        {
            return;
        }

        _ = _table->WorldEffectStop(effect.Value, letParticlesFinish ? (byte)1 : (byte)0);
    }

    /// <inheritdoc/>
    public bool PreloadEffect(string effectPath)
    {
        if (Volatile.Read(ref _disposed) || string.IsNullOrWhiteSpace(effectPath) ||
            _table->WorldPreloadEffect is null)
        {
            return false;
        }

        byte[] pathUtf8 = ToNullTerminatedUtf8(effectPath);
        fixed (byte* pPath = pathUtf8)
        {
            return _table->WorldPreloadEffect(pPath) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public void SetShaderDiagCallback(Action<uint, uint, string>? callback)
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        lock (_phase1Gate)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            if (callback is not null)
            {
                if (_shaderDiagHooked)
                {
                    Volatile.Write(ref _instanceShaderDiagCallback, callback);
                }
                else if (_table->SetShaderDiagCallback is not null)
                {
                    void* ud = EnsureSelfCallbackUserDataLocked();
                    if (_table->SetShaderDiagCallback(&OnNativeShaderDiagCallback, ud) == NmStatus.Ok)
                    {
                        _shaderDiagHooked = true;
                        Volatile.Write(ref _instanceShaderDiagCallback, callback);
                    }
                }
            }
            else
            {
                Volatile.Write(ref _instanceShaderDiagCallback, null);
                if ((_shaderDiagHooked || _shaderDiagDrainTimedOut) && _table->SetShaderDiagCallback is not null)
                {
                    _shaderDiagHooked = false;
                    if (_table->SetShaderDiagCallback(null, null) == NmStatus.Ok)
                    {
                        Volatile.Write(ref _shaderDiagDrainTimedOut, false);
                    }
                    else
                    {
                        Volatile.Write(ref _shaderDiagDrainTimedOut, true);
                    }
                }
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetBoneWorldPosition(uint entityId, string boneName, out WorldPosition3D position)
    {
        position = default;
        if (Volatile.Read(ref _disposed) || string.IsNullOrWhiteSpace(boneName) ||
            _table->WorldGetBoneWorldPosition is null)
        {
            return false;
        }

        byte[] boneUtf8 = ToNullTerminatedUtf8(boneName);
        float x = 0f, y = 0f, z = 0f;
        fixed (byte* pBone = boneUtf8)
        {
            if (_table->WorldGetBoneWorldPosition(entityId, pBone, &x, &y, &z) != NmStatus.Ok)
            {
                return false;
            }
        }

        position = new WorldPosition3D(x, y, z);
        return true;
    }

    /// <inheritdoc/>
    public void SetExtendedU32StacksEnabled(bool enabled)
    {
        if (_table->StackSetU32WireEnabled is null)
        {
            return;
        }

        NmStatus status = _table->StackSetU32WireEnabled(enabled ? 1 : 0);
        if (status != NmStatus.Ok) EnsureOk(status, $"StackSetU32WireEnabled({enabled})");
    }

    /// <inheritdoc/>
    public void SetFormatMillionsEnabled(bool enabled)
    {
        if (_table->StackSetFormatMillionsEnabled is null)
        {
            return;
        }

        NmStatus status = _table->StackSetFormatMillionsEnabled(enabled ? 1 : 0);
        if (status != NmStatus.Ok) EnsureOk(status, $"StackSetFormatMillionsEnabled({enabled})");
    }

    /// <inheritdoc/>
    public bool SetEntityStackOverride(uint entityId, uint stackSize)
    {
        if (_table->StackSetEntityOverride is null)
        {
            return false;
        }

        return _table->StackSetEntityOverride(entityId, stackSize) == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public void SetCompactSocketsEnabled(bool enabled)
    {
        if (_table->UiSetCompactSocketsEnabled is null)
        {
            return;
        }

        NmStatus status = _table->UiSetCompactSocketsEnabled(enabled ? 1 : 0);
        if (status != NmStatus.Ok) EnsureOk(status, $"UiSetCompactSocketsEnabled({enabled})");
    }

    // --- Phase 2 (ABI 0.4.0, Slots 89..106) ---

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetLocalPlayerEntity()
    {
        if (_table->WorldGetLocalPlayer is null)
        {
            return null;
        }

        NmWorldEntitySnapshot snap = default;
        snap.StructSize = (uint)sizeof(NmWorldEntitySnapshot);
        if (_table->WorldGetLocalPlayer(&snap) != NmStatus.Ok || snap.EntityId == 0)
        {
            return null;
        }

        return MapWorldEntitySnapshot(in snap);
    }

    /// <inheritdoc/>
    public IReadOnlyList<WorldEntitySnapshot> GetWorldEntities(WorldEntityQuery? query = null)
    {
        if (_table->WorldListEntities is null)
        {
            return [];
        }

        NmWorldEntityQuery nativeQuery = default;
        NmWorldEntityQuery* queryPtr = null;
        if (query is not null)
        {
            nativeQuery = BuildNativeWorldQuery(query);
            queryPtr = &nativeQuery;
        }

        int capacity = query?.MaxResults is int maxReq and > 0
            ? Math.Min(maxReq, 65536)
            : 256;

        NmWorldEntitySnapshot[] buffer = new NmWorldEntitySnapshot[capacity];
        uint count = 0;
        uint total = 0;
        NmStatus status;
        fixed (NmWorldEntitySnapshot* pBuf = buffer)
        {
            status = _table->WorldListEntities(queryPtr, pBuf, (uint)buffer.Length, &count, &total);
        }

        if ((status == NmStatus.ErrBufferTooSmall || (status == NmStatus.Ok && total > count && total > (uint)buffer.Length)) &&
            total > 0 &&
            (query?.MaxResults is null || count < (uint)Math.Min(query.MaxResults.Value, 65536)))
        {
            int grownCap = (int)Math.Min(total, (uint)(query?.MaxResults is int mr and > 0 ? Math.Min(mr, 65536) : 65536));
            if (grownCap > buffer.Length)
            {
                buffer = new NmWorldEntitySnapshot[grownCap];
                count = 0;
                fixed (NmWorldEntitySnapshot* pBuf = buffer)
                {
                    status = _table->WorldListEntities(queryPtr, pBuf, (uint)buffer.Length, &count, &total);
                }
            }
        }

        if (status != NmStatus.Ok || count == 0)
        {
            return [];
        }

        int finalCount = (int)Math.Min(count, (uint)buffer.Length);
        var list = new List<WorldEntitySnapshot>(finalCount);
        for (int i = 0; i < finalCount; i++)
        {
            list.Add(MapWorldEntitySnapshot(in buffer[i]));
        }

        return list;
    }

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetWorldEntity(uint entityId)
    {
        if (_table->WorldGetEntity is null)
        {
            return null;
        }

        NmWorldEntitySnapshot snap = default;
        snap.StructSize = (uint)sizeof(NmWorldEntitySnapshot);
        if (_table->WorldGetEntity(entityId, &snap) != NmStatus.Ok || snap.EntityId == 0)
        {
            return null;
        }

        return MapWorldEntitySnapshot(in snap);
    }

    /// <inheritdoc/>
    public uint GetPlayerAllocationKey(uint entityId = 0)
    {
        if (_table->WorldGetPlayerAllocationKey is null)
        {
            return 0u;
        }

        uint key = 0;
        return _table->WorldGetPlayerAllocationKey(entityId, &key) == NmStatus.Ok ? key : 0u;
    }

    /// <inheritdoc/>
    public WorldItemAllocationInfo? GetWorldItemAllocation(uint entityId)
    {
        if (_table->WorldGetWorldItemAllocation is null || entityId == 0)
        {
            return null;
        }

        NmWorldItemAllocation alloc = default;
        if (_table->WorldGetWorldItemAllocation(entityId, &alloc) != NmStatus.Ok || alloc.EntityId == 0)
        {
            return null;
        }

        return new WorldItemAllocationInfo(
            EntityId: alloc.EntityId,
            OwnerAllocationKey: alloc.OwnerAllocationKey,
            LocalPlayerAllocationKey: alloc.LocalPlayerAllocationKey,
            DurationMs: alloc.DurationMs,
            ExpireTickMs: alloc.ExpireTickMs,
            RemainingMs: alloc.RemainingMs,
            IsPermanentlyAllocated: alloc.IsPermanentlyAllocated != 0,
            IsAllocatedToOther: alloc.IsAllocatedToOther != 0,
            IsAllocatedToLocal: alloc.IsAllocatedToLocal != 0,
            IsDroppedFresh: alloc.IsDroppedFresh != 0);
    }

    /// <inheritdoc/>
    public EntityLifePoolsSnapshot? GetEntityLifePools(uint entityId = 0)
    {
        if (_table->WorldGetEntityLifePools is null)
        {
            return null;
        }

        NmLifePools pools = default;
        if (_table->WorldGetEntityLifePools(entityId, &pools) != NmStatus.Ok || pools.EntityId == 0)
        {
            return null;
        }

        return new EntityLifePoolsSnapshot(
            EntityId: pools.EntityId,
            Life: MapLifePool(in pools.Life),
            Mana: MapLifePool(in pools.Mana),
            EnergyShield: MapLifePool(in pools.EnergyShield),
            CorpseUsable: pools.CorpseUsable != 0,
            PreventCorpseSinking: pools.PreventCorpseSinking != 0);
    }

    /// <inheritdoc/>
    public bool HasPlayerQuestFlag(uint flagId, bool isLeagueFlag = false, uint entityId = 0)
    {
        if (_table->WorldHasPlayerQuestFlag is null)
        {
            return false;
        }

        int hasFlag = 0;
        return _table->WorldHasPlayerQuestFlag(entityId, flagId, isLeagueFlag ? 1 : 0, &hasFlag) == NmStatus.Ok && hasFlag != 0;
    }

    /// <inheritdoc/>
    public IReadOnlyList<uint> GetPlayerQuestFlags(bool isLeagueFlag = false, uint entityId = 0)
    {
        if (_table->WorldListPlayerQuestFlags is null)
        {
            return [];
        }

        int league = isLeagueFlag ? 1 : 0;
        uint[] buffer = new uint[256];
        uint count = 0;
        uint total = 0;
        NmStatus status;
        fixed (uint* pBuf = buffer)
        {
            status = _table->WorldListPlayerQuestFlags(entityId, league, pBuf, (uint)buffer.Length, &count, &total);
        }

        if ((status == NmStatus.ErrBufferTooSmall || (status == NmStatus.Ok && total > count && total > (uint)buffer.Length)) && total > 0)
        {
            int grownCap = (int)Math.Min(total, 16384u);
            if (grownCap > buffer.Length)
            {
                buffer = new uint[grownCap];
                count = 0;
                fixed (uint* pBuf = buffer)
                {
                    status = _table->WorldListPlayerQuestFlags(entityId, league, pBuf, (uint)buffer.Length, &count, &total);
                }
            }
        }

        if (status != NmStatus.Ok || count == 0)
        {
            return [];
        }

        int finalCount = (int)Math.Min(count, (uint)buffer.Length);
        uint[] result = new uint[finalCount];
        Array.Copy(buffer, result, finalCount);
        return result;
    }

    private static LifePoolSnapshot MapLifePool(in NmLifePool pool) =>
        new(
            Current: pool.Current,
            Maximum: pool.Maximum,
            FlatReserved: pool.FlatReserved,
            ReservedPermyriad: pool.ReservedPermyriad,
            TotalReserved: pool.TotalReserved,
            UnreservedMax: pool.UnreservedMax,
            RechargeDelaySeconds: pool.RechargeDelaySeconds);

    /// <inheritdoc/>
    public bool TryReadEntityStat(uint entityId, int statId, out int value)
    {
        if (_table->StatsReadEntity is null)
        {
            value = 0;
            return false;
        }

        int v = 0;
        if (_table->StatsReadEntity(entityId, statId, &v) == NmStatus.Ok)
        {
            value = v;
            return true;
        }

        value = 0;
        return false;
    }

    /// <inheritdoc/>
    public void SetLocalEntityStat(uint entityId, int statId, int value)
    {
        if (_table->StatsSetLocalEntity is not null)
        {
            _table->StatsSetLocalEntity(entityId, statId, value);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<int, int> GetAllEntityStats(uint entityId)
    {
        var result = new Dictionary<int, int>();
        if (_table->StatsListEntity is null)
        {
            return result;
        }

        NmStatEntry[] buffer = new NmStatEntry[256];
        uint count = 0;
        uint total = 0;
        NmStatus status;
        fixed (NmStatEntry* pBuf = buffer)
        {
            status = _table->StatsListEntity(entityId, pBuf, (uint)buffer.Length, &count, &total);
        }

        if ((status == NmStatus.ErrBufferTooSmall || (status == NmStatus.Ok && total > count && total > (uint)buffer.Length)) && total > 0)
        {
            int grownCap = (int)Math.Min(total, 65536u);
            if (grownCap > buffer.Length)
            {
                buffer = new NmStatEntry[grownCap];
                count = 0;
                fixed (NmStatEntry* pBuf = buffer)
                {
                    status = _table->StatsListEntity(entityId, pBuf, (uint)buffer.Length, &count, &total);
                }
            }
        }

        if (status != NmStatus.Ok || count == 0)
        {
            return result;
        }

        int finalCount = (int)Math.Min(count, (uint)buffer.Length);
        for (int i = 0; i < finalCount; i++)
        {
            result[buffer[i].StatId] = buffer[i].Value;
        }

        return result;
    }

    /// <inheritdoc/>
    public AreaInfo? GetAreaInfo()
    {
        if (_table->LifecycleGetAreaInfo is null)
        {
            return null;
        }

        NmAreaInfo info = default;
        info.StructSize = (uint)sizeof(NmAreaInfo);
        if (_table->LifecycleGetAreaInfo(&info) != NmStatus.Ok || info.InGame == 0)
        {
            return null;
        }

        return MapAreaInfo(in info);
    }

    /// <inheritdoc/>
    public IDisposable RegisterAreaLifecycleCallback(Action<AreaInfo> onAreaEntered, Action<string> onAreaLeft)
    {
        ArgumentNullException.ThrowIfNull(onAreaEntered);
        ArgumentNullException.ThrowIfNull(onAreaLeft);
        var entry = (onAreaEntered, onAreaLeft);
        lock (_phase1Gate)
        {
            _areaLifecycleCallbacks.Add(entry);
            if (!_areaNativeHooked && _table->LifecycleSetAreaCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->LifecycleSetAreaCallback(&OnNativeAreaEvent, ud) == NmStatus.Ok)
                {
                    _areaNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _areaLifecycleCallbacks.Remove(entry);
                if (_areaLifecycleCallbacks.Count == 0 && _areaNativeHooked && _table->LifecycleSetAreaCallback is not null)
                {
                    _table->LifecycleSetAreaCallback(null, null);
                    _areaNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public ItemFilterState GetItemFilterState()
    {
        if (_table->FilterGetState is null)
        {
            return ItemFilterState.Empty;
        }

        NmItemFilterState state = default;
        state.StructSize = (uint)sizeof(NmItemFilterState);
        if (_table->FilterGetState(&state) != NmStatus.Ok)
        {
            return ItemFilterState.Empty;
        }

        return MapItemFilterState(in state);
    }

    /// <inheritdoc/>
    public bool ReloadItemFilter() =>
        _table->FilterReload is not null && _table->FilterReload() == NmStatus.Ok;

    /// <inheritdoc/>
    public ItemFilterResult GetWorldItemFilterResult(uint entityId)
    {
        if (_table->FilterGetWorldItemResult is null)
        {
            return ItemFilterResult.Unevaluated;
        }

        NmItemFilterResult res = default;
        res.StructSize = (uint)sizeof(NmItemFilterResult);
        if (_table->FilterGetWorldItemResult(entityId, &res) != NmStatus.Ok)
        {
            return ItemFilterResult.Unevaluated;
        }

        return MapItemFilterResult(in res);
    }

    /// <inheritdoc/>
    public ItemFilterResult EvaluateItemFilter(uint entityId)
    {
        if (_table->FilterEvaluateEntity is null)
        {
            return ItemFilterResult.Unevaluated;
        }

        NmItemFilterResult res = default;
        res.StructSize = (uint)sizeof(NmItemFilterResult);
        if (_table->FilterEvaluateEntity(entityId, &res) != NmStatus.Ok)
        {
            return ItemFilterResult.Unevaluated;
        }

        return MapItemFilterResult(in res);
    }

    /// <inheritdoc/>
    public IDisposable RegisterItemFilterReloadCallback(Action<bool, string, ItemFilterState?> onReloaded)
    {
        ArgumentNullException.ThrowIfNull(onReloaded);
        lock (_phase1Gate)
        {
            _filterReloadCallbacks.Add(onReloaded);
            if (!_filterNativeHooked && _table->FilterSetReloadCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->FilterSetReloadCallback(&OnNativeFilterReloaded, ud) == NmStatus.Ok)
                {
                    _filterNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _filterReloadCallbacks.Remove(onReloaded);
                if (_filterReloadCallbacks.Count == 0 && _filterNativeHooked && _table->FilterSetReloadCallback is not null)
                {
                    _table->FilterSetReloadCallback(null, null);
                    _filterNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public CameraState GetCameraState()
    {
        if (_table->CameraGetState is null)
        {
            return CameraState.Invalid;
        }

        NmCameraState cam = default;
        cam.StructSize = (uint)sizeof(NmCameraState);
        if (_table->CameraGetState(&cam) != NmStatus.Ok || cam.Valid == 0)
        {
            return CameraState.Invalid;
        }

        float[] matrix = new float[16];
        for (int i = 0; i < 16; i++)
        {
            matrix[i] = cam.ViewProj[i];
        }

        return new CameraState(
            IsValid: true,
            Position: new WorldPosition3D(cam.PosX, cam.PosY, cam.PosZ),
            Target: new WorldPosition3D(cam.TargetX, cam.TargetY, cam.TargetZ),
            Zoom: cam.Zoom,
            ZoomOverride: cam.ZoomOverride,
            ZoomTarget: cam.ZoomTarget,
            Fov: cam.Fov,
            ViewportWidth: cam.ViewportW,
            ViewportHeight: cam.ViewportH,
            ViewProjectionMatrix: matrix);
    }

    /// <inheritdoc/>
    public bool TryCameraWorldToScreen(float worldX, float worldY, float worldZ, out float screenX, out float screenY)
    {
        if (_table->CameraWorldToScreen is not null)
        {
            float sx = 0f;
            float sy = 0f;
            int inFront = 0;
            if (_table->CameraWorldToScreen(worldX, worldY, worldZ, &sx, &sy, &inFront) == NmStatus.Ok && inFront != 0)
            {
                screenX = sx;
                screenY = sy;
                return true;
            }

            screenX = 0f;
            screenY = 0f;
            return false;
        }

        return GetCameraState().TryProjectWorldToScreen(worldX, worldY, worldZ, out screenX, out screenY);
    }

    /// <inheritdoc/>
    public void SetCameraZoomOverride(float zoomOverride)
    {
        if (_table->CameraSetZoomOverride is null)
        {
            return;
        }

        float normalized = float.IsNaN(zoomOverride) || float.IsInfinity(zoomOverride) || zoomOverride < 0f
            ? -1.0f
            : zoomOverride;
        _table->CameraSetZoomOverride(normalized);
    }

    // ── Phase 4 (ABI 0.5.0): Rich Dynamic UI Controls ──────────────────────────────────────────

    /// <inheritdoc/>
    public nint CreateNativeUiControl(nint parentControl, UiControlKind kind, string? id = null)
    {
        if (parentControl == nint.Zero || _table->UiCreateControl is null)
        {
            return nint.Zero;
        }

        byte[]? idUtf8 = string.IsNullOrWhiteSpace(id) ? null : ToNullTerminatedUtf8(id.Trim());
        void* outCtrl = null;
        fixed (byte* pId = idUtf8)
        {
            if (_table->UiCreateControl((int)kind, (void*)parentControl, pId, &outCtrl) == NmStatus.Ok)
            {
                return (nint)outCtrl;
            }
        }

        return nint.Zero;
    }

    // nm_ui_create_control_by_name is a plain export (no ABI table slot), so an older shim simply lacks it.
    private static readonly delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus> s_uiCreateControlByName =
        (delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus>)ResolveClientHostExport("nm_ui_create_control_by_name");

    // Internal test seam so unit tests can drive named creation without the native shim DLL.
    internal delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus> UiCreateControlByNameOverride { get; set; }

    /// <inheritdoc/>
    public nint CreateNativeUiControlByName(nint parentControl, string controlTypeName, string? id = null)
    {
        if (parentControl == nint.Zero || string.IsNullOrWhiteSpace(controlTypeName))
        {
            return nint.Zero;
        }

        delegate* unmanaged[Cdecl]<void*, byte*, byte*, void**, NmStatus> fn = UiCreateControlByNameOverride is not null
            ? UiCreateControlByNameOverride
            : s_uiCreateControlByName;
        if (fn is null)
        {
            return nint.Zero;
        }

        byte[] typeUtf8 = ToNullTerminatedUtf8(controlTypeName.Trim());
        byte[]? idUtf8 = string.IsNullOrWhiteSpace(id) ? null : ToNullTerminatedUtf8(id.Trim());
        void* outCtrl = null;
        fixed (byte* pType = typeUtf8)
        fixed (byte* pId = idUtf8)
        {
            if (fn((void*)parentControl, pType, pId, &outCtrl) == NmStatus.Ok)
            {
                return (nint)outCtrl;
            }
        }

        return nint.Zero;
    }

    /// <inheritdoc/>
    public void SetNativeUiPictureTexture(nint pictureControl, string texturePath, bool resizeToImage = false)
    {
        if (pictureControl == nint.Zero || string.IsNullOrWhiteSpace(texturePath))
        {
            return;
        }

        byte[] utf8 = ToNullTerminatedUtf8(texturePath.Trim());
        fixed (byte* pPath = utf8)
        {
            if (_table->UiPictureSetTextureEx is not null)
            {
                _table->UiPictureSetTextureEx((void*)pictureControl, pPath, resizeToImage ? 1 : 0);
            }
            else if (_table->UiPictureSetTexture is not null)
            {
                _table->UiPictureSetTexture((void*)pictureControl, pPath);
            }
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiScrollState(nint scrollableControl, out float offset, out float maxOffset)
    {
        offset = 0f;
        maxOffset = 0f;
        if (scrollableControl == nint.Zero || _table->UiScrollableGetScroll is null)
        {
            return false;
        }

        float off = 0f;
        float max = 0f;
        if (_table->UiScrollableGetScroll((void*)scrollableControl, &off, &max) != NmStatus.Ok)
        {
            return false;
        }

        offset = off;
        maxOffset = max;
        return true;
    }

    /// <inheritdoc/>
    public void SetNativeUiScrollOffset(nint scrollableControl, float offset)
    {
        if (scrollableControl == nint.Zero || _table->UiScrollableSetScroll is null)
        {
            return;
        }

        _table->UiScrollableSetScroll((void*)scrollableControl, offset);
    }

    /// <inheritdoc/>
    public void SetNativeUiScrollRange(nint scrollableControl, float minOffset, float maxOffset)
    {
        if (scrollableControl != nint.Zero && _table->UiScrollableSetRange is not null)
        {
            _table->UiScrollableSetRange((void*)scrollableControl, minOffset, maxOffset);
        }
    }

    /// <inheritdoc/>
    public void UpdateNativeUiScrollContentBounds(nint scrollableControl)
    {
        if (scrollableControl != nint.Zero && _table->UiScrollableUpdateBounds is not null)
        {
            _table->UiScrollableUpdateBounds((void*)scrollableControl);
        }
    }

    /// <inheritdoc/>
    public nint AddNativeUiTab(nint tabContainerControl, string title, string? iconPath = null, bool hidden = false)
    {
        if (tabContainerControl == nint.Zero || string.IsNullOrWhiteSpace(title))
        {
            return nint.Zero;
        }

        byte[] utf8 = ToNullTerminatedUtf8(title);
        byte[]? iconUtf8 = string.IsNullOrWhiteSpace(iconPath) ? null : ToNullTerminatedUtf8(iconPath.Trim());
        void* outPage = null;
        fixed (byte* pLabel = utf8)
        fixed (byte* pIcon = iconUtf8)
        {
            if (_table->UiTabContainerAddTabEx is not null)
            {
                if (_table->UiTabContainerAddTabEx((void*)tabContainerControl, pLabel, pIcon, 0u, hidden ? 1 : 0, &outPage) == NmStatus.Ok)
                {
                    return (nint)outPage;
                }
            }
            else if (_table->UiTabContainerAddTab is not null)
            {
                if (_table->UiTabContainerAddTab((void*)tabContainerControl, pLabel, 0u, hidden ? 1 : 0, &outPage) == NmStatus.Ok)
                {
                    return (nint)outPage;
                }
            }
        }

        return nint.Zero;
    }

    /// <inheritdoc/>
    public void SelectNativeUiTab(nint tabContainerControl, int index)
    {
        if (tabContainerControl == nint.Zero || _table->UiTabContainerSelect is null)
        {
            return;
        }

        _table->UiTabContainerSelect((void*)tabContainerControl, index);
    }

    /// <inheritdoc/>
    public void ClearNativeUiTabs(nint tabContainerControl)
    {
        if (tabContainerControl != nint.Zero && _table->UiTabContainerClearTabs is not null)
        {
            _table->UiTabContainerClearTabs((void*)tabContainerControl);
        }
    }

    // nm_ui_tab_container_set_colors is a plain export (no ABI table slot), so an older shim simply lacks it.
    // The native shim validates the TabContainer vector and every target address inside invoke_guarded before
    // writing the entry/button colour copies; managed code never touches native struct memory directly.
    private static readonly delegate* unmanaged[Cdecl]<void*, uint, uint, uint, uint, NmStatus> s_uiTabContainerSetColors = ResolveUiTabContainerSetColors();

    private static delegate* unmanaged[Cdecl]<void*, uint, uint, uint, uint, NmStatus> ResolveUiTabContainerSetColors() =>
        NativeLibrary.TryLoad("LocalExile.ClientHost.dll", out nint module) &&
        NativeLibrary.TryGetExport(module, "nm_ui_tab_container_set_colors", out nint export)
            ? (delegate* unmanaged[Cdecl]<void*, uint, uint, uint, uint, NmStatus>)export
            : null;

    /// <inheritdoc/>
    public bool TrySetNativeUiTabColors(nint tabContainerControl, int index, uint? backgroundColor, uint? foregroundColor)
    {
        if (Volatile.Read(ref _disposed) || tabContainerControl == nint.Zero || index < 0 ||
            (!backgroundColor.HasValue && !foregroundColor.HasValue))
        {
            return false;
        }

        delegate* unmanaged[Cdecl]<void*, uint, uint, uint, uint, NmStatus> fn = s_uiTabContainerSetColors;
        if (fn is null)
        {
            return false;
        }

        uint mask = (backgroundColor.HasValue ? 1u : 0u) | (foregroundColor.HasValue ? 2u : 0u);
        return fn((void*)tabContainerControl, (uint)index, backgroundColor ?? 0u, foregroundColor ?? 0u, mask) == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiTabState(nint tabContainerControl, out int count, out int activeIndex)
    {
        count = 0;
        activeIndex = -1;
        if (tabContainerControl == nint.Zero || _table->UiTabContainerGetCount is null || _table->UiTabContainerGetActive is null)
        {
            return false;
        }

        uint c = 0;
        int active = -1;
        if (_table->UiTabContainerGetCount((void*)tabContainerControl, &c) != NmStatus.Ok ||
            _table->UiTabContainerGetActive((void*)tabContainerControl, &active) != NmStatus.Ok)
        {
            return false;
        }

        count = checked((int)c);
        activeIndex = active;
        return true;
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiTabChanged(nint tabContainerControl, Action<int> onChanged) =>
        SubscribeNativeUiIntEvent(CallbackKind.UiTabChanged, tabContainerControl, _table->UiTabContainerSubscribeChanged, onChanged);

    /// <inheritdoc/>
    public int AddNativeUiComboBoxItem(nint comboBoxControl, string text, bool enabled = true, uint tag = 0)
    {
        if (comboBoxControl == nint.Zero || _table->UiComboBoxAddItem is null)
        {
            return -1;
        }

        byte[] utf8 = ToNullTerminatedUtf8(text ?? string.Empty);
        uint outIdx = 0;
        fixed (byte* pText = utf8)
        {
            if (_table->UiComboBoxAddItem((void*)comboBoxControl, pText, enabled ? 1 : 0, tag, &outIdx) == NmStatus.Ok)
            {
                return checked((int)outIdx);
            }
        }

        return -1;
    }

    /// <inheritdoc/>
    public void ClearNativeUiComboBoxItems(nint comboBoxControl)
    {
        if (comboBoxControl != nint.Zero && _table->UiComboBoxClear is not null)
        {
            _table->UiComboBoxClear((void*)comboBoxControl);
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiComboBoxSelectedIndex(nint comboBoxControl, int index) =>
        comboBoxControl != nint.Zero && _table->UiComboBoxSetSelected is not null &&
        _table->UiComboBoxSetSelected((void*)comboBoxControl, index) == NmStatus.Ok;

    /// <inheritdoc/>
    public bool TryGetNativeUiComboBoxState(nint comboBoxControl, out int count, out int selectedIndex, out string? selectedText)
    {
        count = 0;
        selectedIndex = -1;
        selectedText = null;
        if (comboBoxControl == nint.Zero || _table->UiComboBoxGetCount is null || _table->UiComboBoxGetSelected is null)
        {
            return false;
        }

        uint c = 0;
        int sel = -1;
        if (_table->UiComboBoxGetCount((void*)comboBoxControl, &c) != NmStatus.Ok ||
            _table->UiComboBoxGetSelected((void*)comboBoxControl, &sel) != NmStatus.Ok)
        {
            return false;
        }

        count = checked((int)c);
        selectedIndex = sel;
        if (sel >= 0 && _table->UiComboBoxGetSelectedText is not null)
        {
            selectedText = ReadNativeControlUtf8String(comboBoxControl, _table->UiComboBoxGetSelectedText);
        }

        return true;
    }

    // nm_ui_combobox_is_open is a plain export (no ABI table slot), so an older shim simply lacks it.
    private static readonly delegate* unmanaged[Cdecl]<void*, int*, NmStatus> s_comboBoxIsOpen =
        (delegate* unmanaged[Cdecl]<void*, int*, NmStatus>)ResolveClientHostExport("nm_ui_combobox_is_open");

    // Internal test seam so unit tests can drive TryGetNativeUiComboBoxOpen without the native shim.
    internal delegate* unmanaged[Cdecl]<void*, int*, NmStatus> ComboBoxIsOpenOverride { get; set; }

    /// <inheritdoc/>
    public bool TryGetNativeUiComboBoxOpen(nint comboBoxControl, out bool open)
    {
        open = false;
        delegate* unmanaged[Cdecl]<void*, int*, NmStatus> fn = ComboBoxIsOpenOverride is not null
            ? ComboBoxIsOpenOverride
            : s_comboBoxIsOpen;
        if (comboBoxControl == nint.Zero || fn is null)
        {
            return false;
        }

        int value = 0;
        if (fn((void*)comboBoxControl, &value) != NmStatus.Ok)
        {
            return false;
        }

        open = value != 0;
        return true;
    }

    // nm_ui_combobox_close_dropdown / get_drop_height / set_drop_height are plain exports (no ABI table slot) too.
    private static readonly delegate* unmanaged[Cdecl]<void*, int*, NmStatus> s_comboBoxCloseDropDown =
        (delegate* unmanaged[Cdecl]<void*, int*, NmStatus>)ResolveClientHostExport("nm_ui_combobox_close_dropdown");
    private static readonly delegate* unmanaged[Cdecl]<void*, int*, NmStatus> s_comboBoxGetDropHeight =
        (delegate* unmanaged[Cdecl]<void*, int*, NmStatus>)ResolveClientHostExport("nm_ui_combobox_get_drop_height");
    private static readonly delegate* unmanaged[Cdecl]<void*, int, NmStatus> s_comboBoxSetDropHeight =
        (delegate* unmanaged[Cdecl]<void*, int, NmStatus>)ResolveClientHostExport("nm_ui_combobox_set_drop_height");

    // Internal test seams so unit tests can drive the dropdown close / height calls without the native shim.
    internal delegate* unmanaged[Cdecl]<void*, int*, NmStatus> ComboBoxCloseDropDownOverride { get; set; }
    internal delegate* unmanaged[Cdecl]<void*, int*, NmStatus> ComboBoxGetDropHeightOverride { get; set; }
    internal delegate* unmanaged[Cdecl]<void*, int, NmStatus> ComboBoxSetDropHeightOverride { get; set; }

    private static nint s_clientHostModule;

    private static nint ResolveClientHostExport(string name)
    {
        nint module = Volatile.Read(ref s_clientHostModule);
        if (module == nint.Zero)
        {
            if (!NativeLibrary.TryLoad("LocalExile.ClientHost.dll", out module))
            {
                return nint.Zero;
            }

            nint existing = Interlocked.CompareExchange(ref s_clientHostModule, module, nint.Zero);
            if (existing != nint.Zero)
            {
                NativeLibrary.Free(module);
                module = existing;
            }
        }

        return NativeLibrary.TryGetExport(module, name, out nint export)
            ? export
            : nint.Zero;
    }

    /// <inheritdoc/>
    public bool TryCloseNativeUiComboBoxDropDown(nint comboBoxControl)
    {
        delegate* unmanaged[Cdecl]<void*, int*, NmStatus> fn = ComboBoxCloseDropDownOverride is not null
            ? ComboBoxCloseDropDownOverride
            : s_comboBoxCloseDropDown;
        if (comboBoxControl == nint.Zero || fn is null)
        {
            return false;
        }

        int closed = 0;
        return fn((void*)comboBoxControl, &closed) == NmStatus.Ok && closed != 0;
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiComboBoxDropHeight(nint comboBoxControl, out int height)
    {
        height = 0;
        delegate* unmanaged[Cdecl]<void*, int*, NmStatus> fn = ComboBoxGetDropHeightOverride is not null
            ? ComboBoxGetDropHeightOverride
            : s_comboBoxGetDropHeight;
        if (comboBoxControl == nint.Zero || fn is null)
        {
            return false;
        }

        int value = 0;
        if (fn((void*)comboBoxControl, &value) != NmStatus.Ok)
        {
            return false;
        }

        height = value;
        return true;
    }

    /// <inheritdoc/>
    public bool TrySetNativeUiComboBoxDropHeight(nint comboBoxControl, int height)
    {
        delegate* unmanaged[Cdecl]<void*, int, NmStatus> fn = ComboBoxSetDropHeightOverride is not null
            ? ComboBoxSetDropHeightOverride
            : s_comboBoxSetDropHeight;
        return comboBoxControl != nint.Zero && height > 0 && fn is not null &&
            fn((void*)comboBoxControl, height) == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiComboBoxSelectionChanged(nint comboBoxControl, Action<int> onChanged) =>
        SubscribeNativeUiIntEvent(CallbackKind.UiComboBoxChanged, comboBoxControl, _table->UiComboBoxSubscribeChanged, onChanged);

    /// <inheritdoc/>
    public bool InsertNativeUiListBoxItem(nint listBoxControl, int index, nint childControl, ulong userData = 0)
    {
        if (listBoxControl == nint.Zero || childControl == nint.Zero || index < 0 || _table->UiListBoxInsertItem is null)
        {
            return false;
        }

        return _table->UiListBoxInsertItem((void*)listBoxControl, (uint)index, (void*)childControl, userData) == NmStatus.Ok;
    }

    /// <inheritdoc/>
    public void ClearNativeUiListBoxItems(nint listBoxControl)
    {
        if (listBoxControl != nint.Zero && _table->UiListBoxClear is not null)
        {
            _table->UiListBoxClear((void*)listBoxControl);
        }
    }

    /// <inheritdoc/>
    public bool SetNativeUiListBoxSelectedIndex(nint listBoxControl, int index) =>
        listBoxControl != nint.Zero && _table->UiListBoxSetSelected is not null &&
        _table->UiListBoxSetSelected((void*)listBoxControl, index) == NmStatus.Ok;

    /// <inheritdoc/>
    public void ClearNativeUiListBoxSelection(nint listBoxControl)
    {
        if (listBoxControl != nint.Zero && _table->UiListBoxSetSelected is not null)
        {
            _table->UiListBoxSetSelected((void*)listBoxControl, -1);
        }
    }

    /// <inheritdoc/>
    public bool TryGetNativeUiListBoxState(nint listBoxControl, out int count, out int selectedIndex)
    {
        count = 0;
        selectedIndex = -1;
        if (listBoxControl == nint.Zero || _table->UiListBoxGetCount is null || _table->UiListBoxGetSelected is null)
        {
            return false;
        }

        uint c = 0;
        int sel = -1;
        if (_table->UiListBoxGetCount((void*)listBoxControl, &c) != NmStatus.Ok ||
            _table->UiListBoxGetSelected((void*)listBoxControl, &sel) != NmStatus.Ok)
        {
            return false;
        }

        count = checked((int)c);
        selectedIndex = sel;
        return true;
    }

    /// <inheritdoc/>
    public IDisposable SubscribeNativeUiListBoxSelectionChanged(nint listBoxControl, Action<int> onChanged) =>
        SubscribeNativeUiIntEvent(CallbackKind.UiListBoxChanged, listBoxControl, _table->UiListBoxSubscribeChanged, onChanged);

    private IDisposable SubscribeNativeUiIntEvent(
        CallbackKind kind,
        nint control,
        delegate* unmanaged[Cdecl]<void*, delegate* unmanaged[Cdecl]<void*, int, void*, void>, void*, ulong*, NmStatus> subscribeFn,
        Action<int> onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        if (control == nint.Zero || subscribeFn is null)
        {
            return NoopDisposable.Instance;
        }

        GCHandle handle = GCHandle.Alloc(new UiIntEventWrapper(this, onChanged));
        ulong token = 0;
        NmStatus status = subscribeFn((void*)control, &OnNativeUiIntEvent, (void*)GCHandle.ToIntPtr(handle), &token);
        if (status != NmStatus.Ok)
        {
            handle.Free();
            return NoopDisposable.Instance;
        }

        var key = (kind, token);
        _pinnedCallbacks[key] = handle;
        ulong capturedToken = token;
        return new ActionDisposable(() =>
        {
            if (_table->UiUnsubscribe is not null)
            {
                _table->UiUnsubscribe(capturedToken);
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        });
    }

    // ── Phase 4 (ABI 0.5.0): Stock Item Tooltip Augmentation ───────────────────────────────────

    // nm_tooltip_invalidate_hovered is a plain export (no ABI table slot), so an older shim simply lacks it.
    private static readonly delegate* unmanaged[Cdecl]<uint*, NmStatus> s_tooltipInvalidateHovered = ResolveTooltipInvalidateHovered();

    // Internal test seam allowing unit tests to exercise NativeShimBridge.InvalidateHoveredItemTooltip() deterministically.
    internal delegate* unmanaged[Cdecl]<uint*, NmStatus> TooltipInvalidateHoveredOverride { get; set; }

    private static delegate* unmanaged[Cdecl]<uint*, NmStatus> ResolveTooltipInvalidateHovered() =>
        NativeLibrary.TryLoad("LocalExile.ClientHost.dll", out nint module) &&
        NativeLibrary.TryGetExport(module, "nm_tooltip_invalidate_hovered", out nint export)
            ? (delegate* unmanaged[Cdecl]<uint*, NmStatus>)export
            : null;

    /// <inheritdoc/>
    public IDisposable RegisterItemTooltipBuildCallback(Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _tooltipAugmentCallbacks.Add(callback);
            if (!_tooltipNativeHooked && _table->TooltipSetItemAugmentCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->TooltipSetItemAugmentCallback(&OnNativeTooltipAugment, ud) == NmStatus.Ok)
                {
                    _tooltipNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _tooltipAugmentCallbacks.Remove(callback);
                if (_tooltipAugmentCallbacks.Count == 0 && _tooltipNativeHooked && _table->TooltipSetItemAugmentCallback is not null)
                {
                    _table->TooltipSetItemAugmentCallback(null, null);
                    _tooltipNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public bool InvalidateHoveredItemTooltip()
    {
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        delegate* unmanaged[Cdecl]<uint*, NmStatus> fn = TooltipInvalidateHoveredOverride is not null
            ? TooltipInvalidateHoveredOverride
            : s_tooltipInvalidateHovered;
        if (fn is null)
        {
            return false;
        }

        if (IsOnGameThread)
        {
            uint invalidated = 0;
            return fn(&invalidated) == NmStatus.Ok && invalidated > 0;
        }

        return EnqueueGameThread(() =>
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            delegate* unmanaged[Cdecl]<uint*, NmStatus> deferredFn = TooltipInvalidateHoveredOverride is not null
                ? TooltipInvalidateHoveredOverride
                : s_tooltipInvalidateHovered;
            if (deferredFn is not null)
            {
                uint invalidated = 0;
                _ = deferredFn(&invalidated);
            }
        });
    }

    // ── Phase 4 (ABI 0.5.0): Stash Affinity Routing & Bitset ───────────────────────────────────

    /// <inheritdoc/>
    public IDisposable RegisterStashAffinityRouteCallback(Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _affinityRouteCallbacks.Add(callback);
            EnsureAffinityCallbackHookedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _affinityRouteCallbacks.Remove(callback);
                ReleaseAffinityCallbackIfUnusedLocked();
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterStashAffinityBitsetCallback(Func<StashAffinityItemContext, uint> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _affinityBitsetCallbacks.Add(callback);
            EnsureAffinityCallbackHookedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _affinityBitsetCallbacks.Remove(callback);
                ReleaseAffinityCallbackIfUnusedLocked();
            }
        });
    }

    private void EnsureAffinityCallbackHookedLocked()
    {
        if (!_affinityNativeHooked && _table->AffinitySetRouterCallback is not null)
        {
            void* ud = EnsureSelfCallbackUserDataLocked();
            if (_table->AffinitySetRouterCallback(&OnNativeAffinityRoute, ud) == NmStatus.Ok)
            {
                _affinityNativeHooked = true;
            }
        }
    }

    private void ReleaseAffinityCallbackIfUnusedLocked()
    {
        if (_affinityRouteCallbacks.Count == 0 && _affinityBitsetCallbacks.Count == 0 &&
            _affinityNativeHooked && _table->AffinitySetRouterCallback is not null)
        {
            _table->AffinitySetRouterCallback(null, null);
            _affinityNativeHooked = false;
        }
    }

    // ── Phase 4 (ABI 0.5.0): Live Native Extend Registries ─────────────────────────────────────

    /// <inheritdoc/>
    public IDisposable RegisterNativeGealBuiltin(string name, bool hasReturnValue, Func<uint, GealArguments, GealValue> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (_table->GealRegisterBuiltin is null)
        {
            return NoopDisposable.Instance;
        }

        string trimmedName = name.Trim();
        var key = new ExtensionKey(CallbackKind.GealBuiltin, trimmedName.ToUpperInvariant());
        RetryUnregister(key, nameof(NmAbiTable.GealUnregisterBuiltin));

        GCHandle gcHandle = GCHandle.Alloc(new GealBuiltinWrapper(this, hasReturnValue, handler));
        byte[] nameUtf8 = ToNullTerminatedUtf8(trimmedName);
        ulong nativeHandle = 0;
        NmStatus status;
        fixed (byte* pName = nameUtf8)
        {
            status = _table->GealRegisterBuiltin(
                pName,
                0u,
                8u,
                hasReturnValue ? 1 : 0,
                &OnNativeGealBuiltin,
                (void*)GCHandle.ToIntPtr(gcHandle),
                &nativeHandle);
        }

        if (status != NmStatus.Ok)
        {
            gcHandle.Free();
            EnsureOk(status, $"GealRegisterBuiltin({name})");
        }

        return TrackExtension(key, nativeHandle, gcHandle);
    }

    private ActionDisposable TrackExtension(ExtensionKey key, ulong handle, GCHandle pin)
    {
        var token = (key.Kind, handle);
        _extensions[token] = (key.Name, pin);
        if (Volatile.Read(ref _disposed))
        {
            UnregisterExtension(token);
            throw new ObjectDisposedException(nameof(NativeShimBridge));
        }

        return new ActionDisposable(() => UnregisterExtension(token));
    }

    private void UnregisterExtension((CallbackKind Kind, ulong Handle) token)
    {
        if (!_extensions.TryRemove(token, out var registration)) return;

        // Detach the mod immediately. A backend that retained the reservation
        // may still deliver callbacks until removal succeeds.
        GCHandle pin = registration.Pin;
        pin.Target = null;
        ReleaseExtension(new ExtensionKey(token.Kind, registration.Name), token.Handle, pin);
    }

    private void RetryUnregister(ExtensionKey key, string operation)
    {
        if (PendingUnregister.TryRemove((BackendId, key), out var pending))
        {
            EnsureOk(ReleaseExtension(key, pending.Handle, pending.Pin), $"{operation}({key.Name})");
        }
    }

    private NmStatus ReleaseExtension(ExtensionKey key, ulong handle, GCHandle pin)
    {
        delegate* unmanaged[Cdecl]<ulong, NmStatus> unregister = key.Kind switch
        {
            CallbackKind.GealBuiltin => _table->GealUnregisterBuiltin,
            CallbackKind.NativeRuleset => _table->RulesetUnregisterNative,
            CallbackKind.CustomUiControl => _table->UiUnregisterCustomControlKind,
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
        NmStatus status = unregister is null ? NmStatus.ErrNotSupportedOnPlatform : unregister(handle);
        if (status is NmStatus.Ok or NmStatus.ErrNotFound)
        {
            pin.Free();
            return NmStatus.Ok;
        }

        PendingUnregister[(BackendId, key)] = (handle, pin);
        return status;
    }

    /// <inheritdoc/>
    public bool DrivesNativeRulesetLifecycle => _table->RulesetRegisterNative is not null;

    /// <inheritdoc/>
    public IDisposable RegisterNativeRuleset(
        byte rulesetId,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft) =>
        RegisterNativeRuleset(rulesetId, onAreaEntered, onRulesetUpdate, onFrame, onAreaLeft, null, null, null);

    /// <inheritdoc/>
    public IDisposable RegisterNativeRuleset(
        byte rulesetId,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft,
        Action<nint>? onCreated,
        Action<uint, string>? onScriptEvent,
        Action<float>? onTick)
    {
        ArgumentNullException.ThrowIfNull(onAreaEntered);
        ArgumentNullException.ThrowIfNull(onRulesetUpdate);
        ArgumentNullException.ThrowIfNull(onFrame);
        ArgumentNullException.ThrowIfNull(onAreaLeft);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        if (_table->RulesetRegisterNative is null)
        {
            return RegisterRulesetReceiver(rulesetId, onRulesetUpdate);
        }

        var key = new ExtensionKey(CallbackKind.NativeRuleset, $"0x{rulesetId:X2}");
        RetryUnregister(key, nameof(NmAbiTable.RulesetUnregisterNative));
        GCHandle gcHandle = GCHandle.Alloc(new NativeRulesetWrapper(
            this, onAreaEntered, onRulesetUpdate, onFrame, onAreaLeft, onCreated, onScriptEvent, onTick));
        NmNativeRulesetCallbacks cbs = default;
        cbs.StructSize = (uint)sizeof(NmNativeRulesetCallbacks);
        cbs.OnCreated = onCreated is not null ? &OnNativeRulesetCreated : null;
        cbs.OnAreaEntered = &OnNativeRulesetAreaEntered;
        cbs.OnScriptEvent = onScriptEvent is not null ? &OnNativeRulesetScriptEvent : null;
        cbs.OnFrame = &OnNativeRulesetFrame;
        cbs.OnTick = onTick is not null ? &OnNativeRulesetTick : null;
        cbs.OnRulesetUpdate = &OnNativeRulesetUpdate;
        cbs.OnAreaLeft = &OnNativeRulesetAreaLeft;

        ulong nativeHandle = 0;
        NmStatus status = _table->RulesetRegisterNative(rulesetId, &cbs, (void*)GCHandle.ToIntPtr(gcHandle), &nativeHandle);
        if (status != NmStatus.Ok)
        {
            gcHandle.Free();
            EnsureOk(status, $"RulesetRegisterNative(0x{rulesetId:X2})");
        }

        return TrackExtension(key, nativeHandle, gcHandle);
    }

    /// <inheritdoc/>
    public IDisposable RegisterNativeCustomUiControlKind(
        string controlTypeName,
        Action<nint> onCreated,
        Action<nint, string, string> onPropertyChanged,
        Action<nint> onDestroyed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controlTypeName);
        ArgumentNullException.ThrowIfNull(onCreated);
        ArgumentNullException.ThrowIfNull(onPropertyChanged);
        ArgumentNullException.ThrowIfNull(onDestroyed);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        if (_table->UiRegisterCustomControlKind is null)
        {
            return NoopDisposable.Instance;
        }

        string trimmedName = controlTypeName.Trim();
        var key = new ExtensionKey(CallbackKind.CustomUiControl, trimmedName.ToUpperInvariant());
        RetryUnregister(key, nameof(NmAbiTable.UiUnregisterCustomControlKind));
        GCHandle gcHandle = GCHandle.Alloc(new CustomUiControlWrapper(this, onCreated, onPropertyChanged, onDestroyed));
        NmCustomUiControlCallbacks cbs = default;
        cbs.StructSize = (uint)sizeof(NmCustomUiControlCallbacks);
        cbs.OnCreated = &OnNativeCustomUiCreated;
        cbs.OnProperty = &OnNativeCustomUiProperty;
        cbs.OnDestroyed = &OnNativeCustomUiDestroyed;

        byte[] kindUtf8 = ToNullTerminatedUtf8(trimmedName);
        ulong nativeHandle = 0;
        NmStatus status;
        fixed (byte* pKind = kindUtf8)
        {
            status = _table->UiRegisterCustomControlKind(pKind, &cbs, (void*)GCHandle.ToIntPtr(gcHandle), &nativeHandle);
        }

        if (status != NmStatus.Ok)
        {
            gcHandle.Free();
            EnsureOk(status, $"UiRegisterCustomControlKind({controlTypeName})");
        }

        return TrackExtension(key, nativeHandle, gcHandle);
    }

    private static HoveredItemInfo MapItemSnapshotToHoveredItem(in NmItemSnapshot item) =>
        new(
            EntityHandle: (nint)item.ItemEntity,
            ControlHandle: (nint)item.ItemView,
            ItemId: item.ItemId,
            InventoryId: item.InventoryId,
            GridX: item.GridX,
            GridY: item.GridY,
            Width: item.GridW,
            Height: item.GridH,
            MetadataPath: item.GetMetadataPath(),
            BaseName: item.GetBaseName(),
            StackSize: item.StackSize > 0 ? item.StackSize : 1u,
            MaxStackSize: item.MaxStackSize > 0 ? item.MaxStackSize : 1u,
            Rarity: MapItemRarity(item.Rarity),
            IsIdentified: item.Identified != 0,
            IsCorrupted: item.Corrupted != 0,
            ItemLevel: item.ItemLevel,
            ItemClassId: item.ItemClassId);

    private static string SerializeGealArgumentsJson(ReadOnlySpan<GealValue> args)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartArray();
            foreach (GealValue val in args)
            {
                WriteGealValueJson(writer, val);
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeGealValueJson(GealValue val)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteGealValueJson(writer, val);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteGealValueJson(Utf8JsonWriter writer, GealValue val)
    {
        switch (val.Kind)
        {
            case GealValueKind.Integer:
                writer.WriteNumberValue(val.IntValue);
                break;
            case GealValueKind.Float:
                writer.WriteNumberValue(val.FloatValue);
                break;
            case GealValueKind.Bool:
                writer.WriteBooleanValue(val.BoolValue);
                break;
            case GealValueKind.String:
                writer.WriteStringValue(val.StringValue ?? string.Empty);
                break;
            case GealValueKind.ObjectId:
                writer.WriteNumberValue(val.ObjectIdValue);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }

    private static GealValue[] DeserializeGealArgumentsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [ParseJsonElementToGealValue(doc.RootElement)];
            }

            var list = new List<GealValue>(doc.RootElement.GetArrayLength());
            foreach (JsonElement elem in doc.RootElement.EnumerateArray())
            {
                list.Add(ParseJsonElementToGealValue(elem));
            }

            return [.. list];
        }
        catch
        {
            return [];
        }
    }

    private static GealValue DeserializeGealValueJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return GealValue.Null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return ParseJsonElementToGealValue(doc.RootElement);
        }
        catch
        {
            return GealValue.FromString(json);
        }
    }

    private static GealValue ParseJsonElementToGealValue(JsonElement elem) => elem.ValueKind switch
    {
        JsonValueKind.Number when elem.TryGetInt64(out long l) => GealValue.FromInt(l),
        JsonValueKind.Number => GealValue.FromFloat(elem.GetSingle()),
        JsonValueKind.True => GealValue.FromBool(true),
        JsonValueKind.False => GealValue.FromBool(false),
        JsonValueKind.String => GealValue.FromString(elem.GetString() ?? string.Empty),
        _ => GealValue.Null,
    };

    private static NmWorldEntityQuery BuildNativeWorldQuery(WorldEntityQuery query)
    {
        NmWorldEntityQuery q = default;
        q.StructSize = (uint)sizeof(NmWorldEntityQuery);
        q.RequiredKinds = (uint)query.RequiredKind & 0x0FFFu;
        q.ExcludedKinds = (uint)query.ExcludedKind & 0x0FFFu;
        q.MaxResults = query.MaxResults is int mr and > 0 ? (uint)mr : 0u;
        if (query.Origin is { } origin)
        {
            q.OriginX = origin.X;
            q.OriginY = origin.Y;
            q.UseOrigin = 1;
        }

        q.MaxDistance = query.MaxDistance is float md and > 0f ? md : 0f;
        q.FilterVisibleOnly = query.FilterVisibleOnly ? (byte)1 : (byte)0;
        q.IncludeWorldItem = 1;
        if (!string.IsNullOrEmpty(query.MetadataPrefix))
        {
            byte[] prefixUtf8 = Encoding.UTF8.GetBytes(query.MetadataPrefix);
            int copyLen = Math.Min(prefixUtf8.Length, 127);
            // Trim cleanly on a UTF-8 codepoint boundary so multi-byte sequences are never sliced mid-rune.
            if (copyLen < prefixUtf8.Length)
            {
                while (copyLen > 0 && (prefixUtf8[copyLen] & 0xC0) == 0x80)
                {
                    copyLen--;
                }
            }

            for (int i = 0; i < copyLen; i++)
            {
                q.MetadataPrefix[i] = prefixUtf8[i];
            }

            q.MetadataPrefix[copyLen] = 0;
        }

        return q;
    }

    private static WorldEntitySnapshot MapWorldEntitySnapshot(in NmWorldEntitySnapshot snap)
    {
        WorldEntityKind kind = (WorldEntityKind)(snap.KindFlags & 0x0FFFu);
        if (snap.IsAlive != 0)
        {
            kind |= WorldEntityKind.Alive;
        }

        if (snap.IsTargetable != 0)
        {
            kind |= WorldEntityKind.Targetable;
        }

        if (snap.IsOpened != 0)
        {
            kind |= WorldEntityKind.Opened;
        }

        if (snap.EntityId >= 0x4000_0000u)
        {
            kind |= WorldEntityKind.ClientOnly;
        }

        HoveredItemInfo? worldItem = null;
        if (snap.WorldItem.Present != 0)
        {
            NmItemSnapshot item = snap.WorldItem;
            worldItem = new HoveredItemInfo(
                EntityHandle: (nint)item.ItemEntity,
                ControlHandle: (nint)item.ItemView,
                ItemId: item.ItemId,
                InventoryId: item.InventoryId,
                GridX: item.GridX,
                GridY: item.GridY,
                Width: item.GridW,
                Height: item.GridH,
                MetadataPath: item.GetMetadataPath(),
                BaseName: item.GetBaseName(),
                StackSize: item.StackSize,
                MaxStackSize: item.MaxStackSize,
                Rarity: MapItemRarity(item.Rarity),
                IsIdentified: item.Identified != 0,
                IsCorrupted: item.Corrupted != 0,
                ItemLevel: item.ItemLevel,
                ItemClassId: item.ItemClassId);
        }

        return new WorldEntitySnapshot(
            EntityId: snap.EntityId,
            EntityHandle: (nint)snap.EntityPtr,
            Kind: kind,
            MetadataPath: snap.GetMetadataPath(),
            GridX: snap.GridX,
            GridY: snap.GridY,
            Position: new WorldPosition3D(snap.WorldX, snap.WorldY, snap.WorldZ),
            Hp: snap.Hp,
            MaxHp: snap.MaxHp,
            Rarity: MapItemRarity(snap.Rarity),
            IsFilterVisible: snap.FilterVisible != 0,
            WorldItem: worldItem);
    }

    private static AreaInfo MapAreaInfo(in NmAreaInfo info)
    {
        int count = (int)Math.Min(info.RulesetCount, (uint)NativeShimConstants.AreaMaxRulesets);
        uint[] rulesets = count > 0 ? new uint[count] : [];
        for (int i = 0; i < count; i++)
        {
            rulesets[i] = info.RulesetIds[i];
        }

        return new AreaInfo(
            AreaId: info.GetAreaId(),
            AreaName: info.GetAreaName(),
            Act: info.Act,
            AreaLevel: info.AreaLevel,
            EffectiveLevel: info.EffectiveLevel,
            Hash16: info.Hash16,
            IsTown: info.IsTown != 0,
            IsHideout: info.IsHideout != 0,
            IsGuildHideout: info.IsGuildHideout != 0,
            ActiveRulesetIds: rulesets,
            AreaSeed: info.AreaSeed,
            TransitionType: (AreaTransitionType)info.TransitionType);
    }

    private static ItemFilterState MapItemFilterState(in NmItemFilterState state) =>
        new(
            FilterName: state.GetFilterName(),
            FilterFolder: state.GetFilterFolder(),
            FilterPath: state.GetFilterPath(),
            IsLoaded: state.Loaded != 0,
            HideFilteredGroundItems: state.HideFilteredGroundItems != 0,
            AltHighlightActive: state.AltHighlightActive != 0);

    private static ItemFilterResult MapItemFilterResult(in NmItemFilterResult res) =>
        new(
            Evaluated: res.Evaluated != 0,
            IsVisible: res.IsVisible != 0,
            FontSize: unchecked((int)res.FontSize),
            TextRgba: res.TextRgba,
            BorderRgba: res.BorderRgba,
            BackgroundRgba: res.BgRgba,
            AlertSoundId: res.AlertSoundId,
            MinimapIconShape: res.MinimapIconShape,
            MinimapIconColor: res.MinimapIconColor,
            MinimapIconSize: res.MinimapIconSize,
            BeamColor: res.BeamColor,
            BeamTemporary: res.BeamTemporary != 0,
            LabelRect: res.HasLabelRect != 0 ? new UiRect(res.LabelX, res.LabelY, res.LabelW, res.LabelH) : null);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            if (Volatile.Read(ref _shaderDiagDrainTimedOut))
            {
                lock (_phase1Gate)
                {
                    if (_primaryTeardownComplete && _shaderDiagDrainTimedOut &&
                        _table->SetShaderDiagCallback is not null &&
                        _table->SetShaderDiagCallback(null, null) == NmStatus.Ok)
                    {
                        Volatile.Write(ref _shaderDiagDrainTimedOut, false);
                        if (_selfCallbackHandle.IsAllocated)
                        {
                            _selfCallbackHandle.Free();
                        }
                    }
                }
            }

            return;
        }

        Volatile.Write(ref _disposed, true);
        StopActionEvents();
        foreach (var lease in _actionHandles.Values)
        {
            try { lease.Dispose(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"Action lease disposal failed: {ex}"); }
        }
        lock (_phase1Gate)
        {
            if (_screensNativeHooked && _table->ScreensSetCallback is not null)
            {
                _table->ScreensSetCallback(null, null);
                _screensNativeHooked = false;
            }

            if (_inputNativeHooked && _table->InputSetCallback is not null)
            {
                _table->InputSetCallback(null, null);
                _inputNativeHooked = false;
            }

            if (_preGameNativeHooked && _table->PreGameSetCallbacks is not null)
            {
                _table->PreGameSetCallbacks(null, null, null);
                _preGameNativeHooked = false;
            }

            if (_areaNativeHooked && _table->LifecycleSetAreaCallback is not null)
            {
                _table->LifecycleSetAreaCallback(null, null);
                _areaNativeHooked = false;
            }

            if (_filterNativeHooked && _table->FilterSetReloadCallback is not null)
            {
                _table->FilterSetReloadCallback(null, null);
                _filterNativeHooked = false;
            }

            if (_tooltipNativeHooked && _table->TooltipSetItemAugmentCallback is not null)
            {
                _table->TooltipSetItemAugmentCallback(null, null);
                _tooltipNativeHooked = false;
            }

            if (_affinityNativeHooked && _table->AffinitySetRouterCallback is not null)
            {
                _table->AffinitySetRouterCallback(null, null);
                _affinityNativeHooked = false;
            }

            bool canFreeSelfHandle = !_shaderDiagDrainTimedOut;
            Volatile.Write(ref _instanceShaderDiagCallback, null);
            if ((_shaderDiagHooked || _shaderDiagDrainTimedOut) && _table->SetShaderDiagCallback is not null)
            {
                _shaderDiagHooked = false;
                if (_table->SetShaderDiagCallback(null, null) == NmStatus.Ok)
                {
                    Volatile.Write(ref _shaderDiagDrainTimedOut, false);
                    canFreeSelfHandle = true;
                }
                else
                {
                    Volatile.Write(ref _shaderDiagDrainTimedOut, true);
                    canFreeSelfHandle = false;
                }
            }

            DisposeAbi090Locked();
            DisposeAtlasWidgetsLocked();

            _leagueFillCallbacks.Clear();
            _keyCallbacks.Clear();
            _mouseCallbacks.Clear();
            _charCreatingCallbacks.Clear();
            _charCreatedCallbacks.Clear();
            _areaLifecycleCallbacks.Clear();
            _filterReloadCallbacks.Clear();
            _tooltipAugmentCallbacks.Clear();
            _affinityRouteCallbacks.Clear();
            _affinityBitsetCallbacks.Clear();

            _primaryTeardownComplete = true;
            if (canFreeSelfHandle && _selfCallbackHandle.IsAllocated)
            {
                _selfCallbackHandle.Free();
            }
        }

        foreach (UiEventSlot slot in _uiEventSlots.Values)
        {
            lock (slot)
            {
                slot.CleanedUp = true;
                slot.Handlers.Clear();
                slot.Snapshot = [];
                slot.ActiveToken = 0;
                slot.NativeSubscribed = false;
                slot.NativeSubscribing = false;
                Monitor.PulseAll(slot);
            }
        }

        _uiEventSlots.Clear();

        foreach (nint ptr in _pendingWorkHandles.Keys.ToArray())
        {
            if (_pendingWorkHandles.TryRemove(ptr, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        }

        while (_pendingWork.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pendingWorkCount);
        }

        foreach (var token in _extensions.Keys)
        {
            UnregisterExtension(token);
        }

        foreach ((CallbackKind Kind, ulong Token) key in _pinnedCallbacks.Keys.ToArray())
        {
            if (key.Kind == CallbackKind.HookChain)
            {
                if (_table is null || _table->RemoveHook is null || key.Token == 0)
                {
                    continue;
                }

                NmStatus status = _table->RemoveHook(key.Token);
                if (status is not (NmStatus.Ok or NmStatus.ErrNotFound))
                {
                    continue;
                }
            }

            if (_pinnedCallbacks.TryRemove(key, out GCHandle h) && h.IsAllocated)
            {
                h.Free();
            }
        }
    }

    private struct GuardedInvocationContext
    {
        public nint TargetAddress;
        public int ArgCount;
        public nint Arg0;
        public nint Arg1;
        public nint Arg2;
        public nint Arg3;
    }

    private struct StreamRemainingProbeContext
    {
        public void* StreamHandle;
        public ulong Remaining;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long InvokeGuardedTrampoline(void* context)
    {
        GuardedInvocationContext* ctx = (GuardedInvocationContext*)context;
        return ctx->ArgCount switch
        {
            0 => ((delegate* unmanaged[Cdecl]<nint>)ctx->TargetAddress)(),
            1 => ((delegate* unmanaged[Cdecl]<nint, nint>)ctx->TargetAddress)(ctx->Arg0),
            2 => ((delegate* unmanaged[Cdecl]<nint, nint, nint>)ctx->TargetAddress)(ctx->Arg0, ctx->Arg1),
            3 => ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)ctx->TargetAddress)(ctx->Arg0, ctx->Arg1, ctx->Arg2),
            _ => ((delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint>)ctx->TargetAddress)(ctx->Arg0, ctx->Arg1, ctx->Arg2, ctx->Arg3),
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long ProbeStreamRemainingTrampoline(void* context) => ProbeStreamRemainingCore(context);

    private static long ProbeStreamRemainingCore(void* context)
    {
        StreamRemainingProbeContext* ctx = (StreamRemainingProbeContext*)context;
        byte* stream = (byte*)ctx->StreamHandle;
        ulong magic = *(ulong*)stream;
        if (magic == SyntheticStreamMagic)
        {
            ulong size = *(ulong*)(stream + 16);
            ulong cursor = *(ulong*)(stream + 24);
            ctx->Remaining = size >= cursor ? size - cursor : 0;
            return 0;
        }

        ulong total = *(ulong*)(stream + 0x270);
        ulong cur = *(ulong*)(stream + 0x278);
        ctx->Remaining = total >= cur ? total - cur : 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeFrame(float deltaSeconds, void* userData)
    {
        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is FrameCallbackWrapper wrapper)
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.Callback(deltaSeconds);
            }
        }
        catch
        {
            // Never let managed exceptions unwind across native game frames!
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeUiEvent(void* control, void* userData)
    {
        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is UiEventSlot slot)
            {
                Action[] snapshot = slot.Snapshot;
                if (snapshot.Length > 0)
                {
                    using var _ = slot.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                    foreach (Action handler in snapshot)
                    {
                        try
                        {
                            handler();
                        }
                        catch
                        {
                            // Isolate failing subscribers so other handlers still run.
                        }
                    }
                }
            }
        }
        catch
        {
            // Never unwind managed exceptions into native UI event dispatch.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeMainThreadDrain(void* userData)
    {
        nint ptr = (nint)userData;
        if (ptr == nint.Zero)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(ptr);
        PendingWorkItem? item = handle.Target as PendingWorkItem;
        if (item is not null)
        {
            if (item.Bridge._pendingWorkHandles.TryRemove(ptr, out GCHandle removed) && removed.IsAllocated)
            {
                removed.Free();
            }
        }
        else if (handle.IsAllocated)
        {
            handle.Free();
        }

        if (item is null || Volatile.Read(ref item.Bridge._disposed))
        {
            return;
        }

        try
        {
            using var _ = item.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            item.Work();
        }
        catch
        {
            // Exception wall across native boundary.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus OnNativeFileOverlay(byte* virtualPathUtf8, byte** outData, nuint* outSize, void* userData)
    {
        try
        {
            if (virtualPathUtf8 is null || outData is null || outSize is null)
            {
                return NmStatus.ErrInvalidArg;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not Func<string, byte[]?> resolver)
            {
                return NmStatus.ErrInvalidArg;
            }

            string? path = Marshal.PtrToStringUTF8((nint)virtualPathUtf8);
            if (string.IsNullOrWhiteSpace(path))
            {
                return NmStatus.ErrInvalidArg;
            }

            byte[]? bytes = resolver(path);
            if (bytes is null)
            {
                *outData = null;
                *outSize = 0;
                return NmStatus.ErrSymbolNotFound;
            }

            byte* nativeBuf = (byte*)NativeMemory.Alloc((nuint)Math.Max(1, bytes.Length));
            if (bytes.Length > 0)
            {
                Marshal.Copy(bytes, 0, (nint)nativeBuf, bytes.Length);
            }

            *outData = nativeBuf;
            *outSize = (nuint)bytes.Length;
            return NmStatus.Ok;
        }
        catch
        {
            return NmStatus.ErrGameException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeFileOverlayFree(byte* data, void* userData)
    {
        if (data is not null)
        {
            NativeMemory.Free(data);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetRx(uint rulesetId, byte* payload, uint length, void* userData)
    {
        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is RulesetCallbackWrapper wrapper)
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                byte[] copy = new byte[length];
                if (length > 0 && payload is not null)
                {
                    Marshal.Copy((nint)payload, copy, 0, (int)length);
                }

                wrapper.Callback(copy);
            }
        }
        catch
        {
            // Never unwind managed exceptions into native network pump.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeChatRx(byte* senderUtf8, byte* textUtf8, void* userData)
    {
        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is ChatCallbackWrapper wrapper)
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                string sender = senderUtf8 is not null ? Marshal.PtrToStringUTF8((nint)senderUtf8) ?? string.Empty : string.Empty;
                string text = textUtf8 is not null ? Marshal.PtrToStringUTF8((nint)textUtf8) ?? string.Empty : string.Empty;
                return wrapper.Callback(sender, text) ? 1 : 0;
            }
        }
        catch
        {
            // Exception wall: fail-open (do not suppress stock chat on managed exception).
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeOpcodeRx(ushort opcode, void* streamHandle, byte* payload, uint length, void* userData)
    {
        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not OpcodeHandlerWrapper wrapper)
            {
                return 0;
            }

            using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);

            if (wrapper.StreamHandler is not null && streamHandle is not null)
            {
                byte[] preloaded = [];
                if (payload is not null && length > 0)
                {
                    preloaded = new byte[length];
                    Marshal.Copy((nint)payload, preloaded, 0, (int)length);
                }

                var stream = new NativePacketStream(wrapper.Bridge, (nint)streamHandle);
                return wrapper.StreamHandler(opcode, stream, preloaded) ? 1 : 0;
            }

            if (wrapper.ByteHandler is not null)
            {
                byte[] bytes;
                if (payload is not null)
                {
                    bytes = new byte[length];
                    if (length > 0)
                    {
                        Marshal.Copy((nint)payload, bytes, 0, (int)length);
                    }
                }
                else if (streamHandle is not null && wrapper.Bridge._table->StreamRead is not null)
                {
                    ulong remaining = ReadRemainingStreamBytes(wrapper.Bridge, streamHandle);
                    if (remaining > 1048576ul)
                    {
                        return 0;
                    }

                    bytes = new byte[remaining];
                    if (remaining > 0 && !wrapper.Bridge.StreamRead((nint)streamHandle, bytes))
                    {
                        return 0;
                    }
                }
                else
                {
                    bytes = [];
                }

                wrapper.ByteHandler(opcode, bytes);
                return 1;
            }
        }
        catch
        {
            // Exception wall across native MessagePump.
        }

        return 0;
    }

    private static ulong ReadRemainingStreamBytes(NativeShimBridge bridge, void* streamHandle)
    {
        StreamRemainingProbeContext probe = new() { StreamHandle = streamHandle, Remaining = 0 };
        if (bridge._table->CallGuarded is not null)
        {
            long rc = 0;
            NmExceptionInfo ex = default;
            if (bridge._table->CallGuarded(&ProbeStreamRemainingTrampoline, &probe, &rc, &ex) == NmStatus.Ok)
            {
                return probe.Remaining;
            }

            return 0;
        }

        ProbeStreamRemainingCore(&probe);
        return probe.Remaining;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeHookChain(NmHookContext* nativeCtx, void* userData)
    {
        if (nativeCtx is null)
        {
            return;
        }

        bool prev = s_inNativeGameFrame;
        s_inNativeGameFrame = true;
        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not HookChainWrapper wrapper)
            {
                return;
            }

            var managedCtx = new HookContext(unchecked((nint)nativeCtx->TargetAddress))
            {
                ReturnValue = nativeCtx->ReturnValue,
                ReturnFloatBits = nativeCtx->ReturnFloat,
                SkipOriginal = nativeCtx->SkipOriginal != 0,
            };
            for (int i = 0; i < 8; i++)
            {
                managedCtx.Args[i] = nativeCtx->Args[i];
            }

            for (int i = 0; i < 4; i++)
            {
                managedCtx.FloatArgs[i] = nativeCtx->FloatArgs[i];
            }

            wrapper.Callback(managedCtx);

            for (int i = 0; i < 8; i++)
            {
                nativeCtx->Args[i] = managedCtx.Args[i];
            }

            for (int i = 0; i < 4; i++)
            {
                nativeCtx->FloatArgs[i] = managedCtx.FloatArgs[i];
            }

            nativeCtx->ReturnValue = managedCtx.ReturnValue;
            nativeCtx->ReturnFloat = managedCtx.ReturnFloatBits;
            nativeCtx->SkipOriginal = managedCtx.SkipOriginal ? (byte)1 : (byte)0;
        }
        catch
        {
            // Exception wall across native hook dispatcher.
        }
        finally
        {
            s_inNativeGameFrame = prev;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeScreenEvent(int eventKind, void* primaryHandle, ulong param0, void* userData)
    {
        try
        {
            if (userData is null)
            {
                return;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            if ((NmScreenEventKind)eventKind == NmScreenEventKind.LeagueOverlayFilled)
            {
                Action<nint, IReadOnlyList<LeagueCardInfo>>[] callbacks;
                lock (bridge._phase1Gate)
                {
                    callbacks = [.. bridge._leagueFillCallbacks];
                }

                if (callbacks.Length > 0)
                {
                    List<LeagueCardInfo> cards = bridge.CollectActiveLeagueCards((nint)primaryHandle);
                    foreach (Action<nint, IReadOnlyList<LeagueCardInfo>> cb in callbacks)
                    {
                        cb((nint)primaryHandle, cards);
                    }
                }
            }
        }
        catch
        {
            // Never let managed exceptions unwind across native screen hooks.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeInput(NmInputEvent* ev, void* userData)
    {
        try
        {
            if (ev is null || userData is null)
            {
                return 0;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return 0;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            var mods = (KeyModifiers)(ev->Modifiers & 0x7u);
            bool textFocused = ev->IsTextInputFocused != 0;
            var kind = (NmInputKind)ev->Kind;

            if (kind is NmInputKind.KeyDown or NmInputKind.KeyUp)
            {
                Func<KeyEventArgs, bool>[] handlers;
                lock (bridge._phase1Gate)
                {
                    handlers = [.. bridge._keyCallbacks];
                }

                if (handlers.Length == 0)
                {
                    return 0;
                }

                var args = new KeyEventArgs(
                    unchecked((int)ev->VirtualKey),
                    mods,
                    isDown: kind == NmInputKind.KeyDown,
                    isRepeat: ev->IsRepeat != 0,
                    isTextInputFocused: textFocused);
                bool suppressed = false;
                foreach (Func<KeyEventArgs, bool> h in handlers)
                {
                    if (h(args) || args.Handled)
                    {
                        suppressed = true;
                    }
                }

                return suppressed ? 1 : 0;
            }

            if (kind is NmInputKind.MouseDown or NmInputKind.MouseUp or NmInputKind.MouseWheel or NmInputKind.MouseMove)
            {
                Func<MouseEventArgs, bool>[] handlers;
                lock (bridge._phase1Gate)
                {
                    handlers = [.. bridge._mouseCallbacks];
                }

                if (handlers.Length == 0)
                {
                    return 0;
                }

                InputEventKind managedKind = kind switch
                {
                    NmInputKind.MouseDown => InputEventKind.Down,
                    NmInputKind.MouseUp => InputEventKind.Up,
                    NmInputKind.MouseWheel => InputEventKind.Wheel,
                    _ => InputEventKind.Move,
                };
                MouseButton button = (NmMouseButton)ev->MouseButton switch
                {
                    NmMouseButton.Left => MouseButton.Left,
                    NmMouseButton.Right => MouseButton.Right,
                    NmMouseButton.Middle => MouseButton.Middle,
                    NmMouseButton.X1 => MouseButton.X1,
                    NmMouseButton.X2 => MouseButton.X2,
                    _ => MouseButton.None,
                };

                var args = new MouseEventArgs(button, managedKind, ev->MouseX, ev->MouseY, mods, ev->WheelDelta, textFocused);
                bool suppressed = false;
                foreach (Func<MouseEventArgs, bool> h in handlers)
                {
                    if (h(args) || args.Handled)
                    {
                        suppressed = true;
                    }
                }

                return suppressed ? 1 : 0;
            }
        }
        catch
        {
            // Fail-open across Win32 WndProc / StateStack::OnWindowMessage boundary.
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativePreGameCreating(
        byte* nameUtf8,
        byte* leagueUtf8,
        byte* startStateUtf8,
        byte* outStartStateUtf8,
        nuint outCapacity,
        void* userData)
    {
        try
        {
            if (userData is null || outStartStateUtf8 is null || outCapacity == 0)
            {
                return 0;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return 0;
            }

            Func<string, string, string, string?>[] handlers;
            lock (bridge._phase1Gate)
            {
                handlers = [.. bridge._charCreatingCallbacks];
            }

            if (handlers.Length == 0)
            {
                return 0;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            string name = nameUtf8 is not null ? Marshal.PtrToStringUTF8((nint)nameUtf8) ?? string.Empty : string.Empty;
            string league = leagueUtf8 is not null ? Marshal.PtrToStringUTF8((nint)leagueUtf8) ?? string.Empty : string.Empty;
            string currentStartState = startStateUtf8 is not null ? Marshal.PtrToStringUTF8((nint)startStateUtf8) ?? string.Empty : string.Empty;
            string originalStartState = currentStartState;

            foreach (Func<string, string, string, string?> h in handlers)
            {
                string? updated = h(name, league, currentStartState);
                if (!string.IsNullOrEmpty(updated))
                {
                    currentStartState = updated;
                }
            }

            if (string.Equals(currentStartState, originalStartState, StringComparison.Ordinal))
            {
                return 0;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(currentStartState);
            if ((nuint)(utf8.Length + 1) > outCapacity)
            {
                return 0;
            }

            utf8.CopyTo(new Span<byte>(outStartStateUtf8, utf8.Length));
            outStartStateUtf8[utf8.Length] = 0;
            return 1;
        }
        catch
        {
            // Never let managed exceptions unwind across LoginClient::WriteCreateCharacter_0x12.
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativePreGameCreated(byte* nameUtf8, byte* leagueUtf8, ushort resultCode, void* userData)
    {
        try
        {
            if (userData is null)
            {
                return;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            Action<string, string, ushort>[] handlers;
            lock (bridge._phase1Gate)
            {
                handlers = [.. bridge._charCreatedCallbacks];
            }

            if (handlers.Length == 0)
            {
                return;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            string name = nameUtf8 is not null ? Marshal.PtrToStringUTF8((nint)nameUtf8) ?? string.Empty : string.Empty;
            string league = leagueUtf8 is not null ? Marshal.PtrToStringUTF8((nint)leagueUtf8) ?? string.Empty : string.Empty;
            foreach (Action<string, string, ushort> h in handlers)
            {
                h(name, league, resultCode);
            }
        }
        catch
        {
            // Never let managed exceptions unwind across CreateCharacterState::OnCreateResult.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeAreaEvent(int eventKind, NmAreaInfo* areaInfo, void* userData)
    {
        try
        {
            if (userData is null)
            {
                return;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            (Action<AreaInfo> OnEntered, Action<string> OnLeft)[] callbacks;
            lock (bridge._phase1Gate)
            {
                callbacks = [.. bridge._areaLifecycleCallbacks];
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            var kind = (NmAreaEventKind)eventKind;
            if (kind == NmAreaEventKind.Left)
            {
                bridge._clientObjects.Clear();
                bridge._nativeClientObjectHandles.Clear();
            }

            if (callbacks.Length == 0)
            {
                return;
            }

            if (kind == NmAreaEventKind.Entered && areaInfo is not null)
            {
                AreaInfo managedArea = MapAreaInfo(in *areaInfo);
                foreach (var cb in callbacks)
                {
                    cb.OnEntered(managedArea);
                }
            }
            else if (kind == NmAreaEventKind.Left)
            {
                string areaId = areaInfo is not null ? areaInfo->GetAreaId() : string.Empty;
                foreach (var cb in callbacks)
                {
                    cb.OnLeft(areaId);
                }
            }
        }
        catch
        {
            // Never let managed exceptions unwind across native area lifecycle hooks.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeFilterReloaded(int succeeded, NmItemFilterState* filterState, void* userData)
    {
        try
        {
            if (userData is null)
            {
                return;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            Action<bool, string, ItemFilterState?>[] callbacks;
            lock (bridge._phase1Gate)
            {
                callbacks = [.. bridge._filterReloadCallbacks];
            }

            if (callbacks.Length == 0)
            {
                return;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            ItemFilterState? managedState = filterState is not null ? MapItemFilterState(in *filterState) : null;
            string message = succeeded != 0 ? "Item Filter loaded successfully." : "Item Filter failed to load.";
            foreach (var cb in callbacks)
            {
                cb(succeeded != 0, message, managedState);
            }
        }
        catch
        {
            // Never let managed exceptions unwind across ItemFilterManager::NotifyLoaded.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeUiIntEvent(void* control, int value, void* userData)
    {
        try
        {
            if (userData is null)
            {
                return;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is UiIntEventWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.Callback(value);
            }
        }
        catch
        {
            // Exception wall across native UI rich control events.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeTooltipAugment(void* popupControl, NmItemSnapshot* item, int altHeld, void* userData)
    {
        try
        {
            if (userData is null || item is null || item->Present == 0)
            {
                return;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            Func<ItemTooltipContext, IReadOnlyList<TooltipSection>>[] callbacks;
            lock (bridge._phase1Gate)
            {
                callbacks = [.. bridge._tooltipAugmentCallbacks];
            }

            if (callbacks.Length == 0 || bridge._table->TooltipAddItemSection is null)
            {
                return;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            HoveredItemInfo hovered = MapItemSnapshotToHoveredItem(in *item);
            var ctx = new ItemTooltipContext(hovered, altHeld != 0, (nint)popupControl);

            foreach (Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> cb in callbacks)
            {
                IReadOnlyList<TooltipSection>? sections;
                try
                {
                    sections = cb(ctx);
                }
                catch
                {
                    continue;
                }

                if (sections is null)
                {
                    continue;
                }

                foreach (TooltipSection section in sections)
                {
                    if (section?.Lines is null || section.Lines.Count == 0)
                    {
                        continue;
                    }

                    for (int i = 0; i < section.Lines.Count; i++)
                    {
                        TooltipLine line = section.Lines[i];
                        if (string.IsNullOrEmpty(line.Text))
                        {
                            continue;
                        }

                        byte[] lineUtf8 = ToNullTerminatedUtf8(line.Text);
                        int addSep = (i == 0 && section.PrependSeparator) ? 1 : 0;
                        uint rgba = line.RgbaColor != 0 ? line.RgbaColor : TryParseTooltipColorToRgba(line.Color);
                        fixed (byte* pLine = lineUtf8)
                        {
                            bridge._table->TooltipAddItemSection(popupControl, pLine, rgba, addSep);
                        }
                    }
                }
            }
        }
        catch
        {
            // Never let managed exceptions unwind across ItemPopup::Rebuild.
        }
    }

    internal static uint TryParseTooltipColorToRgba(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return 0;
        }

        ReadOnlySpan<char> s = color.AsSpan().Trim();
        if (s.StartsWith('#'))
        {
            ReadOnlySpan<char> hex = s[1..];
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb24))
            {
                return (rgb24 << 8) | 0xFFu;
            }

            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgba32))
            {
                return rgba32;
            }

            return 0;
        }

        if (s.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) && s.EndsWith(')'))
        {
            string[] parts = s[4..^1].ToString().Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 3 &&
                byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r) &&
                byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte g) &&
                byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b))
            {
                return ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | 0xFFu;
            }

            return 0;
        }

        if (s.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase) && s.EndsWith(')'))
        {
            string[] parts = s[5..^1].ToString().Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4 &&
                byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r) &&
                byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte g) &&
                byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b) &&
                byte.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte a))
            {
                return ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
            }

            return 0;
        }

        if (s.StartsWith("argb(", StringComparison.OrdinalIgnoreCase) && s.EndsWith(')'))
        {
            string[] parts = s[5..^1].ToString().Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4 &&
                byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte a) &&
                byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte r) &&
                byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte g) &&
                byte.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b))
            {
                return ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
            }

            return 0;
        }

        ReadOnlySpan<char> named = s;
        if (named.StartsWith("Colours.", StringComparison.OrdinalIgnoreCase))
        {
            named = named["Colours.".Length..];
        }
        else if (named.StartsWith("Colors.", StringComparison.OrdinalIgnoreCase))
        {
            named = named["Colors.".Length..];
        }

        return named.ToString().ToLowerInvariant() switch
        {
            "white" => 0xFFFFFFFFu,
            "normal" => 0xC8C8C8FFu,
            "magic" => 0x8888FFFFu,
            "rare" => 0xFFFF77FFu,
            "unique" => 0xAF6025FFu,
            "currency" => 0xAA9E82FFu,
            "gem" => 0x1BA29BFFu,
            "divination" => 0x0EBCEFFFu,
            "crafted" => 0xB4B4FFFFu,
            "enchanted" or "enchant" => 0xB8DAF2FFu,
            "corrupted" or "red" => 0xD20000FFu,
            "green" => 0x27C446FFu,
            "blue" => 0x8888FFFFu,
            "cyan" => 0x00E5FFFFu,
            "yellow" => 0xFFFF77FFu,
            "orange" => 0xFF9933FFu,
            "gold" => 0xDFCF99FFu,
            "grey" or "gray" => 0x7F7F7FFFu,
            _ => 0u,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeAffinityRoute(NmItemSnapshot* item, int stashKind, NmAffinityRouteResult* outResult, void* userData)
    {
        try
        {
            if (userData is null || item is null || item->Present == 0 || outResult is null)
            {
                return 0;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return 0;
            }

            using var _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            HoveredItemInfo hovered = MapItemSnapshotToHoveredItem(in *item);
            StashKind kind = stashKind == 1 ? StashKind.Guild : StashKind.Personal;
            var ctx = new StashAffinityItemContext(hovered, kind);

            if (stashKind < 0)
            {
                Func<StashAffinityItemContext, uint>[] bitsetCallbacks;
                lock (bridge._phase1Gate)
                {
                    bitsetCallbacks = [.. bridge._affinityBitsetCallbacks];
                }

                uint mask = 0u;
                foreach (Func<StashAffinityItemContext, uint> cb in bitsetCallbacks)
                {
                    try { mask |= cb(ctx); }
                    catch { }
                }

                if (mask == 0u)
                {
                    return 0;
                }

                outResult->StructSize = (uint)sizeof(NmAffinityRouteResult);
                outResult->Action = (int)NmAffinityRouteAction.Stock;
                outResult->TargetCount = 0;
                outResult->StockAffinityBitmask = mask & 0x003FFFFFu;
                return 1;
            }

            Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>>[] routeCallbacks;
            lock (bridge._phase1Gate)
            {
                routeCallbacks = [.. bridge._affinityRouteCallbacks];
            }

            if (routeCallbacks.Length == 0)
            {
                return 0;
            }

            var routes = new List<StashAffinityRoute>();
            bool replaceStock = false;
            foreach (Func<StashAffinityItemContext, IReadOnlyList<StashAffinityRoute>> cb in routeCallbacks)
            {
                try
                {
                    IReadOnlyList<StashAffinityRoute>? matched = cb(ctx);
                    if (matched is not null)
                    {
                        foreach (StashAffinityRoute r in matched)
                        {
                            if (r is not null)
                            {
                                routes.Add(r);
                                if (r.ReplaceStockTargets)
                                {
                                    replaceStock = true;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            if (routes.Count == 0)
            {
                return 0;
            }

            int count = Math.Min(routes.Count, NativeShimConstants.AffinityMaxTargets);
            outResult->StructSize = (uint)sizeof(NmAffinityRouteResult);
            outResult->Action = (int)(replaceStock ? NmAffinityRouteAction.Override : NmAffinityRouteAction.Append);
            outResult->TargetCount = (uint)count;
            outResult->StockAffinityBitmask = 0u;
            for (int i = 0; i < count; i++)
            {
                outResult->SetTarget(i, new NmAffinityTarget
                {
                    TabIndex = routes[i].TabIndex,
                    AffinityId = routes[i].AffinityId,
                    Reserved = 0,
                });
            }

            return 1;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus OnNativeGealBuiltin(
        uint entityId,
        byte* argsJsonUtf8,
        byte* outResultUtf8,
        nuint outCapacity,
        nuint* outLen,
        void* userData)
    {
        try
        {
            if (userData is null)
            {
                return NmStatus.ErrInvalidArg;
            }

            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is not GealBuiltinWrapper wrapper || Volatile.Read(ref wrapper.Bridge._disposed))
            {
                return NmStatus.ErrNotFound;
            }

            using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            string? argsJson = argsJsonUtf8 is not null ? Marshal.PtrToStringUTF8((nint)argsJsonUtf8) : null;
            GealValue[] parsedArgs = DeserializeGealArgumentsJson(argsJson);
            GealValue result = wrapper.Handler(entityId, new GealArguments(parsedArgs));

            if (!wrapper.HasReturn)
            {
                if (outLen is not null)
                {
                    *outLen = 0;
                }

                return NmStatus.Ok;
            }

            byte[] encoded = Encoding.UTF8.GetBytes(SerializeGealValueJson(result));
            if (outLen is not null)
            {
                *outLen = (nuint)encoded.Length;
            }

            if (outResultUtf8 is null || outCapacity < (nuint)(encoded.Length + 1))
            {
                return NmStatus.ErrBufferTooSmall;
            }

            if (encoded.Length > 0)
            {
                encoded.CopyTo(new Span<byte>(outResultUtf8, encoded.Length));
            }

            outResultUtf8[encoded.Length] = 0;
            return NmStatus.Ok;
        }
        catch
        {
            return NmStatus.ErrGameException;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetCreated(uint rulesetId, void* instanceClient, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.OnCreated?.Invoke((nint)instanceClient);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetScriptEvent(uint rulesetId, uint sourceEntityId, byte* eventNameUtf8, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                string evt = eventNameUtf8 is not null ? Marshal.PtrToStringUTF8((nint)eventNameUtf8) ?? string.Empty : string.Empty;
                wrapper.OnScriptEvent?.Invoke(sourceEntityId, evt);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetTick(uint rulesetId, float fixedDt, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.OnTick?.Invoke(fixedDt);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetAreaEntered(uint rulesetId, uint localPlayerEntityId, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                AreaInfo? area = wrapper.Bridge.GetAreaInfo();
                string areaId = area?.AreaId ?? string.Empty;
                uint seed = area?.AreaSeed ?? 0u;
                byte[] active = area is not null
                    ? [.. area.ActiveRulesetIds.Where(id => id <= byte.MaxValue).Select(id => (byte)id)]
                    : [(byte)rulesetId];
                wrapper.OnAreaEntered(new AreaEventArgs(areaId, seed, active, area?.TransitionType ?? AreaTransitionType.Exit) { Area = area });
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetFrame(uint rulesetId, float deltaSeconds, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.OnFrame(deltaSeconds);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetUpdate(uint rulesetId, byte* payload, uint length, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                byte[] copy = new byte[length];
                if (length > 0 && payload is not null)
                {
                    Marshal.Copy((nint)payload, copy, 0, (int)length);
                }

                wrapper.OnRulesetUpdate(copy);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeRulesetAreaLeft(uint rulesetId, void* userData)
    {
        try
        {
            if (userData is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is NativeRulesetWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.OnAreaLeft();
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeCustomUiCreated(byte* kindNameUtf8, void* control, void* userData)
    {
        try
        {
            if (userData is null || control is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is CustomUiControlWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.OnCreated((nint)control);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeCustomUiProperty(void* control, byte* keyUtf8, byte* valueUtf8, void* userData)
    {
        try
        {
            if (userData is null || control is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is CustomUiControlWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                string key = keyUtf8 is not null ? Marshal.PtrToStringUTF8((nint)keyUtf8) ?? string.Empty : string.Empty;
                string value = valueUtf8 is not null ? Marshal.PtrToStringUTF8((nint)valueUtf8) ?? string.Empty : string.Empty;
                wrapper.OnPropertyChanged((nint)control, key, value);
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeCustomUiDestroyed(void* control, void* userData)
    {
        try
        {
            if (userData is null || control is null) return;
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (handle.Target is CustomUiControlWrapper wrapper && !Volatile.Read(ref wrapper.Bridge._disposed))
            {
                using var _ = wrapper.Bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
                wrapper.OnDestroyed((nint)control);
            }
        }
        catch { }
    }

    internal static string NormalizeAndValidateVirtualPath(string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string[] rawSegments = virtualPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in rawSegments)
        {
            if (seg == "..")
            {
                throw new ArgumentException($"Virtual path '{virtualPath}' contains forbidden '..' traversal segment.", nameof(virtualPath));
            }
        }

        return ClientTextEncoding.NormalizeVirtualPath(virtualPath);
    }

    private static byte[] ToNullTerminatedUtf8(string value)
    {
        int len = Encoding.UTF8.GetByteCount(value);
        byte[] buf = new byte[len + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, buf, 0);
        buf[len] = 0;
        return buf;
    }

    private static void EnsureObjectTypeCallOk(NmStatus status, string operation, string metadataPath, string paramName)
    {
        if (status == NmStatus.Ok)
        {
            return;
        }

        if (status == NmStatus.ErrInvalidArg)
        {
            throw new ArgumentException(
                $"Native shim call {operation} rejected invalid metadata path '{metadataPath}': expected an extensionless .ot metadata path (optional .ot suffix), or for PlayEffect an .ao path or bare GEAL function name; other asset extensions (such as .epk) are not supported.",
                paramName);
        }

        if (status == NmStatus.ErrNotFound)
        {
            throw new FileNotFoundException(
                $"Native shim call {operation} could not locate object type metadata '{metadataPath}' (or target entity) in the active file overlay or game bundles.",
                metadataPath);
        }

        EnsureOk(status, operation);
    }

    private static void EnsureOk(NmStatus status, string operation)
    {
        if (status != NmStatus.Ok)
        {
            throw new InvalidOperationException($"Native shim call {operation} failed with status {status} ({(int)status}).");
        }
    }

    /// <inheritdoc/>
    public OverlayState OverlayGetState()
    {
        if (_table->OverlayGetState is null)
        {
            return OverlayState.Empty;
        }

        NmOverlayState st = default;
        if (_table->OverlayGetState(&st) != NmStatus.Ok)
        {
            return OverlayState.Empty;
        }

        return new OverlayState(
            Backend: Enum.IsDefined(typeof(OverlayBackend), st.Backend) ? (OverlayBackend)st.Backend : OverlayBackend.None,
            IsInitialized: st.Initialized != 0,
            IsVisible: st.Visible != 0,
            WantCaptureMouse: st.WantCaptureMouse != 0,
            WantCaptureKeyboard: st.WantCaptureKeyboard != 0,
            WantTextInput: st.WantTextInput != 0,
            HasFailed: st.Failed != 0,
            HasModalAlerts: st.HasModalAlerts != 0,
            DisplayWidth: st.DisplayWidth,
            DisplayHeight: st.DisplayHeight,
            EffectiveScale: st.EffectiveScale > 0.01f ? st.EffectiveScale : 1.0f,
            Fps: st.Fps,
            FrameMs: st.FrameMs,
            TextureCount: st.TextureCount,
            RenderedFrames: st.RenderedFrames,
            WindowHandle: st.Hwnd,
            DroppedEvents: st.DroppedEvents);
    }

    /// <inheritdoc/>
    public void OverlaySetVisible(bool visible)
    {
        if (_table->OverlaySetVisible is not null)
        {
            _table->OverlaySetVisible(visible ? 1 : 0);
        }
    }

    /// <inheritdoc/>
    public void OverlaySetConfig(OverlayConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (_table->OverlaySetConfig is null)
        {
            return;
        }

        byte[]? iniUtf8 = config.IniPath is not null ? ToNullTerminatedUtf8(config.IniPath) : null;
        fixed (byte* pIni = iniUtf8)
        {
            var raw = new NmOverlayConfig
            {
                StructSize = (uint)sizeof(NmOverlayConfig),
                ToggleVk = config.ToggleVirtualKey,
                SnapshotVk = config.SnapshotVirtualKey,
                ScaleOverride = config.ScaleOverride,
                OpaqueBackground = config.OpaqueBackground ? (byte)1 : (byte)0,
                Enabled = config.Enabled ? (byte)1 : (byte)0,
                HasModalAlerts = config.HasModalAlerts ? (byte)1 : (byte)0,
                IniPathUtf8 = pIni,
            };
            _table->OverlaySetConfig(&raw);
        }
    }

    /// <inheritdoc/>
    public bool OverlaySubmitFrame(ReadOnlySpan<byte> commandBytes, ulong frameSequence)
    {
        if (_table->OverlaySubmitFrame is null)
        {
            return false;
        }

        fixed (byte* pCmd = commandBytes)
        {
            return _table->OverlaySubmitFrame(pCmd, (uint)commandBytes.Length, frameSequence) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public int OverlayPollEvents(ref byte[] buffer)
    {
        if (_table->OverlayPollEvents is null)
        {
            return 0;
        }

        uint len = 0;
        NmStatus st;
        fixed (byte* pBuf = buffer)
        {
            st = _table->OverlayPollEvents(pBuf, (uint)buffer.Length, &len);
        }

        if (st == NmStatus.ErrBufferTooSmall && len > 0 && len <= 8u * 1024u * 1024u)
        {
            buffer = new byte[len];
            fixed (byte* pBuf = buffer)
            {
                st = _table->OverlayPollEvents(pBuf, (uint)buffer.Length, &len);
            }
        }

        return st == NmStatus.Ok ? (int)len : 0;
    }

    /// <inheritdoc/>
    public bool OverlayUploadTexture(uint textureId, uint width, uint height, ReadOnlySpan<byte> rgba32)
    {
        if (_table->OverlayUploadTexture is null)
        {
            return false;
        }

        fixed (byte* pPx = rgba32)
        {
            return _table->OverlayUploadTexture(textureId, width, height, pPx) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public void OverlayDestroyTexture(uint textureId)
    {
        if (_table->OverlayDestroyTexture is not null)
        {
            _table->OverlayDestroyTexture(textureId);
        }
    }

    /// <inheritdoc/>
    public bool OverlayRequestScreenshot(bool includeOverlay, out ulong requestId)
    {
        requestId = 0;
        if (Volatile.Read(ref _disposed) || _table->OverlayRequestScreenshot is null)
        {
            return false;
        }

        ulong id = 0;
        if (_table->OverlayRequestScreenshot(includeOverlay ? 1 : 0, &id) != NmStatus.Ok)
        {
            return false;
        }

        requestId = id;
        return id != 0;
    }

    /// <inheritdoc/>
    public bool OverlayTryReadScreenshot(ulong requestId, out uint width, out uint height, out byte[]? rgba)
    {
        width = 0;
        height = 0;
        rgba = null;
        if (Volatile.Read(ref _disposed) || _table->OverlayReadScreenshot is null)
        {
            return true;
        }

        uint w = 0, h = 0, len = 0;
        NmStatus st = _table->OverlayReadScreenshot(requestId, &w, &h, null, 0, &len);
        if (st == NmStatus.ErrNotFound)
        {
            return false;
        }

        if (st == NmStatus.ErrBufferTooSmall && len > 0 && len <= 256u * 1024u * 1024u)
        {
            byte[] buf = new byte[len];
            fixed (byte* pBuf = buf)
            {
                st = _table->OverlayReadScreenshot(requestId, &w, &h, pBuf, len, &len);
            }

            if (st == NmStatus.Ok)
            {
                width = w;
                height = h;
                rgba = buf;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public string? OverlayReadLogs(ref ulong sinceSeq)
    {
        if (_table->OverlayReadLogs is null)
        {
            return null;
        }

        byte[] buf = new byte[32768];
        uint len = 0;
        ulong next = sinceSeq;
        const int maxCap = 4 * 1024 * 1024;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            NmStatus st;
            fixed (byte* pBuf = buf)
            {
                st = _table->OverlayReadLogs(sinceSeq, pBuf, (uint)buf.Length, &len, &next);
            }

            if (st == NmStatus.Ok)
            {
                sinceSeq = next;
                int safeLen = (int)Math.Min(len, (uint)buf.Length);
                return safeLen > 0 ? Encoding.UTF8.GetString(buf, 0, safeLen) : null;
            }

            if (st == NmStatus.ErrBufferTooSmall && buf.Length < maxCap)
            {
                int needed = (int)Math.Min(Math.Max((long)len, (long)buf.Length * 2L), maxCap);
                buf = new byte[needed];
                continue;
            }

            return null;
        }

        return null;
    }

    /// <inheritdoc/>
    public bool OverlaySetWindowMode(OverlayWindowMode mode, int width, int height) =>
        _table->OverlaySetWindowMode is not null &&
        _table->OverlaySetWindowMode((int)mode, width, height) == NmStatus.Ok;

    /// <inheritdoc/>
    public bool OverlaySendInput(OverlaySyntheticInputKind kind, uint code, int x, int y, int delta) =>
        _table->OverlaySendInput is not null &&
        _table->OverlaySendInput((uint)kind, code, x, y, delta) == NmStatus.Ok;
}

internal sealed class NoopDisposable : IDisposable
{
    public static readonly NoopDisposable Instance = new();
    public void Dispose() { }
}

internal sealed class ActionDisposable(Action onDispose) : IDisposable
{
    private Action? _onDispose = onDispose;

    public void Dispose()
    {
        Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
