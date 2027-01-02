using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;
using Xunit;
using static LocalExile.Client.Sdk.Engine.StockLeagueModes;

namespace LocalExile.Client.Tests;

public sealed class LeagueModeExclusionTests : IDisposable
{
    private const int HcOffset = 0x2d8;
    private const int SsfOffset = 0x2e0;
    private const int RuthlessOffset = 0x2e8;

    private readonly SimulatedNativeBridge _bridge = new() { EnableSimulatedNativeUi = true };
    private readonly ClientHostRuntime _host;
    private int _cards;

    public LeagueModeExclusionTests()
    {
        _bridge.SetSimulatedOffset("ui.league_card.hc_checkbox", HcOffset);
        _bridge.SetSimulatedOffset("ui.league_card.ssf_checkbox", SsfOffset);
        _bridge.SetSimulatedOffset("ui.league_card.ruthless_checkbox", RuthlessOffset);
        _host = new ClientHostRuntime(_bridge);
    }

    public void Dispose()
    {
        _host.Dispose();
        _bridge.Dispose();
    }

    private sealed record Card(SimulatedNativeBridge Bridge, LeagueCardInfo Info, nint Hc, nint Ssf, nint Ruthless, int StockCount)
    {
        public nint Mod(int index = 0) => Bridge.GetNativeUiChildren(Info.ModeStackHandle)[StockCount + index];
    }

    // Captions are Chinese on purpose: the modes are found by the card's own pointers, never by text.
    private Card NewCard(StockLeagueModes stock = Hardcore | SoloSelfFound | Ruthless, string league = "Standard")
    {
        nint card = _bridge.AllocateSimulatedMemory(0x300);
        _bridge.RegisterSimulatedStockControl(league, handle: card, rect: new UiRect(0, 0, 500, 905));
        nint stack = _bridge.RegisterSimulatedStockControl("stack", card, rect: new UiRect(120, 628, 260, 177)).Handle;
        nint Add(StockLeagueModes mode, string caption, int offset)
        {
            if (!stock.HasFlag(mode))
            {
                return nint.Zero;
            }

            nint box = _bridge.RegisterSimulatedStockControl(caption, stack, rect: new UiRect(0, 0, 210, 59)).Handle;
            Assert.True(_bridge.TryWriteMemory(card + offset, BitConverter.GetBytes((long)box)));
            return box;
        }

        nint hc = Add(Hardcore, "专家", HcOffset);
        nint ssf = Add(SoloSelfFound, "独狼", SsfOffset);
        nint ruthless = Add(Ruthless, "无情", RuthlessOffset);
        int count = _bridge.GetNativeUiChildren(stack).Count;
        return new Card(_bridge, new LeagueCardInfo(_cards++, league, card, stack, count), hc, ssf, ruthless, count);
    }

    private void Fill(params Card[] cards) => _bridge.SimulateLeagueOverlayFilled(0x8800, [.. cards.Select(c => c.Info)]);

    private ILeagueModeRegistration Register(string id, StockLeagueModes incompatible, bool defaultChecked = false, Action<string, bool>? onChanged = null) =>
        _host.Screens.RegisterLeagueCardMode(
            new LeagueModeCheckboxOptions(id, id, defaultChecked) { IncompatibleStockModes = incompatible }, onChanged);

    private void Click(nint box, bool isChecked)
    {
        Assert.True(Enabled(box));
        _bridge.SimulateNativeUiCheckBoxChanged(box, isChecked);
    }

    private SimulatedNativeBridge.SimulatedNativeUiControl Box(nint handle) => _bridge.GetSimulatedNativeUiControlByHandle(handle)!;
    private bool Enabled(nint handle) => Box(handle).Enabled;
    private bool Checked(nint handle) => Box(handle).IsChecked;

