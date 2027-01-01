using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

public sealed class Batch4WaypointHardeningTests
{
    [Fact]
    public void DualModManifest_DefaultsAreRaised_AndMaxManifestBytesIsEnforced()
    {
        Assert.Equal(1024 * 1024, DualModManifest.MaxManifestBytes);
        Assert.Equal(512L * 1024 * 1024, DualModManifest.MaxPackageBytes);
        Assert.Equal(10_000, DualModManifest.MaxPackageFiles);

        // >128 KiB manifest succeeds under new 1 MiB default, fails when tighter cap is passed.
        string padding = new('x', 200 * 1024);
        string json = $"{{\"id\":\"big-manifest\",\"description\":\"{padding}\"}}";
        DualModManifest parsed = DualModManifest.Parse(json);
        Assert.Equal("big-manifest", parsed.Id);
        Assert.Throws<InvalidDataException>(
            () => DualModManifest.Parse(json, fallbackFolderId: null, maxManifestBytes: 128 * 1024));
    }

    [Fact]
    public void DualModPackageValidator_ThreadsMaxManifestBytesToManifestLoader()
    {
        DirectoryInfo tmp = Directory.CreateTempSubdirectory("lece-b4-wp-");
        try
        {
            string padding = new('p', 2048);
            File.WriteAllText(Path.Combine(tmp.FullName, "mod.json"),
                $"{{\"id\":\"pkg-cap\",\"name\":\"Cap\",\"version\":\"1.0.0\",\"description\":\"{padding}\"}}");

            ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(
                tmp.FullName,
                currentSdkVersion: null,
                options: new PackageValidationOptions(MaxManifestBytes: 512));
            Assert.Contains(report.Errors, d => d.Code == "PKG008");
        }
        finally
        {
            tmp.Delete(true);
        }
    }

    [Fact]
    public void DualModManifest_RejectsNonPositiveMaxManifestBytes_AndUsesBoundedFileRead()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DualModManifest.Parse("{\"id\":\"x\"}", fallbackFolderId: null, maxManifestBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DualModManifest.Parse("{\"id\":\"x\"}", fallbackFolderId: null, maxManifestBytes: -5));

        DirectoryInfo tmp = Directory.CreateTempSubdirectory("lece-b4-wp-bound-");
        try
        {
            string path = Path.Combine(tmp.FullName, "mod.json");
            File.WriteAllText(path, $"{{\"id\":\"bound\",\"description\":\"{new string('a', 512)}\"}}");

            Assert.Throws<ArgumentOutOfRangeException>(() => DualModManifest.LoadFromFile(path, maxManifestBytes: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => DualModManifest.LoadFromFile(path, maxManifestBytes: -1));
            Assert.Throws<InvalidDataException>(() => DualModManifest.LoadFromFile(path, maxManifestBytes: 128));
            Assert.Equal("bound", DualModManifest.LoadFromFile(path, maxManifestBytes: 1024).Id);
        }
        finally
        {
            tmp.Delete(true);
        }
    }

    [Fact]
    public void ModBundlePacker_RejectsOversizedEntryBeforeReadingIntoRam()
    {
        DirectoryInfo srcDir = Directory.CreateTempSubdirectory("lece-b4-pack-src-");
        DirectoryInfo outDir = Directory.CreateTempSubdirectory("lece-b4-pack-out-");
        try
        {
            string bigPath = Path.Combine(srcDir.FullName, "huge.bin");
            using (FileStream fs = File.Create(bigPath))
            {
                fs.SetLength((long)ModBundlePacker.MaxEntryUncompressedBytes + 1);
            }

            Assert.Throws<InvalidDataException>(
                () => ModBundlePacker.Pack("oversize-mod", "1.0.0", srcDir.FullName, outDir.FullName));
        }
        finally
        {
            srcDir.Delete(true);
            outDir.Delete(true);
        }
    }

    [Fact]
    public void ModBundlePacker_RejectsTextExpansionPastMaxEntryBytes()
    {
        DirectoryInfo srcDir = Directory.CreateTempSubdirectory("lece-b4-pack-exp-src-");
        DirectoryInfo outDir = Directory.CreateTempSubdirectory("lece-b4-pack-exp-out-");
        try
        {
            // 33 MiB of '\n' expands 4x to 132 MiB UTF-16LE CRLF (> 128 MiB limit).
            string txtPath = Path.Combine(srcDir.FullName, "expand.txt");
            byte[] block = new byte[1024 * 1024];
            Array.Fill(block, (byte)'\n');
            using (FileStream fs = File.Create(txtPath))
            {
                for (int i = 0; i < 33; i++)
                {
                    fs.Write(block, 0, block.Length);
                }
            }

            Assert.Throws<InvalidDataException>(
                () => ModBundlePacker.Pack("expand-mod", "1.0.0", srcDir.FullName, outDir.FullName));
        }
        finally
        {
            srcDir.Delete(true);
            outDir.Delete(true);
        }
    }
}
