using System.Runtime.InteropServices;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Services;

internal sealed unsafe partial class AtlasAscendancyNative
{
    /// <summary>Loaded size of a PassiveSkillTreeUIArtAscendancy row: 14 string pointers, Id first.</summary>
    internal const int FrameRowSize = 14 * 8;

    /// <summary>
    /// Own node frames for a mod's Atlas ascendancies. The game builds the art of every ascendancy wheel and chooser
    /// preview in 0x140983250, which looks up the PassiveSkillTreeUIArtAscendancy row "Default" and passes it to
    /// 0x1409e74c0. For a registered Atlas ascendancy these hooks pass the row whose Id is the ascendancy's Id instead;
    /// only the row pointer of the <c>{row, table}</c> argument changes, so the caller's table reference stays balanced.
    /// </summary>
    internal sealed class FrameRowSwap(INativeBridge bridge, Action<string, string, string> log)
    {
        private const int MaxIdLength = 256;
        private const int MaxRows = 4096;

        // The Atlas ascendancy whose art this thread is building: set by the outer hook, consumed by the inner one.
        // Every entry of the outer function overwrites it, so a call that unwound past the Post hook leaves nothing behind.
        [ThreadStatic]
        private static string? t_building;

        private readonly object _gate = new();
        private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
        private volatile string[] _ids = [];

        /// <summary>Adds an Atlas ascendancy Id a mod registered a wheel for or listed in the chooser.</summary>
        internal void Add(string ascendancyId)
        {
            lock (_gate)
            {
                if (!_ids.Contains(ascendancyId, StringComparer.Ordinal))
                {
                    _ids = [.. _ids, ascendancyId];
                }
            }
        }

        /// <summary>Pre hook of 0x140983250; the second argument is the <c>{Ascendancy row, table}</c> being built.</summary>
        internal void OnAscendancyArtPre(HookContext ctx)
        {
            t_building = null;
            string[] ids = _ids;
            if (ids.Length == 0 || !TryRead((nint)ctx.Args[1], out nint row) || row == 0
                || !TryRead(row + AscendancyCharacter, out nint character) || character != 0 // character ascendancies keep the stock frames
                || !TryRead(row + AscendancyId, out nint text))
            {
                return;
            }

            foreach (string id in ids)
            {
                if (TextEquals(text, id))
                {
                    t_building = id;
                    return;
                }
            }
        }

        /// <summary>Post hook of 0x140983250: covers the paths that return without building the tree art.</summary>
        internal static void OnAscendancyArtPost(HookContext ctx) => t_building = null;

        /// <summary>Pre hook of 0x1409e74c0; the fourth argument is the <c>{PassiveSkillTreeUIArtAscendancy row, table}</c>.</summary>
        internal void OnTreeArtPre(HookContext ctx)
        {
            string? id = t_building;
            if (id is null)
            {
                return; // another caller, or not an ascendancy of a mod
            }

            t_building = null;
            nint artRef = (nint)ctx.Args[3];
            if (!TryRead(artRef + 8, out nint table) || table == 0 || !TryRead(table + TableRows, out nint vector)
                || !TryRead(vector, out nint begin) || !TryRead(vector + 8, out nint end)
                || begin == 0 || end <= begin || (end - begin) % FrameRowSize != 0 || (end - begin) / FrameRowSize > MaxRows)
            {
                if (FirstReport(id))
                {
                    log("WARN", Category, $"PassiveSkillTreeUIArtAscendancy has an unexpected layout; '{id}' keeps the \"Default\" frames");
                }

                return;
            }

            for (nint row = begin; row < end; row += FrameRowSize)
            {
                if (TryRead(row, out nint text) && TextEquals(text, id))
                {
                    *(nint*)artRef = row;
                    if (FirstReport(id))
                    {
                        log("INFO", Category, $"'{id}' uses its own PassiveSkillTreeUIArtAscendancy frames");
                    }

                    return;
                }
            }

            if (FirstReport(id))
            {
                log("INFO", Category, $"no PassiveSkillTreeUIArtAscendancy row '{id}'; it keeps the \"Default\" frames");
            }
        }

        private bool FirstReport(string id)
        {
            lock (_gate)
            {
                return _reported.Add(id);
            }
        }

        private bool TryRead(nint address, out nint value)
        {
            Span<byte> buffer = stackalloc byte[8];
            if (address == 0 || !bridge.TryReadMemory(address, buffer))
            {
                value = 0;
                return false;
            }

            value = (nint)BitConverter.ToInt64(buffer);
            return true;
        }

        // Compares the game's UTF-16 text in place: these hooks allocate no string.
        private bool TextEquals(nint text, string value)
        {
            if (text == 0 || value.Length > MaxIdLength)
            {
                return false;
            }

            ReadOnlySpan<byte> expected = MemoryMarshal.AsBytes(value.AsSpan());
            Span<byte> buffer = stackalloc byte[(MaxIdLength + 1) * 2];
            Span<byte> actual = buffer[..(expected.Length + 2)];
            return bridge.TryReadMemory(text, actual)
                && actual[..expected.Length].SequenceEqual(expected) && actual[^2] == 0 && actual[^1] == 0;
        }
    }

    private static readonly Fn AscendancyArt = new("PassiveSkillTreeUIArt ascendancy art (frame rows)", 0x0983250, "48895c2408555657488dac24c0f6ffff4881ec400a00000f29b42430");
    private static readonly Fn TreeArt = new("PassiveSkillTreeUIArt build (frame rows)", 0x09e74c0, "488bc448895818488948085556574154415541564157488da8b8f4ff");

    private readonly List<ulong> _frameHooks = [];
    private FrameRowSwap? _frameRows; // null when the bytes did not check out

    /// <summary>Turns the own frame rows on when both functions match; otherwise logs one line and leaves the stock frames.</summary>
    private void CheckFrameRows()
    {
        foreach (Fn fn in new[] { AscendancyArt, TreeArt })
        {
            if (!MatchesBytes(fn, out string actual))
            {
                _log("WARN", Category, $"own ascendancy frames disabled: {fn.Name} 0x{0x140000000 + fn.Rva:x} has {actual}, expected {fn.Bytes}");
                return;
            }
        }

        _frameRows = new FrameRowSwap(_bridge, _log);
    }

    /// <summary>The wheel and chooser art of this Atlas ascendancy uses the frame row with the same Id, if there is one.</summary>
    internal void AddFrameAscendancy(string ascendancyId) => _frameRows?.Add(ascendancyId);

    // Called once, under _installGate. A failed install only costs the own frames.
    private void InstallFrameHooks()
    {
        if (_frameRows is not { } rows)
        {
            return;
        }

        try
        {
            // The consumer first: without the outer hook it never does anything.
            _frameHooks.Add(_bridge.InstallInlineHookChainAt(At(TreeArt), TreeArt.Bytes, HookPhase.Pre, 0, rows.OnTreeArtPre));
            _frameHooks.Add(_bridge.InstallInlineHookChainAt(At(AscendancyArt), AscendancyArt.Bytes, HookPhase.Post, 0, FrameRowSwap.OnAscendancyArtPost));
            _frameHooks.Add(_bridge.InstallInlineHookChainAt(At(AscendancyArt), AscendancyArt.Bytes, HookPhase.Pre, 0, rows.OnAscendancyArtPre));
        }
        catch (Exception ex)
        {
            RemoveHooks(_frameHooks);
            _log("WARN", Category, $"own ascendancy frames disabled: {ex.Message}");
        }
    }
}
