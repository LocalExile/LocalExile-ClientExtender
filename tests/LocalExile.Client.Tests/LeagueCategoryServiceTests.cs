using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using Xunit;

namespace LocalExile.Client.Host.Tests;

public sealed class LeagueCategoryServiceTests
{
    private static readonly long Address = 0x140162237, Cell = 0x13FFF0004;

    [Theory]
    [InlineData("83b8d000000033", "833d", "33")] // cmp dword [rax+0xd0], 0x33
    [InlineData("8b81d0000000", "8b05", "")]     // mov eax, [rcx+0xd0]
    [InlineData("3b91d0000000", "3b15", "")]     // cmp edx, [rcx+0xd0]
    [InlineData("3991d0000000", "3915", "")]     // cmp [rcx+0xd0], edx
    [InlineData("458b80d0000000", "448b05", "")] // mov r8d, [r8+0xd0]
    public void RedirectKeepsTheInstructionAndReadsTheCell(string original, string opcode, string immediate)
    {
        byte[] redirected = LeagueCategoryService.Redirect(Convert.FromHexString(original), (nint)Address, (nint)Cell);

        Assert.Equal(original.Length / 2, redirected.Length);
        int displacementAt = opcode.Length / 2;
        Assert.Equal(Convert.FromHexString(opcode), redirected[..displacementAt]);
        Assert.Equal(Convert.FromHexString(immediate), redirected[(displacementAt + 4)..]);
        Assert.Equal(Cell, Address + redirected.Length + BitConverter.ToInt32(redirected, displacementAt));
    }

    [Theory]
    [InlineData("83b8d0")]           // cut short
    [InlineData("8b41d0909090")]     // 8-bit displacement
    [InlineData("8b84d0d0000000")]   // SIB byte
    [InlineData("458b80d00000")]     // cut short after a REX prefix
    public void RedirectRefusesOtherOperands(string original) =>
        Assert.Throws<InvalidOperationException>(() =>
            LeagueCategoryService.Redirect(Convert.FromHexString(original), (nint)Address, (nint)Cell));

    [Fact]
    public void RedirectRefusesACellOutOfReach() =>
        Assert.Throws<InvalidOperationException>(() =>
            LeagueCategoryService.Redirect(Convert.FromHexString("8b81d0000000"), (nint)Address, (nint)(Address + 0x1_0000_0000)));

