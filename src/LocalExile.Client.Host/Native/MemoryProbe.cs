using System.Runtime.InteropServices;

namespace LocalExile.Client.Host.Native;

/// <summary>Checks with <c>VirtualQuery</c> whether an address range in this process can be read or written without faulting.</summary>
internal static unsafe class MemoryProbe
{
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;

    // PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY
    private const uint PageReadable = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;

    // PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY
    private const uint PageWritable = 0x04 | 0x08 | 0x40 | 0x80;

    /// <summary>
    /// Returns <c>true</c> if every region spanned by <paramref name="address"/>..+<paramref name="length"/> is committed and
    /// readable (not <c>PAGE_NOACCESS</c> or <c>PAGE_GUARD</c>).
    /// </summary>
    public static bool IsReadable(nint address, int length) => HasProtection(address, length, PageReadable);

    /// <summary>As <see cref="IsReadable"/>, for a write.</summary>
    public static bool IsWritable(nint address, int length) => HasProtection(address, length, PageWritable);

    private static bool HasProtection(nint address, int length, uint allowed)
    {
        if (!OperatingSystem.IsWindows() || address == nint.Zero || length < 0)
        {
            return false;
        }

        ulong start = unchecked((ulong)address);
        ulong end = start + (ulong)length;
        if (end < start)
        {
            return false;
        }

        ulong cursor = start;
        do
        {
            if (VirtualQuery(unchecked((nint)cursor), out MemoryBasicInformation info, (nuint)sizeof(MemoryBasicInformation)) == 0)
            {
                return false;
            }

            if (info.State != MemCommit || (info.Protect & (PageNoAccess | PageGuard)) != 0 || (info.Protect & allowed) == 0)
            {
                return false;
            }

            ulong next = unchecked((ulong)info.BaseAddress) + info.RegionSize;
            if (next <= cursor)
            {
                return false;
            }

            cursor = next;
        }
        while (cursor < end);

        return true;
    }

    private const int CachedRegions = 128;
    private const long ValidMs = 5000;
    private const ulong SpreadMs = 3000;

    [ThreadStatic] private static (ulong Lo, ulong Hi, long Expires)[]? t_regions;
    [ThreadStatic] private static int t_next;

    /// <summary>
    /// Drops any per-thread cached region entry covering <paramref name="address"/> so the next
    /// <see cref="IsReadableCached"/> call re-queries <c>VirtualQuery</c>. Call after a guarded copy catches a fault on
    /// a region that was freed after being cached.
    /// </summary>
    public static void InvalidateCached(nint address)
    {
        var regions = t_regions;
        if (regions is null || address == nint.Zero)
        {
            return;
        }

        ulong target = unchecked((ulong)address);
        for (int i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            if (r.Expires != 0 && target >= r.Lo && target < r.Hi)
            {
                regions[i].Expires = 0;
            }
        }
    }

    /// <summary>
    /// <see cref="IsReadable"/> answered from the regions this thread saw readable in the last few seconds, like the native
    /// shim's <c>ptr_readable_cached</c> (<c>src/native-shim/src/readable_cache.hpp</c>). A region released since it was
    /// cached still passes, so the caller must copy behind the exception wall.
    /// </summary>
    public static bool IsReadableCached(nint address, int length)
    {
        if (!OperatingSystem.IsWindows() || address == nint.Zero || length <= 0)
        {
            return false;
        }

        ulong start = unchecked((ulong)address);
        ulong end = start + (ulong)length;
        if (end < start)
        {
            return false;
        }

        var regions = t_regions ??= new (ulong, ulong, long)[CachedRegions];
        long now = Environment.TickCount64;
        int slot = -1;
        for (int i = 0; i < regions.Length; i++)
        {
            var r = regions[i];
            if (r.Expires == 0 || start < r.Lo || end > r.Hi)
            {
                continue;
            }

            if (now < r.Expires)
            {
                return true;
            }

            slot = i; // stale: re-query and refresh this entry in place
        }

        if (VirtualQuery(address, out MemoryBasicInformation info, (nuint)sizeof(MemoryBasicInformation)) == 0
            || info.State != MemCommit || (info.Protect & (PageNoAccess | PageGuard)) != 0 || (info.Protect & PageReadable) == 0)
        {
            return false;
        }

        ulong lo = unchecked((ulong)info.BaseAddress);
        ulong hi = lo + info.RegionSize;
        if (hi <= lo || end > hi)
        {
            return IsReadable(address, length); // spans regions: rare, check them all uncached
        }

        // Each entry expires at its own time, so regions learnt in one frame are not all re-queried in one later frame.
        long spread = (long)((unchecked((lo >> 16) * 0x9E3779B97F4A7C15ul) >> 32) % SpreadMs);
        if (slot < 0)
        {
            slot = t_next;
            t_next = (t_next + 1) % CachedRegions;
        }

        regions[slot] = (lo, hi, now + ValidMs + spread);
        return true;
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
}
