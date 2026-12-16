using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

public static partial class DatPatchMerger
{
    private static Dat64ColumnSchema RequireKeyColumn(Dat64TableSchema schema, string name)
    {
        if (!schema.TryResolveColumn(name, out var column) || column is null || column.IsArray || column.IsInterval ||
            column.Type is Dat64ColumnType.F32 or Dat64ColumnType.F64 or Dat64ColumnType.Bool)
        {
            throw new InvalidOperationException($"Expected a string or integer key column '{schema.Name}.{name}'.");
        }
        return column;
    }

    private static string KeyValue(Dat64ColumnSchema column, ReadOnlySpan<byte> row, Func<ulong, string> readString)
    {
        var bytes = row[column.Offset..];
        if (column.Type == Dat64ColumnType.String)
        {
            return readString(BinaryPrimitives.ReadUInt64LittleEndian(bytes));
        }

        decimal number = column.Type switch
        {
            Dat64ColumnType.I8 => (sbyte)bytes[0],
            Dat64ColumnType.U8 => bytes[0],
            Dat64ColumnType.I16 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
            Dat64ColumnType.U16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
            Dat64ColumnType.I32 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
            Dat64ColumnType.U32 or Dat64ColumnType.EnumRow => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
            Dat64ColumnType.I64 => BinaryPrimitives.ReadInt64LittleEndian(bytes),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        };
        return number.ToString(CultureInfo.InvariantCulture);
    }

