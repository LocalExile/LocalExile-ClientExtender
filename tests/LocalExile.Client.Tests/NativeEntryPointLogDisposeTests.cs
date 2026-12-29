using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class NativeEntryPointLogDisposeTests
{
    [Fact]
    public void Shutdown_DisposesManagedLogStreamHandle()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-log-dispose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string logPath = Path.Combine(tempDir, "nativemods-managed.log");
        string? priorLogPath = Environment.GetEnvironmentVariable("LECE_MANAGED_LOG_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logPath);

            // Passing null abiTablePtr opens s_logStream and logs an error line without booting a full runtime.
            int status = NativeEntryPoint.InitializeForNativeHost(nint.Zero);
            Assert.Equal((int)NmStatus.ErrInvalidArg, status);
            Assert.True(File.Exists(logPath));

            NativeEntryPoint.Shutdown();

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
    public void InitializeForNativeHost_CaseOnlyLogPathChangeOnNonWindows_RotatesLogStream()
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
            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logUpper);
            int status1 = NativeEntryPoint.InitializeForNativeHost(nint.Zero);
            Assert.Equal((int)NmStatus.ErrInvalidArg, status1);

            Environment.SetEnvironmentVariable("LECE_MANAGED_LOG_PATH", logLower);
            int status2 = NativeEntryPoint.InitializeForNativeHost(nint.Zero);
            Assert.Equal((int)NmStatus.ErrInvalidArg, status2);

            NativeEntryPoint.Shutdown();

            Assert.True(File.Exists(logUpper));
            Assert.True(File.Exists(logLower));
            Assert.True(new FileInfo(logUpper).Length > 0);
            Assert.True(new FileInfo(logLower).Length > 0);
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
