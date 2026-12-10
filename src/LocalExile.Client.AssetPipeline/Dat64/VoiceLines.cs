using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// A new voice line for an existing NPC, declared in a <c>.datpatch.json</c> <c>voiceLines</c> list.
/// It becomes one <c>NPCTextAudio</c> row whose content-row-map key is <see cref="Id"/>; the server plays it with
/// <c>InstanceNpcs.TextAudio</c> (0x01c7) using that row index.
/// </summary>
public sealed record VoiceLineSpec
{
    /// <summary>New unique <c>NPCTextAudio.Id</c>; also the append entry key (<c>$ref:NPCTextAudio:&lt;Id&gt;</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Stock <c>NPCs.Id</c> of the speaker, e.g. <c>Metadata/NPC/Act1/Nessa</c>.</summary>
    public required string Npc { get; init; }

    /// <summary>Virtual path of the mod's <c>.ogg</c>, e.g. <c>Audio/Dialogue/NPC/Nessa/Mods/my-mod/Greeting.ogg</c>.</summary>
    public required string File { get; init; }

    /// <summary>Chat text shown with the line (empty for none).</summary>
    public string Text { get; init; } = "";
}

/// <summary>
/// Expands <see cref="DatPatchDocument.VoiceLines"/> into <c>NPCTextAudio</c> appends cloned from a stock line of the same NPC.
/// </summary>
/// <remarks>
/// The client plays dialogue files through the FMOD event chosen from the file's folder (game function at
/// 0x1429C5A20 in 3.29.3d), and mods cannot add events. A file therefore only plays if the NPC already has a stock
/// line whose file maps to the same event; that stock line is also the clone template (portrait, flags, timings).
/// </remarks>
public static class VoiceLineExpander
{
    private const string TableName = "NPCTextAudio";

    /// <summary>Returns <paramref name="doc"/> with its voice lines turned into <c>NPCTextAudio</c> append entries.</summary>
    public static DatPatchDocument Expand(DatPatchDocument doc, IDat64Source source, Dat64SchemaRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.VoiceLines.Count == 0)
        {
            return doc;
        }

        Dat64TableSchema ntaSchema = registry.GetRequiredTable(TableName);
        Dat64TableSchema npcSchema = registry.GetRequiredTable("NPCs");
        Dat64Table nta = ReadStock(source, TableName, doc.ModId);
        Dat64Table npcs = ReadStock(source, "NPCs", doc.ModId);
        int idOffset = Offset(ntaSchema, "Id");
        int monoOffset = Offset(ntaSchema, "Mono_AudioFile");
        int stereoOffset = Offset(ntaSchema, "Stereo_AudioFile");
        int npcsOffset = Offset(ntaSchema, "NPCs");
        int npcIdOffset = npcSchema.PrimaryIdColumn?.Offset ?? Offset(npcSchema, "Id");

