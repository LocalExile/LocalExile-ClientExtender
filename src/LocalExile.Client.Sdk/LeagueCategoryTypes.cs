namespace LocalExile.Client.Sdk;

/// <summary>A part of the client that compares its data with the current instance's league category.</summary>
public enum LeagueCategoryUse
{
    /// <summary>The inventory's Sentinel section, the Sentinel panel and their keys. Stock requires category 51; the panel's own key also works in 44.</summary>
    SentinelPanel,

    /// <summary>League quests, the World panel's league pins and the party member's travel button.</summary>
    LeagueContent,
}

/// <summary>
/// Lets a mod give single parts of the client another league category than the one the server sent for the instance,
/// so the interfaces of two leagues can be used together. The instance's own category, and with it the level the client
/// builds, never changes.
/// </summary>
public interface ILeagueCategoryService
{
    /// <summary>
    /// <see langword="true"/> when this client build supports the overrides (never under Wine or Proton) and no change to the
    /// client failed (one that can pass is tried three times). After a failure every override, also one that was live, stops
    /// applying until the client restarts; a part that cannot be put back keeps its last valid value, which is tried again
    /// on later handle disposals and on host disposal.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Makes <paramref name="use"/> see <paramref name="category"/> until the returned handle is disposed. The newest live
    /// override of a use applies. Starting and ending one works from any thread and applies at once. Does nothing when
    /// <see cref="IsAvailable"/> is <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Every handle stays live until it is disposed or the mod unloads, so keep it. To change the category, start the new
    /// override first and then dispose the old handle: the use then never falls back to the instance's category in between.
    /// When two mods give the same use different categories, the newest one applies and the host logs a warning.
    /// </remarks>
    /// <param name="use">The part of the client to change.</param>
    /// <param name="category">The league category, 1 to 60 (60 is no league).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="use"/> or <paramref name="category"/> is out of range.</exception>
    IDisposable Override(LeagueCategoryUse use, int category);
}

/// <summary>No-op fallback implementation of <see cref="ILeagueCategoryService"/>.</summary>
public sealed class NullLeagueCategoryService : ILeagueCategoryService
{
    /// <summary>Singleton instance.</summary>
    public static readonly NullLeagueCategoryService Instance = new();

    private NullLeagueCategoryService() { }

    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public IDisposable Override(LeagueCategoryUse use, int category)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(category, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(category, 60);
        if (!Enum.IsDefined(use)) throw new ArgumentOutOfRangeException(nameof(use));
        return Handle.Instance;
    }

    private sealed class Handle : IDisposable
    {
        public static readonly Handle Instance = new();
        public void Dispose() { }
    }
}
