using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>The frame-row swap of the Atlas ascendancy hooks on simulated client memory.</summary>
public sealed unsafe class AtlasFrameRowSwapTests : IDisposable
{
    private const int RowSize = AtlasAscendancyNative.FrameRowSize;

    private readonly SimulatedNativeBridge _bridge = new();
    private readonly List<string> _log = [];
    private readonly AtlasAscendancyNative.FrameRowSwap _swap;

    // PassiveSkillTreeUIArtAscendancy with rows "Default", "ModAsc" and "Other", and the art argument pointing at Default.
    private readonly nint _rows;
    private readonly nint _table;
    private readonly nint _artRef;

    public AtlasFrameRowSwapTests()
    {
        _swap = new AtlasAscendancyNative.FrameRowSwap(_bridge, (level, _, message) => _log.Add($"{level} {message}"));
        _rows = _bridge.AllocateSimulatedMemory(3 * RowSize);
        Write(_rows, Text("Default"));
        Write(_rows + RowSize, Text("ModAsc"));
        Write(_rows + 2 * RowSize, Text("Other"));

        nint vector = _bridge.AllocateSimulatedMemory(16);
        Write(vector, _rows);
        Write(vector + 8, _rows + 3 * RowSize);
        _table = _bridge.AllocateSimulatedMemory(0x40);
        Write(_table + 0x28, vector);
        _artRef = _bridge.AllocateSimulatedMemory(16);
        Write(_artRef, _rows);
        Write(_artRef + 8, _table);
    }

    public void Dispose() => _bridge.Dispose();

    private nint Art => *(nint*)_artRef;

    [Fact]
    public void RegisteredAtlasAscendancy_GetsTheRowWithItsId_AndTheTableReferenceStays()
    {
        _swap.Add("ModAsc");

        BuildArt(AscendancyRef("ModAsc"));

        Assert.Equal(_rows + RowSize, Art);
        Assert.Equal(_table, *(nint*)(_artRef + 8));
        Assert.Equal(["INFO 'ModAsc' uses its own PassiveSkillTreeUIArtAscendancy frames"], _log);
    }

    [Theory]
    [InlineData("NotRegistered")]
    [InlineData("ModAs")]
    [InlineData("ModAsc2")]
    public void OtherAscendancies_KeepTheDefaultRow(string ascendancyId)
    {
        _swap.Add("ModAsc");

        BuildArt(AscendancyRef(ascendancyId));

        Assert.Equal(_rows, Art);
        Assert.Empty(_log);
    }

    [Fact]
    public void CharacterAscendancyWithARegisteredId_KeepsTheDefaultRow()
    {
        _swap.Add("ModAsc");

        BuildArt(AscendancyRef("ModAsc", character: 0x1234));

        Assert.Equal(_rows, Art);
    }

    [Fact]
    public void MissingFrameRow_KeepsDefaultAndLogsOnce()
    {
        _swap.Add("NoFrames");

        BuildArt(AscendancyRef("NoFrames"));
        BuildArt(AscendancyRef("NoFrames"));

        Assert.Equal(_rows, Art);
        Assert.Equal(["INFO no PassiveSkillTreeUIArtAscendancy row 'NoFrames'; it keeps the \"Default\" frames"], _log);
    }

    [Fact]
    public void MarkerIsUsedOnce_SoTheOtherCallersOfTheTreeArtBuilderAreUntouched()
    {
        _swap.Add("ModAsc");
        BuildArt(AscendancyRef("ModAsc"));
        Write(_artRef, _rows);

        _swap.OnTreeArtPre(TreeArtCall()); // another caller after ours

        Assert.Equal(_rows, Art);
    }

    [Fact]
    public void MarkerIsClearedByThePostHookAndByTheNextBuild()
    {
        _swap.Add("ModAsc");

        // The outer function returned without building the tree art.
        _swap.OnAscendancyArtPre(AscendancyArtCall(AscendancyRef("ModAsc")));
        AtlasAscendancyNative.FrameRowSwap.OnAscendancyArtPost(new HookContext(0));
        _swap.OnTreeArtPre(TreeArtCall());
        Assert.Equal(_rows, Art);

        // It unwound (no Post hook), then built a character ascendancy.
        _swap.OnAscendancyArtPre(AscendancyArtCall(AscendancyRef("ModAsc")));
        BuildArt(AscendancyRef("Stock", character: 0x1234));
        Assert.Equal(_rows, Art);
    }

    [Fact]
    public void MarkerBelongsToTheThreadThatBuilds()
    {
        _swap.Add("ModAsc");
        _swap.OnAscendancyArtPre(AscendancyArtCall(AscendancyRef("ModAsc")));

        Thread other = new(() => _swap.OnTreeArtPre(TreeArtCall()));
        other.Start();
        other.Join();
        Assert.Equal(_rows, Art);

        _swap.OnTreeArtPre(TreeArtCall());
        Assert.Equal(_rows + RowSize, Art);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadableArguments_KeepTheStockFrames(bool badTable)
    {
        const nint unmapped = 0x12340;
        _swap.Add("ModAsc");
        _swap.OnAscendancyArtPre(AscendancyArtCall(unmapped));
        _swap.OnAscendancyArtPre(AscendancyArtCall(AscendancyRef("ModAsc")));
        HookContext call = TreeArtCall();
        if (badTable)
        {
            Write(_artRef + 8, unmapped);
        }
        else
        {
            call.Args[3] = (ulong)unmapped;
        }

        _swap.OnTreeArtPre(call);

        Assert.Equal(_rows, Art);
        Assert.Contains("unexpected layout", Assert.Single(_log), StringComparison.Ordinal);
    }

    [Fact]
    public void TableLongerThanAnyArtTable_IsNotSearched()
    {
        _swap.Add("ModAsc");
        nint vector = *(nint*)(_table + 0x28);
        Write(vector + 8, _rows + 4097 * RowSize);

        BuildArt(AscendancyRef("ModAsc"));

        Assert.Equal(_rows, Art);
        Assert.Contains("unexpected layout", Assert.Single(_log), StringComparison.Ordinal);
    }

    private void BuildArt(nint ascendancyRef)
    {
        HookContext outer = AscendancyArtCall(ascendancyRef);
        _swap.OnAscendancyArtPre(outer);
        _swap.OnTreeArtPre(TreeArtCall());
        AtlasAscendancyNative.FrameRowSwap.OnAscendancyArtPost(outer);
    }

    private static HookContext AscendancyArtCall(nint ascendancyRef)
    {
        HookContext ctx = new(0);
        ctx.Args[1] = (ulong)ascendancyRef;
        return ctx;
    }

    private HookContext TreeArtCall()
    {
        HookContext ctx = new(0);
        ctx.Args[3] = (ulong)_artRef;
        return ctx;
    }

    // {Ascendancy row, table}: Id at +0, the Character reference at +0x0c.
    private nint AscendancyRef(string id, nint character = 0)
    {
        nint row = _bridge.AllocateSimulatedMemory(0x8d);
        Write(row, Text(id));
        Write(row + 0x0c, character);
        nint reference = _bridge.AllocateSimulatedMemory(16);
        Write(reference, row);
        return reference;
    }

    private nint Text(string value)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value + '\0');
        nint memory = _bridge.AllocateSimulatedMemory(bytes.Length);
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        return memory;
    }

    private static void Write(nint address, nint value) => Marshal.WriteIntPtr(address, value);
}
