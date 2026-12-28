namespace LocalExile.Client.Host.Services;

/// <summary>
/// Selects host UI text: English is the default, Simplified Chinese is opt-in through LECE_LANGUAGE.
/// Only explicit Simplified Chinese tags are accepted; Traditional Chinese and other locales keep English.
/// </summary>
internal static class LeceText
{
    private sealed record LanguageSnapshot(string? Language, bool IsZh);

    private static LanguageSnapshot? _snapshot;

    /// <summary>The host language is fixed on first use. Changing LECE_LANGUAGE later cannot leave pre-registered menus in the old language while hot bodies switch.</summary>
    private static LanguageSnapshot Snapshot
    {
        get
        {
            LanguageSnapshot? existing = Volatile.Read(ref _snapshot);
            if (existing is not null)
            {
                return existing;
            }

            string? language = Environment.GetEnvironmentVariable("LECE_LANGUAGE");
            var created = new LanguageSnapshot(language, IsSimplifiedChinese(language));
            return Interlocked.CompareExchange(ref _snapshot, created, null) ?? created;
        }
    }

    internal static bool IsZh => Snapshot.IsZh;

    internal static string? CapturedLanguage => Snapshot.Language;

    /// <summary>Test hook: clear the process-level first-use snapshot so a test can choose its startup environment.</summary>
    internal static void ResetLanguageForTests()
    {
        Volatile.Write(ref _snapshot, null);
    }

    /// <summary>
    /// Matches an intentional, strict BCP-47 allowlist for Simplified Chinese: zh-Hans, zh-Hans-*,
    /// zh-CN and zh-SG. Traditional Chinese tags (zh-Hant, zh-TW, zh-HK, zh-MO), POSIX underscore
    /// tags (zh_CN, zh_SG, zh_Hans) and variants outside this list (for example zh-CN-*) are
    /// deliberately rejected and keep the upstream English UI; a trailing hyphen (zh-Hans-) is rejected too.
    /// </summary>
    internal static bool IsSimplifiedChinese(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return false;
        string lang = language.Trim();
        return lang.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || (lang.Length > "zh-Hans-".Length && lang.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase))
            || lang.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || lang.Equals("zh-SG", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns the upstream English text by default or the optional Simplified Chinese translation.</summary>
    internal static string T(string en, string zh) => IsZh ? zh : en;
}
