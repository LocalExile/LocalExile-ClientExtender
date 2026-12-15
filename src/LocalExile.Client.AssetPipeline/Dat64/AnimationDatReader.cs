using System.Collections.Frozen;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Reads valid <c>.act</c> animation action keys from Path of Exile's <c>Data/Animation.datc64</c> table.
/// </summary>
public static class AnimationDatReader
{
    /// <summary>
    /// Built-in <c>.act</c> action keys accepted by Path of Exile's actor parser in addition to rows in
    /// <c>Animation.dat</c>.
    /// </summary>
    public static IReadOnlySet<string> BuiltInActActionKeys { get; } = new[]
    {
        "Melee",
        "Throw",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Parses <c>Animation.datc64</c> bytes and returns the set of valid case-sensitive <c>.act</c> action keys
    /// (all non-empty <c>Id</c> values from column 0 plus <see cref="BuiltInActActionKeys"/>).
    /// </summary>
    public static HashSet<string> ReadValidActionKeys(ReadOnlySpan<byte> animationDatc64Bytes)
    {
        Dat64Table table = Dat64Table.Parse(animationDatc64Bytes);
        var keys = new HashSet<string>(BuiltInActActionKeys, StringComparer.Ordinal);
        if (table.RowStride < 8)
        {
            return keys;
        }

        for (int row = 0; row < table.RowCount; row++)
        {
            string id = table.ReadString(row, 0);
            if (!string.IsNullOrWhiteSpace(id))
            {
                keys.Add(id);
            }
        }

        return keys;
    }

    /// <summary>
    /// Loads valid <c>.act</c> action keys from <paramref name="source"/>, returning <see langword="null"/>
    /// if <c>Data/Animation.datc64</c> is not present in the source.
    /// </summary>
    public static HashSet<string>? TryLoadValidActionKeys(IDat64Source source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.TryReadTable("Animation", out byte[] bytes)
            ? ReadValidActionKeys(bytes)
            : null;
    }

    /// <summary>
    /// Loads valid <c>.act</c> action keys from a stock PoE directory (loose <c>Data/Animation.datc64</c>,
    /// <c>Content.ggpk</c>, or <c>Bundles2/_.index.bin</c>), returning <see langword="null"/> if not found.
    /// </summary>
    public static HashSet<string>? TryLoadValidActionKeys(string stockRootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stockRootDirectory);
        using var source = new DirectoryDat64Source(stockRootDirectory);
        return TryLoadValidActionKeys(source);
    }
}
