using LocalExile.Client.Sdk;
using LocalExile.Client.Waypoint;
using Xunit;

namespace RawAccess.Examples.Tests;

public sealed class RawAccessExamplesTests
{
    // The first SDK release with the raw-access APIs. SdkVersion.Current is bumped by the maintainer at release.
    internal const string SdkRange = ">=1.6.0 <2.0.0";
    private const string SdkFloor = "1.6.0";

    public static TheoryData<string, string, Type> Examples => new()
    {
        { "RawAccess.TextureUploadMeter", "textureuploadmeter", typeof(RawAccess.TextureUploadMeter.Client.TextureUploadMeterMod) },
        { "RawAccess.UiQuadCounter", "uiquadcounter", typeof(RawAccess.UiQuadCounter.Client.UiQuadCounterMod) },
        { "RawAccess.ProjectileHitCounter", "projectilehitcounter", typeof(RawAccess.ProjectileHitCounter.Client.ProjectileHitCounterMod) },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Manifest_DeclaresRawAccessForClient3293dOnly(string folder, string id, Type modType)
    {
        DualModManifest manifest = DualModManifest.LoadFromFile(Path.Combine(FindRepoRoot(), "examples", folder, "mod.json"));

        Assert.Equal(id, manifest.Id);
        Assert.NotNull(manifest.NativeClient);
        Assert.Equal($"{id}.Client.dll", manifest.NativeClient!.Assembly);
        Assert.Equal(modType.Assembly.GetName().Name + ".dll", manifest.NativeClient.Assembly);
        Assert.True(manifest.NativeClient.RawAccess);
        Assert.False(string.IsNullOrWhiteSpace(manifest.NativeClient.RawAccessJustification));
        // The RVAs, expected bytes and patterns were taken from 3.29.3d.
        Assert.Equal("3.29.3d", Assert.Single(manifest.NativeClient.SupportedBuilds));
        Assert.Null(manifest.NativeClient.ServerHalf);
        Assert.Equal(SdkRange, manifest.NativeClient.SdkVersionRange);
        Assert.True(typeof(IClientMod).IsAssignableFrom(modType));
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void InstalledPackage_ValidatesWithOnlyTheRawAccessNotice(string folder, string id, Type modType)
    {
        string staging = Path.Combine(Path.GetTempPath(), "lece-raw-example-" + Guid.NewGuid().ToString("N"), id);
        Directory.CreateDirectory(staging);
        try
        {
            // The installed layout: mod.json and the client assembly in Mods/<id>/.
            File.Copy(Path.Combine(FindRepoRoot(), "examples", folder, "mod.json"), Path.Combine(staging, "mod.json"));
            File.Copy(modType.Assembly.Location, Path.Combine(staging, Path.GetFileName(modType.Assembly.Location)));

            // Validate against the SDK the manifest asks for: the current SDK predates the floor and would reject it.
            Assert.True(SemVer.Parse(SdkFloor).CompareTo(SemVer.Parse(SdkVersion.Current)) > 0, "The floor should be above the released SDK until the maintainer bumps it.");
            ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(staging, SemVer.Parse(SdkFloor));

            string diagnostics = string.Join(Environment.NewLine, report.Diagnostics.Select(d => $"{d.Severity} {d.Code}: {d.Message}"));
            Assert.True(report.IsValid, diagnostics);
            Assert.Contains(report.Warnings, d => d.Code == "NC009");
            // NC009 always flags rawAccess; MAN006 because a client-only mod declares no LocalExile server version.
            Assert.All(report.Warnings, d => Assert.True(d.Code is "NC009" or "MAN006", diagnostics));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(staging)!, recursive: true);
        }
    }

    internal static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "NativeMods.slnx")))
                return dir;
        }

        throw new DirectoryNotFoundException("Could not locate NativeMods repository root.");
    }
}
