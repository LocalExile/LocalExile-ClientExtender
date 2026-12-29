using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using Xunit;

namespace LocalExile.Client.Tests;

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
}
