namespace LocalExile.Client.Sdk;

/// <summary>
/// Descriptor registering an Atlas cluster jewel "also-grant" stat forwarding pair:
/// whenever <paramref name="ReusedStatId"/> is granted on a cluster jewel, the client also
/// adds <paramref name="TargetStatId"/> with the same raw value.
/// </summary>
/// <param name="ReusedStatId">Non-zero 1-based <c>Stats.dat</c> row ID of the source stat.</param>
/// <param name="TargetStatId">
/// Non-zero 1-based <c>Stats.dat</c> row ID of the target stat (must differ from <paramref name="ReusedStatId"/>).
/// </param>
public sealed record AtlasAlsoGrantRegistration(uint ReusedStatId, uint TargetStatId);

/// <summary>
/// Descriptor registering an Atlas cluster jewel empty-node rewrite rule:
/// cluster node IDs matching <paramref name="SourcePrefix"/> are rewritten to <paramref name="TargetNodeId"/>.
/// </summary>
/// <param name="SourcePrefix">
/// Non-empty node ID prefix to match (1..128 UTF-16 chars, no NUL or unpaired surrogates).
/// </param>
/// <param name="TargetNodeId">
/// Non-empty replacement <c>PassiveSkills.Id</c> (1..128 UTF-16 chars, no NUL or unpaired surrogates).
/// </param>
public sealed record AtlasEmptyNodeRewriteRegistration(string SourcePrefix, string TargetNodeId);

/// <summary>
/// Live handle to an Atlas cluster extension registration (also-grant pair, empty-node rewrite, or marker stat).
/// Disposing or calling <see cref="Unregister"/> removes only this registration and replays remaining active
/// registrations from other handles/mods. For marker stat registrations, disposing the final active handle leaves
/// the last marker stat ID session-sticky in native until process restart (no native clear-marker export exists).
/// </summary>
public interface IAtlasExtensionHandle : IDisposable
{
    /// <summary><see langword="true"/> while this registration remains active with the host.</summary>
    bool IsRegistered { get; }

    /// <summary>Unregisters this entry from the host. Idempotent.</summary>
    void Unregister();
}

/// <summary>
/// Managed service for registering Atlas Cluster Jewel extensions (also-grant stat pairs, empty-node ID rewrites,
/// and the custom Atlas cluster jewel marker stat ID) without raw P/Invoke.
/// </summary>
/// <remarks>
/// Registrations are tracked per handle and automatically cleaned up when a mod unloads, replaying all remaining
/// active mods' registrations deterministically so one mod unloading never wipes another mod's cluster rules.
/// </remarks>
public interface IAtlasExtensionService
{
    /// <summary>
    /// <see langword="true"/> when the host bridge and active client build support Atlas cluster extension
    /// registrations (<c>3.29.3d</c> or simulated test bridge).
    /// </summary>
    bool IsSupported { get; }

    /// <summary>
    /// Registers an also-grant stat forwarding pair and returns a handle that removes it on disposal.
    /// </summary>
    /// <param name="registration">The immutable also-grant descriptor.</param>
    /// <returns>
    /// An active <see cref="IAtlasExtensionHandle"/> on success, or an inert handle
    /// (<see cref="IAtlasExtensionHandle.IsRegistered"/> is <see langword="false"/>) when unsupported.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="registration"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="AtlasAlsoGrantRegistration.ReusedStatId"/> or
    /// <see cref="AtlasAlsoGrantRegistration.TargetStatId"/> is <c>0</c>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AtlasAlsoGrantRegistration.ReusedStatId"/> equals
    /// <see cref="AtlasAlsoGrantRegistration.TargetStatId"/>.
    /// </exception>
    IAtlasExtensionHandle RegisterAlsoGrant(AtlasAlsoGrantRegistration registration);

    /// <summary>
    /// Registers an also-grant stat forwarding pair and returns a handle that removes it on disposal.
    /// </summary>
    /// <param name="reusedStatId">Non-zero 1-based <c>Stats.dat</c> row ID of the source stat.</param>
    /// <param name="targetStatId">Non-zero 1-based <c>Stats.dat</c> row ID of the target stat.</param>
    IAtlasExtensionHandle RegisterAlsoGrant(uint reusedStatId, uint targetStatId) =>
        RegisterAlsoGrant(new AtlasAlsoGrantRegistration(reusedStatId, targetStatId));

    /// <summary>
    /// Registers an empty-node prefix rewrite rule and returns a handle that removes it on disposal.
    /// </summary>
    /// <param name="registration">The immutable empty-node rewrite descriptor.</param>
    /// <returns>
    /// An active <see cref="IAtlasExtensionHandle"/> on success, or an inert handle
    /// (<see cref="IAtlasExtensionHandle.IsRegistered"/> is <see langword="false"/>) when unsupported or at capacity.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="registration"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <see cref="AtlasEmptyNodeRewriteRegistration.SourcePrefix"/> or
    /// <see cref="AtlasEmptyNodeRewriteRegistration.TargetNodeId"/> is empty, contains NUL, or has unpaired surrogates.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="AtlasEmptyNodeRewriteRegistration.SourcePrefix"/> or
    /// <see cref="AtlasEmptyNodeRewriteRegistration.TargetNodeId"/> exceeds 128 characters.
    /// </exception>
    IAtlasExtensionHandle RegisterEmptyNodeRewrite(AtlasEmptyNodeRewriteRegistration registration);

