using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

/// <summary>The opt-in BC7 and maximum-size options of the GLB texture conversion.</summary>
[Collection(nameof(ConsoleWriterCollection))]
public sealed class GlbTextureCompressionTests
{
    private const string Flat = "Art/m/flat-normal.dds";

    [Fact]
    public void Bc7Textures_DeclaresAndWritesBc7ForTheRgbaMapsOnly()
    {
        GlbScene scene = GlbParser.Parse(Lece160AssetPipelineTests.BuildSyntheticPbrGlb());
        PoeFmtAssetBundle plain = GlbToFmtConverter.Convert(scene, Options(bc7: false));
        PoeFmtAssetBundle bc7 = GlbToFmtConverter.Convert(scene, Options(bc7: true));
        PoeMaterialTextureBinding binding = Assert.Single(bc7.MaterialBindings!);
        Assert.True(binding.UseBc7);
        Assert.False(Assert.Single(plain.MaterialBindings!).UseBc7);

        // The .mat names the same files; only the RGBA8 maps change their declared format.
        Assert.Equal(
            ["BC7", "BC7", "BC7", "BC4", "DXT1"],
            DeclaredFormats(bc7.Files[binding.MaterialPath], binding));
        Assert.Equal(
            ["Uncompressed", "Uncompressed", "Uncompressed", "BC4", "DXT1"],
            DeclaredFormats(plain.Files[binding.MaterialPath], Assert.Single(plain.MaterialBindings!)));

        GlbTextureSet written = GlbTextureWriter.BuildMaterialTextures(scene, bc7.MaterialBindings!, bc7.FlatNormalTexturePath);
        GlbTextureSet reference = GlbTextureWriter.BuildMaterialTextures(scene, plain.MaterialBindings!, plain.FlatNormalTexturePath);
        string[] rgbaMaps = [binding.AlbedoPath, binding.NormalPath, binding.MetallicRoughnessPath!];
        foreach (var (path, texture) in written.Files)
        {
            var expected = reference.Files.Single(f => f.Key == path).Value;
            if (!rgbaMaps.Contains(path))
            {
                Assert.Equal(expected.DdsBytes, texture.DdsBytes);
                continue;
            }

            Assert.Equal(98u, DdsTextureConverter.Validate(texture.DdsBytes, texture.HeaderBytes).DxgiFormat);
            Assert.True(MeanError(PureImageCodec.DecodeDds(expected.DdsBytes), PureImageCodec.DecodeDds(texture.DdsBytes)) < 3.0, path);
        }
    }

