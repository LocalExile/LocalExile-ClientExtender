using System.Buffers.Binary;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// A single passive node entry within a jewel socket's distance list in <c>Data/PassiveJewelDistanceList.pjd</c>.
/// </summary>
public readonly record struct PassiveJewelDistanceEntry(float Distance, ushort PassiveSkillGraphId);

/// <summary>
/// A single socket or Maven distance list in <c>Data/PassiveJewelDistanceList.pjd</c>.
/// </summary>
public sealed record PassiveJewelDistanceList(
    ushort SocketGraphId,
    IReadOnlyList<PassiveJewelDistanceEntry> Entries);

/// <summary>
/// Parsed representation of <c>Data/PassiveJewelDistanceList.pjd</c>.
/// </summary>
public sealed record PassiveJewelDistanceDocument(
    ushort SocketListCount,
    ushort MavenListCount,
    IReadOnlyList<PassiveJewelDistanceList> Lists);

/// <summary>
/// Parser, serializer, and rebuilder for Path of Exile's <c>Data/PassiveJewelDistanceList.pjd</c> binary table.
/// </summary>
/// <remarks>
/// Binary layout:
/// <list type="bullet">
///   <item><description>6-byte header: <c>u16 socketLists</c>, <c>u16 mavenLists</c>, <c>u16 totalEntries</c>.</description></item>
///   <item><description><c>(socketLists + mavenLists)</c> list headers, 6 bytes each: <c>u16 socketGraphId</c>, <c>u16 firstEntry</c>, <c>u16 entryCount</c>.</description></item>
///   <item><description><c>totalEntries</c> entries, 8 bytes each: <c>f32 distance</c>, <c>u16 passiveSkillGraphId</c>, <c>u16 0</c>, sorted ascending by distance.</description></item>
/// </list>
/// The client selects socket list <c>N</c> for <c>PassiveJewelSlots</c> row <c>N</c>; lists after the stock slot rows
/// are per-slot extras addressed as <c>rowCount + k</c>, so mod-appended socket lists are inserted immediately after
/// the stock slot rows and before the extras. Maven lists are indexed relative to <c>socketLists</c>.
/// </remarks>
public static class PassiveJewelDistanceBuilder
{
    /// <summary>
    /// Maximum Euclidean reach (in passive-tree world units) included in stock <c>.pjd</c> lists.
    /// The furthest stock entry is 2879.9939 (list 45); no stock list exceeds 2880.
    /// </summary>
    public const double DefaultReach = 2880.0;

    /// <summary>
    /// Standard Ascendancy panel width for non-Scion classes (placed inward along <c>-classStart / |classStart|</c>).
    /// </summary>
    public const double StandardAscendancyPanelWidth = 1300.0;

    /// <summary>
    /// Scion Ascendancy panel width (placed downward along <c>(0, +1)</c> from origin).
    /// </summary>
    public const double ScionAscendancyPanelWidth = 1530.0;

    /// <summary>
    /// Fixed radial margin added to <c>panelWidth * 0.5</c> when placing an Ascendancy panel on the main tree.
    /// </summary>
    public const double AscendancyPanelMargin = 270.0;

