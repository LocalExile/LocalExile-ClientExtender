using System.Buffers.Binary;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Read-only runtime <c>.datc64</c>, <c>ClientStrings</c>, and PoE language lookup service backed by
/// <see cref="IFileOverlayService"/> and the embedded 3.29 <c>poe-3.29-dat-schema.json</c>.
/// </summary>
public sealed class DatTableService : IDatTableService
{
    private const string EmbeddedSchemaResourceName = "LocalExile.Client.Host.Schemas.poe-3.29-dat-schema.json";
    private const ulong Sentinel = 0xBBBB_BBBB_BBBB_BBBBUL;
    private const ulong NullForeignRow = 0xFEFE_FEFE_FEFE_FEFEUL;
    private const uint NullEnumRow = 0xFEFE_FEFEu;
    private const int SentinelLength = 8;

    private sealed class SchemaTableModel
    {
        private readonly Dictionary<string, DatColumnInfo> _byName;
        private readonly Dictionary<int, DatColumnInfo> _byOffset;

        public DatTableSchemaInfo PublicInfo { get; }
        public int ValidFor { get; }
        public DatColumnInfo? PrimaryIdColumn { get; }

        public SchemaTableModel(string name, int validFor, IReadOnlyList<DatColumnInfo> columns)
        {
            ValidFor = validFor;
            _byName = new Dictionary<string, DatColumnInfo>(columns.Count * 2, StringComparer.OrdinalIgnoreCase);
            _byOffset = new Dictionary<int, DatColumnInfo>(columns.Count);
            int stride = 0;
            DatColumnInfo? primaryId = null;

            foreach (DatColumnInfo col in columns)
            {
                _byName.TryAdd(col.Name, col);
                _byName.TryAdd($"__col{col.Index}", col);
                _byOffset.TryAdd(col.Offset, col);
                stride = Math.Max(stride, col.Offset + col.Size);

                if (primaryId is null && col.IsUnique && !col.IsArray && col.Type == DatColumnType.String)
                {
                    primaryId = col;
                }
            }

            primaryId ??= columns.FirstOrDefault(c =>
                !c.IsArray && c.Type == DatColumnType.String &&
                (c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) ||
                 c.Name.Equals("Name", StringComparison.OrdinalIgnoreCase) ||
                 c.Name.Equals("Text", StringComparison.OrdinalIgnoreCase)));

            PrimaryIdColumn = primaryId;
            PublicInfo = new DatTableSchemaInfo(name, stride, columns, primaryId?.Name);
        }

        public bool TryResolveColumn(string nameOrOffset, out DatColumnInfo? column)
        {
            if (string.IsNullOrWhiteSpace(nameOrOffset))
            {
                column = null;
                return false;
            }

            string trimmed = nameOrOffset.Trim();
            if (_byName.TryGetValue(trimmed, out column))
            {
                return true;
            }

            ReadOnlySpan<char> span = trimmed.AsSpan();
            if (span.StartsWith("@", StringComparison.Ordinal))
            {
                span = span[1..];
            }
            else if (span.StartsWith("offset:", StringComparison.OrdinalIgnoreCase))
            {
                span = span["offset:".Length..];
            }
            else
            {
                column = null;
                return false;
            }

            if (int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out int byteOffset) &&
                _byOffset.TryGetValue(byteOffset, out column))
            {
                return true;
            }

