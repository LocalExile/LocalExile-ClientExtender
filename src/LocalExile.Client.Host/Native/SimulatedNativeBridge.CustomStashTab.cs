using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

public sealed partial class SimulatedNativeBridge
{
    private const int MaxSimCustomStashSlots = 576;

    private readonly Dictionary<nint, (string? BackdropPath, CustomStashTabSlotLayout[] Slots)>
        _simCustomStashLayouts = [];
    private CustomStashTabPageInfo? _simActiveCustomStashPage;
    private NmStatus _simCustomStashApplyResult = NmStatus.Ok;
    private NmStatus _simCustomStashClearResult = NmStatus.Ok;
    private int _simCustomStashApplyCalls;
    private int _simCustomStashClearCalls;
    private int _simLastClearThreadId;

    /// <summary>Configures the active simulated stash grid page for custom stash tab unit tests.</summary>
    public void SetSimulatedActiveCustomStashPage(CustomStashTabPageInfo? info)
    {
        lock (_gate)
        {
            _simActiveCustomStashPage = info;
        }
    }

    /// <summary>Overrides the status returned by <see cref="ApplyCustomStashLayout"/> for failure tests.</summary>
    public void SetSimulatedCustomStashApplyResult(NmStatus status)
    {
        lock (_gate)
        {
            _simCustomStashApplyResult = status;
        }
    }

    /// <summary>Overrides the status returned by <see cref="ClearCustomStashLayout"/> for failure tests.</summary>
    public void SetSimulatedCustomStashClearResult(NmStatus status)
    {
        lock (_gate)
        {
            _simCustomStashClearResult = status;
        }
    }

    /// <summary>Gets the total number of <see cref="ApplyCustomStashLayout"/> calls.</summary>
    public int SimulatedCustomStashApplyCalls
    {
        get { lock (_gate) { return _simCustomStashApplyCalls; } }
    }

    /// <summary>Gets the total number of <see cref="ClearCustomStashLayout"/> calls.</summary>
    public int SimulatedCustomStashClearCalls
    {
        get { lock (_gate) { return _simCustomStashClearCalls; } }
    }

    /// <summary>Gets the managed thread ID of the most recent <see cref="ClearCustomStashLayout"/> call.</summary>
    public int SimulatedLastCustomStashClearThreadId
    {
        get { lock (_gate) { return _simLastClearThreadId; } }
    }

    /// <summary>Returns the last applied simulated layout for <paramref name="pageHandle"/>, if any.</summary>
    public bool TryGetSimulatedCustomStashLayout(
        nint pageHandle,
        out string? backdropPath,
        out IReadOnlyList<CustomStashTabSlotLayout> slots)
    {
        lock (_gate)
        {
            if (_simCustomStashLayouts.TryGetValue(pageHandle, out var rec))
            {
                backdropPath = rec.BackdropPath;
                slots = rec.Slots;
                return true;
            }
        }

        backdropPath = null;
        slots = [];
        return false;
    }

    /// <inheritdoc/>
    public bool SupportsCustomStashTabs => !Volatile.Read(ref _disposed);

    /// <inheritdoc/>
    public bool TryGetActiveCustomStashPage(StashKind stashKind, out CustomStashTabPageInfo info)
    {
        if (stashKind is not (StashKind.Personal or StashKind.Guild))
        {
            info = default;
            return false;
        }

        lock (_gate)
        {
            if (_simActiveCustomStashPage is { } page &&
                page.StashKind == stashKind &&
                float.IsFinite(page.PageWidth) &&
                float.IsFinite(page.PageHeight))
            {
                bool isCustom = _simCustomStashLayouts.TryGetValue(page.PageHandle, out var rec);
                info = page with
                {
                    IsCustom = isCustom,
                    ActiveSlots = isCustom ? (uint)rec.Slots.Length : 0u,
                };
                return true;
            }
        }

        info = default;
        return false;
    }

    /// <inheritdoc/>
    public NmStatus ApplyCustomStashLayout(
        nint pageHandle,
        string? backdropDdsPath,
        ReadOnlySpan<CustomStashTabSlotLayout> slots)
    {
        if (Volatile.Read(ref _disposed))
        {
            return NmStatus.ErrNotInitialized;
        }

        if (pageHandle == 0 || slots.Length > MaxSimCustomStashSlots)
        {
            return NmStatus.ErrInvalidArg;
        }

        for (int i = 0; i < slots.Length; i++)
        {
            CustomStashTabSlotLayout s = slots[i];
            if (s.Col < 0 || s.Row < 0 || s.WidthCells <= 0 || s.HeightCells <= 0)
            {
                return NmStatus.ErrInvalidArg;
            }
            if ((long)s.Col + s.WidthCells > uint.MaxValue || (long)s.Row + s.HeightCells > uint.MaxValue)
            {
                return NmStatus.ErrInvalidArg;
            }
            if (!float.IsFinite(s.X) || !float.IsFinite(s.Y) || !float.IsFinite(s.CellSizePx) ||
                s.CellSizePx <= 0f)
            {
                return NmStatus.ErrInvalidArg;
            }
        }

        lock (_gate)
        {
            _simCustomStashApplyCalls++;
            if (_simActiveCustomStashPage is { } active && active.PageHandle == pageHandle)
            {
                int maxCols = active.IsQuad ? 24 : 12;
                int maxRows = active.IsQuad ? 24 : 12;
                for (int i = 0; i < slots.Length; i++)
                {
                    CustomStashTabSlotLayout s = slots[i];
                    if ((long)s.Col + s.WidthCells > maxCols || (long)s.Row + s.HeightCells > maxRows)
                    {
                        return NmStatus.ErrInvalidArg;
                    }
                }
            }

            if (_simCustomStashApplyResult != NmStatus.Ok)
            {
                return _simCustomStashApplyResult;
            }

            _simCustomStashLayouts[pageHandle] = (backdropDdsPath, slots.ToArray());
        }

        return NmStatus.Ok;
    }

    /// <inheritdoc/>
    public NmStatus ClearCustomStashLayout(nint pageHandle)
    {
        if (Volatile.Read(ref _disposed))
        {
            return NmStatus.ErrNotInitialized;
        }

        lock (_gate)
        {
            _simCustomStashClearCalls++;
            _simLastClearThreadId = Environment.CurrentManagedThreadId;
            if (_simCustomStashClearResult != NmStatus.Ok)
            {
                return _simCustomStashClearResult;
            }
            if (pageHandle == 0)
            {
                _simCustomStashLayouts.Clear();
                return NmStatus.Ok;
            }

            return _simCustomStashLayouts.Remove(pageHandle) ? NmStatus.Ok : NmStatus.ErrNotFound;
        }
    }
}
