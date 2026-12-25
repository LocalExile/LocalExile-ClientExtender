using System.Buffers.Binary;

namespace LocalExile.Client.AssetPipeline.Dat64;

public static partial class DatPatchMerger
{
    /// <summary>Applies the <see cref="AscendancyAppendRules"/> defaults to an appended row and checks the result.</summary>
    private static void ApplyAscendancyRules(TableMergeState state, byte[] row, HashSet<int> written, string modId, string key)
    {
        if (!AscendancyAppendRules.IsAscendancyTable(state.Schema.Name))
        {
            return;
        }

        Dat64ColumnSchema id = Column("Id");
        Dat64ColumnSchema character = Column("Character");
        Dat64ColumnSchema classNo = Column("ClassNo");
        Dat64ColumnSchema disabled = Column("Disabled");

        // The key doubles as the Id, so references by Id do not depend on the merged row order.
        if (!written.Contains(id.Offset))
        {
            state.Patcher.SetStringFresh(row, id.Offset, key);
        }

        // Rows start from a stock class ascendancy; detach and enable them unless the patch wrote these columns.
        if (!written.Contains(character.Offset))
        {
            Dat64TablePatcher.WriteForeignRow(row, character.Offset, null);
        }

        if (!written.Contains(classNo.Offset))
        {
            Dat64TablePatcher.WriteInt32(row, classNo.Offset, 0);
        }

        if (!written.Contains(disabled.Offset))
        {
            Dat64TablePatcher.WriteBool(row, disabled.Offset, false);
        }

        // Stock League* cells belong to the template's league variant, not to the new row.
        foreach (var (league, normal) in AscendancyAppendRules.LeagueDefaults)
        {
            Dat64ColumnSchema leagueColumn = Column(league);
            if (!written.Contains(leagueColumn.Offset))
            {
                state.Patcher.SetStringFresh(row, leagueColumn.Offset, ReadHashSource(state, row, normal));
            }
        }

        string rowId = ReadHashSource(state, row, "Id");
        if (!rowId.Equals(key, StringComparison.Ordinal))
        {
            throw AscendancyAppendRules.Error(modId, $"{state.Schema.Name} append '{key}' has Id '{rowId}'; the Id must equal the key.");
        }

        // EnforceUniqueColumnsOnAppend registers the Id afterwards; report a clash here with the table's code.
        if (state.UsedPrimaryIds.Contains(rowId))
        {
            throw AscendancyAppendRules.Error(
                modId, $"Duplicate {state.Schema.Name}.Id '{rowId}': a stock row or another append already uses it.");
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(character.Offset)) != Dat64Table.NullForeignRow ||
            BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(classNo.Offset)) != 0 || row[disabled.Offset] != 0)
        {
            throw AscendancyAppendRules.Error(modId, $"{state.Schema.Name} append '{key}' must have Character null, ClassNo 0 and Disabled false.");
        }

        foreach (string required in (ReadOnlySpan<string>)["Name", "BackgroundImage"])
        {
            if (string.IsNullOrWhiteSpace(ReadHashSource(state, row, required)))
            {
                throw AscendancyAppendRules.Error(modId, $"{state.Schema.Name} append '{key}' must set a non-empty {required}.");
            }
        }

        Dat64ColumnSchema Column(string name) =>
            state.Schema.TryResolveColumn(name, out Dat64ColumnSchema? column) && column is not null
                ? column
                : throw new InvalidOperationException(
                    $"{AscendancyAppendRules.DiagnosticCode}: The {state.Schema.Name} schema has no '{name}' column.");
    }

    /// <summary>Applies the <see cref="AscendancyArtAppendRules"/> default to an appended row and checks the result.</summary>
    private static void ApplyAscendancyArtRules(TableMergeState state, byte[] row, HashSet<int> written, string modId, string key)
    {
        if (!AscendancyArtAppendRules.IsAscendancyArtTable(state.Schema.Name))
        {
            return;
        }

        if (!state.Schema.TryResolveColumn("Id", out Dat64ColumnSchema? id) || id is null)
        {
            throw new InvalidOperationException(
                $"{AscendancyArtAppendRules.DiagnosticCode}: The {state.Schema.Name} schema has no 'Id' column.");
        }

        // The key doubles as the Id, which the host matches against the ascendancy id.
        if (!written.Contains(id.Offset))
        {
            state.Patcher.SetStringFresh(row, id.Offset, key);
        }

        string rowId = ReadHashSource(state, row, "Id");
        if (!rowId.Equals(key, StringComparison.Ordinal))
        {
            throw AscendancyArtAppendRules.Error(modId, $"{state.Schema.Name} append '{key}' has Id '{rowId}'; the Id must equal the key.");
        }

        if (state.UsedPrimaryIds.Contains(rowId))
        {
            throw AscendancyArtAppendRules.Error(
                modId, $"Duplicate {state.Schema.Name}.Id '{rowId}': a stock row or another append already uses it.");
        }

        foreach (string required in AscendancyArtAppendRules.RequiredColumns)
        {
            if (string.IsNullOrWhiteSpace(ReadHashSource(state, row, required)))
            {
                throw AscendancyArtAppendRules.Error(modId, $"{state.Schema.Name} append '{key}' must set a non-empty {required}.");
            }
        }
    }
}
