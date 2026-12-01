using System;
using System.IO;

namespace LocalExile.Client.Host.Services;

/// <summary>The client's language, read from its own <c>production_Config.ini</c>.</summary>
internal static class ClientLanguage
{
    static string? cached;
    static DateTime stamp;

    public static string Current
    {
        get
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Path of Exile", "production_Config.ini");
            try
            {
                DateTime now = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (cached is not null && now == stamp) return cached;
                stamp = now;
                cached = "en";
                if (File.Exists(path))
                {
                    foreach (string line in File.ReadLines(path))
                    {
                        if (line.StartsWith("language=", StringComparison.OrdinalIgnoreCase))
                        {
                            string value = line["language=".Length..].Trim();
                            if (value.Length > 0) cached = value;
                            break;
                        }
                    }
                }
            }
            catch (IOException) { cached ??= "en"; }
            return cached;
        }
    }
}
