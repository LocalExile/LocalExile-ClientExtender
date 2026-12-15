namespace LocalExile.Client.Sdk.Engine;

/// <summary>Resolved stock item metadata and inventory icon path from the client's <c>BaseItemTypes</c>/<c>ItemVisualIdentity</c> tables.</summary>
/// <param name="BaseItemTypeId">BaseItemTypes <c>Id</c> (for example <c>Metadata/Items/Currency/CurrencyRerollRare</c>); empty for unique-only/direct-path results.</param>
/// <param name="Name">Localized base or unique item name.</param>
/// <param name="Width">Inventory grid width in cells.</param>
/// <param name="Height">Inventory grid height in cells.</param>
/// <param name="DropLevel">Base item drop level.</param>
/// <param name="VisualIdentityId">ItemVisualIdentity <c>Id</c>, when present.</param>
/// <param name="IconPath">Virtual <c>.dds</c> inventory icon path from <c>ItemVisualIdentity.DDSFile</c>, or a direct supplied path.</param>
/// <param name="IsUnique">Whether the item was resolved through unique-item tables.</param>
public sealed record UiItemArt(
    string BaseItemTypeId,
    string Name,
    int Width,
    int Height,
    int DropLevel,
    string VisualIdentityId,
    string IconPath,
    bool IsUnique = false);

/// <summary>Options for <see cref="IUiService.CreateItemPreview"/>.</summary>
public sealed record UiItemPreviewOptions
{
    /// <summary>Square preview size in virtual UI units (positive).</summary>
    public float Size { get; init; } = 48f;

    /// <summary>Optional background colour in <c>0xRRGGBBAA</c> drawn on the preview frame.</summary>
    public uint BackgroundRgba { get; init; } = 0x0C1017D8u;

    /// <summary>Optional border colour in <c>0xRRGGBBAA</c> drawn on the preview frame.</summary>
    public uint BorderRgba { get; init; } = 0x8A7A5AFFu;

    /// <summary>Optional explicit virtual texture path that overrides the resolved item icon.</summary>
    public string? IconPathOverride { get; init; }
}

/// <summary>Composite item-art preview built from a native <c>Frame</c> and <c>Picture</c> showing resolved stock item art.</summary>
public interface IUiItemPreview : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the preview.</summary>
    IUiControl Root { get; }

    /// <summary>Icon <c>Picture</c> showing the item art.</summary>
    IPicture Icon { get; }

    /// <summary>Currently resolved item metadata, or <c>null</c> when no item is set.</summary>
    UiItemArt? Art { get; }

    /// <summary>Gets or sets whether the preview is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Re-resolves and displays <paramref name="itemIdOrName"/>; returns <c>false</c> when no icon is available.</summary>
    /// <param name="itemIdOrName">Base item metadata path/name, unique item name, or direct <c>Art/2DItems/...</c> path.</param>
    /// <returns><c>true</c> when the preview updated.</returns>
    bool TrySetItem(string itemIdOrName);

    /// <summary>Overrides the displayed icon with an explicit virtual texture path (empty clears the override).</summary>
    /// <param name="texturePath">Virtual texture path or empty.</param>
    void SetIconOverride(string? texturePath);

    /// <summary>Resizes the preview and its icon picture.</summary>
    /// <param name="size">New square size in virtual UI units (positive).</param>
    void SetSize(float size);
}
