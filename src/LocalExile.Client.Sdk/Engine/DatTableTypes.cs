namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Logical column value types supported by Path of Exile 3.29 <c>.datc64</c> tables.
/// </summary>
public enum DatColumnType
{
    /// <summary>1-byte boolean.</summary>
    Bool = 0,

    /// <summary>1-byte signed integer.</summary>
    I8 = 1,

    /// <summary>1-byte unsigned integer.</summary>
    U8 = 2,

    /// <summary>2-byte signed integer.</summary>
    I16 = 3,

    /// <summary>2-byte unsigned integer.</summary>
    U16 = 4,

    /// <summary>4-byte signed integer.</summary>
    I32 = 5,

    /// <summary>4-byte unsigned integer.</summary>
    U32 = 6,

    /// <summary>8-byte signed integer.</summary>
    I64 = 7,

    /// <summary>8-byte unsigned integer.</summary>
    U64 = 8,

    /// <summary>4-byte single-precision float.</summary>
    F32 = 9,

    /// <summary>8-byte double-precision float.</summary>
    F64 = 10,

    /// <summary>UTF-16LE string stored in the variable section.</summary>
    String = 11,

    /// <summary>8-byte self-table row reference (<c>0xFEFEFEFEFEFEFEFE</c> = null).</summary>
    Row = 12,

    /// <summary>16-byte foreign-table row reference (<c>0xFEFEFEFEFEFEFEFE</c> = null).</summary>
    ForeignRow = 13,

    /// <summary>4-byte enumeration row reference (<c>0xFEFEFEFE</c> = null).</summary>
    EnumRow = 14,

    /// <summary>Opaque counted variable-section array.</summary>
    Array = 15,
}

/// <summary>
/// Schema description of a single column inside a <c>.datc64</c> table.
/// </summary>
/// <param name="Index">Zero-based column index.</param>
/// <param name="Name">Logical column name (or <c>__colN</c> when unnamed in schema).</param>
/// <param name="Type">Underlying element type.</param>
/// <param name="IsArray">Whether this column stores a variable-section counted array.</param>
/// <param name="IsInterval">Whether this column stores a 2-element <c>[min, max]</c> interval.</param>
/// <param name="IsUnique">Whether column values uniquely identify rows.</param>
/// <param name="IsLocalized">Whether column text is localized.</param>
/// <param name="Offset">Byte offset inside each fixed-width row.</param>
/// <param name="Size">Byte width occupied inside each fixed-width row.</param>
/// <param name="ReferenceTable">Optional referenced target table name for <see cref="DatColumnType.ForeignRow"/>.</param>
public sealed record DatColumnInfo(
    int Index,
    string Name,
    DatColumnType Type,
    bool IsArray,
    bool IsInterval,
    bool IsUnique,
    bool IsLocalized,
    int Offset,
    int Size,
    string? ReferenceTable = null);

/// <summary>
/// Schema layout metadata for a Path of Exile 3.29 <c>.datc64</c> table.
/// </summary>
/// <param name="Name">Canonical table name (without extension).</param>
/// <param name="RowStride">Expected fixed byte stride per row.</param>
/// <param name="Columns">Ordered column schema descriptors.</param>
/// <param name="PrimaryIdColumnName">Name of the primary string identifier column, if present.</param>
public sealed record DatTableSchemaInfo(
    string Name,
    int RowStride,
    IReadOnlyList<DatColumnInfo> Columns,
    string? PrimaryIdColumnName = null);

/// <summary>
/// Read-only view over a single row in a parsed runtime <c>.datc64</c> table.
/// </summary>
public interface IDatRow
{
    /// <summary>Zero-based row index inside the table.</summary>
    int RowIndex { get; }

    /// <summary>Canonical table name.</summary>
    string TableName { get; }

    /// <summary>Attempts to read a column value by logical name, <c>__colN</c>, or byte offset (<c>@12</c>).</summary>
    bool TryGetValue(string columnName, out object? value);

    /// <summary>Reads a column value by name, returning <c>null</c> if the column is unknown or null.</summary>
    object? GetValue(string columnName);

    /// <summary>Reads a string column value, returning <paramref name="defaultValue"/> if absent or incompatible.</summary>
    string GetString(string columnName, string defaultValue = "");

    /// <summary>Reads a signed 32-bit integer column value.</summary>
    int GetInt32(string columnName, int defaultValue = 0);

    /// <summary>Reads an unsigned 32-bit integer column value.</summary>
    uint GetUInt32(string columnName, uint defaultValue = 0);

    /// <summary>Reads a signed 64-bit integer column value.</summary>
    long GetInt64(string columnName, long defaultValue = 0);

    /// <summary>Reads a single-precision floating-point column value.</summary>
    float GetSingle(string columnName, float defaultValue = 0f);

    /// <summary>Reads a boolean column value.</summary>
    bool GetBool(string columnName, bool defaultValue = false);

    /// <summary>Reads a foreign or self-table row reference index, or <c>null</c> if unset (<c>0xFEFEFEFEFEFEFEFE</c>).</summary>
    ulong? GetForeignRow(string columnName);

    /// <summary>Reads a variable-section UTF-16LE string array column.</summary>
    IReadOnlyList<string> GetStringArray(string columnName);

    /// <summary>Reads a variable-section 32-bit integer array column.</summary>
    IReadOnlyList<int> GetInt32Array(string columnName);

