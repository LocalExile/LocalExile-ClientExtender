using System.Numerics;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>
/// Reads the <c>--clips</c> file of <c>convert-glb-smd</c>: an object keyed by glTF animation name, for example
/// <c>{"attack": {"playback": "once", "events": [{"name": "contact", "ms": 420, "position": [0, 1, 0.5]}]}}</c>.
/// <c>playback</c> is <c>once</c> or <c>loop</c> (optional); each event needs <c>name</c> and <c>ms</c>, and
/// <c>position</c> (glTF coordinates) is optional: without it the event holds <c>0 0 0</c> in the <c>.amd</c>, as
/// stock events without a place do. Unknown properties are errors.
/// </summary>
public static class GlbClipSettingsJson
{
    /// <exception cref="InvalidDataException">The text is not valid clip settings.</exception>
    public static Dictionary<string, GlbClipSettings> Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Clip settings are not valid JSON: {ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Clip settings must be a JSON object keyed by glTF animation name.");
            }

            var result = new Dictionary<string, GlbClipSettings>(StringComparer.Ordinal);
            foreach (JsonProperty clip in doc.RootElement.EnumerateObject())
            {
                if (clip.Value.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException($"Clip settings '{clip.Name}' must be an object.");
                }

                byte? playback = null;
                var events = new List<GlbClipEvent>();
                foreach (JsonProperty p in clip.Value.EnumerateObject())
                {
                    switch (p.Name)
                    {
                        case "playback":
                            playback = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() switch
                            {
                                "once" => (byte)'o',
                                "loop" => (byte)'l',
                                _ => null,
                            } : null;
                            if (playback is null)
                            {
                                throw new InvalidDataException($"Clip '{clip.Name}': playback must be \"once\" or \"loop\".");
                            }

                            break;
                        case "events":
                            if (p.Value.ValueKind != JsonValueKind.Array)
                            {
                                throw new InvalidDataException($"Clip '{clip.Name}': events must be an array.");
                            }

                            foreach (JsonElement e in p.Value.EnumerateArray())
                            {
                                events.Add(ReadEvent(clip.Name, e));
                            }

                            break;
                        default:
                            throw new InvalidDataException($"Clip '{clip.Name}': unknown property '{p.Name}' (expected playback, events).");
                    }
                }

                if (!result.TryAdd(clip.Name, new GlbClipSettings(playback, events)))
                {
                    throw new InvalidDataException($"Clip settings name '{clip.Name}' twice.");
                }
            }

            return result;
        }
    }

    private static GlbClipEvent ReadEvent(string clipName, JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"Clip '{clipName}': each event must be an object with name and ms.");
        }

        string? name = null;
        int? ms = null;
        Vector3? position = null;
        foreach (JsonProperty p in e.EnumerateObject())
        {
            switch (p.Name)
            {
                case "name" when p.Value.ValueKind == JsonValueKind.String:
                    name = p.Value.GetString();
                    break;
                case "ms" when p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int v):
                    ms = v;
                    break;
                case "position" when p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() == 3
                        && p.Value.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number):
                    float[] xyz = p.Value.EnumerateArray().Select(x => x.GetSingle()).ToArray();
                    position = new Vector3(xyz[0], xyz[1], xyz[2]);
                    break;
                case "name" or "ms" or "position":
                    throw new InvalidDataException($"Clip '{clipName}': event {p.Name} must be {(p.Name == "name" ? "a string" : p.Name == "ms" ? "an integer" : "an array of 3 numbers")}.");
                default:
                    throw new InvalidDataException($"Clip '{clipName}': unknown event property '{p.Name}' (expected name, ms, position).");
            }
        }

        if (name is null || ms is null)
        {
            throw new InvalidDataException($"Clip '{clipName}': each event needs name and ms.");
        }

        return new GlbClipEvent(name, ms.Value, position);
    }
}
