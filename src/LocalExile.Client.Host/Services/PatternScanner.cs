namespace LocalExile.Client.Host.Services;

/// <summary>Byte patterns ("48 8B ?? 05", spaces optional, <c>??</c> = any byte) and their search over executable code.</summary>
public static class PatternScanner
{
    /// <summary>Parses <paramref name="pattern"/>; a <c>null</c> entry is a wildcard.</summary>
    public static byte?[] Parse(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        string hex = Compact(pattern);
        if ((hex.Length & 1) != 0)
        {
            throw new FormatException($"Pattern '{pattern}' has an odd number of hex digits.");
        }

        var bytes = new byte?[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            string pair = hex.Substring(i * 2, 2);
            bytes[i] = pair == "??" ? null
                : byte.TryParse(pair, System.Globalization.NumberStyles.HexNumber, null, out byte b) ? b
                : throw new FormatException($"Pattern '{pattern}' has invalid byte '{pair}'.");
        }

        if (bytes.All(b => b is null))
        {
            throw new FormatException($"Pattern '{pattern}' has no fixed byte.");
        }

        return bytes;
    }

    /// <summary><paramref name="pattern"/> without whitespace, the form the native shim's byte check accepts.</summary>
    public static string Compact(string pattern) => string.Concat(pattern.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>Offsets of every match of <paramref name="pattern"/> in <paramref name="memory"/>, at most <paramref name="maxResults"/>.</summary>
    public static List<int> Find(ReadOnlySpan<byte> memory, byte?[] pattern, int maxResults)
    {
        var found = new List<int>();
        int anchor = Array.FindIndex(pattern, b => b is not null);
        byte first = pattern[anchor]!.Value;
        int last = memory.Length - pattern.Length;
        for (int i = 0; i <= last && found.Count < maxResults; i++)
        {
            int hit = memory.Slice(i + anchor, last - i + 1).IndexOf(first);
            if (hit < 0)
            {
                break;
            }

            i += hit;
            if (Matches(memory.Slice(i, pattern.Length), pattern))
            {
                found.Add(i);
            }
        }

        return found;
    }

    /// <summary>Whether <paramref name="bytes"/> starts with <paramref name="pattern"/>.</summary>
    public static bool Matches(ReadOnlySpan<byte> bytes, byte?[] pattern)
    {
        if (bytes.Length < pattern.Length)
        {
            return false;
        }

        for (int j = 0; j < pattern.Length; j++)
        {
            if (pattern[j] is byte b && bytes[j] != b)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Executable sections (start RVA, size) from the PE headers mapped at the image base, read through <paramref name="read"/>.</summary>
    public static List<(uint Rva, uint Size)> CodeSections(Func<long, int, byte[]> read)
    {
        int peOffset = BitConverter.ToInt32(read(0x3C, 4));
        byte[] fileHeader = read(peOffset, 24);
        if (BitConverter.ToUInt32(fileHeader, 0) != 0x00004550)
        {
            throw new InvalidOperationException("The image base does not hold a PE image.");
        }

        int count = BitConverter.ToUInt16(fileHeader, 6);
        int optionalSize = BitConverter.ToUInt16(fileHeader, 20);
        byte[] table = read(peOffset + 24 + optionalSize, count * 40);
        var sections = new List<(uint, uint)>();
        for (int s = 0; s < count; s++)
        {
            int o = s * 40;
            uint characteristics = BitConverter.ToUInt32(table, o + 36);
            if ((characteristics & 0x20000000) != 0)
            {
                sections.Add((BitConverter.ToUInt32(table, o + 12), BitConverter.ToUInt32(table, o + 8)));
            }
        }

        return sections;
    }
}
