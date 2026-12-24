using System.Collections.Concurrent;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Native chooser: the stock "choose your Ascendancy class" window (AscendancyClassSelectorWindow,
/// InGameUI+0x7f0) filled with the Atlas Ascendancy rows (Character null) instead of the character class's rows.
/// </summary>
/// <remarks>
/// <para>LECE calls the window's populate function itself with an unused class index (31): the class lookup returns a null
/// row, so the stock row filter (<c>Character == class</c>) keeps exactly the Atlas rows. Inside that call two scoped hooks
/// make the entries use the Atlas passive tree (the preview wheels need the Atlas graph) and the mod's
/// <see cref="Sdk.AtlasAscendancyChooserRequest.CanChange"/>.</para>
/// <para>The confirm hook skips the stock confirm for every Atlas row (Character null), whoever opened the window: it would
/// send C→S 0x39 with the Atlas row's index. The choice goes to the service instead, which raises the SDK event.</para>
/// </remarks>
internal sealed unsafe partial class AtlasAscendancyNative
{
    private const string ChooserPopulate = "ui.ascendancy_selector_populate";
    private const string ChooserConfirm = "ui.ascendancy_selector_confirm";
    private const string ChooserEntryButtons = "ui.ascendancy_selector_entry_buttons";
    private const string ChooserTreeRef = "world.passive_tree_of_session";
    // Pinned for its first instructions: mov r9, [rcx+0x7f0] (the window) and mov eax, [r9+0x1e8] (its visible flags).
    private const string ChooserOpen = "ui.ingame_open_ascendancy_selector";
    private const string UiSetVisible = "ui.set_visible";

    private static readonly string[] ChooserFunctions = [ChooserPopulate, ChooserConfirm, ChooserEntryButtons, ChooserTreeRef, ChooserOpen, UiSetVisible];

    private const int UiChooserWindow = 0x7f0;   // InGameUI -> AscendancyClassSelectorWindow
    private const int UiGame = 0x2c8;            // InGameUI -> game object
    private const int ChooserWindowGame = 0x2b8; // window -> game object (same as InGameUI+0x2c8)
    private const int ChooserPlateLabel = 0x2a8; // window -> info plate text label
    private const int ChooserEntries = 0x2d8;    // window -> entry pointer vector {begin, end, capacity}
    private const int ChooserEntryRow = 0x578;   // entry -> Ascendancy row
    private const int ChooserEntryCanChange = 0x5f1;
    private const int ChooserEntryPreview = 0x600;      // entry -> preview wheel (PassiveSkillGraphControlAscendancy, child of the entry)
    private const int ChooserEntryPreviewScale = 0x610; // f32, preview scale relative to the entry (entry size / wheel size)
    private const int GameSessionData = 0xc278;  // game -> object passed (dereferenced) to PassiveSkillTreeOfSession
    private const int AscendancyClassNo = 0x08;
    private const int AscendancyCharacter = 0x0c;
    private const int AscendancyLabyrinthFlag = 0x8c;
    private const int TreeRowSize = 0x4b;        // PassiveSkillTrees row
    private const int TreeRowAtlas = 2;          // PassiveSkillTrees row "Atlas"
    private const int TreeRowGraph = 0x43;       // PassiveSkillGraph path (no extension)
    private const int ChooserNoClass = 0x1f;     // class index with no Characters row: the class lookup returns a null row
    private const string AtlasTreeId = "Atlas";
    private const string AtlasTreeGraph = "Metadata/AtlasSkillGraphs/AtlasSkillGraph";

    private readonly List<ulong> _chooserHooks = [];
    private readonly ConcurrentQueue<ChoiceFact> _choices = new();
    private volatile bool _chooserOn;
    private volatile bool _chooserHooksInstalled;
    private volatile ChooserScope? _chooserScope;
    private string? _chooserFault;

    /// <summary>Whether the native chooser is enabled (bytes checked, no fault).</summary>
    internal bool ChooserOn
    {
        get => _chooserOn;
        set => _chooserOn = value; // for tests; TryCreate sets it from the byte checks
    }

    /// <summary>Checks the chooser functions; returns the first mismatch or <see langword="null"/>.</summary>
    private string? CheckChooser() => FirstBytesProblem(ChooserFunctions);

    private void EnsureChooserHooks()
    {
        if (_chooserHooksInstalled)
        {
            return;
        }

        lock (_installGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_chooserHooksInstalled)
            {
                return;
            }

            try
            {
                // Confirm first: once any chooser hook exists, Atlas rows never reach the stock confirm.
                _chooserHooks.Add(HookCode(ChooserConfirm, HookPhase.Pre, OnChooserConfirmPre));
                _chooserHooks.Add(HookCode(ChooserTreeRef, HookPhase.Post, OnChooserTreeRefPost));
                _chooserHooks.Add(HookCode(ChooserEntryButtons, HookPhase.Pre, OnChooserEntryButtonsPre));
            }
            catch
            {
                RemoveHooks(_chooserHooks);
                throw;
            }

            _chooserHooksInstalled = true;
        }
    }

    /// <summary>Takes the first chooser fault, if any; the chooser is off from then on (the confirm hook stays).</summary>
    internal bool TryTakeChooserFault(out string message)
    {
        string? fault = Interlocked.Exchange(ref _chooserFault, null);
        message = fault ?? "";
        return fault is not null;
    }

    private void ChooserFault(string where, Exception ex)
    {
        _chooserOn = false;
        Interlocked.CompareExchange(ref _chooserFault, $"{where}: {ex.GetType().Name}: {ex.Message}", null);
    }

    internal bool TryTakeChoice(out ChoiceFact choice) => _choices.TryDequeue(out choice);

    /// <summary>Whether the Atlas passive tree panel is open.</summary>
    internal bool IsAtlasPanelOpen() => (_bridge.GetActivePanels() & GamePanel.AtlasPassiveTree) != 0;

    /// <summary>
    /// Fills the stock window with the Atlas Ascendancy rows and shows it (game thread). <paramref name="ids"/> must be
    /// exactly the client's Atlas rows (3.29.3d limit).
    /// </summary>
    internal ChooserOpenResult OpenChooser(in AtlasView view, IReadOnlyList<string> ids, string? currentId, bool canChange, string? description)
    {
        if (!_chooserOn)
        {
            return ChooserOpenResult.Fail("the native chooser is off");
        }

        EnsureChooserHooks();
        EnsureClickHooks(); // on a first choice no wheel was attached yet

        nint ui = _bridge.GetInGameUiHandle();
        if (ui == 0 || !TryReadPtr(ui + UiChooserWindow, out nint window) || window == 0 || !TryReadPtr(ui + UiGame, out nint game) || game == 0)
        {
            return ChooserOpenResult.Wait("no in-game UI or ascendancy window yet");
        }

        if (!TryReadPtr(window + ChooserWindowGame, out nint windowGame) || windowGame != game)
        {
            return ChooserOpenResult.Fail($"InGameUI+0x7f0 (0x{(ulong)window:x}) is not an ascendancy window of this game object");
        }

        if (ReadVisible(window) != false)
        {
            return ChooserOpenResult.Wait("the stock ascendancy window is open");
        }

        if (!TryGetAtlasAscendancyRows(view, out List<AtlasAscRow> rows, out string? rowsError))
        {
            return ChooserOpenResult.Fail(rowsError!);
        }

        string offered = string.Join(", ", ids);
        string client = string.Join(", ", rows.Select(r => r.Id));
        if (rows.Count != ids.Count || ids.Any(id => rows.All(r => !string.Equals(r.Id, id, StringComparison.Ordinal))))
        {
            return ChooserOpenResult.Fail($"the request offers [{offered}] but the client's Atlas Ascendancy rows are [{client}]; they must be the same");
        }

        if (rows.Count is < 1 or > 3)
        {
            return ChooserOpenResult.Fail($"the stock window lays out 1 to 3 entries, the client has {rows.Count} Atlas rows");
        }

        int current = currentId is null ? 0 : rows.FindIndex(r => string.Equals(r.Id, currentId, StringComparison.Ordinal)) + 1;
        byte flags = (byte)(ChooserNoClass | ((current & 3) << 6) | (((current >> 2) & 1) << 5));

        if (!TryGetAtlasTreeRow(game, out nint treeTable, out nint atlasTree, out string? treeError))
        {
            return ChooserOpenResult.Fail(treeError!);
        }

        ChooserScope scope = new(Environment.CurrentManagedThreadId, treeTable, atlasTree, canChange);
        _chooserScope = scope;
        try
        {
            Call(ChooserPopulate, window, flags);
        }
        catch
        {
            // _chooserWindow is not yet assigned, so EnterFault cannot hide a partially populated window.
            try
            {
                if (ReadVisible(window) == true)
                {
                    _bridge.SetNativeUiVisible(window, false);
                }
            }
            catch (Exception ex)
            {
                _log("WARN", Category, $"hiding the half-populated chooser window failed: {ex.Message}");
            }

            throw;
        }
        finally
        {
            _chooserScope = null;
        }

        // The window must hold exactly our rows, built with the Atlas tree and the mod's CanChange.
        string? problem = null;
        nint[] entries = ReadChooserEntries(window);
        if (scope.TreeRedirects < 1)
        {
            problem = "the tree hook did not run (entries would preview the character tree)";
        }
        else if (scope.ButtonOverrides < rows.Count)
        {
            problem = $"the buttons hook ran {scope.ButtonOverrides} times for {rows.Count} entries";
        }
        else if (entries.Length != rows.Count)
        {
            problem = $"the window has {entries.Length} entries, expected {rows.Count}";
        }
        else if (entries.Any(e => !TryReadPtr(e + ChooserEntryRow, out nint row) || rows.All(r => r.Row != row)))
        {
            problem = "an entry does not show an Atlas Ascendancy row";
        }
        else if (ReadVisible(window) != true)
        {
            problem = "the window did not open";
        }

        if (problem is not null)
        {
            if (ReadVisible(window) == true)
            {
                _bridge.SetNativeUiVisible(window, false);
            }

            return ChooserOpenResult.Fail($"populate check failed: {problem}");
        }

        foreach (nint entry in entries)
        {
            if (!TryCentrePreview(entry, out string? previewError))
            {
                LogOnce($"chooser-preview-{previewError}", "WARN", $"chooser: a preview wheel keeps the stock position: {previewError}");
            }
        }

        if (description is not null && TryReadPtr(window + ChooserPlateLabel, out nint label) && label != 0)
        {
            _bridge.SetNativeUiText(label, description, false);
        }

        _log("INFO", Category, $"chooser opened: window 0x{(ulong)window:x}, entries [{client}], current {current}, flags 0x{flags:x2}, canChange {canChange}");
        return ChooserOpenResult.Ok(new ChooserWindow(window, entries, [.. rows.Select(r => r.Id)]));
    }

    /// <summary>
    /// Puts an entry's preview wheel over the entry. The view's placement function (run once when populate
    /// binds the session) puts a wheel over the Atlas graph (graph type 1) 1000 units below its parent's centre, which suits
    /// the Atlas panel; in this window it drew the wheel about 250 px below its entry and buttons at 1600x900. The preview
    /// is scaled to exactly the entry's size, so its place is the entry's origin.
    /// </summary>
    private bool TryCentrePreview(nint entry, out string? error)
    {
        error = null;
        if (!TryReadPtr(entry + ChooserEntryPreview, out nint wheel) || wheel == 0
            || !TryReadPtr(wheel, out nint vtable) || vtable != _ascendancyControl
            || !TryReadPtr(wheel + ElemParent, out nint parent) || parent != entry)
        {
            error = "the entry has no preview wheel of its own at +0x600";
            return false;
        }

        float scale = *(float*)(entry + ChooserEntryPreviewScale);
        float restX = *(float*)(entry + ElemWidth) - *(float*)(wheel + ElemWidth) * scale;
        float restY = *(float*)(entry + ElemHeight) - *(float*)(wheel + ElemHeight) * scale;
        if (!(MathF.Abs(restX) < 1f && MathF.Abs(restY) < 1f))
        {
            error = "the preview is not scaled to its entry's size";
            return false;
        }

        if (*(byte*)(wheel + ElemLockX) != 0 || *(byte*)(wheel + ElemLockY) != 0)
        {
            error = "the preview's position is locked";
            return false;
        }

        *(float*)(wheel + ElemPosX) = 0f;
        *(float*)(wheel + ElemPosY) = 0f;
        Invoke(ReadPtr(ReadPtr(wheel) + ElemOnPosChangedSlot), wheel);
        return true;
    }

    /// <summary>Whether <paramref name="window"/> is on screen and still shows the entries LECE put there.</summary>
    internal bool IsChooserOpen(ChooserWindow window)
    {
        // The in-game UI can be rebuilt (relog): the window must still be its ascendancy window.
        nint ui = _bridge.GetInGameUiHandle();
        return ui != 0 && TryReadPtr(ui + UiChooserWindow, out nint current) && current == window.Window
            && ReadVisible(window.Window) == true && OwnsEntries(window);
    }

    /// <summary>Hides the window if it still shows LECE's entries (game thread).</summary>
    internal void HideChooser(ChooserWindow window)
    {
        if (IsChooserOpen(window))
        {
            _bridge.SetNativeUiVisible(window.Window, false);
        }
    }

    private bool OwnsEntries(ChooserWindow window)
    {
        nint[] entries = ReadChooserEntries(window.Window);
        if (entries.Length != window.Entries.Length)
        {
            return false;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            // Same entry objects, still on Atlas rows (a stock repopulate could reuse the addresses, never the rows).
            if (entries[i] != window.Entries[i] || !TryReadPtr(entries[i] + ChooserEntryRow, out nint row) || row == 0
                || !TryReadPtr(row + AscendancyCharacter, out nint character) || character != 0)
            {
                return false;
            }
        }

        return true;
    }

    private nint[] ReadChooserEntries(nint window)
    {
        if (!TryReadPtr(window + ChooserEntries, out nint begin) || !TryReadPtr(window + ChooserEntries + 8, out nint end)
            || begin == 0 || end < begin || (end - begin) % 8 != 0 || end - begin > 8 * 8)
        {
            return [];
        }

        nint[] entries = new nint[(end - begin) / 8];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = TryReadPtr(begin + i * 8, out nint entry) ? entry : 0;
        }

        return entries;
    }

    /// <summary>The Atlas Ascendancy rows (Character null) in the order the stock window lists them (stable by ClassNo).</summary>
    private bool TryGetAtlasAscendancyRows(in AtlasView view, out List<AtlasAscRow> rows, out string? error)
    {
        rows = [];
        error = null;
        if (!TryReadPtr(view.View + ViewNodeRows, out nint rowsBegin)
            || rowsBegin == 0
            || !TryReadPtr(rowsBegin + 8, out nint passives)
            || !TryCopyRows(passives, PassiveRowSize, MaxPassiveRows, out nint passivesBegin, out byte[] passiveRows))
        {
            error = "the PassiveSkills table of the Atlas view has an unexpected layout";
            return false;
        }

        // Any row with an AscendancyKey leads to the Ascendancy table.
        nint ascTable = 0;
        for (int at = 0; at < passiveRows.Length && ascTable == 0; at += PassiveRowSize)
        {
            nint ascRow = Field<nint>(passiveRows, at + PassiveAscendancyRow);
            if (ascRow != 0)
            {
                ascTable = AscendancyTableOf(passivesBegin + at, ascRow);
            }
        }

        if (!TryCopyRows(ascTable, AscendancyRowSize, MaxTableRows, out nint begin, out byte[] ascendancyRows))
        {
            error = "the Ascendancy table was not found or has an unexpected layout";
            return false;
        }

        List<AtlasAscRow> found = [];
        for (int at = 0; at < ascendancyRows.Length; at += AscendancyRowSize)
        {
            if (Field<nint>(ascendancyRows, at + AscendancyCharacter) != 0)
            {
                continue;
            }

            if (!TryReadString(Field<nint>(ascendancyRows, at + AscendancyId), out string id) || id.Length == 0)
            {
                error = $"Ascendancy row {at / AscendancyRowSize} has no readable Id";
                return false;
            }

            if (ascendancyRows[at + AscendancyLabyrinthFlag] != 0)
            {
                error = $"Atlas Ascendancy row '{id}' has the bool at +0x8c set (the stock window may skip it)";
                return false;
            }

            found.Add(new AtlasAscRow(begin + at, id, Field<int>(ascendancyRows, at + AscendancyClassNo)));
        }

        rows = [.. found.OrderBy(r => r.ClassNo)]; // stable, like the client's insertion sort for up to 32 entries
        return true;
    }

    /// <summary>The "Atlas" PassiveSkillTrees row and its table, checked by Id and graph path.</summary>
    private bool TryGetAtlasTreeRow(nint game, out nint table, out nint atlasTree, out string? error)
    {
        table = 0;
        atlasTree = 0;
        error = null;
        if (!TryReadPtr(game + GameSessionData, out nint sessionData) || sessionData == 0)
        {
            error = "the game object has no session data (+0xc278)";
            return false;
        }

        nint* tree = stackalloc nint[2];
        tree[0] = tree[1] = 0;
        Call(ChooserTreeRef, sessionData, (nint)tree);
        table = tree[1];
        nint stock = tree[0];
        if (table == 0 || stock == 0)
        {
            error = "the session's passive tree is unknown";
            return false;
        }

        Interlocked.Decrement(ref *(int*)(table + TableRefCount));
        if (!TryReadRows(_bridge, table, TreeRowSize, MaxTableRows, out nint begin, out nint end)
            || stock < begin || stock >= end || (stock - begin) % TreeRowSize != 0 || (end - begin) / TreeRowSize <= TreeRowAtlas)
        {
            error = "the PassiveSkillTrees table has an unexpected layout";
            return false;
        }

        atlasTree = begin + TreeRowAtlas * TreeRowSize;
        if (!TryReadPtr(atlasTree, out nint idText) || !TryReadString(idText, out string id) || id != AtlasTreeId
            || !TryReadPtr(atlasTree + TreeRowGraph, out nint graphText) || !TryReadString(graphText, out string graph)
            || !string.Equals(graph, AtlasTreeGraph, StringComparison.OrdinalIgnoreCase))
        {
            error = $"PassiveSkillTrees row {TreeRowAtlas} is not the Atlas tree";
            return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ chooser hooks

    private void OnChooserTreeRefPost(HookContext ctx)
    {
        ChooserScope? scope = _chooserScope;
        if (scope is null)
        {
            return;
        }

        try
        {
            if (scope.Thread != Environment.CurrentManagedThreadId)
            {
                return;
            }

            nint result = (nint)ctx.Args[1];
            // Only the row changes; the table (and the reference the caller releases) stays the session's.
            if (result != 0 && TryReadPtr(result + 8, out nint table) && table == scope.TreeTable && TryWrite(_bridge, result, scope.AtlasTree))
            {
                scope.TreeRedirects++;
            }
        }
        catch (Exception ex)
        {
            ChooserFault("tree hook", ex);
        }
    }

    private void OnChooserEntryButtonsPre(HookContext ctx)
    {
        ChooserScope? scope = _chooserScope;
        if (scope is null)
        {
            return;
        }

        try
        {
            nint entry = (nint)ctx.Args[0];
            if (scope.Thread != Environment.CurrentManagedThreadId || entry == 0)
            {
                return;
            }

            if (TryWrite(_bridge, entry + ChooserEntryCanChange, scope.CanChange ? (byte)1 : (byte)0))
            {
                scope.ButtonOverrides++; // OpenChooser refuses the window when an entry is missing here
            }
        }
        catch (Exception ex)
        {
            ChooserFault("buttons hook", ex);
        }
    }

    private void OnChooserConfirmPre(HookContext ctx)
    {
        nint window = (nint)ctx.Args[0];
        nint entry = (nint)ctx.Args[1];
        if (entry == 0 || !TryReadPtr(entry + ChooserEntryRow, out nint row) || row == 0
            || !TryReadPtr(row + AscendancyCharacter, out nint character) || character != 0)
        {
            return; // a class row: the stock confirm
        }

        // An Atlas row: the stock confirm would send C->S 0x39 with this row's index. Never let it run.
        ctx.SkipOriginal = true;
        try
        {
            if (window != 0)
            {
                Call(UiSetVisible, window, 0); // the stock confirm's own last call; LECE hooks neither it nor what it calls
            }
            TryReadString(TryReadPtr(row + AscendancyId, out nint idText) ? idText : 0, out string id);
            byte mode = 0;
            nint view = Volatile.Read(ref _view);
            if (view != 0)
            {
                Span<byte> b = stackalloc byte[1];
                if (_bridge.TryReadMemory(view + CtrlMode, b))
                {
                    mode = b[0];
                }
            }

            _choices.Enqueue(new ChoiceFact(window, entry, id, mode));
        }
        catch (Exception ex)
        {
            ChooserFault("confirm hook", ex);
        }
    }

    /// <summary>
    /// Shutdown: hides the ascendancy window if it shows Atlas rows, then removes the chooser hooks. Returns
    /// <see langword="false"/> when it cannot hide the window: the confirm hook then stays, and the caller keeps the click
    /// hooks for the window's previews.
    /// </summary>
    private bool DisposeChooser()
    {
        bool keepConfirm = false;
        nint ui = _chooserHooks.Count > 0 ? _bridge.GetInGameUiHandle() : 0; // the window of the current UI, never a remembered one
        if (ui != 0 && TryReadPtr(ui + UiChooserWindow, out nint window) && ReadVisible(window) == true
            && ReadChooserEntries(window) is { Length: > 0 } entries && OwnsEntries(new ChooserWindow(window, entries, [])))
        {
            if (_bridge.IsOnGameThread)
            {
                try
                {
                    _bridge.SetNativeUiVisible(window, false);
                }
                catch (Exception ex)
                {
                    _log("WARN", Category, $"hiding the ascendancy window at shutdown failed: {ex.Message}");
                    keepConfirm = true;
                }
            }
            else
            {
                keepConfirm = true;
            }
        }

        if (keepConfirm)
        {
            // The confirm hook (installed first) stays so the open window can never send the stock packet.
            _log("WARN", Category, "the ascendancy window is still open at shutdown; its confirm and click hooks stay installed");
            List<ulong> rest = _chooserHooks.Skip(1).ToList();
            RemoveHooks(rest);
            _chooserHooks.RemoveRange(1, _chooserHooks.Count - 1);
            return false;
        }

        RemoveHooks(_chooserHooks);
        return true;
    }

    // ------------------------------------------------------------------ chooser types

    private sealed class ChooserScope(int thread, nint treeTable, nint atlasTree, bool canChange)
    {
        public int Thread { get; } = thread;
        public nint TreeTable { get; } = treeTable;
        public nint AtlasTree { get; } = atlasTree;
        public bool CanChange { get; } = canChange;
        public int TreeRedirects { get; set; }
        public int ButtonOverrides { get; set; }
    }

    private readonly record struct AtlasAscRow(nint Row, string Id, int ClassNo);

    internal sealed record ChooserWindow(nint Window, nint[] Entries, IReadOnlyList<string> Ids);

    internal readonly record struct ChooserOpenResult(ChooserWindow? Window, string? Error, bool Transient)
    {
        public static ChooserOpenResult Ok(ChooserWindow window) => new(window, null, false);

        public static ChooserOpenResult Fail(string error) => new(null, error, false);

        public static ChooserOpenResult Wait(string reason) => new(null, reason, true);
    }

    internal readonly record struct ChoiceFact(nint Window, nint Entry, string AscendancyId, byte Mode);
}
