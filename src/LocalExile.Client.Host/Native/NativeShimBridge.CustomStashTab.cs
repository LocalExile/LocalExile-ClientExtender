using System.Runtime.InteropServices;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// Optional shim exports for Path A grid-backed native custom stash tabs.
/// Resolved lazily by name so older shims continue to load cleanly.
/// </summary>
public sealed unsafe partial class NativeShimBridge
{
    private const int MaxNativeCustomStashSlots = 576;

    [StructLayout(LayoutKind.Sequential)]
    private struct NmCustomStashSlot
    {
        public uint Col;
        public uint Row;
        public uint WCells;
        public uint HCells;
        public float XPx;
        public float YPx;
        public float CellSizePx;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NmCustomStashPageInfo
    {
        public nint PageHandle;
        public nint OrigGrid;
        public uint TabIndex;
        public uint StashKind;
        public uint InventoryId;
        public uint IsQuad;
        public uint IsCustom;
        public uint ActiveSlots;
        public float PageWidth;
        public float PageHeight;
    }

    private static readonly Lock s_customStashResolveLock = new();
    private static int s_customStashResolved;
    private static delegate* unmanaged[Cdecl]<uint, NmCustomStashPageInfo*, NmStatus> s_customStashGetActivePage;
    private static delegate* unmanaged[Cdecl]<void*, byte*, NmCustomStashSlot*, uint, NmStatus> s_customStashApply;
    private static delegate* unmanaged[Cdecl]<void*, NmStatus> s_customStashClearLayout;

    private static void EnsureCustomStashResolved()
    {
        if (Volatile.Read(ref s_customStashResolved) != 0)
        {
            return;
        }

        lock (s_customStashResolveLock)
        {
            if (s_customStashResolved != 0)
            {
                return;
            }

            s_customStashGetActivePage = (delegate* unmanaged[Cdecl]<uint, NmCustomStashPageInfo*, NmStatus>)
                ResolveClientHostExport("nm_custom_stash_get_active_page");
            s_customStashApply = (delegate* unmanaged[Cdecl]<void*, byte*, NmCustomStashSlot*, uint, NmStatus>)
                ResolveClientHostExport("nm_custom_stash_apply_layout");
            s_customStashClearLayout = (delegate* unmanaged[Cdecl]<void*, NmStatus>)
                ResolveClientHostExport("nm_custom_stash_clear_layout");
            Volatile.Write(ref s_customStashResolved, 1);
        }
    }

    /// <inheritdoc/>
    public bool SupportsCustomStashTabs
    {
        get
        {
            if (Volatile.Read(ref _disposed) || _table is null)
            {
                return false;
            }

            EnsureCustomStashResolved();
            return s_customStashGetActivePage is not null
                && s_customStashApply is not null
                && s_customStashClearLayout is not null;
        }
    }

    /// <inheritdoc/>
    public bool TryGetActiveCustomStashPage(StashKind stashKind, out CustomStashTabPageInfo info)
    {
        info = default;
        if (!SupportsCustomStashTabs || stashKind is not (StashKind.Personal or StashKind.Guild))
        {
            return false;
        }

        NmCustomStashPageInfo raw = default;
        if (s_customStashGetActivePage((uint)stashKind, &raw) != NmStatus.Ok || raw.PageHandle == 0)
        {
            return false;
        }

        if (raw.StashKind > 1u || !float.IsFinite(raw.PageWidth) || !float.IsFinite(raw.PageHeight))
        {
            return false;
        }

        info = new CustomStashTabPageInfo(
            PageHandle: raw.PageHandle,
            OriginalGridHandle: raw.OrigGrid,
            TabIndex: raw.TabIndex,
            StashKind: (StashKind)raw.StashKind,
            InventoryId: raw.InventoryId,
            IsQuad: raw.IsQuad != 0,
            IsCustom: raw.IsCustom != 0,
            ActiveSlots: raw.ActiveSlots,
            PageWidth: raw.PageWidth,
            PageHeight: raw.PageHeight);
        return true;
    }

    /// <inheritdoc/>
    public NmStatus ApplyCustomStashLayout(
        nint pageHandle,
        string? backdropDdsPath,
        ReadOnlySpan<CustomStashTabSlotLayout> slots)
    {
        if (!SupportsCustomStashTabs)
        {
            return NmStatus.ErrNotInitialized;
        }

        if (pageHandle == 0 || slots.Length > MaxNativeCustomStashSlots)
        {
            return NmStatus.ErrInvalidArg;
        }

        NmCustomStashSlot[] nativeSlots = slots.Length == 0 ? [] : new NmCustomStashSlot[slots.Length];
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

            nativeSlots[i] = new NmCustomStashSlot
            {
                Col = (uint)s.Col,
                Row = (uint)s.Row,
                WCells = (uint)s.WidthCells,
                HCells = (uint)s.HeightCells,
                XPx = s.X,
                YPx = s.Y,
                CellSizePx = s.CellSizePx,
                Flags = 0,
            };
        }

        byte[]? backdropUtf8 = string.IsNullOrWhiteSpace(backdropDdsPath)
            ? null
            : ToNullTerminatedUtf8(backdropDdsPath);
        fixed (byte* pBackdrop = backdropUtf8)
        fixed (NmCustomStashSlot* pSlots = nativeSlots)
        {
            return s_customStashApply((void*)pageHandle, pBackdrop, pSlots, (uint)nativeSlots.Length);
        }
    }

    /// <inheritdoc/>
    public NmStatus ClearCustomStashLayout(nint pageHandle)
    {
        if (!SupportsCustomStashTabs)
        {
            return NmStatus.ErrNotInitialized;
        }

        return s_customStashClearLayout((void*)pageHandle);
    }
}
