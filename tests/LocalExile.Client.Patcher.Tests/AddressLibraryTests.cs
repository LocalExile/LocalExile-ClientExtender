using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.Patcher;
using Xunit;

namespace LocalExile.Client.Patcher.Tests;

public sealed class AddressLibraryTests
{
    [Fact]
    public void AddressLibrary_Loads3293dAnd3293c_WithExactVerifiedGroundTruth()
    {
        string? dir = AddressLibraryCatalog.LocateDefaultDirectory();
        Assert.NotNull(dir);
        var catalog = AddressLibraryCatalog.LoadFromDirectory(dir!);

        var doc3d = catalog.GetByGameVersion("3.29.3d");
        var doc3c = catalog.GetByGameVersion("3.29.3c");
        var doc3cHotfix = catalog.GetByBuildNumber(328126);
        Assert.NotNull(doc3d);
        Assert.NotNull(doc3c);
        Assert.NotNull(doc3cHotfix);
        Assert.Equal(3, catalog.Documents.Count);
        Assert.Same(doc3c, catalog.GetByBuildNumber(327984));
        Assert.Equal("3.29.3c", doc3cHotfix!.GameVersion);

        // Verified SHA-256 build hashes, PE TimeDateStamps, and app_global_ref target RVAs
        Assert.Single(doc3d!.Builds);
        Assert.Equal("e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d", doc3d.Builds[0].ExecutableSha256);
        Assert.Equal(328228, doc3d.Builds[0].BuildNumber);
        Assert.Equal(0x6af26d5eu, doc3d.Builds[0].PeTimeDateStampValue);
        Assert.Equal(0x45d6fe8UL, doc3d.Builds[0].AppGlobalRvaValue);

        Assert.Single(doc3c!.Builds);
        Assert.Equal(327984, doc3c.Builds[0].BuildNumber);
        Assert.Equal("cc8aa38345be2a837575215d2ce142ebecf7b007345843265b335ebb8ac5964c", doc3c.Builds[0].ExecutableSha256);
        Assert.Equal(0x6aed1652u, doc3c.Builds[0].PeTimeDateStampValue);
        Assert.Equal(0x45d6fd8UL, doc3c.Builds[0].AppGlobalRvaValue);

        Assert.Single(doc3cHotfix.Builds);
        Assert.Equal(328126, doc3cHotfix.Builds[0].BuildNumber);
        Assert.Equal("01a22facf36886b39bca74793c0d8c7295b1495f1625b4ebc7b23c2de32a70cf", doc3cHotfix.Builds[0].ExecutableSha256);
        Assert.Equal(0x6af1219eu, doc3cHotfix.Builds[0].PeTimeDateStampValue);
        Assert.Equal(0x45d6fd8UL, doc3cHotfix.Builds[0].AppGlobalRvaValue);

        // All required categories must be covered
        string[] requiredCategories =
        [
            "frame", "ui", "files", "geal", "rulesets", "network",
            "allocator", "runtime", "audio", "stats", "world",
        ];
        foreach (string cat in requiredCategories)
            Assert.Contains(doc3d.Symbols, s => s.Category == cat);

        // Key verified RVAs and expected bytes
        var emitter = doc3d.Symbols.Single(s => s.Name == "skills.action_proj_emit_primary");
        Assert.Equal(0x1ba7c30UL, emitter.RvaValue);
        Assert.Equal("4055574156488dac", emitter.ExpectedBytes);
        var frameHook = doc3d.Symbols.Single(s => s.Name == "frame.state_stack_pass_a_hook");
        Assert.Equal(0x1528fbfUL, frameHook.RvaValue);
        Assert.Equal("488b5d284883eb10", frameHook.ExpectedBytes);
        Assert.Equal("live_verified", frameHook.Status);

        var appGlobalRef = doc3d.Symbols.Single(s => s.Name == "network.app_global_ref");
        Assert.Equal(0x00f3b30UL, appGlobalRef.RvaValue);
        Assert.Equal("488b05????????488907488b05", appGlobalRef.ExpectedBytes);

        // Rulesets ground truth (10-verification.md §3)
        Assert.Equal("0x2c9", doc3d.Constants.RulesetS2cOpcode);
        Assert.Equal("0x2ca", doc3d.Constants.RulesetC2sOpcode);
        Assert.Equal(65535, doc3d.Constants.RulesetMaxPayload);
        Assert.Equal(175, doc3d.Constants.RulesetSlotCount);
        Assert.Equal(68, doc3d.Constants.RulesetFilledSlotCount);
        Assert.Equal(9, doc3d.Constants.RulesetVtableSlotCount);
        Assert.Equal(724, doc3d.Constants.GealClientBuiltinCount);
        Assert.Equal(1000, doc3d.Constants.GealWhileIterationCap);

        // 3.29.3d has 570/570 verified symbols; 3.29.3c builds have 532/570 verified + 25 candidate code sites (14 action, 11 league category) and 13 unresolved data/vtable entries,
        // with consistent VA = ImageBase + RVA and ASLR-safe vtables (null ExpectedBytes).
        foreach (var doc in new[] { doc3d, doc3c, doc3cHotfix })
        {
            Assert.Equal(doc3d.Symbols.Count, doc.Symbols.Count);
            bool is3293d = doc.GameVersion == "3.29.3d";
            int unverifiedCount = 0;
            foreach (var s in doc.Symbols)
            {
                if (s.Kind is "vtable" or "data" or "import_slot")
                    Assert.Null(s.ExpectedBytes);

                if (is3293d || s.IsVerified)
                {
                    Assert.True(s.IsVerified, $"Expected verified symbol '{s.Name}' in build {doc.Builds[0].BuildNumber}.");
                    Assert.NotNull(s.RvaValue);
                    Assert.NotNull(s.VaValue);
                    Assert.Equal(doc.ImageBaseValue + s.RvaValue!.Value, s.VaValue!.Value);
                }
                else
                {
                    unverifiedCount++;
                    if (s.Kind == "code")
                    {
                        Assert.True(s.Name.StartsWith("skills.action_", StringComparison.Ordinal) || s.Name.StartsWith("patch.league_category_", StringComparison.Ordinal), s.Name);
                        Assert.Equal("unverified", s.Status);
                        continue;
                    }
                    Assert.Equal("unverified_3_29_3c", s.Status);
                    Assert.Null(s.RvaValue);
                    Assert.Null(s.VaValue);
                    Assert.True(s.Kind is "vtable" or "data", $"Unexpected unverified code symbol '{s.Name}' in build {doc.Builds[0].BuildNumber}.");
                }
            }

            Assert.Equal(is3293d ? 0 : 38, unverifiedCount);
        }

        // Exact per-build shifted data/vtable RVAs (including 24 entries that differ between 327984 and 328126).
        Assert.Equal(0x2feaeb0UL, doc3d.Symbols.Single(s => s.Name == "network.hnc_mask").RvaValue);
        Assert.Equal(0x2feaed0UL, doc3c.Symbols.Single(s => s.Name == "network.hnc_mask").RvaValue);
        Assert.Equal(0x2feaed0UL, doc3cHotfix.Symbols.Single(s => s.Name == "network.hnc_mask").RvaValue);
        Assert.Equal(0x475dc70UL, doc3d.Symbols.Single(s => s.Name == "rulesets.creator_table").RvaValue);
        Assert.Equal(0x475dc70UL, doc3c.Symbols.Single(s => s.Name == "rulesets.creator_table").RvaValue);
        Assert.Equal(0x475dc80UL, doc3cHotfix.Symbols.Single(s => s.Name == "rulesets.creator_table").RvaValue);
        Assert.Equal(0x363f638UL, doc3d.Symbols.Single(s => s.Name == "items.vtable_stack").RvaValue);
        Assert.Equal(0x363f6e8UL, doc3c.Symbols.Single(s => s.Name == "items.vtable_stack").RvaValue);
        Assert.Equal(0x363f6b8UL, doc3cHotfix.Symbols.Single(s => s.Name == "items.vtable_stack").RvaValue);
        Assert.Equal(0x475e990UL, doc3c.Symbols.Single(s => s.Name == "ui.control_factory_map_global").RvaValue);
        Assert.Equal(0x475e9a0UL, doc3cHotfix.Symbols.Single(s => s.Name == "ui.control_factory_map_global").RvaValue);
        Assert.Equal(0x317d300UL, doc3c.Symbols.Single(s => s.Name == "ui.vtable_input_binding_row").RvaValue);
        Assert.Equal(0x32210e8UL, doc3c.Symbols.Single(s => s.Name == "world.vtable_camera_follow").RvaValue);
        Assert.Equal(24, doc3c.Symbols.Zip(doc3cHotfix.Symbols).Count(p => p.First.RvaValue != p.Second.RvaValue));
    }

