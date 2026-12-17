using System.Text;

namespace LocalExile.Client.AssetPipeline;

/// <summary>Bounded, strict text reader shared by patch document loaders.</summary>
internal static class PatchDocumentFile
{
    private const int MaxPatchSize = 16 * 1024 * 1024;

    private static readonly Encoding[] StrictPatchEncodings =
    [
        new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
    ];

    /// <summary>Reads a patch file up to 16 MiB, selecting UTF-8 or BOM-marked UTF-16/UTF-32 strictly.</summary>
    public static string ReadText(string path, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using FileStream file = File.OpenRead(path);
        long length = file.Length;
        if (length > MaxPatchSize)
        {
            throw new InvalidDataException($"{label} exceeds the 16 MiB input limit.");
        }

        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() >= 0)
        {
            throw new IOException($"{label} changed length while being read.");
        }

        ReadOnlySpan<byte> content = bytes;
        Encoding encoding = StrictPatchEncodings[^1];
        foreach (Encoding candidate in StrictPatchEncodings)
        {
            if (content.StartsWith(candidate.Preamble))
            {
                encoding = candidate;
                content = content[candidate.Preamble.Length..];
                break;
            }
        }

        try
        {
            return encoding.GetString(content);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"{label} contains malformed text encoding.", ex);
        }
    }
}
