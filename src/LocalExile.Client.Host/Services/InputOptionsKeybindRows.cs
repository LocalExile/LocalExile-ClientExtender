using System.Runtime.InteropServices;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Shows every <see cref="KeybindRegistry"/> keybind as an extra row in the game's Options &gt; Input list.
/// Rebinding a row there updates the registry (and <c>keybinds.json</c>); "Reset to Defaults" resets them too.
/// </summary>
/// <remarks>
/// The game's action table has exactly 69 entries (<c>g_Actions</c>), so mod rows are appended as virtual
/// actions 69+ only while the panel builds its rows. Builds whose address library lacks any of the
/// <see cref="Symbols"/> (3.29.3c today) keep the feature off.
/// </remarks>
internal sealed unsafe class InputOptionsKeybindRows : IDisposable
{
    private const int VanillaCount = 69;
    private const int ActionSize = 0x38;
    private const int BindingSize = 12; // { u32 action, u32 vk, u32 modifierVk }

    private const string ActionsSymbol = "items.input_actions_table";
    private const string ActionLabelSymbol = "items.input_action_label";
    private const string BuildRowsSymbol = "ui.input_panel_build_rows";
    private const string RowBoundsCheckSymbol = "patch.input_panel_row_bounds_check";
    private const string CaptureKeySymbol = "ui.input_panel_capture_key";
    private const string ResetDefaultsSymbol = "ui.input_panel_reset_defaults";
    private const string RefreshRowsSymbol = "ui.input_panel_refresh_rows";
    private const string RowVtableSymbol = "ui.vtable_input_binding_row";
    private const string OptionsInstanceSymbol = "items.options_singleton_get";
    private const string WStringAssignSymbol = "runtime.wstring_assign";

    internal static readonly string[] Symbols =
    [
        ActionsSymbol, ActionLabelSymbol, BuildRowsSymbol, RowBoundsCheckSymbol, CaptureKeySymbol,
        ResetDefaultsSymbol, RefreshRowsSymbol, RowVtableSymbol, OptionsInstanceSymbol, WStringAssignSymbol,
    ];

    private const int RowVtableSetEnabled = 10;
    private const int OptionsDefaults = 1320; // vector<Binding> default bindings in Options
    private const int PanelCapturing = 968;   // bool
    private const int PanelCaptureRow = 960;  // u64 row index
    private const int PanelKeys = 936;        // vector<{u32 vk, u32 modifierVk}> one per row
    private const int RowIndex = 472;         // u16 row index

    // jnb past the hidden-row check instead of to the throw; the displacement fits the pinned bytes of the site.
    private static readonly byte[] BoundsCheckPatched = [0x0F, 0x83, 0x67, 0x00, 0x00, 0x00];

    private readonly INativeBridge _bridge;
    private readonly IAddressLibrary _addresses;
    private readonly KeybindRegistry _keybinds;
    private readonly InputService? _input;
    private readonly Action<string, string, string> _log;
    private readonly nint _actions, _boundsCheck, _optionsInstance, _wstringAssign, _refreshRows;
    private readonly byte[] _boundsCheckOriginal;
    private readonly List<ulong> _hooks = [];
    private bool _patched;

    // Rows shown in the last BuildRows call, in row order (row 69 + i).
    private KeybindEntry[] _rows = [];
    private readonly Stack<Swap?> _swaps = new();

    private sealed record Swap(nint Vector, ulong Begin, ulong End, ulong Cap, nint Buffer,
        nint Defaults, ulong DefaultsBegin, ulong DefaultsEnd, ulong DefaultsCap, nint DefaultsBuffer);

    private InputOptionsKeybindRows(
        INativeBridge bridge,
        IAddressLibrary addresses,
        KeybindRegistry keybinds,
        Action<string, string, string> log,
        InputService? input = null)
    {
        _bridge = bridge;
        _addresses = addresses;
        _keybinds = keybinds;
        _input = input;
        _log = log;
        _actions = addresses.ResolveAddress(ActionsSymbol);
        _boundsCheck = addresses.ResolveAddress(RowBoundsCheckSymbol);
        _optionsInstance = addresses.ResolveAddress(OptionsInstanceSymbol);
        _wstringAssign = addresses.ResolveAddress(WStringAssignSymbol);
        _refreshRows = addresses.ResolveAddress(RefreshRowsSymbol);
        _boundsCheckOriginal = Convert.FromHexString(ExpectedBytes(RowBoundsCheckSymbol));
    }

