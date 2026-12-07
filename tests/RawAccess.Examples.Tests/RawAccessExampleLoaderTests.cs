using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using Xunit;

namespace RawAccess.Examples.Tests;

/// <summary>
/// Loads the built example mods through <c>ClientModLoader</c> against a simulated client image.
/// They check hook install and removal only: the simulator never runs the hooked code, so the counting is not exercised.
/// </summary>
public sealed class RawAccessExampleLoaderTests
{
    private const uint CodeRva = 0x1000;
    private const ulong UploadRva = 0xF3B430;
    private const string UploadBytes = "44 89 4C 24 20 44 89 44 24 18 48 89 54 24 10";
    private const string DrawQuadPattern = "48 8B C4 48 89 58 08 48 89 70 10 48 89 78 18 4C 89 60 20 55 41 56 41 57 48 8D A8 38";
    private const string CollideWithPattern = "40 55 53 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 58 FF FF FF 48 81 EC A8 01 00 00 4C 8B F2 48";

    public static TheoryData<string, string, string, int> PatternMods => new()
    {
        { "RawAccess.UiQuadCounter", "uiquadcounter", DrawQuadPattern, 0 },
        { "RawAccess.UiQuadCounter", "uiquadcounter", DrawQuadPattern, 2 },
        { "RawAccess.ProjectileHitCounter", "projectilehitcounter", CollideWithPattern, 0 },
        { "RawAccess.ProjectileHitCounter", "projectilehitcounter", CollideWithPattern, 2 },
    };

    [Theory]
    [MemberData(nameof(PatternMods))]
    public async Task PatternNotUnique_StaysOffWithWarningAndNoHook(string folder, string id, string pattern, int copies)
    {
        using var staged = new StagedMod(folder, id);
        using var sim = new SimulatedImage(Image(pattern, copies));
        using var host = new ClientHostRuntime(sim.Bridge);
        host.Start();

        Assert.False(LoadAndCheck(host, staged.Directory).IsDisabled);

        Assert.Equal(0, sim.Bridge.ActiveHookCount);
        Assert.Equal(0, sim.Bridge.LiveGameAllocCount);
        Assert.Contains(host.Overlay.GetRecentLogs(), e => e.Level == "WARN" && e.Message.Contains($"matched {copies} time(s)", StringComparison.Ordinal));
        Assert.True((await host.Loader.UnloadModAsync(id)).UnloadedCleanly);
    }

    [Fact]
    public async Task UiQuadCounter_UniquePattern_HooksUntilUnload()
    {
        using var staged = new StagedMod("RawAccess.UiQuadCounter", "uiquadcounter");
        using var sim = new SimulatedImage(Image(DrawQuadPattern, 1));
        using var host = new ClientHostRuntime(sim.Bridge);
        host.Start();

        LoadAndCheck(host, staged.Directory);
        Assert.Equal(1, sim.Bridge.ActiveHookCount);

        Assert.True((await host.Loader.UnloadModAsync("uiquadcounter")).UnloadedCleanly);
        Assert.Equal(0, sim.Bridge.ActiveHookCount);
    }

    [Fact]
    public async Task ProjectileHitCounter_UnloadRemovesHookBeforeFreeingCounters()
    {
        using var staged = new StagedMod("RawAccess.ProjectileHitCounter", "projectilehitcounter");
        using var sim = new SimulatedImage(Image(CollideWithPattern, 1));
        using var host = new ClientHostRuntime(sim.Bridge);
        host.Start();
        var hooksAtFree = new List<int>();
        sim.Bridge.OnGameFree = _ => hooksAtFree.Add(sim.Bridge.ActiveHookCount);

        LoadAndCheck(host, staged.Directory);
        Assert.Equal(1, sim.Bridge.ActiveHookCount);
        Assert.Equal(1, sim.Bridge.LiveGameAllocCount);

        Assert.True((await host.Loader.UnloadModAsync("projectilehitcounter")).UnloadedCleanly);
        Assert.Equal(0, Assert.Single(hooksAtFree)); // the detour writes to the block, so it must be gone first
        Assert.Equal(0, sim.Bridge.ActiveHookCount);
        Assert.Equal(0, sim.Bridge.LiveGameAllocCount);
    }

    [Fact]
    public async Task TextureUploadMeter_MatchingBytes_HooksUntilUnload()
    {
        byte[] image = BuildImage(codeSize: (int)(UploadRva - CodeRva) + 0x100);
        Convert.FromHexString(UploadBytes.Replace(" ", "", StringComparison.Ordinal)).CopyTo(image, (int)UploadRva);
        using var staged = new StagedMod("RawAccess.TextureUploadMeter", "textureuploadmeter");
        using var sim = new SimulatedImage(image);
        using var host = new ClientHostRuntime(sim.Bridge);
        host.Start();

        LoadAndCheck(host, staged.Directory);
        Assert.Equal(1, sim.Bridge.ActiveHookCount);

        Assert.True((await host.Loader.UnloadModAsync("textureuploadmeter")).UnloadedCleanly);
        Assert.Equal(0, sim.Bridge.ActiveHookCount);
    }