    /// <summary>
    /// Parses a <c>Data/PassiveJewelDistanceList.pjd</c> binary buffer.
    /// </summary>
    public static PassiveJewelDistanceDocument Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 6)
        {
            throw new InvalidDataException($"PassiveJewelDistanceList.pjd too short ({data.Length} bytes; minimum header is 6).");
        }

        ushort socketListCount = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(0, 2));
        ushort mavenListCount = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2, 2));
        ushort totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));

        int listCount = socketListCount + mavenListCount;
        long expectedLength = 6L + 6L * listCount + 8L * totalEntries;
        if (data.Length != expectedLength)
        {
            throw new InvalidDataException(
                $"Unexpected PassiveJewelDistanceList.pjd length {data.Length} (expected {expectedLength} for " +
                $"{socketListCount} socket lists, {mavenListCount} Maven lists, {totalEntries} entries).");
        }

        int entriesOffset = 6 + 6 * listCount;
        int remaining = ushort.MaxValue;
        var lists = new List<PassiveJewelDistanceList>(listCount);
        for (int i = 0; i < listCount; i++)
        {
            int hdrOff = 6 + 6 * i;
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(hdrOff, 2));
            ushort start = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(hdrOff + 2, 2));
            ushort count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(hdrOff + 4, 2));

            if (start + count > totalEntries)
            {
                throw new InvalidDataException(
                    $"PassiveJewelDistanceList.pjd list {i} (socket {id}) range [{start}..{start + count}) exceeds total entries {totalEntries}.");
            }

            // Overlapping spans still consume space in the decoded document.
            if (count > remaining)
            {
                throw new InvalidDataException("Decoded .pjd entries exceed uint16 max.");
            }
            remaining -= count;
            var entries = new PassiveJewelDistanceEntry[count];
            for (int j = 0; j < count; j++)
            {
                int entOff = entriesOffset + 8 * (start + j);
                float dist = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(entOff, 4));
                if (!float.IsFinite(dist) || dist < 0f)
                {
                    throw new InvalidDataException(
                        $"PassiveJewelDistanceList.pjd list {i} (socket {id}) entry {j} has invalid distance {dist}.");
                }
                ushort nodeId = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(entOff + 4, 2));
                entries[j] = new PassiveJewelDistanceEntry(dist, nodeId);
            }

            lists.Add(new PassiveJewelDistanceList(id, entries));
        }

        return new PassiveJewelDistanceDocument(socketListCount, mavenListCount, lists);
    }

    /// <summary>
    /// Serializes a <see cref="PassiveJewelDistanceDocument"/> back into the binary <c>.pjd</c> wire format.
    /// </summary>
    public static byte[] Serialize(PassiveJewelDistanceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(document.Lists);

        int expectedLists = document.SocketListCount + document.MavenListCount;
        if (document.Lists.Count != expectedLists)
        {
            throw new InvalidDataException(
                $"PassiveJewelDistanceDocument has {document.Lists.Count} lists, expected {document.SocketListCount} + {document.MavenListCount}.");
        }

        long totalEntriesLong = 0;
        foreach (PassiveJewelDistanceList list in document.Lists)
        {
            ArgumentNullException.ThrowIfNull(list);
            ArgumentNullException.ThrowIfNull(list.Entries);
            if (list.Entries.Count > ushort.MaxValue)
            {
                throw new InvalidDataException($"Socket {list.SocketGraphId} has {list.Entries.Count} entries (max {ushort.MaxValue}).");
            }
            foreach (PassiveJewelDistanceEntry entry in list.Entries)
            {
                if (!float.IsFinite(entry.Distance) || entry.Distance < 0f)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(document),
                        $"Socket {list.SocketGraphId} entry {entry.PassiveSkillGraphId} has non-finite or negative distance {entry.Distance}.");
                }
            }
            totalEntriesLong += list.Entries.Count;
        }

        if (totalEntriesLong > ushort.MaxValue)
        {
            throw new InvalidDataException($"Total .pjd entry count {totalEntriesLong} exceeds uint16 max ({ushort.MaxValue}).");
        }

        int totalEntries = (int)totalEntriesLong;
        byte[] buffer = new byte[6 + 6 * document.Lists.Count + 8 * totalEntries];
        Span<byte> span = buffer;

        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0, 2), document.SocketListCount);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), document.MavenListCount);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), (ushort)totalEntries);

        int entriesOffset = 6 + 6 * document.Lists.Count;
        int cursor = 0;
        for (int i = 0; i < document.Lists.Count; i++)
        {
            PassiveJewelDistanceList list = document.Lists[i];
            int hdrOff = 6 + 6 * i;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(hdrOff, 2), list.SocketGraphId);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(hdrOff + 2, 2), (ushort)cursor);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(hdrOff + 4, 2), (ushort)list.Entries.Count);

            for (int j = 0; j < list.Entries.Count; j++)
            {
                int entOff = entriesOffset + 8 * (cursor + j);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(entOff, 4), list.Entries[j].Distance);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(entOff + 4, 2), list.Entries[j].PassiveSkillGraphId);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(entOff + 6, 2), 0);
            }

            cursor += list.Entries.Count;
        }

        return buffer;
    }

    /// <summary>
    /// Computes the main-tree world position of an Ascendancy jewel socket.
    /// </summary>
    /// <remarks>
    /// Ascendancy panels are drawn on the main tree inward from the class starting node by
    /// <c>panelWidth * 0.5 + 270.0</c> (<c>1530.0</c> for Scion at origin pointing along <c>(0, +1)</c>;
    /// <c>1300.0</c> for all other classes pointing along <c>-classStart / |classStart|</c>).
    /// Mapping an Ascendancy socket to this world position lets its <c>.pjd</c> list include the regular
    /// main-tree passives inside its visible radius circle.
    /// </remarks>
    public static (double X, double Y) ComputeAscendancySocketMainTreePosition(
        (double X, double Y) classStartPos,
        (double X, double Y) ascendancyStartPos,
        (double X, double Y) socketPsgPos)
    {
        if (!double.IsFinite(classStartPos.X) || !double.IsFinite(classStartPos.Y))
            throw new ArgumentOutOfRangeException(nameof(classStartPos), "Class start coordinates must be finite.");
        if (!double.IsFinite(ascendancyStartPos.X) || !double.IsFinite(ascendancyStartPos.Y))
            throw new ArgumentOutOfRangeException(nameof(ascendancyStartPos), "Ascendancy start coordinates must be finite.");
        if (!double.IsFinite(socketPsgPos.X) || !double.IsFinite(socketPsgPos.Y))
            throw new ArgumentOutOfRangeException(nameof(socketPsgPos), "Socket PSG coordinates must be finite.");

        bool isOrigin = Math.Abs(classStartPos.X) < 10.0 && Math.Abs(classStartPos.Y) < 10.0;
        double len = Math.Sqrt(classStartPos.X * classStartPos.X + classStartPos.Y * classStartPos.Y);
        (double dx, double dy) = isOrigin || len <= double.Epsilon
            ? (0.0, 1.0)
            : (-classStartPos.X / len, -classStartPos.Y / len);
        double panelWidth = isOrigin ? ScionAscendancyPanelWidth : StandardAscendancyPanelWidth;
        double dist = panelWidth * 0.5 + AscendancyPanelMargin;
        return (
            classStartPos.X + dx * dist + (socketPsgPos.X - ascendancyStartPos.X),
            classStartPos.Y + dy * dist + (socketPsgPos.Y - ascendancyStartPos.Y));
    }

    /// <summary>
    /// Collects the set of <c>PassiveSkillGraphId</c> values that are never valid targets in a socket's <c>.pjd</c> list:
    /// masteries (<c>IsJustIcon</c>), anoint-only nodes (<c>IsAnointmentOnly</c>), proxies (<c>IsProxyPassive</c>),
    /// Ascendancy passives (<c>AscendancyKey != NullForeignRow</c>), and cluster expansion nodes
    /// (<c>IsExpansion &amp;&amp; DescendancyKey == NullForeignRow</c>; Bloodline/Descendancy nodes are kept).
    /// </summary>
    public static HashSet<uint> CollectExcludedTargetNodes(Dat64Table passiveSkills, Dat64TableSchema passiveSkillsSchema)
    {
        ArgumentNullException.ThrowIfNull(passiveSkills);
        ArgumentNullException.ThrowIfNull(passiveSkillsSchema);

        int gidOffset = GetRequiredOffset(passiveSkillsSchema, "PassiveSkillGraphId");
        int isJustIconOffset = GetRequiredOffset(passiveSkillsSchema, "IsJustIcon");
        int isAnointmentOnlyOffset = GetRequiredOffset(passiveSkillsSchema, "IsAnointmentOnly");
        int isProxyPassiveOffset = GetRequiredOffset(passiveSkillsSchema, "IsProxyPassive");
        int ascKeyOffset = GetRequiredOffset(passiveSkillsSchema, "AscendancyKey");
        int isExpansionOffset = GetRequiredOffset(passiveSkillsSchema, "IsExpansion");
        int descendancyKeyOffset = GetRequiredOffset(passiveSkillsSchema, "DescendancyKey");

        var excluded = new HashSet<uint>();
        for (int r = 0; r < passiveSkills.RowCount; r++)
        {
            bool isExcluded =
                passiveSkills.ReadBool(r, isJustIconOffset) ||
                passiveSkills.ReadBool(r, isAnointmentOnlyOffset) ||
                passiveSkills.ReadBool(r, isProxyPassiveOffset) ||
                passiveSkills.ReadUInt64(r, ascKeyOffset) != Dat64Table.NullForeignRow ||
                (passiveSkills.ReadBool(r, isExpansionOffset) &&
                 passiveSkills.ReadUInt64(r, descendancyKeyOffset) == Dat64Table.NullForeignRow);

            if (isExcluded)
            {
                excluded.Add(passiveSkills.ReadUInt16(r, gidOffset));
            }
        }

        return excluded;
    }

    /// <summary>
    /// Computes main-tree world-position overrides for any Ascendancy jewel sockets in <paramref name="newSocketGraphIds"/>.
    /// </summary>
    public static Dictionary<uint, (double X, double Y)> ComputeAscendancySocketWorldPositions(
        IReadOnlyDictionary<uint, (double X, double Y)> allNodePositions,
        IReadOnlyCollection<uint> newSocketGraphIds,
        Dat64Table passiveSkills,
        Dat64TableSchema passiveSkillsSchema,
        Dat64Table ascendancyTable,
        int ascendancyCharacterColumnOffset = 12)
    {
        ArgumentNullException.ThrowIfNull(allNodePositions);
        ArgumentNullException.ThrowIfNull(newSocketGraphIds);
        ArgumentNullException.ThrowIfNull(passiveSkills);
        ArgumentNullException.ThrowIfNull(passiveSkillsSchema);
        ArgumentNullException.ThrowIfNull(ascendancyTable);

        int gidOffset = GetRequiredOffset(passiveSkillsSchema, "PassiveSkillGraphId");
        int ascKeyOffset = GetRequiredOffset(passiveSkillsSchema, "AscendancyKey");
        int ascStartOffset = GetRequiredOffset(passiveSkillsSchema, "IsAscendancyStartingNode");
        int charsOffset = GetRequiredOffset(passiveSkillsSchema, "Characters");

        var newSocketSet = newSocketGraphIds is HashSet<uint> hs ? hs : new HashSet<uint>(newSocketGraphIds);
        var classStartPos = new Dictionary<ulong, (double X, double Y)>();
        var ascStartPos = new Dictionary<ulong, (double X, double Y)>();
        var ascSocketRow = new Dictionary<uint, ulong>();

        for (int r = 0; r < passiveSkills.RowCount; r++)
        {
            uint gid = passiveSkills.ReadUInt16(r, gidOffset);
            if (!allNodePositions.TryGetValue(gid, out var p))
            {
                continue;
            }

            foreach (ulong ch in passiveSkills.ReadForeignRowArray(r, charsOffset))
            {
                classStartPos[ch] = p;
            }

            ulong ascKey = passiveSkills.ReadUInt64(r, ascKeyOffset);
            if (ascKey != Dat64Table.NullForeignRow)
            {
                if (passiveSkills.ReadBool(r, ascStartOffset))
                {
                    ascStartPos[ascKey] = p;
                }

                if (newSocketSet.Contains(gid))
                {
                    ascSocketRow[gid] = ascKey;
                }
            }
        }

        var overrides = new Dictionary<uint, (double X, double Y)>();
        foreach (var (gid, ascKey) in ascSocketRow)
        {
            if (ascKey >= (ulong)ascendancyTable.RowCount)
            {
                continue;
            }

            ulong ch = ascendancyTable.ReadUInt64((int)ascKey, ascendancyCharacterColumnOffset);
            if (!classStartPos.TryGetValue(ch, out var cPos) || !ascStartPos.TryGetValue(ascKey, out var aPos))
            {
                continue;
            }

            overrides[gid] = ComputeAscendancySocketMainTreePosition(cPos, aPos, allNodePositions[gid]);
        }

        return overrides;
    }

    /// <summary>
    /// Rebuilds <c>Data/PassiveJewelDistanceList.pjd</c> by inserting distance lists for mod-appended
    /// <c>PassiveJewelSlots</c> rows immediately after the stock socket rows (and before per-slot extras and Maven lists).
    /// Stock socket lists, per-slot extras, and Maven lists are preserved verbatim so stock socket reach stays bit-identical.
    /// </summary>
    public static byte[] Rebuild(
        ReadOnlySpan<byte> stockPjdBytes,
        IReadOnlyDictionary<uint, (double X, double Y)> allNodePositions,
        IReadOnlyList<uint> newSocketGraphIds,
        IReadOnlySet<uint> excludedTargetGraphIds,
        IReadOnlyDictionary<uint, (double X, double Y)>? socketWorldPositionOverrides,
        Dat64Table mergedPassiveSkills,
        Dat64TableSchema passiveSkillsSchema,
        Dat64Table stockPassiveJewelSlots,
        Dat64Table mergedPassiveJewelSlots,
        Dat64TableSchema passiveJewelSlotsSchema,
        IReadOnlySet<uint>? stockGraphIdsForSelfCheck = null,
        double reach = DefaultReach)
    {
        ArgumentNullException.ThrowIfNull(allNodePositions);
        ArgumentNullException.ThrowIfNull(newSocketGraphIds);
        ArgumentNullException.ThrowIfNull(excludedTargetGraphIds);
        ArgumentNullException.ThrowIfNull(mergedPassiveSkills);
        ArgumentNullException.ThrowIfNull(passiveSkillsSchema);
        ArgumentNullException.ThrowIfNull(stockPassiveJewelSlots);
        ArgumentNullException.ThrowIfNull(mergedPassiveJewelSlots);
        ArgumentNullException.ThrowIfNull(passiveJewelSlotsSchema);
        if (!double.IsFinite(reach) || reach < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(reach), reach, "Reach must be a finite non-negative number.");
        }

        int gidOffset = GetRequiredOffset(passiveSkillsSchema, "PassiveSkillGraphId");
        int slotOffset = GetRequiredOffset(passiveJewelSlotsSchema, "Slot");

        int stockSlotCount = stockPassiveJewelSlots.RowCount;
        if (mergedPassiveJewelSlots.RowCount != stockSlotCount + newSocketGraphIds.Count)
        {
            throw new InvalidDataException(
                $"PassiveJewelSlots has {mergedPassiveJewelSlots.RowCount} rows, expected {stockSlotCount} + {newSocketGraphIds.Count}.");
        }

        for (int j = 0; j < newSocketGraphIds.Count; j++)
        {
            ulong skillRow = mergedPassiveJewelSlots.ReadUInt64(stockSlotCount + j, slotOffset);
            if (skillRow >= (ulong)mergedPassiveSkills.RowCount ||
                mergedPassiveSkills.ReadUInt16((int)skillRow, gidOffset) != newSocketGraphIds[j])
            {
                throw new InvalidDataException(
                    $"PassiveJewelSlots row {stockSlotCount + j} does not point to graph node {newSocketGraphIds[j]}.");
            }
        }

        PassiveJewelDistanceDocument doc = Parse(stockPjdBytes);
        if (doc.SocketListCount < stockSlotCount)
        {
            throw new InvalidDataException(
                $"Stock .pjd has only {doc.SocketListCount} socket lists, fewer than stock PassiveJewelSlots count {stockSlotCount}.");
        }

        var targetPositions = new Dictionary<uint, (double X, double Y)>();
        foreach (var (gid, pos) in allNodePositions)
        {
            if (excludedTargetGraphIds.Contains(gid))
            {
                continue;
            }

            if (gid > ushort.MaxValue)
            {
                throw new InvalidDataException($"Target passive skill graph ID {gid} exceeds uint16 range ({ushort.MaxValue}).");
            }

            if (!double.IsFinite(pos.X) || !double.IsFinite(pos.Y))
            {
                throw new InvalidDataException($"Target passive skill graph ID {gid} has non-finite coordinates ({pos.X}, {pos.Y}).");
            }

            targetPositions[gid] = pos;
        }

        PassiveJewelDistanceEntry[] ComputeEntries(uint socketId, int budget = ushort.MaxValue)
        {
            (double X, double Y) centre;
            if (socketWorldPositionOverrides is not null && socketWorldPositionOverrides.TryGetValue(socketId, out var overrideCentre))
            {
                if (!double.IsFinite(overrideCentre.X) || !double.IsFinite(overrideCentre.Y))
                {
                    throw new InvalidDataException($"Socket {socketId} override has non-finite coordinates ({overrideCentre.X}, {overrideCentre.Y}).");
                }

                centre = overrideCentre;
            }
            else if (!targetPositions.TryGetValue(socketId, out centre))
            {
                // Cluster jewel sub-sockets (IsExpansion=true) are excluded from targetPositions as targets,
                // but still need their own world position as the centre of their distance list.
                if (!allNodePositions.TryGetValue(socketId, out centre))
                {
                    throw new InvalidDataException($"Socket {socketId} has no world position or override.");
                }

                if (!double.IsFinite(centre.X) || !double.IsFinite(centre.Y))
                {
                    throw new InvalidDataException($"Socket {socketId} has non-finite coordinates ({centre.X}, {centre.Y}).");
                }
            }

            var list = new List<PassiveJewelDistanceEntry>();
            foreach (var (gid, pos) in targetPositions)
            {
                double dx = pos.X - centre.X;
                double dy = pos.Y - centre.Y;
                float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                if (float.IsFinite(dist) && dist <= reach)
                {
                    if (list.Count == budget)
                    {
                        throw new InvalidDataException("Generated .pjd entries exceed uint16 max.");
                    }
                    list.Add(new PassiveJewelDistanceEntry(dist, (ushort)gid));
                }
            }

            list.Sort(static (a, b) =>
            {
                int cmp = a.Distance.CompareTo(b.Distance);
                return cmp != 0 ? cmp : a.PassiveSkillGraphId.CompareTo(b.PassiveSkillGraphId);
            });
            return list.ToArray();
        }

        // Optional self-check against stock socket lists whose own list starts at itself.
        if (stockGraphIdsForSelfCheck is not null)
        {
            for (int i = 0; i < stockSlotCount; i++)
            {
                PassiveJewelDistanceList stockList = doc.Lists[i];
                if (stockList.Entries.Count == 0 ||
                    stockList.Entries[0].PassiveSkillGraphId != stockList.SocketGraphId ||
                    !targetPositions.ContainsKey(stockList.SocketGraphId))
                {
                    continue;
                }

                PassiveJewelDistanceEntry[] recomputed = ComputeEntries(stockList.SocketGraphId)
                    .Where(e => stockGraphIdsForSelfCheck.Contains(e.PassiveSkillGraphId))
                    .ToArray();
                var wantIds = stockList.Entries.Select(e => e.PassiveSkillGraphId).ToHashSet();
                var gotById = recomputed.ToDictionary(e => e.PassiveSkillGraphId, e => e.Distance);

                bool mismatch = recomputed.Length != stockList.Entries.Count;
                if (!mismatch)
                {
                    foreach (PassiveJewelDistanceEntry expected in stockList.Entries)
                    {
                        if (!gotById.TryGetValue(expected.PassiveSkillGraphId, out float gotDist) ||
                            !float.IsFinite(expected.Distance) ||
                            !float.IsFinite(gotDist) ||
                            !(Math.Abs(expected.Distance - gotDist) <= 1.0f))
                        {
                            mismatch = true;
                            break;
                        }
                    }
                }

                if (mismatch)
                {
                    throw new InvalidDataException(
                        $"Stock .pjd self-check failed for list {i} (socket {stockList.SocketGraphId}): " +
                        $"expected {wantIds.Count} nodes, recomputed {recomputed.Length}.");
                }
            }
        }

        if (doc.SocketListCount + newSocketGraphIds.Count > ushort.MaxValue)
        {
            throw new InvalidDataException("Total socket list count exceeds uint16 max.");
        }

        var updatedLists = new List<PassiveJewelDistanceList>(doc.Lists.Count + newSocketGraphIds.Count);
        for (int i = 0; i < stockSlotCount; i++)
        {
            updatedLists.Add(doc.Lists[i]);
        }

        int remaining = ushort.MaxValue - doc.Lists.Sum(static list => list.Entries.Count);
        var seenNewSockets = new HashSet<uint>();
        foreach (uint socketId in newSocketGraphIds)
        {
            if (socketId > ushort.MaxValue)
            {
                throw new InvalidDataException($"Socket graph id {socketId} exceeds uint16 max.");
            }
            if (!seenNewSockets.Add(socketId))
            {
                throw new InvalidDataException($"Duplicate socket graph id {socketId} in newSocketGraphIds.");
            }
            var entries = ComputeEntries(socketId, remaining);
            remaining -= entries.Length;
            updatedLists.Add(new PassiveJewelDistanceList((ushort)socketId, entries));
        }

        for (int i = stockSlotCount; i < doc.Lists.Count; i++)
        {
            updatedLists.Add(doc.Lists[i]);
        }

        var updatedDoc = new PassiveJewelDistanceDocument(
            (ushort)(doc.SocketListCount + newSocketGraphIds.Count),
            doc.MavenListCount,
            updatedLists);
        return Serialize(updatedDoc);
    }

    private static int GetRequiredOffset(Dat64TableSchema schema, string columnName) =>
        schema.TryResolveColumn(columnName, out Dat64ColumnSchema? col) && col is not null
            ? col.Offset
            : throw new InvalidOperationException($"Column '{columnName}' not found in schema '{schema.Name}'.");
}
