using LocalExile.Client.AssetPipeline.Dds;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class LoadingScreenDdsTests
{
    [Fact]
    public void ConvertDds_LoadingScreenPreset_Produces2844x1600Bc1With12MipsAndHeader()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            // 4:3 source image: red top strip, green center band, blue bottom strip.
            // Cover crop to 2844x1600 (~16:9) should crop the top and bottom strips and keep the center band.
            const int srcW = 64;
            const int srcH = 48;
            byte[] pixels = new byte[srcW * srcH * 4];
            for (int y = 0; y < srcH; y++)
            {
                (byte r, byte g, byte b) = y < 5
                    ? ((byte)255, (byte)0, (byte)0)
                    : y >= srcH - 5
                        ? ((byte)0, (byte)0, (byte)255)
                        : ((byte)20, (byte)200, (byte)40);
                for (int x = 0; x < srcW; x++)
                {
                    int i = ((y * srcW) + x) * 4;
                    pixels[i] = r;
                    pixels[i + 1] = g;
                    pixels[i + 2] = b;
                    pixels[i + 3] = 255;
                }
            }

            string inPath = Path.Combine(root.FullName, "wp.png");
            string outPath = Path.Combine(root.FullName, "wp.dds");
            File.WriteAllBytes(inPath, PureImageCodec.EncodePng(new RgbaImage(srcW, srcH, pixels)));

            int exit = Program.Main(["convert-dds", "--in", inPath, "--out", outPath, "--preset", "loading-screen"]);
            Assert.Equal(0, exit);
            Assert.True(File.Exists(outPath));
            Assert.True(File.Exists(outPath + ".header"));

            byte[] ddsBytes = File.ReadAllBytes(outPath);
            byte[] headerBytes = File.ReadAllBytes(outPath + ".header");
            DdsValidationInfo info = DdsTextureConverter.Validate(ddsBytes, headerBytes);

            Assert.Equal(2844, info.Width);
            Assert.Equal(1600, info.Height);
            Assert.Equal(12, info.MipCount);
            Assert.Equal(71u, info.DxgiFormat); // DXGI_FORMAT_BC1_UNORM
            Assert.Equal(205u, info.PoeHeaderFormat); // PoE BC1 header enum (0xCD)

            // Decode top-left pixel of mip 0: red top strip (rows 0..5) must have been cropped away by cover fit.
            RgbaImage decoded = PureImageCodec.DecodeDds(ddsBytes);
            Assert.Equal(2844, decoded.Width);
            Assert.Equal(1600, decoded.Height);
            Assert.True(
                decoded.Pixels[1] > decoded.Pixels[0] + 100,
                "Expected green center band at top edge after cover crop.");
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void ResizeWithFit_CoverAndContain_PreserveAspectCorrectly()
    {
        // 40x20 (2:1) solid yellow image with red left/right 4px margins.
        const int w = 40;
        const int h = 20;
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool edge = x < 4 || x >= w - 4;
                int i = ((y * w) + x) * 4;
                px[i] = 240;
                px[i + 1] = edge ? (byte)0 : (byte)220;
                px[i + 2] = 0;
                px[i + 3] = 255;
            }
        }

        var src = new RgbaImage(w, h, px);

        // Cover into 20x20 square: crops left 10px and right 10px -> no red margin remains.
        RgbaImage covered = src.ResizeWithFit(20, 20, ImageFitMode.Cover);
        Assert.Equal(20, covered.Width);
        Assert.Equal(20, covered.Height);
        Assert.True(covered.Pixels[1] > 180, "Cover crop should remove left/right red margins.");

        // Contain into 20x20 square: scales to 20x10 centered -> top/bottom 5px are opaque black, center is yellow.
        RgbaImage contained = src.ResizeWithFit(20, 20, ImageFitMode.Contain);
        Assert.Equal(20, contained.Width);
        Assert.Equal(20, contained.Height);
        Assert.Equal(0, contained.Pixels[0]);
        Assert.Equal(0, contained.Pixels[1]);
        Assert.Equal(0, contained.Pixels[2]);
        Assert.Equal(255, contained.Pixels[3]);
        int center = ((10 * 20) + 10) * 4;
        Assert.True(contained.Pixels[center] > 200 && contained.Pixels[center + 1] > 180);
    }

    [Theory]
    [InlineData("--preset", "unknown")]
    [InlineData("--fit", "invalid")]
    [InlineData("--width", "0")]
    [InlineData("--height", "99999")]
    public void ConvertDds_InvalidResizeOrPresetOptions_ReturnsNonZero(string opt, string value)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string inPath = Path.Combine(root.FullName, "in.png");
            string outPath = Path.Combine(root.FullName, "out.dds");
            File.WriteAllBytes(inPath, PureImageCodec.EncodePng(RgbaImage.CreateSolid(8, 8, 10, 20, 30, 255)));

            int exit = Program.Main(["convert-dds", "--in", inPath, "--out", outPath, opt, value]);
            Assert.NotEqual(0, exit);
            Assert.False(File.Exists(outPath));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