    [Fact]
    public void ModCheckBox_LocksIncompatibleStockModesAndUncheckingRestoresThem()
    {
        using var mode = Register("ascension", Hardcore | Ruthless);
        Card card = NewCard();
        Fill(card);
        Assert.All(new[] { card.Hc, card.Ssf, card.Ruthless, card.Mod() }, b => Assert.True(Enabled(b)));

        Click(card.Mod(), true);
        Assert.False(Enabled(card.Hc));
        Assert.False(Enabled(card.Ruthless));
        Assert.True(Enabled(card.Mod()));
        Click(card.Ssf, true);
        Assert.False(Enabled(card.Hc));
        Assert.True(mode.GetChecked("Standard"));

        Click(card.Mod(), false);
        Assert.True(Enabled(card.Hc));
        Assert.True(Enabled(card.Ruthless));
        Assert.True(Checked(card.Ssf));
    }

    [Fact]
    public void StockCheckBox_LocksTheModCheckBoxUntilEveryIncompatibleOneIsUnchecked()
    {
        using var mode = Register("ascension", Hardcore | Ruthless);
        Card card = NewCard();
        Fill(card);

        Click(card.Hc, true);
        Assert.False(Enabled(card.Mod()));
        Click(card.Ruthless, true);
        Click(card.Hc, false);
        Assert.False(Enabled(card.Mod()));
        Click(card.Ruthless, false);
        Assert.True(Enabled(card.Mod()));
        Assert.False(mode.GetChecked("Standard"));
    }

