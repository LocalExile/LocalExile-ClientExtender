using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalExile.Client.AssetPipeline.Animation;

public sealed record ClipContacts(int LengthMs, int[] ContactsMs, float[][]? Positions = null,
    Dictionary<string, int[]>? Events = null, uint? Index = null, int? CancelMs = null);
public sealed record ClipView(string Source, int BeginMs = 0, int? EndMs = null);
public sealed record ActionEntry(string? Animation = null, string? Alias = null, double? BudgetSeconds = null);
public sealed record RigContacts(Dictionary<string, ClipContacts>? Clips = null,
    Dictionary<string, ClipView>? Views = null, Dictionary<string, Dictionary<string, ActionEntry[]>>? Actions = null,
    Dictionary<string, double[][]>? MeleeWindows = null);
public sealed record AnimationContactsOverlay(int SchemaVersion, Dictionary<string, RigContacts> Rigs);

/// <summary>Wire format consumed by GameServer.Gateway AnimationContacts.ReadOverlay.</summary>
public static class AnimationContactsExporter
{
    public const string FileName = "animation-contacts.json";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static byte[] Write(AnimationContactsOverlay overlay)
    {
        Validate(overlay);
        return JsonSerializer.SerializeToUtf8Bytes(overlay, Json);
    }

    public static AnimationContactsOverlay Read(ReadOnlySpan<byte> json)
    {
        try
        {
            var overlay = JsonSerializer.Deserialize<AnimationContactsOverlay>(json, Json);
            Validate(overlay);
            return overlay!;
        }
        catch (JsonException e) { throw new InvalidDataException($"Malformed {FileName}: {e.Message}", e); }
    }

    public static void Validate(AnimationContactsOverlay? overlay)
    {
        if (overlay is not { SchemaVersion: 1, Rigs: not null })
            throw new InvalidDataException($"{FileName} requires schemaVersion 1 and rigs.");
        foreach (var (ao, rig) in overlay.Rigs)
        {
            if (string.IsNullOrWhiteSpace(ao) || rig is null) throw new InvalidDataException("Missing animation rig.");
            foreach (var (name, clip) in rig.Clips ?? [])
            {
                if (clip is not { LengthMs: > 0, ContactsMs: not null } || string.IsNullOrWhiteSpace(name)
                    || clip.ContactsMs.Any(ms => ms < 0 || ms > clip.LengthMs)
                    || !clip.ContactsMs.SequenceEqual(clip.ContactsMs.Order())
                    || clip.Positions?.Any(p => p is not { Length: 3 } || !p.All(float.IsFinite)) == true
                    || clip.Events?.Any(e => string.IsNullOrWhiteSpace(e.Key) || e.Value is null ||
                        e.Value.Any(ms => ms < 0 || ms > clip.LengthMs)) == true
                    || clip.Events?.GetValueOrDefault("contact") is { } contacts && !contacts.SequenceEqual(clip.ContactsMs)
                    || clip.CancelMs is int cancel && clip.Events?.GetValueOrDefault("lock_cancelling") is { } locks &&
                        !locks.SequenceEqual([cancel])
                    || clip.CancelMs < 0 || clip.CancelMs > clip.LengthMs)
                    throw new InvalidDataException($"Invalid clip timing or events for {ao}/{name}.");
            }
            foreach (var (name, windows) in rig.MeleeWindows ?? [])
                if (windows is null || windows.Any(w => w is not { Length: 2 } || !w.All(double.IsFinite) || w[0] < 0 || w[1] < w[0]))
                    throw new InvalidDataException($"Invalid melee windows for {ao}/{name}.");
            foreach (var (name, view) in rig.Views ?? [])
                if (string.IsNullOrWhiteSpace(name) || view is null || string.IsNullOrWhiteSpace(view.Source)
                    || view.BeginMs < 0 || view.EndMs <= view.BeginMs)
                    throw new InvalidDataException($"Invalid view {ao}/{name}.");
            foreach (var (stance, actions) in rig.Actions ?? [])
                if (string.IsNullOrWhiteSpace(stance) || actions is null || actions.Keys.Any(string.IsNullOrWhiteSpace)
                    || actions.Values.Any(entries => entries is not { Length: > 0 } ||
                        entries.Any(e => e is null || e.BudgetSeconds is double b && (!double.IsFinite(b) || b <= 0)
                            || string.IsNullOrWhiteSpace(e.Animation) == string.IsNullOrWhiteSpace(e.Alias)
                            || (e.Animation is null) == (e.Alias is null)
                            || e.Alias is not null && (entries.Length != 1 || e.BudgetSeconds is not null))))
                    throw new InvalidDataException($"Invalid actions for {ao}/{stance}.");
        }
    }
}
