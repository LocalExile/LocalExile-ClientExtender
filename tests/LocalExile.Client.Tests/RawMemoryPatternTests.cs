using System.Runtime.InteropServices;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>Pattern scanning, declared symbols and the game allocator on <see cref="RawMemoryService"/>.</summary>
public sealed class RawMemoryPatternTests
{
    private const uint CodeRva = 0x1000;
    private const string LibrarySymbol = "frame.state_stack_pass_a_hook";

    [Theory]
    [InlineData("48 8B ?? 05")]
    [InlineData("488B??05")]
    [InlineData(" 48  8b??05 ")]
    public void Parse_AcceptsOptionalSpacesAndWildcards(string pattern)
    {
        Assert.Equal(new byte?[] { 0x48, 0x8B, null, 0x05 }, PatternScanner.Parse(pattern));
    }

    [Theory]
    [InlineData("488")]
    [InlineData("48 ZZ")]
    [InlineData("?? ??")]
    [InlineData("4?")]
    public void Parse_RejectsMalformedPatterns(string pattern)
    {
        Assert.Throws<FormatException>(() => PatternScanner.Parse(pattern));
    }

    [Fact]
    public void Find_HandlesWildcardsLeadingAnchorMaxResultsAndMatchAtEnd()
    {
        byte[] memory = [0x8B, 0x05, 0x48, 0x8B, 0x05, 0x00, 0x8B, 0x05, 0x11, 0x8B, 0x05];

        // Leading wildcard: the 8B at offset 0 cannot start a match, the one ending the buffer can.
        Assert.Equal([2, 5, 8], PatternScanner.Find(memory, PatternScanner.Parse("?? 8B 05"), 16));
        Assert.Equal([2, 5], PatternScanner.Find(memory, PatternScanner.Parse("?? 8B 05"), 2));
        Assert.Equal([0, 3, 6], PatternScanner.Find(memory, PatternScanner.Parse("8B 05 ?? 8B"), 16));
        Assert.Equal([0, 3, 6, 9], PatternScanner.Find(memory, PatternScanner.Parse("8B 05"), 16));
        Assert.Empty(PatternScanner.Find(memory.AsSpan(0, 2), PatternScanner.Parse("8B 05 48"), 16));
    }

    [Fact]
    public void CodeSections_ReturnsOnlyExecutableSections()
    {
        byte[] image = BuildImage(codeSize: 0x200, dataSize: 0x100);
        List<(uint Rva, uint Size)> sections = PatternScanner.CodeSections((offset, count) => image.AsSpan((int)offset, count).ToArray());
        Assert.Equal([(CodeRva, 0x200u)], sections);

        image[0x80] = 0;
        Assert.Throws<InvalidOperationException>(() => PatternScanner.CodeSections((offset, count) => image.AsSpan((int)offset, count).ToArray()));
    }

    [Fact]
    public void FindPattern_ScansCodeOnly_IncludingAcrossChunkBoundaryAndAtSectionEnd()
    {
        const int codeSize = (2 << 20) + 0x100;
        byte[] needle = [0xDE, 0xAD, 0xBE, 0xEF, 0x11, 0x22];
        int[] offsets = [0x10, (1 << 20) - 3, codeSize - needle.Length];
        byte[] image = BuildImage(codeSize, dataSize: 0x100);
        foreach (int o in offsets)
        {
            needle.CopyTo(image, CodeRva + o);
        }

        needle.CopyTo(image, CodeRva + codeSize + 0x10); // in the non-executable section: ignored

        using var fx = new Fixture(image);
        Assert.Equal(offsets.Select(o => fx.Base + (nint)(CodeRva + o)), fx.Raw.FindPattern("DE AD BE EF ?? 22"));
        Assert.Equal([fx.Base + (nint)(CodeRva + 0x10)], fx.Raw.FindPattern("DEADBEEF1122", maxResults: 1));
        Assert.Empty(fx.Raw.FindPattern("DE AD BE EF 33"));
    }

