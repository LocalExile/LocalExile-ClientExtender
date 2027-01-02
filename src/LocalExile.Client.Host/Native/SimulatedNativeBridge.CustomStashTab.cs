using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

public sealed partial class SimulatedNativeBridge
{
    private readonly Dictionary<nint, (string? BackdropPath, CustomStashTabSlotLayout[] Slots)> _simCustomStashLayouts = [];
    private CustomStashTabPageInfo? _simActiveCustomStashPage;

    /// <summary>Configures the active simulated stash grid page for custom stash tab unit tests.</summary>
    public void SetSimulatedActiveCustomStashPage(CustomStashTabPageInfo? info)
    {
        lock (_gate)
        {
            _simActiveCustomStashPage = info;
        }
    }

    /// <summary>Returns the last applied simulated layout for <paramref name="pageHandle"/>, if any.</summary>
    public bool TryGetSimulatedCustomStashLayout(nint pageHandle, out string? backdropPath, out IReadOnlyList<CustomStashTabSlotLayout> slots)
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
        lock (_gate)
        {
            if (_simActiveCustomStashPage is { } page && page.StashKind == stashKind)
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

        if (pageHandle == 0)
        {
            return NmStatus.ErrInvalidArg;
        }

        lock (_gate)
        {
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
            if (pageHandle == 0)
            {
                _simCustomStashLayouts.Clear();
                return NmStatus.Ok;
            }

            return _simCustomStashLayouts.Remove(pageHandle) ? NmStatus.Ok : NmStatus.ErrNotFound;
        }
    }
}
