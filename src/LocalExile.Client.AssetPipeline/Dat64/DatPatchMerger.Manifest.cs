using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

public static partial class DatPatchMerger
{
    // Hash logical values rather than variable offsets. Cosmetic edits can move every later string and array.
    private static void AddContentDigests(TableMergeState state, Dat64Table table,
        SortedDictionary<string, ContentRowMapEntry> entries, IncrementalHash gameplay, IncrementalHash cosmetic,
        ref bool hasGameplay, ref bool hasCosmetic)
    {
        var schema = state.Schema;
        bool local = Dat64TableClassification.IsCosmeticOnlyTable(schema.Name);
        foreach (var (key, entry) in entries)
        {
            AddRow(local ? cosmetic : gameplay, entry.ModId, entry.RowIndex, key, schema.Columns);
            if (local) hasCosmetic = true;
            else hasGameplay = true;
        }
        foreach (var edit in state.Edits)
        {
            var columns = schema.Columns.Where(c => edit.Columns.Contains(c.Name, StringComparer.Ordinal));
            foreach (var group in columns.GroupBy(c => Dat64TableClassification.IsCosmeticOnlyModification(schema.Name, [c.Name])))
            {
                AddRow(group.Key ? cosmetic : gameplay, edit.ModId, edit.RowIndex, edit.Key, group.ToArray());
                if (group.Key) hasCosmetic = true;
                else hasGameplay = true;
            }
        }

        void AddRow(IncrementalHash hash, string mod, int row, string? key, IReadOnlyList<Dat64ColumnSchema> columns)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8);
            writer.Write(schema.Name);
            writer.Write(state.StockTable.RowCount);
            writer.Write(mod);
            writer.Write(row);
            writer.Write(key ?? string.Empty);
            writer.Write(columns.Count);
            foreach (var column in columns)
            {
                writer.Write(column.Name);
                var bytes = ColumnData(table, row, column);
                writer.Write(bytes.Length);
                if (column.Type == Dat64ColumnType.String)
                {
                    for (int i = 0; i < bytes.Length; i += 8)
                    {
                        writer.Write(table.ReadStringAtOffset(BinaryPrimitives.ReadUInt64LittleEndian(bytes[i..])));
                    }
                }
                else
                {
                    writer.Write(bytes);
                }
            }
            hash.AppendData(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        }
    }

    private static ReadOnlySpan<byte> ColumnData(Dat64Table table, int row, Dat64ColumnSchema column)
    {
        if (!column.IsArray) return table.GetRowSpan(row).Slice(column.Offset, column.Size);
        ulong count = table.ReadUInt64(row, column.Offset);
        ulong offset = table.ReadUInt64(row, column.Offset + 8);
        if (count == 0 || offset is 0xFEFEFEFE or 0xFEFEFEFEFEFEFEFE) return [];
        if (column.IsOpaqueArray)
        {
            throw new InvalidDataException($"Cannot read non-empty opaque array column '{column.Name}' at row {row} (count={count}).");
        }
        ulong elemSize = (ulong)column.ElementSize * (column.IsInterval ? 2UL : 1UL);
        if (elemSize == 0 || offset > (ulong)table.VariableSection.Length ||
            count > ((ulong)table.VariableSection.Length - offset) / elemSize)
        {
            throw new InvalidDataException($"Array bounds out of range in {column.Name} at row {row} (offset=0x{offset:X}, count={count}).");
        }
        return table.VariableSection.Span.Slice((int)offset, (int)(count * elemSize));
    }

    internal static bool IsLocalizedSibling(string path, string tableName)
    {
        string[] parts = path.Replace('\\', '/').Split('/');
        if (parts[0].Equals("Data", StringComparison.OrdinalIgnoreCase)) parts = parts[1..];
        if (parts.Length is < 1 or > 2) return false;
        if (parts.Length == 2)
        {
            string folder = parts[0];
            if (folder.Length == 0 || char.IsWhiteSpace(folder[0]) || char.IsWhiteSpace(folder[^1]) ||
                // Exclude Data/Balance/ (non-locale directory in PoE 2; PoE 1 3.29.3d has 9 locale folders under Data/ and no Data/Balance/).
                folder.Equals("Balance", StringComparison.OrdinalIgnoreCase) ||
                !folder.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' '))
            {
                return false;
            }
        }
        return parts[^1].Equals(tableName + ".datcl64", StringComparison.OrdinalIgnoreCase) ||
               (parts.Length == 2 && parts[^1].Equals(tableName + ".datc64", StringComparison.OrdinalIgnoreCase));
    }

    private static void SynchronizeSiblings(IDat64Source source, TableMergeState state, Dat64Table merged,
        SortedDictionary<string, byte[]> overlays, List<string> warnings, MergeOptions? options)
    {
        string name = state.Schema.Name;
        foreach (var (rawPath, bytes) in source.ReadLocalizedSiblings(name))
        {
            string path = rawPath.Replace('\\', '/');
            if (!IsLocalizedSibling(path, name)) throw new InvalidDataException($"Invalid localized path '{path}'.");
            path = path.StartsWith("Data/", StringComparison.OrdinalIgnoreCase)
                ? "Data/" + path[5..]
                : "Data/" + path;
            if (options?.SynchronizeLocalizedSiblings == false)
            {
                warnings.Add($"Skipped localized sibling '{path}'. Its row count may differ from {name}.");
                continue;
            }

            Dat64Table sibling = Dat64Table.Parse(bytes, path.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase));
            if (sibling.RowCount != state.StockTable.RowCount || sibling.RowStride != merged.RowStride)
            {
                throw new InvalidDataException($"Localized sibling '{path}' does not match the stock {name} row count and stride.");
            }

            var patcher = new Dat64TablePatcher(sibling);
            string[] pathParts = path.Split('/');
            string? siblingLocale = pathParts.Length == 3 &&
                DatLocaleMap.TryNormalizeLocale(pathParts[1], out string normalizedLocale)
                ? normalizedLocale
                : null;
            // Preserve translated stock cells unless the patch explicitly edits them. Rebase all new variable data.
            var edited = state.Edits.ToLookup(e => e.RowIndex);
            var siblingTouchedRows = new HashSet<int>(state.ModifiedRows);
            if (siblingLocale is not null)
            {
                foreach (var (rowIndex, byLocale) in state.LocalizedRowOverrides)
                {
                    if (rowIndex < sibling.RowCount && byLocale.ContainsKey(siblingLocale))
                    {
                        siblingTouchedRows.Add(rowIndex);
                    }
                }
            }

            foreach (int index in siblingTouchedRows
                .Concat(Enumerable.Range(state.StockTable.RowCount, merged.RowCount - state.StockTable.RowCount))
                .Distinct().Order())
            {
                bool append = index >= sibling.RowCount;
                byte[] row = append ? new byte[merged.RowStride] : patcher.CloneRow(index);
                Dictionary<int, string>? localizedCols = siblingLocale is not null &&
                    state.LocalizedRowOverrides.TryGetValue(index, out var byLocale) &&
                    byLocale.TryGetValue(siblingLocale, out var overrides)
                    ? overrides
                    : null;
                foreach (var col in state.Schema.Columns)
                {
                    string? localizedValue = null;
                    bool hasLocalizedOverride = localizedCols is not null &&
                        localizedCols.TryGetValue(col.Offset, out localizedValue);
                    if (!append && !hasLocalizedOverride &&
                        !edited[index].Any(e => e.Columns.Contains(col.Name, StringComparer.Ordinal)) &&
                        state.StockTable.GetRowSpan(index).Slice(col.Offset, col.Size).SequenceEqual(merged.GetRowSpan(index).Slice(col.Offset, col.Size)))
                    {
                        continue;
                    }

                    if (hasLocalizedOverride && col.Type == Dat64ColumnType.String && !col.IsArray)
                    {
                        patcher.SetStringFresh(row, col.Offset, localizedValue!);
                        continue;
                    }

                    var data = ColumnData(merged, index, col);
                    if (col.Type == Dat64ColumnType.String)
                    {
                        var values = new string[data.Length / 8];
                        for (int i = 0; i < values.Length; i++)
                        {
                            values[i] = merged.ReadStringAtOffset(BinaryPrimitives.ReadUInt64LittleEndian(data[(i * 8)..]));
                        }
                        if (!col.IsArray)
                        {
                            for (int i = 0; i < values.Length; i++) patcher.SetStringFresh(row, col.Offset + i * 8, values[i]);
                        }
                        else if (col.IsInterval) patcher.SetStringIntervalArray(row, col.Offset, values);
                        else patcher.SetStringArray(row, col.Offset, values);
                    }
                    else if (col.IsArray)
                    {
                        patcher.SetRawArray(row, col.Offset, data, data.IsEmpty ? 0 : merged.ReadUInt64(index, col.Offset));
                    }
                    else data.CopyTo(row.AsSpan(col.Offset));
                }
                if (append) patcher.AppendRow(row);
                else patcher.UpdateRow(index, row);
            }
            var result = patcher.BuildAndVerify();
            VerifyNoPointerArrayAliasing(state.Schema, result, sibling.RowCount, siblingTouchedRows);
            if (!overlays.TryAdd(path, result.Serialize()))
            {
                throw new InvalidDataException($"Duplicate localized sibling path '{path}' for table '{name}'.");
            }
        }
    }

    private static Dictionary<string, Dictionary<int, string>> ValidateLocalizedFieldsOrThrow(
        Dat64TableSchema schema,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>>? localizedFields,
        string modId,
        string entryContext) =>
        DatLocaleMap.ValidateAndNormalize(
            schema,
            localizedFields,
            modId,
            entryContext,
            (_, message) => throw new InvalidDataException(message));

    private static string? ResolveEffectivePrimaryLocale(
        IDat64Source source,
        Dat64SchemaRegistry registry,
        Dictionary<string, TableMergeState> tableStates,
        Dictionary<string, Dat64Table> auxReadTables,
        MergeOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(options.PreferredPrimaryLocale))
        {
            if (!DatLocaleMap.TryNormalizeLocale(options.PreferredPrimaryLocale, out string canonical))
            {
                throw new InvalidDataException(
                    $"Invalid or unsupported PreferredPrimaryLocale '{options.PreferredPrimaryLocale}'.");
            }

            return canonical.Equals(DatLocaleMap.English, StringComparison.OrdinalIgnoreCase)
                ? null
                : canonical;
        }

        if (!options.DetectPrimaryLocaleFromStock)
        {
            return null;
        }

        if (!registry.TryGetTable("BaseItemTypes", out Dat64TableSchema? bitSchema) ||
            bitSchema is null ||
            bitSchema.PrimaryIdColumn is not { } idCol ||
            !bitSchema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol) ||
            nameCol is not { Type: Dat64ColumnType.String, IsArray: false })
        {
            return null;
        }

        Dat64Table? stockBit = null;
        if (tableStates.TryGetValue("BaseItemTypes", out TableMergeState? bitState))
        {
            stockBit = bitState.StockTable;
        }
        else if (auxReadTables.TryGetValue("BaseItemTypes", out Dat64Table? cached))
        {
            stockBit = cached;
        }
        else if (source.TryReadTable("BaseItemTypes", out byte[] rawBytes))
        {
            stockBit = Dat64Table.Parse(rawBytes);
            auxReadTables["BaseItemTypes"] = stockBit;
        }

        if (stockBit is null || stockBit.RowStride != bitSchema.RowStride)
        {
            return null;
        }

        for (int r = 0; r < stockBit.RowCount; r++)
        {
            if (stockBit.ReadString(r, idCol.Offset).Equals(DatLocaleMap.ChaosOrbStockId, StringComparison.Ordinal))
            {
                string chaosName = stockBit.ReadString(r, nameCol.Offset);
                if (DatLocaleMap.TryDetectLocaleFromCurrencyName(chaosName, out string detected) &&
                    !detected.Equals(DatLocaleMap.English, StringComparison.OrdinalIgnoreCase))
                {
                    return detected;
                }

                break;
            }
        }

        return null;
    }

    private static Dat64Table ApplyPrimaryTableLocalization(
        TableMergeState state,
        Dat64Table canonicalTable,
        string primaryLocale)
    {
        if (state.LocalizedRowOverrides.Count == 0)
        {
            return canonicalTable;
        }

        Dat64TablePatcher? patcher = null;
        var localizedRows = new HashSet<int>();
        foreach (int rowIndex in state.LocalizedRowOverrides.Keys.Order())
        {
            if (!state.LocalizedRowOverrides[rowIndex].TryGetValue(primaryLocale, out var colOverrides) ||
                colOverrides.Count == 0)
            {
                continue;
            }

            patcher ??= new Dat64TablePatcher(canonicalTable);
            byte[] row = patcher.CloneRow(rowIndex);
            foreach (var (offset, value) in colOverrides.OrderBy(kv => kv.Key))
            {
                patcher.SetStringFresh(row, offset, value);
            }

            patcher.UpdateRow(rowIndex, row);
            localizedRows.Add(rowIndex);
        }

        if (patcher is null)
        {
            return canonicalTable;
        }

        Dat64Table localized = patcher.BuildAndVerify();
        VerifyNoPointerArrayAliasing(state.Schema, localized, state.StockTable.RowCount, localizedRows);
        return localized;
    }
}