    /// <summary>Reads a variable-section foreign-row or self-row index array column.</summary>
    IReadOnlyList<ulong> GetForeignRowArray(string columnName);

    /// <summary>Reads a 2-element <c>[Min, Max]</c> integer interval column.</summary>
    (int Min, int Max) GetInt32Interval(string columnName);
}

/// <summary>
/// Read-only runtime representation of a parsed Path of Exile 3.29 <c>.datc64</c> table.
/// </summary>
public interface IDatTable
{
    /// <summary>Canonical table name (for example <c>BaseItemTypes</c> or <c>ClientStrings</c>).</summary>
    string Name { get; }

    /// <summary>Language folder from which this table was loaded (for example <c>English</c>).</summary>
    string Language { get; }

    /// <summary>Total row count in this table.</summary>
    int RowCount { get; }

    /// <summary>Fixed byte stride per row.</summary>
    int RowStride { get; }

    /// <summary>Matched 3.29 schema metadata for this table, or <c>null</c> if unknown.</summary>
    DatTableSchemaInfo? Schema { get; }

    /// <summary>Lazy read-only indexable list of all rows in this table.</summary>
    IReadOnlyList<IDatRow> Rows { get; }

    /// <summary>Returns the row at <paramref name="rowIndex"/>.</summary>
    IDatRow GetRow(int rowIndex);

    /// <summary>Looks up a row in O(1) amortized time by its primary string <c>Id</c> column.</summary>
    IDatRow? FindById(string id);

    /// <summary>Finds the first row whose string value in <paramref name="columnName"/> matches <paramref name="value"/>.</summary>
    IDatRow? FindFirst(string columnName, string value, StringComparison comparison = StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Read-only runtime <c>.datc64</c>, <c>ClientStrings</c>, and active PoE language service backed by
/// <see cref="IFileOverlayService"/> and the embedded 3.29 table schema.
/// Automatically observes mod-patched tables mounted in <c>.merged-cache/</c> or virtual overlays.
/// </summary>
public interface IDatTableService
{
    /// <summary>Active Path of Exile data language name (for example <c>English</c>, <c>German</c>, <c>Korean</c>).</summary>
    string ActiveLanguage { get; }

    /// <summary>Sets or clears an explicit language override (pass <c>null</c> to restore auto-detection).</summary>
    /// <param name="language">Language directory name under <c>Data/</c> (for example <c>English</c> or <c>French</c>), or <c>null</c>.</param>
    void SetLanguageOverride(string? language);

    /// <summary>Loads (or retrieves from cache) a parsed <c>.datc64</c> table by name (for example <c>BaseItemTypes</c>).</summary>
    /// <param name="tableName">Table name with or without <c>.datc64</c> suffix.</param>
    /// <param name="language">Optional explicit language override; defaults to <see cref="ActiveLanguage"/>.</param>
    IDatTable? GetTable(string tableName, string? language = null);

    /// <summary>Convenience shortcut returning row <paramref name="rowIndex"/> of <paramref name="tableName"/>, or <c>null</c> if absent/out of range.</summary>
    IDatRow? GetRow(string tableName, int rowIndex, string? language = null);

    /// <summary>Convenience shortcut finding a row by primary <c>Id</c> in <paramref name="tableName"/>.</summary>
    IDatRow? FindRowById(string tableName, string id, string? language = null);

    /// <summary>Looks up a localized string by <c>Id</c> in <c>ClientStrings.datc64</c>, returning <c>null</c> if absent.</summary>
    /// <param name="id">ClientStrings <c>Id</c> key.</param>
    /// <param name="language">Optional explicit language; defaults to <see cref="ActiveLanguage"/>.</param>
    string? GetClientString(string id, string? language = null);

    /// <summary>Returns embedded 3.29 schema metadata for <paramref name="tableName"/>, or <c>null</c> if unknown.</summary>
    DatTableSchemaInfo? GetSchema(string tableName);

    /// <summary>Returns all table names present in the embedded 3.29 <c>.datc64</c> schema.</summary>
    IReadOnlyCollection<string> KnownSchemaTables { get; }

    /// <summary>Clears cached parsed tables (for a single table when <paramref name="tableName"/> is specified, or all tables when <c>null</c>).</summary>
    void InvalidateCache(string? tableName = null);
}

/// <summary>No-op fallback <see cref="IDatTableService"/> used only as a default interface fallback.</summary>
public sealed class NullDatTableService : IDatTableService
{
    /// <summary>Shared singleton instance.</summary>
    public static NullDatTableService Instance { get; } = new();

    /// <inheritdoc/>
    public string ActiveLanguage => "English";

    /// <inheritdoc/>
    public IReadOnlyCollection<string> KnownSchemaTables => [];

    /// <inheritdoc/>
    public void SetLanguageOverride(string? language) { }

    /// <inheritdoc/>
    public IDatTable? GetTable(string tableName, string? language = null) => null;

    /// <inheritdoc/>
    public IDatRow? GetRow(string tableName, int rowIndex, string? language = null) => null;

    /// <inheritdoc/>
    public IDatRow? FindRowById(string tableName, string id, string? language = null) => null;

    /// <inheritdoc/>
    public string? GetClientString(string id, string? language = null) => null;

    /// <inheritdoc/>
    public DatTableSchemaInfo? GetSchema(string tableName) => null;

    /// <inheritdoc/>
    public void InvalidateCache(string? tableName = null) { }
}
