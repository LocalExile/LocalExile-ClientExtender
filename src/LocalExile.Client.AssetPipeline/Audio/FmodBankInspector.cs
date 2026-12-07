using System.Buffers.Binary;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Audio;

/// <summary>
/// Metadata for a RIFF chunk encountered inside an FMOD Studio <c>.bank</c> container.
/// </summary>
public sealed record FmodChunkInfo(
    string Id,
    string? ListType,
    long Offset,
    int Size);

/// <summary>
/// Parsed <c>FSB5</c> embedded sample bank header inside an FMOD <c>.bank</c> <c>SND </c> chunk.
/// </summary>
public sealed record FmodFsb5Info(
    uint Version,
    uint SampleCount,
    uint SampleHeaderBytes,
    uint NameTableBytes,
    uint DataBytes,
    uint Mode,
    string ModeName,
    IReadOnlyList<string> SampleNames);

/// <summary>
/// Read-only inspection summary of an FMOD Studio <c>.bank</c> or <c>.strings.bank</c> file
/// (RIFF <c>FEV </c> header, bank GUID, event GUIDs, string-table metadata, and embedded <c>FSB5</c> header).
/// </summary>
public sealed record FmodBankInfo(
    uint FormatVersion,
    uint CompatVersion,
    Guid? BankGuid,
    bool IsStringsBank,
    uint? StringTableVersion,
    int StringTableBytes,
    IReadOnlyList<Guid> EventGuids,
    FmodFsb5Info? SoundBank,
    IReadOnlyList<FmodChunkInfo> TopLevelChunks,
    long FileSizeBytes);

/// <summary>
/// Pure-C# read-only inspector for FMOD Studio <c>.bank</c> and <c>.strings.bank</c> files
/// (matching Path of Exile 3.29.3d <c>FMOD/Desktop/*.bank</c> RIFF <c>FEV </c> containers).
/// </summary>
public static class FmodBankInspector
{
    private const uint FourCcRiff = 0x46464952u; // "RIFF"
    private const uint FourCcFev = 0x20564546u;  // "FEV "
    private const uint FourCcFmt = 0x20544D46u;  // "FMT "
    private const uint FourCcList = 0x5453494Cu; // "LIST"
    private const uint FourCcProj = 0x4A4F5250u; // "PROJ"
    private const uint FourCcBnki = 0x494B4E42u; // "BNKI"
    private const uint FourCcEvts = 0x53545645u; // "EVTS"
    private const uint FourCcEvnt = 0x544E5645u; // "EVNT"
    private const uint FourCcEvtb = 0x42545645u; // "EVTB"
    private const uint FourCcStdt = 0x54445453u; // "STDT"
    private const uint FourCcSnd = 0x20444E53u;  // "SND "
    private const uint FourCcFsb5 = 0x35425346u; // "FSB5"
    private const int Fsb5HeaderSize = 60;

    /// <summary>Inspects an FMOD Studio <c>.bank</c> file on disk without modifying it.</summary>
    public static FmodBankInfo InspectFile(string bankPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(bankPath);
        if (!File.Exists(bankPath))
        {
            throw new FileNotFoundException($"FMOD bank file not found: '{bankPath}'.", bankPath);
        }

        return Inspect(File.ReadAllBytes(bankPath));
    }

