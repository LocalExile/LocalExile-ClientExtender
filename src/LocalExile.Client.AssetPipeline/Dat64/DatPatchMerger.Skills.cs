using System.Buffers.Binary;

namespace LocalExile.Client.AssetPipeline.Dat64;

public static partial class DatPatchMerger
{
    private static void AlignProjectileVariant(TableMergeState state, byte[] row, int index, string mod)
    {
        if (!state.Schema.TryResolveColumn("Variants", out var names) || names is not { IsStringArray: true })
            throw new InvalidOperationException("SkillArtVariations requires a Variants string array.");
        var values = state.Patcher.ReadStringArrayFromRow(row, names.Offset);
        if (index < values.Length - 1 || index >= ushort.MaxValue)
            throw new InvalidOperationException($"Projectile variant {index} cannot be added after {values.Length - 1} names in '{mod}'.");
        if (index == values.Length - 1) return;

        // Stock families can have unnamed numeric variants (e.g. caustic_arrow has a projectile at slot 5).
        // Preserve their indices and give only the requested slot a name.
        var aligned = new string[index + 1];
        Array.Fill(aligned, string.Empty);
        Array.Copy(values, aligned, values.Length - 1);
        aligned[index] = values[^1];
        state.Patcher.SetStringArray(row, names.Offset, aligned);
    }

    private static void ApplySkillRules(TableMergeState state, byte[] row, HashSet<int> written,
        LookupResolutionContext lookup, string modId, string context, bool append)
    {
        var schema = state.Schema;
        var policy = schema.Policy;
        if (policy.EnumColumn is { } name)
        {
            var column = RequireKeyColumn(schema, name);
            int value = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(column.Offset));
            if (!policy.AllowsEnum(value))
                throw new InvalidOperationException($"{schema.Name}.{name} must be {policy.EnumBounds}, got {value} ({modId}, {context}).");
        }

        if (schema.Name.Equals("ActiveSkills", StringComparison.OrdinalIgnoreCase) &&
            schema.TryResolveColumn("ActionType", out var action) && action is not null &&
            (append || written.Contains(action.Offset)))
        {
            ulong index = BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(action.Offset));
            if (index == Dat64Table.NullForeignRow || index == 0xFEFEFEFEUL)
                throw new InvalidOperationException($"ActiveSkills.ActionType cannot be null ({modId}, {context}).");
            if (!lookup.IsKnownRow("ActionTypes", index, stockOnly: false))
                throw new InvalidOperationException($"Invalid stock row index {index} for ActiveSkills.ActionType ({modId}, {context}).");
        }

        if (schema.Name.Equals("SkillArtVariations", StringComparison.OrdinalIgnoreCase) &&
            schema.TryResolveColumn("Variants", out var variants) && variants is { IsStringArray: true } &&
            schema.TryResolveColumn("__col7", out var hashes) && hashes is { IsArray: true } &&
            (written.Contains(variants.Offset) || written.Contains(hashes.Offset)))
        {
            var folded = state.Patcher.ReadStringArrayFromRow(row, variants.Offset).Select(PoeHashing.Hash16ActionFold).ToArray();
            if (written.Contains(hashes.Offset))
            {
                bool matches = hashes.Type == Dat64ColumnType.U16
                    ? state.Patcher.ReadUInt16ArrayFromRow(row, hashes.Offset).SequenceEqual(folded)
                    : state.Patcher.ReadInt32ArrayFromRow(row, hashes.Offset).SequenceEqual(Array.ConvertAll(folded, static x => (int)x));
                if (!matches)
                    throw new InvalidOperationException($"SkillArtVariations.__col7 must match Hash16ActionFold(Variants) ({modId}, {context}).");
            }
            else
            {
                // Stock 3.29 stores each folded 16-bit value in a four-byte slot.
                if (hashes.Type == Dat64ColumnType.U16) state.Patcher.SetUInt16Array(row, hashes.Offset, folded);
                else state.Patcher.SetInt32Array(row, hashes.Offset, Array.ConvertAll(folded, x => (int)x));
                written.Add(hashes.Offset);
            }
        }

        if (schema.Name.Equals("GrantedEffects", StringComparison.OrdinalIgnoreCase) &&
            schema.Hash32Column is { } hash && schema.PrimaryIdColumn is { } id &&
            (written.Contains(hash.Offset) || (!append && written.Contains(id.Offset))))
        {
            uint expected = PoeHashing.Hash32Content(ReadHashSource(state, row, id.Name));
            if (written.Contains(hash.Offset) && BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(hash.Offset)) != expected)
                throw new InvalidOperationException($"GrantedEffects.HASH32 must use Murmur2Utf8SeedC58F1A7B ({modId}, {context}).");
            Dat64TablePatcher.WriteUInt32(row, hash.Offset, expected);
            written.Add(hash.Offset);
        }
    }
}