    [Fact]
    public void DeclareSymbol_ChecksBytesAndRefusesConflicts()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        byte[] prologue = [0x48, 0x89, 0x5C, 0x24, 0x08, 0x57];
        prologue.CopyTo(image, 0x1100);
        using var fx = new Fixture(image);

        Assert.Equal(fx.Base + 0x1100, fx.Raw.DeclareSymbol("my.fn", 0x1100, "48 89 5C 24 ?? 57"));
        Assert.Equal(fx.Base + 0x1100, fx.Raw.DeclareSymbol("my.fn", 0x1100, "48895C24"));

        var moved = Assert.Throws<InvalidOperationException>(() => fx.Raw.DeclareSymbol("my.fn", 0x1200, "00"));
        Assert.Contains("already declared", moved.Message);

        var mismatch = Assert.Throws<InvalidOperationException>(() => fx.Raw.DeclareSymbol("other.fn", 0x1100, "48 89 5C 24 08 58"));
        Assert.Contains("do not match", mismatch.Message);
        Assert.Contains("found 48895C240857", mismatch.Message);

        var shadow = Assert.Throws<InvalidOperationException>(() => fx.Raw.DeclareSymbol(LibrarySymbol, 0x1100, "48"));
        Assert.Contains("Address Library symbol", shadow.Message);
    }

    [Fact]
    public void DeclaredSymbol_RoutesGetAddressCallsAndHooksToItsAddress()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        byte[] prologue = [0x48, 0x89, 0x5C, 0x24, 0x08, 0x57];
        prologue.CopyTo(image, 0x1100);
        using var fx = new Fixture(image);
        nint address = fx.Raw.DeclareSymbol("my.fn", 0x1100, "48 89 5C 24 ?? 57");

        Assert.Equal(address, fx.Raw.GetAddress("my.fn"));

        fx.Bridge.RegisterNativeExStub(address, (args, _) => new NativeCallResult((ulong)(args[0].RawBits + args[1].RawBits), 0));
        Assert.Equal(5UL, fx.Raw.CallEx("my.fn", [NativeCallArgument.FromInt(2), NativeCallArgument.FromInt(3)]).RawInt);
        Assert.Equal((nint)9, fx.Raw.Call("my.fn", 4, 5));

        int hits = 0;
        using (fx.Raw.InstallHookChain("my.fn", HookPhase.Pre, _ => hits++))
        {
            fx.Bridge.SimulateHookChainCall(address, new HookContext(address));
        }

        Assert.Equal(1, hits);

        int before = fx.Bridge.ActiveHookCount;
        using (fx.Raw.InstallHook("my.fn", detourTarget: 0x1234, out nint trampoline))
        {
            Assert.Equal(address, trampoline);
            Assert.Equal(before + 1, fx.Bridge.ActiveHookCount);
        }

        Assert.Equal(before, fx.Bridge.ActiveHookCount);
        using (fx.Raw.InstallHook(address, "48 89 5C 24 ?? 57", detourTarget: 0x1234, out _))
        {
            Assert.Equal(before + 1, fx.Bridge.ActiveHookCount);
        }

        Assert.Throws<InvalidOperationException>(() => fx.Raw.InstallHook(address, "48 89 5C 24 ?? 58", 0x1234, out _));
    }

    [Fact]
    public void DeclareSymbolByPattern_RequiresExactlyOneMatch()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        new byte[] { 0xE8, 0x11, 0x22, 0x33, 0x44, 0xC3 }.CopyTo(image, 0x1100);
        new byte[] { 0x90, 0x90, 0xCC, 0xCC }.CopyTo(image, 0x1200);
        new byte[] { 0x90, 0x90, 0xCC, 0xCC }.CopyTo(image, 0x1300);
        using var fx = new Fixture(image);

        Assert.Equal(fx.Base + 0x1100, fx.Raw.DeclareSymbolByPattern("call.site", "E8 ?? ?? ?? ?? C3"));
        Assert.Equal(fx.Base + 0x1101, fx.Raw.DeclareSymbolByPattern("call.rel", "E8 ?? ?? ?? ?? C3", offset: 1));
        Assert.Equal(fx.Base + 0x1101, fx.Raw.GetAddress("call.rel"));

        Assert.Contains("nowhere", Assert.Throws<InvalidOperationException>(() => fx.Raw.DeclareSymbolByPattern("x", "E8 99 99")).Message);
        Assert.Contains("more than once", Assert.Throws<InvalidOperationException>(() => fx.Raw.DeclareSymbolByPattern("y", "90 90 CC CC")).Message);
    }

    [Fact]
    public void DeclareSymbolByPattern_RejectsABadNameBeforeScanning()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        new byte[] { 0xE8, 0x11, 0x22, 0x33, 0x44, 0xC3 }.CopyTo(image, 0x1100);
        using var fx = new Fixture(image);

        Assert.ThrowsAny<ArgumentException>(() => fx.Raw.DeclareSymbolByPattern("", "E8 ?? ?? ?? ?? C3"));
        Assert.ThrowsAny<ArgumentException>(() => fx.Raw.DeclareSymbolByPattern("  ", "E8 ?? ?? ?? ?? C3"));
        var shadow = Assert.Throws<InvalidOperationException>(() => fx.Raw.DeclareSymbolByPattern(LibrarySymbol, "E8 ?? ?? ?? ?? C3"));
        Assert.Contains("Address Library symbol", shadow.Message);
        Assert.Equal(0, fx.Bridge.ReadOriginalCodeCallCount);

        // A valid name still scans.
        Assert.Equal(fx.Base + 0x1100, fx.Raw.DeclareSymbolByPattern("call.site", "E8 ?? ?? ?? ?? C3"));
        Assert.True(fx.Bridge.ReadOriginalCodeCallCount > 0);
    }

    [Fact]
    public void DeclaredSymbols_ArePrivateToEachForModInstance()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        image[0x1100] = 0xAA;
        image[0x1200] = 0xBB;
        using var fx = new Fixture(image);
        RawMemoryService modA = fx.Raw.ForMod();
        RawMemoryService modB = fx.Raw.ForMod();

        modA.DeclareSymbol("shared.name", 0x1100, "AA");
        modB.DeclareSymbol("shared.name", 0x1200, "BB");

        Assert.Equal(fx.Base + 0x1100, modA.GetAddress("shared.name"));
        Assert.Equal(fx.Base + 0x1200, modB.GetAddress("shared.name"));
        Assert.Throws<KeyNotFoundException>(() => fx.Raw.GetAddress("shared.name"));
        Assert.Equal(fx.Raw.GetAddress(LibrarySymbol), modA.GetAddress(LibrarySymbol));
    }

    // A 16-byte prologue at 0x1100 (longer than the 14-byte hook patch), with distinct bytes either side.
    private static readonly byte[] HookedPrologue = [0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xD9, 0xE8, 0x11, 0x22];
    private const string HookedPrologueHex = "48 89 5C 24 08 57 48 83 EC 20 48 8B D9 E8 11 22";

    private static Fixture HookedImageFixture()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        new byte[] { 0xCC, 0xCC, 0xCC, 0xCC }.CopyTo(image, 0x10FC);
        HookedPrologue.CopyTo(image, 0x1100);
        new byte[] { 0x33, 0x44, 0xC3 }.CopyTo(image, 0x1110);
        return new Fixture(image);
    }

    [Fact]
    public void DeclareSymbol_AfterAnotherModHookedIt_ChecksTheOriginalBytes()
    {
        using var fx = HookedImageFixture();
        nint address = fx.Base + 0x1100;
        using IDisposable otherMod = fx.Raw.ForMod().InstallHook(address, "48 89 5C 24 08 57", detourTarget: 0x1234, out _);
        Assert.Equal(new byte[] { 0xFF, 0x25 }, fx.Raw.ReadBytes(address, 2)); // ReadBytes stays live

        RawMemoryService mod = fx.Raw.ForMod();
        Assert.Equal(address, mod.DeclareSymbol("my.upload", 0x1100, HookedPrologueHex + " 33 44 C3"));

        var mismatch = Assert.Throws<InvalidOperationException>(() => mod.DeclareSymbol("bad.upload", 0x1100, "48 89 5C 24 08 58"));
        Assert.Contains("found 48895C240857", mismatch.Message); // reports the original code, not the jump

        // The second hook on the shared target is checked against the original bytes too.
        using (mod.InstallHook("my.upload", detourTarget: 0x5678, out _))
        {
            Assert.Equal(new byte[] { 0xFF, 0x25 }, fx.Raw.ReadBytes(address, 2));
        }

        Assert.Equal(new byte[] { 0xFF, 0x25 }, fx.Raw.ReadBytes(address, 2)); // the other mod's hook is still in
    }

    [Fact]
    public void FindPattern_SeesOriginalCodeUnderAHook_IncludingAcrossItsEdges()
    {
        using var fx = HookedImageFixture();
        nint address = fx.Base + 0x1100;
        using IDisposable otherMod = fx.Raw.ForMod().InstallHook(address, "48 89 5C 24", detourTarget: 0x1234, out _);

        Assert.Equal([address], fx.Raw.FindPattern("48 89 5C 24 08 57 48 83"));
        Assert.Equal([address - 4], fx.Raw.FindPattern("CC CC CC CC 48 89 ?? 24")); // straddles the hook start
        Assert.Equal([address + 12], fx.Raw.FindPattern("D9 E8 11 22 33 44 C3")); // straddles the hook end
        Assert.Empty(fx.Raw.FindPattern("FF 25 00 00 00 00"));
    }

    [Fact]
    public void DeclareSymbolByPattern_UnderAHook_RecordsTheOriginalBytes()
    {
        using var fx = HookedImageFixture();
        nint address = fx.Base + 0x1100;
        RawMemoryService mod = fx.Raw.ForMod();
        IDisposable otherMod = fx.Raw.ForMod().InstallHook(address, "48 89 5C 24", detourTarget: 0x1234, out _);

        Assert.Equal(address, mod.DeclareSymbolByPattern("at.start", "48 89 5C 24 08 57"));
        Assert.Equal(address + 6, mod.DeclareSymbolByPattern("inside", "48 89 5C 24 08 57", offset: 6));
        Assert.Throws<InvalidOperationException>(() => mod.DeclareSymbolByPattern("gone", "48 89 5C 24 08 58"));

        // Once unhooked the live bytes are the original ones; hooks on both symbols verify only if
        // the recorded check bytes were the original code rather than the jump.
        otherMod.Dispose();
        Assert.Equal(HookedPrologue, fx.Raw.ReadBytes(address, HookedPrologue.Length));
        mod.InstallHook("at.start", detourTarget: 0x5678, out _).Dispose();
        mod.InstallHook("inside", detourTarget: 0x5678, out _).Dispose();
    }

    [Fact]
    public void AfterUnhook_ScansAndDeclarationsReadLiveBytes()
    {
        using var fx = HookedImageFixture();
        nint address = fx.Base + 0x1100;
        fx.Raw.ForMod().InstallHook(address, "48 89 5C 24", detourTarget: 0x1234, out _).Dispose();
        Assert.Equal(HookedPrologue, fx.Raw.ReadBytes(address, HookedPrologue.Length)); // original restored

        fx.Raw.WriteBytes(address, [0x90]);
        Assert.Empty(fx.Raw.FindPattern("48 89 5C 24 08 57"));
        Assert.Equal([address], fx.Raw.FindPattern("90 89 5C 24 08 57"));
        Assert.Throws<InvalidOperationException>(() => fx.Raw.ForMod().DeclareSymbol("x", 0x1100, "48 89"));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(8u)]
    [InlineData(24u)]
    [InlineData(8192u)]
    public void GameAlloc_RejectsBadAlignment(uint alignment)
    {
        using var fx = new Fixture(BuildImage(codeSize: 0x100, dataSize: 0x100));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.GameAlloc(32, alignment));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.GameFree(0x1000, alignment));
        fx.Raw.GameFree(nint.Zero, alignment); // free(NULL): no-op whatever the alignment
    }

    [Fact]
    public void GameAlloc_RejectsASizeThatWouldOverflowTheBlock()
    {
        using var fx = new Fixture(BuildImage(codeSize: 0x100, dataSize: 0x100));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.GameAlloc(nuint.MaxValue - 8, 16));
        Assert.Equal(0, fx.Bridge.LiveGameAllocCount);
    }

    [Fact]
    public void GameFree_WithAnotherAlignmentThanTheBlock_ThrowsAndKeepsTheBlock()
    {
        using var fx = new Fixture(BuildImage(codeSize: 0x100, dataSize: 0x100));
        nint block = fx.Raw.GameAlloc(100, 64);

        Assert.Throws<InvalidOperationException>(() => fx.Raw.GameFree(block));
        Assert.Equal(1, fx.Bridge.LiveGameAllocCount);

        fx.Raw.GameFree(block, 64);
        Assert.Equal(0, fx.Bridge.LiveGameAllocCount);
    }

    [Fact]
    public void Declare_RejectsAnRvaOrOffsetOutsideTheCodeBeforeReading()
    {
        byte[] image = BuildImage(codeSize: 0x400, dataSize: 0x100);
        new byte[] { 0xE8, 0x11, 0x22, 0x33, 0x44, 0xC3 }.CopyTo(image, 0x1100);
        image[0x13FF] = 0xAA;
        using var fx = new Fixture(image);

        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbol("in.headers", 0x10, "00"));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbol("in.data", 0x1410, "00"));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbol("past.end", 0x13FF, "AA 00"));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbol("va.as.rva", 0x1_4000_1100, "E8"));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbol("huge", ulong.MaxValue, "E8"));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbol("wraps", long.MaxValue, "E8"));
        Assert.Equal(0, fx.Bridge.ReadOriginalCodeCallCount);
        Assert.Equal(fx.Base + 0x13FF, fx.Raw.DeclareSymbol("last.byte", 0x13FF, "AA"));

        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbolByPattern("before", "E8 ?? ?? ?? ?? C3", offset: -0x200));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.DeclareSymbolByPattern("after", "E8 ?? ?? ?? ?? C3", offset: 0x300));
        Assert.Throws<KeyNotFoundException>(() => fx.Raw.GetAddress("after"));
        Assert.Equal(fx.Base + 0x13F8, fx.Raw.DeclareSymbolByPattern("last.eight", "E8 ?? ?? ?? ?? C3", offset: 0x2F8));
        // Near the section end the check bytes are only what is left, so the last byte is still declarable.
        Assert.Equal(fx.Base + 0x13FF, fx.Raw.DeclareSymbolByPattern("tail", "E8 ?? ?? ?? ?? C3", offset: 0x2FF));
        Assert.Equal(fx.Base + 0x13FF, fx.Raw.GetAddress("tail"));
    }

    [Fact]
    public void AddressHooks_ValidateExpectedBytesAndCompactSpacedHex()
    {
        using var fx = HookedImageFixture();
        nint address = fx.Base + 0x1100;
        int before = fx.Bridge.ActiveHookCount;

        Assert.Throws<FormatException>(() => fx.Raw.InstallHook(address, "?? ?? ??", 0x1234, out _));
        Assert.Throws<FormatException>(() => fx.Raw.InstallHook(address, "48 8Z", 0x1234, out _));
        Assert.Throws<FormatException>(() => fx.Raw.InstallHookAt(address, "?? ?? ??", 0x1234, out _));
        Assert.Throws<FormatException>(() => fx.Raw.InstallHookAt(address, "48 8Z", 0x1234, out _));
        Assert.ThrowsAny<ArgumentException>(() => fx.Raw.InstallHookAt(address, " \t", 0x1234, out _));
        Assert.Throws<FormatException>(() => fx.Raw.InstallHookChain(address, "?? ??", HookPhase.Pre, _ => { }));
        Assert.Throws<FormatException>(() => fx.Raw.InstallHookChain(address, "48 8Z", HookPhase.Pre, _ => { }));
        // Whitespace-only is a mistake, not "no check".
        Assert.ThrowsAny<ArgumentException>(() => fx.Raw.InstallHookChain(address, " \t", HookPhase.Pre, _ => { }));
        Assert.Equal(before, fx.Bridge.ActiveHookCount);

        // The bridge, like the shim, accepts only compact hex: spaced input works only if the service compacts it.
        Assert.False(fx.Bridge.VerifyExpectedBytes(address, "48 89 5C 24"));
        using (fx.Raw.InstallHookChain(address, "48 89 5C 24\t?? 57", HookPhase.Pre, _ => { }))
        using (fx.Raw.InstallHook(address, "48 89 5C 24 ?? 57", 0x1234, out _))
        using (fx.Raw.InstallHookAt(address, "48 89 5C 24 ?? 57", 0x5678, out _))
        {
            Assert.Equal(before + 3, fx.Bridge.ActiveHookCount);
        }

        // null (no check) is still allowed for chains and InstallHookAt.
        fx.Raw.InstallHookChain(address, null, HookPhase.Pre, _ => { }).Dispose();
        fx.Raw.InstallHookAt(address, null, 0x1234, out _).Dispose();
    }

    [Fact]
    public void GameAlloc_ReturnsAlignedBlockThatGameFreeReleases()
    {
        using var fx = new Fixture(BuildImage(codeSize: 0x100, dataSize: 0x100));
        Assert.Throws<ArgumentOutOfRangeException>(() => fx.Raw.GameAlloc(0));

        nint block = fx.Raw.GameAlloc(100, 64);
        Assert.Equal((nint)0, block % 64);
        fx.Raw.Write(block + 96, 0x01020304);
        Assert.Equal(1, fx.Bridge.LiveGameAllocCount);

        fx.Raw.GameFree(block, 64);
        fx.Raw.GameFree(nint.Zero);
        Assert.Equal(0, fx.Bridge.LiveGameAllocCount);
    }

    /// <summary>A minimal PE image: headers, an executable section of <paramref name="codeSize"/> bytes at <see cref="CodeRva"/>, then a data section.</summary>
    internal static byte[] BuildImage(int codeSize, int dataSize)
    {
        const int peOffset = 0x80;
        const int optionalSize = 0xF0;
        var image = new byte[CodeRva + codeSize + dataSize];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BitConverter.GetBytes(peOffset).CopyTo(image, 0x3C);
        BitConverter.GetBytes(0x00004550u).CopyTo(image, peOffset);
        BitConverter.GetBytes((ushort)2).CopyTo(image, peOffset + 6);
        BitConverter.GetBytes((ushort)optionalSize).CopyTo(image, peOffset + 20);

        int table = peOffset + 24 + optionalSize;
        WriteSection(image, table, ".text", CodeRva, (uint)codeSize, 0x60000020);
        WriteSection(image, table + 40, ".data", CodeRva + (uint)codeSize, (uint)dataSize, 0xC0000040);
        return image;
    }

    private static void WriteSection(byte[] image, int at, string name, uint rva, uint size, uint characteristics)
    {
        System.Text.Encoding.ASCII.GetBytes(name).CopyTo(image, at);
        BitConverter.GetBytes(size).CopyTo(image, at + 8);
        BitConverter.GetBytes(rva).CopyTo(image, at + 12);
        BitConverter.GetBytes(characteristics).CopyTo(image, at + 36);
    }

    /// <summary>Copies an image into unmanaged memory used as the simulated bridge's image base.</summary>
    private sealed class Fixture : IDisposable
    {
        public Fixture(byte[] image)
        {
            Base = Marshal.AllocHGlobal(image.Length);
            Marshal.Copy(image, 0, Base, image.Length);
            Bridge = new SimulatedNativeBridge(imageBase: Base) { SimulatedImageSize = image.Length };
            Raw = new RawMemoryService(JsonAddressLibrary.FromBridge(Bridge), Bridge);
        }

        public nint Base { get; }

        public SimulatedNativeBridge Bridge { get; }

        public RawMemoryService Raw { get; }

        public void Dispose()
        {
            Bridge.Dispose();
            Marshal.FreeHGlobal(Base);
        }
    }
}