    [Fact]
    public void TextureUploadMeter_BytesMismatch_FailsTheLoad()
    {
        using var staged = new StagedMod("RawAccess.TextureUploadMeter", "textureuploadmeter");
        using var sim = new SimulatedImage(BuildImage(codeSize: (int)(UploadRva - CodeRva) + 0x100));
        using var host = new ClientHostRuntime(sim.Bridge);
        host.Start();

        // DeclareSymbol's byte check, not some other load failure.
        var ex = Assert.Throws<InvalidOperationException>(() => LoadAndCheck(host, staged.Directory));
        Assert.Contains("'textureuploadmeter.upload'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("do not match", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, sim.Bridge.ActiveHookCount);
    }

    // Not inlined so no reference to the mod outlives the call and the load context can be collected.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static LoadedModState LoadAndCheck(ClientHostRuntime host, string directory) =>
        new(host.Loader.LoadModFromDirectory(directory).IsDisabled);

    private readonly record struct LoadedModState(bool IsDisabled);

    /// <summary>
    /// The installed layout (mod.json + client dll) in a temp folder, deleted on dispose. The manifest floor is the
    /// unreleased SDK with these APIs; this branch still reports the current SDK, so the staged copy is lowered to it.
    /// </summary>
    private sealed class StagedMod : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "lece-raw-example-" + Guid.NewGuid().ToString("N"));

        public StagedMod(string folder, string id)
        {
            Directory = Path.Combine(_root, id);
            System.IO.Directory.CreateDirectory(Directory);
            try
            {
                string manifest = File.ReadAllText(Path.Combine(RawAccessExamplesTests.FindRepoRoot(), "examples", folder, "mod.json"))
                    .Replace(RawAccessExamplesTests.SdkRange, $">={SdkVersion.Current} <2.0.0", StringComparison.Ordinal);
                File.WriteAllText(Path.Combine(Directory, "mod.json"), manifest);
                // The example project references put the dll next to the tests.
                string dll = $"{id}.Client.dll";
                File.Copy(Path.Combine(AppContext.BaseDirectory, dll), Path.Combine(Directory, dll));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public string Directory { get; }

        public void Dispose()
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    System.IO.Directory.Delete(_root, recursive: true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 4) return; // shortcut: leave a locked folder behind rather than fail the test
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static byte[] Image(string pattern, int copies)
    {
        byte[] image = BuildImage(codeSize: 0x1000);
        byte[] bytes = Convert.FromHexString(pattern.Replace(" ", "", StringComparison.Ordinal));
        for (int i = 0; i < copies; i++)
        {
            bytes.CopyTo(image, (int)CodeRva + 0x100 + (i * 0x400));
        }

        return image;
    }

    // A minimal PE image: headers and one executable section at CodeRva (as in LocalExile.Client.Tests).
    private static byte[] BuildImage(int codeSize)
    {
        const int peOffset = 0x80;
        const int optionalSize = 0xF0;
        var image = new byte[CodeRva + codeSize];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BitConverter.GetBytes(peOffset).CopyTo(image, 0x3C);
        BitConverter.GetBytes(0x00004550u).CopyTo(image, peOffset);
        BitConverter.GetBytes((ushort)1).CopyTo(image, peOffset + 6);
        BitConverter.GetBytes((ushort)optionalSize).CopyTo(image, peOffset + 20);
        int section = peOffset + 24 + optionalSize;
        ".text"u8.CopyTo(image.AsSpan(section));
        BitConverter.GetBytes((uint)codeSize).CopyTo(image, section + 8);
        BitConverter.GetBytes(CodeRva).CopyTo(image, section + 12);
        BitConverter.GetBytes(0x60000020u).CopyTo(image, section + 36);
        return image;
    }

    private sealed class SimulatedImage : IDisposable
    {
        private readonly nint _base;

        public SimulatedImage(byte[] image)
        {
            _base = Marshal.AllocHGlobal(image.Length);
            Marshal.Copy(image, 0, _base, image.Length);
            Bridge = new SimulatedNativeBridge(imageBase: _base) { SimulatedImageSize = image.Length };
        }

        public SimulatedNativeBridge Bridge { get; }

        public void Dispose()
        {
            Bridge.Dispose();
            Marshal.FreeHGlobal(_base);
        }
    }
}