    [Theory]
    [InlineData(0x6aed1652u, 0x45d6fd8UL, "3.29.3c", 327984)] // patched 3.29.3c release (327984)
    [InlineData(0x6af1219eu, 0x45d6fd8UL, "3.29.3c", 328126)] // patched 3.29.3c hotfix (328126)
    [InlineData(0x6af26d5eu, 0x45d6fe8UL, "3.29.3d", 328228)] // patched 3.29.3d release (328228)
    [InlineData(0x6af26d5eu, 0x45d6fd8UL, null, null)]        // conflicting timestamp vs app_global_rva
    [InlineData(0x6aed1652u, 0x45d6fe8UL, null, null)]        // conflicting timestamp vs app_global_rva
    [InlineData(0x6b000000u, 0x45d6fe8UL, null, null)]        // unknown future build timestamp
    [InlineData(0u,          0x45d6fe8UL, null, null)]        // zeroed timestamp
    public void MatchByVerifiedCodeSignatures_DistinguishesPatched3293cAnd3293d(
        uint timeDateStamp,
        ulong appGlobalTargetRva,
        string? expectedVersion,
        int? expectedBuildNumber)
    {
        string? dir = AddressLibraryCatalog.LocateDefaultDirectory();
        Assert.NotNull(dir);
        var catalog = AddressLibraryCatalog.LoadFromDirectory(dir!);
        var doc3d = catalog.GetByGameVersion("3.29.3d")!;

        byte[] peBytes = BuildSparseAnchorPe(doc3d, timeDateStamp, appGlobalTargetRva);
        var image = Pe32PlusImage.Parse(peBytes);
        Assert.Equal(timeDateStamp, image.TimeDateStamp);

        var matched = catalog.MatchByVerifiedCodeSignatures(image);
        Assert.Equal(expectedVersion, matched?.GameVersion);
        Assert.Equal(expectedBuildNumber, matched?.Builds.Single().BuildNumber);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("0x6af26d5e", null)]
    [InlineData(null, "0x45d6fe8")]
    public void LegacyBuildRecords_OnlyMatchByExactHash(string? timestamp, string? appGlobalRva)
    {
        var catalog = AddressLibraryCatalog.LoadFromDirectory(AddressLibraryCatalog.LocateDefaultDirectory()!);
        var doc = catalog.GetByGameVersion("3.29.3d")!;
        string stockSha = Assert.Single(doc.Builds).ExecutableSha256;
        doc.Builds[0] = new ClientBuildRecord
        {
            ExecutableSha256 = stockSha,
            PeTimeDateStamp = timestamp,
            AppGlobalRva = appGlobalRva,
        };

        var image = Pe32PlusImage.Parse(BuildSparseAnchorPe(doc, 0x6af26d5eu, 0x45d6fe8UL));
        Assert.Null(catalog.MatchByVerifiedCodeSignatures(image));
        Assert.Same(doc, catalog.MatchExecutableSha256(stockSha)?.Document);
    }

