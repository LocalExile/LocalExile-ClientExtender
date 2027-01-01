namespace LocalExile.Client.Sdk;

/// <summary>
/// The Crucible Forge popup of the 3.21 league. The client still has the popup, but no longer tells the server what the
/// player picks in it, nor the popup what the server answers. This service restores both, for a mod whose server half
/// runs the Forge. The popup itself opens and closes as in the stock client, in an area with the Crucible ruleset
/// (0x89).
/// </summary>
public interface ICrucibleForgeService
{
    /// <summary>
    /// <see langword="true"/> when this client build supports the service and no call into the popup has failed.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Reports the player's picks in the popup until the returned handle is disposed. Both handlers run on the game
    /// thread, before the client acts on the click. Does nothing when <see cref="IsAvailable"/> is
    /// <see langword="false"/>.
    /// </summary>
    /// <param name="itemPicked">An item of the popup's first page (inventory id, item id), or the Back button
    /// (0, 0).</param>
    /// <param name="nodePicked">A passive skill that can be chosen (column, row), on a revealed tree in a column
    /// without an allocated one. The client starts channelling after this call when the button stays down.</param>
    /// <exception cref="InvalidOperationException">The client's click handlers could not be hooked.</exception>
    IDisposable Subscribe(Action<uint, uint> itemPicked, Action<int, int> nodePicked);

    /// <summary>
    /// Shows an item's passive tree in the popup, or its first page for (0, 0). This and the other calls can be made
    /// from any thread, apply on the game thread, and do nothing without the Crucible ruleset in the area.
    /// </summary>
    void ShowItem(uint inventoryId, uint itemId);

    /// <summary>Shows the experience the shown item would get now; 0 shows none.</summary>
    void ShowExperience(int experience);

    /// <summary>
    /// Shows the button beside the unspent passive points that opens this item's tree, for a revealed tree or a newly
    /// allocated passive skill. The client shows it only for an inventory that holds no other item, such as a weapon
    /// slot.
    /// </summary>
    void ShowCompleted(uint inventoryId, uint itemId);
}

/// <summary>No-op fallback implementation of <see cref="ICrucibleForgeService"/>.</summary>
public sealed class NullCrucibleForgeService : ICrucibleForgeService
{
    /// <summary>Singleton instance.</summary>
    public static readonly NullCrucibleForgeService Instance = new();

    private NullCrucibleForgeService() { }

    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public IDisposable Subscribe(Action<uint, uint> itemPicked, Action<int, int> nodePicked)
    {
        ArgumentNullException.ThrowIfNull(itemPicked);
        ArgumentNullException.ThrowIfNull(nodePicked);
        return Handle.Instance;
    }

    /// <inheritdoc />
    public void ShowItem(uint inventoryId, uint itemId) { }

    /// <inheritdoc />
    public void ShowExperience(int experience) { }

    /// <inheritdoc />
    public void ShowCompleted(uint inventoryId, uint itemId) { }

    private sealed class Handle : IDisposable
    {
        public static readonly Handle Instance = new();
        public void Dispose() { }
    }
}
