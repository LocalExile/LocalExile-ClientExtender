using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class HotReloadVfxExtensionsTests
{
    [Theory]
    [InlineData(".fxgraph")]
    [InlineData(".ffx")]
    [InlineData(".pet")]
    [InlineData(".epk")]
    [InlineData(".trl")]
    public void HotReloadAssetOnGameThreadInvalidatesAndRaisesEventForVfxAndShaderNodeTypes(string extension)
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions
        {
            AutoMountMergedCache = false,
        });
        string virtualPath = $"Metadata/Effects/Mods/test-mod/live{extension}";
        string normalized = virtualPath.ToLowerInvariant();
        string? observedMod = null;
        string? observedPath = null;
        host.Loader.AssetHotReloaded += (modId, vp) =>
        {
            observedMod = modId;
            observedPath = vp;
        };

        host.Loader.HotReloadAssetOnGameThread("test-mod", virtualPath);

        Assert.Equal("test-mod", observedMod);
        Assert.Equal(normalized, observedPath);
    }
}