    [Theory]
    [InlineData("frame.state_stack_pass_a")]
    [InlineData("frame.state_stack_pass_a_hook")]
    [InlineData("network.app_global_ref")]
    public void SignatureMatch_RequiresEachCoreAnchor(string missingAnchor)
    {
        var catalog = AddressLibraryCatalog.LoadFromDirectory(AddressLibraryCatalog.LocateDefaultDirectory()!);
        var doc = catalog.GetByGameVersion("3.29.3d")!;
        var image = Pe32PlusImage.Parse(BuildSparseAnchorPe(doc, 0x6af26d5eu, 0x45d6fe8UL));
        Assert.Equal(1, doc.Symbols.RemoveAll(s => s.Name == missingAnchor));

        Assert.Null(catalog.MatchByVerifiedCodeSignatures(image));
    }

    private static byte[] BuildSparseAnchorPe(AddressLibraryDocument doc3d, uint timeDateStamp, ulong appGlobalTargetRva)
    {
        string[] anchorNames =
        [
            "frame.state_stack_pass_a",
            "frame.state_stack_pass_a_hook",
            "network.app_global_ref",
            "ui.control_load",
            "files.text_stream_open",
            "allocator.alloc",
            "runtime.wstring_assign",
        ];

        // Group anchors by 4 KiB page so all shared code signatures fit in a compact sparse PE32+.
        var pages = new SortedDictionary<uint, List<(uint OffsetInPage, byte[] Bytes)>>();
        foreach (string name in anchorNames)
        {
            var sym = doc3d.Symbols.Single(s => s.Name == name);
            uint rva = (uint)sym.RvaValue!.Value;
            uint pageRva = rva & ~0xFFFu;
            byte[] data = ParseConcreteBytes(sym.ExpectedBytes!);
            if (name == "network.app_global_ref")
            {
                int disp = checked((int)((long)appGlobalTargetRva - (long)(rva + 7UL)));
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(3, 4), disp);
            }
            if (!pages.TryGetValue(pageRva, out var list))
                pages[pageRva] = list = [];
            list.Add((rva - pageRva, data));
        }

