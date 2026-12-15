using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.UI;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class UiSpriteBuilderTests
{
    [Fact]
    public void BuildSpriteFile_ProducesValidRgba8DdsPairAndPatchJson()
    {
        string temp = CreateTempDir("ui-sprite");
        try
        {
            string input = Path.Combine(temp, "button.png");
            RgbaImage source = CreateTestImage(16, 12);
            File.WriteAllBytes(input, PureImageCodec.EncodePng(source));

            UiSpriteBuildResult result = UiSpriteBuilder.BuildSpriteFile(
                input,
                @"Art\Textures\Mods\Test\Button.dds",
                "Art/2DArt/UIImages/Mods/Test/Button");

            Assert.Equal("Art/Textures/Mods/Test/Button.dds", result.VirtualTexturePath);
            Assert.Equal(UiSpriteBuilder.DefaultFormat, PoeDdsFormat.Rgba8);
            Assert.Equal(16, result.Dds.Width);
            Assert.Equal(12, result.Dds.Height);
            Assert.Equal("DDS "u8.ToArray(), result.Dds.DdsBytes[..4]);

            DdsValidationInfo info = DdsTextureConverter.Validate(result.Dds.DdsBytes, result.Dds.HeaderBytes);
            Assert.Equal(16, info.Width);
            Assert.Equal(12, info.Height);
            Assert.Equal(28u, info.DxgiFormat);
            Assert.Equal(21u, info.PoeHeaderFormat);

            Assert.Equal("Art/2DArt/UIImages/Mods/Test/Button", result.Patch.Name);
            Assert.Equal("Art/Textures/Mods/Test/Button.dds", result.Patch.Texture);
            Assert.Equal(0, result.Patch.X1);
            Assert.Equal(0, result.Patch.Y1);
            Assert.Equal(16, result.Patch.X2);
            Assert.Equal(12, result.Patch.Y2);

            using JsonDocument doc = JsonDocument.Parse(UiSpriteBuilder.SerializePatchEntry(result.Patch));
            JsonElement root = doc.RootElement;
            Assert.Equal(JsonValueKind.Object, root.ValueKind);
            Assert.Equal(result.Patch.Name, root.GetProperty("name").GetString());
            Assert.Equal(result.Patch.Texture, root.GetProperty("texture").GetString());
            Assert.Equal(0, root.GetProperty("x1").GetInt32());
            Assert.Equal(0, root.GetProperty("y1").GetInt32());
            Assert.Equal(16, root.GetProperty("x2").GetInt32());
            Assert.Equal(12, root.GetProperty("y2").GetInt32());

            string output = Path.Combine(temp, "out", "Button.dds");
            DdsTextureConverter.WritePair(output, result.Dds);
            Assert.True(File.Exists(output));
            Assert.True(File.Exists(output + ".header"));
            DdsTextureConverter.Validate(File.ReadAllBytes(output), File.ReadAllBytes(output + ".header"));
        }
        finally
        {
            DeleteTempDir(temp);
        }
    }

    [Fact]
    public void BuildSprite_SupportsBc3AndBc7AndRejectsOpaqueFormats()
    {
        RgbaImage source = CreateTestImage(8, 8);

        DdsOutput bc3 = UiSpriteBuilder.BuildSprite(source, "Art/Textures/Mods/Test/Icon.dds", "Art/2DArt/UIImages/Mods/Test/Icon", PoeDdsFormat.Bc3).Dds;
        DdsValidationInfo bc3Info = DdsTextureConverter.Validate(bc3.DdsBytes, bc3.HeaderBytes);
        Assert.Equal(77u, bc3Info.DxgiFormat);
        Assert.Equal(207u, bc3Info.PoeHeaderFormat);

        DdsOutput bc7 = UiSpriteBuilder.BuildSprite(source, "Art/Textures/Mods/Test/Icon.dds", "Art/2DArt/UIImages/Mods/Test/Icon", PoeDdsFormat.Bc7).Dds;
        DdsValidationInfo bc7Info = DdsTextureConverter.Validate(bc7.DdsBytes, bc7.HeaderBytes);
        Assert.Equal(98u, bc7Info.DxgiFormat);
        Assert.Equal(213u, bc7Info.PoeHeaderFormat);

        Assert.Throws<ArgumentException>(() => UiSpriteBuilder.BuildSprite(source, "Art/Textures/Mods/Test/Icon.dds", "Icon", PoeDdsFormat.Bc1));
        Assert.False(UiSpriteBuilder.IsSupportedUiFormat(PoeDdsFormat.Bc1));
        Assert.False(UiSpriteBuilder.IsSupportedUiFormat(PoeDdsFormat.Bc4));
        Assert.False(UiSpriteBuilder.IsSupportedUiFormat(PoeDdsFormat.Bc5));
    }

    [Fact]
    public void BuildBorderFromGridImage_EmitsEightSlotEntriesAndBorderSnippet()
    {
        var grid = new RgbaImage(30, 30, new byte[30 * 30 * 4]);
        const string prefix = "Art/2DArt/UIImages/Mods/Test/Border";
        const string texture = "Art/Textures/Mods/Test/Border.dds";

        UiBorderBuildResult result = UiSpriteBuilder.BuildBorderFromGridImage(grid, texture, prefix);

        Assert.Equal(8, result.Patches.Count);
        string[] suffixes = ["TopLeft", "Top", "TopRight", "Left", "Right", "BottomLeft", "Bottom", "BottomRight"];
        int[][] expectedRects =
        [
            [0, 0, 10, 10],
            [10, 0, 20, 10],
            [20, 0, 30, 10],
            [0, 10, 10, 20],
            [20, 10, 30, 20],
            [0, 20, 10, 30],
            [10, 20, 20, 30],
            [20, 20, 30, 30],
        ];

        for (int i = 0; i < 8; i++)
        {
            UiSpritePatchEntry patch = result.Patches[i];
            Assert.Equal(prefix + suffixes[i], patch.Name);
            Assert.Equal(texture, patch.Texture);
            Assert.Equal(expectedRects[i][0], patch.X1);
            Assert.Equal(expectedRects[i][1], patch.Y1);
            Assert.Equal(expectedRects[i][2], patch.X2);
            Assert.Equal(expectedRects[i][3], patch.Y2);
        }

        DdsValidationInfo info = DdsTextureConverter.Validate(result.Dds.DdsBytes, result.Dds.HeaderBytes);
        Assert.Equal(30, info.Width);
        Assert.Equal(30, info.Height);

        Assert.StartsWith("border = normal,\n", result.BorderSnippet, StringComparison.Ordinal);
        Assert.EndsWith(";", result.BorderSnippet, StringComparison.Ordinal);
        int previous = -1;
        foreach (string suffix in suffixes)
        {
            int index = result.BorderSnippet.IndexOf('"' + prefix + suffix + '"', StringComparison.Ordinal);
            Assert.True(index > previous, $"Border snippet missing or out of order: {suffix}");
            previous = index;
        }

        using JsonDocument doc = JsonDocument.Parse(UiSpriteBuilder.SerializePatches(result.Patches));
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(8, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public void BuildBorderFromImages_ComposesSeparateSlotImagesAndValidatesCount()
    {
        RgbaImage[] images = Enumerable.Range(0, 8)
            .Select(i => CreateTestImage(6 + (i % 2) * 2, 5 + (i % 3)))
            .ToArray();
        const string prefix = "Art/2DArt/UIImages/Mods/Test/Sliced";
        const string texture = "Art/Textures/Mods/Test/Sliced.dds";

        UiBorderBuildResult result = UiSpriteBuilder.BuildBorderFromImages(images, texture, prefix);

        DdsValidationInfo info = DdsTextureConverter.Validate(result.Dds.DdsBytes, result.Dds.HeaderBytes);
        Assert.Equal(24, info.Width); // 3 * max width (8)
        Assert.Equal(21, info.Height); // 3 * max height (7)
        Assert.Equal(8, result.Patches.Count);

        // Each slot's rectangle is the exact image bounds inside its 3x3 cell.
        int[] cols = [0, 1, 2, 0, 2, 0, 1, 2];
        int[] rows = [0, 0, 0, 1, 1, 2, 2, 2];
        for (int i = 0; i < 8; i++)
        {
            UiSpritePatchEntry patch = result.Patches[i];
            int cellX = cols[i] * 8;
            int cellY = rows[i] * 7;
            Assert.Equal(cellX, patch.X1);
            Assert.Equal(cellY, patch.Y1);
            Assert.Equal(cellX + images[i].Width, patch.X2);
            Assert.Equal(cellY + images[i].Height, patch.Y2);
        }

        Assert.Throws<ArgumentException>(() => UiSpriteBuilder.BuildBorderFromImages(images[..7], texture, prefix));
        Assert.Throws<ArgumentException>(() => UiSpriteBuilder.FormatBorderSnippet(result.Patches.Take(7).ToList()));
    }

    [Fact]
    public void Program_UiSpriteAndUiBorderCommandsWriteFilesAndJson()
    {
        string temp = CreateTempDir("ui-sprite-cli");
        try
        {
            string input = Path.Combine(temp, "button.png");
            File.WriteAllBytes(input, PureImageCodec.EncodePng(CreateTestImage(12, 12)));
            string ddsOut = Path.Combine(temp, "out", "Button.dds");
            string jsonOut = Path.Combine(temp, "out", "button.sprite.json");

            int exit = Program.Main(
            [
                "ui-sprite",
                "--in", input,
                "--out", ddsOut,
                "--texture", "Art/Textures/Mods/CliTest/Button.dds",
                "--name", "Art/2DArt/UIImages/Mods/CliTest/Button",
                "--format", "bc3",
                "--json-out", jsonOut,
            ]);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(ddsOut));
            Assert.True(File.Exists(ddsOut + ".header"));
            Assert.True(File.Exists(jsonOut));
            DdsValidationInfo ddsInfo = DdsTextureConverter.Validate(File.ReadAllBytes(ddsOut), File.ReadAllBytes(ddsOut + ".header"));
            Assert.Equal(77u, ddsInfo.DxgiFormat);
            using (JsonDocument entryDoc = JsonDocument.Parse(File.ReadAllText(jsonOut)))
            {
                Assert.Equal("Art/2DArt/UIImages/Mods/CliTest/Button", entryDoc.RootElement.GetProperty("name").GetString());
                Assert.Equal("Art/Textures/Mods/CliTest/Button.dds", entryDoc.RootElement.GetProperty("texture").GetString());
                Assert.Equal(12, entryDoc.RootElement.GetProperty("x2").GetInt32());
            }

            string gridInput = Path.Combine(temp, "border.png");
            File.WriteAllBytes(gridInput, PureImageCodec.EncodePng(new RgbaImage(18, 18, new byte[18 * 18 * 4])));
            string borderOut = Path.Combine(temp, "out", "Border.dds");
            string borderJsonOut = Path.Combine(temp, "out", "border.sprite.json");

            int borderExit = Program.Main(
            [
                "ui-border",
                "--in", gridInput,
                "--out", borderOut,
                "--texture", "Art/Textures/Mods/CliTest/Border.dds",
                "--name", "Art/2DArt/UIImages/Mods/CliTest/Border",
                "--json-out", borderJsonOut,
            ]);

            Assert.Equal(0, borderExit);
            Assert.True(File.Exists(borderOut));
            Assert.True(File.Exists(borderOut + ".header"));
            using JsonDocument borderDoc = JsonDocument.Parse(File.ReadAllText(borderJsonOut));
            Assert.Equal(JsonValueKind.Array, borderDoc.RootElement.ValueKind);
            Assert.Equal(8, borderDoc.RootElement.GetArrayLength());
        }
        finally
        {
            DeleteTempDir(temp);
        }
    }

    private static RgbaImage CreateTestImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                pixels[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                pixels[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                pixels[i + 2] = 128;
                pixels[i + 3] = (byte)(y % 2 == 0 ? 255 : 128);
            }
        }

        return new RgbaImage(width, height, pixels);
    }

    private static string CreateTempDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lece-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
