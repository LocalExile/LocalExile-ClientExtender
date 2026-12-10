using System.Globalization;
using System.Runtime.CompilerServices;
using LocalExile.Client.Sdk.Addresses;

namespace LocalExile.Client.Sdk.Raw;

/// <summary>
/// A typed view of a native client struct at an address. Fields are looked up by name in the active build's
/// address database (<see cref="IAddressLibrary.Offsets"/> and <see cref="IAddressLibrary.TryGetOffsetEntry"/>), so mods
/// never hard-code build-specific offsets. All reads go through <see cref="IRawMemory.TryRead{T}(nint, out T)"/> and fail
/// with <c>false</c> instead of crashing.
/// </summary>
/// <remarks>
/// A field name is matched by its full canonical name (<c>components.life.cur_hp</c>) or by its last segment
/// (<c>cur_hp</c>) among the fields of <see cref="StructName"/>; struct and field names are case-insensitive. Unknown
/// structs and unknown or ambiguous field names throw <see cref="KeyNotFoundException"/> (listing the struct's fields),
/// and a field that is not verified on the active build throws <see cref="InvalidOperationException"/>, like
/// <see cref="IAddressLibrary.ResolveAddress(string)"/> does for symbols. Reads need an <see cref="IRawMemory"/> that
/// implements <see cref="IRawMemory.TryRead{T}(nint, out T)"/>; with the interface default every read returns <c>false</c>.
/// Embedded struct fields (not pointers) are reached with <see cref="IAddressLibrary.TryGetOffset(string, out uint)"/>
/// and <see cref="At"/>. Each struct only has its own fields; read base-class fields through a view of the base struct
/// at the same address (for example <c>At(raw, addresses, "UI::Control", textBox.Address)</c>). The same applies when the
/// tables split one class across two struct names: <c>Control*</c> fields target <c>Control</c>, which only lists
/// <c>ui.control.tooltips_*</c>; pass <c>"UI::Control"</c> to <see cref="Follow"/> for the other control fields.
/// </remarks>
public readonly struct GameStruct
{
    private static readonly ConditionalWeakTable<IAddressLibrary, StructTable> s_fieldsByStruct = new();

    private readonly IRawMemory? _raw;
    private readonly IAddressLibrary? _addresses;

    private GameStruct(IRawMemory raw, IAddressLibrary addresses, string structName, nint address)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentException.ThrowIfNullOrWhiteSpace(structName);
        _raw = raw;
        _addresses = addresses;
        StructName = structName;
        Address = address;
    }

    /// <summary>The native struct name this view reads fields of (for example <c>Life</c>).</summary>
    public string StructName { get; }

    /// <summary>The address of the struct in process memory (<c>0</c> for a null view).</summary>
    public nint Address { get; }

    /// <summary>
    /// Gets whether <see cref="Address"/> is null; every read on a null view returns <c>false</c>. A <c>default</c>
    /// (uninitialized) <see cref="GameStruct"/> is also null, but its reads throw <see cref="InvalidOperationException"/>.
    /// </summary>
    public bool IsNull => Address == nint.Zero;

    /// <summary>Creates a view of struct <paramref name="structName"/> at <paramref name="address"/>.</summary>
    /// <param name="raw">Raw memory access used for reads.</param>
    /// <param name="addresses">Address library providing the struct's field offsets.</param>
    /// <param name="structName">Native struct name as declared in the address database (for example <c>Life</c>).</param>
    /// <param name="address">The struct's address (for example a pointer returned by <c>components.get_life</c>).</param>
    public static GameStruct At(IRawMemory raw, IAddressLibrary addresses, string structName, nint address) =>
        new(raw, addresses, structName, address);

    /// <summary>
    /// Dereferences the pointer stored at data symbol <paramref name="symbolName"/> and returns a view of struct
    /// <paramref name="structName"/> at the pointed-to address. Returns a null view (<see cref="IsNull"/>) when the
    /// global is null or unreadable.
    /// </summary>
    /// <param name="raw">Raw memory access used for reads.</param>
    /// <param name="addresses">Address library providing the symbol and field offsets.</param>
    /// <param name="symbolName">Data symbol holding the struct pointer (for example <c>network.app_global</c>).</param>
    /// <param name="structName">Native struct name of the pointed-to object (for example <c>App</c>).</param>
    /// <exception cref="KeyNotFoundException">Thrown when <paramref name="symbolName"/> is not in the library.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the symbol is unverified on the active build.</exception>
    public static GameStruct Global(IRawMemory raw, IAddressLibrary addresses, string symbolName, string structName)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentException.ThrowIfNullOrWhiteSpace(structName);
        nint slot = addresses.ResolveAddress(symbolName);
        raw.TryRead(slot, out nint pointer);
        return new GameStruct(raw, addresses, structName, pointer);
    }

    /// <summary>Reads field <paramref name="fieldName"/> as <typeparamref name="T"/> without faulting.</summary>
    /// <param name="fieldName">Full or last-segment field name (for example <c>cur_hp</c>).</param>
    /// <param name="value">The value read, or <c>default</c> on failure.</param>
    /// <returns><c>true</c> if the value was read; <c>false</c> on a null view or unreadable memory.</returns>
    /// <exception cref="KeyNotFoundException">Thrown when the field is unknown or ambiguous in <see cref="StructName"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when the size of <typeparamref name="T"/> does not match the field's declared type.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the field is not verified on the active build, the library exposes no struct offsets, or the view is <c>default</c>.</exception>
    public bool TryRead<T>(string fieldName, out T value) where T : unmanaged
    {
        StructOffsetEntry field = GetField(fieldName);
        int size = Unsafe.SizeOf<T>();
        if (!SizeMatches(field.TypeName, size))
        {
            throw new ArgumentException(
                $"Field '{field.Name}' has type '{field.TypeName}', which does not match {typeof(T).Name} ({size} byte(s)).",
                nameof(fieldName));
        }

        value = default;
        return !IsNull && _raw!.TryRead(Address + (nint)field.Offset, out value);
    }

    /// <summary>
    /// Reads pointer field <paramref name="fieldName"/> and returns a view of the pointed-to struct, typed from the
    /// field's declared type (<c>ClientWorld*</c> becomes <c>ClientWorld</c>) unless <paramref name="structName"/> overrides it.
    /// </summary>
    /// <param name="fieldName">Full or last-segment name of a pointer field.</param>
    /// <param name="target">The pointed-to view, or a null view (<see cref="IsNull"/>) of the target struct on failure.</param>
    /// <param name="structName">Optional struct name for the target, for alias types (for example <c>ClientEntity</c> for an <c>Entity*</c> field).</param>
    /// <returns><c>true</c> if a non-null pointer was read; <c>false</c> on a null view, unreadable memory or a null pointer.</returns>
    /// <exception cref="KeyNotFoundException">Thrown when the field is unknown or ambiguous in <see cref="StructName"/>, or <paramref name="structName"/> is not a struct in the address library.</exception>
    /// <exception cref="ArgumentException">Thrown when the field is not a pointer to a struct in the address library (for example <c>void*</c> or a pointer to a pointer; read those with <see cref="TryRead{T}(string, out T)"/> as <see cref="nint"/>).</exception>
    /// <exception cref="InvalidOperationException">Thrown when the field is not verified on the active build, the library exposes no struct offsets, or the view is <c>default</c>.</exception>
    public bool Follow(string fieldName, out GameStruct target, string? structName = null)
    {
        StructOffsetEntry field = GetField(fieldName);
        string type = field.TypeName.Trim();
        if (!type.EndsWith('*'))
        {
            throw new ArgumentException($"Field '{field.Name}' has type '{field.TypeName}', which is not a pointer.", nameof(fieldName));
        }

        string pointee = type[..^1].Trim();
        if (pointee.EndsWith('*'))
        {
            throw new ArgumentException(
                $"Field '{field.Name}' has type '{field.TypeName}', a pointer to a pointer; read it with TryRead<nint> instead.",
                nameof(fieldName));
        }

        string targetName = structName ?? pointee;
        if (!GetIndex().ContainsKey(targetName))
        {
            // Checked before the read, so a wrong target throws whatever the pointer holds.
            throw structName is null
                ? new ArgumentException(
                    $"Field '{field.Name}' has type '{field.TypeName}', which does not point to a struct in the address library; pass structName for an alias type, or read it with TryRead<nint> instead.",
                    nameof(fieldName))
                : new KeyNotFoundException($"Unknown struct '{structName}': the address library has no fields for it.");
        }

        // On failure the target is a null view of the target struct, so chained reads return false instead of throwing.
        target = new GameStruct(_raw!, _addresses!, targetName, nint.Zero);
        if (IsNull || !_raw!.TryRead(Address + (nint)field.Offset, out nint pointer) || pointer == nint.Zero)
        {
            return false;
        }

        target = new GameStruct(_raw, _addresses!, targetName, pointer);
        return true;
    }

    private StructTable GetIndex()
    {
        if (_addresses is null)
        {
            throw new InvalidOperationException("This GameStruct is uninitialized; create it with GameStruct.At or GameStruct.Global.");
        }

        StructTable index = s_fieldsByStruct.GetValue(_addresses, static lib =>
        {
            var table = new StructTable();
            foreach (IGrouping<string, StructOffsetEntry> fields in lib.Offsets.Keys
                .Select(name => lib.TryGetOffsetEntry(name, out StructOffsetEntry? entry) ? entry : null)
                .OfType<StructOffsetEntry>()
                .GroupBy(f => f.StructName, StringComparer.OrdinalIgnoreCase))
            {
                table[fields.Key] = new StructIndex([.. fields]);
            }

            return table;
        });
        if (index.Count == 0)
        {
            throw new InvalidOperationException(
                $"The active address library (build {_addresses.BuildVersion}) exposes no struct offsets through TryGetOffsetEntry.");
        }

        return index;
    }

    private StructOffsetEntry GetField(string fieldName)
    {
        StructTable index = GetIndex();
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (!index.TryGetValue(StructName, out StructIndex? fields))
        {
            throw new KeyNotFoundException($"Unknown struct '{StructName}': the address library has no fields for it.");
        }

        if (!fields.ByName.TryGetValue(fieldName, out StructOffsetEntry[]? matches)
            && !fields.ByLastSegment.TryGetValue(fieldName, out matches))
        {
            matches = [];
        }

        if (matches.Length != 1)
        {
            string known = string.Join(", ", fields.All.Select(f => f.Name));
            throw new KeyNotFoundException(matches.Length == 0
                ? $"Struct '{StructName}' has no field '{fieldName}'. Known fields: {known}."
                : $"Field name '{fieldName}' is ambiguous in struct '{StructName}' ({string.Join(", ", matches.Select(f => f.Name))}); use the full name. Known fields: {known}.");
        }

        StructOffsetEntry field = matches[0];
        if (!field.IsVerified)
        {
            // Same policy as IAddressLibrary.ResolveAddress for unverified symbols.
            throw new InvalidOperationException(
                $"Struct field '{field.Name}' is not verified on build {_addresses!.BuildVersion} (status='{field.Status}').");
        }

        return field;
    }

    private static string LastSegment(string name) => name[(name.LastIndexOf('.') + 1)..];

    // A named type rather than Dictionary<string, StructIndex> in the field declaration: scripts/generate-api-docs.py
    // reads ">>" as one token and would drop every member of this type from the API reference.
    private sealed class StructTable() : Dictionary<string, StructIndex>(StringComparer.OrdinalIgnoreCase);

    private sealed class StructIndex(StructOffsetEntry[] all)
    {
        public StructOffsetEntry[] All { get; } = all;

        public Dictionary<string, StructOffsetEntry[]> ByName { get; } = Group(all, f => f.Name);

        public Dictionary<string, StructOffsetEntry[]> ByLastSegment { get; } = Group(all, f => LastSegment(f.Name));

        private static Dictionary<string, StructOffsetEntry[]> Group(StructOffsetEntry[] fields, Func<StructOffsetEntry, string> key) =>
            fields.GroupBy(key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    // Unknown (composite) types accept any size; arrays accept one element or the whole array.
    private static bool SizeMatches(string type, int size)
    {
        string t = type.Trim();
        int open = t.IndexOf('[');
        if (open > 0 && t.EndsWith(']') &&
            int.TryParse(t[(open + 1)..^1], NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0)
        {
            int? element = ScalarSize(t[..open].Trim());
            return element is null || size == element || size == element * count;
        }

        int? scalar = ScalarSize(t);
        return scalar is null || size == scalar;
    }

    private static int? ScalarSize(string type) => type.EndsWith('*') ? 8 : type switch
    {
        "int8_t" or "uint8_t" or "bool" or "char" => 1,
        "int16_t" or "uint16_t" => 2,
        "int32_t" or "uint32_t" or "float" => 4,
        "int64_t" or "uint64_t" or "size_t" or "double" => 8,
        _ => null,
    };
}