    /// <summary>Installs the hooks when the address library resolves every needed symbol; returns <c>null</c> otherwise or on simulated bridges.</summary>
    public static InputOptionsKeybindRows? TryInstall(
        INativeBridge bridge,
        IAddressLibrary addresses,
        KeybindRegistry keybinds,
        Action<string, string, string> log,
        InputService? input = null)
    {
        if (bridge is not NativeShimBridge || addresses.ImageBase == 0)
        {
            return null;
        }

        if (Symbols.FirstOrDefault(name => !addresses.TryResolveAddress(name, out _)) is { } missing)
        {
            log("INFO", "keybinds", $"Options > Input mod keybind rows are off: {missing} is not verified on {addresses.BuildVersion}.");
            return null;
        }

        InputOptionsKeybindRows rows = new(bridge, addresses, keybinds, log, input);
        try
        {
            rows.Install();
            log("INFO", "keybinds", "Mod keybinds are listed in Options > Input.");
            return rows;
        }
        catch (Exception ex)
        {
            log("WARN", "keybinds", $"Options > Input mod keybind rows disabled: {ex.Message}");
            rows.Dispose();
            return null;
        }
    }

    private string ExpectedBytes(string symbol) =>
        _addresses.TryGetEntry(symbol, out AddressEntry? entry) && entry?.ExpectedBytes is { Length: > 0 } bytes
            ? bytes
            : throw new InvalidOperationException($"{symbol} has no pinned bytes");

    private ulong HookCode(string symbol, HookPhase phase, Action<HookContext> callback) =>
        _bridge.InstallInlineHookChainAt(_addresses.ResolveAddress(symbol), ExpectedBytes(symbol), phase, 0, callback);

    private void Install()
    {
        // Check the patch site before hooking anything so a mismatched build changes nothing.
        // The image base can be fake (test hosts, mock ABI tables): only read executable image memory.
        byte* site = (byte*)_boundsCheck;
        if (!IsExecutableImage(site, _boundsCheckOriginal.Length) ||
            !new ReadOnlySpan<byte>(site, _boundsCheckOriginal.Length).SequenceEqual(_boundsCheckOriginal))
        {
            throw new InvalidOperationException("unexpected bytes at the Input panel row check");
        }

        _hooks.Add(HookCode(BuildRowsSymbol, HookPhase.Pre, BeforeBuildRows));
        _hooks.Add(HookCode(BuildRowsSymbol, HookPhase.Post, AfterBuildRows));
        _hooks.Add(HookCode(ActionLabelSymbol, HookPhase.Pre, BeforeActionLabel));
        _hooks.Add(HookCode(CaptureKeySymbol, HookPhase.Pre, BeforeCaptureKey));
        _hooks.Add(HookCode(ResetDefaultsSymbol, HookPhase.Pre, BeforeResetDefaults));
        _hooks.Add(_bridge.InstallVtableHookChain(_addresses.ResolveAddress(RowVtableSymbol), RowVtableSetEnabled, HookPhase.Pre, 0, BeforeRowSetEnabled));

        Patch(BoundsCheckPatched);
        _patched = true;
    }

    // Appends the mod rows to the binding list and the defaults while the panel builds its rows.
    private void BeforeBuildRows(HookContext ctx)
    {
        try
        {
            KeybindEntry[] rows = [.. _keybinds.Entries.OrderBy(e => e.Id, StringComparer.Ordinal)];
            _rows = rows;
            nint vector = (nint)ctx.Args[1];
            ulong* v = (ulong*)vector;
            nint options = (nint)_bridge.InvokeNativeEx(_optionsInstance, []).AsIntPtr;
            ulong* d = (ulong*)(options + OptionsDefaults);
            if (rows.Length == 0 || (v[1] - v[0]) / BindingSize != VanillaCount || (d[1] - d[0]) / BindingSize != VanillaCount)
            {
                _swaps.Push(null);
                return;
            }

            int bytes = (VanillaCount + rows.Length) * BindingSize;
            nint buffer = (nint)NativeMemory.AllocZeroed((nuint)bytes);
            nint defaults = (nint)NativeMemory.AllocZeroed((nuint)bytes);
            Buffer.MemoryCopy((void*)v[0], (void*)buffer, bytes, VanillaCount * BindingSize);
            Buffer.MemoryCopy((void*)d[0], (void*)defaults, bytes, VanillaCount * BindingSize);
            for (int i = 0; i < rows.Length; i++)
            {
                WriteBinding(buffer, VanillaCount + i, rows[i].CurrentChord);
                WriteBinding(defaults, VanillaCount + i, rows[i].DefaultChord);
            }

            Swap swap = new(vector, v[0], v[1], v[2], buffer, (nint)d, d[0], d[1], d[2], defaults);
            v[0] = (ulong)buffer;
            v[1] = v[2] = (ulong)(buffer + bytes);
            d[0] = (ulong)defaults;
            d[1] = d[2] = (ulong)(defaults + bytes);
            _swaps.Push(swap);
        }
        catch (Exception ex)
        {
            _log("ERROR", "keybinds", $"Adding mod rows to Options > Input failed: {ex.Message}");
            _swaps.Push(null);
        }
    }

