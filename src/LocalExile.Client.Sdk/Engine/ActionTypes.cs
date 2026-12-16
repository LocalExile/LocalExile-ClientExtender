using System.Text.Json.Serialization;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>Branches of the native action factory that an alias may use.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ActionRegistrationMode>))]
public enum ActionRegistrationMode
{
    /// <summary>Use both factory branches.</summary>
    Both,
    /// <summary>Use the non-ranged branch only.</summary>
    Ranged0,
    /// <summary>Use the ranged branch only.</summary>
    Ranged1,
}

/// <summary>Declarative action registration shared by mod manifests and DAT patches.</summary>
public sealed record ActionAliasDeclaration(
    [property: JsonPropertyName("newActionId")] string NewActionId,
    [property: JsonPropertyName("baseActionId")] string BaseActionId,
    [property: JsonPropertyName("mode")] ActionRegistrationMode Mode = ActionRegistrationMode.Both);

/// <summary>Point at which the engine is about to process an action.</summary>
public enum ActionLifecyclePhase
{
    /// <summary>Factory lookup.</summary>
    Create,
    /// <summary>Preload factory assets.</summary>
    Preload,
    /// <summary>Resolve the primary projectile.</summary>
    SelectProjectile,
    /// <summary>Select the action animation.</summary>
    SelectAnimation,
    /// <summary>Attempt predicted primary emission.</summary>
    EmitPrimary,
}

/// <summary>Action identity and phase for a synchronous adapter callback.</summary>
public readonly record struct ActionLifecycleEvent(string ActionId, ushort Hash16, ActionLifecyclePhase Phase);

/// <summary>The game's folded hash and whether it has a factory.</summary>
public readonly record struct ActionQueryResult(ushort Hash16, bool IsRegistered);

/// <summary>Installed native sites, active registrations and cumulative invocation counters.</summary>
public sealed record ActionDiagnostics(uint HookedMask, uint AliasesRegistered, uint AdaptersRegistered,
    uint ProjectilePolicies, uint AnimationOverrides, ulong LifecycleInvocations, ulong SuppressedPrimaryEmissions,
    ulong OverriddenProjectileSelects, ulong OverriddenAnimationSelects);

/// <summary>Registers reversible native action aliases and observes action phases without raw access.</summary>
public interface IActionRegistry
{
    /// <summary>Use an existing factory for a fresh, collision-free action ID.</summary>
    IDisposable RegisterAlias(string newActionId, string baseActionId, ActionRegistrationMode mode = ActionRegistrationMode.Both);
    /// <summary>Run a synchronous callback before each phase. Dispose to unsubscribe.</summary>
    IDisposable RegisterAdapter(string actionId, Action<ActionLifecycleEvent> callback);
    /// <summary>Compute the action hash and query factory availability.</summary>
    ActionQueryResult QueryAction(string actionId);
    /// <summary>Snapshot all available hashes in ascending order.</summary>
    IReadOnlyList<ushort> ListRegisteredActionHashes();
    /// <summary>Snapshot the shim's action counters and hook coverage.</summary>
    ActionDiagnostics GetDiagnostics();
}

/// <summary>Client projectile presentation strategy.</summary>
public enum ProjectilePolicyMode
{
    /// <summary>Use the stock selection.</summary>
    Stock,
    /// <summary>Select a row of Projectiles from the live table.</summary>
    OverrideRow,
    /// <summary>Skip the local predicted primary emission.</summary>
    SuppressClientPredicted,
    /// <summary>Redirect the art variant while retaining stock selection.</summary>
    OverrideArtVariation,
}

/// <summary>Zero-based row and variant indices. A value of -1 leaves the corresponding field unchanged.</summary>
public sealed record ProjectilePresentationPolicy(ProjectilePolicyMode Mode, int ProjectileRowIndex = -1,
    int ArtVariationIndex = -1, uint Flags = 0);

/// <summary>Select an Animation row by name or index. A name takes precedence over a numeric ID.</summary>
public sealed record AnimationSelectionOverride(string? AnimationName = null, int AnimationId = -1,
    float SpeedMultiplier = 1, int WeaponClassFallback = -1, bool SuppressStockOverride = false);

/// <summary>Reversible client presentation changes scoped to an ActiveSkills or ActionTypes ID.</summary>
public interface IActionPresentationService
{
    /// <summary>Install a policy. The most recent matching registration wins until disposed.</summary>
    IDisposable SetProjectilePolicy(string skillOrActionId, ProjectilePresentationPolicy policy);
    /// <summary>Keep the server projectile and omit the client's predicted primary emission.</summary>
    IDisposable SuppressClientPredictedProjectile(string skillOrActionId) =>
        SetProjectilePolicy(skillOrActionId, new(ProjectilePolicyMode.SuppressClientPredicted));
    /// <summary>Override a Projectiles row and optionally its zero-based art variant.</summary>
    IDisposable OverrideProjectileRow(string skillOrActionId, int projectileRowIndex, int? artVariationIndex = null) =>
        SetProjectilePolicy(skillOrActionId, new(ProjectilePolicyMode.OverrideRow, projectileRowIndex, artVariationIndex ?? -1));
    /// <summary>Install an animation selection override until disposal or mod unload.</summary>
    IDisposable SetAnimationOverride(string skillOrActionId, AnimationSelectionOverride selection);
}
