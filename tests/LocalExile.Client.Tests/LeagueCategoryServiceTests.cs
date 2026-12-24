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
    [InlineData("8981d0000000")]     // another opcode: mov [rcx+0xd0], eax
    [InlineData("8380d000000001")]   // another operation of opcode 83: add
    [InlineData("8b81d000000090")]   // a byte too many
    [InlineData("488b81d0000000")]   // REX.W: mov rax, [rcx+0xd0] reads 64 bits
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
        JsonAddressLibrary library = Library(file);
        foreach (string symbol in LeagueCategoryService.Symbols.Values.SelectMany(names => names))
        {
            Assert.True(library.TryGetEntry(symbol, out AddressEntry? entry), symbol);
            byte[] original = Convert.FromHexString(entry!.ExpectedBytes!);
            byte[] redirected = LeagueCategoryService.Redirect(original, library.ImageBase + (nint)entry.Rva!.Value, (nint)Cell);
            Assert.Equal(original.Length, redirected.Length);
            Assert.Equal(0xD0, BitConverter.ToInt32(original, original[0] >> 4 == 4 ? 3 : 2));
        }
    }

    [Fact]
    public void OverridesRedirectTheirOwnSitesAndTheLastOneRestoresThem()
    {
        using var code = new FakeCode();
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
        Assert.Equal(2, code.Writes); // both sites at once, there and back; a new category alone writes no code
    }

    [Fact]
    public void DisposeRestoresEverySite()
    {
        using var code = new FakeCode();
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
    public void AnyThreadMayStartAndEndAnOverride()
    {
        using var code = new FakeCode();
        LeagueCategoryService service = code.Service();

        IDisposable? handle = null;
        OnAnotherThread(() => handle = service.Override(LeagueCategoryUse.SentinelPanel, 51));
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));
        OnAnotherThread(handle!.Dispose);
        Assert.True(code.IsOriginal);

        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        OnAnotherThread(service.Dispose);
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void AFailedWriteRestoresTheUseAndTurnsTheServiceOff()
    {
        using var code = new FakeCode();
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
    public void AFailureThatPassesIsNotSeen()
    {
        using var code = new FakeCode();
        using LeagueCategoryService service = code.Service();
        int failures = 2;
        code.Fails = (_, _) => failures-- > 0;

        IDisposable handle = service.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.Equal(59, code.CategoryAt(FakeCode.PinSite));
        failures = 2;
        handle.Dispose();
        Assert.True(code.IsOriginal);
        Assert.True(service.IsAvailable);
        Assert.Empty(code.Errors);
    }

    [Theory]
    [InlineData(NmStatus.ErrAllocFailed, 3)]
    [InlineData(NmStatus.ErrByteMismatch, 1)]
    [InlineData(NmStatus.ErrInvalidArg, 1)]
    [InlineData(NmStatus.ErrNotSupportedOnPlatform, 1)]
    public void OnlyAFailureThatCanPassIsTriedAgain(NmStatus status, int attempts)
    {
        using var code = new FakeCode { Failure = status };
        using LeagueCategoryService service = code.Service();
        int calls = 0;
        code.Fails = (_, _) => ++calls > 0;

        service.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.Equal(attempts, calls);
        Assert.False(service.IsAvailable);
        Assert.Contains(status.ToString(), Assert.Single(code.Errors));
    }

    [Fact]
    public void AFailedRestoreIsTriedAgain()
    {
        using var code = new FakeCode();
        LeagueCategoryService service = code.Service();
        IDisposable handle = service.Override(LeagueCategoryUse.LeagueContent, 59);

        code.Fails = (address, redirect) => address == code.Address(FakeCode.QuestSite) && !redirect;
        handle.Dispose();
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite)); // still reads a valid value
        Assert.Equal(59, code.CategoryAt(FakeCode.PinSite));   // and so does the rest of the use
        Assert.False(service.IsAvailable);

        code.Fails = null;
        service.Dispose();
        Assert.True(code.IsOriginal);
    }

    [Theory]
    [InlineData(NmStatus.ErrAllocFailed, 3)]
    [InlineData(NmStatus.ErrByteMismatch, 1)]
    public void AFailedRestoreCountsOnceAndStillEndsTheOtherUse(NmStatus status, int attempts)
    {
        using var code = new FakeCode { Failure = status };
        using LeagueCategoryService service = code.Service();
        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        IDisposable content = service.Override(LeagueCategoryUse.LeagueContent, 59);
        int calls = 0;
        code.Fails = (address, _) => address == code.Address(FakeCode.QuestSite) && ++calls > 0;

        content.Dispose();
        Assert.Equal(attempts, calls);
        Assert.Single(code.Errors);
        Assert.False(service.IsAvailable);
        Assert.Null(code.CategoryAt(FakeCode.PanelSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.PinSite));

        service.Dispose(); // the next try
        Assert.Equal(2 * attempts, calls);
        Assert.Equal(2, code.Errors.Count);
        Assert.Null(code.CategoryAt(FakeCode.PanelSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.PinSite));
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
        using var code = new FakeCode();
        using LeagueCategoryService service = code.Service();
        using var host = new ClientHostRuntime(code.Bridge);
        host.Start();
        LoadedClientMod owner = Load(host, "league");
        var scoped = new ScopedGameServices.TrackedLeagueCategoryService(service, owner);

        scoped.Override(LeagueCategoryUse.SentinelPanel, 51);
        scoped.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));
        await host.Loader.UnloadModAsync("league");
        Assert.True(code.IsOriginal);

        scoped.Override(LeagueCategoryUse.SentinelPanel, 51); // a late call of the unloaded mod
        Assert.True(code.IsOriginal);
        Assert.Empty(owner.TrackedDisposables);
    }

    [Fact]
    public void AnOverrideStartedWhileTheModUnloadsEnds()
    {
        using var code = new FakeCode();
        using LeagueCategoryService service = code.Service();
        using var host = new ClientHostRuntime(code.Bridge);
        host.Start();
        LoadedClientMod owner = Load(host, "league");
        var scoped = new ScopedGameServices.TrackedLeagueCategoryService(service, owner);
        bool unloaded = false;
        code.Fails = (_, redirect) =>
        {
            if (redirect && !unloaded)
            {
                unloaded = true;
                OnAnotherThread(() => host.Loader.UnloadModAsync("league").GetAwaiter().GetResult());
            }

            return false;
        };

        scoped.Override(LeagueCategoryUse.SentinelPanel, 51); // the whole unload runs between its check and its tracking
        Assert.True(unloaded);
        Assert.True(code.IsOriginal);
        Assert.Empty(owner.TrackedDisposables);
    }

    [Fact]
    public void EndedAndRefusedOverridesAreNotTracked()
    {
        using var code = new FakeCode();
        LeagueCategoryService service = code.Service();
        using var host = new ClientHostRuntime(code.Bridge);
        host.Start();
        LoadedClientMod owner = Load(host, "league");
        var scoped = new ScopedGameServices.TrackedLeagueCategoryService(service, owner);
        int before = owner.TrackedDisposables.Count;

        for (int i = 0; i < 100; i++)
        {
            IDisposable handle = scoped.Override(LeagueCategoryUse.LeagueContent, 59);
            Assert.Equal(before + 1, owner.TrackedDisposables.Count);
            handle.Dispose();
            handle.Dispose();
        }

        Assert.Equal(before, owner.TrackedDisposables.Count);
        service.Dispose();
        scoped.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.Equal(before, owner.TrackedDisposables.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => scoped.Override(LeagueCategoryUse.LeagueContent, 0));
    }

    [Fact]
    public async Task TheNewestOfTwoModsAppliesInAnyUnloadOrder()
    {
        using var code = new FakeCode();
        using LeagueCategoryService service = code.Service();
        using var host = new ClientHostRuntime(code.Bridge);
        host.Start();
        var first = new ScopedGameServices.TrackedLeagueCategoryService(service, Load(host, "first"));
        var second = new ScopedGameServices.TrackedLeagueCategoryService(service, Load(host, "second"));

        first.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.Empty(code.Warnings);
        second.Override(LeagueCategoryUse.LeagueContent, 42).Dispose();
        second.Override(LeagueCategoryUse.LeagueContent, 42);
        Assert.Equal(42, code.CategoryAt(FakeCode.QuestSite));
        first.Override(LeagueCategoryUse.LeagueContent, 59).Dispose(); // the other way round
        string warning = Assert.Single(code.Warnings); // once for the pair
        Assert.Contains("first", warning);
        Assert.Contains("second", warning);

        await host.Loader.UnloadModAsync("first");
        Assert.Equal(42, code.CategoryAt(FakeCode.QuestSite));
        await host.Loader.UnloadModAsync("second");
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void EveryPairOfModsWithDifferentCategoriesIsWarnedAboutOnce()
    {
        using var code = new FakeCode();
        using LeagueCategoryService service = code.Service();
        void Start(string mod, int category) => service.TryOverride(LeagueCategoryUse.SentinelPanel, category, mod);

        Start("a", 51);
        Start("b", 44);
        Start("c", 42);
        Start("d", 44); // agrees with b
        Start("a", 51);
        Start("c", 42);
        (string, string)[] pairs = [("a", "b"), ("a", "c"), ("b", "c"), ("a", "d"), ("c", "d")];
        Assert.Equal(pairs.Length, code.Warnings.Count);
        Assert.All(pairs, pair => Assert.Single(code.Warnings, warning =>
            (warning.StartsWith($"{pair.Item1} ", StringComparison.Ordinal) && warning.Contains($" while {pair.Item2} ")) ||
            (warning.StartsWith($"{pair.Item2} ", StringComparison.Ordinal) && warning.Contains($" while {pair.Item1} "))));

        // What counts is a mod's newest override: e moves from 40 to 42, which c has too.
        service.Dispose();
        code.Warnings.Clear();
        using LeagueCategoryService other = code.Service();
        other.TryOverride(LeagueCategoryUse.LeagueContent, 40, "e");
        other.TryOverride(LeagueCategoryUse.LeagueContent, 42, "e");
        other.TryOverride(LeagueCategoryUse.LeagueContent, 42, "c");
        Assert.Empty(code.Warnings);
    }

    [Fact]
    public void ConflictWarningsRunWithoutHoldingTheLock()
    {
        using var code = new FakeCode();
        LeagueCategoryService? service = null;
        int entered = 0;
        bool joined = false;
        Exception? threadError = null;
        service = code.Service((level, _, _) =>
        {
            if (level == "WARN" && Interlocked.Exchange(ref entered, 1) == 0)
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        using IDisposable? nested = service!.TryOverride(LeagueCategoryUse.LeagueContent, 59, "c");
                        Assert.NotNull(nested);
                    }
                    catch (Exception ex)
                    {
                        threadError = ex;
                    }
                });
                thread.Start();
                joined = thread.Join(TimeSpan.FromSeconds(5));
            }
        });
        using LeagueCategoryService _ = service;

        using IDisposable? first = service.TryOverride(LeagueCategoryUse.SentinelPanel, 51, "a");
        using IDisposable? second = service.TryOverride(LeagueCategoryUse.SentinelPanel, 44, "b");

        Assert.Equal(1, entered);
        Assert.True(joined);
        Assert.Null(threadError);
    }

    [Fact]
    public void ThrowingConflictWarningStillLogsRemainingWarningsAndReturnsUsableHandle()
    {
        using var code = new FakeCode();
        int thrown = 0;
        using LeagueCategoryService service = code.Service((level, _, _) =>
        {
            if (level == "WARN" && code.Warnings.Count >= 2 && Interlocked.Exchange(ref thrown, 1) == 0)
            {
                throw new InvalidOperationException("log sink failure");
            }
        });

        using IDisposable? first = service.TryOverride(LeagueCategoryUse.SentinelPanel, 51, "a");
        using IDisposable? second = service.TryOverride(LeagueCategoryUse.SentinelPanel, 44, "b");
        Assert.Single(code.Warnings);

        IDisposable? third = service.TryOverride(LeagueCategoryUse.SentinelPanel, 42, "c");

        Assert.NotNull(third);
        Assert.Equal(1, thrown);
        Assert.Equal(3, code.Warnings.Count);
        Assert.Equal(42, code.CategoryAt(FakeCode.PanelSite));

        third.Dispose();
        Assert.Equal(44, code.CategoryAt(FakeCode.PanelSite));
    }

    [Fact]
    public void ThrowingErrorLogStillDisablesServiceRestoresUsesAndCompletesDispose()
    {
        using var code = new FakeCode();
        int thrown = 0;
        using LeagueCategoryService service = code.Service((level, _, _) =>
        {
            if (level == "ERROR")
            {
                Interlocked.Increment(ref thrown);
                throw new InvalidOperationException("error log sink failure");
            }
        });

        using IDisposable? panel = service.TryOverride(LeagueCategoryUse.SentinelPanel, 51, "a");
        Assert.NotNull(panel);
        code.Fails = (address, redirect) => address == code.Address(FakeCode.PinSite) && redirect;

        using IDisposable? content = service.TryOverride(LeagueCategoryUse.LeagueContent, 59, "b");
        Assert.NotNull(content);
        Assert.False(service.IsAvailable);
        Assert.True(code.IsOriginal);
        Assert.Equal(1, thrown);

        code.Fails = (_, _) => true;
        service.Dispose();
        Assert.False(service.IsAvailable);
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void ThrowingErrorLogOnDisposeStillTriesEveryUseAndDoesNotThrow()
    {
        using var code = new FakeCode();
        int thrown = 0;
        using LeagueCategoryService service = code.Service((level, _, _) =>
        {
            if (level == "ERROR")
            {
                Interlocked.Increment(ref thrown);
                throw new InvalidOperationException("error log sink failure");
            }
        });

        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        service.Override(LeagueCategoryUse.LeagueContent, 59);

        code.Fails = (_, _) => true;
        service.Dispose();

        Assert.False(service.IsAvailable);
        Assert.Equal(2, thrown);
        Assert.Equal(2, code.Errors.Count);
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));
    }

    [Fact]
    public void DisposeTriesEveryUseAndDoesNotThrow()
    {
        using var code = new FakeCode();
        LeagueCategoryService service = code.Service();
        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        service.Override(LeagueCategoryUse.LeagueContent, 59);

        code.Fails = (_, _) => true;
        service.Dispose();

        Assert.False(service.IsAvailable);
        Assert.Equal(2, code.Errors.Count);
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite)); // still a valid value
        Assert.Equal(59, code.CategoryAt(FakeCode.QuestSite));
    }

    [Fact]
    public void AFailedUseTurnsTheOtherOffToo()
    {
        using var code = new FakeCode();
        using LeagueCategoryService service = code.Service();
        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        code.Fails = (address, redirect) => address == code.Address(FakeCode.PinSite) && redirect;

        service.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.True(code.IsOriginal);
        Assert.False(service.IsAvailable);
        int writes = code.Writes;
        service.Override(LeagueCategoryUse.SentinelPanel, 51).Dispose();
        Assert.Equal(writes, code.Writes);
    }

    [Fact]
    public void AFailedRollbackKeepsAValidValueAndIsTriedAgain()
    {
        using var code = new FakeCode();
        LeagueCategoryService service = code.Service();
        service.Override(LeagueCategoryUse.SentinelPanel, 51);
        // The league content cannot be redirected, and then the panel cannot be restored.
        code.Fails = (address, redirect) => address == code.Address(redirect ? FakeCode.PinSite : FakeCode.PanelSite);

        service.Override(LeagueCategoryUse.LeagueContent, 59);
        Assert.False(service.IsAvailable);
        Assert.Null(code.CategoryAt(FakeCode.QuestSite));
        Assert.Equal(51, code.CategoryAt(FakeCode.PanelSite));

        code.Fails = null;
        service.Dispose();
        Assert.True(code.IsOriginal);
    }

    [Fact]
    public void InstructionsNeedTheirPinnedBytes()
    {
        const string Symbol = "patch.league_category_map_pins";
        JsonAddressLibrary library = Library("3.29.3d.json");
        byte[] pinned = Convert.FromHexString("3991d0000000");

        LeagueCategoryService.Instruction code = LeagueCategoryService.ReadInstruction(library, Symbol, (_, _) => [.. pinned]);
        Assert.Equal(library.ResolveAddress(Symbol), code.Address);
        Assert.Equal(pinned, code.Original);
        Assert.Throws<InvalidOperationException>(() =>
            LeagueCategoryService.ReadInstruction(library, Symbol, (_, _) => Convert.FromHexString("3991d4000000")));
        Assert.Throws<InvalidOperationException>(() => LeagueCategoryService.ReadInstruction(library, Symbol, (_, _) => null));

        AddressEntry unpinned = library.Entries.First(e => e.IsVerified && e.ExpectedBytes is null);
        Assert.Throws<InvalidOperationException>(() => LeagueCategoryService.ReadInstruction(library, unpinned.Name, (_, _) => [.. pinned]));
    }

    [Theory]
    [InlineData("3.29.3c.json")]
    [InlineData("3.29.3c-328126.json")]
    public void UncheckedBuildsDoNotResolveTheSites(string file)
    {
        JsonAddressLibrary library = Library(file);
        Assert.All(LeagueCategoryService.Symbols.Values.SelectMany(names => names),
            name => Assert.False(library.TryResolveAddress(name, out _)));
    }

    private static LoadedClientMod Load(ClientHostRuntime host, string id) =>
        host.Loader.LoadInProcessMod(new ClientModManifest(id, id, "1.0.0"), new EmptyMod());

    private static JsonAddressLibrary Library(string file)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "NativeMods.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        return JsonAddressLibrary.LoadFromFile(Path.Combine(root.FullName, "data", "addresses", file));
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
        public List<string> Warnings { get; } = [];
        public int Writes { get; private set; }
        public Func<nint, bool, bool>? Fails { get; set; }
        public NmStatus Failure { get; init; } = NmStatus.ErrAllocFailed;
        public bool IsOriginal => Enumerable.Range(0, Original.Length).All(site => CategoryAt(site) is null);

        public nint Address(int site) => _cells + 0x1000 + site * 0x10;

        public LeagueCategoryService Service(Action<string, string, string>? onLog = null)
        {
            LeagueCategoryService.Instruction Code(int site) => new(Address(site), Convert.FromHexString(Original[site]));
            return new LeagueCategoryService(new Dictionary<LeagueCategoryUse, LeagueCategoryService.Instruction[]>
            {
                [LeagueCategoryUse.SentinelPanel] = [Code(PanelSite)],
                [LeagueCategoryUse.LeagueContent] = [Code(QuestSite), Code(PinSite)],
            }, _cells, Patch, (level, category, message) =>
            {
                if (level == "ERROR") Errors.Add(message);
                if (level == "WARN") Warnings.Add(message);
                onLog?.Invoke(level, category, message);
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

        // All or none, as INativeBridge.PatchCode.
        private void Patch(IReadOnlyList<CodePatch> patches)
        {
            foreach (CodePatch patch in patches)
            {
                Assert.Equal(patch.Expected, _code[patch.Address]);
                bool redirect = !Original.Contains(Convert.ToHexString(patch.Bytes).ToLowerInvariant());
                if (Fails?.Invoke(patch.Address, redirect) == true) throw new CodePatchException(Failure);
            }

            foreach (CodePatch patch in patches) _code[patch.Address] = patch.Bytes;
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
}