        const int peOffset = 0x80;
        const int optSize = 0xF0;
        const int sizeOfHeaders = 0x400;
        const int rawPageSize = 0x1000;
        byte[] img = new byte[sizeOfHeaders + pages.Count * rawPageSize];

        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(0, 2), Pe32PlusImage.DosMagic);
        BinaryPrimitives.WriteInt32LittleEndian(img.AsSpan(0x3C, 4), peOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(peOffset, 4), Pe32PlusImage.PeSignature);

        int fileHdr = peOffset + 4;
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(fileHdr + 0, 2), Pe32PlusImage.MachineAmd64);
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(fileHdr + 2, 2), (ushort)pages.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(fileHdr + 4, 4), timeDateStamp);
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(fileHdr + 16, 2), optSize);

        int opt = peOffset + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(opt + 0, 2), Pe32PlusImage.Pe32PlusMagic);
        BinaryPrimitives.WriteUInt64LittleEndian(img.AsSpan(opt + 24, 8), 0x140000000UL);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(opt + 32, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(opt + 36, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(opt + 56, 4), pages.Keys.Max() + 0x1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(opt + 60, 4), sizeOfHeaders);
        BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(opt + 108, 4), 16);

        int secTable = opt + optSize;
        int idx = 0;
        foreach (var (pageRva, entries) in pages)
        {
            int rawOff = sizeOfHeaders + idx * rawPageSize;
            int sh = secTable + idx * Pe32PlusImage.SectionHeaderSize;
            Encoding.ASCII.GetBytes($".p{idx}").CopyTo(img, sh);
            BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(sh + 8, 4), rawPageSize);
            BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(sh + 12, 4), pageRva);
            BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(sh + 16, 4), rawPageSize);
            BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(sh + 20, 4), (uint)rawOff);
            BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(sh + 36, 4), 0x60000020);
            foreach (var (offInPage, bytes) in entries)
                bytes.CopyTo(img, rawOff + (int)offInPage);
            idx++;
        }

        return img;
    }

    private static byte[] ParseConcreteBytes(string hexPattern)
    {
        byte[] result = new byte[hexPattern.Length / 2];
        for (int i = 0; i < result.Length; i++)
        {
            string pair = hexPattern.Substring(i * 2, 2);
            result[i] = pair == "??" ? (byte)0 : Convert.ToByte(pair, 16);
        }
        return result;
    }
}