    [Theory]
    [InlineData("3.29.3c.json")]
    [InlineData("3.29.3c-328126.json")]
    [InlineData("3.29.3d.json")]
    public void EveryBuildPinsRedirectableSites(string file)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "NativeMods.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        JsonAddressLibrary library = JsonAddressLibrary.LoadFromFile(Path.Combine(root.FullName, "data", "addresses", file));
        foreach (string symbol in LeagueCategoryService.Symbols.Values.SelectMany(names => names))
        {
            Assert.True(library.TryGetEntry(symbol, out AddressEntry? entry), symbol);
            byte[] original = Convert.FromHexString(entry!.ExpectedBytes!);
            nint address = library.ResolveAddress(symbol);
            byte[] redirected = LeagueCategoryService.Redirect(original, address, (nint)Cell);
            Assert.Equal(original.Length, redirected.Length);
            Assert.Equal(0xD0, BitConverter.ToInt32(original, original[0] >> 4 == 4 ? 3 : 2));
        }
    }

    [Fact]
    public void OverridesRedirectTheirOwnSitesAndTheLastOneRestoresThem()
    {
        using var code = new FakeCode();
        code.Bridge.DrainGameThreadQueue(); // this thread is the game's from here on
        using LeagueCategoryService service = code.Service();

        IDisposable first = service.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.PinSite));
        Assert.Null(code.CategoryAt(FakeCode.PanelSite));

        IDisposable second = service.Override(LeagueCategoryUse.LeagueContent, 42);
        Assert.Equal(42, code.CategoryAt(FakeCode.QuestSite));
        second.Dispose();
        second.Dispose();
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));

        first.Dispose();
        Assert.True(code.IsOriginal);
        Assert.Equal(4, code.Writes); // two sites there and back; a new category alone writes no code
    }

    [Fact]
    public void DisposeRestoresEverySite()
    {
        using var code = new FakeCode();
        code.Bridge.DrainGameThreadQueue();
        LeagueCategoryService service = code.Service();
        IDisposable panel = service.Override(LeagueCategoryUse.SentinelPanel, 51);
        service.Override(LeagueCategoryUse.LeagueContent, 59);

        service.Dispose();
        Assert.True(code.IsOriginal);
        Assert.False(service.IsAvailable);
        panel.Dispose();
        service.Override(LeagueCategoryUse.SentinelPanel, 51).Dispose();
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void OtherThreadsLeaveTheCodeToTheGameThread()
    {
        using var code = new FakeCode();
        code.Bridge.DrainGameThreadQueue();
        LeagueCategoryService service = code.Service();

        IDisposable? handle = null;
        OnAnotherThread(() => handle = service.Override(LeagueCategoryUse.SentinelPanel, 51));
        Assert.True(code.IsOriginal);
        code.Bridge.DrainGameThreadQueue();
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));

        OnAnotherThread(handle!.Dispose);
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));
        code.Bridge.DrainGameThreadQueue();
        Assert.True(code.IsOriginal);

        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        OnAnotherThread(service.Dispose);
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));
        code.Bridge.DrainGameThreadQueue();
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void AFailedWriteRestoresTheUseAndTurnsTheServiceOff()
    {
        using var code = new FakeCode();
        code.Bridge.DrainGameThreadQueue();
        using LeagueCategoryService service = code.Service();
        code.Fails = (address, redirect) => address == code.Address(FakeCode.PinSite) && redirect;

        IDisposable handle = service.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.True(code.IsOriginal);
        Assert.False(service.IsAvailable);
        Assert.Single(code.Errors);
        handle.Dispose();
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void AFailedRestoreIsTriedAgain()
    {
        using var code = new FakeCode();
        code.Bridge.DrainGameThreadQueue();
        LeagueCategoryService service = code.Service();
        IDisposable handle = service.Override(LeagueCategoryUse.LeagueContent, 59);

        code.Fails = (address, redirect) => address == code.Address(FakeCode.QuestSite) && !redirect;
        handle.Dispose();
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite)); // still reads a valid value
        Assert.Null(code.CategoryAt(FakeCode.PinSite));

        code.Fails = null;
        service.Dispose();
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void SimulatedBridgeIsUnavailableAndOverridesAreHarmless()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        Assert.False(host.LeagueCategory.IsAvailable);
        host.LeagueCategory.Override(LeagueCategoryUse.LeagueContent, 59).Dispose();
        Assert.Throws<ArgumentOutOfRangeException>(() => host.LeagueCategory.Override(LeagueCategoryUse.LeagueContent, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.LeagueCategory.Override(LeagueCategoryUse.LeagueContent, 61));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.LeagueCategory.Override((LeagueCategoryUse)9, 59));
    }

    [Fact]
    public async Task UnloadEndsTheModsOverrides()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        host.Start();
        var owner = host.Loader.LoadInProcessMod(new ClientModManifest("league", "League", "1.0.0"), new EmptyMod());
        var service = new RecordingService();
        var scoped = new ScopedGameServices.TrackedLeagueCategoryService(service, handle => ClientModLoader.TrackModDisposable(owner, handle));

        scoped.Override(LeagueCategoryUse.SentinelPanel, 51);
        Assert.Equal(1, service.Live);
        await host.Loader.UnloadModAsync("league");
        Assert.Equal(0, service.Live);
    }

    private static void OnAnotherThread(Action action)
    {
        var thread = new Thread(() => action());
        thread.Start();
        thread.Join();
    }

    // Three instructions in a pretended image next to real memory for the values.
    private sealed class FakeCode : IDisposable
    {
        public const int PanelSite = 0, QuestSite = 1, PinSite = 2;
        private static readonly string[] Original = ["83b8d000000033", "458b80d0000000", "3991d0000000"];
        private readonly nint _cells = System.Runtime.InteropServices.Marshal.AllocHGlobal(16);
        private readonly Dictionary<nint, byte[]> _code = [];

        public FakeCode()
        {
            for (int site = 0; site < Original.Length; site++)
                _code[Address(site)] = Convert.FromHexString(Original[site]);
        }

        public SimulatedNativeBridge Bridge { get; } = new();
        public List<string> Errors { get; } = [];
        public int Writes { get; private set; }
        public Func<nint, bool, bool>? Fails { get; set; }
        public bool IsOriginal => Enumerable.Range(0, Original.Length).All(site => CategoryAt(site) is null);

        public nint Address(int site) => _cells + 0x1000 + site * 0x10;

        public LeagueCategoryService Service()
        {
            LeagueCategoryService.Instruction Code(int site) => new(Address(site), Convert.FromHexString(Original[site]));
            return new LeagueCategoryService(Bridge, new Dictionary<LeagueCategoryUse, LeagueCategoryService.Instruction[]>
            {
                [LeagueCategoryUse.SentinelPanel] = [Code(PanelSite)],
                [LeagueCategoryUse.LeagueContent] = [Code(QuestSite), Code(PinSite)],
            }, _cells, Write, (level, _, message) =>
            {
                if (level == "ERROR") Errors.Add(message);
            });
        }

        // The value a redirected instruction reads; null while it still reads the instance's own category.
        public int? CategoryAt(int site)
        {
            byte[] now = _code[Address(site)], original = Convert.FromHexString(Original[site]);
            if (now.SequenceEqual(original)) return null;
            int displacementAt = original[0] >> 4 == 4 ? 3 : 2;
            nint read = Address(site) + now.Length + BitConverter.ToInt32(now, displacementAt);
            Assert.InRange(read, _cells, _cells + 12);
            return System.Runtime.InteropServices.Marshal.ReadInt32(read);
        }

        private void Write(nint address, byte[] bytes)
        {
            bool redirect = !Original.Contains(Convert.ToHexString(bytes).ToLowerInvariant());
            if (Fails?.Invoke(address, redirect) == true) throw new InvalidOperationException("no access");
            Assert.True(Bridge.IsOnGameThread);
            _code[address] = bytes;
            Writes++;
        }

        public void Dispose()
        {
            Bridge.Dispose();
            System.Runtime.InteropServices.Marshal.FreeHGlobal(_cells);
        }
    }

    private sealed class EmptyMod : IClientMod
    {
        public void Load(IClientContext context) { }
        public void Unload() { }
    }

    private sealed class RecordingService : ILeagueCategoryService
    {
        public int Live { get; private set; }
        public bool IsAvailable => true;
        public IDisposable Override(LeagueCategoryUse use, int category)
        {
            Live++;
            return new Ending(() => Live--);
        }

        private sealed class Ending(Action end) : IDisposable
        {
            private Action? _end = end;
            public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
        }
    }
}
