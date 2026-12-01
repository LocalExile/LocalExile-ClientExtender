using System;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>Text a client mod shows in its own windows, in the client's language.</summary>
public static class ClientText
{
    /// <summary>Chinese when the client runs zh-CN, English otherwise.</summary>
    public static string T(this IGameServices game, string chinese, string english) =>
        game.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? chinese : english;
}
