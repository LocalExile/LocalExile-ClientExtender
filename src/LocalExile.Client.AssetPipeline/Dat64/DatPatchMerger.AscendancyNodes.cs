using System.Buffers.Binary;

namespace LocalExile.Client.AssetPipeline.Dat64;

public static partial class DatPatchMerger
{
    /// <summary>Applies the <see cref="AscendancyNodeAppendRules"/> to an appended Atlas ascendancy node and checks the result.</summary>
    private static void ApplyAscendancyNodeRules(
        TableMergeState state,
        byte[] row,
        HashSet<int> written,
        DatPatchDocument mod,
        DatAppendEntry entry,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        AscendancyNodeTally tally)
    {
        string key = entry.Key.Trim();
        string where = $"{state.Schema.Name} append '{key}'";

        // As for Ascendancy rows, the key doubles as the Id.
        Dat64ColumnSchema id = Column("Id");
        if (!written.Contains(id.Offset))
        {
            state.Patcher.SetStringFresh(row, id.Offset, key);
        }

        string rowId = ReadHashSource(state, row, "Id");
        if (!rowId.Equals(key, StringComparison.Ordinal))
        {
            throw Error($"{where} has Id '{rowId}'; the Id must equal the key.");
        }

        // EnforceUniqueColumnsOnAppend registers the Id afterwards; report a clash here with the table's code.
        if (state.UsedPrimaryIds.Contains(rowId))
        {
            throw Error($"Duplicate {state.Schema.Name}.Id '{rowId}': a stock row or another append already uses it.");
        }

        if (!AscendancyNodeAppendRules.TryGetAscendancyKey(entry, state.Schema, out string? ascendancyKey) ||
            !reservedSymbols.TryGetValue((AscendancyAppendRules.TableName, ascendancyKey!), out ReservedRow? ascendancy) ||
            ascendancy.StockId is not null)
        {
            throw Error($"{where} must refer to an Ascendancy row appended in this merge.");
        }

        if (!tally.MayAddNodes(mod.ModId, ascendancy.ModId))
        {
            throw Error(
                $"{where} adds a node to Ascendancy '{ascendancy.Key}' of mod '{ascendancy.ModId}'; a mod may add nodes only to its own ascendancies or to those of mods it depends on.");
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(Column("AscendancyKey").Offset)) != (ulong)ascendancy.RowIndex)
        {
            throw Error($"{where} must keep AscendancyKey on Ascendancy '{ascendancy.Key}'.");
        }

