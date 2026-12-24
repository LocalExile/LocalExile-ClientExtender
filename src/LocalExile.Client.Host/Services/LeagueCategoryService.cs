using System.Buffers.Binary;
using System.Runtime.InteropServices;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Gives single parts of the client another league category than the instance's. The client keeps one category per
/// instance (world +0xd0, set by S→C 0x1d) and compares it in place, so the comparing instructions of a use are pointed at a
/// private value while an override is live, and get their own bytes back when the last one ends. The game runs its frame as
/// jobs on several threads, so <see cref="INativeBridge.PatchCode"/> changes a use's instructions together with the other
/// threads suspended; any thread may ask for it. After a change that fails three times, or for good, the service is off.
/// </summary>
public sealed unsafe class LeagueCategoryService : ILeagueCategoryService, IDisposable
{
    internal static readonly IReadOnlyDictionary<LeagueCategoryUse, string[]> Symbols =
        new Dictionary<LeagueCategoryUse, string[]>
        {
            [LeagueCategoryUse.SentinelPanel] =
            [
                "patch.league_category_sentinel_open_panel", "patch.league_category_sentinel_open_quick_menu",
                "patch.league_category_sentinel_inventory", "patch.league_category_sentinel_panel_key",
            ],
            [LeagueCategoryUse.LeagueContent] =
            [
                "patch.league_category_party_travel", "patch.league_category_quest_list_a",
                "patch.league_category_quest_list_b", "patch.league_category_quest_list_c",
                "patch.league_category_map_pins", "patch.league_category_quest_strip_a",
                "patch.league_category_quest_strip_b",
            ],
        };

    internal readonly record struct Instruction(nint Address, byte[] Original);

    private sealed class Use(nint cell, CodePatch[] redirect)
    {
        public nint Cell { get; } = cell;
        public CodePatch[] Redirect { get; } = redirect;
        public CodePatch[] Restore { get; } = [.. redirect.Select(p => new CodePatch(p.Address, p.Bytes, p.Expected))];
        public bool Redirected { get; set; }
        public List<Handle> Live { get; } = [];
    }

    private readonly object _sync = new();
    private readonly Dictionary<LeagueCategoryUse, Use> _uses = [];
    private readonly Action<IReadOnlyList<CodePatch>> _patch;
    private readonly Action<string, string, string> _log;
    private readonly HashSet<(LeagueCategoryUse, string, string)> _conflicts = [];
    private volatile bool _failed, _disposed;

    public LeagueCategoryService(INativeBridge bridge, IAddressLibrary addresses, Action<string, string, string> log)
        : this(bridge.PatchCode, log)
    {
        if (bridge is not NativeShimBridge || addresses.ImageBase == 0)
        {
            return;
        }

        if (!bridge.SupportsCodePatches)
        {
            log("INFO", "league", "League category overrides are off: the native shim is older than this host, or this is Wine/Proton.");
            return;
        }

        if (addresses.ImageBase != bridge.ImageBase)
        {
            log("WARN", "league", "League category overrides are off: the address library is for another image base.");
            return;
        }

        if (Symbols.Values.SelectMany(names => names).FirstOrDefault(name => !addresses.TryResolveAddress(name, out _)) is { } missing)
        {
            log("INFO", "league", $"League category overrides are off: {missing} is not verified on {addresses.BuildVersion}.");
            return;
        }

        nint page = 0;
        try
        {
            Dictionary<LeagueCategoryUse, Instruction[]> code = Symbols.ToDictionary(
                pair => pair.Key, pair => pair.Value.Select(name => ReadInstruction(addresses, name, ReadCode)).ToArray());
            // Once in use the page is never freed: a redirected instruction must not outlive the value it reads.
            page = AllocateNear(addresses.ImageBase);
            Add(code, page);
        }
        catch (Exception ex)
        {
            if (page != 0)
            {
                VirtualFree(page, 0, 0x8000); // MEM_RELEASE; no instruction reads it yet
            }

            log("WARN", "league", $"League category overrides are off: {ex.Message}");
        }
    }

    /// <summary>For tests: the instructions, the memory for one value per use and the code patcher are the caller's.</summary>
    internal LeagueCategoryService(IReadOnlyDictionary<LeagueCategoryUse, Instruction[]> code, nint cells,
        Action<IReadOnlyList<CodePatch>> patch, Action<string, string, string> log)
        : this(patch, log) => Add(code, cells);

