using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>
/// ABI 0.9.0 game data decompression: <c>files_oodle_decompress</c> (slot 223, 1800 B table) marshaling,
/// status mapping, argument validation at the managed boundary, and the SDK <see cref="FileOverlayServiceExtensions"/> helpers.
/// </summary>
[Collection("NativeEntryPointSerial")]
public sealed unsafe class OodleDecompressTests
{
    private static NmBuildId s_buildId;
    private static NmStatus s_status;
    private static int s_calls;
    private static nuint s_compressedLen;
    private static nuint s_rawLen;
    private static byte s_firstCompressedByte;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockGetHostInfo(NmHostInfo* outInfo)
    {
        outInfo->StructSize = (uint)sizeof(NmHostInfo);
        outInfo->AbiVersion = NativeShimConstants.AbiVersion;
        outInfo->BuildId = s_buildId;
        outInfo->Flags = NmHostFlags.Initialized;
        outInfo->ImageBase = NativeShimConstants.NominalImageBase;
        outInfo->ImageSize = 0x0500_0000u;
        "3.29.3d\0"u8.CopyTo(new Span<byte>(outInfo->BuildVersion, 16));
        return NmStatus.Ok;
    }

    // Writes raw[i] = compressed[0] ^ i, then returns the configured status.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockDecompress(byte* compressed, nuint compressedLen, byte* raw, nuint rawLen)
    {
        s_calls++;
        s_compressedLen = compressedLen;
        s_rawLen = rawLen;
        s_firstCompressedByte = compressed[0];
        for (nuint i = 0; i < rawLen; i++)
        {
            raw[i] = (byte)(compressed[0] ^ (byte)i);
        }

        return s_status;
    }

    private static NmAbiTable MakeTable(NmBuildId buildId, bool withDecompress)
    {
        s_buildId = buildId;
        s_status = NmStatus.Ok;
        s_calls = 0;
        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo;
        if (withDecompress)
        {
            table.FilesOodleDecompress = &MockDecompress;
        }

        return table;
    }

