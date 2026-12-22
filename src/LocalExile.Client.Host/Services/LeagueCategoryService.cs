using System.Buffers.Binary;
using System.Runtime.InteropServices;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Gives single parts of the client another league category than the instance's. The client keeps one category per
/// instance (world +0xd0, set by S→C 0x1d) and compares it in place, so the comparing instructions of a use are pointed at a
/// private value while an override is live, and get their own bytes back when the last one ends. Those instructions run on
/// the game thread, so their bytes change only there: a change asked for elsewhere (a mod unloading off the game thread)
/// waits for its next drain.
/// </summary>
public sealed unsafe class LeagueCategoryService : ILeagueCategoryService, IDisposable
{
    private const int MinCategory = 1, MaxCategory = 60;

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

    private sealed class Site(Instruction code, byte[] redirected)
    {
        public nint Address { get; } = code.Address;
        public byte[] Original { get; } = code.Original;
        public byte[] Redirected { get; } = redirected;
        public bool Patched { get; set; }
    }

    private sealed class Use(nint cell, Site[] sites)
    {
        public nint Cell { get; } = cell;
        public Site[] Sites { get; } = sites;
        public List<Handle> Live { get; } = [];
    }

    private readonly object _sync = new();
    private readonly Dictionary<LeagueCategoryUse, Use> _uses = [];
    private readonly INativeBridge _bridge;
    private readonly Action<nint, byte[]> _write;
    private readonly Action<string, string, string> _log;
    private bool _failed, _disposed;

    public LeagueCategoryService(INativeBridge bridge, IAddressLibrary addresses, Action<string, string, string> log)
        : this(bridge, static (address, bytes) => InputOptionsKeybindRows.WriteCode((byte*)address, bytes), log)
    {
        if (bridge is not NativeShimBridge || addresses.ImageBase == 0)
        {
            return;
        }

        if (Symbols.Values.SelectMany(names => names).FirstOrDefault(name => !addresses.TryResolveAddress(name, out _)) is { } missing)
        {
            log("INFO", "league", $"League category overrides are off: {missing} is not verified on {addresses.BuildVersion}.");
            return;
        }

        try
        {
            Dictionary<LeagueCategoryUse, Instruction[]> code = Symbols.ToDictionary(
                pair => pair.Key, pair => pair.Value.Select(name => ReadInstruction(addresses, name)).ToArray());
            // The page is never freed: a redirected instruction must not outlive the value it reads.
            Add(code, AllocateNear(addresses.ImageBase));
        }
        catch (Exception ex)
        {
            log("WARN", "league", $"League category overrides are off: {ex.Message}");
        }
    }

    /// <summary>For tests: the instructions, the memory for one value per use and the code writer are the caller's.</summary>
    internal LeagueCategoryService(INativeBridge bridge, IReadOnlyDictionary<LeagueCategoryUse, Instruction[]> code, nint cells,
        Action<nint, byte[]> write, Action<string, string, string> log)
        : this(bridge, write, log) => Add(code, cells);

    private LeagueCategoryService(INativeBridge bridge, Action<nint, byte[]> write, Action<string, string, string> log)
    {
        _bridge = bridge;
        _write = write;
        _log = log;
    }

    private void Add(IReadOnlyDictionary<LeagueCategoryUse, Instruction[]> code, nint cells)
    {
        Dictionary<LeagueCategoryUse, Use> uses = [];
        foreach ((LeagueCategoryUse use, Instruction[] instructions) in code)
        {
            nint cell = cells + uses.Count * sizeof(int);
            uses[use] = new Use(cell, [.. instructions.Select(i => new Site(i, Redirect(i.Original, i.Address, cell)))]);
        }

        foreach ((LeagueCategoryUse use, Use value) in uses)
        {
            _uses[use] = value;
        }
    }

    public bool IsAvailable => _uses.Count > 0 && !_failed && !_disposed;

    public IDisposable Override(LeagueCategoryUse use, int category)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(category, MinCategory);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(category, MaxCategory);
        if (!Enum.IsDefined(use))
        {
            throw new ArgumentOutOfRangeException(nameof(use));
        }

