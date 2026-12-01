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
        ArgumentException.ThrowIfNullOrEmpty(inputPath);
        ArgumentException.ThrowIfNullOrEmpty(outputOggPath);

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException($"源 音频 文件 未找到: '{inputPath}'。", inputPath);
        }

        string? outDir = Path.GetDirectoryName(outputOggPath);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add(channels.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("libvorbis");
        psi.ArgumentList.Add("-q:a");
        psi.ArgumentList.Add(quality.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(outputOggPath);

        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("无法launch ffmpeg。");
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg exited 带有 代码 {process.ExitCode}: {stderr}");
        }

        byte[] oggBytes = File.ReadAllBytes(outputOggPath);
        return ValidateOggVorbis(oggBytes);
    }

    /// <summary>
    /// Validates an Ogg Vorbis bitstream: verifies <c>"OggS"</c> page capture, BOS flag,
    /// <c>\x01vorbis</c> identification header, channel count, and sample rate.
    /// </summary>
    public static OggVorbisInfo ValidateOggVorbis(ReadOnlySpan<byte> oggBytes)
    {
        if (oggBytes.Length < 58)
        {
            throw new InvalidDataException($"Ogg Vorbis 文件 过短 ({oggBytes.Length} 字节)。");
        }

        if (oggBytes[0] != (byte)'O' || oggBytes[1] != (byte)'g' || oggBytes[2] != (byte)'g' || oggBytes[3] != (byte)'S')
        {
            throw new InvalidDataException("缺失 'OggS' capture pattern。");
        }

        if (oggBytes[4] != 0)
        {
            throw new InvalidDataException($"不支持的 Ogg 流 structure 版本 {oggBytes[4]}。");
        }

        byte headerType = oggBytes[5];
        if ((headerType & 0x02) == 0)
        {
            throw new InvalidDataException("第一个 Ogg 页 缺失 BOS (beginning-的-流) 标志。");
        }

        int segmentCount = oggBytes[26];
        int payloadOffset = 27 + segmentCount;
        if (payloadOffset + 30 > oggBytes.Length)
        {
            throw new InvalidDataException("Ogg 页 文件头 被截断 之前 Vorbis identification 文件头。");
        }

        ReadOnlySpan<byte> ident = oggBytes.Slice(payloadOffset, 30);
        if (ident[0] != 0x01 ||
            ident[1] != (byte)'v' || ident[2] != (byte)'o' || ident[3] != (byte)'r' ||
            ident[4] != (byte)'b' || ident[5] != (byte)'i' || ident[6] != (byte)'s')
        {
            throw new InvalidDataException("Ogg 流 不是 Vorbis (缺失 \\x01vorbis identification 文件头)。");
        }

        uint vorbisVersion = BinaryPrimitives.ReadUInt32LittleEndian(ident.Slice(7, 4));
        if (vorbisVersion != 0)
        {
            throw new InvalidDataException($"不支持的 Vorbis 版本 {vorbisVersion}。");
        }

        int channels = ident[11];
        int sampleRate = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(ident.Slice(12, 4)));
        if (channels <= 0 || sampleRate <= 0)
        {
            throw new InvalidDataException($"无效的 Vorbis 音频 参数 (channels={channels}, sampleRate={sampleRate})。");
        }

        return new OggVorbisInfo(channels, sampleRate, oggBytes.Length);
    }
}
