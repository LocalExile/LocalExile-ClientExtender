using LocalExile.Client.Host.Services;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class OverlayControlServerTokenTests
{
    [Fact]
    public void WriteOwnerOnlyTokenFile_WritesTokenSafelyAndReplacesExistingFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-token-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string tokenPath = Path.Combine(tempDir, "lece-ctl-29090.token");
            File.WriteAllText(tokenPath, "old-token");

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    tokenPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }

            OverlayControlServer.WriteOwnerOnlyTokenFile(tokenPath, "new-secret-token");
            Assert.Equal("new-secret-token", File.ReadAllText(tokenPath));

            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode mode = File.GetUnixFileMode(tokenPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);

                // Pre-existing symlink must be atomically replaced without writing through to its target.
                string decoyTarget = Path.Combine(tempDir, "decoy.txt");
                File.WriteAllText(decoyTarget, "untouched");
                File.Delete(tokenPath);
                File.CreateSymbolicLink(tokenPath, decoyTarget);

                OverlayControlServer.WriteOwnerOnlyTokenFile(tokenPath, "fresh-token");
                Assert.Equal("untouched", File.ReadAllText(decoyTarget));
                Assert.Equal("fresh-token", File.ReadAllText(tokenPath));
                Assert.Null(new FileInfo(tokenPath).LinkTarget);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(tokenPath));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