    private void AfterBuildRows(HookContext ctx)
    {
        if (_swaps.Count == 0 || _swaps.Pop() is not { } swap)
        {
            return;
        }

        ulong* v = (ulong*)swap.Vector;
        v[0] = swap.Begin;
        v[1] = swap.End;
        v[2] = swap.Cap;
        ulong* d = (ulong*)swap.Defaults;
        d[0] = swap.DefaultsBegin;
        d[1] = swap.DefaultsEnd;
        d[2] = swap.DefaultsCap;
        NativeMemory.Free((void*)swap.Buffer);
        NativeMemory.Free((void*)swap.DefaultsBuffer);
    }

    // Row labels: the panel asks for &g_Actions[action]; actions 69+ are ours.
    private void BeforeActionLabel(HookContext ctx)
    {
        long index = ((long)ctx.Args[0] - (long)_actions) / ActionSize;
        if (index < VanillaCount || index >= VanillaCount + _rows.Length)
        {
            return;
        }

        nint output = (nint)ctx.Args[1];
        ulong* s = (ulong*)output;
        s[0] = s[1] = s[2] = 0;
        s[3] = 7; // empty small-string wstring
        KeybindEntry row = _rows[index - VanillaCount];
        string text = FormatDisplayLabel(row);
        nint chars = Marshal.StringToHGlobalUni(text);
        try
        {
            _bridge.InvokeNativeEx(_wstringAssign,
                [NativeCallArgument.FromInt(output), NativeCallArgument.FromInt(chars), NativeCallArgument.FromInt(text.Length)]);
        }
        finally
        {
            Marshal.FreeHGlobal(chars);
        }

        ctx.ReturnValue = (ulong)output;
        ctx.SkipOriginal = true;
    }

    // The panel enables a row from g_Actions[action].rebindable, which does not exist for our rows.
    private void BeforeRowSetEnabled(HookContext ctx)
    {
        int row = *(ushort*)((nint)ctx.Args[0] + RowIndex);
        if (row >= VanillaCount && row < VanillaCount + _rows.Length)
        {
            ctx.Args[1] = 1;
        }
    }

    // The key pressed after clicking a mod row: store it in the registry instead of the game config.
    private void BeforeCaptureKey(HookContext ctx)
    {
        nint panel = (nint)ctx.Args[0];
        long row = *(long*)(panel + PanelCaptureRow);
        if (*(byte*)(panel + PanelCapturing) == 0 || row < VanillaCount || row >= VanillaCount + _rows.Length)
        {
            return;
        }

        ctx.SkipOriginal = true;
        *(byte*)ctx.Args[3] = 1;
        *(byte*)(panel + PanelCapturing) = 0;
        int vk = (int)ctx.Args[1];
        int modifier = (int)ctx.Args[2];
        // Same keys the game refuses for its own actions.
        if (vk is 0 or 27 || (vk == 1 && modifier == 0) || (modifier == 18 && vk is 115 or 13) || (modifier == 16 && vk == 121))
        {
            return;
        }

        KeybindEntry entry = _rows[row - VanillaCount];
        KeyModifiers extraModifiers = _input?.ActiveModifiers ?? KeyModifiers.None;
        KeyChord chord = ToChord(vk, modifier, extraModifiers);
        if (!_keybinds.Rebind(entry.Id, chord, out _))
        {
            return;
        }

        // Keep our cached row snapshot aligned with the newly rebound multi-modifier chord.
        _rows[row - VanillaCount] = entry with { CurrentChord = chord };
        _log("INFO", "keybinds", $"Options > Input: '{entry.Id}' bound to {chord}.");
        _bridge.InvokeNativeEx(_refreshRows, [NativeCallArgument.FromInt(panel + 664)]);
    }

    private void BeforeResetDefaults(HookContext ctx)
    {
        foreach (KeybindEntry entry in _keybinds.Entries)
        {
            _keybinds.ResetBinding(entry.Id);
        }
    }

    private static void WriteBinding(nint buffer, int action, KeyChord chord)
    {
        uint* b = (uint*)(buffer + action * BindingSize);
        (int vk, int modifier) = ToGame(chord);
        b[0] = (uint)action;
        b[1] = (uint)vk;
        b[2] = (uint)modifier;
    }

