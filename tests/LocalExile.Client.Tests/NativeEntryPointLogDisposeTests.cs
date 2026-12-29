using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class NativeEntryPointLogDisposeTests
{
    [Fact]
    public unsafe void Shutdown_DisposesManagedLogStreamHandle()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-log-dispose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string logPath = Path.Combine(tempDir, "nativemods-managed.log");
        string? priorLogPath = Environment.GetEnvironmentVariable("LECE_MANAGED_LOG_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logPath);

            NmAbiTable table = default;
            table.StructSize = (uint)sizeof(NmAbiTable);
            table.AbiVersion = NativeShimConstants.AbiVersion;

            // Boot with a valid ABI table so s_logStream is genuinely opened and held by the active runtime.
            int status = NativeEntryPoint.InitializeForNativeHost((nint)(&table));
            Assert.Equal((int)NmStatus.Ok, status);
            Assert.NotNull(NativeEntryPoint.ActiveRuntime);
            Assert.True(File.Exists(logPath));

            // Exclusive open must fail while s_logStream is held open before Shutdown().
            Assert.Throws<IOException>(() =>
            {
                using var _ = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            NativeEntryPoint.Shutdown();
            Assert.Null(NativeEntryPoint.ActiveRuntime);

            // Exclusive open & delete succeeds only if s_logStream was disposed and closed.
            using (var exclusive = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusive.Length > 0);
            }

            File.Delete(logPath);
            Assert.False(File.Exists(logPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", priorLogPath);
            NativeEntryPoint.Shutdown();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public unsafe void InitializeForNativeHost_InvalidCallWhileRuntimeActive_DoesNotCloseActiveLogStream()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-log-active-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string logPath = Path.Combine(tempDir, "nativemods-managed.log");
        string? priorLogPath = Environment.GetEnvironmentVariable("LECE_MANAGED_LOG_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logPath);

            NmAbiTable table = default;
            table.StructSize = (uint)sizeof(NmAbiTable);
            table.AbiVersion = NativeShimConstants.AbiVersion;

            int bootStatus = NativeEntryPoint.InitializeForNativeHost((nint)(&table));
            Assert.Equal((int)NmStatus.Ok, bootStatus);
            var active = NativeEntryPoint.ActiveRuntime;
            Assert.NotNull(active);
            Assert.True(File.Exists(logPath));

            // Invalid re-init call must fail without closing the active runtime's log stream or disposing ActiveRuntime.
            int invalidStatus = NativeEntryPoint.InitializeForNativeHost(nint.Zero);
            Assert.Equal((int)NmStatus.ErrInvalidArg, invalidStatus);
            Assert.Same(active, NativeEntryPoint.ActiveRuntime);

            Assert.Throws<IOException>(() =>
            {
                using var _ = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            NativeEntryPoint.Shutdown();
            Assert.Null(NativeEntryPoint.ActiveRuntime);

            using (var exclusive = new FileStream(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusive.Length > 0);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", priorLogPath);
            NativeEntryPoint.Shutdown();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public unsafe void InitializeForNativeHost_CaseOnlyLogPathChangeOnNonWindows_RotatesLogStream()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-log-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string logUpper = Path.Combine(tempDir, "LogA.log");
        string logLower = Path.Combine(tempDir, "loga.log");
        string? priorLogPath = Environment.GetEnvironmentVariable("LECE_MANAGED_LOG_PATH");
        try
        {
            NmAbiTable table = default;
            table.StructSize = (uint)sizeof(NmAbiTable);
            table.AbiVersion = NativeShimConstants.AbiVersion;

            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logUpper);
            int status1 = NativeEntryPoint.InitializeForNativeHost((nint)(&table));
            Assert.Equal((int)NmStatus.Ok, status1);
            Assert.NotNull(NativeEntryPoint.ActiveRuntime);
            NativeEntryPoint.WriteLog("upper");
            Assert.True(File.Exists(logUpper));

            Assert.Throws<IOException>(() =>
            {
                using var _ = new FileStream(logUpper, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            // Change only path casing and write directly without CloseLogStream() so s_logStream is non-null
            // and the OS-aware path comparison genuinely rotates the active stream.
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logLower);
            NativeEntryPoint.WriteLog("lower");
            Assert.True(File.Exists(logLower));

            // logUpper must be unlocked after rotation and contain only "upper", while logLower stays held until Shutdown().
            using (var exclusiveUpper = new FileStream(logUpper, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusiveUpper.Length > 0);
            }

            string upperContent = File.ReadAllText(logUpper);
            Assert.Contains("upper", upperContent, StringComparison.Ordinal);
            Assert.DoesNotContain("lower", upperContent, StringComparison.Ordinal);

            Assert.Throws<IOException>(() =>
            {
                using var _ = new FileStream(logLower, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            NativeEntryPoint.Shutdown();
            Assert.Null(NativeEntryPoint.ActiveRuntime);

            using (var exclusiveLower = new FileStream(logLower, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusiveLower.Length > 0);
            }

            string lowerContent = File.ReadAllText(logLower);
            Assert.Contains("lower", lowerContent, StringComparison.Ordinal);
            Assert.DoesNotContain("upper", lowerContent, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", priorLogPath);
            NativeEntryPoint.Shutdown();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public unsafe void InitializeForNativeHost_RejectedCallWithDifferentLogPath_DoesNotCloseOrRotateActiveLogStream()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-log-norotate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string activeLogPath = Path.Combine(tempDir, "active.log");
        string rejectedLogPath = Path.Combine(tempDir, "rejected.log");
        string? priorLogPath = Environment.GetEnvironmentVariable("LECE_MANAGED_LOG_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", activeLogPath);

            NmAbiTable validTable = default;
            validTable.StructSize = (uint)sizeof(NmAbiTable);
            validTable.AbiVersion = NativeShimConstants.AbiVersion;

            int bootStatus = NativeEntryPoint.InitializeForNativeHost((nint)(&validTable));
            Assert.Equal((int)NmStatus.Ok, bootStatus);
            var active = NativeEntryPoint.ActiveRuntime;
            Assert.NotNull(active);
            Assert.True(File.Exists(activeLogPath));

            // Point LECE_MANAGED_LOG_PATH elsewhere and issue rejected calls (null pointer and ABI mismatch).
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", rejectedLogPath);

            Assert.Equal((int)NmStatus.ErrInvalidArg, NativeEntryPoint.InitializeForNativeHost(nint.Zero));

            NmAbiTable badTable = default;
            badTable.StructSize = (uint)sizeof(NmAbiTable);
            badTable.AbiVersion = NativeShimConstants.AbiVersion ^ 0xFFu;
            Assert.Equal((int)NmStatus.ErrInvalidArg, NativeEntryPoint.InitializeForNativeHost((nint)(&badTable)));

            Assert.Same(active, NativeEntryPoint.ActiveRuntime);

            // Active runtime's log stream must still be open on activeLogPath.
            Assert.Throws<IOException>(() =>
            {
                using var _ = new FileStream(activeLogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            // Rejected call wrote to rejectedLogPath without retaining or rotating s_logStream to it.
            using (var exclusiveRejected = new FileStream(rejectedLogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusiveRejected.Length > 0);
            }

            NativeEntryPoint.Shutdown();
            Assert.Null(NativeEntryPoint.ActiveRuntime);

            using (var exclusiveActive = new FileStream(activeLogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(exclusiveActive.Length > 0);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", priorLogPath);
            NativeEntryPoint.Shutdown();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