        if (BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(Column("SkillType").Offset)) != AscendancyNodeAppendRules.AtlasSkillType)
        {
            throw Error($"{where} must keep SkillType {AscendancyNodeAppendRules.AtlasSkillType} (Atlas); clone a stock Atlas node.");
        }

        // Columns outside the writable set must stay neutral, whether the clone or the patch filled them.
        foreach (Dat64ColumnSchema column in state.Schema.Columns)
        {
            if (!AscendancyNodeAppendRules.WritableColumns.Contains(column.Name) && !IsNeutral(column))
            {
                throw Error(
                    $"{where} has {column.Name} set by its clone or fields; Atlas ascendancy nodes keep it {AscendancyNodeAppendRules.NeutralText(column)}.");
            }
        }

        // The generic check below also refuses a missing, zero or reused graph id; name the owner of a clash here.
        if (state.PassiveGraphIdColumn is { } graphColumn && written.Contains(graphColumn.Offset))
        {
            ushort graphId = BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(graphColumn.Offset, sizeof(ushort)));
            if (graphId != 0 && state.UsedPassiveGraphIds.Contains(graphId))
            {
                throw Error(
                    $"{where} uses PassiveSkillGraphId {graphId}, which {tally.DescribeGraphIdOwner(state, graphColumn, graphId)} already uses; graph ids must be unique across the stock tree and all mods.");
            }

            tally.GraphIdOwners[graphId] = (mod.ModId, key);
        }

        bool start = row[Column("IsAscendancyStartingNode").Offset] != 0;
        int count = tally.Add(ascendancy, start);
        if (count > AscendancyNodeAppendRules.MaxNodesPerAscendancy)
        {
            throw Error(
                $"Ascendancy '{ascendancy.Key}' has more than {AscendancyNodeAppendRules.MaxNodesPerAscendancy} nodes after '{key}'.");
        }

        bool IsNeutral(Dat64ColumnSchema column)
        {
            ReadOnlySpan<byte> cell = row.AsSpan(column.Offset, column.Size);
            return column switch
            {
                { IsArray: true } or { Type: Dat64ColumnType.Array } => BinaryPrimitives.ReadUInt64LittleEndian(cell) == 0,
                { Type: Dat64ColumnType.ForeignRow or Dat64ColumnType.Row } =>
                    BinaryPrimitives.ReadUInt64LittleEndian(cell) == Dat64Table.NullForeignRow,
                { Type: Dat64ColumnType.String } =>
                    state.Patcher.ReadStringAtOffset(BinaryPrimitives.ReadUInt64LittleEndian(cell)).Length == 0,
                _ => !cell.ContainsAnyExcept((byte)0),
            };
        }

        InvalidOperationException Error(string message) => AscendancyNodeAppendRules.Error(mod.ModId, message);

        Dat64ColumnSchema Column(string name) =>
            state.Schema.TryResolveColumn(name, out Dat64ColumnSchema? column) && column is not null
                ? column
                : throw new InvalidOperationException(
                    $"{AscendancyNodeAppendRules.DiagnosticCode}: The {state.Schema.Name} schema has no '{name}' column.");
    }

    /// <summary>Atlas ascendancy nodes of one merge, counted per appended <c>Ascendancy</c> row.</summary>
    private sealed class AscendancyNodeTally(IReadOnlyList<DatPatchDocument> mods)
    {
        // One document per ModId: the merge refuses duplicates, and an install joins the files of a mod before it.
        private readonly Dictionary<string, IReadOnlyList<string>> _depends =
            mods.ToDictionary(mod => mod.ModId, mod => mod.Depends, StringComparer.OrdinalIgnoreCase);

        private readonly SortedDictionary<string, (string ModId, int Count, int Starts)> _nodes =
            new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<ushort, (string ModId, string Key)> GraphIdOwners { get; } = [];

        /// <summary>Whether <paramref name="modId"/> is <paramref name="ownerModId"/> or depends on it, directly or not.</summary>
        public bool MayAddNodes(string modId, string ownerModId)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
            var pending = new Queue<string>(seen);
            while (pending.TryDequeue(out string? current))
            {
                if (current.Equals(ownerModId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                foreach (string dependency in _depends.GetValueOrDefault(current) ?? [])
                {
                    if (seen.Add(dependency.Trim()))
                    {
                        pending.Enqueue(dependency.Trim());
                    }
                }
            }

            return false;
        }

        public int Add(ReservedRow ascendancy, bool start)
        {
            _nodes.TryGetValue(ascendancy.Key, out var tally);
            tally = (ascendancy.ModId, tally.Count + 1, tally.Starts + (start ? 1 : 0));
            _nodes[ascendancy.Key] = tally;
            return tally.Count;
        }

        public string DescribeGraphIdOwner(TableMergeState state, Dat64ColumnSchema graphColumn, ushort graphId)
        {
            if (GraphIdOwners.TryGetValue(graphId, out var owner))
            {
                return $"'{owner.Key}' of mod '{owner.ModId}'";
            }

            for (int row = 0; row < state.StockTable.RowCount; row++)
            {
                if (state.StockTable.ReadUInt16(row, graphColumn.Offset) == graphId)
                {
                    string stockId = state.Schema.PrimaryIdColumn is { } idColumn
                        ? state.StockTable.ReadString(row, idColumn.Offset)
                        : string.Empty;
                    return $"stock row {row} '{stockId}'";
                }
            }

            return "another appended row";
        }

        /// <summary>Each ascendancy with Atlas nodes needs exactly one starting node, wherever its rows came from.</summary>
        public void VerifyStartingNodes()
        {
            foreach (var (ascendancy, (modId, _, starts)) in _nodes)
            {
                if (starts != 1)
                {
                    throw AscendancyNodeAppendRules.Error(
                        modId,
                        $"Ascendancy '{ascendancy}' has {starts} nodes with IsAscendancyStartingNode; it needs exactly one.");
                }
            }
        }
    }
}