    /// <summary>Inspects raw FMOD Studio <c>.bank</c> bytes (RIFF <c>FEV </c> container).</summary>
    public static FmodBankInfo Inspect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            throw new InvalidDataException($"FMOD bank data too short ({data.Length} bytes).");
        }

        uint riffMagic = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]);
        if (riffMagic != FourCcRiff)
        {
            throw new InvalidDataException($"Invalid FMOD bank header: expected 'RIFF', got '{FourCcToString(riffMagic)}'.");
        }

        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        uint formType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        if (formType != FourCcFev)
        {
            throw new InvalidDataException($"Unsupported RIFF form type '{FourCcToString(formType)}' (expected 'FEV ').");
        }

        long riffEnd = Math.Min((long)data.Length, 8L + riffSize);
        uint formatVersion = 0;
        uint compatVersion = 0;
        Guid? bankGuid = null;
        bool isStringsBank = false;
        uint? stringTableVersion = null;
        int stringTableBytes = 0;
        var eventGuids = new List<Guid>();
        FmodFsb5Info? soundBank = null;
        var topLevelChunks = new List<FmodChunkInfo>();

        int pos = 12;
        while (pos + 8 <= riffEnd)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            int chunkSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4)));
            int payloadStart = pos + 8;
            if (chunkSize < 0 || payloadStart + chunkSize > data.Length)
            {
                throw new InvalidDataException($"Truncated FMOD RIFF chunk '{FourCcToString(chunkId)}' at offset 0x{pos:X} (size={chunkSize}).");
            }

            ReadOnlySpan<byte> payload = data.Slice(payloadStart, chunkSize);
            string? listType = null;

            if (chunkId == FourCcFmt && payload.Length >= 8)
            {
                formatVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                compatVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
            }
            else if (chunkId == FourCcList && payload.Length >= 4)
            {
                uint lt = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                listType = FourCcToString(lt);
                if (lt == FourCcProj)
                {
                    ParseProjList(
                        payload[4..],
                        ref bankGuid,
                        ref isStringsBank,
                        ref stringTableVersion,
                        ref stringTableBytes,
                        eventGuids);
                }
            }
            else if (chunkId == FourCcSnd && payload.Length >= Fsb5HeaderSize)
            {
                soundBank ??= TryParseFsb5(payload);
            }

            topLevelChunks.Add(new FmodChunkInfo(FourCcToString(chunkId), listType, pos, chunkSize));
            pos = payloadStart + chunkSize + (chunkSize & 1);
        }

        return new FmodBankInfo(
            formatVersion,
            compatVersion,
            bankGuid,
            isStringsBank,
            stringTableVersion,
            stringTableBytes,
            eventGuids,
            soundBank,
            topLevelChunks,
            data.Length);
    }

    /// <summary>Maps an FMOD <c>FSB5</c> audio codec mode code to a readable name.</summary>
    public static string GetFsb5ModeName(uint mode) => mode switch
    {
        1u => "PCM8",
        2u => "PCM16",
        3u => "PCM24",
        4u => "PCM32",
        5u => "PCMFLOAT",
        6u => "GCADPCM",
        7u => "IMAADPCM",
        8u => "VAG",
        9u => "HEVAG",
        10u => "XMA",
        11u => "MPEG",
        12u => "CELT",
        13u => "AT9",
        14u => "XWMA",
        15u => "VORBIS",
        16u => "FADPCM",
        17u => "OPUS",
        _ => $"Unknown({mode})",
    };

    private static void ParseProjList(
        ReadOnlySpan<byte> projPayload,
        ref Guid? bankGuid,
        ref bool isStringsBank,
        ref uint? stringTableVersion,
        ref int stringTableBytes,
        List<Guid> eventGuids)
    {
        int pos = 0;
        while (pos + 8 <= projPayload.Length)
        {
            uint subId = BinaryPrimitives.ReadUInt32LittleEndian(projPayload.Slice(pos, 4));
            int subSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(projPayload.Slice(pos + 4, 4)));
            int pStart = pos + 8;
            if (subSize < 0 || pStart + subSize > projPayload.Length)
            {
                break;
            }

            ReadOnlySpan<byte> subPayload = projPayload.Slice(pStart, subSize);

            if (subId == FourCcBnki && subPayload.Length >= 16)
            {
                bankGuid = new Guid(subPayload[..16]);
            }
            else if (subId == FourCcStdt && subPayload.Length > 0)
            {
                isStringsBank = true;
                stringTableBytes = subPayload.Length;
                if (subPayload.Length >= 4)
                {
                    stringTableVersion = BinaryPrimitives.ReadUInt32LittleEndian(subPayload[..4]);
                }
            }
            else if (subId == FourCcList && subPayload.Length >= 4)
            {
                uint subListType = BinaryPrimitives.ReadUInt32LittleEndian(subPayload[..4]);
                if (subListType == FourCcEvts)
                {
                    ParseEvtsList(subPayload[4..], eventGuids);
                }
            }

            pos = pStart + subSize + (subSize & 1);
        }
    }

    private static void ParseEvtsList(ReadOnlySpan<byte> evtsPayload, List<Guid> eventGuids)
    {
        int pos = 0;
        while (pos + 8 <= evtsPayload.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(evtsPayload.Slice(pos, 4));
            int chunkSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(evtsPayload.Slice(pos + 4, 4)));
            int pStart = pos + 8;
            if (chunkSize < 0 || pStart + chunkSize > evtsPayload.Length)
            {
                break;
            }

            ReadOnlySpan<byte> payload = evtsPayload.Slice(pStart, chunkSize);
            if (chunkId == FourCcList && payload.Length >= 4 &&
                BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]) == FourCcEvnt)
            {
                ParseEvntList(payload[4..], eventGuids);
            }

            pos = pStart + chunkSize + (chunkSize & 1);
        }
    }

    private static void ParseEvntList(ReadOnlySpan<byte> evntPayload, List<Guid> eventGuids)
    {
        int pos = 0;
        while (pos + 8 <= evntPayload.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(evntPayload.Slice(pos, 4));
            int chunkSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(evntPayload.Slice(pos + 4, 4)));
            int pStart = pos + 8;
            if (chunkSize < 0 || pStart + chunkSize > evntPayload.Length)
            {
                break;
            }

            if (chunkId == FourCcEvtb && chunkSize >= 16)
            {
                eventGuids.Add(new Guid(evntPayload.Slice(pStart, 16)));
            }

            pos = pStart + chunkSize + (chunkSize & 1);
        }
    }

    private static FmodFsb5Info? TryParseFsb5(ReadOnlySpan<byte> sndPayload)
    {
        // FMOD may prepend up to 32 alignment padding zero bytes before the 'FSB5' signature.
        int fsbOffset = -1;
        int searchLimit = Math.Min(sndPayload.Length - Fsb5HeaderSize, 256);
        for (int i = 0; i <= searchLimit; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(sndPayload.Slice(i, 4)) == FourCcFsb5)
            {
                fsbOffset = i;
                break;
            }
        }

        if (fsbOffset < 0)
        {
            return null;
        }

        ReadOnlySpan<byte> fsb = sndPayload[fsbOffset..];
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(fsb.Slice(4, 4));
        uint sampleCount = BinaryPrimitives.ReadUInt32LittleEndian(fsb.Slice(8, 4));
        uint sampleHeaderBytes = BinaryPrimitives.ReadUInt32LittleEndian(fsb.Slice(12, 4));
        uint nameTableBytes = BinaryPrimitives.ReadUInt32LittleEndian(fsb.Slice(16, 4));
        uint dataBytes = BinaryPrimitives.ReadUInt32LittleEndian(fsb.Slice(20, 4));
        uint mode = BinaryPrimitives.ReadUInt32LittleEndian(fsb.Slice(24, 4));

        var sampleNames = new List<string>();
        long nameTableStart = Fsb5HeaderSize + (long)sampleHeaderBytes;
        if (nameTableBytes > 0 && sampleCount > 0 && nameTableStart + nameTableBytes <= fsb.Length)
        {
            ReadOnlySpan<byte> nameTable = fsb.Slice(checked((int)nameTableStart), checked((int)nameTableBytes));
            uint maxNames = Math.Min(sampleCount, (uint)(nameTable.Length / 4));
            for (uint i = 0; i < maxNames; i++)
            {
                int strOff = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(nameTable.Slice((int)(i * 4), 4)));
                if ((uint)strOff >= (uint)nameTable.Length)
                {
                    continue;
                }

                int end = strOff;
                while (end < nameTable.Length && nameTable[end] != 0)
                {
                    end++;
                }

                sampleNames.Add(Encoding.UTF8.GetString(nameTable.Slice(strOff, end - strOff)));
            }
        }

        return new FmodFsb5Info(
            version,
            sampleCount,
            sampleHeaderBytes,
            nameTableBytes,
            dataBytes,
            mode,
            GetFsb5ModeName(mode),
            sampleNames);
    }

    private static string FourCcToString(uint fourCc)
    {
        Span<char> chars = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            byte b = (byte)((fourCc >> (i * 8)) & 0xFF);
            chars[i] = b is >= 0x20 and <= 0x7E ? (char)b : '.';
        }

        return new string(chars);
    }
}