    /// <summary>
    /// Registers an empty-node prefix rewrite rule and returns a handle that removes it on disposal.
    /// </summary>
    /// <param name="sourcePrefix">Non-empty node ID prefix to match (1..128 chars).</param>
    /// <param name="targetNodeId">Non-empty replacement <c>PassiveSkills.Id</c> (1..128 chars).</param>
    IAtlasExtensionHandle RegisterEmptyNodeRewrite(string sourcePrefix, string targetNodeId) =>
        RegisterEmptyNodeRewrite(new AtlasEmptyNodeRewriteRegistration(sourcePrefix, targetNodeId));

    /// <summary>
    /// Registers the active custom Atlas cluster jewel marker stat ID (1-based <c>Stats.dat</c> row ID).
    /// When multiple mods register a marker stat, the most recent active registration applies; disposing it
    /// restores the previous active mod's marker stat ID if one remains. Because the native C ABI has no
    /// clear-marker export, disposing or unloading the very last active marker handle leaves that marker stat ID
    /// session-sticky in native until process restart.
    /// </summary>
    /// <param name="statId">Non-zero 1-based <c>Stats.dat</c> row ID marking Atlas cluster jewels.</param>
    /// <returns>
    /// An active <see cref="IAtlasExtensionHandle"/> on success, or an inert handle when unsupported.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="statId"/> is <c>0</c>.</exception>
    IAtlasExtensionHandle SetMarkerStatId(uint statId);

    /// <summary>
    /// Returns the currently active Atlas cluster jewel marker stat ID, or <c>0</c> if never set or unsupported.
    /// Once a marker stat ID has been set in native, it remains session-sticky until overwritten by another
    /// active registration or process restart, even after the last marker handle is disposed.
    /// </summary>
    uint GetMarkerStatId();
}

/// <summary>No-op fallback implementation of <see cref="IAtlasExtensionService"/>.</summary>
public sealed class NullAtlasExtensionService : IAtlasExtensionService
{
    /// <summary>Maximum allowed character length for node ID prefixes and targets.</summary>
    public const int MaxNodeIdLength = 128;

    /// <summary>Singleton instance.</summary>
    public static readonly NullAtlasExtensionService Instance = new();

    private NullAtlasExtensionService() { }

    /// <inheritdoc />
    public bool IsSupported => false;

    /// <inheritdoc />
    public IAtlasExtensionHandle RegisterAlsoGrant(AtlasAlsoGrantRegistration registration)
    {
        ValidateAlsoGrant(registration);
        return NullAtlasExtensionHandle.Instance;
    }

    /// <inheritdoc />
    public IAtlasExtensionHandle RegisterEmptyNodeRewrite(AtlasEmptyNodeRewriteRegistration registration)
    {
        ValidateEmptyNodeRewrite(registration);
        return NullAtlasExtensionHandle.Instance;
    }

    /// <inheritdoc />
    public IAtlasExtensionHandle SetMarkerStatId(uint statId)
    {
        ValidateMarkerStatId(statId);
        return NullAtlasExtensionHandle.Instance;
    }

    /// <inheritdoc />
    public uint GetMarkerStatId() => 0;

    /// <summary>Validates an <see cref="AtlasAlsoGrantRegistration"/> descriptor.</summary>
    public static void ValidateAlsoGrant(AtlasAlsoGrantRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.ReusedStatId == 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(registration),
                "ReusedStatId must be a non-zero 1-based Stats.dat row ID.");
        }

        if (registration.TargetStatId == 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(registration),
                "TargetStatId must be a non-zero 1-based Stats.dat row ID.");
        }

        if (registration.ReusedStatId == registration.TargetStatId)
        {
            throw new ArgumentException(
                "ReusedStatId and TargetStatId must differ.",
                nameof(registration));
        }
    }

    /// <summary>Validates an <see cref="AtlasEmptyNodeRewriteRegistration"/> descriptor.</summary>
    public static void ValidateEmptyNodeRewrite(AtlasEmptyNodeRewriteRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ValidateBoundedAtlasNodeId(registration.SourcePrefix, nameof(registration.SourcePrefix));
        ValidateBoundedAtlasNodeId(registration.TargetNodeId, nameof(registration.TargetNodeId));
    }

    /// <summary>Validates a non-zero Atlas cluster jewel marker stat ID.</summary>
    public static void ValidateMarkerStatId(uint statId)
    {
        if (statId == 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(statId),
                "Marker stat ID must be a non-zero 1-based Stats.dat row ID.");
        }
    }

    private static void ValidateBoundedAtlasNodeId(string? value, string paramName)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"{paramName} must not be null or empty.", paramName);
        }

        if (value.Length > MaxNodeIdLength)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                $"{paramName} must not exceed {MaxNodeIdLength} characters.");
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\0')
            {
                throw new ArgumentException($"{paramName} must not contain NUL characters.", paramName);
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException($"{paramName} contains an unpaired UTF-16 surrogate.", paramName);
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new ArgumentException($"{paramName} contains an unpaired UTF-16 surrogate.", paramName);
            }
        }
    }

    private sealed class NullAtlasExtensionHandle : IAtlasExtensionHandle
    {
        public static readonly NullAtlasExtensionHandle Instance = new();
        public bool IsRegistered => false;
        public void Unregister() { }
        public void Dispose() { }
    }
}