        var appends = new List<DatAppendEntry>();
        foreach (VoiceLineSpec line in doc.VoiceLines)
        {
            string context = $"voice line '{line.Id}' in mod '{doc.ModId}'";
            if (string.IsNullOrWhiteSpace(line.Id) || string.IsNullOrWhiteSpace(line.Npc) || string.IsNullOrWhiteSpace(line.File))
            {
                throw new InvalidOperationException($"Every voice line needs 'id', 'npc' and 'file' ({context}).");
            }

            string file = line.File.Replace('\\', '/').TrimStart('/');
            if (!file.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Voice line file '{line.File}' must be an .ogg ({context}).");
            }

            string? eventKey = DialogueEventKey(file)
                ?? throw new InvalidOperationException($"Voice line file '{line.File}' must be under 'Audio/Dialogue/' ({context}).");

            if (nta.FindRowByString(idOffset, line.Id, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidOperationException($"NPCTextAudio already has a stock row with Id '{line.Id}' ({context}).");
            }

            int npcRow = npcs.FindRowByString(npcIdOffset, line.Npc, StringComparison.OrdinalIgnoreCase);
            if (npcRow < 0)
            {
                throw new InvalidOperationException($"Unknown NPC '{line.Npc}': no stock NPCs row has that Id ({context}).");
            }

            int template = -1;
            var npcEvents = new SortedSet<string>(StringComparer.Ordinal);
            for (int r = 0; r < nta.RowCount && template < 0; r++)
            {
                if (!nta.ReadForeignRowArray(r, npcsOffset).Contains((ulong)npcRow))
                {
                    continue;
                }

                foreach (string stockFile in new[] { nta.ReadString(r, monoOffset), nta.ReadString(r, stereoOffset) })
                {
                    string? stockKey = DialogueEventKey(stockFile);
                    if (stockKey is null)
                    {
                        continue;
                    }

                    npcEvents.Add(stockKey);
                    if (stockKey == eventKey)
                    {
                        template = r;
                    }
                }
            }

            if (template < 0)
            {
                string known = npcEvents.Count == 0 ? "none" : string.Join(", ", npcEvents.Select(e => "Audio/" + e + "/"));
                throw new InvalidOperationException(
                    $"Voice line file '{line.File}' would play through FMOD event 'event:/{eventKey}', which no stock line of '{line.Npc}' uses, " +
                    $"so the client would not play it. Put the file in a folder the NPC already uses ({known}) ({context}).");
            }

            appends.Add(new DatAppendEntry
            {
                Key = line.Id,
                CloneFromRow = template,
                Fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = JsonSerializer.SerializeToElement(line.Id),
                    ["Text"] = JsonSerializer.SerializeToElement(line.Text ?? ""),
                    ["Mono_AudioFile"] = JsonSerializer.SerializeToElement(file),
                    ["Stereo_AudioFile"] = JsonSerializer.SerializeToElement(""),
                    ["HasStereo"] = JsonSerializer.SerializeToElement(false),
                    ["Video"] = JsonSerializer.SerializeToElement(""),
                    ["NPCs"] = JsonSerializer.SerializeToElement(new[] { npcRow }),
                },
            });
        }

        var tables = new Dictionary<string, DatTablePatch>(doc.Tables, StringComparer.OrdinalIgnoreCase);
        tables[TableName] = tables.TryGetValue(TableName, out DatTablePatch? existing)
            ? existing with { Append = [.. existing.Append, .. appends] }
            : new DatTablePatch { Append = appends };
        return doc with { Tables = tables, VoiceLines = [] };
    }

    /// <summary>
    /// Folder key of the FMOD event the client uses for a dialogue file, or <see langword="null"/> outside <c>Audio/Dialogue/</c>.
    /// <c>Audio/Dialogue/NPC/&lt;Name&gt;/…</c> and <c>Audio/Dialogue/Character/&lt;Name&gt;/…</c> share one event per name;
    /// any other folder (including <c>NPC/BetrayalLeague</c>, which the client special-cases) is compared whole, which is stricter.
    /// </summary>
    public static string? DialogueEventKey(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        string p = path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        if (!p.StartsWith("audio/dialogue/", StringComparison.Ordinal))
        {
            return null;
        }

        string[] parts = p.Split('/');
        if (parts.Length >= 5 && parts[2] is "npc" or "character" && parts[3] != "betrayalleague")
        {
            return $"dialogue/{parts[2]}/{parts[3]}";
        }

        return p["audio/".Length..p.LastIndexOf('/')];
    }

    private static int Offset(Dat64TableSchema schema, string column) =>
        schema.TryResolveColumn(column, out Dat64ColumnSchema? col) && col is not null
            ? col.Offset
            : throw new InvalidOperationException($"Schema for '{schema.Name}' has no column '{column}'.");

    private static Dat64Table ReadStock(IDat64Source source, string table, string modId) =>
        source.TryReadTable(table, out byte[] bytes)
            ? Dat64Table.Parse(bytes)
            : throw new FileNotFoundException($"Voice lines in mod '{modId}' need the stock table 'Data/{table}.datc64'.", $"Data/{table}.datc64");
}