        lock (_sync)
        {
            if (!IsAvailable)
            {
                return NullLeagueCategoryService.Instance.Override(use, category);
            }

            Handle handle = new(this, use, category);
            _uses[use].Live.Add(handle);
            Request(use);
            return handle;
        }
    }

    private void End(Handle handle)
    {
        lock (_sync)
        {
            if (_uses.TryGetValue(handle.Use, out Use? use) && use.Live.Remove(handle))
            {
                Request(handle.Use);
            }
        }
    }

    // Brings the client's code in line with the live overrides, on the game thread.
    private void Request(LeagueCategoryUse key)
    {
        if (_bridge.IsOnGameThread)
        {
            Apply(key);
        }
        else if (!_bridge.EnqueueGameThread(() => { lock (_sync) { Apply(key); } }))
        {
            // Nothing is written from another thread; the redirected instructions keep reading a valid value.
            _log("WARN", "league", $"League category override of {key} was not updated: the game thread takes no more work.");
        }
    }

    private void Apply(LeagueCategoryUse key)
    {
        Use use = _uses[key];
        bool redirect = use.Live.Count > 0 && !_failed;
        if (redirect)
        {
            Volatile.Write(ref *(int*)use.Cell, use.Live[^1].Category);
        }

        if (!Write(use, redirect) && redirect)
        {
            _failed = true; // all of a use's instructions or none
            Write(use, redirect: false);
        }

        bool Write(Use target, bool redirect)
        {
            bool done = true;
            foreach (Site site in target.Sites.Where(site => site.Patched != redirect))
            {
                try
                {
                    _write(site.Address, redirect ? site.Redirected : site.Original);
                    site.Patched = redirect;
                }
                catch (InvalidOperationException ex)
                {
                    // Unwritten, so the site still counts as it was and the next change tries again.
                    _log("ERROR", "league", $"League category override of {key} failed at 0x{site.Address:X}: {ex.Message}");
                    done = false;
                }
            }

            return done;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            foreach ((LeagueCategoryUse key, Use use) in _uses)
            {
                use.Live.Clear();
                if (use.Sites.Any(site => site.Patched))
                {
                    Request(key);
                }
            }

            _disposed = true;
        }
    }

    private static Instruction ReadInstruction(IAddressLibrary addresses, string name)
    {
        nint address = addresses.ResolveAddress(name);
        byte[] original = addresses.TryGetEntry(name, out AddressEntry? entry) && entry?.ExpectedBytes is { Length: > 0 } hex
            ? Convert.FromHexString(hex)
            : throw new InvalidOperationException($"{name} has no pinned bytes");
        if (!InputOptionsKeybindRows.IsExecutableImage((byte*)address, original.Length) ||
            !new ReadOnlySpan<byte>((void*)address, original.Length).SequenceEqual(original))
        {
            throw new InvalidOperationException($"unexpected bytes at {name}");
        }

        return new Instruction(address, original);
    }

    /// <summary>
    /// The instruction <c>op ..., [reg+disp32]</c> (one opcode byte, an optional REX prefix and immediate) reading
    /// <paramref name="cell"/> through <c>[rip+disp32]</c> instead: same length, operation, register and immediate.
    /// </summary>
    internal static byte[] Redirect(ReadOnlySpan<byte> original, nint address, nint cell)
    {
        const int OpcodeAndOperand = 6;
        int opcode = original.Length > 0 && original[0] >> 4 == 4 ? 1 : 0; // after a REX prefix
        if (original.Length < opcode + OpcodeAndOperand || original[opcode + 1] >> 6 != 2 || (original[opcode + 1] & 7) == 4)
        {
            throw new InvalidOperationException("not an instruction with a [reg+disp32] operand");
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

    // A page below the image, close enough for a 32-bit displacement from anywhere in it.
    private static nint AllocateNear(nint imageBase)
    {
        const long Granularity = 0x10000, Reach = 0x60000000;
        const uint CommitReserve = 0x3000, ReadWrite = 0x04;
        for (long at = (long)imageBase - Granularity; at > Granularity && at > (long)imageBase - Reach; at -= Granularity)
        {
            nint page = VirtualAlloc((nint)at, 0x1000, CommitReserve, ReadWrite);
            if (page != 0)
            {
                return page;
            }
        }

        throw new InvalidOperationException("no free memory near the game's image");
    }

    private sealed class Handle(LeagueCategoryService owner, LeagueCategoryUse use, int category) : IDisposable
    {
        public LeagueCategoryUse Use { get; } = use;
        public int Category { get; } = category;
        public void Dispose() => owner.End(this);
    }

    [DllImport("kernel32")]
    private static extern nint VirtualAlloc(nint address, nuint size, uint type, uint protect);
}