    [Fact]
    public void AbiLayout_SlotAndStatusMatchNativeHeader()
    {
        Assert.Equal(0x00000900u, NativeShimConstants.AbiVersion);
        Assert.Equal(1800, sizeof(NmAbiTable));
        Assert.Equal(8 + (223 * 8), (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.FilesOodleDecompress)));
        Assert.Equal(-18, (int)NmStatus.ErrInvalidData);
        Assert.Equal(16 * 1024 * 1024, NativeShimConstants.OodleMaxDecompressedBytes);
        Assert.Equal(NativeShimConstants.OodleMaxDecompressedBytes, FileOverlayServiceExtensions.MaxOodleDecompressedSize);
    }

    [Fact]
    public void Decompress_Success_PassesBuffersAndReturnsOutput()
    {
        NmAbiTable table = MakeTable(NmBuildId.Build3293d328228, withDecompress: true);
        using var bridge = new NativeShimBridge((nint)(&table));
        var files = new FileOverlayService(bridge);

        Assert.True(bridge.SupportsOodleDecompress);
        Assert.True(files.CanDecompressOodle());

        byte[] compressed = [0x5A, 1, 2];
        byte[] raw = files.DecompressOodle(compressed, 300);
        Assert.Equal(1, s_calls);
        Assert.Equal((nuint)3, s_compressedLen);
        Assert.Equal((nuint)300, s_rawLen);
        Assert.Equal(0x5A, s_firstCompressedByte);
        Assert.Equal(300, raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            Assert.Equal((byte)(0x5A ^ (byte)i), raw[i]);
        }

        Span<byte> span = new byte[16];
        FileOverlayServiceExtensions.DecompressOodle(files, compressed, span);
        Assert.Equal((byte)(0x5A ^ 15), span[15]);
        Assert.Equal(2, s_calls);
    }

    [Theory]
    [InlineData(NmStatus.ErrInvalidData, typeof(InvalidDataException))]
    [InlineData(NmStatus.ErrGameException, typeof(InvalidOperationException))]
    [InlineData(NmStatus.ErrSymbolNotFound, typeof(NotSupportedException))]
    [InlineData(NmStatus.ErrByteMismatch, typeof(NotSupportedException))]
    [InlineData(NmStatus.ErrNotSupportedOnPlatform, typeof(NotSupportedException))]
    [InlineData(NmStatus.ErrNotInitialized, typeof(NotSupportedException))]
    [InlineData(NmStatus.ErrAllocFailed, typeof(InvalidOperationException))]
    public void Decompress_NativeFailure_MapsToException(NmStatus status, Type expected)
    {
        NmAbiTable table = MakeTable(NmBuildId.Build3293d328228, withDecompress: true);
        using var bridge = new NativeShimBridge((nint)(&table));
        var files = new FileOverlayService(bridge);
        s_status = status;

        Exception ex = Assert.ThrowsAny<Exception>(() => files.DecompressOodle([1, 2, 3], 64));
        Assert.IsType(expected, ex);
        Assert.Equal(1, s_calls);
        Assert.Equal(status != NmStatus.ErrGameException, files.CanDecompressOodle());
    }

    [Fact]
    public void Decompress_AfterDecoderFault_IsDisabledWithoutNativeCall()
    {
        NmAbiTable table = MakeTable(NmBuildId.Build3293d328228, withDecompress: true);
        using var bridge = new NativeShimBridge((nint)(&table));
        var files = new FileOverlayService(bridge);
        s_status = NmStatus.ErrGameException;
        Assert.Throws<InvalidOperationException>(() => files.DecompressOodle([1, 2, 3], 64));

        s_status = NmStatus.Ok;
        Assert.False(bridge.SupportsOodleDecompress);
        Assert.Throws<NotSupportedException>(() => files.DecompressOodle([1, 2, 3], 64));
        Assert.Equal(1, s_calls);
    }

    [Fact]
    public void Decompress_InvalidSizes_RejectedBeforeNativeCall()
    {
        NmAbiTable table = MakeTable(NmBuildId.Build3293d328228, withDecompress: true);
        using var bridge = new NativeShimBridge((nint)(&table));
        var files = new FileOverlayService(bridge);
        int max = FileOverlayServiceExtensions.MaxOodleDecompressedSize;

        Assert.Throws<ArgumentOutOfRangeException>("compressed", () => files.DecompressOodle(ReadOnlySpan<byte>.Empty, 16));
        Assert.Throws<ArgumentOutOfRangeException>("decompressedSize", () => files.DecompressOodle([1], 0));
        Assert.Throws<ArgumentOutOfRangeException>("decompressedSize", () => files.DecompressOodle([1], -1));
        Assert.Throws<ArgumentOutOfRangeException>("decompressedSize", () => files.DecompressOodle([1], max + 1));
        Assert.Throws<ArgumentOutOfRangeException>("output", () => FileOverlayServiceExtensions.DecompressOodle(files, [1], Span<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>("output", () => FileOverlayServiceExtensions.DecompressOodle(files, [1], new byte[max + 1]));
        Assert.Throws<ArgumentOutOfRangeException>("compressed", () => files.DecompressOodle(new byte[max + 1], 16));

        // Mods calling the capability interface directly (instance method) hit the same checks in the bridge.
        Assert.Throws<ArgumentOutOfRangeException>("compressed", () => files.DecompressOodle(ReadOnlySpan<byte>.Empty, new byte[4]));
        Assert.Throws<ArgumentOutOfRangeException>("compressed", () => files.DecompressOodle(new byte[max + 1], new byte[4]));
        Assert.Throws<ArgumentOutOfRangeException>("output", () => files.DecompressOodle(new byte[] { 1 }, Span<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>("output", () => files.DecompressOodle(new byte[] { 1 }, new byte[max + 1]));
        Assert.Equal(0, s_calls);

        byte[] atMax = files.DecompressOodle([7], max);
        Assert.Equal(max, atMax.Length);
        Assert.Equal(1, s_calls);
    }

    [Theory]
    [InlineData(NmBuildId.Synthetic, true)]
    [InlineData(NmBuildId.Unknown, true)]
    [InlineData(NmBuildId.Build3293d328228, false)]
    public void Decompress_Unavailable_IsNotSupportedWithoutNativeCall(NmBuildId buildId, bool withDecompress)
    {
        NmAbiTable table = MakeTable(buildId, withDecompress);
        using var bridge = new NativeShimBridge((nint)(&table));
        var files = new FileOverlayService(bridge);

        Assert.False(bridge.SupportsOodleDecompress);
        Assert.False(files.CanDecompressOodle());
        Assert.Throws<NotSupportedException>(() => files.DecompressOodle([1, 2], 8));
        Assert.Throws<NotSupportedException>(() => FileOverlayServiceExtensions.DecompressOodle(files, [1, 2], new byte[8]));
        Assert.Throws<NotSupportedException>(() => files.DecompressOodle(new byte[] { 1, 2 }, new byte[8]));
        Assert.Equal(0, s_calls);
    }

    [Fact]
    public void Decompress_ThroughModScopedFiles_ForwardsToHost()
    {
        NmAbiTable table = MakeTable(NmBuildId.Build3293d328228, withDecompress: true);
        using var bridge = new NativeShimBridge((nint)(&table));
        using var host = new ClientHostRuntime(bridge);
        var mod = new CaptureFilesMod();
        host.Loader.LoadInProcessMod(new ClientModManifest("oodle-probe", "Oodle Probe", "1.0.0"), mod);

        IFileOverlayService files = Assert.IsAssignableFrom<IFileOverlayService>(mod.Files);
        Assert.IsAssignableFrom<IGameDataDecompressor>(files);
        Assert.True(files.CanDecompressOodle());
        byte[] raw = files.DecompressOodle([0x33], 8);
        Assert.Equal((byte)(0x33 ^ 7), raw[7]);
        Assert.Equal(1, s_calls);
    }

    [Fact]
    public void Decompress_SimulatedBridge_IsNotSupported()
    {
        using var sim = new SimulatedNativeBridge(ClientBuildId.Build3293d);
        var files = new FileOverlayService(sim);
        Assert.False(files.CanDecompressOodle());
        Assert.Throws<NotSupportedException>(() => files.DecompressOodle([1], 4));
    }

    private sealed class CaptureFilesMod : IClientMod
    {
        public IFileOverlayService? Files { get; private set; }

        public void Load(IClientContext context) => Files = context.Game.Files;
    }
}
