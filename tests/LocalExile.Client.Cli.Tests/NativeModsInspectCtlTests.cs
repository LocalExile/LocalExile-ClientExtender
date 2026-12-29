using LocalExile.Client.Cli;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class NativeModsInspectCtlTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("192.0.2.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("example.com", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("", false)]
    public void IsLoopbackHost_ClassifiesLoopbackAndRemoteHosts(string host, bool expected)
    {
        Assert.Equal(expected, NativeModsInspectCommands.IsLoopbackHost(host));
    }

    [Fact]
    public void InspectCtl_RefusesAutoSendingAmbientTokenToRemoteHost()
    {
        string? priorToken = Environment.GetEnvironmentVariable("LECE_CTL_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("LECE_CTL_TOKEN", "secret-test-token");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int exit = NativeModsCliApp.Run(
                ["inspect", "ctl", "--host", "192.0.2.1", "--port", "29090", "health"],
                stdout,
                stderr);

            Assert.Equal(NativeModsCliApp.ExitFailure, exit);
            Assert.Contains("non-loopback host", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("--allow-remote-token", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_CTL_TOKEN", priorToken);
        }
    }
}
