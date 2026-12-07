using System.Text;
using System.Text.Json;

namespace DualMod.OverlayWorkbench.Shared;

/// <summary>Protocol constants shared between the Overlay Workbench client and server halves.</summary>
public static class WorkbenchProtocol
{
    /// <summary>ServerBridge channel name.</summary>
    public const string ChannelName = "overlayworkbench";

    /// <summary>Mod identifier used for tab ownership and namespaced control actions.</summary>
    public const string ModId = "overlayworkbench";

    /// <summary>Hub tab identifier registered via <c>IOverlayService.RegisterTab</c>.</summary>
    public const string HubTabId = "overlayworkbench.hub";

    /// <summary>Default stock PoE buff icon loaded through <c>IOverlayService.LoadGameTexture</c>.</summary>
    public const string DefaultBuffIconPath = "Art/2DArt/BuffIcons/Onslaught.dds";

    /// <summary>Pass-through toggle virtual key (<c>VK_F9</c>) for click-through world markers.</summary>
    public const ushort ToggleMarkersVirtualKey = 0x78;
}

/// <summary>Single DPS / encounter sample pushed from the server half to the overlay chart.</summary>
public sealed record WorkbenchDpsSample(
    int Sequence,
    float Dps,
    float HitRatePerSecond,
    string AreaId);

/// <summary>World-space point of interest pinned for click-through <c>BackgroundDrawList</c> rendering.</summary>
public sealed record WorkbenchWorldPin(
    uint PinId,
    string Label,
    float WorldX,
    float WorldY,
    float WorldZ,
    float ThreatScore);

/// <summary>Client -> Server request for current workbench telemetry and pinned markers.</summary>
public sealed record WorkbenchSyncRequest(int MaxSamples = 32);

/// <summary>Server -> Client telemetry and marker snapshot.</summary>
public sealed record WorkbenchSyncResponse(
    string AreaId,
    IReadOnlyList<WorkbenchDpsSample> Samples,
    IReadOnlyList<WorkbenchWorldPin> Pins);

/// <summary>
/// Zero-reflection JSON helpers using <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/>
/// so collectible client <c>AssemblyLoadContext</c> instances never pin mod types in static serializer caches.
/// </summary>
public static class WorkbenchJson
{
    /// <summary>Serializes a <see cref="WorkbenchSyncRequest"/> to compact UTF-8 JSON.</summary>
    public static string SerializeSyncRequest(WorkbenchSyncRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var ms = new MemoryStream(64);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("maxSamples", request.MaxSamples);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Deserializes a <see cref="WorkbenchSyncResponse"/> from JSON.</summary>
    public static WorkbenchSyncResponse? DeserializeSyncResponse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string areaId = root.TryGetProperty("areaId", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
            ? aEl.GetString() ?? string.Empty
            : string.Empty;

        var samples = new List<WorkbenchDpsSample>();
        if (root.TryGetProperty("samples", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in sEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int seq = item.TryGetProperty("sequence", out JsonElement q) && q.TryGetInt32(out int qv) ? qv : 0;
                float dps = item.TryGetProperty("dps", out JsonElement d) && d.TryGetSingle(out float dv) ? dv : 0f;
                float hr = item.TryGetProperty("hitRatePerSecond", out JsonElement h) && h.TryGetSingle(out float hv) ? hv : 0f;
                string aid = item.TryGetProperty("areaId", out JsonElement ai) && ai.ValueKind == JsonValueKind.String ? ai.GetString() ?? areaId : areaId;
                samples.Add(new WorkbenchDpsSample(seq, dps, hr, aid));
            }
        }

        var pins = new List<WorkbenchWorldPin>();
        if (root.TryGetProperty("pins", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in pEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                uint pid = item.TryGetProperty("pinId", out JsonElement id) && id.TryGetUInt32(out uint idv) ? idv : 0u;
                string lbl = item.TryGetProperty("label", out JsonElement l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? string.Empty : string.Empty;
                float wx = item.TryGetProperty("worldX", out JsonElement x) && x.TryGetSingle(out float xv) ? xv : 0f;
                float wy = item.TryGetProperty("worldY", out JsonElement y) && y.TryGetSingle(out float yv) ? yv : 0f;
                float wz = item.TryGetProperty("worldZ", out JsonElement z) && z.TryGetSingle(out float zv) ? zv : 0f;
                float threat = item.TryGetProperty("threatScore", out JsonElement t) && t.TryGetSingle(out float tv) ? tv : 0f;
                pins.Add(new WorkbenchWorldPin(pid, lbl, wx, wy, wz, threat));
            }
        }

        return new WorkbenchSyncResponse(areaId, samples, pins);
    }
}