    [Fact]
    public void Bc7Textures_NormalMapWithIndependentChannels_UsesMode5()
    {
        // X varies across a block and Y down it: no single line through colour space fits that (mode 6).
        var source = new RgbaImage(16, 16, new byte[16 * 16 * 4]);
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                int p = ((y * 16) + x) * 4;
                source.Pixels[p] = (byte)(40 + (x % 4 * 50));
                source.Pixels[p + 1] = (byte)(40 + (y % 4 * 50));
                source.Pixels[p + 2] = 255;
                source.Pixels[p + 3] = 255;
            }
        }

        GlbScene scene = WithImages(source);
        PoeMaterialTextureBinding plain = AlbedoOnly() with
        {
            NormalPath = "Art/m/n.dds", BaseColorImageIndex = null, NormalImageIndex = 0,
        };

        RgbaImage expected = PureImageCodec.DecodeDds(
            GlbTextureWriter.BuildMaterialTextures(scene, [plain], Flat).Files.Single(f => f.Key == plain.NormalPath).Value.DdsBytes);
        DdsOutput written = GlbTextureWriter.BuildMaterialTextures(scene, [plain with { UseBc7 = true }], Flat)
            .Files.Single(f => f.Key == plain.NormalPath).Value;

        // The first block of the first mip is a mode 5 block, and it decodes to the source.
        Assert.Equal(0x20, written.DdsBytes[148] & 0x3F);
        Assert.True(MeanError(expected, PureImageCodec.DecodeDds(written.DdsBytes)) < 1.0);

        // The plain BC7 encoder is unchanged: mode 6 only.
        DdsOutput mode6 = DdsTextureConverter.ConvertFromRgba(expected, PoeDdsFormat.Bc7);
        Assert.Equal(0x40, mode6.DdsBytes[148] & 0x7F);
        Assert.True(MeanError(expected, PureImageCodec.DecodeDds(mode6.DdsBytes)) > 5.0);
    }

    [Fact]
    public void Bc7Textures_BindingsThatDisagreeAboutAFile_Throw()
    {
        GlbScene scene = GlbParser.Parse(Lece160AssetPipelineTests.BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding first = Assert.Single(GlbToFmtConverter.Convert(scene, Options(bc7: false)).MaterialBindings!);

        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [first, first with { UseBc7 = true }], Flat));
        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(
            scene, [first, first with { MaterialPath = "Art/m/other.mat", UseBc7 = true }], Flat));
    }

    [Theory]
    [InlineData(32, 16, 8, 8, 4)] // longest side to the limit, aspect kept
    [InlineData(20, 12, 8, 8, 4)] // 12 * 8 / 20 rounds to 5; a multiple of 4 stays one for block compression
    [InlineData(10, 6, 8, 8, 5)]  // never was a multiple of 4
    [InlineData(8, 8, 8, 8, 8)]   // already fits
    [InlineData(16, 8, 0, 16, 8)] // no limit
    public void MaxTextureSize_DownscalesTheLongestSide(int width, int height, int max, int expectedWidth, int expectedHeight)
    {
        GlbScene scene = WithImages(RgbaImage.CreateSolid(width, height, 10, 20, 30, 255));

        GlbTextureSet set = GlbTextureWriter.BuildMaterialTextures(scene, [AlbedoOnly()], Flat, 0, max);

        RgbaImage albedo = PureImageCodec.DecodeDds(set.Files.Single(f => f.Key == "Art/m/a.dds").Value.DdsBytes);
        Assert.Equal((expectedWidth, expectedHeight), (albedo.Width, albedo.Height));
    }

    [Fact]
    public void MaxTextureSize_DoesNotWeighDataChannelsByAlpha()
    {
        // Roughness 0 everywhere puts alpha 0 in the packed normal; the normal in R and G has to survive the downscale.
        var normal = RgbaImage.CreateSolid(16, 16, 60, 200, 255, 255);
        var roughness = RgbaImage.CreateSolid(16, 16, 255, 0, 0, 255);
        GlbScene scene = WithImages(normal, roughness);
        PoeMaterialTextureBinding binding = AlbedoOnly() with { NormalPath = "Art/m/a_normal.dds", NormalImageIndex = 0, MetallicRoughnessImageIndex = 1 };

        GlbTextureSet set = GlbTextureWriter.BuildMaterialTextures(scene, [binding], Flat, 0, 4);

        RgbaImage packed = PureImageCodec.DecodeDds(set.Files.Single(f => f.Key == "Art/m/a_normal.dds").Value.DdsBytes);
        Assert.Equal((4, 4), (packed.Width, packed.Height));
        Assert.Equal([60, 200, 255, 0], packed.Pixels.Take(4).Select(b => (int)b));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void MaxTextureSize_OutOfRange_Throws(int max)
    {
        GlbScene scene = WithImages(RgbaImage.CreateSolid(8, 8, 1, 2, 3, 255));

        Assert.Throws<ArgumentOutOfRangeException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [AlbedoOnly()], Flat, 0, max));
    }

    [Theory]
    [InlineData("convert-glb-fmt")]
    [InlineData("convert-glb-smd")]
    public void Cli_TextureOptions_NeedTexturesAndAValidSize(string command)
    {
        string[] io = [command, "--in", "missing.glb", "--out", "unused"];

        Assert.Equal(2, Program.Main([.. io, "--bc7"]));
        Assert.Equal(2, Program.Main([.. io, "--max-texture-size", "1024"]));
        Assert.Equal(2, Program.Main([.. io, "--textures", "--bc7", "yes"]));
        foreach (string bad in new[] { "0", "3", "-4", "8193", "big" })
        {
            var error = new StringWriter();
            TextWriter previous = Console.Error;
            Console.SetError(error);
            try
            {
                Assert.Equal(2, Program.Main([.. io, "--textures", "--max-texture-size", bad]));
            }
            finally
            {
                Console.SetError(previous);
            }

            Assert.Contains("--max-texture-size", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Cli_Bc7AndMaxTextureSize_WriteWhatTheMatDeclares()
    {
        string dir = Directory.CreateTempSubdirectory("lece-bc7-").FullName;
        try
        {
            string glb = Path.Combine(dir, "relic.glb");
            File.WriteAllBytes(glb, Lece160AssetPipelineTests.BuildSyntheticPbrGlb());
            string output = Path.Combine(dir, "out");

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glb, "--out", output, "--name", "relic", "--textures", "--bc7", "--max-texture-size", "4"]));

            string mat = File.ReadAllText(Assert.Single(Directory.GetFiles(output, "*.mat", SearchOption.AllDirectories)), Encoding.Unicode);
            using JsonDocument json = JsonDocument.Parse(mat);
            foreach (JsonElement entry in json.RootElement.GetProperty("textures").EnumerateArray())
            {
                string file = Path.Combine(output, entry.GetProperty("filename").GetString()!.Replace('/', Path.DirectorySeparatorChar));
                var info = DdsTextureConverter.Validate(File.ReadAllBytes(file), File.ReadAllBytes(file + ".header"));
                Assert.Equal(entry.GetProperty("format").GetString() == "BC7", info.DxgiFormat == 98u);
                Assert.True(info.Width <= 4 && info.Height <= 4, file);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static PoeFmtMeshOptions Options(bool bc7) => new()
    {
        ArtBasePath = "Art/m",
        MetadataBasePath = "Metadata/m",
        ModelBaseName = "relic",
        ObjectBaseName = "relic",
        Bc7Textures = bc7,
    };

    /// <summary>The formats the .mat lists for albedo, normal, metallic-roughness, occlusion and emissive.</summary>
    private static string[] DeclaredFormats(byte[] mat, PoeMaterialTextureBinding b)
    {
        using JsonDocument json = JsonDocument.Parse(Encoding.Unicode.GetString(mat).TrimStart('\uFEFF'));
        var formats = json.RootElement.GetProperty("textures").EnumerateArray()
            .ToDictionary(t => t.GetProperty("filename").GetString()!, t => t.GetProperty("format").GetString()!);
        return new[] { b.AlbedoPath, b.NormalPath, b.MetallicRoughnessPath!, b.OcclusionPath!, b.EmissivePath! }
            .Select(path => formats[path]).ToArray();
    }

    private static double MeanError(RgbaImage a, RgbaImage b)
    {
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        return a.Pixels.Zip(b.Pixels, (x, y) => Math.Abs(x - y)).Average();
    }

    private static GlbScene WithImages(params RgbaImage[] images) =>
        GlbParser.Parse(Lece160AssetPipelineTests.BuildSyntheticPbrGlb()) with
        {
            Images = [.. images.Select(i => new GlbImage("image/png", PureImageCodec.EncodePng(i)))],
        };

    private static PoeMaterialTextureBinding AlbedoOnly() =>
        new("Art/m/a.mat", "Art/m/a.dds", Flat, null, null, null,
            BaseColorImageIndex: 0, NormalImageIndex: null, MetallicRoughnessImageIndex: null, OcclusionImageIndex: null,
            EmissiveImageIndex: null, "OPAQUE", 0.5f, 1f, 1f, 1f, 1f, System.Numerics.Vector3.Zero);
}