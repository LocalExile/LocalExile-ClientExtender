using System.Buffers.Binary;
using System.Diagnostics;

namespace LocalExile.Client.AssetPipeline.Audio;

public sealed record OggVorbisInfo(int Channels, int SampleRate, int FileSizeBytes);

/// <summary>
/// Transcodes custom audio (e.g. <c>.opus</c>, <c>.mp3</c>, <c>.wav</c>) into PoE 3.29 / FMOD-compatible
/// stereo Vorbis <c>.ogg</c> via <c>ffmpeg</c> and validates the resulting Ogg Vorbis bitstream header.
/// </summary>
public static class AudioTranscoder
{
    public const int DefaultSampleRate = 48000;
    public const int DefaultChannels = 2;

    public static OggVorbisInfo TranscodeToOggVorbis(
        string inputPath,
        string outputOggPath,
        int sampleRate = DefaultSampleRate,
        int channels = DefaultChannels,
        int quality = 5)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputOggPath);

        if (sampleRate < 8000 || sampleRate > 192000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Sample rate must be between 8000 and 192000 Hz.");
        }

        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channels must be 1 (mono) or 2 (stereo).");
        }

        if (quality < 0 || quality > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(quality), quality, "Vorbis quality must be between 0 and 10.");
        }

        string fullIn = Path.GetFullPath(inputPath);
        if (!File.Exists(fullIn))
        {
            throw new FileNotFoundException($"Source audio file not found: '{inputPath}'.", fullIn);
        }

        if (Path.EndsInDirectorySeparator(outputOggPath))
        {
            throw new IOException($"Output audio path '{outputOggPath}' is a directory; pass a target .ogg file path.");
        }

        string fullOut = Path.GetFullPath(outputOggPath);
        if (Path.EndsInDirectorySeparator(fullOut) || Directory.Exists(fullOut))
        {
            throw new IOException($"Output audio path '{outputOggPath}' is a directory; pass a target .ogg file path.");
        }

        string outDir = Path.GetDirectoryName(fullOut)
            ?? throw new IOException($"Output audio path '{outputOggPath}' has no parent directory.");
        Directory.CreateDirectory(outDir);

        string stagedOut = Path.Combine(outDir, $".audio-{Guid.NewGuid():N}.tmp");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(fullIn);
            psi.ArgumentList.Add("-vn");
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add(sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add(channels.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("libvorbis");
            psi.ArgumentList.Add("-q:a");
            psi.ArgumentList.Add(quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("ogg");
            psi.ArgumentList.Add(stagedOut);

            Process process;
            try
            {
                process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch ffmpeg.");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new InvalidOperationException($"Could not start 'ffmpeg' ({ex.Message}); ffmpeg must be on PATH.", ex);
            }

            using (process)
            {
                const int timeoutMs = 120_000;
                const int maxStderrChars = 4096;
                Task<string> stdoutTask = DrainBoundedAsync(process.StandardOutput, maxChars: 0);
                Task<string> stderrTask = DrainBoundedAsync(process.StandardError, maxChars: maxStderrChars);
                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { process.WaitForExit(5_000); } catch { }
                    try { Task.WaitAll([stdoutTask, stderrTask], 1_000); } catch { }
                    throw new InvalidOperationException($"ffmpeg timed out after {timeoutMs / 1000}s while transcoding '{inputPath}'.");
                }

                string stderr = stderrTask.GetAwaiter().GetResult();
                stdoutTask.GetAwaiter().GetResult();
                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException($"ffmpeg exited with code {process.ExitCode}: {stderr}");
                }
            }

            OggVorbisInfo info = ValidateOggVorbisFile(stagedOut);
            File.Move(stagedOut, fullOut, overwrite: true);
            return info;
        }
        finally
        {
            if (File.Exists(stagedOut))
            {
                try { File.Delete(stagedOut); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// Validates an Ogg Vorbis bitstream: verifies <c>"OggS"</c> page capture, BOS flag,
    /// <c>\x01vorbis</c> identification header, channel count, and sample rate.
    /// </summary>
    public static OggVorbisInfo ValidateOggVorbis(ReadOnlySpan<byte> oggBytes)
    {
        if (oggBytes.Length < 58)
        {
            throw new InvalidDataException($"Ogg Vorbis file too short ({oggBytes.Length} bytes).");
        }

        if (oggBytes[0] != (byte)'O' || oggBytes[1] != (byte)'g' || oggBytes[2] != (byte)'g' || oggBytes[3] != (byte)'S')
        {
            throw new InvalidDataException("Missing 'OggS' capture pattern.");
        }

        if (oggBytes[4] != 0)
        {
            throw new InvalidDataException($"Unsupported Ogg stream structure version {oggBytes[4]}.");
        }

        byte headerType = oggBytes[5];
        if ((headerType & 0x02) == 0)
        {
            throw new InvalidDataException("First Ogg page is missing the BOS (beginning-of-stream) flag.");
        }

        int segmentCount = oggBytes[26];
        int payloadOffset = 27 + segmentCount;
        if (payloadOffset + 30 > oggBytes.Length)
        {
            throw new InvalidDataException("Ogg page header truncated before Vorbis identification header.");
        }

        ReadOnlySpan<byte> ident = oggBytes.Slice(payloadOffset, 30);
        if (ident[0] != 0x01 ||
            ident[1] != (byte)'v' || ident[2] != (byte)'o' || ident[3] != (byte)'r' ||
            ident[4] != (byte)'b' || ident[5] != (byte)'i' || ident[6] != (byte)'s')
        {
            throw new InvalidDataException("Ogg stream is not Vorbis (missing \\x01vorbis identification header).");
        }

        uint vorbisVersion = BinaryPrimitives.ReadUInt32LittleEndian(ident.Slice(7, 4));
        if (vorbisVersion != 0)
        {
            throw new InvalidDataException($"Unsupported Vorbis version {vorbisVersion}.");
        }

        int channels = ident[11];
        int sampleRate = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(ident.Slice(12, 4)));
        if (channels <= 0 || sampleRate <= 0)
        {
            throw new InvalidDataException($"Invalid Vorbis audio parameters (channels={channels}, sampleRate={sampleRate}).");
        }

        return new OggVorbisInfo(channels, sampleRate, oggBytes.Length);
    }

    private static OggVorbisInfo ValidateOggVorbisFile(string oggPath)
    {
        using var fs = new FileStream(oggPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long fileLength = fs.Length;
        byte[] header = new byte[(int)Math.Min(fileLength, 4096)];
        int totalRead = 0;
        while (totalRead < header.Length)
        {
            int n = fs.Read(header, totalRead, header.Length - totalRead);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        OggVorbisInfo parsed = ValidateOggVorbis(header.AsSpan(0, totalRead));
        int byteLength = fileLength > int.MaxValue ? int.MaxValue : (int)fileLength;
        return new OggVorbisInfo(parsed.Channels, parsed.SampleRate, byteLength);
    }

    private static async Task<string> DrainBoundedAsync(StreamReader reader, int maxChars)
    {
        char[] buffer = new char[4096];
        var sb = maxChars > 0 ? new System.Text.StringBuilder(Math.Min(maxChars, 1024)) : null;
        bool truncated = false;
        while (true)
        {
            int read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (sb is null)
            {
                continue;
            }

            int remaining = maxChars - sb.Length;
            if (remaining > 0)
            {
                int toCopy = Math.Min(remaining, read);
                sb.Append(buffer, 0, toCopy);
                if (toCopy < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        if (sb is null)
        {
            return string.Empty;
        }

        if (truncated)
        {
            sb.Append("… (truncated)");
        }

        return sb.ToString();
    }
}
