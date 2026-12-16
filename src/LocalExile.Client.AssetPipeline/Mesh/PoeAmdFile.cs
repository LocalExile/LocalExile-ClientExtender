using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>One timed event of an <c>.amd</c> clip, for example <c>"contact"</c> at 966 ms.</summary>
/// <param name="Name">The event name without quotes.</param>
/// <param name="Ms">The event time in milliseconds from the clip start.</param>
/// <param name="Position">The event's position line without its indent (usually <c>"x y z"</c>).</param>
public sealed record AmdEvent(string Name, int Ms, string Position);

/// <summary>One clip of an <c>.amd</c> file.</summary>
/// <param name="Name">The clip name without quotes; it matches a clip of the <c>.ast</c>.</param>
/// <param name="Playback"><c>once</c>, <c>loop</c> or <c>loopnoint</c>.</param>
/// <param name="LengthMs">The clip length in milliseconds.</param>
/// <param name="Events">The clip's events.</param>
/// <param name="RestLines">The lines after the events (floats, server bones and so on), kept as they are.</param>
/// <param name="Indent">The indent of the clip's lines (a tab in stock files).</param>
public sealed record AmdClip(
    string Name,
    string Playback,
    int LengthMs,
    IReadOnlyList<AmdEvent> Events,
    IReadOnlyList<string> RestLines,
    string Indent = "\t");

/// <summary>A parsed <c>.amd</c> file.</summary>
/// <param name="Version">The <c>version</c> line's number.</param>
/// <param name="Clips">The clips in file order (stock files sort them by name, the order of the <c>.ast</c>).</param>
/// <param name="TailLines">The lines after the last clip (the <c>BoneGroups</c> block in version 5), kept as they are.</param>
public sealed record AmdDocument(int Version, IReadOnlyList<AmdClip> Clips, IReadOnlyList<string> TailLines);

/// <summary>
/// Reads and writes Path of Exile 3.29.3d <c>.amd</c> animation metadata (UTF-16LE text, no BOM, CRLF).
/// A clip is a quoted name line, a playback line, a length line, an event count and three lines per event
/// (name, ms, position). Everything after a clip's events and after the last clip is kept line for line,
/// so <see cref="Write"/> gives back the bytes <see cref="Read"/> was given for a stock file.
/// </summary>
public static class PoeAmdFile
{
    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
    private static readonly Regex QuotedName = new("^\"([^\"]*)\"$", RegexOptions.CultureInvariant);
    private static readonly string[] Playbacks = ["once", "loop", "loopnoint"];

    /// <summary>Parses an <c>.amd</c> file.</summary>
    /// <exception cref="InvalidDataException">The text is not an <c>.amd</c> file this reader understands.</exception>
    public static AmdDocument Read(ReadOnlySpan<byte> amdBytes) => Read(amdBytes, out _, out _);