            column = null;
            return false;
        }
    }

    private sealed class RuntimeDatRow(RuntimeDatTable table, int rowIndex) : IDatRow
    {
        public int RowIndex => rowIndex;
        public string TableName => table.Name;

        public bool TryGetValue(string columnName, out object? value) =>
            table.TryReadColumnValue(rowIndex, columnName, out value);

        public object? GetValue(string columnName) =>
            table.TryReadColumnValue(rowIndex, columnName, out object? val) ? val : null;

        public string GetString(string columnName, string defaultValue = "") =>
            table.TryReadColumnValue(rowIndex, columnName, out object? val) && val is string s
                ? s
                : val?.ToString() ?? defaultValue;

        public int GetInt32(string columnName, int defaultValue = 0)
        {
            if (!table.TryReadColumnValue(rowIndex, columnName, out object? val) || val is null)
            {
                return defaultValue;
            }

            return val switch
            {
                int i => i,
                uint u => unchecked((int)u),
                short s => s,
                ushort us => us,
                sbyte sb => sb,
                byte b => b,
                long l => unchecked((int)l),
                ulong ul => unchecked((int)ul),
                float f => (int)f,
                double d => (int)d,
                bool bo => bo ? 1 : 0,
                _ => defaultValue,
            };
        }

        public uint GetUInt32(string columnName, uint defaultValue = 0)
        {
            if (!table.TryReadColumnValue(rowIndex, columnName, out object? val) || val is null)
            {
                return defaultValue;
            }

            return val switch
            {
                uint u => u,
                int i => unchecked((uint)i),
                ushort us => us,
                short s => unchecked((uint)s),
                byte b => b,
                ulong ul => unchecked((uint)ul),
                long l => unchecked((uint)l),
                _ => defaultValue,
            };
        }

        public long GetInt64(string columnName, long defaultValue = 0)
        {
            if (!table.TryReadColumnValue(rowIndex, columnName, out object? val) || val is null)
            {
                return defaultValue;
            }

            return val switch
            {
                long l => l,
                ulong ul => unchecked((long)ul),
                int i => i,
                uint u => u,
                short s => s,
                ushort us => us,
                byte b => b,
                sbyte sb => sb,
                _ => defaultValue,
            };
        }

        public float GetSingle(string columnName, float defaultValue = 0f)
        {
            if (!table.TryReadColumnValue(rowIndex, columnName, out object? val) || val is null)
            {
                return defaultValue;
            }

            return val switch
            {
                float f => f,
                double d => (float)d,
                int i => i,
                uint u => u,
                long l => l,
                _ => defaultValue,
            };
        }

        public bool GetBool(string columnName, bool defaultValue = false)
        {
            if (!table.TryReadColumnValue(rowIndex, columnName, out object? val) || val is null)
            {
                return defaultValue;
            }

            return val switch
            {
                bool b => b,
                byte by => by != 0,
                int i => i != 0,
                _ => defaultValue,
            };
        }

        public ulong? GetForeignRow(string columnName)
        {
            if (!table.TryReadColumnValue(rowIndex, columnName, out object? val) || val is null)
            {
                return null;
            }

            return val switch
            {
                ulong ul => ul,
                long l when l >= 0 => (ulong)l,
                uint u => u,
                int i when i >= 0 => (ulong)i,
                _ => null,
            };
        }

        public IReadOnlyList<string> GetStringArray(string columnName) =>
            table.TryReadColumnValue(rowIndex, columnName, out object? val) && val is IReadOnlyList<string> arr ? arr : [];

        public IReadOnlyList<int> GetInt32Array(string columnName) =>
            table.TryReadColumnValue(rowIndex, columnName, out object? val) && val is IReadOnlyList<int> arr ? arr : [];

        public IReadOnlyList<ulong> GetForeignRowArray(string columnName) =>
            table.TryReadColumnValue(rowIndex, columnName, out object? val) && val is IReadOnlyList<ulong> arr ? arr : [];

        public (int Min, int Max) GetInt32Interval(string columnName) =>
            table.TryReadInt32Interval(rowIndex, columnName);
    }

    private sealed class LazyRowList(RuntimeDatTable table) : IReadOnlyList<IDatRow>
    {
        public int Count => table.RowCount;
        public IDatRow this[int index] => table.GetRow(index);

        public IEnumerator<IDatRow> GetEnumerator()
        {
            for (int i = 0; i < table.RowCount; i++)
            {
                yield return table.GetRow(i);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class RuntimeDatTable : IDatTable
    {
        private readonly byte[] _fixedRows;
        private readonly byte[] _variableSection;
        private readonly SchemaTableModel? _schemaModel;
        private readonly Lock _indexGate = new();
        private Dictionary<string, int>? _primaryIdIndex;

        public string Name { get; }
        public string Language { get; }
        public int RowCount { get; }
        public int RowStride { get; }
        public DatTableSchemaInfo? Schema => _schemaModel?.PublicInfo;
        public IReadOnlyList<IDatRow> Rows { get; }

        public RuntimeDatTable(string name, string language, int rowCount, int rowStride, byte[] fixedRows, byte[] variableSection, SchemaTableModel? schemaModel)
        {
            Name = name;
            Language = language;
            RowCount = rowCount;
            RowStride = rowStride;
            _fixedRows = fixedRows;
            _variableSection = variableSection;
            _schemaModel = schemaModel;
            Rows = new LazyRowList(this);
        }

        public IDatRow GetRow(int rowIndex)
        {
            if ((uint)rowIndex >= (uint)RowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} out of range [0, {RowCount}) for table '{Name}'.");
            }

            return new RuntimeDatRow(this, rowIndex);
        }

        public IDatRow? FindById(string id)
        {
            if (string.IsNullOrEmpty(id) || _schemaModel?.PrimaryIdColumn is null || RowCount == 0)
            {
                return null;
            }

            Dictionary<string, int> index = GetOrBuildPrimaryIdIndex();
            return index.TryGetValue(id, out int rowIdx) ? GetRow(rowIdx) : null;
        }

        public IDatRow? FindFirst(string columnName, string value, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
        {
            if (string.IsNullOrWhiteSpace(columnName) || _schemaModel is null ||
                !_schemaModel.TryResolveColumn(columnName, out DatColumnInfo? col) || col is null ||
                col.IsArray || col.Type != DatColumnType.String)
            {
                return null;
            }

            for (int r = 0; r < RowCount; r++)
            {
                if (col.Offset + 8 > RowStride)
                {
                    return null;
                }

                string cell = ReadStringAtRow(r, col.Offset);
                if (string.Equals(cell, value, comparison))
                {
                    return GetRow(r);
                }
            }

            return null;
        }

        internal bool TryReadColumnValue(int rowIndex, string columnName, out object? value)
        {
            value = null;
            if (_schemaModel is null || !_schemaModel.TryResolveColumn(columnName, out DatColumnInfo? col) || col is null)
            {
                return false;
            }

            if ((uint)rowIndex >= (uint)RowCount || col.Offset + col.Size > RowStride)
            {
                return false;
            }

            ReadOnlySpan<byte> row = _fixedRows.AsSpan(rowIndex * RowStride, RowStride);
            int off = col.Offset;

            if (col.IsArray)
            {
                ulong count = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(off, 8));
                ulong varOff = BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(off + 8, 8));
                value = ReadArrayValue(col.Type, count, varOff);
                return true;
            }

            if (col.IsInterval)
            {
                int elemSize = col.Size / 2;
                object? min = ReadScalarValue(row, col.Type, off);
                object? max = ReadScalarValue(row, col.Type, off + elemSize);
                value = (min, max);
                return true;
            }

            value = ReadScalarValue(row, col.Type, off);
            return true;
        }

        internal (int Min, int Max) TryReadInt32Interval(int rowIndex, string columnName)
        {
            if (_schemaModel is null || !_schemaModel.TryResolveColumn(columnName, out DatColumnInfo? col) || col is null ||
                (uint)rowIndex >= (uint)RowCount || col.Offset + col.Size > RowStride)
            {
                return (0, 0);
            }

            ReadOnlySpan<byte> row = _fixedRows.AsSpan(rowIndex * RowStride, RowStride);
            if (col.IsArray)
            {
                return (0, 0);
            }

            if (col.IsInterval)
            {
                if (col.Size >= 8 && col.Type is DatColumnType.I32 or DatColumnType.U32 or DatColumnType.EnumRow)
                {
                    int min = BinaryPrimitives.ReadInt32LittleEndian(row.Slice(col.Offset, 4));
                    int max = BinaryPrimitives.ReadInt32LittleEndian(row.Slice(col.Offset + 4, 4));
                    return (min, max);
                }

                int elemSize = col.Size / 2;
                if (elemSize > 0 && col.Offset + (elemSize * 2) <= RowStride)
                {
                    int min = ConvertScalarToInt32(ReadScalarValue(row, col.Type, col.Offset));
                    int max = ConvertScalarToInt32(ReadScalarValue(row, col.Type, col.Offset + elemSize));
                    return (min, max);
                }

                return (0, 0);
            }

            int single = ConvertScalarToInt32(ReadScalarValue(row, col.Type, col.Offset));
            return (single, single);
        }

        private static int ConvertScalarToInt32(object? value) => value switch
        {
            int i => i,
            uint u => unchecked((int)u),
            short s => s,
            ushort us => us,
            sbyte sb => sb,
            byte b => b,
            bool bl => bl ? 1 : 0,
            long l => unchecked((int)l),
            ulong ul => unchecked((int)ul),
            float f => (int)f,
            double d => (int)d,
            _ => 0,
        };

        private object? ReadScalarValue(ReadOnlySpan<byte> row, DatColumnType type, int offset) => type switch
        {
            DatColumnType.Bool => row[offset] != 0,
            DatColumnType.I8 => unchecked((sbyte)row[offset]),
            DatColumnType.U8 => row[offset],
            DatColumnType.I16 => BinaryPrimitives.ReadInt16LittleEndian(row.Slice(offset, 2)),
            DatColumnType.U16 => BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset, 2)),
            DatColumnType.I32 => BinaryPrimitives.ReadInt32LittleEndian(row.Slice(offset, 4)),
            DatColumnType.U32 => BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(offset, 4)),
            DatColumnType.I64 => BinaryPrimitives.ReadInt64LittleEndian(row.Slice(offset, 8)),
            DatColumnType.U64 => BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(offset, 8)),
            DatColumnType.F32 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(row.Slice(offset, 4))),
            DatColumnType.F64 => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(row.Slice(offset, 8))),
            DatColumnType.String => ReadStringAtVarOffset(BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(offset, 8))),
            DatColumnType.Row => BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(offset, 8)) is var r && r == NullForeignRow ? null : r,
            DatColumnType.ForeignRow => BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(offset, 8)) is var fr && fr == NullForeignRow ? null : fr,
            DatColumnType.EnumRow => BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(offset, 4)) is var er && er == NullEnumRow ? null : er,
            _ => null,
        };

        private object ReadArrayValue(DatColumnType elemType, ulong rawCount, ulong rawVarOffset)
        {
            if (rawCount == 0 || rawCount > 1_000_000 || rawVarOffset > (ulong)_variableSection.Length)
            {
                return elemType switch
                {
                    DatColumnType.String => Array.Empty<string>(),
                    DatColumnType.I32 => Array.Empty<int>(),
                    DatColumnType.U32 or DatColumnType.EnumRow => Array.Empty<uint>(),
                    DatColumnType.F32 => Array.Empty<float>(),
                    DatColumnType.Row or DatColumnType.ForeignRow or DatColumnType.U64 => Array.Empty<ulong>(),
                    DatColumnType.Bool => Array.Empty<bool>(),
                    DatColumnType.I16 => Array.Empty<short>(),
                    DatColumnType.U16 => Array.Empty<ushort>(),
                    _ => Array.Empty<byte>(),
                };
            }

            int n = (int)rawCount;
            int start = (int)rawVarOffset;

            switch (elemType)
            {
                case DatColumnType.String:
                {
                    if ((long)start + (n * 8L) > _variableSection.Length) return Array.Empty<string>();
                    string[] arr = new string[n];
                    for (int i = 0; i < n; i++)
                    {
                        ulong strOff = BinaryPrimitives.ReadUInt64LittleEndian(_variableSection.AsSpan(start + (i * 8), 8));
                        arr[i] = ReadStringAtVarOffset(strOff);
                    }

                    return arr;
                }

                case DatColumnType.I32:
                {
                    if ((long)start + (n * 4L) > _variableSection.Length) return Array.Empty<int>();
                    int[] arr = new int[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BinaryPrimitives.ReadInt32LittleEndian(_variableSection.AsSpan(start + (i * 4), 4));
                    }

                    return arr;
                }

                case DatColumnType.U32:
                case DatColumnType.EnumRow:
                {
                    if ((long)start + (n * 4L) > _variableSection.Length) return Array.Empty<uint>();
                    uint[] arr = new uint[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BinaryPrimitives.ReadUInt32LittleEndian(_variableSection.AsSpan(start + (i * 4), 4));
                    }

                    return arr;
                }

                case DatColumnType.F32:
                {
                    if ((long)start + (n * 4L) > _variableSection.Length) return Array.Empty<float>();
                    float[] arr = new float[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(_variableSection.AsSpan(start + (i * 4), 4)));
                    }

                    return arr;
                }

                case DatColumnType.ForeignRow:
                {
                    if ((long)start + (n * 16L) > _variableSection.Length) return Array.Empty<ulong>();
                    ulong[] arr = new ulong[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BinaryPrimitives.ReadUInt64LittleEndian(_variableSection.AsSpan(start + (i * 16), 8));
                    }

                    return arr;
                }

                case DatColumnType.Row:
                case DatColumnType.U64:
                {
                    if ((long)start + (n * 8L) > _variableSection.Length) return Array.Empty<ulong>();
                    ulong[] arr = new ulong[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BinaryPrimitives.ReadUInt64LittleEndian(_variableSection.AsSpan(start + (i * 8), 8));
                    }

                    return arr;
                }

                case DatColumnType.Bool:
                {
                    if ((long)start + n > _variableSection.Length) return Array.Empty<bool>();
                    bool[] arr = new bool[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = _variableSection[start + i] != 0;
                    }

                    return arr;
                }

                case DatColumnType.I16:
                {
                    if ((long)start + (n * 2L) > _variableSection.Length) return Array.Empty<short>();
                    short[] arr = new short[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BinaryPrimitives.ReadInt16LittleEndian(_variableSection.AsSpan(start + (i * 2), 2));
                    }

                    return arr;
                }

                case DatColumnType.U16:
                {
                    if ((long)start + (n * 2L) > _variableSection.Length) return Array.Empty<ushort>();
                    ushort[] arr = new ushort[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = BinaryPrimitives.ReadUInt16LittleEndian(_variableSection.AsSpan(start + (i * 2), 2));
                    }

                    return arr;
                }

                default:
                    return Array.Empty<byte>();
            }
        }

        private string ReadStringAtRow(int rowIndex, int offset)
        {
            ulong varOff = BinaryPrimitives.ReadUInt64LittleEndian(_fixedRows.AsSpan((rowIndex * RowStride) + offset, 8));
            return ReadStringAtVarOffset(varOff);
        }

        private string ReadStringAtVarOffset(ulong varOffset)
        {
            if (varOffset >= (ulong)_variableSection.Length)
            {
                return string.Empty;
            }

            int start = (int)varOffset;
            int end = start;
            while (end + 2 <= _variableSection.Length)
            {
                if (_variableSection[end] == 0 && _variableSection[end + 1] == 0)
                {
                    break;
                }

                end += 2;
            }

            return Encoding.Unicode.GetString(_variableSection, start, end - start);
        }

        private Dictionary<string, int> GetOrBuildPrimaryIdIndex()
        {
            Dictionary<string, int>? existing = Volatile.Read(ref _primaryIdIndex);
            if (existing is not null)
            {
                return existing;
            }

            lock (_indexGate)
            {
                if (_primaryIdIndex is not null)
                {
                    return _primaryIdIndex;
                }

                var map = new Dictionary<string, int>(RowCount, StringComparer.OrdinalIgnoreCase);
                DatColumnInfo idCol = _schemaModel!.PrimaryIdColumn!;
                if (idCol.Offset + 8 <= RowStride)
                {
                    for (int r = 0; r < RowCount; r++)
                    {
                        string key = ReadStringAtRow(r, idCol.Offset);
                        if (!string.IsNullOrEmpty(key))
                        {
                            map.TryAdd(key, r);
                        }
                    }
                }

                Volatile.Write(ref _primaryIdIndex, map);
                return map;
            }
        }
    }

    private static readonly Lazy<Dictionary<string, SchemaTableModel>> EmbeddedSchemas = new(LoadEmbeddedSchemas);

    private readonly IFileOverlayService _files;
    private const string HostLanguageOwner = "\0host";
    private readonly Dictionary<(string TableName, string Language), RuntimeDatTable> _cache = [];
    private readonly Lock _gate = new();
    private string? _languageOverride;
    private readonly List<(string Owner, string Language)> _languageOverrides = [];

    /// <summary>Creates a new <see cref="DatTableService"/> backed by <paramref name="files"/>.</summary>
    public DatTableService(IFileOverlayService files)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
    }

    /// <inheritdoc/>
    public string ActiveLanguage
    {
        get
        {
            string? ov = Volatile.Read(ref _languageOverride);
            if (!string.IsNullOrWhiteSpace(ov))
            {
                return ov;
            }

            string? envLang = LeceText.CapturedLanguage;
            if (!string.IsNullOrWhiteSpace(envLang))
            {
                return envLang.Trim();
            }

            return "English";
        }
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<string> KnownSchemaTables => EmbeddedSchemas.Value.Keys;

    /// <inheritdoc/>
    public void SetLanguageOverride(string? language) =>
        SetLanguageOverrideForOwner(HostLanguageOwner, language);

    internal void SetLanguageOverrideForOwner(string owner, string? language)
    {
        string? normalized = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        lock (_gate)
        {
            _languageOverrides.RemoveAll(e => string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase));
            if (normalized is not null)
            {
                _languageOverrides.Add((owner, normalized));
            }

            string? effective = _languageOverrides.Count > 0 ? _languageOverrides[^1].Language : null;
            Volatile.Write(ref _languageOverride, effective);
        }
    }

    internal void ClearLanguageOverrideForOwner(string owner) => SetLanguageOverrideForOwner(owner, null);

    /// <inheritdoc/>
    public DatTableSchemaInfo? GetSchema(string tableName)
    {
        string normalized = NormalizeTableName(tableName);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return EmbeddedSchemas.Value.TryGetValue(normalized, out SchemaTableModel? model)
            ? model.PublicInfo
            : null;
    }

    internal static bool MatchesAreaTable(byte[] bytes, ContentTableMap map)
    {
        const string name = "WorldAreas";
        if (map.TableSha256 is not { Length: 64 } ||
            !Convert.ToHexString(SHA256.HashData(bytes)).Equals(map.TableSha256, StringComparison.OrdinalIgnoreCase) ||
            map.StockRowCount < 0 || map.MergedRowCount <= map.StockRowCount || map.Entries is null)
            return false;

        EmbeddedSchemas.Value.TryGetValue(name, out SchemaTableModel? schema);
        RuntimeDatTable? table = TryParseDatTable(name, "English", bytes, schema);
        if (table is null || table.RowCount != map.MergedRowCount || table.RowStride < (schema?.PublicInfo.RowStride ?? int.MaxValue))
            return false;

        var appendedRows = new HashSet<int>();
        foreach (ContentRowEntry? entry in map.Entries.Values)
        {
            if (entry is null || entry.RowIndex < map.StockRowCount || !appendedRows.Add(entry.RowIndex) ||
                entry.Hash16 is not ushort expected || expected == 0 ||
                !table.TryReadColumnValue(entry.RowIndex, "HASH16", out object? actual) || !Equals(actual, expected))
                return false;
        }

        if (appendedRows.Count != map.MergedRowCount - map.StockRowCount) return false;
        var hashes = new HashSet<ushort>();
        for (int row = 0; row < table.RowCount; row++)
        {
            if (!table.TryReadColumnValue(row, "HASH16", out object? value) || value is not ushort hash)
                return false;
            if (hash != 0 && !hashes.Add(hash) && row >= map.StockRowCount)
                return false;
        }
        return true;
    }

    /// <inheritdoc/>
    public IDatTable? GetTable(string tableName, string? language = null)
    {
        string normalized = NormalizeTableName(tableName);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        string effectiveLang = string.IsNullOrWhiteSpace(language) ? ActiveLanguage : language.Trim();
        var cacheKey = (normalized.ToLowerInvariant(), effectiveLang.ToLowerInvariant());

        lock (_gate)
        {
            if (_cache.TryGetValue(cacheKey, out RuntimeDatTable? cached))
            {
                return cached;
            }
        }

        byte[]? bytes = TryReadDatBytes(normalized, effectiveLang);
        if (bytes is null || bytes.Length < 4 + SentinelLength)
        {
            return null;
        }

        EmbeddedSchemas.Value.TryGetValue(normalized, out SchemaTableModel? schemaModel);
        RuntimeDatTable? parsed = TryParseDatTable(schemaModel?.PublicInfo.Name ?? normalized, effectiveLang, bytes, schemaModel);
        if (parsed is null)
        {
            return null;
        }

        lock (_gate)
        {
            _cache[cacheKey] = parsed;
        }

        return parsed;
    }

    /// <inheritdoc/>
    public IDatRow? GetRow(string tableName, int rowIndex, string? language = null)
    {
        if (rowIndex < 0)
        {
            return null;
        }

        IDatTable? table = GetTable(tableName, language);
        return table is not null && rowIndex < table.RowCount ? table.GetRow(rowIndex) : null;
    }

    /// <inheritdoc/>
    public IDatRow? FindRowById(string tableName, string id, string? language = null) =>
        GetTable(tableName, language)?.FindById(id);

    /// <inheritdoc/>
    public string? GetClientString(string id, string? language = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        IDatRow? row = FindRowById("ClientStrings", id.Trim(), language);
        if (row is null)
        {
            return null;
        }

        return row.TryGetValue("Text", out object? text) && text is string s ? s : null;
    }

    /// <inheritdoc/>
    public void InvalidateCache(string? tableName = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                _cache.Clear();
                return;
            }

            string target = NormalizeTableName(tableName).ToLowerInvariant();
            var toRemove = _cache.Keys.Where(k => string.Equals(k.TableName, target, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var key in toRemove)
            {
                _cache.Remove(key);
            }
        }
    }

    internal void HandleAssetInvalidated(string normalizedVirtualPath)
    {
        if (!normalizedVirtualPath.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string fileName = Path.GetFileNameWithoutExtension(normalizedVirtualPath);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            InvalidateCache(fileName);
        }
    }

    private byte[]? TryReadDatBytes(string tableName, string language)
    {
        // Localized tables live under Data/<Language>/<Table>.datc64; English / non-localized live under Data/<Table>.datc64.
        if (!string.Equals(language, "English", StringComparison.OrdinalIgnoreCase))
        {
            byte[]? localized = _files.ReadAllBytes($"Data/{language}/{tableName}.datc64");
            if (localized is not null)
            {
                return localized;
            }
        }

        byte[]? englishSubdir = _files.ReadAllBytes($"Data/English/{tableName}.datc64");
        if (englishSubdir is not null)
        {
            return englishSubdir;
        }

        return _files.ReadAllBytes($"Data/{tableName}.datc64");
    }

    private static string NormalizeTableName(string? tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return string.Empty;
        }

        string trimmed = tableName.Trim().Replace('\\', '/');
        int lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            trimmed = trimmed[(lastSlash + 1)..];
        }

        if (trimmed.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^7];
        }
        else if (trimmed.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed;
    }

    private static RuntimeDatTable? TryParseDatTable(string tableName, string language, ReadOnlySpan<byte> data, SchemaTableModel? schemaModel)
    {
        if (data.Length < 4 + SentinelLength)
        {
            return null;
        }

        uint rawRowCount = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]);
        if (rawRowCount > int.MaxValue)
        {
            return null;
        }

        int rowCount = (int)rawRowCount;
        int fixedLength = FindAlignedSentinel(data, rowCount, schemaModel?.PublicInfo.RowStride);
        if (fixedLength < 0)
        {
            return null;
        }

        int rowStride = rowCount == 0 ? (schemaModel?.PublicInfo.RowStride ?? 0) : fixedLength / rowCount;
        byte[] fixedRows = data.Slice(4, fixedLength).ToArray();
        byte[] variableSection = data[(4 + fixedLength)..].ToArray();
        return new RuntimeDatTable(tableName, language, rowCount, rowStride, fixedRows, variableSection, schemaModel);
    }

    private static int FindAlignedSentinel(ReadOnlySpan<byte> data, int rowCount, int? expectedStride)
    {
        // Fast path: check expected schema stride first if known.
        if (expectedStride is int stride && stride >= 0)
        {
            long expectedPos = 4L + ((long)rowCount * stride);
            if (expectedPos >= 4 && expectedPos + SentinelLength <= data.Length &&
                BinaryPrimitives.ReadUInt64LittleEndian(data.Slice((int)expectedPos, SentinelLength)) == Sentinel)
            {
                return (int)(expectedPos - 4);
            }
        }

        for (int pos = 4; pos + SentinelLength <= data.Length; pos++)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, SentinelLength)) != Sentinel)
            {
                continue;
            }

            int fixedLength = pos - 4;
            if (rowCount == 0)
            {
                if (fixedLength == 0)
                {
                    return 0;
                }

                continue;
            }

            if (fixedLength > 0 && fixedLength % rowCount == 0)
            {
                return fixedLength;
            }
        }

        return -1;
    }

    private static Dictionary<string, SchemaTableModel> LoadEmbeddedSchemas()
    {
        var tables = new Dictionary<string, SchemaTableModel>(StringComparer.OrdinalIgnoreCase);
        Assembly asm = typeof(DatTableService).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(EmbeddedSchemaResourceName);
        if (stream is null)
        {
            return tables;
        }

        using var doc = JsonDocument.Parse(stream);
        if (!doc.RootElement.TryGetProperty("tables", out JsonElement tablesEl) || tablesEl.ValueKind != JsonValueKind.Array)
        {
            return tables;
        }

        foreach (JsonElement t in tablesEl.EnumerateArray())
        {
            if (!t.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string name = nameEl.GetString()!;
            int validFor = t.TryGetProperty("validFor", out JsonElement vf) && vf.ValueKind == JsonValueKind.Number
                ? vf.GetInt32()
                : 3;

            var cols = new List<DatColumnInfo>();
            int offset = 0;
            if (t.TryGetProperty("columns", out JsonElement colsEl) && colsEl.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (JsonElement c in colsEl.EnumerateArray())
                {
                    string colName = c.TryGetProperty("name", out JsonElement cn) && cn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cn.GetString())
                        ? cn.GetString()!
                        : $"__col{idx}";
                    string typeStr = c.TryGetProperty("type", out JsonElement ct) && ct.ValueKind == JsonValueKind.String
                        ? ct.GetString()!
                        : "array";
                    DatColumnType colType = MapSchemaType(typeStr);
                    bool isArray = ReadBool(c, "array") || colType == DatColumnType.Array;
                    bool isInterval = ReadBool(c, "interval");
                    bool isUnique = ReadBool(c, "unique");
                    bool isLocalized = ReadBool(c, "localized");
                    string? refTable = c.TryGetProperty("references", out JsonElement rf) && rf.ValueKind == JsonValueKind.Object &&
                                       rf.TryGetProperty("table", out JsonElement rt) && rt.ValueKind == JsonValueKind.String
                        ? rt.GetString()
                        : null;

                    int atomSize = GetAtomSize(colType);
                    int size = isArray ? 16 : atomSize * (isInterval ? 2 : 1);
                    cols.Add(new DatColumnInfo(idx, colName, colType, isArray, isInterval, isUnique, isLocalized, offset, size, refTable));
                    offset += size;
                    idx++;
                }
            }

            var model = new SchemaTableModel(name, validFor, cols);
            if (tables.TryGetValue(name, out SchemaTableModel? existing))
            {
                if ((validFor & 1) != 0 && (existing.ValidFor & 1) == 0)
                {
                    tables[name] = model;
                }
            }
            else
            {
                tables[name] = model;
            }
        }

        return tables;
    }

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.True;

    private static DatColumnType MapSchemaType(string typeStr) => typeStr switch
    {
        "bool" => DatColumnType.Bool,
        "i8" => DatColumnType.I8,
        "u8" => DatColumnType.U8,
        "i16" => DatColumnType.I16,
        "u16" => DatColumnType.U16,
        "i32" => DatColumnType.I32,
        "u32" => DatColumnType.U32,
        "i64" => DatColumnType.I64,
        "u64" => DatColumnType.U64,
        "f32" => DatColumnType.F32,
        "f64" => DatColumnType.F64,
        "string" => DatColumnType.String,
        "row" => DatColumnType.Row,
        "foreignrow" => DatColumnType.ForeignRow,
        "enumrow" => DatColumnType.EnumRow,
        _ => DatColumnType.Array,
    };

    private static int GetAtomSize(DatColumnType type) => type switch
    {
        DatColumnType.Bool or DatColumnType.I8 or DatColumnType.U8 => 1,
        DatColumnType.I16 or DatColumnType.U16 => 2,
        DatColumnType.I32 or DatColumnType.U32 or DatColumnType.F32 or DatColumnType.EnumRow => 4,
        DatColumnType.I64 or DatColumnType.U64 or DatColumnType.F64 or DatColumnType.String or DatColumnType.Row => 8,
        DatColumnType.ForeignRow or DatColumnType.Array => 16,
        _ => 16,
    };
}
