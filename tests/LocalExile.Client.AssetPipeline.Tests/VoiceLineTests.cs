using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class VoiceLineTests
{
    private const int NtaStride = 127;
    private const int NtaNpcsOffset = 70;
    private const int NtaPortraitOffset = 86;
    private const int NtaCharactersOffset = 8;
    private const int NtaCooldownOffset = 107;

    private static readonly Dat64SchemaRegistry Schema = Dat64SchemaRegistry.LoadDefault329();

    [Fact]
    public void NpcTextAudio_IsAppendableWithVerifiedStride()
    {
        Assert.Contains("NPCTextAudio", Dat64SchemaRegistry.AppendableRegistryTables);
        Dat64TableSchema table = Schema.GetRequiredTable("NPCTextAudio");
        Assert.Equal(NtaStride, table.RowStride);
        Assert.True(table.TryResolveColumn("NPCs", out Dat64ColumnSchema? npcs));
        Assert.Equal(NtaNpcsOffset, npcs!.Offset);
        Assert.True(table.TryResolveColumn("NPCPortrait", out Dat64ColumnSchema? portrait));
        Assert.Equal(NtaPortraitOffset, portrait!.Offset);
    }

    [Fact]
    public void Merge_ExpandsVoiceLineIntoClonedNpcTextAudioRow()
    {
        DatPatchDocument doc = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "voice-example",
          "voiceLines": [
            { "id": "VoiceExample_NessaHello", "npc": "Metadata/NPC/Act1/Nessa",
              "text": "Hello, exile.", "file": "Audio\\Dialogue\\NPC\\Nessa\\VoiceExample_Hello.ogg" }
          ]
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [doc], Schema);

        Assert.Equal(4, result.RowMap.Tables["NPCTextAudio"].Entries["VoiceExample_NessaHello"].RowIndex);
        Dat64Table merged = Dat64Table.Parse(result.MergedTables["NPCTextAudio"]);
        Assert.Equal(5, merged.RowCount);
        Assert.Equal("VoiceExample_NessaHello", merged.ReadString(4, 0));
        Assert.Equal("Hello, exile.", merged.ReadString(4, 24));
        Assert.Equal("Audio/Dialogue/NPC/Nessa/VoiceExample_Hello.ogg", merged.ReadString(4, 32));
        Assert.Equal(string.Empty, merged.ReadString(4, 40));
        Assert.False(merged.ReadBool(4, 48));
        Assert.Equal([0UL], merged.ReadForeignRowArray(4, NtaNpcsOffset));
        // Cloned from Nessa's own stock line (row 1), not row 0 ...
        Assert.Equal(7UL, merged.ReadForeignRow(4, NtaPortraitOffset));
        // ... but without that line's class restriction and shared cooldown.
        Assert.Equal([2UL], merged.ReadForeignRowArray(1, NtaCharactersOffset));
        Assert.Empty(merged.ReadForeignRowArray(4, NtaCharactersOffset));
        Assert.Empty(merged.ReadForeignRowArray(4, NtaCooldownOffset));
    }

    [Fact]
    public void Merge_MatchesStereoOnlyCharacterFolderAndPicksThatTemplate()
    {
        VoiceLineSpec line = Line(file: "Audio/Dialogue/Character/Templar/Mods/voice-example/a.ogg") with { Npc = "Metadata/NPC/Act1/Tarkleigh" };

        DatPatchMergeResult result = DatPatchMerger.Merge(
            BuildStock(), [new DatPatchDocument { ModId = "voice-example", VoiceLines = [line] }], Schema);

        Dat64Table merged = Dat64Table.Parse(result.MergedTables["NPCTextAudio"]);
        Assert.Equal(4UL, merged.ReadForeignRow(4, NtaPortraitOffset)); // stock row 3, not Tarkleigh's first line (portrait 3)
        Assert.Equal([1UL], merged.ReadForeignRowArray(4, NtaNpcsOffset));
    }

    [Fact]
    public void Merge_TwoModsWithVoiceLinesGetOwnRowsAndClashingIdsFail()
    {
        DatPatchDocument a = new() { ModId = "mod-a", VoiceLines = [Line() with { Id = "A_Line" }] };
        DatPatchDocument b = new() { ModId = "mod-b", VoiceLines = [Line() with { Id = "B_Line" }] };

        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [a, b], Schema);

        Assert.Equal(4, result.RowMap.Tables["NPCTextAudio"].Entries["A_Line"].RowIndex);
        Assert.Equal(5, result.RowMap.Tables["NPCTextAudio"].Entries["B_Line"].RowIndex);
        DatPatchDocument clash = b with { VoiceLines = [Line() with { Id = "A_Line" }] };
        Assert.ThrowsAny<Exception>(() => DatPatchMerger.Merge(BuildStock(), [a, clash], Schema));
    }

    [Fact]
    public void Merge_AppendsVoiceLinesAfterExplicitNpcTextAudioRows()
    {
        DatPatchDocument doc = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "voice-example",
          "tables": { "NPCTextAudio": { "append": [ { "key": "explicit_row", "cloneFromRow": 0, "fields": { "Id": "ExplicitRow" } } ] } },
          "voiceLines": [ { "id": "Line2", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/l2.ogg" } ]
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [doc], Schema);

        Assert.Equal(4, result.RowMap.Tables["NPCTextAudio"].Entries["explicit_row"].RowIndex);
        Assert.Equal(5, result.RowMap.Tables["NPCTextAudio"].Entries["Line2"].RowIndex);
    }

    [Theory]
    [InlineData("Audio/Dialogue/Mods/VoiceExample/hello.ogg", "event:/dialogue/mods/voiceexample")]
    [InlineData("Audio/Dialogue/NPC/Tarkleigh/hello.ogg", "event:/dialogue/npc/tarkleigh")]
    public void Merge_RejectsFileOutsideTheNpcsEventFolders(string file, string expectedEvent)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Expand(Line(file: file)));
        Assert.Contains(expectedEvent, ex.Message, StringComparison.Ordinal);
        Assert.Contains("Audio/Dialogue/NPC/Nessa/", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Metadata/NPC/Act1/Nobody", "", "Unknown NPC")]
    [InlineData("Metadata/NPC/Act1/Nessa", "NessaIntro1", "already has a stock row")]
    public void Expand_RejectsUnknownNpcAndStockIdCollision(string npc, string id, string expected)
    {
        VoiceLineSpec line = Line() with { Npc = npc, Id = id.Length == 0 ? "NewLine" : id };
        var ex = Assert.Throws<InvalidOperationException>(() => Expand(line));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Audio/Dialogue/NPC/Nessa/hello.wav", ".ogg")]
    [InlineData("Art/Nessa/hello.ogg", "Audio/Dialogue/")]
    [InlineData("Audio/Dialogue/NPC/Nessa/../Tarkleigh/hello.ogg", "plain relative path")]
    [InlineData("C:/Audio/Dialogue/NPC/Nessa/hello.ogg", "plain relative path")]
    [InlineData("/Audio/Dialogue/NPC/Nessa/hello.ogg", "plain relative path")]
    [InlineData("\\Audio\\Dialogue\\NPC\\Nessa\\hello.ogg", "plain relative path")]
    [InlineData("", "needs 'id', 'npc' and 'file'")]
    public void Expand_RejectsBadFilePaths(string file, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Expand(Line(file: file)));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Expand_HandlesNullNpcTextAudioTablePatch_TrimsIdAndNpc_AndGuardsNullElement()
    {
        // "tables": { "NPCTextAudio": null } must not throw NullReferenceException.
        DatPatchDocument docWithNullTable = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "voice-null-table",
          "tables": { "NPCTextAudio": null },
          "voiceLines": [
            { "id": "  Trimmed_Line  ", "npc": "  Metadata/NPC/Act1/Nessa  ",
              "text": "Hi", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/Trim.ogg" }
          ]
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [docWithNullTable], Schema);
        Assert.True(result.RowMap.Tables["NPCTextAudio"].Entries.ContainsKey("Trimmed_Line"));
        Dat64Table merged = Dat64Table.Parse(result.MergedTables["NPCTextAudio"]);
        Assert.Equal("Trimmed_Line", merged.ReadString(4, 0));

        // Null entry inside voiceLines array must be rejected cleanly, not crash with NRE.
        Assert.NotNull(VoiceLineExpander.ShapeProblem(null));
        DatPatchDocument docWithNullLine = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "voice-null-elem",
          "voiceLines": [ null ]
        }
        """);
        Assert.Throws<InvalidOperationException>(() => VoiceLineExpander.Expand(docWithNullLine, BuildStock(), Schema));
    }

    [Theory]
    [InlineData("Audio/Dialogue/NPC/Nessa/ne01c.ogg", "dialogue/npc/nessa")]
    [InlineData("Audio/Dialogue/NPC/Nessa/Sub/x.ogg", "dialogue/npc/nessa")]
    [InlineData("audio\\dialogue\\character\\Witch\\w.ogg", "dialogue/character/witch")]
    [InlineData("Audio/Dialogue/NPC/BetrayalLeague/Aisling/a.ogg", "dialogue/npc/betrayalleague/aisling")]
    [InlineData("Audio/Dialogue/Mods/X/a.ogg", "dialogue/mods/x")]
    [InlineData("Audio/Sound Effects/a.ogg", null)]
    [InlineData("", null)]
    public void DialogueEventKey_FollowsClientFolderRule(string path, string? expected)
    {
        Assert.Equal(expected, VoiceLineExpander.DialogueEventKey(path));
    }

    private static VoiceLineSpec Line(string file = "Audio/Dialogue/NPC/Nessa/hello.ogg") => new()
    {
        Id = "NewLine",
        Npc = "Metadata/NPC/Act1/Nessa",
        File = file,
    };

    private static DatPatchDocument Expand(VoiceLineSpec line) =>
        VoiceLineExpander.Expand(new DatPatchDocument { ModId = "voice-example", VoiceLines = [line] }, BuildStock(), Schema);

    private static InMemoryDat64Source BuildStock() => new(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["NPCs"] = BuildNpcs("Metadata/NPC/Act1/Nessa", "Metadata/NPC/Act1/Tarkleigh"),
        ["NPCTextAudio"] = BuildNpcTextAudio(
            ("TarkleighIntro1", "Audio/Dialogue/NPC/Tarkleigh/ta01.ogg", "", 1UL, 3UL, false),
            ("NessaIntro1", "Audio/Dialogue/NPC/Nessa/ne01c.ogg", "", 0UL, 7UL, true),
            ("NessaGone", "", "", 0UL, 9UL, false),
            ("TarkleighTemplar", "", "Audio/Dialogue/Character/Templar/t1.ogg", 1UL, 4UL, false)),
    });

    private static byte[] BuildNpcs(params string[] ids)
    {
        Dat64TableSchema schema = Schema.GetRequiredTable("NPCs");
        int idOffset = schema.PrimaryIdColumn!.Offset;
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong emptyOff = AppendStr(varMs, string.Empty);
        byte[] rows = new byte[schema.RowStride * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            Span<byte> row = rows.AsSpan(i * schema.RowStride, schema.RowStride);
            foreach (Dat64ColumnSchema col in schema.Columns.Where(c => c.Type == Dat64ColumnType.String && !c.IsArray))
            {
                BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(col.Offset, 8), emptyOff);
            }

            BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(idOffset, 8), AppendStr(varMs, ids[i]));
        }

        return new Dat64Table(ids.Length, schema.RowStride, rows, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildNpcTextAudio(params (string Id, string Mono, string Stereo, ulong Npc, ulong Portrait, bool Restricted)[] lines)
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong emptyOff = AppendStr(varMs, string.Empty);
        byte[] rows = new byte[NtaStride * lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            byte[] row = new byte[NtaStride];
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), AppendStr(varMs, lines[i].Id));
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(24, 8), AppendStr(varMs, "stock text"));
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(32, 8), AppendStr(varMs, lines[i].Mono));
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(40, 8), AppendStr(varMs, lines[i].Stereo));
            if (lines[i].Restricted)
            {
                Dat64TablePatcher.WriteArrayHeader(row, NtaCharactersOffset, 1UL, AppendForeignRowArray(varMs, [2UL]));
                Dat64TablePatcher.WriteArrayHeader(row, NtaCooldownOffset, 1UL, AppendForeignRowArray(varMs, [5UL]));
            }

            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(50, 8), emptyOff);
            Dat64TablePatcher.WriteArrayHeader(row, NtaNpcsOffset, 1UL, AppendForeignRowArray(varMs, [lines[i].Npc]));
            Dat64TablePatcher.WriteForeignRow(row, NtaPortraitOffset, lines[i].Portrait);
            row.CopyTo(rows, i * NtaStride);
        }

        return new Dat64Table(lines.Length, NtaStride, rows, varMs.ToArray()).Serialize();
    }

    private static void WriteSentinel(MemoryStream ms)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, Dat64Table.Sentinel);
        ms.Write(buf);
    }

    private static ulong AppendStr(MemoryStream ms, string s)
    {
        ulong off = (ulong)ms.Length;
        ms.Write(Encoding.Unicode.GetBytes(s));
        ms.Write([0, 0, 0, 0]);
        return off;
    }

    private static ulong AppendForeignRowArray(MemoryStream ms, ulong[] values)
    {
        ulong off = (ulong)ms.Length;
        Span<byte> buf = stackalloc byte[16];
        foreach (ulong v in values)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], v);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[8..16], 0UL);
            ms.Write(buf);
        }

        return off;
    }
}