    private LeagueCategoryService(Action<IReadOnlyList<CodePatch>> patch, Action<string, string, string> log)
    {
        _patch = patch;
        _log = log;
    }

    private void Add(IReadOnlyDictionary<LeagueCategoryUse, Instruction[]> code, nint cells)
    {
        Dictionary<LeagueCategoryUse, Use> uses = [];
        foreach ((LeagueCategoryUse use, Instruction[] instructions) in code)
        {
            nint cell = cells + uses.Count * sizeof(int);
            uses[use] = new Use(cell, [.. instructions.Select(i => new CodePatch(i.Address, i.Original, Redirect(i.Original, i.Address, cell)))]);
        }

        foreach ((LeagueCategoryUse use, Use value) in uses)
        {
            _uses[use] = value;
        }
    }

    public bool IsAvailable => _uses.Count > 0 && !_failed && !_disposed;

    public IDisposable Override(LeagueCategoryUse use, int category)
    {
        IDisposable nothing = NullLeagueCategoryService.Instance.Override(use, category); // checks the arguments
        return TryOverride(use, category, "host") ?? nothing;
    }

    /// <summary>An override of valid arguments for the mod <paramref name="owner"/>; null while the service is off.</summary>
    internal IDisposable? TryOverride(LeagueCategoryUse use, int category, string owner)
    {
        List<string>? warnings = null;
        List<string>? errors = null;
        Handle handle;
        lock (_sync)
        {
            if (!IsAvailable)
            {
                return null;
            }

            List<Handle> live = _uses[use].Live;
            foreach (Handle other in live.Where(other => other.Owner != owner).GroupBy(other => other.Owner).Select(mod => mod.Last()))
            {
                if (other.Category != category &&
                    _conflicts.Add(string.CompareOrdinal(owner, other.Owner) < 0 ? (use, owner, other.Owner) : (use, other.Owner, owner)))
                {
                    warnings ??= [];
                    warnings.Add($"{owner} overrides the league category of {use} with {category} while {other.Owner} " +
                        $"has it at {other.Category}: the newest override applies.");
                }
            }

            handle = new(this, use, category, owner);
            live.Add(handle);
            Apply(_uses[use], ref errors);
        }

        LogAll("WARN", warnings);
        LogAll("ERROR", errors);

        return handle;
    }

    private void End(Handle handle)
    {
        List<string>? errors = null;
        lock (_sync)
        {
            if (_uses.TryGetValue(handle.Use, out Use? use) && use.Live.Remove(handle))
            {
                Apply(use, ref errors);
            }
        }

        LogAll("ERROR", errors);
    }

    // Brings the client's code in line with a use's live overrides.
    private void Apply(Use use, ref List<string>? errors)
    {
        if (_failed)
        {
            RestoreAll(ref errors);
            return;
        }

        bool redirect = use.Live.Count > 0;
        if (redirect)
        {
            Volatile.Write(ref *(int*)use.Cell, use.Live[^1].Category);
        }

        if (!Patch(use, redirect, ref errors))
        {
            // Off as a whole. A use that cannot be restored keeps reading its last value, which stays valid, and is tried
            // again when another override ends and in Dispose.
            _failed = true;
            RestoreAll(ref errors, except: use);
        }
    }

    private void RestoreAll(ref List<string>? errors, Use? except = null)
    {
        foreach (Use use in _uses.Values)
        {
            if (use != except)
            {
                Patch(use, redirect: false, ref errors);
            }
        }
    }

    private bool Patch(Use use, bool redirect, ref List<string>? errors)
    {
        if (use.Redirected == redirect)
        {
            return true;
        }

        for (int attempt = 1; ; attempt++) // suspending the client's threads can fail once and work the next time
        {
            try
            {
                _patch(redirect ? use.Redirect : use.Restore);
                use.Redirected = redirect;
                return true;
            }
            catch (InvalidOperationException ex) when (attempt < 3 && ex is not CodePatchException { CanPass: false })
            {
            }
            catch (InvalidOperationException ex)
            {
                (errors ??= []).Add($"The client's league category checks were not {(redirect ? "redirected" : "restored")}: {ex.Message}");
                return false;
            }
        }
    }

