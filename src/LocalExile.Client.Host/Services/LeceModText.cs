using LocalExile.Client.Sdk;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Resolves a mod's display name and description for the host UI language.
/// The upstream English <c>name</c>/<c>description</c> stay the default; a mod may add optional
/// <c>localizedNames</c>/<c>localizedDescriptions</c> entries in its <c>mod.json</c>, which are used
/// only when the host is in Simplified Chinese mode and the entry exists.
/// </summary>
internal static class LeceModText
{
    /// <summary>Returns the display name for the current host language, falling back to the upstream name.</summary>
    internal static string Name(ClientModManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        string fallback = string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id : manifest.Name;
        return LeceText.IsZh ? manifest.LocalizedName(LeceText.CapturedLanguage) ?? fallback : fallback;
    }

    /// <summary>Returns the description for the current host language, falling back to the upstream description.</summary>
    internal static string Description(ClientModManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return LeceText.IsZh ? manifest.LocalizedDescription(LeceText.CapturedLanguage) ?? manifest.Description : manifest.Description;
    }
}
