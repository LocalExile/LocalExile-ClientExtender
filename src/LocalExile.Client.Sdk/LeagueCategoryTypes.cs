namespace LocalExile.Client.Sdk;

/// <summary>A part of the client that compares its data with the current instance's league category.</summary>
public enum LeagueCategoryUse
{
    /// <summary>The inventory's Sentinel section, the Sentinel panel and their keys. Stock requires category 51.</summary>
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
    /// <summary><see langword="true"/> when this client build supports the overrides and none failed to apply.</summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Makes <paramref name="use"/> see <paramref name="category"/> until the returned handle is disposed. The newest live
    /// override of a use applies. From another thread than the game's, starting or ending one takes effect with the game
    /// thread's next queued work. Does nothing when <see cref="IsAvailable"/> is <see langword="false"/>.
    /// </summary>
    /// <param name="use">The part of the client to change.</param>
    /// <param name="category">The league category, 1 to 60 (60 is no league).</param>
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
    public IDisposable Override(LeagueCategoryUse use, int category) => Handle.Instance;

    private sealed class Handle : IDisposable
    {
        public static readonly Handle Instance = new();
        public void Dispose() { }
    }
}
