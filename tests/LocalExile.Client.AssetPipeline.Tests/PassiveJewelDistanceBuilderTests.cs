using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class PassiveJewelDistanceBuilderTests
{
    [Fact]
    public void Parse_RejectsRepeatedSpansOverTheDecodedBudget()
    {
        byte[] bytes = new byte[6 + 256 * 6 + 256 * 8];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, 256);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 256);
        for (int i = 0; i < 256; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10 + 6 * i), 256);
        }
        var error = Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Parse(bytes));
        Assert.Contains("Decoded", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rebuild_StopsAtTheCumulativeEntryLimit()
    {
        var schema = Dat64SchemaRegistry.LoadDefault329();
        var skills = schema.GetRequiredTable("PassiveSkills");
        var slots = schema.GetRequiredTable("PassiveJewelSlots");
        Assert.True(skills.TryResolveColumn("PassiveSkillGraphId", out var gid));
        Assert.True(slots.TryResolveColumn("Slot", out var slot));
        var ids = Enumerable.Range(1, 256).Select(static i => (uint)i).ToArray();
        var positions = ids.ToDictionary(static id => id, static _ => (0d, 0d));
        var error = Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Rebuild(
            new byte[6], positions, ids, new HashSet<uint>(), null,
            BuildTable(skills.RowStride, 256, (i, row) =>
                BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(gid!.Offset), (ushort)ids[i])), skills,
            BuildTable(slots.RowStride, 0, static (_, _) => { }),
            BuildTable(slots.RowStride, 256, (i, row) =>
                BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(slot!.Offset), (ulong)i)), slots));
        Assert.Contains("Generated", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseAndSerialize_RoundTripsValidDocument()
    {
        var original = new PassiveJewelDistanceDocument(
            SocketListCount: 2,
            MavenListCount: 1,
            Lists:
            [
                new PassiveJewelDistanceList(100, [new(0f, 100), new(120.5f, 101)]),
                new PassiveJewelDistanceList(200, [new(0f, 200)]),
                new PassiveJewelDistanceList(900, [new(50f, 100), new(75f, 101)]),
            ]);

        byte[] bytes = PassiveJewelDistanceBuilder.Serialize(original);
        Assert.Equal(6 + 6 * 3 + 8 * 5, bytes.Length);

        PassiveJewelDistanceDocument parsed = PassiveJewelDistanceBuilder.Parse(bytes);
        Assert.Equal(original.SocketListCount, parsed.SocketListCount);
        Assert.Equal(original.MavenListCount, parsed.MavenListCount);
        Assert.Equal(3, parsed.Lists.Count);
        Assert.Equal((ushort)100, parsed.Lists[0].SocketGraphId);
        Assert.Equal(2, parsed.Lists[0].Entries.Count);
        Assert.Equal(120.5f, parsed.Lists[0].Entries[1].Distance);
        Assert.Equal((ushort)101, parsed.Lists[0].Entries[1].PassiveSkillGraphId);
        Assert.Equal((ushort)900, parsed.Lists[2].SocketGraphId);
    }

    [Fact]
    public void Parse_RejectsTruncatedAndOutOfBoundsBuffers()
    {
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Parse([1, 2, 3]));

        // Header claims 1 socket list, 0 maven lists, 1 entry -> expects 6 + 6 + 8 = 20 bytes, pass 19.
        byte[] badLen = new byte[19];
        BinaryPrimitives.WriteUInt16LittleEndian(badLen.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(badLen.AsSpan(4, 2), 1);
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Parse(badLen));

        // Header claims 1 entry, but list 0 requests start=0, count=2.
        byte[] badRange = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(6, 2), 42);
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(badRange.AsSpan(10, 2), 2);
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Parse(badRange));
    }

    [Fact]
    public void ComputeAscendancySocketMainTreePosition_HandlesStandardAndScionOrigins()
    {
        // Scion at origin: panelWidth=1530, dist = 765 + 270 = 1035 along (0, +1).
        var scion = PassiveJewelDistanceBuilder.ComputeAscendancySocketMainTreePosition(
            classStartPos: (0.0, 0.0),
            ascendancyStartPos: (500.0, 500.0),
            socketPsgPos: (530.0, 480.0));
        Assert.Equal(30.0, scion.X, precision: 6);
        Assert.Equal(1035.0 - 20.0, scion.Y, precision: 6);

        // Non-Scion at (2000, 0): dir=(-1, 0), panelWidth=1300, dist = 650 + 270 = 920 -> panel center at (1080, 0).
        var witch = PassiveJewelDistanceBuilder.ComputeAscendancySocketMainTreePosition(
            classStartPos: (2000.0, 0.0),
            ascendancyStartPos: (-1000.0, 200.0),
            socketPsgPos: (-950.0, 240.0));
        Assert.Equal(1080.0 + 50.0, witch.X, precision: 6);
        Assert.Equal(40.0, witch.Y, precision: 6);
    }

    [Fact]
    public void Rebuild_InsertsNewSocketListsAfterStockSlotsAndBeforeExtrasAndMavenLists()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema psSchema = schema.GetRequiredTable("PassiveSkills");
        Dat64TableSchema slotSchema = schema.GetRequiredTable("PassiveJewelSlots");

        int gidOff = psSchema.TryResolveColumn("PassiveSkillGraphId", out var gidCol) ? gidCol!.Offset : throw new InvalidOperationException();
        int ascOff = psSchema.TryResolveColumn("AscendancyKey", out var ascCol) ? ascCol!.Offset : throw new InvalidOperationException();
        int descOff = psSchema.TryResolveColumn("DescendancyKey", out var descCol) ? descCol!.Offset : throw new InvalidOperationException();
        int iconOff = psSchema.TryResolveColumn("IsJustIcon", out var iconCol) ? iconCol!.Offset : throw new InvalidOperationException();
        int slotOff = slotSchema.TryResolveColumn("Slot", out var slotCol) ? slotCol!.Offset : throw new InvalidOperationException();

        // Build 4 synthetic PassiveSkills rows:
        // row 0: stock socket 100
        // row 1: regular node 101 (within reach of new socket)
        // row 2: mastery node 102 (IsJustIcon=true -> excluded)
        // row 3: new mod socket 500
        Dat64Table skills = BuildTable(psSchema.RowStride, 4, (row, buf) =>
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(ascOff, 8), Dat64Table.NullForeignRow);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(descOff, 8), Dat64Table.NullForeignRow);
            ushort gid = row switch { 0 => 100, 1 => 101, 2 => 102, _ => 500 };
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(gidOff, 2), gid);
            if (row == 2) buf[iconOff] = 1;
        });

        Dat64Table stockSlots = BuildTable(slotSchema.RowStride, 1, (_, buf) =>
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(slotOff, 8), 0UL));
        Dat64Table mergedSlots = BuildTable(slotSchema.RowStride, 2, (row, buf) =>
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(slotOff, 8), row == 0 ? 0UL : 3UL));

        // Stock .pjd: 1 stock slot list (100), 1 extra socket list (777), 1 Maven list (900).
        byte[] stockPjd = PassiveJewelDistanceBuilder.Serialize(new PassiveJewelDistanceDocument(
            SocketListCount: 2,
            MavenListCount: 1,
            Lists:
            [
                new PassiveJewelDistanceList(100, [new(0f, 100), new(100f, 101)]),
                new PassiveJewelDistanceList(777, [new(10f, 101)]),
                new PassiveJewelDistanceList(900, [new(50f, 100)]),
            ]));

        var positions = new Dictionary<uint, (double X, double Y)>
        {
            [100] = (0.0, 0.0),
            [101] = (100.0, 0.0),
            [102] = (105.0, 0.0), // mastery -> must be excluded
            [500] = (110.0, 0.0), // new socket
        };
        HashSet<uint> excluded = PassiveJewelDistanceBuilder.CollectExcludedTargetNodes(skills, psSchema);
        Assert.Contains(102u, excluded);
        Assert.DoesNotContain(101u, excluded);

        byte[] rebuiltBytes = PassiveJewelDistanceBuilder.Rebuild(
            stockPjd,
            positions,
            newSocketGraphIds: [500u],
            excludedTargetGraphIds: excluded,
            socketWorldPositionOverrides: null,
            mergedPassiveSkills: skills,
            passiveSkillsSchema: psSchema,
            stockPassiveJewelSlots: stockSlots,
            mergedPassiveJewelSlots: mergedSlots,
            passiveJewelSlotsSchema: slotSchema,
            stockGraphIdsForSelfCheck: new HashSet<uint> { 100u, 101u, 102u });

        PassiveJewelDistanceDocument rebuilt = PassiveJewelDistanceBuilder.Parse(rebuiltBytes);
        Assert.Equal((ushort)3, rebuilt.SocketListCount);
        Assert.Equal((ushort)1, rebuilt.MavenListCount);
        Assert.Equal(4, rebuilt.Lists.Count);

        // Order: stock slot 100, newly inserted mod slot 500, stock extra 777, Maven 900.
        Assert.Equal((ushort)100, rebuilt.Lists[0].SocketGraphId);
        Assert.Equal((ushort)500, rebuilt.Lists[1].SocketGraphId);
        Assert.Equal((ushort)777, rebuilt.Lists[2].SocketGraphId);
        Assert.Equal((ushort)900, rebuilt.Lists[3].SocketGraphId);

        // New socket 500 sees itself (dist 0), node 101 (dist 10), stock socket 100 (dist 110), and NOT excluded mastery 102.
        Assert.Equal([500, 101, 100], rebuilt.Lists[1].Entries.Select(e => (int)e.PassiveSkillGraphId).ToArray());
        Assert.Equal(0f, rebuilt.Lists[1].Entries[0].Distance);
        Assert.Equal(10f, rebuilt.Lists[1].Entries[1].Distance);
        Assert.Equal(110f, rebuilt.Lists[1].Entries[2].Distance);
    }

    [Fact]
    public void Rebuild_ValidatesFiniteReachCoordsUInt16Range_AndHonorsOverrides()
    {
        var stockDoc = new PassiveJewelDistanceDocument(
            SocketListCount: 1,
            MavenListCount: 0,
            Lists:
            [
                new PassiveJewelDistanceList(100, [new PassiveJewelDistanceEntry(0f, 100)]),
            ]);
        byte[] stockPjd = PassiveJewelDistanceBuilder.Serialize(stockDoc);

        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema psSchema = schema.GetRequiredTable("PassiveSkills");
        Dat64TableSchema slotSchema = schema.GetRequiredTable("PassiveJewelSlots");
        int gidOff = psSchema.TryResolveColumn("PassiveSkillGraphId", out var gidCol) ? gidCol!.Offset : throw new InvalidOperationException();
        int slotOff = slotSchema.TryResolveColumn("Slot", out var slotCol) ? slotCol!.Offset : throw new InvalidOperationException();

        Dat64Table mergedPs = BuildTable(psSchema.RowStride, 2, (row, buf) =>
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(gidOff, 2), row == 0 ? (ushort)100 : (ushort)200));

        Dat64Table stockSlots = BuildTable(slotSchema.RowStride, 1, (_, buf) =>
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(slotOff, 8), 0UL));
        Dat64Table mergedSlots = BuildTable(slotSchema.RowStride, 2, (row, buf) =>
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(slotOff, 8), (ulong)row));

        var validPos = new Dictionary<uint, (double, double)> { [100] = (0, 0), [200] = (5000, 0) };

        Assert.Throws<ArgumentOutOfRangeException>(() => PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, validPos, [200u], new HashSet<uint>(), null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema, reach: double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, validPos, [200u], new HashSet<uint>(), null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema, reach: -1.0));

        var nanPos = new Dictionary<uint, (double, double)> { [100] = (double.NaN, 0), [200] = (0, 0) };
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, nanPos, [200u], new HashSet<uint>(), null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema));

        var hugeGidPos = new Dictionary<uint, (double, double)> { [100] = (0, 0), [70000] = (10, 0) };
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, hugeGidPos, [200u], new HashSet<uint>(), null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema));

        // Override for socket 200 (which is also in validPos at x=5000) moves its query centre to (10, 0), so node 100 at (0, 0) is within reach.
        var overrides = new Dictionary<uint, (double, double)> { [200] = (10, 0) };
        byte[] rebuiltBytes = PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, validPos, [200u], new HashSet<uint>(), overrides, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema);
        PassiveJewelDistanceDocument rebuilt = PassiveJewelDistanceBuilder.Parse(rebuiltBytes);
        Assert.Single(rebuilt.Lists[1].Entries);
        Assert.Equal((ushort)100, rebuilt.Lists[1].Entries[0].PassiveSkillGraphId);
        Assert.Equal(10f, rebuilt.Lists[1].Entries[0].Distance);
    }

    [Fact]
    public void Rebuild_ComputesEntriesForExcludedClusterSubSocketFromAllNodePositions()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema psSchema = schema.GetRequiredTable("PassiveSkills");
        Dat64TableSchema slotSchema = schema.GetRequiredTable("PassiveJewelSlots");
        int gidOff = psSchema.TryResolveColumn("PassiveSkillGraphId", out var gidCol) ? gidCol!.Offset : throw new InvalidOperationException();
        int slotOff = slotSchema.TryResolveColumn("Slot", out var slotCol) ? slotCol!.Offset : throw new InvalidOperationException();

        byte[] stockPjd = PassiveJewelDistanceBuilder.Serialize(new PassiveJewelDistanceDocument(
            1, 0, [new PassiveJewelDistanceList(100, [new PassiveJewelDistanceEntry(0f, 100)])]));

        // Node 100 = stock socket at (0,0), Node 200 = cluster sub-socket (excluded from targets via IsExpansion) at (20,0).
        Dat64Table mergedPs = BuildTable(psSchema.RowStride, 2, (row, buf) =>
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(gidOff, 2), row == 0 ? (ushort)100 : (ushort)200));
        Dat64Table stockSlots = BuildTable(slotSchema.RowStride, 1, (_, buf) =>
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(slotOff, 8), 0UL));
        Dat64Table mergedSlots = BuildTable(slotSchema.RowStride, 2, (row, buf) =>
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(slotOff, 8), (ulong)row));

        var allPos = new Dictionary<uint, (double, double)> { [100] = (0, 0), [200] = (20, 0) };
        var excluded = new HashSet<uint> { 200 };

        byte[] rebuiltBytes = PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, allPos, [200u], excluded, null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema);
        PassiveJewelDistanceDocument rebuilt = PassiveJewelDistanceBuilder.Parse(rebuiltBytes);

        // Cluster sub-socket 200 must still find regular node 100 at distance 20 (without including excluded self 200).
        Assert.Single(rebuilt.Lists[1].Entries);
        Assert.Equal((ushort)100, rebuilt.Lists[1].Entries[0].PassiveSkillGraphId);
        Assert.Equal(20f, rebuilt.Lists[1].Entries[0].Distance);

        allPos.Remove(200);
        foreach (var exclusions in new[] { new HashSet<uint>(), excluded })
        {
            var error = Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Rebuild(
                stockPjd, allPos, [200u], exclusions, null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema));
            Assert.Contains("200", error.Message);
        }
        var overrides = new Dictionary<uint, (double, double)> { [200] = (20, 0) };
        Assert.Equal(rebuiltBytes, PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, allPos, [200u], excluded, overrides, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema));
        allPos[200] = (10000, 0);
        var distant = PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, allPos, [200u], excluded, null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema);
        Assert.Empty(PassiveJewelDistanceBuilder.Parse(distant).Lists[1].Entries);

        // Non-finite coordinates on an excluded socket in allNodePositions must still be rejected.
        var badPos = new Dictionary<uint, (double, double)> { [100] = (0, 0), [200] = (double.NaN, 0) };
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Rebuild(
            stockPjd, badPos, [200u], excluded, null, mergedPs, psSchema, stockSlots, mergedSlots, slotSchema));
    }

    [Fact]
    public void ParseSerializeAndAscendancy_RejectInvalidInputs()
    {
        var validDoc = new PassiveJewelDistanceDocument(
            1, 0, [new PassiveJewelDistanceList(100, [new PassiveJewelDistanceEntry(10f, 101)])]);
        byte[] bytes = PassiveJewelDistanceBuilder.Serialize(validDoc);
        // Corrupt entry distance float to NaN and negative.
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), float.NaN);
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Parse(bytes));
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(12, 4), -5f);
        Assert.Throws<InvalidDataException>(() => PassiveJewelDistanceBuilder.Parse(bytes));

        var negDoc = new PassiveJewelDistanceDocument(
            1, 0, [new PassiveJewelDistanceList(100, [new PassiveJewelDistanceEntry(-1f, 101)])]);
        Assert.Throws<ArgumentOutOfRangeException>(() => PassiveJewelDistanceBuilder.Serialize(negDoc));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PassiveJewelDistanceBuilder.ComputeAscendancySocketMainTreePosition((double.NaN, 0), (0, 0), (0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PassiveJewelDistanceBuilder.ComputeAscendancySocketMainTreePosition((0, 0), (double.PositiveInfinity, 0), (0, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PassiveJewelDistanceBuilder.ComputeAscendancySocketMainTreePosition((0, 0), (0, 0), (0, double.NegativeInfinity)));
    }

    private static Dat64Table BuildTable(int stride, int rowCount, Action<int, byte[]> fillRow)
    {
        byte[] raw = new byte[4 + stride * rowCount + 8];
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), rowCount);
        for (int r = 0; r < rowCount; r++)
        {
            byte[] rowBuf = new byte[stride];
            fillRow(r, rowBuf);
            Buffer.BlockCopy(rowBuf, 0, raw, 4 + r * stride, stride);
        }
        for (int i = 0; i < 8; i++)
        {
            raw[4 + stride * rowCount + i] = 0xBB;
        }
        return Dat64Table.Parse(raw);
    }
}
