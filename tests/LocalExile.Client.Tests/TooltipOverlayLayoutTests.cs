using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using System.Globalization;
using System.Text.RegularExpressions;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class TooltipOverlayLayoutTests
{
    private const float LabelWidth = 560f;

    [Fact]
    public void WidthEstimate_StaysOnTheWideSideOfWhatTheGameDrew()
    {
        // Measured on 3.29.3d: this sentence drew 526 units wide and fit a 560-wide label; 24 W's did not.
        float sentence = TooltipService.EstimateTextWidth("This first line is long on purpose so that it");
        Assert.InRange(sentence, 526f, LabelWidth);
        Assert.True(TooltipService.EstimateTextWidth(new string('W', 24)) > LabelWidth);
    }

    [Fact]
    public void LongLines_WrapAtWordsToRowsThatFitTheLabel()
    {
        const string text = "This first line is long on purpose so that it needs wrapping more than once in a tooltip.";
        List<string> rows = TooltipService.WrapTooltipLine(text, LabelWidth).ToList();

        Assert.Equal("This first line is long on purpose so that it", rows[0]);
        Assert.All(rows, r => Assert.True(TooltipService.EstimateTextWidth(r) <= LabelWidth, r));
        Assert.Equal(text, string.Join(' ', rows));

        // Each break is at the last word that fits: the next row's first word would not have fitted.
        for (int i = 0; i < rows.Count - 1; i++)
        {
            string nextWord = rows[i + 1].Split(' ')[0];
            Assert.True(TooltipService.EstimateTextWidth(rows[i] + " " + nextWord) > LabelWidth, rows[i]);
        }
    }

    [Fact]
    public void AWordWiderThanTheLabel_IsSplitAndNothingIsLost()
    {
        string ws = new('W', 46);
        List<string> rows = TooltipService.WrapTooltipLine($"{ws} end", LabelWidth).ToList();

        Assert.True(rows.Count >= 3);
        Assert.All(rows, r => Assert.True(TooltipService.EstimateTextWidth(r) <= LabelWidth, r));
        Assert.Equal(ws + "end", string.Concat(rows).Replace(" ", string.Empty, StringComparison.Ordinal));
        Assert.EndsWith("end", rows[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitNewlinesAndShortLines_AreKept()
    {
        Assert.Equal(["Short line", "", "Next"], TooltipService.WrapTooltipLine("Short line\r\n\nNext", LabelWidth).ToList());
        Assert.Equal([string.Empty], TooltipService.WrapTooltipLine(null, LabelWidth).ToList());
    }

    [Fact]
    public async Task SpacesAroundText_NeverBecomeBlankRows()
    {
        Assert.Equal(["abc"], await WrapWithin5s("abc" + new string(' ', 60)));
        Assert.Equal([string.Empty], await WrapWithin5s(new string(' ', 80)));
        Assert.Equal(["word"], await WrapWithin5s(new string(' ', 60) + "word"));

        // Whitespace other than spaces (tabs, no-break spaces) must not stop the wrapping from moving on.
        Assert.Equal(["word"], await WrapWithin5s(new string('\t', 60) + "word"));
        Assert.Equal(["word"], await WrapWithin5s(new string('\u00A0', 30) + "word"));
        Assert.Equal(["word"], await WrapWithin5s(new string(' ', 10) + new string('\t', 50) + "word"));
        Assert.Equal([string.Empty], await WrapWithin5s(new string('\t', 60)));

        // Indentation before a word wider than the label is not a break point.
        List<string> rows = await WrapWithin5s("  " + new string('W', 46));
        Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(r)));
        Assert.StartsWith("  W", rows[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVeryLongLine_WrapsQuickly()
    {
        // Only 24 rows are shown, so filling them must not cost time in proportion to the whole line.
        string huge = string.Join(' ', Enumerable.Repeat("word", 400_000));
        // Timed on the worker, so a busy thread pool does not count.
        (List<string> rows, long ms) = await Task.Run(() =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            List<string> wrapped = TooltipService.WrapTooltipLine(huge, LabelWidth).Take(30).ToList();
            return (wrapped, watch.ElapsedMilliseconds);
        }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(30, rows.Count);
        Assert.True(ms < 100, $"30 rows of a 2,000,000-character line took {ms} ms");
    }

    [Fact]
    public void CharactersWiderThanTheLabel_GetARowEach_WithoutABlankRowAfter()
    {
        Assert.Equal(["W", "W"], TooltipService.WrapTooltipLine("WW", 20f).ToList());
        Assert.Equal(["\U0001F600", "\U0001F600"], TooltipService.WrapTooltipLine("\U0001F600\U0001F600", 20f).ToList());
    }

    // A wrapping loop that stops moving on fails as a named timeout instead of hanging the run.
    private static Task<List<string>> WrapWithin5s(string text)
        => Task.Run(() => TooltipService.WrapTooltipLine(text, LabelWidth).ToList()).WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public void TextOutsideAscii_IsEstimatedAsTheWidestCharacter_AndPairsAreNotSplit()
    {
        Assert.Equal(TooltipService.EstimateTextWidth("WW"), TooltipService.EstimateTextWidth("\u6F22\u5B57"));

        string emoji = string.Concat(Enumerable.Repeat("\U0001F600", 30));
        List<string> rows = TooltipService.WrapTooltipLine(emoji, LabelWidth).ToList();
        Assert.True(rows.Count > 1);
        Assert.All(rows, r => Assert.False(char.IsHighSurrogate(r[^1]), "a row ends inside a surrogate pair"));
        Assert.Equal(emoji, string.Concat(rows));

        string title = TooltipService.FitTooltipTitle(emoji, LabelWidth);
        Assert.False(char.IsHighSurrogate(title[^4]));
        Assert.EndsWith("...", title, StringComparison.Ordinal);
    }

    [Fact]
    public void ATitleTooWideForTheLabel_IsShortenedWithAnEllipsis()
    {
        Assert.Equal("Tooltip probe title", TooltipService.FitTooltipTitle("Tooltip probe title", LabelWidth));
        Assert.Equal(string.Empty, TooltipService.FitTooltipTitle(null, LabelWidth));

        string longTitle = string.Join(' ', Enumerable.Repeat("Exceptionally long", 6));
        string fitted = TooltipService.FitTooltipTitle(longTitle, LabelWidth);
        Assert.EndsWith("...", fitted, StringComparison.Ordinal);
        Assert.StartsWith(fitted[..^3], longTitle, StringComparison.Ordinal);
        Assert.True(TooltipService.EstimateTextWidth(fitted) * 1.25f <= LabelWidth, fitted);
        Assert.True(fitted.Length > 20, fitted);
    }

    [Fact]
    public void TheOverlay_LandsWhereAsked_WhenTheGameCentresRootWindows()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        // Like 3.29.3d: a root window's position is an offset from where the game centres it, so it depends on size.
        bridge.SimulatedPositionMapping = (rect, x, y) => (x + ((2844f - rect.Width) / 2f), y + ((1600f - rect.Height) / 2f));
        using var host = new ClientHostRuntime(bridge);

        host.Tooltips.ShowTooltip(TooltipContent.FromLines("Title", [new TooltipLine("One line")]), 568f, 400f);
        IUiWindow overlay = host.Tooltips.OverlayWindow!;
        Assert.Equal((568f, 400f), (overlay.Rect.X, overlay.Rect.Y));
        float shortHeight = overlay.Rect.Height;

        // Taller content changes the centring offset; the overlay must still land at the asked corner.
        TooltipContent tall = TooltipContent.FromLines("Title", Enumerable.Range(0, 8).Select(i => new TooltipLine($"Line {i}")).ToList());
        host.Tooltips.ShowTooltip(tall, 100f, 200f);
        Assert.True(overlay.Rect.Height > shortHeight);
        Assert.Equal((100f, 200f), (overlay.Rect.X, overlay.Rect.Y));
        Assert.Equal((100f, 200f), host.Tooltips.CustomTooltipPosition);

    }

    [Fact]
    public void TheCentredPosition_IsReadAfterALayoutPass()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        bridge.SimulatedPositionMapping = (rect, x, y) => (x + ((2844f - rect.Width) / 2f), y + ((1600f - rect.Height) / 2f));
        using var host = new ClientHostRuntime(bridge);

        // Like the game, the rect only follows a new position after a layout pass (the next frame's, at the latest).
        host.Tooltips.ShowTooltip(TooltipContent.FromLines("Title", [new TooltipLine("One line")]), 568f, 400f);
        IUiWindow overlay = host.Tooltips.OverlayWindow!;
        overlay.UpdateLayout();
        Assert.Equal((568f, 400f), (overlay.Rect.X, overlay.Rect.Y));

        TooltipContent tall = TooltipContent.FromLines("Title", Enumerable.Range(0, 8).Select(i => new TooltipLine($"Line {i}")).ToList());
        host.Tooltips.ShowTooltip(tall, 300f, 300f);
        overlay.UpdateLayout();
        Assert.Equal((300f, 300f), (overlay.Rect.X, overlay.Rect.Y));
    }

    [Fact]
    public void AFailedMeasurement_IsLoggedOncePerStreak()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var warnings = new List<string>();
        using var host = new ClientHostRuntime(bridge);
        host.Tooltips.AttachLog((level, _, message) =>
        {
            if (level == "WARN")
            {
                warnings.Add(message);
            }
        });
        TooltipContent content = TooltipContent.FromLines("Title", [new TooltipLine("One line")]);
        host.Tooltips.ShowTooltip(content, 568f, 400f);
        Assert.Empty(warnings);

        // With native UI switched off the overlay's native rect cannot be read.
        bridge.EnableSimulatedNativeUi = false;
        host.Tooltips.ShowTooltip(content, 568f, 400f);
        host.Tooltips.ShowTooltip(content, 100f, 100f);
        Assert.Single(warnings);
        Assert.Contains("Could not measure the tooltip overlay", warnings[0], StringComparison.Ordinal);

        // A good measurement ends the streak, so the next failure is logged again.
        bridge.EnableSimulatedNativeUi = true;
        host.Tooltips.ShowTooltip(content, 568f, 400f);
        bridge.EnableSimulatedNativeUi = false;
        host.Tooltips.ShowTooltip(content, 568f, 400f);
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void AnAttachedTooltip_GoesLeftOfTheControl_WhenThereIsNoRoomOnTheRight()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable panelFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/G6/Panel.ui",
            """
            begin Frame
                id = g6_panel;
                size = 2844, 1600;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/G6/Panel.ui", "g6_panel");
        IButton left = host.Ui.CreateButton(win, "Left", "left_btn");
        left.SetPosition(300f, 400f);
        left.SetSize(260f, 48f);
        IButton right = host.Ui.CreateButton(win, "Right", "right_btn");
        right.SetPosition(2500f, 100f);
        right.SetSize(200f, 40f);
        using IDisposable a = host.Tooltips.AttachTooltip(left, () => TooltipContent.FromLines("Left", [new TooltipLine("x")]));
        using IDisposable b = host.Tooltips.AttachTooltip(right, () => TooltipContent.FromLines("Right", [new TooltipLine("x")]));

        host.Tooltips.NotifyControlHovered(left);
        Assert.Equal((568f, 400f), host.Tooltips.CustomTooltipPosition);

        host.Tooltips.NotifyControlHovered(right);
        Assert.Equal((2500f - 8f - 580f, 100f), host.Tooltips.CustomTooltipPosition);
    }

    [Fact]
    public void TheOverlay_ShowsEachWrappedRowInItsOwnLabel_AndGrowsToFitThem()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        string longTitle = string.Join(' ', Enumerable.Repeat("Exceptionally long", 6));
        TooltipContent content = TooltipContent.FromLines(
            longTitle,
            [new TooltipLine("This first line is long on purpose so that it needs wrapping more than once in a tooltip."), new TooltipLine("Last")]);
        host.Tooltips.ShowTooltip(content, 100f, 100f);
        IUiWindow overlay = host.Tooltips.OverlayWindow!;

        List<string> expected = [.. TooltipService.WrapTooltipLine(content.Sections[0].Lines[0].Text, LabelWidth), "Last"];
        Assert.True(expected.Count >= 3);
        string[] shown = Enumerable.Range(0, expected.Count + 1).Select(i => overlay.Require<ILabel>($"line_{i}").Text).ToArray();
        Assert.Equal([.. expected, ""], shown);
        Assert.False(overlay.Require<ILabel>($"line_{expected.Count}").Visible);
        Assert.Equal(TooltipService.FitTooltipTitle(longTitle, LabelWidth), overlay.Require<ILabel>("tooltip_title").Text);
        Assert.NotEqual(longTitle, overlay.Require<ILabel>("tooltip_title").Text);

        // Rows sit one under the other without overlapping, as wide as the rows were wrapped to, inside the frame.
        string ui = TooltipService.BuildTooltipOverlayUi();
        (float X, float Y, float W, float H) Label(string id)
        {
            Match m = Regex.Match(ui, $@"id = {id};\s+location = ([\d.]+), ([\d.]+);\s+size = ([\d.]+), ([\d.]+);");
            Assert.True(m.Success, id);
            return (float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                float.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), float.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture));
        }

        var title = Label("tooltip_title");
        var first = Label("line_0");
        var second = Label("line_1");
        var last = Label($"line_{expected.Count - 1}");
        Assert.Equal(LabelWidth, first.W);
        Assert.True(first.H >= 26f, "Fonts.Normal needs 26 units a row on 3.29.3d");
        Assert.True(first.Y >= title.Y + title.H, "the first row must not overlap the title");
        Assert.True(second.Y >= first.Y + first.H, "rows must not overlap");
        Assert.True(overlay.Rect.Height >= last.Y + last.H, "the frame must cover the last row");
        Assert.True(overlay.Rect.Width >= first.X + first.W + 10f);
    }
}
