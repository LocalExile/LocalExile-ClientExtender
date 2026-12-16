using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace LocalExile.Client.Waypoint;

/// <summary>Resolves mod-owned effect references during validation. Never mounts assets or executes package code.</summary>
internal sealed class RuntimeEffectAssets
{
    private readonly string _id;
    private readonly HashSet<string>? _declared;
    private readonly Func<string, bool> _inPayload;
    private readonly Lazy<bool> _managed;
    private readonly List<ValidationDiagnostic> _diagnostics;
    private bool _warned;

    internal RuntimeEffectAssets(DualModManifest manifest, string packageDir, Func<string, bool> inPayload,
        List<ValidationDiagnostic> diagnostics, bool includeManifestChecks = true)
    {
        _id = manifest.Id;
        _inPayload = inPayload;
        _diagnostics = diagnostics;
        var client = manifest.NativeClient;
        _managed = new(() => HasManagedAssembly(packageDir, client?.Assembly));
        if (client?.RuntimeAssets is not { } paths) return;

        if (includeManifestChecks)
            ValidateManifestDeclarations(manifest, diagnostics);

        _declared = new(StringComparer.OrdinalIgnoreCase);
        if (paths.Count > 0 && DualModManifest.IsSafeAssemblyFileName(client.Assembly) && !_managed.Value)
            diagnostics.Add(new(DiagnosticSeverity.Error, "VFX004",
                "runtimeAssets requires a managed nativeClient.assembly in the package."));
        foreach (string path in paths)
        {
            if (IsOwnedEffect(_id, path) && _declared.Add(path) && inPayload(path))
                diagnostics.Add(new(DiagnosticSeverity.Error, "VFX004",
                    $"Runtime asset '{path}' is also in the package. Declare only generated effects."));
        }
    }

    internal static void ValidateManifestDeclarations(DualModManifest manifest, List<ValidationDiagnostic> diagnostics)
    {
        if (manifest.NativeClient is not { RuntimeAssets: { } paths } client) return;

        if (paths.Count > 0 && !DualModManifest.IsSafeAssemblyFileName(client.Assembly))
            diagnostics.Add(new(DiagnosticSeverity.Error, "VFX004",
                "runtimeAssets requires a managed nativeClient.assembly in the package."));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            if (!IsOwnedEffect(manifest.Id, path) || !seen.Add(path))
                diagnostics.Add(new(DiagnosticSeverity.Error, "VFX004",
                    $"Invalid or duplicate runtimeAssets entry '{path}'. Use a unique effect path under Metadata/Effects/Mods/{manifest.Id}/ or Mods/{manifest.Id}/."));
        }
    }

    internal bool IsDeclared(string path) => _declared?.Contains(path) == true;
    internal bool RequiresDeclaration(string path) => _declared is not null && IsOwnedEffect(path);

    internal bool HasAsset(string path)
    {
        if (_inPayload(path)) return true;
        if (!IsOwnedEffect(path) || !_managed.Value) return false;
        if (_declared is not null) return IsDeclared(path);

        // Older DLL mods can register virtual effects during Load. Report once per package.
        if (!_warned)
        {
            _diagnostics.Add(new(DiagnosticSeverity.Warning, "VFX005",
                $"Mod '{_id}' relies on its client DLL to generate effects such as '{path}'. " +
                "These effects cannot be verified before the mod runs. Authors can list them in nativeClient.runtimeAssets."));
            _warned = true;
        }
        return true;
    }

    internal bool IsOwnedEffect(string? path) => IsOwnedEffect(_id, path);

    internal static bool IsOwnedEffect(string modId, string? path)
    {
        if (!DualModManifest.IsValidId(modId) || string.IsNullOrEmpty(path) ||
            !(path.StartsWith($"Metadata/Effects/Mods/{modId}/", StringComparison.OrdinalIgnoreCase) ||
              path.StartsWith($"Mods/{modId}/", StringComparison.OrdinalIgnoreCase)) ||
            !(path.EndsWith(".epk", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".pet", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith(".trl", StringComparison.OrdinalIgnoreCase)))
            return false;

        // Require the full ID, canonical separators and one unambiguous namespace.
        int suffixStart = path.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase) ? 2 : 4;
        string[] parts = path.Split('/');
        return parts[^1].Length > 4 && parts.All(p => p.Length > 0 && p == p.Trim() && !p.EndsWith('.') &&
            p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ')) &&
            !parts.Skip(suffixStart).Any(p => p.Equals("Mods", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasManagedAssembly(string root, string? assembly)
    {
        if (!DualModManifest.IsSafeAssemblyFileName(assembly)) return false;
        try
        {
            string file = Path.Combine(root, assembly!);
            if (!File.Exists(file) || !DualModPackageValidator.IsPhysicalPath(file)) return false;
            using var stream = File.OpenRead(file);
            using var pe = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
            return pe.PEHeaders.CorHeader is { } header && (header.Flags & CorFlags.ILOnly) != 0 &&
                pe.HasMetadata && pe.GetMetadataReader().IsAssembly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return false;
        }
    }
}
