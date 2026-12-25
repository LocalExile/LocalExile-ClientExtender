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
    /// preview in <see cref="AscendancyArt"/>, which looks up the PassiveSkillTreeUIArtAscendancy row "Default" and passes it
    /// to <see cref="TreeArt"/>. For a registered Atlas ascendancy these hooks pass the row whose Id is the ascendancy's Id instead;
    /// only the row pointer of the <c>{row, table}</c> argument changes, so the caller's table reference stays balanced.
    /// </summary>
    internal sealed class FrameRowSwap(INativeBridge bridge, Action<string, string, string> log)
    {
        private const int MaxIdLength = 256;

        // The Atlas ascendancy whose art this thread is building: set by the outer hook, consumed by the inner one.
        // Residual limit: if an exception unwinds past OnAscendancyArtPost, an unrelated direct caller to TreeArt on the
        // same thread consumes this stale value once before AscendancyArt runs again (HookContext has no frame check).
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

        /// <summary>Pre hook of <see cref="AscendancyArt"/>; the second argument is the <c>{Ascendancy row, table}</c> being built.</summary>
        internal void OnAscendancyArtPre(HookContext ctx)
        {
            t_building = null;
            string[] ids = _ids;
            if (ids.Length == 0 || !TryRead(bridge, (nint)ctx.Args[1], out nint row) || row == 0
                || !TryRead(bridge, row + AscendancyCharacter, out nint character) || character != 0 // character ascendancies keep the stock frames
                || !TryRead(bridge, row + AscendancyId, out nint text))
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

        /// <summary>Post hook of <see cref="AscendancyArt"/>: covers the paths that return without building the tree art.</summary>
        internal static void OnAscendancyArtPost(HookContext ctx) => t_building = null;

        /// <summary>Pre hook of <see cref="TreeArt"/>; the fourth argument is the <c>{PassiveSkillTreeUIArtAscendancy row, table}</c>.</summary>
        internal void OnTreeArtPre(HookContext ctx)
        {
            string? id = t_building;
            if (id is null)
            {
                return; // another caller, or not an ascendancy of a mod
            }

            t_building = null;
            nint artRef = (nint)ctx.Args[3];
            if (artRef == 0 || !TryRead(bridge, artRef + 8, out nint table)
                || !TryReadRows(bridge, table, FrameRowSize, MaxTableRows, out nint begin, out nint end))
            {
                if (FirstReport(id))
                {
                    log("WARN", Category, $"PassiveSkillTreeUIArtAscendancy has an unexpected layout; '{id}' keeps the \"Default\" frames");
                }

                return;
            }

            for (nint row = begin; row < end; row += FrameRowSize)
            {
                if (TryRead(bridge, row, out nint text) && TextEquals(text, id))
                {
                    bool written = TryWrite(bridge, artRef, row);
                    if (FirstReport(id))
                    {
                        log(written ? "INFO" : "WARN", Category, written
                            ? $"'{id}' uses its own PassiveSkillTreeUIArtAscendancy frames"
                            : $"the art argument 0x{(ulong)artRef:x} is not writable; '{id}' keeps the \"Default\" frames");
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

    private const string AscendancyArt = "ui.passive_ascendancy_art_build";
    private const string TreeArt = "ui.passive_tree_art_build";
    private static readonly string[] FrameFunctions = [AscendancyArt, TreeArt];

    private readonly List<ulong> _frameHooks = [];
    private volatile FrameRowSwap? _frameRows; // null when the bytes did not check out or the hooks failed

    /// <summary>Turns the own frame rows on when both functions match; otherwise logs one line and leaves the stock frames.</summary>
    private void CheckFrameRows()
    {
        if (FirstBytesProblem(FrameFunctions) is { } mismatch)
        {
            _log("WARN", Category, $"own ascendancy frames disabled: {mismatch}");
            return;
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
            _frameHooks.Add(HookCode(TreeArt, HookPhase.Pre, rows.OnTreeArtPre));
            _frameHooks.Add(HookCode(AscendancyArt, HookPhase.Post, FrameRowSwap.OnAscendancyArtPost));
            _frameHooks.Add(HookCode(AscendancyArt, HookPhase.Pre, rows.OnAscendancyArtPre));
        }
        catch (Exception ex)
        {
            RemoveHooks(_frameHooks);
            _frameRows = null;
            _log("WARN", Category, $"own ascendancy frames disabled: {ex.Message}");
        }
    }
}
