using System.Text.Json.Serialization;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Selection strategy used when picking an image from a loading-screen pool.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LoadingScreenSelectionMode
{
    /// <summary>Select a random image from the pool on each area transition.</summary>
    Random = 0,

    /// <summary>Cycle through the pool in order on each area transition.</summary>
    Sequential = 1,
}

/// <summary>
/// Context passed to custom loading-screen resolvers and listeners when the client
/// is about to pick a loading-screen image in <c>AreaLoadingState::PickImage</c>.
/// </summary>
/// <param name="AreaId">WorldAreas <c>Id</c> string (for example <c>"1_1_town"</c>).</param>
/// <param name="AreaName">Localized display name of the destination area.</param>
/// <param name="Act">Act number from <c>WorldAreas.Act</c> (1–10 for campaign, 11 for endgame).</param>
/// <param name="Hash16">16-bit area hash from <c>WorldAreas.Hash16</c>.</param>
/// <param name="OverrideFlags">State override flags byte from <c>AreaLoadingState + 0x88A</c>.</param>
/// <param name="StockImagePath">First stock loading-screen virtual path configured on the area, if any.</param>
public sealed record LoadingScreenContext(
    string AreaId,
    string AreaName,
    int Act,
    ushort Hash16,
    ushort OverrideFlags,
    string? StockImagePath);

/// <summary>
/// Configuration options for registering a loading-screen image pool.
/// </summary>
/// <param name="Mode">
/// Selection mode (<see cref="LoadingScreenSelectionMode.Random"/> or
/// <see cref="LoadingScreenSelectionMode.Sequential"/>).
/// </param>
/// <param name="Predicate">Optional filter deciding whether this pool applies to a given area transition.</param>
/// <param name="Priority">Higher values are evaluated first (default <c>0</c>).</param>
/// <param name="OverrideStock">
/// When <c>false</c>, skips this pool if the destination area already has a stock loading screen.
/// </param>
public sealed record LoadingScreenPoolOptions(
    LoadingScreenSelectionMode Mode = LoadingScreenSelectionMode.Random,
    Func<LoadingScreenContext, bool>? Predicate = null,
    int Priority = 0,
    bool OverrideStock = true);

/// <summary>
/// Declarative <c>"loadingScreens"</c> block parsed from <c>mod.json</c>.
/// Precedence within a single mod is <see cref="ByAreaId"/> &gt; <see cref="ByAct"/> &gt; <see cref="GlobalPool"/>.
/// </summary>
public sealed class LoadingScreenManifestConfig
{
    /// <summary>Fallback pool of virtual <c>.dds</c> paths applied to any area.</summary>
    public IReadOnlyList<string>? GlobalPool { get; init; }

    /// <summary>Per-area pools keyed by <c>WorldAreas.Id</c> (case-insensitive).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ByAreaId { get; init; }

    /// <summary>Per-act pools keyed by <c>WorldAreas.Act</c>.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<string>>? ByAct { get; init; }

    /// <summary>
    /// Selection mode for pools declared in this block (default <see cref="LoadingScreenSelectionMode.Random"/>).
    /// </summary>
    public LoadingScreenSelectionMode Mode { get; init; } = LoadingScreenSelectionMode.Random;

    /// <summary>When <c>false</c>, preserves stock area loading screens when one is defined.</summary>
    public bool OverrideStock { get; init; } = true;

    /// <summary>Resolver priority relative to other mods (higher runs first, default <c>0</c>).</summary>
    public int Priority { get; init; }
}

/// <summary>
/// Service for registering custom loading-screen image pools and dynamic resolvers.
/// All registrations made through a mod's scoped <see cref="IGameServices.LoadingScreens"/> are
/// automatically unregistered when the mod unloads.
/// </summary>
public interface ILoadingScreenService
{
    /// <summary>
    /// Registers a pool of virtual <c>.dds</c> loading-screen paths (for example
    /// <c>"Art/Textures/Interface/LoadingImages/MyMod/screen_01.dds"</c>).
    /// </summary>
    /// <param name="virtualImagePaths">One or more virtual <c>.dds</c> paths.</param>
    /// <param name="options">Optional selection mode, predicate, priority, and stock-override settings.</param>
    /// <returns>An <see cref="IDisposable"/> handle that unregisters the pool.</returns>
    IDisposable RegisterPool(
        IEnumerable<string> virtualImagePaths,
        LoadingScreenPoolOptions? options = null);

    /// <summary>
    /// Registers a pool of virtual <c>.dds</c> loading-screen paths with inline options.
    /// </summary>
    IDisposable RegisterPool(
        IEnumerable<string> virtualImagePaths,
        LoadingScreenSelectionMode mode,
        Func<LoadingScreenContext, bool>? predicate = null,
        int priority = 0,
        bool overrideStock = true) =>
        RegisterPool(virtualImagePaths, new LoadingScreenPoolOptions(mode, predicate, priority, overrideStock));

    /// <summary>
    /// Registers a dynamic resolver callback that returns a virtual <c>.dds</c> path or <c>null</c> to defer
    /// to lower-priority resolvers / stock loading screens.
    /// </summary>
    /// <param name="resolver">Callback evaluated on area transitions.</param>
    /// <param name="priority">Higher values are evaluated first (default <c>0</c>).</param>
    /// <param name="overrideStock">When <c>false</c>, skips this resolver if a stock loading screen exists.</param>
    /// <returns>An <see cref="IDisposable"/> handle that unregisters the resolver.</returns>
    IDisposable RegisterResolver(
        Func<LoadingScreenContext, string?> resolver,
        int priority = 0,
        bool overrideStock = true);

    /// <summary>
    /// Raised whenever the game is about to select a loading screen for an area transition.
    /// </summary>
    event Action<LoadingScreenContext>? LoadingScreenShowing;
}

/// <summary>
/// No-op fallback <see cref="ILoadingScreenService"/> used when a host does not provide loading-screen hooks.
/// </summary>
public sealed class NullLoadingScreenService : ILoadingScreenService
{
    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>Shared singleton instance.</summary>
    public static NullLoadingScreenService Instance { get; } = new();

    private NullLoadingScreenService() { }

    /// <inheritdoc/>
    public IDisposable RegisterPool(IEnumerable<string> virtualImagePaths, LoadingScreenPoolOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(virtualImagePaths);
        return EmptyDisposable.Instance;
    }

    /// <inheritdoc/>
    public IDisposable RegisterResolver(
        Func<LoadingScreenContext, string?> resolver,
        int priority = 0,
        bool overrideStock = true)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return EmptyDisposable.Instance;
    }

    /// <inheritdoc/>
    public event Action<LoadingScreenContext>? LoadingScreenShowing
    {
        add { }
        remove { }
    }
}
