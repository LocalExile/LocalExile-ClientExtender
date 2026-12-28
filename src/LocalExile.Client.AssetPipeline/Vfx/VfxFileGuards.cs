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

    private const int ErrnoEperm = 1;
    private const int ErrnoEnoent = 2;
    private const int ErrnoEintr = 4;
    private const int ErrnoEacces = 13;
    private const int ErrnoEnotdir = 20;
    private const int ErrnoEisdir = 21;
    private const int ErrnoEloop = 40;

    private const int LinuxORdonly = 0;
    private const int LinuxONonblock = 0x800;
    private const int LinuxOCloexec = 0x80000;
    private const int LinuxONofollowX64 = 0x20000;
    private const int LinuxONofollowArm64 = 0x8000;

    private const uint GenericRead = 0x80000000u;
    private const uint FileShareRead = 0x00000001u;
    private const uint FileShareDelete = 0x00000004u;
    private const uint OpenExisting = 3u;
    private const uint FileFlagOpenReparsePoint = 0x00200000u;

    private const uint FileTypeDisk = 1u;
    private const uint FileAttributeDirectory = 0x00000010u;
    private const uint FileAttributeDevice = 0x00000040u;
    private const uint FileAttributeReparsePoint = 0x00000400u;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;

    internal static bool IsReparsePointOrSymlink(string path)
    {
        string trimmed = TrimTrailingSeparator(path);
        if (new FileInfo(trimmed).LinkTarget is not null || new DirectoryInfo(trimmed).LinkTarget is not null)
        {
            return true;
        }

        if (OperatingSystem.IsLinux())
        {
            if (TryLinuxStatxPath(trimmed, out ushort mode, out int errno))
            {
                return (mode & SIfmt) == SIflnk;
            }

            return errno == ErrnoEloop;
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
            bool ok = TryLinuxStatxPath(trimmed, out ushort mode, out int errno);
            EnsureLinuxStatxDirectory(path, kind, ok, mode, errno);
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
            bool ok = TryLinuxStatxPath(trimmed, out ushort mode, out int errno);
            if (!ok)
            {
                if (errno is ErrnoEnoent or ErrnoEnotdir)
                {
                    throw new FileNotFoundException($"{kind} not found: '{path}'.", path);
                }

                if (errno == ErrnoEloop)
                {
                    throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
                }

                throw new InvalidDataException(
                    $"{kind} '{path}' could not be verified as a regular file (errno {errno}).");
            }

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

    internal static FileStream OpenRegularNonSymlinkFileForRead(string path, string kind = "File")
    {
        string trimmed = TrimTrailingSeparator(path);
        if (OperatingSystem.IsLinux())
        {
            return OpenLinuxRegularNonSymlinkFile(trimmed, path, kind);
        }

        if (OperatingSystem.IsWindows())
        {
            return OpenWindowsRegularNonSymlinkFile(trimmed, path, kind);
        }

        EnsureRegularNonSymlinkFile(path, kind);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(trimmed, FileMode.Open, FileAccess.Read, FileShare.Read);
            EnsureOpenedRegularFile(stream, path, kind);
            return stream;
        }
        catch
        {
            stream?.Dispose();
            throw;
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
            ValidateWindowsOpenedRegularHandle(stream.SafeFileHandle, path, kind);
        }
        else if (OperatingSystem.IsLinux())
        {
            ValidateLinuxOpenedRegularHandle(stream.SafeFileHandle, path, kind);
        }
    }

    internal static void EnsureLinuxStatxDirectory(
        string path,
        string kind,
        bool statxOk,
        ushort mode,
        int errno)
    {
        if (!statxOk)
        {
            if (errno is ErrnoEnoent or ErrnoEnotdir)
            {
                throw new DirectoryNotFoundException($"{kind} not found: '{path}'.");
            }

            if (errno == ErrnoEloop)
            {
                throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
            }

            throw new InvalidDataException(
                $"{kind} '{path}' could not be verified as a regular directory (errno {errno}).");
        }

        ushort fileType = (ushort)(mode & SIfmt);
        if (fileType == SIflnk)
        {
            throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
        }

        if (fileType != SIfdir)
        {
            throw new InvalidDataException($"{kind} '{path}' must be a regular directory.");
        }
    }

    internal static void EnsureLinuxStatxRegularFd(string path, string kind, bool statxOk, ushort mode)
    {
        if (!statxOk)
        {
            throw new InvalidDataException($"{kind} '{path}' could not be verified as a regular file.");
        }

        if ((mode & SIfmt) != SIfreg)
        {
            throw new InvalidDataException($"{kind} '{path}' must be a regular file.");
        }
    }

    internal static void ValidateLinuxOpenedRegularHandle(SafeFileHandle handle, string path, string kind)
    {
        bool ok = TryLinuxStatxFd(handle, out ushort mode);
        EnsureLinuxStatxRegularFd(path, kind, ok, mode);
    }

    private static FileStream OpenLinuxRegularNonSymlinkFile(string trimmed, string originalPath, string kind)
    {
        int nofollow = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 or Architecture.X86 => LinuxONofollowX64,
            Architecture.Arm64 or Architecture.Arm => LinuxONofollowArm64,
            _ => throw new PlatformNotSupportedException(
                $"Unsupported Linux architecture for atomic file open: {RuntimeInformation.ProcessArchitecture}."),
        };

        int flags = LinuxORdonly | nofollow | LinuxONonblock | LinuxOCloexec;
        byte[] pathUtf8 = EncodeNullTerminatedUtf8(trimmed);

        int fd;
        int errno = 0;
        while (true)
        {
            fd = LinuxOpen(pathUtf8, flags);
            if (fd >= 0)
            {
                break;
            }

            errno = Marshal.GetLastPInvokeError();
            if (errno != ErrnoEintr)
            {
                break;
            }
        }

        if (fd < 0)
        {
            throw errno switch
            {
                ErrnoEloop => new InvalidDataException(
                    $"{kind} '{originalPath}' cannot be a symbolic link or reparse point."),
                ErrnoEnoent or ErrnoEnotdir => new FileNotFoundException(
                    $"{kind} not found: '{originalPath}'.",
                    originalPath),
                ErrnoEisdir => new InvalidDataException(
                    $"{kind} '{originalPath}' must be a regular file, not a directory."),
                ErrnoEacces or ErrnoEperm => new UnauthorizedAccessException(
                    $"Access to {kind} '{originalPath}' is denied."),
                _ => new IOException($"Failed to open {kind} '{originalPath}' (errno {errno})."),
            };
        }

        var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        try
        {
            ValidateLinuxOpenedRegularHandle(handle, originalPath, kind);
            var stream = new FileStream(handle, FileAccess.Read);
            if (!stream.CanSeek)
            {
                stream.Dispose();
                throw new InvalidDataException($"{kind} '{originalPath}' must be a regular seekable file.");
            }

            return stream;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static FileStream OpenWindowsRegularNonSymlinkFile(string trimmed, string originalPath, string kind)
    {
        SafeFileHandle handle = CreateFileW(
            trimmed,
            GenericRead,
            FileShareRead | FileShareDelete,
            nint.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle.IsInvalid)
        {
            int win32Error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (win32Error is ErrorFileNotFound or ErrorPathNotFound)
            {
                throw new FileNotFoundException($"{kind} not found: '{originalPath}'.", originalPath);
            }

            if (win32Error == ErrorAccessDenied)
            {
                if (IsReparsePointOrSymlink(trimmed))
                {
                    throw new InvalidDataException(
                        $"{kind} '{originalPath}' cannot be a symbolic link or reparse point.");
                }

                if (Directory.Exists(trimmed))
                {
                    throw new InvalidDataException(
                        $"{kind} '{originalPath}' must be a regular file, not a directory.");
                }

                throw new UnauthorizedAccessException($"Access to {kind} '{originalPath}' is denied.");
            }

            throw new IOException($"Failed to open {kind} '{originalPath}' (Win32 error {win32Error}).");
        }

        try
        {
            ValidateWindowsOpenedRegularHandle(handle, originalPath, kind);
            var stream = new FileStream(handle, FileAccess.Read);
            if (!stream.CanSeek)
            {
                stream.Dispose();
                throw new InvalidDataException($"{kind} '{originalPath}' must be a regular seekable file.");
            }

            return stream;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ValidateWindowsOpenedRegularHandle(SafeFileHandle handle, string path, string kind)
    {
        if (GetFileType(handle) != FileTypeDisk)
        {
            throw new InvalidDataException($"{kind} '{path}' must be a regular disk file.");
        }

        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info))
        {
            int win32Error = Marshal.GetLastPInvokeError();
            throw new InvalidDataException(
                $"{kind} '{path}' could not be verified as a regular file (Win32 error {win32Error}).");
        }

        if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            throw new InvalidDataException($"{kind} '{path}' cannot be a symbolic link or reparse point.");
        }

        if ((info.FileAttributes & (FileAttributeDirectory | FileAttributeDevice)) != 0)
        {
            throw new InvalidDataException($"{kind} '{path}' must be a regular file.");
        }
    }

    internal static string TrimTrailingSeparator(string path)
    {
        string trimmed = path;
        while (trimmed.Length > 0)
        {
            string next = Path.TrimEndingDirectorySeparator(trimmed);
            if (next.Length == trimmed.Length)
            {
                break;
            }

            trimmed = next;
        }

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
        if (handle.IsInvalid || handle.IsClosed)
        {
            mode = 0;
            return false;
        }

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
        if (value.Contains('\0'))
        {
            throw new InvalidDataException("Path cannot contain an embedded NUL character.");
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[] result = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, 0, value.Length, result, 0);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinuxOpen(byte[] pathname, int flags);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int LinuxStatx(int dirfd, byte[] pathname, int flags, uint mask, byte[] statxbuf);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileType(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation);
}