    private static int ResolvePredicates(Dat64TableSchema schema, Dat64Table stock, TableMergeState? state,
        string predicates, string modId, string context, Dictionary<(string Table, string Key), ReservedRow> symbols,
        LookupResolutionContext? lookupContext = null)
    {
        if (stock.RowStride != schema.RowStride)
        {
            throw new InvalidOperationException($"Stride mismatch on lookup table '{schema.Name}'.");
        }

        var filters = new Dictionary<Dat64ColumnSchema, string>();
        foreach (string part in SplitEscaped(predicates, '&'))
        {
            int split = IndexOfUnescaped(part, '=');
            if (split <= 0)
            {
                throw new InvalidOperationException($"Malformed $lookup predicate '{part}' in mod '{modId}'.");
            }
            var col = RequireKeyColumn(schema, UnescapePredicateToken(part[..split].Trim()));
            string value = UnescapePredicateToken(TrimUnescaped(part[(split + 1)..]));
            if (TryResolveSymbolicRef(value, modId, context, symbols, out var target))
            {
                if (col.ReferenceTable is { } reference && !reference.Equals(target.Table, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Cross-table reference type mismatch for {schema.Name}.{col.Name} in '{modId}'.");
                }
                value = target.RowIndex.ToString(CultureInfo.InvariantCulture);
            }
            if (col.Type != Dat64ColumnType.String)
            {
                if (!TryFormatKeyScalar(col, value, out string? formatted))
                {
                    throw new InvalidOperationException($"Expected an integer or $ref for {schema.Name}.{col.Name} in '{modId}'.");
                }
                value = formatted;
            }
            if (!filters.TryAdd(col, value))
            {
                throw new InvalidOperationException($"Duplicate lookup column {schema.Name}.{col.Name} in '{modId}'.");
            }
        }

        int found = -1;
        Func<ulong, string> reader = state is null ? stock.ReadStringAtOffset : state.Patcher.ReadStringAtOffset;
        for (int r = 0; r < (state?.Patcher.RowCount ?? stock.RowCount); r++)
        {
            var row = state is null ? stock.GetRowSpan(r) : state.Patcher.GetFixedRowSpan(r);
            bool match = true;
            foreach (var (column, expected) in filters)
            {
                if (!string.Equals(KeyValue(column, row, reader), expected, StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match) RecordMatch(r);
        }

        // Include explicitly keyed forward appends without changing reservation or application order.
        if (state is not null)
        {
            for (int r = state.Patcher.RowCount; r < state.NextReservedRowIndex; r++)
            {
                var entry = state.ReservedAppends[r - stock.RowCount];
                if (filters.All(pair => MatchesReserved(entry, pair.Key, pair.Value))) RecordMatch(r);
            }
        }

        return found >= 0 ? found : throw new InvalidOperationException($"Unresolved $lookup:{schema.Name}:{predicates} in mod '{modId}'.");

        bool MatchesReserved(DatAppendEntry entry, Dat64ColumnSchema column, string expected)
        {
            foreach (var (key, field) in entry.Fields)
            {
                if (!schema.TryResolveColumn(key, out var resolved) || resolved != column) continue;
                string? actual = FormatReservedField(column, field, modId, context, symbols, lookupContext);
                return actual is not null && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
            }
            int? template = entry.CloneFromRow;
            if (!template.HasValue && entry.CloneFromId is { } id &&
                state!.StockRowByPrimaryId.TryGetValue(id, out int stockIndex))
            {
                template = ResolveIndexedStockId(stockIndex, schema.Name, id, IsNodeTable(schema.Name));
            }
            if (template is >= 0 && template < stock.RowCount)
            {
                return string.Equals(expected, KeyValue(column, state!.Patcher.GetFixedRowSpan(template.Value), reader), StringComparison.OrdinalIgnoreCase);
            }
            if (!entry.CloneFromRow.HasValue && string.IsNullOrWhiteSpace(entry.CloneFromId))
            {
                string defaultVal = column.Type switch
                {
                    Dat64ColumnType.String => string.Empty,
                    Dat64ColumnType.Row or Dat64ColumnType.ForeignRow => Dat64Table.NullForeignRow.ToString(CultureInfo.InvariantCulture),
                    Dat64ColumnType.EnumRow => Dat64Table.NullEnumRow.ToString(CultureInfo.InvariantCulture),
                    _ => "0",
                };
                return string.Equals(expected, defaultVal, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        void RecordMatch(int r)
        {
            if (found >= 0)
            {
                throw new InvalidOperationException($"Ambiguous $lookup:{schema.Name}:{predicates} in mod '{modId}'.");
            }
            found = r;
        }
    }

    private static void ValidateMergedRows(TableMergeState state, Dat64Table table)
    {
        var schema = state.Schema;
        var changed = state.ModifiedRows.Concat(Enumerable.Range(state.StockTable.RowCount, table.RowCount - state.StockTable.RowCount));
        foreach (var (left, right) in Dat64TablePolicy.ParallelArrays)
        {
            if (!schema.TryResolveColumn(left, out var a) || a is not { IsArray: true } ||
                !schema.TryResolveColumn(right, out var b) || b is not { IsArray: true }) continue;
            foreach (int r in changed)
            {
                if (table.ReadUInt64(r, a.Offset) != table.ReadUInt64(r, b.Offset))
                {
                    throw new InvalidOperationException($"{schema.Name}[{r}] parallel arrays {left} and {right} must have equal lengths.");
                }
            }
        }
        if (schema.TryResolveColumn("StatInterpolations", out var interpCol) && interpCol is { IsArray: true } &&
            schema.TryResolveColumn("FloatStats", out var floatCol) && floatCol is { IsArray: true } &&
            schema.TryResolveColumn("AdditionalStats", out var addCol) && addCol is { IsArray: true })
        {
            foreach (int r in changed)
            {
                ulong interpLen = table.ReadUInt64(r, interpCol.Offset);
                ulong expectedLen = table.ReadUInt64(r, floatCol.Offset) + table.ReadUInt64(r, addCol.Offset);
                if (interpLen != expectedLen)
                {
                    throw new InvalidOperationException(
                        $"{schema.Name}[{r}].StatInterpolations length ({interpLen}) must equal FloatStats + AdditionalStats ({expectedLen}).");
                }
            }
        }
        foreach (var (name, limit) in schema.Policy.ArrayMaxLengths)
        {
            if (!schema.TryResolveColumn(name, out var column) || column is not { IsArray: true }) continue;
            foreach (int r in changed)
            {
                if (table.ReadUInt64(r, column.Offset) > (ulong)limit)
                {
                    throw new InvalidOperationException($"{schema.Name}[{r}].{name} exceeds maximum length {limit}.");
                }
            }
        }

        if (schema.CompositeUniqueColumns.Count == 0) return;
        var first = RequireKeyColumn(schema, schema.CompositeUniqueColumns[0]);
        var second = RequireKeyColumn(schema, schema.CompositeUniqueColumns[1]);
        var keys = new Dictionary<(string Table, string Key), int>(table.RowCount, TupleKeyComparer.Instance);
        Func<ulong, string> reader = table.ReadStringAtOffset;
        for (int row = 0; row < table.RowCount; row++)
        {
            var bytes = table.GetRowSpan(row);
            var tuple = (KeyValue(first, bytes, reader), KeyValue(second, bytes, reader));
            if (!keys.TryAdd(tuple, row))
            {
                int prior = keys[tuple];
                throw new InvalidOperationException($"Duplicate composite key {schema.Name} ({first.Name}={tuple.Item1}, {second.Name}={tuple.Item2}) " +
                    $"on row {prior} ({Owner(prior)}) and row {row} ({Owner(row)}).");
            }
        }

        string Owner(int row)
        {
            var mods = state.Edits.Where(e => e.RowIndex == row).Select(e => e.ModId)
                .Concat(state.RowMapEntries.Values.Where(e => e.RowIndex == row).Select(e => e.ModId)).Distinct();
            return string.Join(", ", mods.DefaultIfEmpty("stock"));
        }
    }

    private static List<string> SplitEscaped(string text, char separator)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder(text.Length);
        bool escape = false;
        foreach (char ch in text)
        {
            if (escape)
            {
                current.Append('\\').Append(ch);
                escape = false;
            }
            else if (ch == '\\')
            {
                escape = true;
            }
            else if (ch == separator)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        if (escape) current.Append('\\');
        result.Add(current.ToString());
        return result;
    }

    private static int IndexOfUnescaped(string text, char needle)
    {
        bool escape = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (escape) { escape = false; continue; }
            if (ch == '\\') { escape = true; continue; }
            if (ch == needle) return i;
        }
        return -1;
    }

    private static string UnescapePredicateToken(string token)
    {
        if (!token.Contains('\\', StringComparison.Ordinal)) return token;
        var sb = new System.Text.StringBuilder(token.Length);
        bool escape = false;
        foreach (char ch in token)
        {
            if (escape) { sb.Append(ch); escape = false; }
            else if (ch == '\\') escape = true;
            else sb.Append(ch);
        }
        if (escape) sb.Append('\\');
        return sb.ToString();
    }

    private static string TrimUnescaped(string raw)
    {
        int start = 0;
        while (start < raw.Length && char.IsWhiteSpace(raw[start])) start++;
        int end = raw.Length - 1;
        while (end >= start && char.IsWhiteSpace(raw[end]))
        {
            int backslashes = 0;
            for (int j = end - 1; j >= start && raw[j] == '\\'; j--) backslashes++;
            if ((backslashes & 1) == 1) break;
            end--;
        }
        return start <= end ? raw[start..(end + 1)] : string.Empty;
    }

    private static bool TryFormatKeyScalar(Dat64ColumnSchema column, string raw, out string formatted)
    {
        formatted = string.Empty;
        if (column.Type is Dat64ColumnType.I8 or Dat64ColumnType.I16 or Dat64ColumnType.I32 or Dat64ColumnType.I64)
        {
            if (TryParseHexOrInt64(raw, out long signed))
            {
                formatted = signed.ToString(CultureInfo.InvariantCulture);
                return true;
            }
            return false;
        }
        if (column.Type is Dat64ColumnType.Row or Dat64ColumnType.ForeignRow && TryParseHexOrInt64(raw, out long rowSigned) && rowSigned < 0)
        {
            formatted = Dat64Table.NullForeignRow.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (column.Type == Dat64ColumnType.EnumRow && TryParseHexOrInt64(raw, out long enumSigned) && enumSigned < 0)
        {
            formatted = Dat64Table.NullEnumRow.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (TryParseHexOrUInt64(raw, out ulong unsigned))
        {
            formatted = unsigned.ToString(CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    private static string? FormatReservedField(Dat64ColumnSchema column, JsonElement field, string modId, string context,
        Dictionary<(string Table, string Key), ReservedRow> symbols, LookupResolutionContext? lookupContext)
    {
        if (column.Type == Dat64ColumnType.String)
        {
            return field.ValueKind == JsonValueKind.String ? field.GetString() ?? string.Empty : field.ToString();
        }
        if (field.ValueKind == JsonValueKind.Null)
        {
            return column.Type switch
            {
                Dat64ColumnType.Row or Dat64ColumnType.ForeignRow => Dat64Table.NullForeignRow.ToString(CultureInfo.InvariantCulture),
                Dat64ColumnType.EnumRow => Dat64Table.NullEnumRow.ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        if (field.ValueKind == JsonValueKind.String)
        {
            string raw = field.GetString() ?? string.Empty;
            if (TryResolveSymbolicRef(raw, modId, context, symbols, out var target))
            {
                return target.RowIndex.ToString(CultureInfo.InvariantCulture);
            }
            if (lookupContext is not null && raw.StartsWith(LookupPrefix, StringComparison.OrdinalIgnoreCase) &&
                TryResolveStockLookup(raw, column.ReferenceTable, modId, context, lookupContext, out int lookupRow))
            {
                return lookupRow.ToString(CultureInfo.InvariantCulture);
            }
            return TryFormatKeyScalar(column, raw, out string formatted) ? formatted : raw;
        }
        return TryFormatKeyScalar(column, field.ToString(), out string num) ? num : field.ToString();
    }
}
