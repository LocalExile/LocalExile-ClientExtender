using System.Runtime.InteropServices;

namespace LocalExile.Client.Host.Native;

/// <summary>Checks with <c>VirtualQuery</c> whether an address range in this process can be read without faulting.</summary>
internal static unsafe class MemoryProbe
{
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;

    // PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY
    private const uint PageReadable = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;

    /// <summary>
    /// Returns <c>true</c> if every region spanned by <paramref name="address"/>..+<paramref name="length"/> is committed and
    /// readable (not <c>PAGE_NOACCESS</c> or <c>PAGE_GUARD</c>).
    /// </summary>
    public static bool IsReadable(nint address, int length)
    {
        if (address == nint.Zero || length < 0)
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

            if (info.State != MemCommit || (info.Protect & (PageNoAccess | PageGuard)) != 0 || (info.Protect & PageReadable) == 0)
            {
                return false;
            }

            cursor = unchecked((ulong)info.BaseAddress) + info.RegionSize;
        }
        while (cursor < end);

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
