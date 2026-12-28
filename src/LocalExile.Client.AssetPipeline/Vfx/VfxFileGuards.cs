using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalExile.Client.AssetPipeline.Vfx;

internal static class VfxFileGuards
{
    private const int AtFdcwd = -100;
    private const int AtSymlinkNofollow = 0x100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x0001u;
    private const int StatxBufferSize = 256;
    private const int StatxModeOffset = 28;

    private const ushort SIfmt = 0xF000;
    private const ushort SIfreg = 0x8000;
    private const ushort SIfdir = 0x4000;
    private const ushort SIflnk = 0xA000;

    private const int ErrnoEnoent = 2;
    private const int ErrnoEnotdir = 20;

    private const uint FileTypeDisk = 1;

    internal static bool IsReparsePointOrSymlink(string path)
    {
        string trimmed = TrimTrailingSeparator(path);
        if (new FileInfo(trimmed).LinkTarget is not null || new DirectoryInfo(trimmed).LinkTarget is not null)
        {
            return true;
        }

        if (OperatingSystem.IsLinux())
        {
            if (TryLinuxStatxPath(trimmed, out ushort mode, out _))
            {
                return (mode & SIfmt) == SIflnk;
            }

            return false;
        }

        if (File.Exists(trimmed) || Directory.Exists(trimmed))
        {
            return (File.GetAttributes(trimmed) & FileAttributes.ReparsePoint) != 0;
        }

        return false;
    }

    internal static void EnsureDirectoryNotSymlink(string path, string kind)
    {
        if (IsReparsePointOrSymlink(path))
        {
            throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
        }

        if (OperatingSystem.IsLinux())
        {
            string trimmed = TrimTrailingSeparator(path);
            if (TryLinuxStatxPath(trimmed, out ushort mode, out _) && (mode & SIfmt) != SIfdir)
            {
                throw new InvalidDataException($"{kind} '{path}' must be a regular directory.");
            }
        }
    }

    internal static void EnsureRegularNonSymlinkFile(string path, string kind)
    {
        string trimmed = TrimTrailingSeparator(path);
        if (new FileInfo(trimmed).LinkTarget is not null || new DirectoryInfo(trimmed).LinkTarget is not null)
        {
            throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
        }

        if (OperatingSystem.IsLinux())
        {
            if (TryLinuxStatxPath(trimmed, out ushort mode, out int errno))
            {
                ushort fileType = (ushort)(mode & SIfmt);
                if (fileType == SIflnk)
                {
                    throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
                }

                if (fileType != SIfreg)
                {
                    throw new InvalidDataException($"{kind} '{path}' must be a regular file.");
                }

                return;
            }

            if (errno is ErrnoEnoent or ErrnoEnotdir)
            {
                throw new FileNotFoundException($"{kind} not found: '{path}'.", path);
            }
        }

        if (!File.Exists(trimmed))
        {
            if (Directory.Exists(trimmed))
            {
                throw new InvalidDataException($"{kind} '{path}' must be a regular file, not a directory.");
            }

            throw new FileNotFoundException($"{kind} not found: '{path}'.", path);
        }

        FileAttributes attrs = File.GetAttributes(trimmed);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
        }

        if ((attrs & (FileAttributes.Directory | FileAttributes.Device)) != 0)
        {
            throw new InvalidDataException($"{kind} '{path}' must be a regular file.");
        }
    }

    internal static void EnsureOpenedRegularFile(FileStream stream, string path, string kind)
    {
        if (!stream.CanSeek)
        {
            throw new InvalidDataException($"{kind} '{path}' must be a regular seekable file.");
        }

        if (OperatingSystem.IsWindows())
        {
            if (GetFileType(stream.SafeFileHandle) != FileTypeDisk)
            {
                throw new InvalidDataException($"{kind} '{path}' must be a regular disk file.");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (TryLinuxStatxFd(stream.SafeFileHandle, out ushort mode) && (mode & SIfmt) != SIfreg)
            {
                throw new InvalidDataException($"{kind} '{path}' must be a regular file.");
            }
        }
    }

    private static string TrimTrailingSeparator(string path)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(path);
        return string.IsNullOrEmpty(trimmed) ? path : trimmed;
    }

    private static bool TryLinuxStatxPath(string path, out ushort mode, out int errno)
    {
        byte[] buf = new byte[StatxBufferSize];
        byte[] pathUtf8 = EncodeNullTerminatedUtf8(path);
        int rc = LinuxStatx(AtFdcwd, pathUtf8, AtSymlinkNofollow, StatxType, buf);
        if (rc != 0)
        {
            errno = Marshal.GetLastPInvokeError();
            mode = 0;
            return false;
        }

        uint mask = BitConverter.ToUInt32(buf, 0);
        if ((mask & StatxType) == 0)
        {
            errno = 0;
            mode = 0;
            return false;
        }

        mode = BitConverter.ToUInt16(buf, StatxModeOffset);
        errno = 0;
        return true;
    }

    private static bool TryLinuxStatxFd(SafeFileHandle handle, out ushort mode)
    {
        bool addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            int fd = checked((int)handle.DangerousGetHandle());
            byte[] buf = new byte[StatxBufferSize];
            int rc = LinuxStatx(fd, EmptyUtf8Path, AtEmptyPath, StatxType, buf);
            if (rc != 0)
            {
                mode = 0;
                return false;
            }

            uint mask = BitConverter.ToUInt32(buf, 0);
            if ((mask & StatxType) == 0)
            {
                mode = 0;
                return false;
            }

            mode = BitConverter.ToUInt16(buf, StatxModeOffset);
            return true;
        }
        finally
        {
            if (addedRef)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static readonly byte[] EmptyUtf8Path = [0];

    private static byte[] EncodeNullTerminatedUtf8(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[] result = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, result, 0);
        return result;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinuxStatx(int dirfd, byte[] pathname, int flags, uint mask, byte[] statxbuf);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileType(SafeFileHandle hFile);
}