    internal static AmdDocument Read(ReadOnlySpan<byte> amdBytes, out List<int> starts, out int end)
    {
        if (amdBytes.Length >= 2 && amdBytes[0] == 0xFF && amdBytes[1] == 0xFE)
        {
            amdBytes = amdBytes[2..];
        }

        if (amdBytes.Length % 2 != 0)
        {
            throw new InvalidDataException(".amd file is not UTF-16LE text (odd byte count).");
        }

        string text = Utf16LeNoBom.GetString(amdBytes);
        if (text.Replace("\r\n", string.Empty, StringComparison.Ordinal).AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new InvalidDataException(".amd file must use CRLF line ends only (found a lone LF or CR).");
        }

        string[] lines = text.Split("\r\n");
        if (!lines[0].StartsWith("version ", StringComparison.Ordinal)
            || !int.TryParse(lines[0].AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int version)
            || version is < 1 or > 5)
        {
            string first = lines[0].Length > 40 ? lines[0][..40] + "..." : lines[0];
            throw new InvalidDataException($".amd file must start with 'version N', N from 1 to 5 (got '{first}').");
        }

        if (lines.Length < 2 || !int.TryParse(lines[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
        {
            throw new InvalidDataException(".amd file has no clip count line after the version line.");
        }

        starts = [];
        for (int i = 2; i < lines.Length - 1; i++)
        {
            if (QuotedName.IsMatch(lines[i].Trim()) && Playbacks.Contains(lines[i + 1].Trim(), StringComparer.Ordinal))
            {
                starts.Add(i);
            }
        }

        if (starts.Count != count)
        {
            throw new InvalidDataException($".amd count line says {count} clips, found {starts.Count}.");
        }

        int lastStart = starts.Count > 0 ? starts[^1] : 2;
        end = lines.Length;
        for (int i = lastStart; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("BoneGroups", StringComparison.Ordinal))
            {
                end = i;
                break;
            }
        }

        var clips = new List<AmdClip>(count);
        for (int n = 0; n < starts.Count; n++)
        {
            int s = starts[n];
            int e = n + 1 < starts.Count ? starts[n + 1] : end;
            string name = QuotedName.Match(lines[s].Trim()).Groups[1].Value;
            int lengthMs = ReadInt(lines, s + 2, e, name, "length", NumberStyles.None);
            int eventCount = ReadInt(lines, s + 3, e, name, "event count", NumberStyles.None);
            if (s + 4 + (3L * eventCount) > e)
            {
                throw new InvalidDataException($".amd clip '{name}' declares {eventCount} events but has too few lines.");
            }

            var events = new AmdEvent[eventCount];
            for (int k = 0; k < eventCount; k++)
            {
                int at = s + 4 + (3 * k);
                Match m = QuotedName.Match(lines[at].Trim());
                if (!m.Success)
                {
                    throw new InvalidDataException($".amd clip '{name}' event {k} has no quoted name (line {at + 1}).");
                }

                events[k] = new AmdEvent(m.Groups[1].Value, ReadInt(lines, at + 1, e, name, $"event {k} time", NumberStyles.AllowLeadingSign), lines[at + 2].Trim());
            }

            string playbackLine = lines[s + 1];
            clips.Add(new AmdClip(
                name,
                playbackLine.Trim(),
                lengthMs,
                events,
                lines[(s + 4 + (3 * eventCount))..e],
                playbackLine[..(playbackLine.Length - playbackLine.TrimStart().Length)]));
        }

        // The final CRLF (and any blank lines after the last clip's events) belong to the tail, not to the last clip,
        // so a clip appended later goes before them and the file still ends with CRLF.
        string[] tail = clips.Count == 0 ? lines[2..] : lines[end..];
        if (tail.Length == 0 && clips.Count > 0)
        {
            AmdClip lastClip = clips[^1];
            int keep = lastClip.RestLines.Count;
            while (keep > 0 && lastClip.RestLines[keep - 1].Length == 0)
            {
                keep--;
            }

            tail = [.. lastClip.RestLines.Skip(keep)];
            clips[^1] = lastClip with { RestLines = [.. lastClip.RestLines.Take(keep)] };
        }

        return new AmdDocument(version, clips, tail);
    }

    /// <summary>Writes an <c>.amd</c> file (UTF-16LE, no BOM, CRLF). Every string is written as it is.</summary>
    /// <exception cref="ArgumentException">A clip or event name contains a quote, or any string contains a line break.</exception>
    public static byte[] Write(AmdDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string? bad = FindUnwritable(doc);
        if (bad is not null)
        {
            throw new ArgumentException($".amd {bad} cannot be written: names must not contain quotes and no line may contain a line break.", nameof(doc));
        }

        var lines = new List<string> { $"version {doc.Version.ToString(CultureInfo.InvariantCulture)}", doc.Clips.Count.ToString(CultureInfo.InvariantCulture) };
        foreach (AmdClip clip in doc.Clips)
        {
            string i = clip.Indent;
            lines.Add($"\"{clip.Name}\"");
            lines.Add(i + clip.Playback);
            lines.Add(i + clip.LengthMs.ToString(CultureInfo.InvariantCulture));
            lines.Add(i + clip.Events.Count.ToString(CultureInfo.InvariantCulture));
            foreach (AmdEvent ev in clip.Events)
            {
                lines.Add($"{i}\"{ev.Name}\"");
                lines.Add($"{i}\t{ev.Ms.ToString(CultureInfo.InvariantCulture)}");
                lines.Add($"{i}\t{ev.Position}");
            }

            lines.AddRange(clip.RestLines);
        }

        lines.AddRange(doc.TailLines);
        return Utf16LeNoBom.GetBytes(string.Join("\r\n", lines));
    }

    private static string? FindUnwritable(AmdDocument doc)
    {
        static bool Breaks(string s) => s.AsSpan().IndexOfAny('\r', '\n') >= 0;
        static bool BadName(string s) => Breaks(s) || s.Contains('"', StringComparison.Ordinal);

        foreach (AmdClip clip in doc.Clips)
        {
            if (BadName(clip.Name) || Breaks(clip.Playback) || Breaks(clip.Indent) || clip.RestLines.Any(Breaks))
            {
                return $"clip '{clip.Name}'";
            }

            foreach (AmdEvent ev in clip.Events)
            {
                if (BadName(ev.Name) || Breaks(ev.Position))
                {
                    return $"event '{ev.Name}' of clip '{clip.Name}'";
                }
            }
        }

        return doc.TailLines.Any(Breaks) ? "tail" : null;
    }

    private static int ReadInt(string[] lines, int at, int end, string clip, string what, NumberStyles style)
    {
        if (at >= end || !int.TryParse(lines[at].Trim(), style, CultureInfo.InvariantCulture, out int value))
        {
            throw new InvalidDataException($".amd clip '{clip}' has no valid {what} (line {at + 1}).");
        }

        return value;
    }
}