    [Fact]
    public void LatestChangeWins_AndTheModHearsThatItWasUnchecked()
    {
        List<bool> changes = [];
        using var mode = Register("ascension", Hardcore, onChanged: (_, value) => changes.Add(value));
        Card card = NewCard();
        Fill(card);

        Click(card.Hc, true);
        mode.SetChecked("Standard", true);
        Assert.False(Checked(card.Hc));
        Assert.False(Enabled(card.Hc));
        Assert.True(Enabled(card.Mod()));

        // A controller button or another mod can still check a disabled box.
        _bridge.SimulateNativeUiCheckBoxChanged(card.Hc, true);
        Assert.False(Checked(card.Mod()));
        Assert.False(Enabled(card.Mod()));
        Assert.True(Enabled(card.Hc));
        Assert.False(mode.GetChecked("Standard"));
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public void SeveralMods_KeepAStockModeLockedUntilTheLastOneReleasesIt()
    {
        using var a = Register("a", Hardcore);
        using var b = Register("b", Hardcore | SoloSelfFound);
        using var neutral = _host.Screens.RegisterLeagueCardMode(new("neutral", "neutral"));
        Card card = NewCard();
        Fill(card);

        Click(card.Mod(0), true);
        Click(card.Mod(1), true);
        Click(card.Mod(0), false);
        Assert.False(Enabled(card.Hc));
        Assert.False(Enabled(card.Ssf));
        Assert.True(Enabled(card.Ruthless));

        Click(card.Mod(0), true);
        b.Dispose();
        Assert.False(Enabled(card.Hc));
        Assert.True(Enabled(card.Ssf));
        a.Dispose();
        Assert.True(Enabled(card.Hc));

        // One stock click unchecks every mod that excludes it, and only those.
        using var c = Register("c", Hardcore, defaultChecked: true);
        using var d = Register("d", Hardcore, defaultChecked: true);
        neutral.SetChecked("Standard", true);
        Assert.False(Enabled(card.Hc));
        _bridge.SimulateNativeUiCheckBoxChanged(card.Hc, true);
        Assert.True(Checked(card.Hc));
        Assert.False(c.GetChecked("Standard"));
        Assert.False(d.GetChecked("Standard"));
        Assert.True(neutral.GetChecked("Standard"));
        Assert.True(Enabled(card.Mod(0)));
    }

    [Fact]
    public void Fill_ReappliesLocksPerCardAndDropsSubscriptionsOfTheOldCards()
    {
        using var mode = Register("ascension", Hardcore | Ruthless);
        Card old = NewCard();
        Fill(old);
        Click(old.Mod(), true);

        Card standard = NewCard();
        Card other = NewCard(league: "Allflame");
        Fill(standard, other);
        Assert.True(Checked(standard.Mod()));
        Assert.False(Enabled(standard.Hc));
        Assert.True(Enabled(other.Hc));
        Assert.True(Enabled(other.Mod()));
        Assert.False(Enabled(old.Hc)); // freed by the game, so left alone
        Assert.Null(Box(old.Hc).ActiveCheckedChangedHandler);
        Assert.Null(Box(old.Ruthless).ActiveCheckedChangedHandler);
        Assert.Null(Box(standard.Ssf).ActiveCheckedChangedHandler);

        // The game checks the selected league's stock modes inside Fill without an event.
        Card hardcore = NewCard();
        Box(hardcore.Hc).IsChecked = true;
        Fill(hardcore);
        Assert.True(Checked(hardcore.Hc));
        Assert.True(Enabled(hardcore.Hc));
        Assert.False(Checked(hardcore.Mod()));
        Assert.False(Enabled(hardcore.Mod()));
        Assert.False(mode.GetChecked("Standard"));
    }

    [Theory]
    [InlineData(SoloSelfFound | Ruthless)]
    [InlineData(SoloSelfFound)]
    [InlineData(None)]
    public void CardsWithoutAStockMode_LockOnlyWhatTheyShow(StockLeagueModes shown)
    {
        using var mode = Register("ascension", Hardcore | Ruthless, defaultChecked: true);
        Card card = NewCard(shown);
        Fill(card);
        Assert.True(Checked(card.Mod()));
        Assert.True(Enabled(card.Mod()));
        if (shown.HasFlag(Ruthless))
        {
            Assert.False(Enabled(card.Ruthless));
        }
        if (shown.HasFlag(SoloSelfFound))
        {
            Assert.True(Enabled(card.Ssf));
        }
    }

    [Fact]
    public void Dispose_RestoresStockCheckBoxesAndReleasesTheirSubscriptions()
    {
        var mode = Register("ascension", Hardcore | Ruthless, defaultChecked: true);
        Card card = NewCard();
        Box(card.Ruthless).Enabled = false; // disabled by the game itself
        Fill(card);
        Assert.False(Enabled(card.Hc));
        Assert.NotNull(Box(card.Hc).ActiveCheckedChangedHandler);

        mode.Dispose();
        Assert.True(Enabled(card.Hc));
        Assert.False(Enabled(card.Ruthless));
        Assert.Null(Box(card.Hc).ActiveCheckedChangedHandler);
        Assert.Null(Box(card.Ruthless).ActiveCheckedChangedHandler);
        Assert.Equal(3, _bridge.GetNativeUiChildren(card.Info.ModeStackHandle).Count);
    }

    [Fact]
    public void DisposingAModeFromItsOwnHandler_LeavesStockCheckBoxesUsable()
    {
        ILeagueModeRegistration? mode = null;
        mode = Register("ascension", Hardcore, onChanged: (_, value) => { if (!value) mode!.Dispose(); });
        Card card = NewCard();
        Fill(card);
        Click(card.Mod(), true);
        _bridge.SimulateNativeUiCheckBoxChanged(card.Hc, true);
        Assert.True(Checked(card.Hc));
        Assert.True(Enabled(card.Hc));
        Assert.Null(Box(card.Hc).ActiveCheckedChangedHandler);
    }

    [Fact]
    public void Options_KeepTheirConstructorAndDefaultToNoExclusions()
    {
        Assert.NotNull(typeof(LeagueModeCheckboxOptions).GetConstructor(
            [typeof(string), typeof(string), typeof(bool), typeof(int), typeof(string), typeof(float), typeof(Func<string, bool>)]));
        Assert.Equal(None, new LeagueModeCheckboxOptions("a", "A").IncompatibleStockModes);

        using var mode = _host.Screens.RegisterLeagueCardMode(new("plain", "Plain", DefaultChecked: true));
        Card card = NewCard();
        Fill(card);
        Assert.All(new[] { card.Hc, card.Ssf, card.Ruthless }, b =>
        {
            Assert.True(Enabled(b));
            Assert.Equal(0, Box(b).NativeSubscribeCount);
        });
    }
}
