using System.Reflection;
using LocalExile.Client.Host.Loading;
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
    public void HotReloadAssetExtensionsIncludesVfxAndShaderNodeTypes(string extension)
    {
        FieldInfo? field = typeof(ClientModLoader).GetField(
            "HotReloadAssetExtensions",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);

        var extensions = Assert.IsAssignableFrom<IReadOnlySet<string>>(field.GetValue(null));
        Assert.Contains(extension, extensions);
    }
}
