using LocalExile.Client.Host;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Addresses;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class RealAddressLibraryIntegrationTests
{
    private const string Sha3293dBuild328228 = "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d";
    private const string Sha3293cBuild327984 = "cc8aa38345be2a837575215d2ce142ebecf7b007345843265b335ebb8ac5964c";
    private const string Sha3293cBuild328126 = "01a22facf36886b39bca74793c0d8c7295b1495f1625b4ebc7b23c2de32a70cf";

    [Fact]
    public void Real3293dJson_LoadsAll122SymbolsOffsetsAndConstants()
    {
        string addressesDir = FindAddressesDirectory();
        nint rebasedBase = unchecked((nint)0x7FF6_4000_0000L);
        JsonAddressLibrary lib = JsonAddressLibrary.LoadFromFile(Path.Combine(addressesDir, "3.29.3d.json"), runtimeImageBase: rebasedBase);

        Assert.Equal(ClientBuildId.Build3293d, lib.Build);
        Assert.Equal("3.29.3d", lib.BuildVersion);
        Assert.True(lib.Entries.Count >= 122, $"Expected at least 122 symbols in 3.29.3d.json, found {lib.Entries.Count}.");
        Assert.True(lib.Offsets.Count >= 37, $"Expected at least 37 offsets in 3.29.3d.json, found {lib.Offsets.Count}.");
        Assert.True(lib.Constants.Count >= 18, $"Expected at least 18 constants in 3.29.3d.json, found {lib.Constants.Count}.");
        Assert.True(lib.MatchesExecutableSha256(Sha3293dBuild328228));

        // Every symbol on 3.29.3d is verified and resolves cleanly with ASLR rebase.
        foreach (AddressEntry entry in lib.Entries)
        {
            Assert.True(entry.IsVerified, $"Expected 3.29.3d symbol '{entry.Name}' to be verified (status={entry.Status}).");
            Assert.True(lib.TryResolveRva(entry.Name, out ulong rva));
            Assert.Equal(entry.Rva!.Value, rva);
            Assert.Equal(unchecked((nint)((ulong)rebasedBase + rva)), lib.ResolveAddress(entry.Name));
        }

        // Spot-check key ground-truth RVAs, offsets & constants.
        Assert.True(lib.TryResolveRva("frame.state_stack_pass_a_hook", out ulong frameRva));
        Assert.Equal(0x1528FBFul, frameRva);
        Assert.True(lib.TryResolveRva("rulesets.creator_table", out ulong rulesetTableRva));
        Assert.Equal(0x475DC70ul, rulesetTableRva);
        Assert.True(lib.TryResolveRva("files.hash_to_wstring_view", out ulong hashToWstringRva));
        Assert.Equal(0x0E40AF0ul, hashToWstringRva);
        Assert.True(lib.TryGetOffset("ui.textbox.content", out StructOffsetEntry? tbOff));
        Assert.Equal(0x338ul, tbOff!.Offset);
        Assert.True(lib.TryGetOffset("ui.checkbox.checked", out StructOffsetEntry? cbOff));
        Assert.Equal(0x4E2ul, cbOff!.Offset);
        Assert.True(lib.TryGetOffset("ui.control.width", out StructOffsetEntry? widthOff));
        Assert.Equal(0x268ul, widthOff!.Offset);
        Assert.True(lib.TryGetOffset("ui.control.height", out StructOffsetEntry? heightOff));
        Assert.Equal(0x26Cul, heightOff!.Offset);
        Assert.Equal("0x2c9", lib.Constants["rulesetS2cOpcode"]);
        Assert.Equal("0x2ca", lib.Constants["rulesetC2sOpcode"]);
        Assert.Equal("65535", lib.Constants["rulesetMaxPayload"]);
        Assert.Equal("724", lib.Constants["gealClientBuiltinCount"]);
        Assert.Equal("0x2fc", lib.Constants["reservedOpcodeMin"]);
    }

    [Fact]
    public void Real3293cJson_RejectsUnverifiedSymbolsForBoth3293cBuilds()
    {
        string addressesDir = FindAddressesDirectory();
        JsonAddressLibrary lib3d = JsonAddressLibrary.LoadFromFile(Path.Combine(addressesDir, "3.29.3d.json"));
        JsonAddressLibrary lib327984 = JsonAddressLibrary.LoadFromFile(Path.Combine(addressesDir, "3.29.3c.json"));
        JsonAddressLibrary lib328126 = JsonAddressLibrary.LoadFromFile(Path.Combine(addressesDir, "3.29.3c-328126.json"));

        foreach ((JsonAddressLibrary lib, string expectedSha, string otherSha) in new[]
        {
            (lib327984, Sha3293cBuild327984, Sha3293cBuild328126),
            (lib328126, Sha3293cBuild328126, Sha3293cBuild327984),
        })
        {
            Assert.Equal(ClientBuildId.Build3293c, lib.Build);
            Assert.Equal("3.29.3c", lib.BuildVersion);
            Assert.Equal(lib3d.Entries.Count, lib.Entries.Count);
            Assert.Equal(lib3d.Offsets.Count, lib.Offsets.Count);
            Assert.Equal(lib3d.Constants.Count, lib.Constants.Count);
            Assert.Single(lib.KnownBuilds);
            Assert.True(lib.MatchesExecutableSha256(expectedSha));
            Assert.False(lib.MatchesExecutableSha256(otherSha));

            Assert.Equal(570, lib.Entries.Count);
            AddressEntry[] unverified = lib.Entries.Where(static e => !e.IsVerified).ToArray();
            Assert.Equal(38, unverified.Length);
            Assert.Equal(25, unverified.Count(e => e.Kind == "code"));
            Assert.All(unverified, e =>
            {
                Assert.False(lib.TryResolveRva(e.Name, out _));
                if (e.Kind == "code")
                {
                    Assert.True(e.Name.StartsWith("skills.action_", StringComparison.Ordinal) || e.Name.StartsWith("patch.league_category_", StringComparison.Ordinal), e.Name);
                    Assert.Equal("unverified", e.Status);
                    return;
                }
                Assert.Equal("unverified_3_29_3c", e.Status);
                Assert.Null(e.Rva);
                Assert.True(e.Kind is "vtable" or "data", $"Unexpected unverified non-vtable/data symbol '{e.Name}' ({e.Kind}).");
            });

            foreach (AddressEntry entry in lib.Entries.Where(static e => e.IsVerified))
            {
                Assert.True(lib.TryResolveRva(entry.Name, out ulong rva));
                Assert.True(rva > 0);
            }
            Assert.Equal(532, lib.Entries.Count(static e => e.IsVerified));
        }

        Assert.True(lib327984.TryResolveRva("rulesets.creator_table", out ulong rt79));
        Assert.True(lib328126.TryResolveRva("rulesets.creator_table", out ulong rt81));
        Assert.Equal(0x475dc70ul, rt79);
        Assert.Equal(0x475dc80ul, rt81);
        Assert.Equal(24, lib327984.Entries.Count(e => e.Rva.HasValue && lib328126.TryResolveRva(e.Name, out ulong r) && r != e.Rva.Value));
    }

    [Fact]
    public void SimulatedNativeBridge_DefaultSymbols_Match3293dAnd3293cJsonExactlyWithZeroLegacyDrift()
    {
        string addressesDir = FindAddressesDirectory();
        JsonAddressLibrary lib3d = JsonAddressLibrary.LoadFromFile(Path.Combine(addressesDir, "3.29.3d.json"));
        JsonAddressLibrary lib3c = JsonAddressLibrary.LoadFromFile(Path.Combine(addressesDir, "3.29.3c.json"));

        using var sim3d = new SimulatedNativeBridge(ClientBuildId.Build3293d);
        using var sim3c = new SimulatedNativeBridge(ClientBuildId.Build3293c);

        string[] legacyDriftedNames =
        [
            "ui.control_set_visible",
            "ui.control_find_child",
            "files.asset_invalidator",
            "rulesets.s2c_filter",
            "rulesets.c2s_writer",
            "geal.builtin_table",
            "allocator.wstring_assign",
            "network.chat_listener",
            "network.handler_group_register",
            "stats.set_value",
            "stats.get_value",
        ];

        IReadOnlyCollection<string> simNames = sim3d.GetRegisteredSymbolNames();
        foreach (string legacy in legacyDriftedNames)
        {
            Assert.DoesNotContain(legacy, simNames, StringComparer.OrdinalIgnoreCase);
        }

        foreach (AddressEntry simEntry in sim3d.EnumerateSymbols())
        {
            Assert.True(lib3d.TryGetEntry(simEntry.Name, out AddressEntry? jsonEntry), $"Simulated symbol '{simEntry.Name}' missing from 3.29.3d.json");
            Assert.Equal(jsonEntry!.Category, simEntry.Category);
            Assert.Equal(jsonEntry.Kind, simEntry.Kind);
            Assert.Equal(jsonEntry.Rva, simEntry.Rva);
        }

        foreach (AddressEntry simEntry in sim3c.EnumerateSymbols())
        {
            Assert.True(lib3c.TryGetEntry(simEntry.Name, out AddressEntry? jsonEntry), $"Simulated symbol '{simEntry.Name}' missing from 3.29.3c.json");
            Assert.Equal(jsonEntry!.IsVerified, simEntry.IsVerified);
            Assert.Equal(jsonEntry.Rva, simEntry.Rva);
        }
    }

    [Fact]
    public void RealAddressesDirectory_TryLoadForExecutableSha256_MatchesAll3OfficialBuilds()
    {
        string addressesDir = FindAddressesDirectory();

        JsonAddressLibrary? lib3d = JsonAddressLibrary.TryLoadForExecutableSha256(addressesDir, Sha3293dBuild328228);
        JsonAddressLibrary? lib3cOrig = JsonAddressLibrary.TryLoadForExecutableSha256(addressesDir, Sha3293cBuild327984);
        JsonAddressLibrary? lib3cHotfix = JsonAddressLibrary.TryLoadForExecutableSha256(addressesDir, Sha3293cBuild328126);
        JsonAddressLibrary? unknown = JsonAddressLibrary.TryLoadForExecutableSha256(addressesDir, "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff");

        Assert.NotNull(lib3d);
        Assert.Equal(ClientBuildId.Build3293d, lib3d!.Build);

        Assert.NotNull(lib3cOrig);
        Assert.Equal(ClientBuildId.Build3293c, lib3cOrig!.Build);
        Assert.True(lib3cOrig.TryResolveRva("items.vtable_stack", out ulong stack79));
        Assert.Equal(0x363f6e8ul, stack79);

        Assert.NotNull(lib3cHotfix);
        Assert.Equal(ClientBuildId.Build3293c, lib3cHotfix!.Build);
        Assert.True(lib3cHotfix.TryResolveRva("items.vtable_stack", out ulong stack81));
        Assert.Equal(0x363f6b8ul, stack81);

        Assert.Null(unknown);
    }

    [Fact]
    public void ResolveAddressLibraryFilePath_DoesNotFallBackTo3293dFor3293c()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lece-addr-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string file3d = Path.Combine(tempDir, "3.29.3d.json");
            File.WriteAllText(file3d, "{}");

            Assert.Equal(file3d, NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3d"));
            Assert.Equal(file3d, NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "synthetic"));
            Assert.Null(NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3c"));
            Assert.Null(NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3c", NmBuildId.Build3293c328126));
            Assert.Null(NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "unknown"));

            string file3c = Path.Combine(tempDir, "3.29.3c.json");
            File.WriteAllText(file3c, "{}");
            Assert.Equal(file3c, NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3c"));
            Assert.Equal(file3c, NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3c", NmBuildId.Build3293c327984));
            // Never cross-load build 327984's 3.29.3c.json when shim identified build 328126.
            Assert.Null(NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3c", NmBuildId.Build3293c328126));

            string file3cHotfix = Path.Combine(tempDir, "3.29.3c-328126.json");
            File.WriteAllText(file3cHotfix, "{}");
            Assert.Equal(file3cHotfix, NativeEntryPoint.ResolveAddressLibraryFilePath(tempDir, "3.29.3c", NmBuildId.Build3293c328126));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(NmBuildId.Build3293c327984, "3.29.3c", Sha3293cBuild327984, 327984)]
    [InlineData(NmBuildId.Build3293c328126, "3.29.3c", Sha3293cBuild328126, 328126)]
    [InlineData(NmBuildId.Build3293d328228, "3.29.3d", Sha3293dBuild328228, 328228)]
    public void HostLoadsTheExactBuildForStockAndPatchedExecutables(NmBuildId id, string version, string sha, int number)
    {
        string directory = FindAddressesDirectory();
        foreach (string executableSha in new[] { sha, new string('f', 64) })
        {
            var loaded = NativeEntryPoint.LoadAddressLibraryFromDirectory(directory, version, id, 0, executableSha);
            Assert.NotNull(loaded);
            Assert.Equal(number, Assert.Single(loaded.KnownBuilds).BuildNumber);
            if (id == NmBuildId.Build3293d328228)
            {
                Assert.All(loaded.Entries, entry => Assert.True(entry.IsVerified));
            }
            else
            {
                // 3.29.3c verifies 532/570 symbols; 25 candidate code sites (14 action, 11 league category) + 13 unresolved data/vtable entries remain unverified.
                Assert.Equal(532, loaded.Entries.Count(static e => e.IsVerified));
                Assert.All(loaded.Entries.Where(static e => !e.IsVerified && e.Kind != "code"), static e =>
                {
                    Assert.Equal("unverified_3_29_3c", e.Status);
                    Assert.Null(e.Rva);
                    Assert.True(e.Kind is "vtable" or "data");
                });
            }
        }
    }

    [Fact]
    public void HostRejectsAmbiguousOrWrongHotfixTablesAndHonorsCustomExactHashes()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("lece-hotfix-catalog-");
        try
        {
            var release = new { buildNumber = 327984, executableSha256 = Sha3293cBuild327984 };
            var hotfix = new { buildNumber = 328126, executableSha256 = Sha3293cBuild328126 };
            void Write(string name, object[] builds) =>
                File.WriteAllText(Path.Combine(directory.FullName, name), System.Text.Json.JsonSerializer.Serialize(new { gameVersion = "3.29.3c", builds }));
            JsonAddressLibrary? Load(string sha) => NativeEntryPoint.LoadAddressLibraryFromDirectory(
                directory.FullName, "3.29.3c", NmBuildId.Build3293c328126, 0, sha);

            Write("3.29.3c.json", [release, hotfix]); // Legacy combined file claims both stock hashes.
            Write("3.29.3c-328126.json", [release]); // Wrong table under the expected filename.
            Assert.Null(Load(Sha3293cBuild328126));
            Assert.Null(Load(new string('f', 64)));

            string patchedSha = new('f', 64);
            Write("custom.json", [new { buildNumber = 328126, executableSha256 = patchedSha }]);
            Write("3.29.3c-328126.json", [hotfix]);
            var custom = Load(patchedSha);
            Assert.NotNull(custom);
            Assert.Equal(patchedSha, Assert.Single(custom.KnownBuilds).ExecutableSha256);

            File.WriteAllText(Path.Combine(directory.FullName, "3.29.3c-328126.json"), """{"builds":[42]}""");
            var warnings = new List<string>();
            Assert.Null(NativeEntryPoint.LoadAddressLibraryFromDirectory(directory.FullName, "3.29.3c",
                NmBuildId.Build3293c328126, 0, null, (_, _, message) => warnings.Add(message)));
            Assert.Contains("3.29.3c-328126.json", Assert.Single(warnings), StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string FindAddressesDirectory()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "data", "addresses");
            if (File.Exists(Path.Combine(candidate, "3.29.3d.json")))
            {
                return candidate;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate data/addresses/3.29.3d.json.");
    }
}