    private void LogAll(string level, List<string>? messages)
    {
        if (messages is null)
        {
            return;
        }

        foreach (string message in messages)
        {
            try
            {
                _log(level, "league", message);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        List<string>? errors = null;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (Use use in _uses.Values)
            {
                use.Live.Clear();
            }

            RestoreAll(ref errors);
        }

        LogAll("ERROR", errors);
    }

    /// <summary>The instruction at a symbol, when <paramref name="read"/> finds the pinned bytes there.</summary>
    internal static Instruction ReadInstruction(IAddressLibrary addresses, string name, Func<nint, int, byte[]?> read)
    {
        nint address = addresses.ResolveAddress(name);
        byte[] original = addresses.TryGetEntry(name, out AddressEntry? entry) && entry?.ExpectedBytes is { Length: > 0 } hex
            ? Convert.FromHexString(hex)
            : throw new InvalidOperationException($"{name} has no pinned bytes");
        if (read(address, original.Length) is not { } now || !now.AsSpan().SequenceEqual(original))
        {
            throw new InvalidOperationException($"unexpected bytes at {name}");
        }

        return new Instruction(address, original);
    }

    private static byte[]? ReadCode(nint address, int length) =>
        InputOptionsKeybindRows.IsExecutableImage((byte*)address, length)
            ? new ReadOnlySpan<byte>((void*)address, length).ToArray()
            : null;

    /// <summary>
    /// The instruction <c>op ..., [reg+disp32]</c> (a 32-bit <c>cmp</c> or <c>mov</c>, with an optional REX prefix) reading
    /// <paramref name="cell"/> through <c>[rip+disp32]</c> instead: same length, operation, register and immediate.
    /// </summary>
    internal static byte[] Redirect(ReadOnlySpan<byte> original, nint address, nint cell)
    {
        const int OpcodeAndOperand = 6;
        int opcode = original.Length > 0 && original[0] >> 4 == 4 ? 1 : 0; // after a REX prefix
        int immediate = original.Length > opcode ? original[opcode] switch
        {
            0x39 or 0x3B or 0x8B => 0, // cmp [m], r; cmp r, [m]; mov r, [m]
            0x83 => 1,                 // cmp [m], imm8 (reg field 7, checked below)
            _ => -1,
        } : -1;
        if (immediate < 0 || (opcode == 1 && (original[0] & 8) != 0) || // REX.W would read past the 32-bit value
            original.Length != opcode + OpcodeAndOperand + immediate ||
            original[opcode + 1] >> 6 != 2 || (original[opcode + 1] & 7) == 4 ||
            (immediate == 1 && (original[opcode + 1] >> 3 & 7) != 7))
        {
            throw new InvalidOperationException("not a 32-bit instruction with a [reg+disp32] operand");
        }

        long displacement = (long)cell - ((long)address + original.Length);
        if (displacement is < int.MinValue or > int.MaxValue)
        {
            throw new InvalidOperationException("the value is out of the instruction's reach");
        }

        byte[] redirected = original.ToArray();
        if (opcode == 1)
        {
            redirected[0] &= 0xFC; // REX.X and REX.B extend the base register that goes away
        }

        redirected[opcode + 1] = (byte)(original[opcode + 1] & 0x38 | 5); // mod 00, rm 101: rip-relative
        BinaryPrimitives.WriteInt32LittleEndian(redirected.AsSpan(opcode + 2), (int)displacement);
        return redirected;
    }

    // A page next to the image, close enough for a 32-bit displacement from anywhere in it (Redirect checks each one).
    private static nint AllocateNear(nint imageBase)
    {
        const long Granularity = 0x10000, Reach = 0x60000000;
        const uint CommitReserve = 0x3000, ReadWrite = 0x04;
        foreach (long step in new[] { -Granularity, Granularity })
        {
            for (long away = step; Math.Abs(away) < Reach && (long)imageBase + away > Granularity; away += step)
            {
                nint page = VirtualAlloc((nint)((long)imageBase + away), 0x1000, CommitReserve, ReadWrite);
                if (page != 0)
                {
                    return page;
                }
            }
        }

        throw new InvalidOperationException("no free memory near the game's image");
    }

    private sealed class Handle(LeagueCategoryService service, LeagueCategoryUse use, int category, string owner) : IDisposable
    {
        public LeagueCategoryUse Use { get; } = use;
        public int Category { get; } = category;
        public string Owner { get; } = owner;
        public void Dispose() => service.End(this);
    }

    [DllImport("kernel32")]
    private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protect);

    [DllImport("kernel32")]
    private static extern bool VirtualFree(nint address, nuint size, uint type);
}
