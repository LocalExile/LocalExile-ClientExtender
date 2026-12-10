# Voice Lines Example (`voice-lines-example`)

Adds one new voice line for Nessa (Lioneye's Watch). The mod has:

- `client/patches/voice-lines.datpatch.json`: one `voiceLines` entry. At merge time it becomes a new `NPCTextAudio` row, cloned from one of Nessa's stock lines.
- `client/Audio/Dialogue/NPC/Nessa/Mods/voice-lines-example/Greeting.ogg`: the line's audio, served by the file overlay. It is a 2-second synthesized chime made for this example.

The file sits under Nessa's own dialogue folder because the client plays `Audio/Dialogue/NPC/Nessa/...` through the FMOD event `event:/dialogue/npc/nessa`. A new folder such as `Audio/Dialogue/Mods/...` would need a new FMOD event, and the client would not play it. The merge rejects such a file.

```bash
nativemods validate examples/DualMod.VoiceLines
nativemods merge --stock /path/to/LocalExile/Client --out ./Client/Mods/.merged-cache examples/DualMod.VoiceLines
# NPCTextAudio: 27828 -> 27829 rows; content-row-map.json maps VoiceLinesExample_NessaGreeting to row 27828
```

## Playing it from the server

Send S→C `0x01c7` (TextAudio) with Nessa's `NPCs` row and the new row from `content-row-map.json`:

```csharp
var rows = ServerContentRowMap.TryLoadFromLocalExileRoot(localExileRoot)!;
ushort line = (ushort)rows.RequireRowIndex("NPCTextAudio", "VoiceLinesExample_NessaGreeting");
// u16 0x01c7, u32 object id (0: heard everywhere), u32 0, u16 0, u16 NPCs row (Nessa: 1), u16 line, u32 delay ms, u8 0, u8 0
```

The client plays `Greeting.ogg` through Nessa's dialogue FMOD event. I checked that with an FMOD trace on a 3.29.3d client: the file is opened and its channel plays. I did not check whether the text shows on screen.