    // The game stores one key plus at most one modifier key (16 Shift, 17 Ctrl, 18 Alt).
    internal static (int Vk, int Modifier) ToGame(KeyChord chord)
    {
        int vk = chord.MouseButton switch
        {
            MouseButton.Left => 1,
            MouseButton.Right => 2,
            MouseButton.Middle => 4,
            MouseButton.X1 => 5,
            MouseButton.X2 => 6,
            _ => chord.VirtualKey,
        };
        int modifier = chord.Modifiers.HasFlag(KeyModifiers.Control) ? 17
            : chord.Modifiers.HasFlag(KeyModifiers.Shift) ? 16
            : chord.Modifiers.HasFlag(KeyModifiers.Alt) ? 18
            : 0;
        return (vk, modifier);
    }

    internal static bool RequiresExtendedLabel(KeyChord chord)
    {
        if (chord.MouseButton is MouseButton.WheelUp or MouseButton.WheelDown)
        {
            return true;
        }

        int modCount = (chord.Modifiers.HasFlag(KeyModifiers.Control) ? 1 : 0)
            + (chord.Modifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0)
            + (chord.Modifiers.HasFlag(KeyModifiers.Alt) ? 1 : 0);
        return modCount > 1;
    }

    internal static string FormatDisplayLabel(KeybindEntry entry) =>
        RequiresExtendedLabel(entry.CurrentChord)
            ? $"{entry.DisplayName} [{entry.CurrentChord}]"
            : entry.DisplayName;

    internal static KeyChord ToChord(int vk, int modifier, KeyModifiers extraModifiers = KeyModifiers.None)
    {
        KeyModifiers modifiers = modifier switch
        {
            16 => KeyModifiers.Shift,
            17 => KeyModifiers.Control,
            18 => KeyModifiers.Alt,
            _ => KeyModifiers.None,
        };
        modifiers |= extraModifiers;
        return vk switch
        {
            1 => KeyChord.FromMouse(MouseButton.Left, modifiers),
            2 => KeyChord.FromMouse(MouseButton.Right, modifiers),
            4 => KeyChord.FromMouse(MouseButton.Middle, modifiers),
            5 => KeyChord.FromMouse(MouseButton.X1, modifiers),
            6 => KeyChord.FromMouse(MouseButton.X2, modifiers),
            _ => KeyChord.FromKey(vk, modifiers),
        };
    }

    private void Patch(byte[] bytes)
    {
        if (!WriteCode((byte*)_boundsCheck, bytes))
        {
            _log("WARN", "keybinds", "The Input panel row check was changed, but its page stays writable.");
        }
    }

    /// <summary>
    /// Changes code bytes; throws before writing when the page cannot be made writable. False when the bytes are written but
    /// the page's protection could not be put back.
    /// </summary>
    internal static bool WriteCode(byte* address, byte[] bytes)
    {
        if (!VirtualProtect((nint)address, (nuint)bytes.Length, 0x40, out uint old))
        {
            throw new InvalidOperationException($"VirtualProtect failed ({Marshal.GetLastPInvokeError()})");
        }

        bytes.CopyTo(new Span<byte>(address, bytes.Length));
        bool restored = VirtualProtect((nint)address, (nuint)bytes.Length, old, out _);
        FlushInstructionCache(GetCurrentProcess(), (nint)address, (nuint)bytes.Length);
        return restored;
    }

    public void Dispose()
    {
        foreach (ulong hook in _hooks)
        {
            _bridge.RemoveHook(hook);
        }

        _hooks.Clear();
        if (_patched)
        {
            Patch(_boundsCheckOriginal);
            _patched = false;
        }
    }

    internal static bool IsExecutableImage(byte* address, int length)
    {
        const uint MemCommit = 0x1000, MemImage = 0x1000000;
        const uint ExecuteAny = 0x10 | 0x20 | 0x40 | 0x80; // PAGE_EXECUTE, _READ, _READWRITE, _WRITECOPY
        const uint PageGuard = 0x100;
        if (VirtualQuery((nint)address, out MemoryBasicInformation info, (nuint)sizeof(MemoryBasicInformation)) == 0)
        {
            return false;
        }

        return info.State == MemCommit && info.Type == MemImage && (info.Protect & ExecuteAny) != 0
            && (info.Protect & PageGuard) == 0
            && (nuint)address + (nuint)length <= (nuint)info.BaseAddress + info.RegionSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32")]
    private static extern nuint VirtualQuery(nint address, out MemoryBasicInformation info, nuint length);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualProtect(nint address, nuint size, uint newProtect, out uint oldProtect);

    [DllImport("kernel32")]
    private static extern bool FlushInstructionCache(nint process, nint address, nuint size);

    [DllImport("kernel32")]
    private static extern nint GetCurrentProcess();
}
