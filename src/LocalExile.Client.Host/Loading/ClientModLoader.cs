using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using DatPatchDocument = LocalExile.Client.AssetPipeline.Dat64.DatPatchDocument;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Loading;

/// <summary>
/// Collectible <see cref="AssemblyLoadContext"/> loading a client mod from a private shadow copy on disk
/// so original build outputs are never locked and old mod versions can be fully collected on hot reload.
/// Shares <c>LocalExile.Client.Sdk</c> from the host's default context so SDK interfaces unify.
/// </summary>
public sealed class ClientModLoadContext : AssemblyLoadContext
{
    private readonly string _modDirectory;
    private readonly string _shadowDirectory;

    /// <summary>Gets the shadow-copy directory created for this load generation.</summary>
    public string ShadowDirectory => _shadowDirectory;

    /// <summary>Creates a new collectible load context for a client mod.</summary>
    public ClientModLoadContext(string modId, string modDirectory, string shadowRoot)
        : base($"ClientMod:{modId}:{Guid.NewGuid():N}", isCollectible: true)
    {
        _modDirectory = Path.GetFullPath(modDirectory);
        _shadowDirectory = Path.Combine(shadowRoot, $"{modId}-{Guid.NewGuid():N}");
    }

    /// <summary>Copies the assembly (and optional <c>.pdb</c>) to the shadow directory and loads it without locking the source file.</summary>
    public Assembly LoadShadowCopy(string assemblyPath)
    {
        Directory.CreateDirectory(_shadowDirectory);
        string fileName = Path.GetFileName(assemblyPath);
        string shadowPath = Path.Combine(_shadowDirectory, fileName);
        File.Copy(assemblyPath, shadowPath, overwrite: true);

        string pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        if (File.Exists(pdbPath))
        {
            File.Copy(pdbPath, Path.ChangeExtension(shadowPath, ".pdb"), overwrite: true);
        }

        // Load from stream so neither Windows nor Linux keeps a file handle open on the shadow copy either,
        // enabling immediate shadow cleanup after GC unload!
        byte[] dllBytes = File.ReadAllBytes(shadowPath);
        string shadowPdb = Path.ChangeExtension(shadowPath, ".pdb");
        using var dllStream = new MemoryStream(dllBytes);
        if (File.Exists(shadowPdb))
        {
            byte[] pdbBytes = File.ReadAllBytes(shadowPdb);
            using var pdbStream = new MemoryStream(pdbBytes);
            return LoadFromStream(dllStream, pdbStream);
        }

        return LoadFromStream(dllStream);
    }

    /// <inheritdoc/>
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Always unify LocalExile.Client.Sdk with the host's own loaded copy (even when
        // LocalExile.Client.Host was loaded into hostfxr's IsolatedComponentLoadContext).
        if (string.Equals(assemblyName.Name, "LocalExile.Client.Sdk", StringComparison.OrdinalIgnoreCase))
        {
            return typeof(IClientMod).Assembly;
        }

        string candidate = Path.Combine(_modDirectory, assemblyName.Name + ".dll");
        if (File.Exists(candidate))
        {
            return LoadShadowCopy(candidate);
        }

        return null;
    }

    /// <inheritdoc/>
    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        if (string.IsNullOrWhiteSpace(unmanagedDllName))
        {
            return nint.Zero;
        }

        string? resolved = ResolveUnmanagedDllPath(unmanagedDllName);
        if (resolved is null)
        {
            return nint.Zero;
        }

        try
        {
            string nativeShadowDir = Path.Combine(_shadowDirectory, "native");
            Directory.CreateDirectory(nativeShadowDir);
            string shadowPath = Path.Combine(nativeShadowDir, Path.GetFileName(resolved));
            if (!File.Exists(shadowPath))
            {
                File.Copy(resolved, shadowPath, overwrite: true);
            }

            return LoadUnmanagedDllFromPath(shadowPath);
        }
        catch
        {
            return LoadUnmanagedDllFromPath(resolved);
        }
    }

    internal string? ResolveUnmanagedDllPath(string unmanagedDllName)
    {
        List<string> fileNames = [unmanagedDllName];
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (!unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                fileNames.Add(unmanagedDllName + ".dll");
            }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (!unmanagedDllName.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
            {
                fileNames.Add(unmanagedDllName + ".so");
                if (!unmanagedDllName.StartsWith("lib", StringComparison.Ordinal))
                {
                    fileNames.Add("lib" + unmanagedDllName + ".so");
                }
            }
            else if (!unmanagedDllName.StartsWith("lib", StringComparison.Ordinal))
            {
                fileNames.Add("lib" + unmanagedDllName);
            }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            if (!unmanagedDllName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
            {
                fileNames.Add(unmanagedDllName + ".dylib");
                if (!unmanagedDllName.StartsWith("lib", StringComparison.Ordinal))
                {
                    fileNames.Add("lib" + unmanagedDllName + ".dylib");
                }
            }
        }

        string archRid = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "win-x64"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? "osx-x64"
                : "linux-x64";

        string[] probeDirs =
        [
            _modDirectory,
            Path.Combine(_modDirectory, "native"),
            Path.Combine(_modDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native"),
            Path.Combine(_modDirectory, "runtimes", archRid, "native"),
        ];

        foreach (string dir in probeDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string fileName in fileNames)
            {
                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    internal void TryCleanupShadowDirectory()
    {
        try
        {
            if (Directory.Exists(_shadowDirectory))
            {
                Directory.Delete(_shadowDirectory, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Result status for an entry processed by <see cref="ClientModLoader.LoadModsFromDirectory"/>.</summary>
public enum ModLoadStatus
{
    Loaded = 0,
    Disabled = 1,
    InvalidManifest = 2,
    MissingDependency = 3,
    DependencyDisabled = 4,
    CyclicDependency = 5,
    DependencyFailed = 6,
    LoadFailed = 7,
    Conflict = 8,
}

/// <summary>Diagnostic outcome for a single mod discovered during batch directory loading.</summary>
public sealed record ModLoadDiagnostic(
    string ModId,
    string ModDirectory,
    ModLoadStatus Status,
    string Message,
    LoadedClientMod? LoadedMod = null);

/// <summary>Result of unloading a client mod, including collectible <see cref="AssemblyLoadContext"/> GC verification.</summary>
/// <param name="ModId">Identifier of the unloaded mod.</param>
/// <param name="WasLoaded">Whether the mod existed in the loader.</param>
/// <param name="UnloadedCleanly"><c>true</c> if the <see cref="WeakReference"/> to the load context died after GC passes.</param>
/// <param name="GcPasses">Number of GC collection cycles performed to verify unload.</param>
public sealed record ModUnloadResult(string ModId, bool WasLoaded, bool UnloadedCleanly, int GcPasses);

internal sealed class TrackedDisposableSet : IReadOnlyCollection<IDisposable>
{
    private readonly LinkedList<IDisposable> _list = new();
    private readonly Dictionary<IDisposable, LinkedListNode<IDisposable>> _nodes =
        new(ReferenceEqualityComparer.Instance);

    public int Count => _nodes.Count;

    public void Add(IDisposable item)
    {
        if (!_nodes.ContainsKey(item))
        {
            _nodes[item] = _list.AddLast(item);
        }
    }

    public bool Remove(IDisposable item)
    {
        if (_nodes.Remove(item, out LinkedListNode<IDisposable>? node))
        {
            _list.Remove(node);
            return true;
        }

        return false;
    }

    public void Clear()
    {
        _nodes.Clear();
        _list.Clear();
    }

    public IDisposable[] DrainReverse()
    {
        if (_nodes.Count == 0)
        {
            return [];
        }

        var snapshot = new IDisposable[_nodes.Count];
        int i = 0;
        for (LinkedListNode<IDisposable>? node = _list.Last; node is not null; node = node.Previous)
        {
            snapshot[i++] = node.Value;
        }

        _nodes.Clear();
        _list.Clear();
        return snapshot;
    }

    public IEnumerator<IDisposable> GetEnumerator() => _list.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _list.GetEnumerator();
}

/// <summary>Runtime state for a loaded client mod.</summary>
public sealed class LoadedClientMod
{
    /// <summary>Parsed manifest of the loaded mod.</summary>
    public ClientModManifest Manifest { get; }

    /// <summary>Source directory on disk.</summary>
    public string ModDirectory { get; }

    /// <summary>Writable per-mod persistent data directory outside <see cref="ModDirectory"/>.</summary>
    public string ModDataDirectory { get; }

    /// <summary>Resolved source assembly path (null for data-only payload mods).</summary>
    public string? AssemblyPath { get; }

    /// <summary>Current load generation counter (increments on every hot reload).</summary>
    public int Generation { get; }

    /// <summary>Whether the mod has been disabled due to repeated unhandled exceptions.</summary>
    public bool IsDisabled
    {
        get => _isDisabled;
        internal set => _isDisabled = value;
    }

    private volatile bool _isDisabled;

    /// <summary>Reason the mod was disabled, if <see cref="IsDisabled"/> is <c>true</c>.</summary>
    public string? DisabledReason { get; internal set; }

    /// <summary>Total number of caught faults from this mod's callbacks or frame ticks.</summary>
    public int FaultCount { get; internal set; }

    /// <summary>Most recent exception caught inside the fault wall, if any.</summary>
    public Exception? LastFault { get; internal set; }

    /// <summary>Per-mod persistent settings service.</summary>
    public ModSettingsService SettingsService { get; }

    /// <summary>Latest per-mod CPU profiler statistics snapshot.</summary>
    public PerModProfilerStats ProfilerStats => Profiler.ToSnapshot();

    internal ModProfilerBucket Profiler { get; } = new();
    internal ModReloadStateBag ReloadState { get; }
    internal string? PayloadDirectory { get; set; }
    internal Lock SyncRoot { get; } = new();
    internal ClientModLoadContext? LoadContext { get; set; }
    internal IClientMod? Instance { get; set; }
    internal bool ResourcesDisposed { get; set; }
    internal volatile bool IsUnloading;
    internal List<int> WidgetCallbackThreads { get; } = [];
    internal ScopedActions Actions { get; set; } = null!;
    internal TrackedDisposableSet TrackedDisposables { get; } = new();
    internal List<Action<float>> FrameCallbacks { get; } = [];

    internal LoadedClientMod(
        ClientModManifest manifest,
        string modDirectory,
        string modDataDirectory,
        string? assemblyPath,
        int generation,
        ModSettingsService settingsService,
        ModReloadStateBag reloadState)
    {
        Manifest = manifest;
        ModDirectory = modDirectory;
        ModDataDirectory = modDataDirectory;
        AssemblyPath = assemblyPath;
        Generation = generation;
        SettingsService = settingsService;
        ReloadState = reloadState;
    }

    /// <summary>Builds an immutable <see cref="ModInfo"/> diagnostic snapshot for this loaded mod.</summary>
    public ModInfo ToModInfo() => new(
        Id: Manifest.Id,
        Name: Manifest.Name,
        Version: Manifest.Version,
        Author: Manifest.Author,
        Description: Manifest.Description,
        ModDirectory: ModDirectory,
        ModDataDirectory: ModDataDirectory,
        Generation: Generation,
        IsDisabled: IsDisabled,
        DisabledReason: DisabledReason,
        FaultCount: FaultCount,
        LastFault: LastFault,
        HasSettings: SettingsService.HasSettings,
        Profiler: Profiler.ToSnapshot(),
        Depends: Manifest.EffectiveDepends,
        OptionalDepends: Manifest.EffectiveOptionalDepends,
        Conflicts: Manifest.EffectiveConflicts)
    {
        // The upstream name/description stay canonical; the host UI reads the display fields.
        DisplayName = LeceModText.Name(Manifest),
        DisplayDescription = LeceModText.Description(Manifest),
    };
}

/// <summary>
/// Loads, reloads, unloads, and fault-isolates managed client mods using collectible shadow-copied
/// <see cref="ClientModLoadContext"/> instances, enforcing <c>SdkVersionRange</c> and <c>RawAccess</c> manifest checks.
/// </summary>
public sealed class ClientModLoader : IDisposable
{
    private readonly ClientHostRuntime _runtime;
    private readonly string _shadowRoot;
    private readonly int _maxFaultsBeforeDisable;
    private readonly Dictionary<string, LoadedClientMod> _mods = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingModIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reloadingModIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingReloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _generations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModReloadStateBag> _reloadStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, HashSet<string>> _startupSpriteNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _reloadDebounces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _assetReloadDebounces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private bool _disposed;

    // files.hot_reload_invalidate_ext (0x1010560) is static_verified (live client invalidation for
    // .fxgraph/.ffx/.pet/.epk/.trl not yet verified in PoE 3.29.3d).
    private static readonly HashSet<string> HotReloadAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ui", ".dds", ".ot", ".ao", ".txt", ".xml", ".hlsl", ".fx", ".fxgraph", ".ffx", ".pet", ".epk", ".trl",
        ".ogg", ".wav", ".png", ".json", ".mat", ".sm", ".arm", ".tdt",
    };

    /// <summary>Raised when a mod throws an unhandled exception inside the host fault wall.</summary>
    public event Action<string, Exception, bool>? ModFaulted;

    /// <summary>Raised when a mod finishes loading or hot-reloading.</summary>
    public event Action<LoadedClientMod>? ModLoaded;

    /// <summary>Raised when a mod is unloaded.</summary>
    public event Action<ModUnloadResult>? ModUnloaded;

    /// <summary>Raised when a mod asset file is hot-reloaded without unloading the mod DLL (<c>(modId, virtualPath)</c>).</summary>
    public event Action<string, string>? AssetHotReloaded;

    /// <summary>Creates a new <see cref="ClientModLoader"/> bound to <paramref name="runtime"/>.</summary>
    public ClientModLoader(ClientHostRuntime runtime, string? shadowRoot = null, int maxFaultsBeforeDisable = 3)
    {
        _runtime = runtime;
        _shadowRoot = shadowRoot ?? Path.Combine(Path.GetTempPath(), "localexile-client-mods-shadow", Guid.NewGuid().ToString("N"));
        _maxFaultsBeforeDisable = Math.Max(1, maxFaultsBeforeDisable);
    }

    /// <summary>Snapshot of all currently loaded client mods.</summary>
    public IReadOnlyCollection<LoadedClientMod> LoadedMods
    {
        get { lock (_gate) { return [.. _mods.Values]; } }
    }

    /// <summary>Gets a loaded mod by id, or <c>null</c> if not loaded.</summary>
    public LoadedClientMod? GetMod(string modId)
    {
        lock (_gate)
        {
            return _mods.TryGetValue(modId, out LoadedClientMod? mod) ? mod : null;
        }
    }

    /// <summary>Returns handshake metadata for all currently loaded, non-disabled mods.</summary>
    public IReadOnlyList<InstalledClientModInfo> GetInstalledModSummaries()
    {
        lock (_gate)
        {
            return [.. _mods.Values
                .Where(m => !m.IsDisabled)
                .Select(m => new InstalledClientModInfo(m.Manifest.Id, m.Manifest.Version, m.Manifest.PayloadHash ?? m.Manifest.BundleSha256))];
        }
    }

    /// <summary>
    /// Scans <paramref name="modsDirectory"/> for mod subdirectories containing <c>mod.json</c>,
    /// enforces <c>Enabled</c> and <c>PayloadHash</c>, resolves <c>Depends</c> in deterministic topological order
    /// (detecting missing/disabled/cyclic dependencies), and loads all valid mods.
    /// </summary>
    public IReadOnlyList<ModLoadDiagnostic> LoadModsFromDirectory(string modsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modsDirectory);
        string fullRoot = Path.GetFullPath(modsDirectory);
        if (!Directory.Exists(fullRoot))
        {
            return [];
        }

        string[] subdirs = Directory.GetDirectories(fullRoot);
        Array.Sort(subdirs, StringComparer.OrdinalIgnoreCase);

        var diagnostics = new List<ModLoadDiagnostic>();
        var enabledEntries = new Dictionary<string, (
            ClientModManifest Manifest,
            string ModDir,
            string? AssemblyPath,
            List<string> Deps,
            List<string> OptionalDeps,
            List<string> Conflicts,
            List<string> LoadAfter,
            List<string> LoadBefore)>(StringComparer.OrdinalIgnoreCase);
        var disabledIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string modDir in subdirs)
        {
            string manifestPath = Path.Combine(modDir, "mod.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            ClientModManifest manifest;
            try
            {
                manifest = ClientModManifest.LoadFromFile(manifestPath);
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ModLoadDiagnostic(Path.GetFileName(modDir), modDir, ModLoadStatus.InvalidManifest, $"{ex.GetType().Name}: {ex.Message}"));
                continue;
            }

            if (!manifest.Enabled)
            {
                disabledIds.Add(manifest.Id);
                diagnostics.Add(new ModLoadDiagnostic(manifest.Id, modDir, ModLoadStatus.Disabled, $"Client mod '{manifest.Id}' is disabled (enabled=false)."));
                continue;
            }

            if (enabledEntries.ContainsKey(manifest.Id))
            {
                diagnostics.Add(new ModLoadDiagnostic(manifest.Id, modDir, ModLoadStatus.InvalidManifest, $"Duplicate mod id '{manifest.Id}' in '{modDir}'."));
                continue;
            }

            string? assemblyPath = ResolveAssemblyPath(manifest, modDir);
            List<string> deps = NormalizeModIdList(manifest.EffectiveDepends);
            List<string> optDeps = NormalizeModIdList(manifest.EffectiveOptionalDepends);
            List<string> conflicts = NormalizeModIdList(manifest.EffectiveConflicts);
            List<string> loadAfter = NormalizeModIdList(manifest.EffectiveLoadAfter);
            List<string> loadBefore = NormalizeModIdList(manifest.EffectiveLoadBefore);

            enabledEntries[manifest.Id] = (manifest, modDir, assemblyPath, deps, optDeps, conflicts, loadAfter, loadBefore);
        }

        var prunedReasons = new Dictionary<string, (ModLoadStatus Status, string Message)>(StringComparer.OrdinalIgnoreCase);

        // Enforce Conflicts against already-loaded mods first, then deterministically across batch entries.
        IReadOnlyCollection<LoadedClientMod> alreadyLoaded = LoadedMods;
        foreach (string id in enabledEntries.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var entry = enabledEntries[id];
            foreach (LoadedClientMod loadedMod in alreadyLoaded)
            {
                if (loadedMod.IsDisabled)
                {
                    continue;
                }

                if (entry.Conflicts.Contains(loadedMod.Manifest.Id, StringComparer.OrdinalIgnoreCase) ||
                    loadedMod.Manifest.EffectiveConflicts.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    prunedReasons[id] = (ModLoadStatus.Conflict, $"Mod '{id}' conflicts with already-loaded mod '{loadedMod.Manifest.Id}'.");
                    break;
                }
            }
        }

        string[] sortedBatchIds = [.. enabledEntries.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)];
        for (int i = 0; i < sortedBatchIds.Length; i++)
        {
            string a = sortedBatchIds[i];
            if (prunedReasons.ContainsKey(a))
            {
                continue;
            }

            var entryA = enabledEntries[a];
            for (int j = i + 1; j < sortedBatchIds.Length; j++)
            {
                string b = sortedBatchIds[j];
                if (prunedReasons.ContainsKey(b))
                {
                    continue;
                }

                var entryB = enabledEntries[b];
                if (entryA.Conflicts.Contains(b, StringComparer.OrdinalIgnoreCase) ||
                    entryB.Conflicts.Contains(a, StringComparer.OrdinalIgnoreCase))
                {
                    prunedReasons[b] = (ModLoadStatus.Conflict, $"Mod '{b}' conflicts with '{a}'.");
                }
            }
        }

        // Iteratively prune mods with missing, disabled, or conflicted hard dependencies until fixpoint.
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (string id in enabledEntries.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                if (prunedReasons.ContainsKey(id))
                {
                    continue;
                }

                var entry = enabledEntries[id];
                foreach (string dep in entry.Deps)
                {
                    if (disabledIds.Contains(dep))
                    {
                        prunedReasons[id] = (ModLoadStatus.DependencyDisabled, $"Dependency '{dep}' of '{id}' is disabled.");
                        changed = true;
                        break;
                    }

                    if (prunedReasons.TryGetValue(dep, out var depReason))
                    {
                        prunedReasons[id] = (depReason.Status, $"Dependency '{dep}' of '{id}' could not be loaded: {depReason.Message}");
                        changed = true;
                        break;
                    }

                    if (!enabledEntries.ContainsKey(dep) && GetMod(dep) is not { IsDisabled: false })
                    {
                        prunedReasons[id] = (ModLoadStatus.MissingDependency, $"Dependency '{dep}' of '{id}' was not found.");
                        changed = true;
                        break;
                    }
                }
            }
        }

        foreach (string id in prunedReasons.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var entry = enabledEntries[id];
            var reason = prunedReasons[id];
            diagnostics.Add(new ModLoadDiagnostic(id, entry.ModDir, reason.Status, reason.Message));
            enabledEntries.Remove(id);
        }

        // Step 1: Validate hard Depends graph via Kahn's algorithm so genuine hard cycles are rejected cleanly.
        var hardIndegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hardDependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in enabledEntries.Keys)
        {
            hardIndegree[id] = 0;
            hardDependents[id] = [];
        }

        foreach (var kv in enabledEntries)
        {
            string id = kv.Key;
            foreach (string dep in kv.Value.Deps)
            {
                if (enabledEntries.ContainsKey(dep) && !string.Equals(dep, id, StringComparison.OrdinalIgnoreCase))
                {
                    hardIndegree[id]++;
                    hardDependents[dep].Add(id);
                }
                else if (string.Equals(dep, id, StringComparison.OrdinalIgnoreCase))
                {
                    hardIndegree[id]++;
                    hardDependents[id].Add(id);
                }
            }
        }

        var hardCheckIndegree = new Dictionary<string, int>(hardIndegree, StringComparer.OrdinalIgnoreCase);
        var hardReady = hardCheckIndegree.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList();
        hardReady.Sort(StringComparer.OrdinalIgnoreCase);
        while (hardReady.Count > 0)
        {
            string current = hardReady[0];
            hardReady.RemoveAt(0);
            foreach (string dependent in hardDependents[current])
            {
                hardCheckIndegree[dependent]--;
                if (hardCheckIndegree[dependent] == 0)
                {
                    hardReady.Add(dependent);
                    hardReady.Sort(StringComparer.OrdinalIgnoreCase);
                }
            }
        }

        var cyclicIds = hardCheckIndegree.Where(kv => kv.Value > 0).Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string cyclicId in cyclicIds)
        {
            var entry = enabledEntries[cyclicId];
            diagnostics.Add(new ModLoadDiagnostic(
                cyclicId,
                entry.ModDir,
                ModLoadStatus.CyclicDependency,
                $"Cyclic dependency detected involving '{cyclicId}' (depends: [{string.Join(", ", entry.Deps)}])."));
            enabledEntries.Remove(cyclicId);
            hardIndegree.Remove(cyclicId);
            hardDependents.Remove(cyclicId);
        }

        // Step 2: Combined topological sort honoring hard Depends + soft OptionalDepends/LoadAfter/LoadBefore.
        // Because hard edges are verified acyclic above, any remaining cycle is purely soft and broken deterministically.
        var combinedEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var combinedIndegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var remainingHardIndegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in enabledEntries.Keys)
        {
            combinedEdges[id] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            combinedIndegree[id] = 0;
            remainingHardIndegree[id] = 0;
        }

        void AddEdge(string before, string after, bool isHard)
        {
            if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase) ||
                !enabledEntries.ContainsKey(before) ||
                !enabledEntries.ContainsKey(after))
            {
                return;
            }

            if (combinedEdges[before].Add(after))
            {
                combinedIndegree[after]++;
            }

            if (isHard)
            {
                remainingHardIndegree[after]++;
            }
        }

        foreach (var kv in enabledEntries)
        {
            string id = kv.Key;
            foreach (string dep in kv.Value.Deps) AddEdge(dep, id, isHard: true);
            foreach (string opt in kv.Value.OptionalDeps) AddEdge(opt, id, isHard: false);
            foreach (string after in kv.Value.LoadAfter) AddEdge(after, id, isHard: false);
            foreach (string before in kv.Value.LoadBefore) AddEdge(id, before, isHard: false);
        }

        var remaining = new HashSet<string>(enabledEntries.Keys, StringComparer.OrdinalIgnoreCase);
        var loadOrder = new List<string>(enabledEntries.Count);

        while (remaining.Count > 0)
        {
            string? next = remaining
                .Where(id => combinedIndegree[id] == 0)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (next is null)
            {
                // Break soft-only cycle deterministically by picking lexicographically first node with all hard deps satisfied.
                next = remaining
                    .Where(id => remainingHardIndegree[id] == 0)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                    .First();
                _runtime.Log("WARN", "loader", $"Breaking soft ordering cycle (optionalDepends/loadAfter/loadBefore) by loading '{next}' next.");
            }

            remaining.Remove(next);
            loadOrder.Add(next);

            foreach (string dependent in combinedEdges[next])
            {
                if (remaining.Contains(dependent))
                {
                    combinedIndegree[dependent] = Math.Max(0, combinedIndegree[dependent] - 1);
                }
            }

            if (hardDependents.TryGetValue(next, out List<string>? hDeps))
            {
                foreach (string hd in hDeps)
                {
                    if (remaining.Contains(hd))
                    {
                        remainingHardIndegree[hd] = Math.Max(0, remainingHardIndegree[hd] - 1);
                    }
                }
            }
        }

        var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in loadOrder)
        {
            var entry = enabledEntries[id];
            string? failedDep = entry.Deps.FirstOrDefault(d => failedIds.Contains(d));
            if (failedDep is not null)
            {
                failedIds.Add(id);
                diagnostics.Add(new ModLoadDiagnostic(
                    id,
                    entry.ModDir,
                    ModLoadStatus.DependencyFailed,
                    $"Skipped '{id}' because dependency '{failedDep}' failed to load."));
                continue;
            }

            try
            {
                LoadedClientMod loaded = LoadMod(entry.Manifest, entry.ModDir, entry.AssemblyPath);
                diagnostics.Add(new ModLoadDiagnostic(id, entry.ModDir, ModLoadStatus.Loaded, "Loaded successfully.", loaded));
            }
            catch (Exception ex)
            {
                failedIds.Add(id);
                diagnostics.Add(new ModLoadDiagnostic(id, entry.ModDir, ModLoadStatus.LoadFailed, $"{ex.GetType().Name}: {ex.Message}"));
            }
        }

        return diagnostics;
    }

    private static List<string> NormalizeModIdList(IReadOnlyList<string> ids) =>
        ids.Where(d => !string.IsNullOrWhiteSpace(d) && !string.Equals(d, "Game", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Loads a client mod from a directory containing <c>mod.json</c> (and optionally a client DLL and/or <c>files/</c> payload).
    /// </summary>
    public LoadedClientMod LoadModFromDirectory(string modDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
        string fullDir = Path.GetFullPath(modDirectory);
        string manifestPath = Path.Combine(fullDir, "mod.json");
        if (!File.Exists(manifestPath))
        {
            throw new FileNotFoundException($"Client mod manifest not found at '{manifestPath}'.", manifestPath);
        }

        ClientModManifest manifest = ClientModManifest.LoadFromFile(manifestPath);
        string? assemblyPath = ResolveAssemblyPath(manifest, fullDir);
        return LoadMod(manifest, fullDir, assemblyPath);
    }

    private static string? ResolveAssemblyPath(ClientModManifest manifest, string fullDir)
    {
        if (!string.IsNullOrWhiteSpace(manifest.Assembly))
        {
            return Path.Combine(fullDir, manifest.Assembly);
        }

        string convention = Path.Combine(fullDir, $"{manifest.Id}.Client.dll");
        return File.Exists(convention) ? convention : null;
    }

    /// <summary>
    /// Loads a client mod from an explicit <see cref="ClientModManifest"/> and optional compiled DLL path.
    /// </summary>
    public LoadedClientMod LoadMod(ClientModManifest manifest, string modDirectory, string? assemblyPath = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);

        if (!manifest.Enabled)
        {
            throw new InvalidOperationException($"Client mod '{manifest.Id}' is disabled in its manifest.");
        }

        if (!SdkVersion.IsCompatible(manifest.SdkVersionRange))
        {
            throw new InvalidOperationException(
                $"Client mod '{manifest.Id}' requires SDK version '{manifest.SdkVersionRange}', but active SDK is '{SdkVersion.Current}'.");
        }

        string fullDir = Path.GetFullPath(modDirectory);
        int generation;
        ModReloadStateBag reloadState;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mods.ContainsKey(manifest.Id))
            {
                throw new InvalidOperationException($"Client mod '{manifest.Id}' is already loaded. Use ReloadModAsync to reload it.");
            }

            foreach (LoadedClientMod existingMod in _mods.Values)
            {
                if (existingMod.IsDisabled)
                {
                    continue;
                }

                if (manifest.EffectiveConflicts.Contains(existingMod.Manifest.Id, StringComparer.OrdinalIgnoreCase) ||
                    existingMod.Manifest.EffectiveConflicts.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Client mod '{manifest.Id}' conflicts with already-loaded mod '{existingMod.Manifest.Id}'.");
                }
            }

            generation = _generations.TryGetValue(manifest.Id, out int prev) ? prev + 1 : 1;
            _generations[manifest.Id] = generation;
            reloadState = GetOrCreateReloadStateLocked(manifest.Id);
        }

        string modDataDir = _runtime.ResolveModDataDirectory(manifest.Id, fullDir);
        var settingsService = new ModSettingsService(manifest.Id, LeceModText.Name(manifest), fullDir, modDataDir, _runtime.Log, _runtime.RefreshBuiltInModSettingsTab);
        var loaded = new LoadedClientMod(manifest, fullDir, modDataDir, assemblyPath, generation, settingsService, reloadState);

        // Register loose payload directory if present.
        // WaypointModInstaller copies mod.json (with payloadDir: "client") into Client/Mods/<id>/mod.json
        // while deploying UTF-16LE loose overlays into Client/Mods/<id>/files/, so fall back to "files"
        // whenever manifest.PayloadDir does not exist in the deployed mod folder.
        string? payloadDir = null;
        if (!string.IsNullOrWhiteSpace(manifest.PayloadDir))
        {
            string declared = Path.Combine(fullDir, manifest.PayloadDir);
            if (Directory.Exists(declared))
            {
                payloadDir = declared;
            }
        }

        if (payloadDir is null)
        {
            string defaultFilesDir = Path.Combine(fullDir, "files");
            if (Directory.Exists(defaultFilesDir))
            {
                payloadDir = defaultFilesDir;
            }
        }

        if (payloadDir is not null)
        {
            loaded.PayloadDirectory = Path.GetFullPath(payloadDir);
            TrackModDisposable(loaded, _runtime.FileOverlayService.RegisterDirectoryForMod(manifest.Id, payloadDir, priority: 0));
        }

        try
        {
            RegisterDeclaredActions(loaded);
            RegisterDeclaredLoadingScreens(loaded);
            WarnUnservedSpritePatches(manifest.Id, fullDir, payloadDir);
            WarnEarlyBootLocaleIssues(manifest.Id, fullDir, payloadDir);
        }
        catch
        {
            DisposeTracked(loaded);
            throw;
        }

        if (!string.IsNullOrWhiteSpace(assemblyPath))
        {
            if (!File.Exists(assemblyPath))
            {
                DisposeTracked(loaded);
                throw new FileNotFoundException($"Client mod assembly '{assemblyPath}' was not found.", assemblyPath);
            }

            if (!string.IsNullOrWhiteSpace(manifest.PayloadHash))
            {
                try
                {
                    VerifyAssemblyPayloadHash(assemblyPath, manifest.PayloadHash, manifest.Id);
                }
                catch
                {
                    DisposeTracked(loaded);
                    throw;
                }
            }

            ClientModLoadContext alc = new(manifest.Id, fullDir, _shadowRoot);
            try
            {
                Assembly asm = alc.LoadShadowCopy(assemblyPath);
                Type? modType = asm.GetExportedTypes()
                    .FirstOrDefault(t => !t.IsAbstract && !t.IsInterface && typeof(IClientMod).IsAssignableFrom(t));

                if (modType is null)
                {
                    throw new InvalidOperationException(
                        $"Assembly '{Path.GetFileName(assemblyPath)}' for mod '{manifest.Id}' contains no public non-abstract IClientMod implementation.");
                }

                var instance = (IClientMod)(Activator.CreateInstance(modType)
                    ?? throw new InvalidOperationException($"Failed to instantiate '{modType.FullName}'."));

                loaded.LoadContext = alc;
                loaded.Instance = instance;

                var context = new ScopedClientContext(_runtime, this, loaded);
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _loadingModIds.Add(manifest.Id);
                }

                instance.Load(context);
                bool disposedDuringLoad;
                lock (_gate)
                {
                    _loadingModIds.Remove(manifest.Id);
                    disposedDuringLoad = _disposed;
                    if (!disposedDuringLoad)
                    {
                        _mods[manifest.Id] = loaded;
                    }
                    else
                    {
                        _reloadStates.Remove(manifest.Id);
                    }
                }

                if (disposedDuringLoad)
                {
                    try { instance.Unload(); }
                    catch { }

                    if (instance is IDisposable disposableInstance)
                    {
                        try { disposableInstance.Dispose(); }
                        catch { }
                    }

                    ObjectDisposedException.ThrowIf(disposedDuringLoad, this);
                }
            }
            catch
            {
                lock (_gate)
                {
                    _loadingModIds.Remove(manifest.Id);
                    if (_disposed)
                    {
                        _reloadStates.Remove(manifest.Id);
                    }
                }

                DisposeTracked(loaded);
                loaded.Instance = null;
                loaded.LoadContext = null;
                alc.Unload();
                alc.TryCleanupShadowDirectory();
                throw;
            }
        }
        else
        {
            bool disposedDuringLoad;
            lock (_gate)
            {
                disposedDuringLoad = _disposed;
                if (!disposedDuringLoad)
                {
                    _mods[manifest.Id] = loaded;
                }
                else
                {
                    _reloadStates.Remove(manifest.Id);
                }
            }

            if (disposedDuringLoad)
            {
                DisposeTracked(loaded);
                ObjectDisposedException.ThrowIf(disposedDuringLoad, this);
            }
        }

        ModLoaded?.Invoke(loaded);
        return loaded;
    }

    // Only Waypoint merges nativeClient.spritePatches (into .merged-cache, when it installs a mod), so a mod copied into
    // Mods/ by hand, or one the cache was built without, gets blank pictures with no error from the game.
    private void WarnUnservedSpritePatches(string modId, string modDir, string? payloadDir)
    {
        try
        {
            List<string> declared = ReadSpritePatchNames(Path.Combine(modDir, "mod.json"));
            if (declared.Count == 0)
            {
                return;
            }

            string modsRoot = Path.GetDirectoryName(Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? modDir;
            HashSet<string>? served = StartupSpriteNames(modsRoot);
            if (served is null)
            {
                return;
            }

            if (payloadDir is not null && FindUiImagesList(payloadDir) is { } ownPath && ReadSpriteList(ownPath) is { } own)
            {
                served = new HashSet<string>(served, StringComparer.OrdinalIgnoreCase);
                served.UnionWith(own);
            }

            List<string> missing = [.. declared.Where(n => !served.Contains(n))];
            if (missing.Count == 0)
            {
                return;
            }

            string shown = string.Join(", ", missing.Take(5).Select(n => $"'{n}'")) + (missing.Count > 5 ? $" and {missing.Count - 5} more" : string.Empty);
            _runtime.Log(
                "WARN",
                modId,
                $"{missing.Count} of the {declared.Count} sprite(s) in mod.json nativeClient.spritePatches are not in any sprite list the game reads at startup ({shown}), so they show blank. "
                + "LECE merges spritePatches into Client/Mods/.merged-cache via `nativemods rebuild-cache` (or automatically at host startup): rebuild the merged cache and restart the game.");
        }
        catch (Exception ex)
        {
            // Best effort: a hint must never stop a mod from loading.
            _runtime.Log("DEBUG", modId, $"Skipped the spritePatches check: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void WarnEarlyBootLocaleIssues(string modId, string modDir, string? payloadDir)
    {
        try
        {
            HashSet<string> declaredReplaces = ReadDeclaredReplaces(Path.Combine(modDir, "mod.json"));
            string fullModDir = Path.GetFullPath(modDir);

            if (payloadDir is not null)
            {
                string fullPayloadDir = Path.GetFullPath(payloadDir);
                string relPayload = Path.GetRelativePath(fullModDir, fullPayloadDir)
                    .Replace('\\', '/').Trim('/');
                bool isStartupFolder = relPayload.Equals("files", StringComparison.OrdinalIgnoreCase) ||
                    relPayload.Equals("client", StringComparison.OrdinalIgnoreCase);

                if (!isStartupFolder &&
                    (declaredReplaces.Any(IsEarlyBootLocaleVirtualPath) || HasEarlyBootLocaleFiles(fullPayloadDir)))
                {
                    _runtime.Log(
                        "WARN",
                        modId,
                        $"Mod payload directory '{relPayload}' is not pre-indexed at t=0 by the native startup "
                        + "overlay (only 'files/' and 'client/' plus '.merged-cache/' are scanned before boot). "
                        + "Early-boot/locale assets (such as data/languages.dat, Data/<Locale>/*.datc64, or "
                        + "Metadata/UI/UISettings.xml) should live under 'client/' or 'files/' and declare stock "
                        + "overrides in nativeClient.replaces.");
                }
            }

            string? looseUiSettings = FindLooseUiSettingsFile(payloadDir, fullModDir);
            if (looseUiSettings is not null &&
                !declaredReplaces.Contains("metadata/ui/uisettings.xml"))
            {
                string modsRoot = Path.GetDirectoryName(
                    fullModDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? fullModDir;
                string? mergedUiSettings = FindMergedCacheUiSettings(modsRoot);
                if (mergedUiSettings is not null)
                {
                    _runtime.Log(
                        "WARN",
                        modId,
                        "Mod contains a loose 'Metadata/UI/UISettings.xml' that is not declared in "
                        + "nativeClient.replaces, so '.merged-cache/Metadata/UI/UISettings.xml' shadows it at "
                        + "higher LIFO priority. Declare 'Metadata/UI/UISettings.xml' in nativeClient.replaces "
                        + "and rebuild the merged cache so uiFonts merges on top of your locale pack.");
                }
            }
        }
        catch (Exception ex)
        {
            // Best effort: a diagnostic must never stop a mod from loading.
            _runtime.Log("DEBUG", modId, $"Skipped early-boot locale check: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static HashSet<string> ReadDeclaredReplaces(string manifestPath)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(manifestPath))
        {
            return result;
        }

        using JsonDocument doc = JsonDocument.Parse(
            File.ReadAllText(manifestPath),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        JsonElement? replacesEl = null;
        if (TryGetPropertyIgnoreCase(doc.RootElement, "nativeClient", out JsonElement nc) &&
            nc.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(nc, "replaces", out JsonElement ncReplaces) &&
            ncReplaces.ValueKind == JsonValueKind.Array)
        {
            replacesEl = ncReplaces;
        }

        if (replacesEl is not { } arr)
        {
            return result;
        }

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s && !string.IsNullOrWhiteSpace(s))
            {
                string norm = NormalizeDeclaredVirtualPath(s);
                if (norm.Length > 0)
                {
                    result.Add(norm);
                }
            }
        }

        return result;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool HasEarlyBootLocaleFiles(string dir)
    {
        if (!Directory.Exists(dir) || IsReparsePoint(dir))
        {
            return false;
        }

        if (FindPhysicalRelativeFileCaseInsensitive(dir, "Metadata", "UI", "UISettings.xml") is not null)
        {
            return true;
        }

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string subDir in Directory.EnumerateDirectories(dir))
        {
            if (!Path.GetFileName(subDir).Equals("Data", StringComparison.OrdinalIgnoreCase) ||
                IsReparsePoint(subDir))
            {
                continue;
            }

            if (Directory.EnumerateFiles(subDir, "*.dat*", enumOptions).Any())
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindLooseUiSettingsFile(string? payloadDir, string fullModDir)
    {
        string?[] candidates =
        [
            payloadDir,
            Path.Combine(fullModDir, "files"),
            Path.Combine(fullModDir, "client"),
        ];
        foreach (string? root in candidates)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root) || IsReparsePoint(root))
            {
                continue;
            }

            string? found = FindPhysicalRelativeFileCaseInsensitive(root, "Metadata", "UI", "UISettings.xml");
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private string? FindMergedCacheUiSettings(string modsRoot)
    {
        var dirs = new List<string>();
        if (_runtime.MergedCacheMount is { Mounted: true, MergedCacheDirectory: { Length: > 0 } mounted })
        {
            dirs.Add(mounted);
        }

        dirs.Add(Path.Combine(modsRoot, ".merged-cache"));
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir) || IsReparsePoint(dir))
            {
                continue;
            }

            string? found = FindPhysicalRelativeFileCaseInsensitive(dir, "Metadata", "UI", "UISettings.xml");
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string? FindPhysicalRelativeFileCaseInsensitive(string root, params string[] segments)
    {
        string current = root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            string? next = null;
            foreach (string sub in Directory.EnumerateDirectories(current))
            {
                if (Path.GetFileName(sub).Equals(segments[i], StringComparison.OrdinalIgnoreCase) &&
                    !IsReparsePoint(sub))
                {
                    next = sub;
                    break;
                }
            }

            if (next is null)
            {
                return null;
            }

            current = next;
        }

        string fileName = segments[^1];
        foreach (string file in Directory.EnumerateFiles(current))
        {
            if (Path.GetFileName(file).Equals(fileName, StringComparison.OrdinalIgnoreCase) &&
                !IsReparsePoint(file))
            {
                return file;
            }
        }

        return null;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static string NormalizeDeclaredVirtualPath(string virtualPath)
    {
        string trimmed = virtualPath.Trim().Replace('\\', '/');
        string[] parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var normalized = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            normalized.Add(part);
        }

        return string.Join('/', normalized).ToLowerInvariant();
    }

    internal static bool IsEarlyBootLocaleVirtualPath(string? virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        string norm = NormalizeDeclaredVirtualPath(virtualPath);
        if (norm == "metadata/ui/uisettings.xml" || norm == "data/languages.dat")
        {
            return true;
        }

        return norm.StartsWith("data/", StringComparison.Ordinal) &&
            (norm.EndsWith(".datc64", StringComparison.Ordinal) ||
             norm.EndsWith(".datcl64", StringComparison.Ordinal) ||
             norm.EndsWith(".dat", StringComparison.Ordinal));
    }

    /// <summary>
    /// Every sprite name the game can have read from <c>art/uiimages1.txt</c> at startup: the stock list and each copy the
    /// native shim mounts before the game starts (<c>files</c> and <c>client</c> of each
    /// <c>Mods/&lt;dir&gt;</c> not starting with a dot, <c>.merged-cache</c>, <c>LECE_MERGED_CACHE_DIR</c>, <c>LECE_OVERLAY_DIR</c>). A union, so only names in none of
    /// them are reported. Null when the stock list cannot be read. Computed once per mods folder: the game reads the list
    /// only at startup.
    /// </summary>
    private HashSet<string>? StartupSpriteNames(string modsRoot)
    {
        lock (_startupSpriteNames)
        {
            if (_startupSpriteNames.TryGetValue(modsRoot, out var cached))
            {
                return cached;
            }
        }

        HashSet<string>? names = null;
        if (_runtime.FileOverlayService.ReadStockGameFile("art/uiimages1.txt") is { } stock)
        {
            names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddSpriteNames(names, stock);
            var dirs = new List<string>();
            foreach (string dir in Directory.EnumerateDirectories(modsRoot))
            {
                // Like the shim: files/ and client/ of each non-dot folder, and the root of .merged-cache only.
                string name = Path.GetFileName(dir);
                if (name.StartsWith('.'))
                {
                    if (name.Equals(".merged-cache", StringComparison.OrdinalIgnoreCase))
                    {
                        dirs.Add(dir);
                    }

                    continue;
                }

                dirs.AddRange([Path.Combine(dir, "files"), Path.Combine(dir, "client")]);
            }

            if (_runtime.MergedCacheMount is { Mounted: true, MergedCacheDirectory: { Length: > 0 } mountedCacheDir })
            {
                dirs.Add(mountedCacheDir);
            }

            foreach (string variable in (string[])["LECE_MERGED_CACHE_DIR", "NATIVEMODS_MERGED_CACHE_DIR", "LECE_OVERLAY_DIR", "NATIVEMODS_OVERLAY_DIR"])
            {
                dirs.AddRange((Environment.GetEnvironmentVariable(variable) ?? string.Empty)
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            foreach (string dir in dirs)
            {
                if (FindUiImagesList(dir) is { } listPath && ReadSpriteList(listPath) is { } list)
                {
                    names.UnionWith(list);
                }
            }
        }

        if (names is not null)
        {
            // A failed stock read is retried by the next mod rather than turning the check off for the session.
            lock (_startupSpriteNames)
            {
                _startupSpriteNames[modsRoot] = names;
            }
        }

        return names;
    }

    private static string? FindUiImagesList(string baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return null;
        }

        string exact = Path.Combine(baseDir, "art", "uiimages1.txt");
        if (File.Exists(exact))
        {
            return exact;
        }

        if (!Directory.Exists(baseDir))
        {
            return null;
        }

        foreach (string subDir in Directory.EnumerateDirectories(baseDir))
        {
            if (!string.Equals(Path.GetFileName(subDir), "art", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(subDir))
            {
                if (string.Equals(Path.GetFileName(file), "uiimages1.txt", StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }

        return null;
    }

    private static HashSet<string>? ReadSpriteList(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddSpriteNames(names, File.ReadAllBytes(path));
        return names;
    }

    private static void AddSpriteNames(HashSet<string> names, byte[] list)
    {
        foreach (string line in ClientTextEncoding.DecodeText(list).Split('\n'))
        {
            string s = line.TrimStart();
            int end = s.Length > 1 && s[0] == '"' ? s.IndexOf('"', 1) : -1;
            if (end > 1)
            {
                names.Add(s[1..end]);
            }
        }
    }

    /// <summary>
    /// The distinct <c>name</c>s of the <c>nativeClient.spritePatches</c> entries in a mod.json (keys matched
    /// case-insensitively, like Waypoint); empty when there are none.
    /// </summary>
    internal static List<string> ReadSpritePatchNames(string manifestPath)
    {
        if (!File.Exists(manifestPath))
        {
            return [];
        }

        using var doc = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(manifestPath),
            new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Property(doc.RootElement, "nativeClient") is { } nc
            && Property(nc, "spritePatches") is { ValueKind: System.Text.Json.JsonValueKind.Array } patches)
        {
            foreach (var patch in patches.EnumerateArray())
            {
                if (Property(patch, "name") is { ValueKind: System.Text.Json.JsonValueKind.String } name
                    && name.GetString()!.Trim() is { Length: > 0 } trimmed
                    && seen.Add(trimmed))
                {
                    names.Add(trimmed);
                }
            }
        }

        return names;

        static System.Text.Json.JsonElement? Property(System.Text.Json.JsonElement element, string key)
        {
            if (element.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value;
                    }
                }
            }

            return null;
        }
    }

    private static void VerifyAssemblyPayloadHash(string assemblyPath, string payloadHash, string modId)
    {
        string expected = payloadHash.Trim();
        if (expected.Length != 64 || !expected.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException(
                $"Client mod '{modId}' has malformed payloadHash '{payloadHash}' (expected 64 hex characters for SHA-256).");
        }

        using FileStream fs = File.OpenRead(assemblyPath);
        byte[] actualHash = SHA256.HashData(fs);
        string actualHex = Convert.ToHexStringLower(actualHash);
        if (!string.Equals(actualHex, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"PayloadHash verification failed for client mod '{modId}' ('{Path.GetFileName(assemblyPath)}'): expected {expected}, actual {actualHex}.");
        }
    }

    /// <summary>
    /// Loads an already-instantiated in-process <see cref="IClientMod"/> (useful for unit tests and built-in mods)
    /// with full manifest permission checks, tracked disposables, and fault isolation.
    /// </summary>
    public LoadedClientMod LoadInProcessMod(ClientModManifest manifest, IClientMod instance, string? modDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(instance);

        if (!manifest.Enabled)
        {
            throw new InvalidOperationException($"Client mod '{manifest.Id}' is disabled in its manifest.");
        }

        if (!SdkVersion.IsCompatible(manifest.SdkVersionRange))
        {
            throw new InvalidOperationException(
                $"Client mod '{manifest.Id}' requires SDK version '{manifest.SdkVersionRange}', but active SDK is '{SdkVersion.Current}'.");
        }

        int generation;
        ModReloadStateBag reloadState;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mods.ContainsKey(manifest.Id))
            {
                throw new InvalidOperationException($"Client mod '{manifest.Id}' is already loaded.");
            }

            foreach (LoadedClientMod existingMod in _mods.Values)
            {
                if (existingMod.IsDisabled)
                {
                    continue;
                }

                if (manifest.EffectiveConflicts.Contains(existingMod.Manifest.Id, StringComparer.OrdinalIgnoreCase) ||
                    existingMod.Manifest.EffectiveConflicts.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Client mod '{manifest.Id}' conflicts with already-loaded mod '{existingMod.Manifest.Id}'.");
                }
            }

            generation = _generations.TryGetValue(manifest.Id, out int prev) ? prev + 1 : 1;
            _generations[manifest.Id] = generation;
            reloadState = GetOrCreateReloadStateLocked(manifest.Id);
        }

        string resolvedModDir = modDirectory ?? Environment.CurrentDirectory;
        string modDataDir = _runtime.ResolveModDataDirectory(manifest.Id, resolvedModDir);
        var settingsService = new ModSettingsService(manifest.Id, LeceModText.Name(manifest), resolvedModDir, modDataDir, _runtime.Log, _runtime.RefreshBuiltInModSettingsTab);
        var loaded = new LoadedClientMod(manifest, resolvedModDir, modDataDir, null, generation, settingsService, reloadState)
        {
            Instance = instance,
        };

        try
        {
            RegisterDeclaredActions(loaded);
            RegisterDeclaredLoadingScreens(loaded);
            var context = new ScopedClientContext(_runtime, this, loaded);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _loadingModIds.Add(manifest.Id);
            }

            instance.Load(context);
            bool disposedDuringLoad;
            lock (_gate)
            {
                _loadingModIds.Remove(manifest.Id);
                disposedDuringLoad = _disposed;
                if (!disposedDuringLoad)
                {
                    _mods[manifest.Id] = loaded;
                }
                else
                {
                    _reloadStates.Remove(manifest.Id);
                }
            }

            if (disposedDuringLoad)
            {
                try { instance.Unload(); }
                catch { }

                if (instance is IDisposable disposableInstance)
                {
                    try { disposableInstance.Dispose(); }
                    catch { }
                }

                ObjectDisposedException.ThrowIf(disposedDuringLoad, this);
            }
        }
        catch
        {
            lock (_gate)
            {
                _loadingModIds.Remove(manifest.Id);
                if (_disposed)
                {
                    _reloadStates.Remove(manifest.Id);
                }
            }

            DisposeTracked(loaded);
            loaded.Instance = null;
            throw;
        }

        ModLoaded?.Invoke(loaded);
        return loaded;
    }

    /// <summary>
    /// Unloads a loaded client mod, disposes all tracked resources, unloads its collectible
    /// <see cref="AssemblyLoadContext"/>, and verifies collection using a <see cref="WeakReference"/>.
    /// </summary>
    public Task<ModUnloadResult> UnloadModAsync(string modId, int maxGcPasses = 12) =>
        UnloadModCoreAsync(modId, maxGcPasses, preserveReloadState: false);

    private Task<ModUnloadResult> UnloadModCoreAsync(string modId, int maxGcPasses, bool preserveReloadState)
    {
        (bool found, WeakReference? alcRef, string? shadowDir) = DetachAndInitiateUnload(modId, preserveReloadState);
        if (!found)
        {
            return Task.FromResult(new ModUnloadResult(modId, WasLoaded: false, UnloadedCleanly: true, GcPasses: 0));
        }

        int passes = 0;
        bool clean = alcRef is null;
        while (alcRef is not null && alcRef.IsAlive && passes < maxGcPasses)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            passes++;
        }

        if (alcRef is not null)
        {
            clean = !alcRef.IsAlive;
        }

        if (shadowDir is not null)
        {
            try
            {
                if (Directory.Exists(shadowDir))
                {
                    Directory.Delete(shadowDir, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var result = new ModUnloadResult(modId, WasLoaded: true, UnloadedCleanly: clean, GcPasses: passes);
        ModUnloaded?.Invoke(result);
        return Task.FromResult(result);
    }

    // NoInlining guarantees no local strong references to ALC or mod instance remain on the caller's stack frame!
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (bool Found, WeakReference? AlcRef, string? ShadowDir) DetachAndInitiateUnload(
        string modId, bool preserveReloadState = false)
    {
        LoadedClientMod? loaded;
        lock (_gate)
        {
            if (!_mods.Remove(modId, out loaded))
            {
                return (false, null, null);
            }
            if (!preserveReloadState)
            {
                _reloadStates.Remove(modId);
            }
            loaded.IsUnloading = true;
        }

        // A callback can request its own unload. Only wait for other threads.
        lock (loaded.WidgetCallbackThreads)
        {
            while (loaded.WidgetCallbackThreads.Exists(id => id != Environment.CurrentManagedThreadId))
                Monitor.Wait(loaded.WidgetCallbackThreads);
        }

        // Native unregister waits on dispatch_gate. Never wait with the loader lock held.
        loaded.Actions?.Dispose();
        try
        {
            loaded.Instance?.Unload();
        }
        catch (Exception ex)
        {
            _runtime.Log("WARN", modId, $"Unload() threw an exception: {ex.Message}");
        }

        if (loaded.Instance is IDisposable disposableMod)
        {
            try { disposableMod.Dispose(); }
            catch (Exception ex) { _runtime.Log("WARN", modId, $"Dispose() threw an exception: {ex.Message}"); }
        }

        DisposeTracked(loaded);
        loaded.FrameCallbacks.Clear();
        loaded.Instance = null;

        ClientModLoadContext? alc = loaded.LoadContext;
        loaded.LoadContext = null;
        if (alc is null)
        {
            return (true, null, null);
        }

        string shadowDir = alc.ShadowDirectory;
        var weakRef = new WeakReference(alc, trackResurrection: true);
        alc.Unload();
        TryClearSystemTextJsonMetadataCache();
        return (true, weakRef, shadowDir);
    }

    private static void TryClearSystemTextJsonMetadataCache()
    {
        // Defense-in-depth: if a client mod invoked System.Text.Json.JsonSerializer directly on its own types,
        // flush STJ's hot-reload metadata cache so the collectible AssemblyLoadContext is not pinned.
        try
        {
            Type? handler = typeof(System.Text.Json.JsonSerializerOptions).Assembly
                .GetType("System.Text.Json.JsonSerializerOptionsUpdateHandler");
            handler?.GetMethod("ClearCache", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, [null]);
        }
        catch
        {
            // Best-effort only; MessageCodec itself uses CollectibleJsonCodec and never populates STJ caches for collectible types.
        }
    }

    private ModReloadStateBag GetOrCreateReloadStateLocked(string modId)
    {
        if (!_reloadStates.TryGetValue(modId, out ModReloadStateBag? bag))
        {
            bag = new ModReloadStateBag();
            _reloadStates[modId] = bag;
        }

        return bag;
    }

    private sealed record ReloadDescriptor(string ModId, ClientModManifest Manifest, string ModDirectory, string? AssemblyPath);

    /// <summary>
    /// Collects <paramref name="rootModId"/> plus all currently loaded mods that directly or transitively
    /// depend on it, ordered topologically (root first, dependents after).
    /// </summary>
    private List<ReloadDescriptor> CollectCascadeReloadOrder(string rootModId)
    {
        Dictionary<string, LoadedClientMod> snapshot;
        lock (_gate)
        {
            snapshot = new Dictionary<string, LoadedClientMod>(_mods, StringComparer.OrdinalIgnoreCase);
        }

        if (!snapshot.TryGetValue(rootModId, out LoadedClientMod? root))
        {
            throw new KeyNotFoundException($"Client mod '{rootModId}' is not currently loaded.");
        }

        // Build reverse adjacency: dep -> mods that depend on dep (Depends, OptionalDepends, LoadAfter).
        var reverseDeps = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadedClientMod mod in snapshot.Values)
        {
            foreach (string dep in mod.Manifest.EffectiveDepends
                .Concat(mod.Manifest.EffectiveOptionalDepends)
                .Concat(mod.Manifest.EffectiveLoadAfter)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!reverseDeps.TryGetValue(dep, out List<string>? list))
                {
                    list = [];
                    reverseDeps[dep] = list;
                }

                list.Add(mod.Manifest.Id);
            }
        }

        // BFS from rootModId to gather affected mods.
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.Manifest.Id };
        var queue = new Queue<string>();
        queue.Enqueue(root.Manifest.Id);
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (reverseDeps.TryGetValue(cur, out List<string>? kids))
            {
                foreach (string kid in kids)
                {
                    if (affected.Add(kid))
                    {
                        queue.Enqueue(kid);
                    }
                }
            }
        }

        // Topological sort over affected set (root first).
        var indegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var forward = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in affected)
        {
            indegree[id] = 0;
            forward[id] = [];
        }

        foreach (string id in affected)
        {
            LoadedClientMod mod = snapshot[id];
            foreach (string dep in mod.Manifest.EffectiveDepends
                .Concat(mod.Manifest.EffectiveOptionalDepends)
                .Concat(mod.Manifest.EffectiveLoadAfter)
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (affected.Contains(dep) && !string.Equals(dep, id, StringComparison.OrdinalIgnoreCase))
                {
                    indegree[id]++;
                    forward[dep].Add(id);
                }
            }
        }

        var orderedIds = new List<string>(affected.Count);
        var remaining = new HashSet<string>(affected, StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            string next = remaining
                .Where(id => indegree[id] == 0)
                .OrderBy(id => string.Equals(id, root.Manifest.Id, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(id => id, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()
                ?? remaining.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).First();

            remaining.Remove(next);
            orderedIds.Add(next);
            foreach (string dep in forward[next])
            {
                if (remaining.Contains(dep))
                {
                    indegree[dep] = Math.Max(0, indegree[dep] - 1);
                }
            }
        }

        var result = new List<ReloadDescriptor>(orderedIds.Count);
        foreach (string id in orderedIds)
        {
            LoadedClientMod existing = snapshot[id];
            string dir = existing.ModDirectory;
            string manifestPath = Path.Combine(dir, "mod.json");
            ClientModManifest manifest = File.Exists(manifestPath)
                ? ClientModManifest.LoadFromFile(manifestPath)
                : existing.Manifest;
            string? asmPath = existing.AssemblyPath ?? ResolveAssemblyPath(manifest, dir);
            result.Add(new ReloadDescriptor(id, manifest, dir, asmPath));
        }

        return result;
    }

    internal bool IsModReloading(string modId)
    {
        lock (_gate)
        {
            return _reloadingModIds.Contains(modId);
        }
    }

    /// <summary>
    /// Unloads an existing client mod cleanly (cascading any dependent mods first), reloads it from its
    /// original directory/assembly path, and reloads cascaded dependents in topological order while
    /// preserving each mod's <see cref="IModReloadState"/> bag.
    /// </summary>
    private void FinishReloadCascade(List<ReloadDescriptor>? cascade)
    {
        if (cascade is null)
        {
            return;
        }

        List<string>? toRetrigger = null;
        lock (_gate)
        {
            foreach (ReloadDescriptor desc in cascade)
            {
                _reloadingModIds.Remove(desc.ModId);
                if (_disposed)
                {
                    _reloadStates.Remove(desc.ModId);
                    _pendingReloads.Remove(desc.ModId);
                }
                else if (_pendingReloads.Remove(desc.ModId))
                {
                    toRetrigger ??= [];
                    toRetrigger.Add(desc.ModId);
                }
            }
        }

        if (toRetrigger is not null)
        {
            foreach (string pendingId in toRetrigger)
            {
                ScheduleDebouncedReload(pendingId, TimeSpan.FromMilliseconds(50));
            }
        }
    }

    public async Task<(ModUnloadResult Unload, LoadedClientMod Reloaded)> ReloadModAsync(string modId)
    {
        List<ReloadDescriptor> cascade = CollectCascadeReloadOrder(modId);
        lock (_gate)
        {
            foreach (ReloadDescriptor desc in cascade)
            {
                _reloadingModIds.Add(desc.ModId);
            }
        }

        try
        {
            // Unload dependents in reverse topological order before unloading target mod.
            ModUnloadResult? targetUnload = null;
            for (int i = cascade.Count - 1; i >= 0; i--)
            {
                ReloadDescriptor desc = cascade[i];
                ModUnloadResult res = await UnloadModCoreAsync(
                    desc.ModId, maxGcPasses: 12, preserveReloadState: true).ConfigureAwait(false);
                if (string.Equals(desc.ModId, modId, StringComparison.OrdinalIgnoreCase))
                {
                    targetUnload = res;
                }
            }

            // Reload target mod first, then dependents in topological order.
            LoadedClientMod? targetReloaded = null;
            foreach (ReloadDescriptor desc in cascade)
            {
                LoadedClientMod reloaded = LoadMod(desc.Manifest, desc.ModDirectory, desc.AssemblyPath);
                if (string.Equals(desc.ModId, modId, StringComparison.OrdinalIgnoreCase))
                {
                    targetReloaded = reloaded;
                }
            }

            return (targetUnload!, targetReloaded!);
        }
        finally
        {
            FinishReloadCascade(cascade);
        }
    }

    /// <summary>
    /// Non-blocking game-thread hot reload used by <see cref="WatchDirectoryForHotReload"/>:
    /// detaches on the game thread, runs non-blocking GC verification &amp; shadow cleanup on the thread pool
    /// (avoiding 12 blocking game-thread GC stalls), and reloads on the game thread.
    /// </summary>
    private bool IsDisposed()
    {
        lock (_gate)
        {
            return _disposed;
        }
    }

    private async Task ReloadModOffThreadGcAsync(string modId, CancellationToken ct)
    {
        List<ReloadDescriptor>? cascade = null;
        List<(string ModId, WeakReference? AlcRef, string? ShadowDir)> detached = [];

        try
        {
            await _runtime.Scheduler.RunOnGameThreadAsync(() =>
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    if (_reloadingModIds.Contains(modId))
                    {
                        _pendingReloads.Add(modId);
                        return;
                    }
                }

                if (GetMod(modId) is null)
                {
                    return;
                }

                cascade = CollectCascadeReloadOrder(modId);
                lock (_gate)
                {
                    foreach (ReloadDescriptor desc in cascade)
                    {
                        _reloadingModIds.Add(desc.ModId);
                    }
                }

                for (int i = cascade.Count - 1; i >= 0; i--)
                {
                    string id = cascade[i].ModId;
                    (bool found, WeakReference? alcRef, string? shadowDir) =
                        DetachAndInitiateUnload(id, preserveReloadState: true);
                    if (found)
                    {
                        detached.Add((id, alcRef, shadowDir));
                    }
                }
            }, ct).ConfigureAwait(false);

            if (cascade is null || detached.Count == 0)
            {
                return;
            }

            // Perform lightweight GC passes OFF the game thread so frames never stall.
            // Once detached, never cancel on `ct` or the mod would be dropped permanently.
            var unloadResults = new List<ModUnloadResult>(detached.Count);
            foreach ((string id, WeakReference? alcRef, string? shadowDir) in detached)
            {
                int passes = 0;
                bool clean = alcRef is null;
                while (alcRef is not null && alcRef.IsAlive && passes < 4 && !IsDisposed())
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                    await Task.Delay(10, CancellationToken.None).ConfigureAwait(false);
                    passes++;
                }

                if (alcRef is not null)
                {
                    clean = !alcRef.IsAlive;
                }

                if (shadowDir is not null)
                {
                    try
                    {
                        if (Directory.Exists(shadowDir))
                        {
                            Directory.Delete(shadowDir, recursive: true);
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                unloadResults.Add(new ModUnloadResult(id, WasLoaded: true, UnloadedCleanly: clean, GcPasses: passes));
            }

            if (IsDisposed())
            {
                return;
            }

            await _runtime.Scheduler.RunOnGameThreadAsync(() =>
            {
                if (IsDisposed())
                {
                    lock (_gate)
                    {
                        foreach ((string id, _, _) in detached)
                        {
                            _reloadStates.Remove(id);
                        }
                    }

                    return;
                }

                foreach (ModUnloadResult res in unloadResults)
                {
                    ModUnloaded?.Invoke(res);
                }

                foreach (ReloadDescriptor desc in cascade)
                {
                    try
                    {
                        LoadMod(desc.Manifest, desc.ModDirectory, desc.AssemblyPath);
                    }
                    catch (Exception ex)
                    {
                        _runtime.Log("ERROR", desc.ModId, $"Cascaded hot reload failed: {ex.Message}");
                    }
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            FinishReloadCascade(cascade);
        }
    }

    /// <summary>
    /// Starts watching <paramref name="modsRootDirectory"/> for DLL, <c>mod.json</c>, and overlay asset
    /// (<c>.ui</c>, <c>.dds</c>, <c>.ot</c>, <c>.ao</c>, <c>.txt</c>, etc.) changes and automatically
    /// triggers debounced hot reloads (full reload for DLL/manifest; fast in-place asset invalidation &amp; UI reload for assets).
    /// </summary>
    public IDisposable WatchDirectoryForHotReload(string modsRootDirectory, TimeSpan? debounce = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modsRootDirectory);
        TimeSpan delay = debounce ?? TimeSpan.FromMilliseconds(250);
        string fullRoot = Path.GetFullPath(modsRootDirectory);
        Directory.CreateDirectory(fullRoot);
        var watcher = new FileSystemWatcher(fullRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };

        void OnChange(object sender, FileSystemEventArgs e)
        {
            string? modId = FindOwningModId(e.FullPath);
            if (modId is null)
            {
                return;
            }

            string ext = Path.GetExtension(e.FullPath);
            string fileName = Path.GetFileName(e.FullPath);

            if (string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "mod.json", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleDebouncedReload(modId, delay);
                return;
            }

            if (HotReloadAssetExtensions.Contains(ext) &&
                !string.Equals(fileName, "user-settings.json", StringComparison.OrdinalIgnoreCase))
            {
                if (TryResolveVirtualAssetPath(modId, e.FullPath, out string? virtualPath) && virtualPath is not null)
                {
                    ScheduleDebouncedAssetReload(modId, virtualPath, delay);
                }
            }
        }

        watcher.Changed += OnChange;
        watcher.Created += OnChange;
        watcher.Renamed += (s, e) => OnChange(s, e);

        lock (_gate)
        {
            _watchers.Add(watcher);
        }

        return new ActionDisposable(() =>
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
            lock (_gate)
            {
                _watchers.Remove(watcher);
            }
        });
    }

    internal void TickAllMods(float deltaSeconds)
    {
        LoadedClientMod[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _mods.Values];
        }

        foreach (LoadedClientMod mod in snapshot)
        {
            if (mod.IsDisabled)
            {
                continue;
            }

            Action<float>[] callbacks;
            lock (_gate)
            {
                if (mod.FrameCallbacks.Count == 0)
                {
                    continue; // most mods have no frame callback; don't allocate for them every frame
                }

                callbacks = [.. mod.FrameCallbacks];
            }

            long startTs = Stopwatch.GetTimestamp();
            foreach (Action<float> cb in callbacks)
            {
                if (mod.IsDisabled)
                {
                    break;
                }

                ExecuteFaultIsolated(mod.Manifest.Id, () => cb(deltaSeconds));
            }

            mod.Profiler.RecordFrame(Stopwatch.GetTimestamp() - startTs);
        }
    }

    internal void LogWarn(string source, string message) => _runtime.Log("WARN", source, message);

    /// <summary>
    /// Runs a mod callback inside the host's exception wall. Repeated failures automatically disable the faulty mod
    /// without crashing the host or interrupting healthy mods.
    /// </summary>
    public bool ExecuteFaultIsolated(string modId, Action callback)
    {
        LoadedClientMod? mod;
        bool isLoading;
        lock (_gate)
        {
            _mods.TryGetValue(modId, out mod);
            isLoading = _loadingModIds.Contains(modId);
        }

        if ((mod is not null && (mod.IsUnloading || mod.IsDisabled)) || (mod is null && !isLoading))
        {
            return false;
        }

        try
        {
            callback();
            return true;
        }
        catch (Exception ex)
        {
            RecordExternalFault(modId, ex);
            return false;
        }
    }

    // A layout can initialize while the mod is still loading. The callback can also
    // unload and replace that mod before throwing. Charge only the originating load.
    internal bool ExecuteControlCallback<T>(
        LoadedClientMod owner, T state, Action<T> callback, bool destroying = false)
    {
        if (owner.IsDisabled || (owner.IsUnloading && !destroying)) return false;
        try
        {
            callback(state);
            return true;
        }
        catch (Exception ex)
        {
            RecordFault(owner.Manifest.Id, owner, ex);
            return false;
        }
    }

    internal void ExecuteWidgetCallback(LoadedClientMod owner, Action callback)
    {
        var threads = owner.WidgetCallbackThreads;
        lock (threads)
        {
            if (GetMod(owner.Manifest.Id) != owner || owner.IsUnloading || owner.IsDisabled) return;
            threads.Add(Environment.CurrentManagedThreadId);
        }

        try { callback(); }
        catch (Exception ex) { RecordFault(owner.Manifest.Id, owner, ex); }
        finally
        {
            lock (threads)
            {
                threads.Remove(Environment.CurrentManagedThreadId);
                Monitor.PulseAll(threads);
            }
        }
    }

    internal void RecordExternalFault(string modId, Exception ex) => RecordFault(modId, GetMod(modId), ex);

    private void RecordFault(string modId, LoadedClientMod? mod, Exception ex)
    {
        bool disabledNow = false;
        if (mod is not null)
        {
            lock (_gate)
            {
                mod.FaultCount++;
                mod.LastFault = ex;
                if (mod.FaultCount >= _maxFaultsBeforeDisable && !mod.IsDisabled)
                {
                    // The reason first: IsDisabled is read without the lock.
                    mod.DisabledReason = $"Disabled after {mod.FaultCount} unhandled exception(s): {ex.GetType().Name}: {ex.Message}";
                    mod.IsDisabled = true;
                    disabledNow = true;
                }

                if (disabledNow)
                {
                    mod.FrameCallbacks.Clear();
                }
            }

            if (disabledNow)
            {
                DisposeTracked(mod);
            }
        }

        _runtime.Log("ERROR", modId, $"Fault wall caught {ex.GetType().Name}: {ex.Message}{(disabledNow ? " [MOD DISABLED]" : string.Empty)}");
        ModFaulted?.Invoke(modId, ex, disabledNow);
    }

    internal static void TrackModDisposable(LoadedClientMod mod, IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        bool disposeImmediately = false;
        lock (mod.SyncRoot)
        {
            if (mod.IsUnloading || mod.IsDisabled || mod.ResourcesDisposed)
            {
                disposeImmediately = true;
            }
            else
            {
                mod.TrackedDisposables.Add(resource);
            }
        }

        if (disposeImmediately)
        {
            try { resource.Dispose(); }
            catch { }
        }
    }

    internal void RegisterFrameCallback(LoadedClientMod mod, Action<float> callback)
    {
        lock (_gate)
        {
            mod.FrameCallbacks.Add(callback);
        }
    }

    internal void UnregisterFrameCallback(LoadedClientMod mod, Action<float> callback)
    {
        lock (_gate)
        {
            mod.FrameCallbacks.Remove(callback);
        }
    }

    internal string? FindOwningModId(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        string? bestMatch = null;
        int bestLength = -1;
        lock (_gate)
        {
            foreach (LoadedClientMod mod in _mods.Values)
            {
                string trimmedDir = mod.ModDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, trimmedDir, StringComparison.OrdinalIgnoreCase) ||
                    (full.Length > trimmedDir.Length &&
                     full.StartsWith(trimmedDir, StringComparison.OrdinalIgnoreCase) &&
                     (full[trimmedDir.Length] == Path.DirectorySeparatorChar ||
                      full[trimmedDir.Length] == Path.AltDirectorySeparatorChar)))
                {
                    if (trimmedDir.Length > bestLength)
                    {
                        bestLength = trimmedDir.Length;
                        bestMatch = mod.Manifest.Id;
                    }
                }
            }
        }

        return bestMatch;
    }

    private bool TryResolveVirtualAssetPath(string modId, string fullPath, out string? virtualPath)
    {
        virtualPath = null;
        LoadedClientMod? mod = GetMod(modId);
        if (mod is null)
        {
            return false;
        }

        string? payloadDir = mod.PayloadDirectory;
        if (string.IsNullOrWhiteSpace(payloadDir))
        {
            string candidate = Path.Combine(mod.ModDirectory, "files");
            if (Directory.Exists(candidate))
            {
                payloadDir = Path.GetFullPath(candidate);
            }
        }

        if (string.IsNullOrWhiteSpace(payloadDir))
        {
            return false;
        }

        string trimmedPayload = payloadDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(fullPath);
        if (full.Length <= trimmedPayload.Length ||
            !full.StartsWith(trimmedPayload, StringComparison.OrdinalIgnoreCase) ||
            (full[trimmedPayload.Length] != Path.DirectorySeparatorChar && full[trimmedPayload.Length] != Path.AltDirectorySeparatorChar))
        {
            return false;
        }

        string rel = Path.GetRelativePath(trimmedPayload, full).Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(rel))
        {
            return false;
        }

        virtualPath = rel;
        return true;
    }

    private void ScheduleDebouncedAssetReload(string modId, string virtualPath, TimeSpan delay)
    {
        string key = $"{modId}|{virtualPath}";
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_assetReloadDebounces.TryGetValue(key, out CancellationTokenSource? prev))
            {
                try { prev.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            cts = new CancellationTokenSource();
            token = cts.Token;
            _assetReloadDebounces[key] = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_disposed || !_mods.ContainsKey(modId))
                    {
                        return;
                    }
                }

                await _runtime.Scheduler.RunOnGameThreadAsync(() =>
                {
                    lock (_gate)
                    {
                        if (_disposed || !_mods.ContainsKey(modId))
                        {
                            return;
                        }
                    }

                    HotReloadAssetOnGameThread(modId, virtualPath);
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _runtime.Log("ERROR", modId, $"Asset hot reload failed for '{virtualPath}': {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    if (_assetReloadDebounces.TryGetValue(key, out CancellationTokenSource? cur) &&
                        ReferenceEquals(cur, cts))
                    {
                        _assetReloadDebounces.Remove(key);
                    }
                }

                cts.Dispose();
            }
        });
    }

    internal void HotReloadAssetOnGameThread(string modId, string virtualPath)
    {
        if (IsDisposed())
        {
            return;
        }

        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        _runtime.FileOverlayService.Invalidate(normalized);

        if (normalized.EndsWith(".ui", StringComparison.OrdinalIgnoreCase))
        {
            foreach (IUiWindow win in _runtime.Ui.OpenWindows.ToArray())
            {
                if (string.Equals(ClientTextEncoding.NormalizeVirtualPath(win.SourcePath), normalized, StringComparison.OrdinalIgnoreCase))
                {
                    _runtime.Ui.ReloadWindow(win.Id);
                }
            }
        }

        _runtime.Log("INFO", modId, $"Hot-reloaded asset '{normalized}'.");
        AssetHotReloaded?.Invoke(modId, normalized);
    }

    private void ScheduleDebouncedReload(string modId, TimeSpan delay)
    {
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_reloadDebounces.TryGetValue(modId, out CancellationTokenSource? prev))
            {
                try { prev.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            cts = new CancellationTokenSource();
            token = cts.Token;
            _reloadDebounces[modId] = cts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                await ReloadModOffThreadGcAsync(modId, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _runtime.Log("ERROR", modId, $"Hot reload failed: {ex.Message}");
            }
            finally
            {
                lock (_gate)
                {
                    if (_reloadDebounces.TryGetValue(modId, out CancellationTokenSource? cur) &&
                        ReferenceEquals(cur, cts))
                    {
                        _reloadDebounces.Remove(modId);
                    }
                }

                cts.Dispose();
            }
        });
    }

    private void RegisterDeclaredLoadingScreens(LoadedClientMod mod)
    {
        if (mod.Manifest.LoadingScreens is { } config)
        {
            TrackModDisposable(mod, _runtime.LoadingScreens.RegisterDeclarative(config, mod.Manifest.Id));
        }
    }

    private void RegisterDeclaredActions(LoadedClientMod mod)
    {
        mod.Actions = new ScopedActions(_runtime.Bridge, this, mod);
        TrackModDisposable(mod, mod.Actions);
        var aliases = new List<ActionAliasDeclaration>(mod.Manifest.ActionAliases);
        if (mod.Manifest.EffectiveDatPatches.Count > 0 && Directory.Exists(mod.ModDirectory))
        {
            string modRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mod.ModDirectory)) + Path.DirectorySeparatorChar;
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var bases = new List<string>();
            if (!string.IsNullOrWhiteSpace(mod.PayloadDirectory)) bases.Add(mod.PayloadDirectory);
            bases.Add(Path.Combine(mod.ModDirectory, "files"));
            bases.Add(mod.ModDirectory);
            bases.Add(Path.Combine(mod.ModDirectory, "client"));
            foreach (string path in mod.Manifest.EffectiveDatPatches)
            {
                string relative = TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(path)
                    .Replace('/', Path.DirectorySeparatorChar);
                string relativeLower = relative.ToLowerInvariant();
                string? full = null;
                foreach (string baseDir in bases.Distinct(StringComparer.Ordinal))
                {
                    foreach (string rel in new[] { relative, relativeLower })
                    {
                        string candidate = Path.GetFullPath(Path.Combine(baseDir, rel));
                        if (candidate.StartsWith(modRoot, pathComparison) && File.Exists(candidate) &&
                            (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) == 0)
                        {
                            full = candidate;
                            break;
                        }
                    }
                    if (full is not null) break;
                }
                if (full is null)
                {
                    _runtime.Log("WARN", mod.Manifest.Id, $"Declared datPatch '{path}' was not found while loading action aliases.");
                    continue;
                }
                var patch = DatPatchDocument.LoadFromFile(full);
                if (!patch.ModId.Equals(mod.Manifest.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unexpected modId in '{path}'.");
                aliases.AddRange(patch.ActionAliases);
            }
        }
        foreach (var alias in aliases.Distinct())
            mod.Actions.RegisterAlias(alias.NewActionId, alias.BaseActionId, alias.Mode);
    }

    private static void DisposeTracked(LoadedClientMod mod)
    {
        IDisposable[] snapshot;
        lock (mod.SyncRoot)
        {
            mod.ResourcesDisposed = true;
            snapshot = mod.TrackedDisposables.DrainReverse();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i].Dispose(); }
            catch { }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        FileSystemWatcher[] watchers;
        CancellationTokenSource[] reloadCts;
        CancellationTokenSource[] assetReloadCts;
        string[] ids;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _pendingReloads.Clear();
            watchers = [.. _watchers];
            _watchers.Clear();
            reloadCts = [.. _reloadDebounces.Values];
            _reloadDebounces.Clear();
            assetReloadCts = [.. _assetReloadDebounces.Values];
            _assetReloadDebounces.Clear();
            ids = [.. _mods.Keys];
        }

        foreach (FileSystemWatcher w in watchers)
        {
            w.EnableRaisingEvents = false;
            w.Dispose();
        }

        // Cancel only; each Task.Run finally block is the sole disposer of its CTS.
        foreach (CancellationTokenSource cts in reloadCts)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        foreach (CancellationTokenSource cts in assetReloadCts)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        foreach (string id in ids)
        {
            UnloadModAsync(id, maxGcPasses: 2).GetAwaiter().GetResult();
        }

        try
        {
            if (Directory.Exists(_shadowRoot))
            {
                Directory.Delete(_shadowRoot, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class ScopedClientContext : IClientContext
{
    private readonly ClientHostRuntime _runtime;
    private readonly LoadedClientMod _mod;
    private readonly IRawMemory _scopedRaw;

    public ScopedClientContext(ClientHostRuntime runtime, ClientModLoader loader, LoadedClientMod mod)
    {
        _runtime = runtime;
        _mod = mod;
        Logger = new ModLogger(mod.Manifest.Id, runtime.Log);
        Scheduler = new TrackedModScheduler(runtime.Scheduler, loader, mod.Manifest.Id, TrackDisposable);
        Services = new TrackedServiceRegistry(runtime.Services, loader, mod.Manifest.Id, TrackDisposable);
        Events = new TrackedModEventBus(runtime.Events, loader, mod.Manifest.Id, TrackDisposable);
        INetChannel innerNet = runtime.Router.CreateChannel(mod.Manifest.Id, (id, action) => loader.ExecuteFaultIsolated(id, action));
        var trackedNet = new TrackedNetChannel(innerNet, loader, mod.Manifest.Id, TrackDisposable);
        TrackDisposable(trackedNet);
        Net = trackedNet;
        Game = new ScopedGameServices(runtime, loader, mod, Services, Events, TrackDisposable);
        var scopedRaw = new ScopedRawMemory(runtime.RawMemory.ForMod(), TrackDisposable);
        TrackDisposable(scopedRaw);
        _scopedRaw = scopedRaw;
    }

    public ClientModManifest Manifest => _mod.Manifest;
    public string ModDirectory => _mod.ModDirectory;
    public string ModDataDirectory => _mod.ModDataDirectory;
    public string SdkVersion => Sdk.SdkVersion.Current;
    public IModLogger Logger { get; }
    public IModScheduler Scheduler { get; }
    public IAddressLibrary Addresses => _runtime.Addresses;
    public IGameServices Game { get; }
    public INetChannel Net { get; }
    public IModSettingsService Settings => _mod.SettingsService;
    public IServiceRegistry Services { get; }
    public IModEventBus Events { get; }
    public IModRegistryService Mods => _runtime.Mods;
    public IAtlasExtensionService AtlasExtensions => Game.AtlasExtensions;
    public IModReloadState ReloadState => _mod.ReloadState;

    public IRawMemory Raw
    {
        get
        {
            if (!_mod.Manifest.RawAccess)
            {
                throw new RawAccessDeniedException(_mod.Manifest.Id);
            }

            return _scopedRaw;
        }
    }

    public void TrackDisposable(IDisposable resource) =>
        ClientModLoader.TrackModDisposable(_mod, resource);
}

internal sealed class TrackedModScheduler(IModScheduler inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IModScheduler
{
    public bool IsOnGameThread => inner.IsOnGameThread;

    public void RunOnGameThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        inner.RunOnGameThread(() => loader.ExecuteFaultIsolated(modId, action));
    }

    public Task RunOnGameThreadAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return inner.RunOnGameThreadAsync(() => loader.ExecuteFaultIsolated(modId, action), cancellationToken);
    }

    public Task<T> RunOnGameThreadAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        return inner.RunOnGameThreadAsync(func, cancellationToken);
    }

    public IDisposable RunAfter(TimeSpan delay, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        IDisposable handle = inner.RunAfter(delay, () => loader.ExecuteFaultIsolated(modId, action));
        track(handle);
        return handle;
    }

    public IDisposable RunEvery(TimeSpan interval, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        IDisposable handle = inner.RunEvery(interval, () => loader.ExecuteFaultIsolated(modId, action));
        track(handle);
        return handle;
    }

    public void NextFrame(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        inner.NextFrame(() => loader.ExecuteFaultIsolated(modId, action));
    }
}

internal sealed class TrackedServiceRegistry(ServiceRegistry inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IServiceRegistry
{
    public IDisposable Register<TService>(TService instance, string? name = null) where TService : class
    {
        IDisposable handle = inner.RegisterForMod(modId, instance, name);
        track(handle);
        return handle;
    }

    public bool TryGet<TService>([NotNullWhen(true)] out TService? service, string? name = null) where TService : class =>
        inner.TryGet(out service, name);

    public TService GetRequired<TService>(string? name = null) where TService : class =>
        inner.GetRequired<TService>(name);

    public IDisposable RegisterJsonContract(string contractName, Func<string, string?> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        IDisposable handle = inner.RegisterJsonContractForMod(modId, contractName, reqJson =>
        {
            string? result = null;
            loader.ExecuteFaultIsolated(modId, () => result = handler(reqJson));
            return result;
        });
        track(handle);
        return handle;
    }

    public bool TryInvokeContract<TRequest, TResponse>(string contractName, TRequest request, [MaybeNullWhen(false)] out TResponse response) =>
        inner.TryInvokeContract(contractName, request, out response);

    public IReadOnlyList<ServiceRegistrationInfo> GetRegisteredServices() => inner.GetRegisteredServices();
}

internal sealed class TrackedModEventBus(ModEventBus inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IModEventBus
{
    public void Publish<T>(T payload, string? topic = null) => inner.Publish(payload, topic);

    public IDisposable Subscribe<T>(Action<T> handler, string? topic = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        IDisposable sub = inner.Subscribe<T>(payload => loader.ExecuteFaultIsolated(modId, () => handler(payload)), topic);
        track(sub);
        return sub;
    }

    public void PublishJson(string topic, string payloadJson) => inner.PublishJson(topic, payloadJson);

    public IDisposable SubscribeJson(string topic, Action<string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        IDisposable sub = inner.SubscribeJson(topic, json => loader.ExecuteFaultIsolated(modId, () => handler(json)));
        track(sub);
        return sub;
    }
}

internal sealed class TrackedNetChannel(INetChannel inner, ClientModLoader loader, string modId, Action<IDisposable> track) : INetChannel, IDisposable
{
    private readonly List<(Action<ServerHandshake> Orig, Action<ServerHandshake> Wrapped)> _handshakeSubs = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public string ChannelId => inner.ChannelId;
    public NetTransportInfo Transport => inner.Transport;
    public bool IsHandshakeComplete => inner.IsHandshakeComplete;

    public event Action<ServerHandshake>? HandshakeCompleted
    {
        add
        {
            if (value is null) return;
            Action<ServerHandshake> wrapped = hs => loader.ExecuteFaultIsolated(modId, () => value(hs));
            lock (_gate)
            {
                if (_disposed) return;
                _handshakeSubs.Add((value, wrapped));
            }

            inner.HandshakeCompleted += wrapped;
        }
        remove
        {
            if (value is null) return;
            Action<ServerHandshake>? wrapped = null;
            lock (_gate)
            {
                for (int i = _handshakeSubs.Count - 1; i >= 0; i--)
                {
                    if (_handshakeSubs[i].Orig.Equals(value))
                    {
                        wrapped = _handshakeSubs[i].Wrapped;
                        _handshakeSubs.RemoveAt(i);
                        break;
                    }
                }
            }

            if (wrapped is not null)
            {
                inner.HandshakeCompleted -= wrapped;
            }
        }
    }

    public void Send<T>(T message, string? messageType = null) => inner.Send(message, messageType);
    public void SendRaw(ushort opcode, ReadOnlySpan<byte> payload) => inner.SendRaw(opcode, payload);

    public IDisposable On<T>(Action<T> handler, string? messageType = null)
    {
        IDisposable sub = inner.On(handler, messageType);
        track(sub);
        return sub;
    }

    public IDisposable OnGameThread<T>(Action<T> handler, string? messageType = null)
    {
        IDisposable sub = inner.OnGameThread(handler, messageType);
        track(sub);
        return sub;
    }

    public Task<TResp> RequestAsync<TReq, TResp>(
        TReq request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        inner.RequestAsync<TReq, TResp>(request, timeout, cancellationToken);

    public IDisposable OnRequest<TReq, TResp>(
        Func<TReq, TResp> handler,
        string? requestMessageType = null)
    {
        IDisposable sub = inner.OnRequest(handler, requestMessageType);
        track(sub);
        return sub;
    }

    public IDisposable OnRequestAsync<TReq, TResp>(
        Func<TReq, Task<TResp>> handler,
        string? requestMessageType = null)
    {
        IDisposable sub = inner.OnRequestAsync(handler, requestMessageType);
        track(sub);
        return sub;
    }

    public IDisposable OnRaw(ushort opcode, Action<ReadOnlyMemory<byte>> handler)
    {
        IDisposable sub = inner.OnRaw(opcode, handler);
        track(sub);
        return sub;
    }

    public void Dispose()
    {
        (Action<ServerHandshake> Orig, Action<ServerHandshake> Wrapped)[] snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            snapshot = [.. _handshakeSubs];
            _handshakeSubs.Clear();
        }

        foreach (var (_, wrapped) in snapshot)
        {
            inner.HandshakeCompleted -= wrapped;
        }

        (inner as IDisposable)?.Dispose();
    }
}

internal sealed class ScopedRawMemory : IRawMemory, IDisposable
{
    private readonly IRawMemory _inner;
    private readonly Action<IDisposable> _track;
    private readonly Dictionary<nint, nuint> _ownedAllocs = [];
    private bool _disposed;

    public ScopedRawMemory(IRawMemory inner, Action<IDisposable> track)
    {
        _inner = inner;
        _track = track;
    }

    public void Dispose() => FreeRemainingAllocs();

    public nint GetAddress(string symbolName) => _inner.GetAddress(symbolName);
    public T Read<T>(nint address) where T : unmanaged => _inner.Read<T>(address);
    public bool TryRead<T>(nint address, out T value) where T : unmanaged => _inner.TryRead(address, out value);
    public void Write<T>(nint address, T value) where T : unmanaged => _inner.Write(address, value);
    public byte[] ReadBytes(nint address, int count) => _inner.ReadBytes(address, count);
    public void WriteBytes(nint address, ReadOnlySpan<byte> data) => _inner.WriteBytes(address, data);
    public nint Call(string symbolName, params nint[] args) => _inner.Call(symbolName, args);
    public NativeCallResult CallEx(string symbolName, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false) =>
        _inner.CallEx(symbolName, args, returnIsFloat);
    public NativeCallResult CallEx(nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false) =>
        _inner.CallEx(targetAddress, args, returnIsFloat);

    public nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = 0x0500)
    {
        if (alignment == 0 || (alignment & (alignment - 1)) != 0 || alignment > 4096)
        {
            throw new ArgumentOutOfRangeException(
                nameof(alignment), alignment, "Alignment must be a power of two in [1, 4096].");
        }

        lock (_ownedAllocs)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        nint ptr = _inner.GameAlloc(size, alignment, tag);
        if (ptr != nint.Zero)
        {
            bool disposedAfterAlloc = false;
            lock (_ownedAllocs)
            {
                if (_disposed)
                {
                    disposedAfterAlloc = true;
                }
                else
                {
                    _ownedAllocs[ptr] = alignment;
                }
            }

            if (disposedAfterAlloc)
            {
                try { _inner.GameFree(ptr, alignment); }
                catch { }
                throw new ObjectDisposedException(nameof(ScopedRawMemory));
            }
        }

        return ptr;
    }

    public void GameFree(nint ptr, nuint alignment = 16)
    {
        if (ptr == nint.Zero)
        {
            return;
        }

        if (alignment == 0 || (alignment & (alignment - 1)) != 0 || alignment > 4096)
        {
            throw new ArgumentOutOfRangeException(
                nameof(alignment), alignment, "Alignment must be a power of two in [1, 4096].");
        }

        bool owned;
        nuint recordedAlignment;
        lock (_ownedAllocs)
        {
            owned = _ownedAllocs.Remove(ptr, out recordedAlignment);
        }

        if (!owned)
        {
            throw new InvalidOperationException(
                $"Attempted to free memory address 0x{ptr:X} not allocated by this mod scope.");
        }

        _inner.GameFree(ptr, recordedAlignment);
    }

    private void FreeRemainingAllocs()
    {
        KeyValuePair<nint, nuint>[] remaining;
        lock (_ownedAllocs)
        {
            _disposed = true;
            remaining = [.. _ownedAllocs];
            _ownedAllocs.Clear();
        }

        foreach (KeyValuePair<nint, nuint> kv in remaining)
        {
            try { _inner.GameFree(kv.Key, kv.Value); }
            catch { }
        }
    }

    private readonly HashSet<HookOriginal> _trackedSlots = new(ReferenceEqualityComparer.Instance);

    // Each slot is tracked once (re-installs must not grow the unload list), before its first hook so the LIFO unload
    // removes hooks first; disposing only retires the slot (its memory is never freed), so the order is not load-bearing.
    private void TrackSlot(HookOriginal original)
    {
        lock (_trackedSlots)
        {
            if (!_trackedSlots.Add(original))
            {
                return;
            }
        }

        _track(original);
    }

    public IDisposable InstallHookAt(nint address, string? expectedBytesHex, nint detourTarget, out nint originalTrampoline)
    {
        IDisposable sub = _inner.InstallHookAt(address, expectedBytesHex, detourTarget, out originalTrampoline);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHookAt(nint address, string? expectedBytesHex, nint detourTarget, HookOriginal original)
    {
        ArgumentNullException.ThrowIfNull(original);
        TrackSlot(original);
        IDisposable sub = _inner.InstallHookAt(address, expectedBytesHex, detourTarget, original);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHook(nint address, string expectedBytesHex, nint detourTarget, out nint originalTrampoline)
    {
        IDisposable sub = _inner.InstallHook(address, expectedBytesHex, detourTarget, out originalTrampoline);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHook(nint address, string expectedBytesHex, nint detourTarget, HookOriginal original)
    {
        ArgumentNullException.ThrowIfNull(original);
        TrackSlot(original);
        IDisposable sub = _inner.InstallHook(address, expectedBytesHex, detourTarget, original);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHook(string symbolName, nint detourTarget, out nint originalTrampoline, HookType hookType = HookType.InlineDetour)
    {
        IDisposable sub = _inner.InstallHook(symbolName, detourTarget, out originalTrampoline, hookType);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHook(string symbolName, nint detourTarget, out nint originalTrampoline, HookType hookType, uint vtableSlotIndex)
    {
        IDisposable sub = _inner.InstallHook(
            symbolName, detourTarget, out originalTrampoline, hookType, vtableSlotIndex);
        _track(sub);
        return sub;
    }

    public IDisposable InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot)
    {
        IDisposable sub = _inner.InstallVtableHook(vtableAddress, slotIndex, detourTarget, out originalSlot);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHook(string symbolName, nint detourTarget, HookOriginal original, HookType hookType = HookType.InlineDetour) =>
        InstallHook(symbolName, detourTarget, original, hookType, vtableSlotIndex: 0);

    public IDisposable InstallHook(string symbolName, nint detourTarget, HookOriginal original, HookType hookType, uint vtableSlotIndex)
    {
        ArgumentNullException.ThrowIfNull(original);
        TrackSlot(original);
        IDisposable sub = _inner.InstallHook(symbolName, detourTarget, original, hookType, vtableSlotIndex);
        _track(sub);
        return sub;
    }

    public IDisposable InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, HookOriginal original)
    {
        ArgumentNullException.ThrowIfNull(original);
        TrackSlot(original);
        IDisposable sub = _inner.InstallVtableHook(vtableAddress, slotIndex, detourTarget, original);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHookChain(string symbolName, HookPhase phase, Action<HookContext> callback, int priority = 0)
    {
        IDisposable sub = _inner.InstallHookChain(symbolName, phase, callback, priority);
        _track(sub);
        return sub;
    }

    public IDisposable InstallHookChain(nint address, string? expectedBytesHex, HookPhase phase, Action<HookContext> callback, int priority = 0)
    {
        IDisposable sub = _inner.InstallHookChain(address, expectedBytesHex, phase, callback, priority);
        _track(sub);
        return sub;
    }

    public IDisposable InstallVtableHookChain(nint vtableAddress, uint slotIndex, HookPhase phase, Action<HookContext> callback, int priority = 0)
    {
        IDisposable sub = _inner.InstallVtableHookChain(vtableAddress, slotIndex, phase, callback, priority);
        _track(sub);
        return sub;
    }

    public IReadOnlyList<nint> FindPattern(string pattern, int maxResults = 16) =>
        _inner.FindPattern(pattern, maxResults);
    public nint DeclareSymbol(string name, ulong rva, string expectedBytesHex) =>
        _inner.DeclareSymbol(name, rva, expectedBytesHex);
    public nint DeclareSymbolByPattern(string name, string pattern, int offset = 0) =>
        _inner.DeclareSymbolByPattern(name, pattern, offset);
}

internal sealed class ScopedGameServices : IGameServices
{
    private readonly ClientHostRuntime _runtime;
    private readonly ClientModLoader _loader;
    private readonly LoadedClientMod _mod;

    public ScopedGameServices(
        ClientHostRuntime runtime,
        ClientModLoader loader,
        LoadedClientMod mod,
        IServiceRegistry services,
        IModEventBus events,
        Action<IDisposable> track)
    {
        _runtime = runtime;
        _loader = loader;
        _mod = mod;
        Services = services;
        Events = events;
        var controls = new TrackedUiControlRegistry(runtime.UiControls, loader, mod, track);
        track(controls);
        UiControls = controls;
        var ui = new TrackedUiService(runtime.Ui, UiControls, mod.Manifest.Id, track);
        track(ui);
        Ui = ui;
        Chat = new TrackedChatService(runtime.Chat, loader, mod.Manifest.Id, track);
        Actions = mod.Actions;
        ActionPresentation = mod.Actions;
        Files = new TrackedFileOverlayService(runtime.FileOverlayService, mod.Manifest.Id, track, runtime.Log);
        Scripts = new TrackedScriptService(runtime.Scripts, loader, mod.Manifest.Id, track);
        var audio = new TrackedAudioService(runtime.Audio);
        track(audio);
        Audio = audio;
        var stats = new TrackedStatsService(runtime.Stats, loader, mod.Manifest.Id, track);
        track(stats);
        Stats = stats;
        var world = new TrackedWorldService(
            runtime.World, runtime.Lifecycle, loader, mod.Manifest.Id);
        track(world);
        World = world;
        var buffs = new TrackedBuffsService(runtime.Buffs, loader, mod.Manifest.Id);
        track(buffs);
        Buffs = buffs;
        var player = new TrackedPlayerService(runtime.Player, loader, mod);
        track(player);
        Player = player;
        PacketObserver = new TrackedPacketObserverService(runtime.PacketObserver, loader, mod.Manifest.Id, track);
        AtlasWidgets = new TrackedAtlasWidgetService(runtime.AtlasWidgets, loader, mod, track);
        var atlasAscendancy = new TrackedAtlasAscendancyService(runtime.AtlasAscendancy, loader, mod, track);
        track(atlasAscendancy);
        AtlasAscendancy = atlasAscendancy;
        var atlasExtensions = new TrackedAtlasExtensionService(runtime.AtlasExtensions, mod);
        track(atlasExtensions);
        AtlasExtensions = atlasExtensions;
        LeagueCategory = new TrackedLeagueCategoryService(runtime.LeagueCategory, mod);
        CrucibleForge = new TrackedCrucibleForgeService(runtime.CrucibleForge, loader, mod);
        var loadingScreens = new TrackedLoadingScreenService(runtime.LoadingScreens, loader, mod, track);
        track(loadingScreens);
        LoadingScreens = loadingScreens;
        var lifecycle = new TrackedGameLifecycle(runtime.Lifecycle, loader, mod.Manifest.Id);
        track(lifecycle);
        Lifecycle = lifecycle;
        var screens = new TrackedScreensService(runtime.Screens, loader, mod.Manifest.Id, track);
        track(screens);
        Screens = screens;
        Input = new TrackedInputService(runtime.Input, loader, mod, track);
        var hover = new TrackedHoverService(runtime.Hover, loader, mod.Manifest.Id);
        track(hover);
        Hover = hover;
        var toasts = new TrackedToastService(runtime.Toasts, mod.Manifest.Id);
        track(toasts);
        Toasts = toasts;
        var preGame = new TrackedPreGameService(runtime.PreGame, loader, mod.Manifest.Id);
        track(preGame);
        PreGame = preGame;
        var itemFilter = new TrackedItemFilterService(runtime.ItemFilter, loader, mod.Manifest.Id);
        track(itemFilter);
        ItemFilter = itemFilter;
        var camera = new TrackedCameraService(runtime.Camera, mod.Manifest.Id);
        track(camera);
        Camera = camera;
        var tooltips = new TrackedTooltipService(runtime.Tooltips, loader, mod.Manifest.Id, track);
        track(tooltips);
        Tooltips = tooltips;
        StashAffinity = new TrackedStashAffinityService(runtime.StashAffinity, loader, mod.Manifest.Id, track);
        var stackExtension = new TrackedStackExtensionService(runtime.StackExtension, mod.Manifest.Id);
        track(stackExtension);
        StackExtension = stackExtension;
        GealBuiltins = new TrackedGealBuiltinRegistry(runtime.GealBuiltins, loader, mod.Manifest.Id, track);
        Rulesets = new TrackedRulesetRegistry(runtime.Rulesets, loader, mod.Manifest.Id, track);
        Opcodes = new TrackedOpcodeRegistry(runtime.Opcodes, loader, mod.Manifest.Id, track);
        Content = new TrackedContentRegistry(runtime.Content, track);
        var overlay = new TrackedOverlayService(runtime.Overlay, loader, mod, track);
        track(overlay);
        Overlay = overlay;
        var mods = new TrackedModRegistryService(runtime.Mods, loader, mod.Manifest.Id);
        track(mods);
        Mods = mods;
        var datTables = new TrackedDatTableService(runtime.DatTables, mod.Manifest.Id);
        track(datTables);
        DatTables = datTables;
    }

    public IUiService Ui { get; }
    public IClipboardService Clipboard => _runtime.Clipboard;
    public IChatService Chat { get; }
    public IActionRegistry Actions { get; }
    public IActionPresentationService ActionPresentation { get; }
    public IFileOverlayService Files { get; }
    public IScriptService Scripts { get; }
    public IAudioService Audio { get; }
    public IStatsService Stats { get; }
    public IWorldService World { get; }
    public IGameLifecycle Lifecycle { get; }
    public IScreensService Screens { get; }
    public IInputService Input { get; }
    public IHoverService Hover { get; }
    public IToastService Toasts { get; }
    public IPreGameService PreGame { get; }
    public IItemFilterService ItemFilter { get; }
    public ICameraService Camera { get; }
    public ITooltipService Tooltips { get; }
    public IStashAffinityService StashAffinity { get; }
    public IStackExtensionService StackExtension { get; }
    public IGealBuiltinRegistry GealBuiltins { get; }
    public IUiControlRegistry UiControls { get; }
    public IRulesetRegistry Rulesets { get; }
    public IOpcodeRegistry Opcodes { get; }
    public IContentRegistry Content { get; }
    public IOverlayService Overlay { get; }
    public IServiceRegistry Services { get; }
    public IModEventBus Events { get; }
    public IModRegistryService Mods { get; }
    public IDatTableService DatTables { get; }
    public IInventoryService Inventory => _runtime.Inventory;
    public IBuffsService Buffs { get; }
    public IPlayerService Player { get; }
    public ITerrainService Terrain => _runtime.Terrain;
    public IPassiveTreeService PassiveTree => _runtime.PassiveTree;
    public IAtlasWidgetService AtlasWidgets { get; }
    public IAtlasAscendancyService AtlasAscendancy { get; }
    public IAtlasExtensionService AtlasExtensions { get; }
    public ILeagueCategoryService LeagueCategory { get; }
    public ICrucibleForgeService CrucibleForge { get; }
    public ILoadingScreenService LoadingScreens { get; }
    public IPacketObserverService PacketObserver { get; }

    public event Action<float>? Frame
    {
        add
        {
            if (value is not null)
            {
                _loader.RegisterFrameCallback(_mod, value);
            }
        }
        remove
        {
            if (value is not null)
            {
                _loader.UnregisterFrameCallback(_mod, value);
            }
        }
    }

    internal sealed class TrackedLeagueCategoryService(LeagueCategoryService inner, LoadedClientMod mod) : ILeagueCategoryService
    {
        public bool IsAvailable => inner.IsAvailable;

        public IDisposable Override(LeagueCategoryUse use, int category)
        {
            IDisposable nothing = NullLeagueCategoryService.Instance.Override(use, category); // checks the arguments
            lock (mod.SyncRoot)
            {
                if (mod.IsUnloading || mod.IsDisabled || mod.ResourcesDisposed) return nothing;
            }

            if (inner.TryOverride(use, category, mod.Manifest.Id) is not { } handle) return nothing;
            var tracked = new TrackedHandle(handle, mod);
            ClientModLoader.TrackModDisposable(mod, tracked); // ends it at once when the mod began to unload meanwhile
            return tracked;
        }
    }

    private sealed class TrackedHandle(IDisposable handle, LoadedClientMod mod) : IDisposable
    {
        public void Dispose()
        {
            handle.Dispose();
            lock (mod.SyncRoot) mod.TrackedDisposables.Remove(this);
        }
    }

    internal sealed class TrackedCrucibleForgeService(
        ICrucibleForgeService inner,
        ClientModLoader loader,
        LoadedClientMod mod) : ICrucibleForgeService
    {
        public bool IsAvailable => inner.IsAvailable;

        public IDisposable Subscribe(Action<uint, uint> itemPicked, Action<int, int> nodePicked)
        {
            // Checks the arguments.
            IDisposable nothing = NullCrucibleForgeService.Instance.Subscribe(itemPicked, nodePicked);
            lock (mod.SyncRoot)
            {
                if (mod.IsUnloading || mod.IsDisabled || mod.ResourcesDisposed) return nothing;
            }

            string modId = mod.Manifest.Id;
            IDisposable handle = inner.Subscribe(
                (inventoryId, itemId) => loader.ExecuteFaultIsolated(modId, () => itemPicked(inventoryId, itemId)),
                (column, row) => loader.ExecuteFaultIsolated(modId, () => nodePicked(column, row)));
            if (handle == nothing) return nothing; // the service is off
            var tracked = new TrackedHandle(handle, mod);
            ClientModLoader.TrackModDisposable(mod, tracked); // ends it at once when the mod began to unload meanwhile
            return tracked;
        }

        public void ShowItem(uint inventoryId, uint itemId) => inner.ShowItem(inventoryId, itemId);
        public void ShowExperience(int experience) => inner.ShowExperience(experience);
        public void ShowCompleted(uint inventoryId, uint itemId) => inner.ShowCompleted(inventoryId, itemId);
    }

    internal sealed class TrackedLoadingScreenService(
        LoadingScreenService inner,
        ClientModLoader loader,
        LoadedClientMod mod,
        Action<IDisposable> track) : ILoadingScreenService, IDisposable
    {
        private readonly Lock _lock = new();
        private readonly List<(Action<LoadingScreenContext> Original, Action<LoadingScreenContext> Wrapped)>
            _listeners = [];
        private readonly List<IDisposable> _handles = [];
        private bool _disposed;

        public IDisposable RegisterPool(
            IEnumerable<string> virtualImagePaths,
            LoadingScreenPoolOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(virtualImagePaths);
            if (Volatile.Read(ref _disposed))
            {
                return NullLoadingScreenService.Instance.RegisterPool(virtualImagePaths, options);
            }

            LoadingScreenPoolOptions? wrappedOptions = options;
            if (options?.Predicate is { } pred)
            {
                wrappedOptions = options with
                {
                    Predicate = ctx =>
                    {
                        bool matched = false;
                        loader.ExecuteFaultIsolated(mod.Manifest.Id, () => matched = pred(ctx));
                        return matched;
                    },
                };
            }

            IDisposable handle = inner.RegisterPool(virtualImagePaths, wrappedOptions);
            bool disposedAfter;
            lock (_lock)
            {
                disposedAfter = Volatile.Read(ref _disposed);
                if (!disposedAfter)
                {
                    _handles.Add(handle);
                }
            }

            if (disposedAfter)
            {
                handle.Dispose();
                return NullLoadingScreenService.Instance.RegisterPool(virtualImagePaths, options);
            }

            track(handle);
            return handle;
        }

        public IDisposable RegisterResolver(
            Func<LoadingScreenContext, string?> resolver,
            int priority = 0,
            bool overrideStock = true)
        {
            ArgumentNullException.ThrowIfNull(resolver);
            if (Volatile.Read(ref _disposed))
            {
                return NullLoadingScreenService.Instance.RegisterResolver(resolver, priority, overrideStock);
            }

            IDisposable handle = inner.RegisterResolver(ctx =>
            {
                string? result = null;
                loader.ExecuteFaultIsolated(mod.Manifest.Id, () => result = resolver(ctx));
                return result;
            }, priority, overrideStock);
            bool disposedAfter;
            lock (_lock)
            {
                disposedAfter = Volatile.Read(ref _disposed);
                if (!disposedAfter)
                {
                    _handles.Add(handle);
                }
            }

            if (disposedAfter)
            {
                handle.Dispose();
                return NullLoadingScreenService.Instance.RegisterResolver(resolver, priority, overrideStock);
            }

            track(handle);
            return handle;
        }

        public event Action<LoadingScreenContext>? LoadingScreenShowing
        {
            add
            {
                if (value is null || Volatile.Read(ref _disposed))
                {
                    return;
                }

                Action<LoadingScreenContext> wrapped =
                    ctx => loader.ExecuteFaultIsolated(mod.Manifest.Id, () => value(ctx));
                inner.LoadingScreenShowing += wrapped;
                bool disposedAfter;
                lock (_lock)
                {
                    disposedAfter = Volatile.Read(ref _disposed);
                    if (!disposedAfter)
                    {
                        _listeners.Add((value, wrapped));
                    }
                }

                if (disposedAfter)
                {
                    inner.LoadingScreenShowing -= wrapped;
                }
            }
            remove
            {
                if (value is null)
                {
                    return;
                }

                Action<LoadingScreenContext>? wrapped = null;
                lock (_lock)
                {
                    for (int i = _listeners.Count - 1; i >= 0; i--)
                    {
                        if (_listeners[i].Original == value)
                        {
                            wrapped = _listeners[i].Wrapped;
                            _listeners.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null)
                {
                    inner.LoadingScreenShowing -= wrapped;
                }
            }
        }

        public void Dispose()
        {
            Action<LoadingScreenContext>[] toRemove;
            IDisposable[] handlesToDispose;
            lock (_lock)
            {
                if (Volatile.Read(ref _disposed))
                {
                    return;
                }

                Volatile.Write(ref _disposed, true);
                toRemove = [.. _listeners.Select(static l => l.Wrapped)];
                _listeners.Clear();
                handlesToDispose = [.. _handles];
                _handles.Clear();
            }

            foreach (Action<LoadingScreenContext> wrapped in toRemove)
            {
                inner.LoadingScreenShowing -= wrapped;
            }

            foreach (IDisposable handle in handlesToDispose)
            {
                handle.Dispose();
            }
        }
    }

    internal sealed class TrackedAtlasExtensionService(
        AtlasExtensionService inner,
        LoadedClientMod mod) : IAtlasExtensionService, IDisposable
    {
        private readonly object _gate = new();
        private readonly List<IAtlasExtensionHandle> _handles = [];
        private bool _disposed;

        public bool IsSupported => !Volatile.Read(ref _disposed) && inner.IsSupported;

        public IAtlasExtensionHandle RegisterAlsoGrant(AtlasAlsoGrantRegistration registration)
        {
            IAtlasExtensionHandle inert = NullAtlasExtensionService.Instance.RegisterAlsoGrant(registration);
            if (!CanAcceptRegistration())
            {
                return inert;
            }

            return Track(inner.RegisterAlsoGrant(registration), inert);
        }

        public IAtlasExtensionHandle RegisterEmptyNodeRewrite(AtlasEmptyNodeRewriteRegistration registration)
        {
            IAtlasExtensionHandle inert = NullAtlasExtensionService.Instance.RegisterEmptyNodeRewrite(registration);
            if (!CanAcceptRegistration())
            {
                return inert;
            }

            return Track(inner.RegisterEmptyNodeRewrite(registration), inert);
        }

        public IAtlasExtensionHandle SetMarkerStatId(uint statId)
        {
            IAtlasExtensionHandle inert = NullAtlasExtensionService.Instance.SetMarkerStatId(statId);
            if (!CanAcceptRegistration())
            {
                return inert;
            }

            return Track(inner.SetMarkerStatId(statId), inert);
        }

        public uint GetMarkerStatId() => Volatile.Read(ref _disposed) ? 0u : inner.GetMarkerStatId();

        private bool CanAcceptRegistration()
        {
            if (Volatile.Read(ref _disposed))
            {
                return false;
            }

            lock (mod.SyncRoot)
            {
                return !mod.IsUnloading && !mod.IsDisabled && !mod.ResourcesDisposed;
            }
        }

        private IAtlasExtensionHandle Track(IAtlasExtensionHandle innerHandle, IAtlasExtensionHandle inert)
        {
            if (ReferenceEquals(innerHandle, inert))
            {
                return innerHandle;
            }

            lock (_gate)
            {
                if (!_disposed)
                {
                    _handles.Add(innerHandle);
                    return new TrackedExtensionHandle(this, innerHandle);
                }
            }

            innerHandle.Unregister();
            return inert;
        }

        private void RemoveAndUnregister(IAtlasExtensionHandle innerHandle)
        {
            bool removed;
            lock (_gate)
            {
                removed = _handles.Remove(innerHandle);
            }

            if (removed)
            {
                innerHandle.Unregister();
            }
        }

        public void Dispose()
        {
            List<IAtlasExtensionHandle> snapshot;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                snapshot = [.. _handles];
                _handles.Clear();
            }

            if (snapshot.Count > 0)
            {
                inner.UnregisterBatch(snapshot);
            }
        }

        private sealed class TrackedExtensionHandle(
            TrackedAtlasExtensionService owner,
            IAtlasExtensionHandle innerHandle) : IAtlasExtensionHandle
        {
            private int _unregistered;

            public bool IsRegistered => Volatile.Read(ref _unregistered) == 0 && innerHandle.IsRegistered;

            public void Unregister()
            {
                if (Interlocked.Exchange(ref _unregistered, 1) == 0)
                {
                    owner.RemoveAndUnregister(innerHandle);
                }
            }

            public void Dispose() => Unregister();
        }
    }

    internal sealed class TrackedAtlasWidgetService(
        IAtlasWidgetService inner,
        ClientModLoader loader,
        LoadedClientMod mod,
        Action<IDisposable> track) : IAtlasWidgetService
    {
        public bool IsAvailable => inner.IsAvailable;

        public IAtlasWidgetHandle RegisterBeacon(AtlasBeaconOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return Track(inner.RegisterBeacon(WrapBeaconOptions(options)));
        }

        public IAtlasWidgetHandle RegisterCounter(AtlasCounterOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return Track(inner.RegisterCounter(options));
        }

        private IAtlasWidgetHandle Track(IAtlasWidgetHandle handle)
        {
            if (handle.WidgetId == 0) return handle;
            var tracked = new FaultIsolatedAtlasWidgetHandle(handle, loader, mod);
            track(tracked);
            return tracked;
        }

        private AtlasBeaconOptions WrapBeaconOptions(AtlasBeaconOptions options)
        {
            if (options.OnClick is null)
            {
                return options;
            }

            Action onClick = options.OnClick;
            return options with { OnClick = () => loader.ExecuteWidgetCallback(mod, onClick) };
        }

        private sealed class FaultIsolatedAtlasWidgetHandle(
            IAtlasWidgetHandle innerHandle,
            ClientModLoader loader,
            LoadedClientMod mod) : IAtlasWidgetHandle
        {
            public uint WidgetId => innerHandle.WidgetId;
            public AtlasWidgetKind Kind => innerHandle.Kind;
            public bool IsRegistered => innerHandle.IsRegistered;

            public void UpdateBeacon(AtlasBeaconOptions options)
            {
                ArgumentNullException.ThrowIfNull(options);
                if (options.OnClick is not null)
                {
                    Action onClick = options.OnClick;
                    options = options with { OnClick = () => loader.ExecuteWidgetCallback(mod, onClick) };
                }

                innerHandle.UpdateBeacon(options);
            }

            public void UpdateCounter(AtlasCounterOptions options)
            {
                ArgumentNullException.ThrowIfNull(options);
                innerHandle.UpdateCounter(options);
            }

            public void Unregister()
            {
                innerHandle.Unregister();
                lock (mod.SyncRoot) mod.TrackedDisposables.Remove(this);
            }

            public void Dispose() => Unregister();
        }
    }

    /// <summary>
    /// Per-mod view of the Atlas ascendancy service: handles are disposed with the mod, and every event handler runs
    /// through <see cref="ClientModLoader.ExecuteWidgetCallback"/> so a throwing mod is faulted, not the host.
    /// </summary>
    internal sealed class TrackedAtlasAscendancyService(
        IAtlasAscendancyService inner,
        ClientModLoader loader,
        LoadedClientMod mod,
        Action<IDisposable> track) : IAtlasAscendancyService, IDisposable
    {
        private readonly object _gate = new();
        private Action? _availabilityChanged;
        private bool _subscribed;
        private bool _disposed;

        public bool IsAvailable => inner.IsAvailable;

        public AtlasAscendancyUnavailable Reason => inner.Reason;

        public bool SupportsNativeUi => inner.SupportsNativeUi;

        public event Action? AvailabilityChanged
        {
            add
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _availabilityChanged += value;
                    if (!_subscribed)
                    {
                        inner.AvailabilityChanged += OnAvailabilityChanged;
                        _subscribed = true;
                    }
                }
            }
            remove
            {
                lock (_gate)
                {
                    _availabilityChanged -= value;
                }
            }
        }

        private void OnAvailabilityChanged()
        {
            Action? handlers;
            lock (_gate)
            {
                handlers = _disposed ? null : _availabilityChanged;
            }

            if (handlers is not null)
            {
                loader.ExecuteWidgetCallback(mod, handlers);
            }
        }

        public IAtlasAscendancyWheel Register(AtlasAscendancyDefinition definition)
        {
            IAtlasAscendancyWheel handle = inner.Register(definition);
            TrackedWheel tracked = new(handle, loader, mod);
            track(tracked);
            return tracked;
        }

        public bool SupportsNativeChooser => inner.SupportsNativeChooser;

        public IAtlasAscendancyChooser ShowChooser(AtlasAscendancyChooserRequest request)
        {
            IAtlasAscendancyChooser handle = inner.ShowChooser(request);
            TrackedChooser tracked = new(handle, loader, mod);
            track(tracked);
            return tracked;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _availabilityChanged = null;
                if (_subscribed)
                {
                    inner.AvailabilityChanged -= OnAvailabilityChanged;
                    _subscribed = false;
                }
            }
        }

        private sealed class TrackedWheel : IAtlasAscendancyWheel
        {
            private readonly IAtlasAscendancyWheel _inner;
            private readonly ClientModLoader _loader;
            private readonly LoadedClientMod _mod;
            private readonly object _gate = new();
            private Action<AtlasAscendancyNodeClick>? _nodeClicked;
            private Action? _attached;
            private Action<AtlasAscendancyDetachReason>? _detached;
            private Action<bool>? _visibleChanged;
            private bool _disposed;

            public TrackedWheel(IAtlasAscendancyWheel inner, ClientModLoader loader, LoadedClientMod mod)
            {
                _inner = inner;
                _loader = loader;
                _mod = mod;
                _inner.NodeClicked += OnNodeClicked;
                _inner.Attached += OnAttached;
                _inner.Detached += OnDetached;
                _inner.VisibleChanged += OnVisibleChanged;
            }

            public AtlasAscendancyDefinition Definition => _inner.Definition;
            public bool IsShown => _inner.IsShown;
            public bool IsAttached => _inner.IsAttached;
            public string? LastError => _inner.LastError;
            public IReadOnlyList<AtlasAscendancyNode> Nodes => _inner.Nodes;

            public bool Visible
            {
                get => _inner.Visible;
                set => _inner.Visible = value;
            }

            public bool Show(AtlasAscendancyWheelState state) => _inner.Show(state);

            public void Hide() => _inner.Hide();

            public event Action<AtlasAscendancyNodeClick>? NodeClicked
            {
                add { lock (_gate) { if (!_disposed) _nodeClicked += value; } }
                remove { lock (_gate) _nodeClicked -= value; }
            }

            public event Action? Attached
            {
                add { lock (_gate) { if (!_disposed) _attached += value; } }
                remove { lock (_gate) _attached -= value; }
            }

            public event Action<AtlasAscendancyDetachReason>? Detached
            {
                add { lock (_gate) { if (!_disposed) _detached += value; } }
                remove { lock (_gate) _detached -= value; }
            }

            public event Action<bool>? VisibleChanged
            {
                add { lock (_gate) { if (!_disposed) _visibleChanged += value; } }
                remove { lock (_gate) _visibleChanged -= value; }
            }

            private void OnVisibleChanged(bool visible)
            {
                Action<bool>? handlers;
                lock (_gate) handlers = _disposed ? null : _visibleChanged;
                if (handlers is not null)
                {
                    _loader.ExecuteWidgetCallback(_mod, () => handlers(visible));
                }
            }

            private void OnNodeClicked(AtlasAscendancyNodeClick click)
            {
                Action<AtlasAscendancyNodeClick>? handlers;
                lock (_gate) handlers = _disposed ? null : _nodeClicked;
                if (handlers is not null)
                {
                    _loader.ExecuteWidgetCallback(_mod, () => handlers(click));
                }
            }

            private void OnAttached()
            {
                Action? handlers;
                lock (_gate) handlers = _disposed ? null : _attached;
                if (handlers is not null)
                {
                    _loader.ExecuteWidgetCallback(_mod, handlers);
                }
            }

            private void OnDetached(AtlasAscendancyDetachReason reason)
            {
                Action<AtlasAscendancyDetachReason>? handlers;
                bool disposed;
                lock (_gate)
                {
                    handlers = _detached;
                    disposed = _disposed;
                }

                // A disposed handle gets only Detached(Hidden), its last event.
                if (handlers is not null && (!disposed || reason == AtlasAscendancyDetachReason.Hidden))
                {
                    _loader.ExecuteWidgetCallback(_mod, () => handlers(reason));
                }

                if (disposed)
                {
                    Release(keepLast: false);
                }
            }

            /// <summary>Drops the mod's handlers and leaves the service's events; <paramref name="keepLast"/> keeps Detached.</summary>
            private void Release(bool keepLast)
            {
                _inner.NodeClicked -= OnNodeClicked;
                _inner.Attached -= OnAttached;
                _inner.VisibleChanged -= OnVisibleChanged;
                if (!keepLast)
                {
                    _inner.Detached -= OnDetached;
                }

                lock (_gate)
                {
                    _nodeClicked = null;
                    _attached = null;
                    _visibleChanged = null;
                    if (!keepLast)
                    {
                        _detached = null;
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                }

                // Detached(Hidden) follows on the next frame when the wheel was attached. No callback of an unloading or
                // disabled mod runs any more, and a handler left until then would keep the mod's load context alive.
                Release(keepLast: !_mod.IsUnloading && !_mod.IsDisabled);
                _inner.Dispose();
                lock (_mod.SyncRoot) _mod.TrackedDisposables.Remove(this);
            }
        }

        private sealed class TrackedChooser : IAtlasAscendancyChooser
        {
            private readonly IAtlasAscendancyChooser _inner;
            private readonly ClientModLoader _loader;
            private readonly LoadedClientMod _mod;
            private readonly object _gate = new();
            private Action<AtlasAscendancyChoice>? _confirmed;
            private Action<AtlasAscendancyChooserCloseReason>? _closed;
            private bool _disposed;

            public TrackedChooser(IAtlasAscendancyChooser inner, ClientModLoader loader, LoadedClientMod mod)
            {
                _inner = inner;
                _loader = loader;
                _mod = mod;
                _inner.Confirmed += OnConfirmed;
                _inner.Closed += OnClosed;
            }

            public AtlasAscendancyChooserRequest Request => _inner.Request;
            public bool IsActive => _inner.IsActive;
            public bool IsOpen => _inner.IsOpen;
            public string? LastError => _inner.LastError;

            public event Action<AtlasAscendancyChoice>? Confirmed
            {
                add { lock (_gate) { if (!_disposed) _confirmed += value; } }
                remove { lock (_gate) _confirmed -= value; }
            }

            public event Action<AtlasAscendancyChooserCloseReason>? Closed
            {
                add { lock (_gate) { if (!_disposed) _closed += value; } }
                remove { lock (_gate) _closed -= value; }
            }

            private void OnConfirmed(AtlasAscendancyChoice choice)
            {
                Action<AtlasAscendancyChoice>? handlers;
                lock (_gate) handlers = _disposed ? null : _confirmed;
                if (handlers is not null)
                {
                    _loader.ExecuteWidgetCallback(_mod, () => handlers(choice));
                }
            }

            private void OnClosed(AtlasAscendancyChooserCloseReason reason)
            {
                Action<AtlasAscendancyChooserCloseReason>? handlers;
                bool disposed;
                lock (_gate)
                {
                    handlers = _closed;
                    disposed = _disposed;
                }

                // A disposed handle gets only Closed(Hidden), its last event.
                if (handlers is not null && (!disposed || reason == AtlasAscendancyChooserCloseReason.Hidden))
                {
                    _loader.ExecuteWidgetCallback(_mod, () => handlers(reason));
                }

                if (disposed)
                {
                    Release(keepLast: false);
                }
            }

            /// <summary>As in <see cref="TrackedWheel"/>; <paramref name="keepLast"/> keeps Closed.</summary>
            private void Release(bool keepLast)
            {
                _inner.Confirmed -= OnConfirmed;
                if (!keepLast)
                {
                    _inner.Closed -= OnClosed;
                }

                lock (_gate)
                {
                    _confirmed = null;
                    if (!keepLast)
                    {
                        _closed = null;
                    }
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return;
                    }

                    _disposed = true;
                }

                Release(keepLast: !_mod.IsUnloading && !_mod.IsDisabled); // as in TrackedWheel, with Closed(Hidden)
                _inner.Dispose();
                lock (_mod.SyncRoot) _mod.TrackedDisposables.Remove(this);
            }
        }
    }

    private sealed class TrackedUiService(
        UiService inner, IUiControlRegistry controls, string modId, Action<IDisposable> track) : IUiService, IDisposable
    {
        private bool _disposed;
        private readonly TrackedUiShapeService _shapes = new(inner.Shapes, track);

        public IReadOnlyCollection<IUiWindow> OpenWindows => inner.OpenWindows;
        public IUiShapeService Shapes => _shapes;
        public bool IsCompactSocketsEnabled => inner.IsCompactSocketsEnabled;
        public void SetCompactSocketsEnabled(bool enabled)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            inner.SetCompactSocketsEnabledForOwner(modId, enabled);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, true))
            {
                return;
            }

            inner.ClearCompactSocketsForOwner(modId);
        }
        public IUiControl? GetRootControl() => inner.GetRootControl();
        public IUiControl? WrapControl(nint nativeHandle) => inner.WrapControl(nativeHandle);
        public IUiWindow Load(string virtualPath, string? windowId = null) { IUiWindow w = inner.Load(virtualPath, windowId); track(w); return w; }
        public IUiWindow CreateWindowInto(IUiControl parent, string virtualPath, string? windowId = null) { IUiWindow w = inner.CreateWindowInto(parent, virtualPath, windowId); track(w); return w; }
        public IUiWindow? TryCreateWindowInto(IUiControl parent, string virtualPath, string? windowId = null)
        {
            IUiWindow? w = inner.TryCreateWindowInto(parent, virtualPath, windowId);
            if (w is not null) track(w);
            return w;
        }
        public IUiWindow? CreateFreshPanel(
            IUiControl parent,
            string uiMarkup,
            string? virtualPathPrefix = null,
            string? windowId = null)
        {
            IUiWindow? w = inner.CreateFreshPanel(parent, uiMarkup, virtualPathPrefix, windowId);
            if (w is not null) track(w);
            return w;
        }
        public float VirtualScreenWidth => inner.VirtualScreenWidth;
        public bool SetPanelTopLeftPosition(IUiControl panel, float x, float y) =>
            inner.SetPanelTopLeftPosition(panel, x, y);
        public IUiWindow? GetWindow(string windowId) => inner.GetWindow(windowId);
        public bool CloseWindow(string windowId) => inner.CloseWindow(windowId);
        public void ReloadWindow(string windowId) => inner.ReloadWindow(windowId);
        public IDisposable RegisterControl<TControl>(string controlTypeName)
            where TControl : class, ICustomUiControl, new() => controls.Register<TControl>(controlTypeName);

        public IDisposable RegisterControl(string controlTypeName, Func<ICustomUiControl> factory) =>
            controls.Register(controlTypeName, factory);

        public IUiControl CreateControl(IUiControl parent, UiControlKind kind, string? id = null)
        {
            IUiControl ctrl = inner.CreateControl(parent, kind, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateControl(IUiControl parent, string controlTypeName, string? id = null)
        {
            IUiControl ctrl = inner.CreateControl(parent, controlTypeName, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IImageButton CreateImageButton(IUiControl parent, string? id = null)
        {
            IImageButton ctrl = inner.CreateImageButton(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateFlowLayout(IUiControl parent, string? id = null)
        {
            IUiControl ctrl = inner.CreateFlowLayout(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateStackLayout(IUiControl parent, string? id = null)
        {
            IUiControl ctrl = inner.CreateStackLayout(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateCollapsableFrame(IUiControl parent, string? id = null)
        {
            IUiControl ctrl = inner.CreateCollapsableFrame(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateTable(IUiControl parent, string? id = null)
        {
            IUiControl ctrl = inner.CreateTable(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateScrollBar(IUiControl parent, string? id = null)
        {
            IUiControl ctrl = inner.CreateScrollBar(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiControl CreateFrame(IUiControl parent, string? id = null)
        {
            IUiControl ctrl = inner.CreateFrame(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public ILabel CreateLabel(IUiControl parent, string text = "", string? id = null)
        {
            ILabel ctrl = inner.CreateLabel(parent, text, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IButton CreateButton(IUiControl parent, string text = "", string? id = null)
        {
            IButton ctrl = inner.CreateButton(parent, text, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IPicture CreatePicture(IUiControl parent, string? texturePath = null, string? id = null)
        {
            IPicture ctrl = inner.CreatePicture(parent, texturePath, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IScrollableFrame CreateScrollableFrame(IUiControl parent, string? id = null)
        {
            IScrollableFrame ctrl = inner.CreateScrollableFrame(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public ITabContainer CreateTabContainer(IUiControl parent, string? id = null)
        {
            ITabContainer ctrl = inner.CreateTabContainer(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IComboBox CreateComboBox(IUiControl parent, string? id = null)
        {
            IComboBox ctrl = inner.CreateComboBox(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IListBox CreateListBox(IUiControl parent, string? id = null)
        {
            IListBox ctrl = inner.CreateListBox(parent, id);
            track(new ActionDisposable(ctrl.Destroy));
            return ctrl;
        }

        public IUiPanelWidget CreatePanel(IUiControl parent, UiPanelOptions options, string? id = null)
        {
            IUiPanelWidget widget = inner.CreatePanel(parent, options, id);
            track(widget);
            return widget;
        }

        public IUiProgressBarWidget CreateProgressBar(IUiControl parent, UiProgressBarOptions options, string? id = null)
        {
            IUiProgressBarWidget widget = inner.CreateProgressBar(parent, options, id);
            track(widget);
            return widget;
        }

        public IUiSliderWidget CreateSlider(IUiControl parent, UiSliderOptions options, string? id = null)
        {
            IUiSliderWidget widget = inner.CreateSlider(parent, options, id);
            track(widget);
            return widget;
        }

        public IUiItemGrid CreateItemGrid(IUiControl parent, UiItemGridOptions options, string? id = null)
        {
            IUiItemGrid grid = inner.CreateItemGrid(parent, options, id);
            track(grid);
            return grid;
        }

        public bool TryResolveItemArt(string itemIdOrName, out UiItemArt? art) =>
            inner.TryResolveItemArt(itemIdOrName, out art);

        public IUiItemPreview CreateItemPreview(IUiControl parent, string itemIdOrName, UiItemPreviewOptions? options = null, string? id = null)
        {
            IUiItemPreview preview = inner.CreateItemPreview(parent, itemIdOrName, options, id);
            track(preview);
            return preview;
        }

        public IUiControlInteractions AttachInteractions(IUiControl control, bool consumePointerEvents = true)
        {
            IUiControlInteractions interactions = inner.AttachInteractions(control, consumePointerEvents);
            track(interactions);
            return interactions;
        }

        public IUiWindowDragHandle EnableWindowDrag(IUiControl target, IUiControl dragHandle, UiDragMoveOptions? options = null)
        {
            IUiWindowDragHandle drag = inner.EnableWindowDrag(target, dragHandle, options);
            track(drag);
            return drag;
        }

        public IUiWindowChrome CreateWindowChrome(IUiControl window, UiWindowChromeOptions? options = null, string? id = null)
        {
            IUiWindowChrome chrome = inner.CreateWindowChrome(window, options, id);
            track(chrome);
            return chrome;
        }

        public IUiRichTextWidget CreateRichText(IUiControl parent, UiRichTextOptions? options = null, string? id = null)
        {
            IUiRichTextWidget rich = inner.CreateRichText(parent, options, id);
            track(rich);
            return rich;
        }

        public IUiTabStrip CreateTabStrip(IUiControl parent, UiTabStripOptions? options = null, string? id = null)
        {
            IUiTabStrip tabs = inner.CreateTabStrip(parent, options, id);
            track(tabs);
            return tabs;
        }

        public IUiSelect CreateSelect(IUiControl parent, UiSelectOptions? options = null, string? id = null)
        {
            IUiSelect select = inner.CreateSelect(parent, options, id);
            track(select);
            return select;
        }

        public IUiStyledCheckBox CreateStyledCheckBox(IUiControl parent, UiStyledCheckBoxOptions? options = null, string? id = null)
        {
            IUiStyledCheckBox check = inner.CreateStyledCheckBox(parent, options, id);
            track(check);
            return check;
        }

        private sealed class TrackedUiShapeService(IUiShapeService innerShapes, Action<IDisposable> track) : IUiShapeService
        {
            public string GetOrCreateTexture(UiShape shape) => innerShapes.GetOrCreateTexture(shape);

            public IPicture CreatePicture(IUiControl parent, UiShape shape, string? id = null)
            {
                IPicture picture = innerShapes.CreatePicture(parent, shape, id);
                track(new ActionDisposable(picture.Destroy));
                return picture;
            }

            public void ApplyShape(IPicture picture, UiShape shape, bool resize = true) =>
                innerShapes.ApplyShape(picture, shape, resize);
        }
    }

    private sealed class TrackedFileOverlayService(
        FileOverlayService inner,
        string modId,
        Action<IDisposable> track,
        Action<string, string, string> log) : IFileOverlayService, IStockFileProvider, IGameDataDecompressor
    {
        public IDisposable RegisterDirectory(string rootDirectory, int priority = 0) { IDisposable d = inner.RegisterDirectoryForMod(modId, rootDirectory, priority); track(d); return d; }
        public IDisposable RegisterVirtualFile(
            string virtualPath, ReadOnlyMemory<byte> rawBytes, int priority = 100)
        {
            WarnIfLateEarlyBootPath(virtualPath);
            IDisposable d = inner.RegisterVirtualFileForMod(modId, virtualPath, rawBytes, priority);
            track(d);
            return d;
        }

        public IDisposable RegisterVirtualTextFile(string virtualPath, string text, int priority = 100)
        {
            WarnIfLateEarlyBootPath(virtualPath);
            IDisposable d = inner.RegisterVirtualTextFileForMod(modId, virtualPath, text, priority);
            track(d);
            return d;
        }
        public IDisposable RegisterBundle(string bundlePath, string manifestPath, int priority = -10) { IDisposable d = inner.RegisterBundleForMod(modId, bundlePath, manifestPath, priority); track(d); return d; }
        public bool Exists(string virtualPath) => inner.Exists(virtualPath);
        public byte[]? ReadAllBytes(string virtualPath) => inner.ReadAllBytes(virtualPath);
        public string? ReadAllText(string virtualPath) => inner.ReadAllText(virtualPath);
        public byte[]? ReadStockGameFile(string virtualPath) => inner.ReadStockGameFile(virtualPath);
        public bool CanDecompressOodle => inner.CanDecompressOodle;
        public void DecompressOodle(ReadOnlySpan<byte> compressed, Span<byte> output) => inner.DecompressOodle(compressed, output);
        public void Invalidate(string virtualPath) => inner.Invalidate(virtualPath);
        public IReadOnlyList<FileOverlayEntry> GetRegisteredOverlays() => inner.GetRegisteredOverlays();
        public IReadOnlyList<string> EnumerateFiles(string? virtualPrefix = null) => inner.EnumerateFiles(virtualPrefix);

        public IDisposable RegisterSprite(
            string spriteName,
            string ddsPath,
            int x1 = 0,
            int y1 = 0,
            int x2 = 0,
            int y2 = 0,
            int width = 0,
            int height = 0)
        {
            IDisposable d = inner.RegisterSpriteForMod(modId, spriteName, ddsPath, x1, y1, x2, y2, width, height);
            track(d);
            return d;
        }

        public IDisposable RegisterTextPatch(string virtualPath, Func<string, string> patcher, int priority = 0)
        {
            WarnIfLateEarlyBootPath(virtualPath);
            IDisposable d = inner.RegisterTextPatchForMod(modId, virtualPath, patcher, priority);
            track(d);
            return d;
        }

        private void WarnIfLateEarlyBootPath(string virtualPath)
        {
            if (ClientModLoader.IsEarlyBootLocaleVirtualPath(virtualPath))
            {
                log(
                    "WARN",
                    modId,
                    $"Late runtime overlay registration for early-boot/locale path '{virtualPath}': managed "
                    + "mod load runs after t=0 startup reads. Place early-boot/locale files under "
                    + "Client/Mods/<id>/{files,client} and declare stock overrides in nativeClient.replaces.");
            }
        }
    }

    private sealed class TrackedChatService(IChatService inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IChatService
    {
        public IDisposable RegisterInterceptor(Func<string, string, bool> interceptor)
        {
            ArgumentNullException.ThrowIfNull(interceptor);
            IDisposable sub = inner.RegisterInterceptor((sender, text) =>
            {
                bool result = false;
                loader.ExecuteFaultIsolated(modId, () => result = interceptor(sender, text));
                return result;
            });
            track(sub);
            return sub;
        }

        public void SendLine(string text) => inner.SendLine(text);

        public void AddLocalMessage(string text, string? sender = null, uint argbColor = 0) =>
            inner.AddLocalMessage(text, sender, argbColor);
    }

    private sealed class TrackedScriptService(IScriptService inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IScriptService
    {
        public GealInvocationResult InvokeFunction(uint objectId, string functionName, params GealValue[] arguments) => inner.InvokeFunction(objectId, functionName, arguments);
        public GealInvocationResult InvokeEvent(uint objectId, string eventName, params GealValue[] arguments) => inner.InvokeEvent(objectId, eventName, arguments);
        public IReadOnlyList<GealScriptDiagnostic> ValidateScript(string gealSource) => inner.ValidateScript(gealSource);
        public IReadOnlyCollection<string> GetRegisteredBuiltins() => inner.GetRegisteredBuiltins();
        public IReadOnlyList<string> GetStockBuiltins() => inner.GetStockBuiltins();
        public IDisposable Register(string name, Func<uint, GealArguments, GealValue> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            IDisposable d = inner.Register(name, (objId, args) =>
            {
                GealValue result = GealValue.Null;
                loader.ExecuteFaultIsolated(modId, () => result = callback(objId, args));
                return result;
            });
            track(d);
            return d;
        }
        public IDisposable Register(string name, Action<uint, GealArguments> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            IDisposable d = inner.Register(
                name, (objId, args) => loader.ExecuteFaultIsolated(modId, () => callback(objId, args)));
            track(d);
            return d;
        }
        public IDisposable RegisterChatInterceptor(Func<string, string, bool> interceptor)
        {
            ArgumentNullException.ThrowIfNull(interceptor);
            IDisposable d = inner.RegisterChatInterceptor((sender, text) =>
            {
                bool result = false;
                loader.ExecuteFaultIsolated(modId, () => result = interceptor(sender, text));
                return result;
            });
            track(d);
            return d;
        }
    }

    internal sealed class TrackedAudioService(AudioService inner) : IAudioService, IDisposable
    {
        private readonly AudioService.PlaybackOwner _owner = new(inner);

        public int ActiveChannelCount => inner.ActiveChannelCount;

        public int PlayEvent(string fmodEventPath, float volume = 1.0f) =>
            inner.PlayNonSpatial(fmodEventPath, isFmodEvent: true, volume, loop: false, _owner);

        public int PlaySoundFile(string virtualOggPath, float volume = 1.0f) => PlaySoundFile(virtualOggPath, volume, loop: false);

        public int PlaySoundFile(string virtualOggPath, float volume, bool loop) =>
            inner.PlayNonSpatial(virtualOggPath, isFmodEvent: false, volume, loop, _owner);

        public AudioChannelHandle PlaySoundAtPosition(
            string pathOrEvent,
            float x,
            float y,
            float z,
            float volume = 1.0f,
            float maxDistance = 1200f,
            bool loop = false) =>
            inner.PlaySpatial(pathOrEvent, x, y, z, volume, maxDistance, loop, _owner);

        public void SetChannelPosition(AudioChannelHandle channel, float x, float y, float z, float maxDistance = 1200f) =>
            inner.SetChannelPosition(channel, x, y, z, maxDistance, _owner);

        public void SetChannelVolume(int channelHandle, float volume) => inner.SetChannelVolume(channelHandle, volume, _owner);

        public bool IsChannelPlaying(int channelHandle) => inner.IsChannelPlaying(channelHandle);

        public bool IsOwnedChannelPlaying(int channelHandle) => QueryOwnedChannelPlaying(channelHandle) == true;

        public bool? QueryOwnedChannelPlaying(int channelHandle) =>
            inner.QueryOwnedChannelPlaying(channelHandle, _owner);

        public void StopChannel(int channelHandle) => inner.StopChannel(channelHandle, _owner);

        public void Dispose() => inner.Unload(_owner);
    }

    internal sealed class TrackedWorldService : IWorldService, IDisposable
    {
        private readonly IWorldService inner;
        private readonly IGameLifecycle? _lifecycle;
        private readonly ClientModLoader? loader;
        private readonly string modId;
        private readonly HashSet<uint> _ownedObjects = [];
        private readonly HashSet<EffectHandle> _ownedEffects = [];
        private readonly List<(bool IsSpawned, Action<EntityLifecycleEventArgs> Original, Action<EntityLifecycleEventArgs> Wrapped)> _lifecycleSubs = [];
        private readonly Lock _gate = new();
        private readonly Action<string>? _onAreaLeft;
        private bool _disposed;

        public TrackedWorldService(
            IWorldService inner,
            IGameLifecycle? lifecycle,
            ClientModLoader? loader,
            string modId)
        {
            this.inner = inner;
            _lifecycle = lifecycle;
            this.loader = loader;
            this.modId = modId;
            if (lifecycle is not null)
            {
                // Clear only on AreaLeft; AreaEntered can fire after CurrentAreaId updates.
                _onAreaLeft = _ => ClearOwnedEffects();
                lifecycle.AreaLeft += _onAreaLeft;
            }
        }

        internal int OwnedEffectCount
        {
            get { lock (_gate) { return _ownedEffects.Count; } }
        }

        private void ClearOwnedEffects()
        {
            lock (_gate) { _ownedEffects.Clear(); }
        }

        public string CurrentAreaId => inner.CurrentAreaId;
        public IReadOnlyCollection<WorldObjectInfo> Objects => inner.Objects;
        public WorldObjectInfo? FindObject(uint objectId) => inner.FindObject(objectId);

        public uint SpawnClientObject(string metadataPath, float x, float y, float z = 0f)
        {
            uint id = inner.SpawnClientObject(metadataPath, x, y, z);
            lock (_gate) { _ownedObjects.Add(id); }
            return id;
        }

        public uint SpawnClientObject(string metadataPath, float x, float y, float z, float rotationRadians, float scale = 1.0f)
        {
            uint id = inner.SpawnClientObject(metadataPath, x, y, z, rotationRadians, scale);
            lock (_gate) { _ownedObjects.Add(id); }
            return id;
        }

        public bool RemoveClientObject(uint objectId)
        {
            lock (_gate) { _ownedObjects.Remove(objectId); }
            return inner.RemoveClientObject(objectId);
        }

        public void PlayEffect(uint targetObjectId, string effectPath) => inner.PlayEffect(targetObjectId, effectPath);

        public EffectHandle PlayEffect(string path, EffectPlacement placement)
        {
            lock (_gate)
            {
                if (_disposed) return EffectHandle.Invalid;
            }

            EffectHandle handle = inner.PlayEffect(path, placement);
            if (handle.IsValid)
            {
                bool stopImmediately = false;
                lock (_gate)
                {
                    if (_disposed) stopImmediately = true;
                    else _ownedEffects.Add(handle);
                }

                if (stopImmediately)
                {
                    try { inner.Stop(handle, letParticlesFinish: false); }
                    catch { }
                    return EffectHandle.Invalid;
                }
            }

            return handle;
        }

        public bool SetTransform(
            EffectHandle effect, WorldPosition3D position, float rotationRadians, float scale = 1f)
        {
            lock (_gate) { if (_disposed) return false; }
            return inner.SetTransform(effect, position, rotationRadians, scale);
        }

        public bool SetParameter(EffectHandle effect, string name, float x, float y = 0f, float z = 0f, float w = 0f)
        {
            lock (_gate) { if (_disposed) return false; }
            return inner.SetParameter(effect, name, x, y, z, w);
        }

        public void Stop(EffectHandle effect, bool letParticlesFinish = true)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _ownedEffects.Remove(effect);
            }
            inner.Stop(effect, letParticlesFinish);
        }

        public bool PreloadEffect(string path)
        {
            lock (_gate) { if (_disposed) return false; }
            return inner.PreloadEffect(path);
        }

        public WorldPosition3D? GetBoneWorldPosition(uint entityId, string boneName) =>
            TryGetBoneWorldPosition(entityId, boneName, out WorldPosition3D pos) ? pos : null;

        public bool TryGetBoneWorldPosition(uint entityId, string boneName, out WorldPosition3D position)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    position = default;
                    return false;
                }
            }
            return inner.TryGetBoneWorldPosition(entityId, boneName, out position);
        }
        public WorldEntitySnapshot? GetLocalPlayer() => inner.GetLocalPlayer();
        public IReadOnlyList<WorldEntitySnapshot> GetEntities(WorldEntityQuery? query = null) => inner.GetEntities(query);
        public WorldEntitySnapshot? GetEntity(uint entityId) => inner.GetEntity(entityId);
        public IReadOnlyList<WorldEntitySnapshot> GetWorldItems(bool filterVisibleOnly = false, float? maxDistance = null) => inner.GetWorldItems(filterVisibleOnly, maxDistance);
        public WorldPosition3D? GetEntityPosition(uint entityId) => inner.GetEntityPosition(entityId);
        public uint GetPlayerAllocationKey(uint entityId = 0) => inner.GetPlayerAllocationKey(entityId);
        public WorldItemAllocationInfo? GetWorldItemAllocation(uint entityId) => inner.GetWorldItemAllocation(entityId);
        public EntityLifePoolsSnapshot? GetEntityLifePools(uint entityId = 0) => inner.GetEntityLifePools(entityId);
        public bool HasPlayerQuestFlag(uint flagId, bool isLeagueFlag = false, uint entityId = 0) => inner.HasPlayerQuestFlag(flagId, isLeagueFlag, entityId);
        public IReadOnlyList<uint> GetPlayerQuestFlags(bool isLeagueFlag = false, uint entityId = 0) => inner.GetPlayerQuestFlags(isLeagueFlag, entityId);
        public WorldEntityExtraInfo? GetEntityExtra(uint entityId) => inner.GetEntityExtra(entityId);
        public WorldLabelStateInfo GetWorldLabelState() => inner.GetWorldLabelState();
        public WorldEntitySnapshot? GetHoveredWorldEntity() => inner.GetHoveredWorldEntity();
        public IReadOnlyList<ItemModInfo> GetMonsterMods(uint entityId, ItemModKindMask mask = ItemModKindMask.All) => inner.GetMonsterMods(entityId, mask);
        public GroundEffectInfo? GetGroundEffect(uint entityId) => inner.GetGroundEffect(entityId);

        public event Action<EntityLifecycleEventArgs>? EntitySpawned
        {
            add
            {
                if (value is null) return;
                Action<EntityLifecycleEventArgs> wrapped = args =>
                {
                    if (loader is not null) loader.ExecuteFaultIsolated(modId, () => value(args));
                    else value(args);
                };
                lock (_gate) { if (_disposed) return; _lifecycleSubs.Add((true, value, wrapped)); }
                inner.EntitySpawned += wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<EntityLifecycleEventArgs>? wrapped = RemoveLifecycleSub(true, value);
                if (wrapped is not null) inner.EntitySpawned -= wrapped;
            }
        }

        public event Action<EntityLifecycleEventArgs>? EntityRemoved
        {
            add
            {
                if (value is null) return;
                Action<EntityLifecycleEventArgs> wrapped = args =>
                {
                    if (loader is not null) loader.ExecuteFaultIsolated(modId, () => value(args));
                    else value(args);
                };
                lock (_gate) { if (_disposed) return; _lifecycleSubs.Add((false, value, wrapped)); }
                inner.EntityRemoved += wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<EntityLifecycleEventArgs>? wrapped = RemoveLifecycleSub(false, value);
                if (wrapped is not null) inner.EntityRemoved -= wrapped;
            }
        }

        private Action<EntityLifecycleEventArgs>? RemoveLifecycleSub(bool isSpawned, Action<EntityLifecycleEventArgs> original)
        {
            lock (_gate)
            {
                for (int i = _lifecycleSubs.Count - 1; i >= 0; i--)
                {
                    if (_lifecycleSubs[i].IsSpawned == isSpawned && _lifecycleSubs[i].Original.Equals(original))
                    {
                        Action<EntityLifecycleEventArgs> w = _lifecycleSubs[i].Wrapped;
                        _lifecycleSubs.RemoveAt(i);
                        return w;
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            uint[] ids;
            EffectHandle[] effects;
            (bool IsSpawned, Action<EntityLifecycleEventArgs> Original, Action<EntityLifecycleEventArgs> Wrapped)[] subs;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                ids = [.. _ownedObjects];
                _ownedObjects.Clear();
                effects = [.. _ownedEffects];
                _ownedEffects.Clear();
                subs = [.. _lifecycleSubs];
                _lifecycleSubs.Clear();
            }

            if (_lifecycle is not null && _onAreaLeft is not null)
            {
                _lifecycle.AreaLeft -= _onAreaLeft;
            }

            foreach (var sub in subs)
            {
                if (sub.IsSpawned) inner.EntitySpawned -= sub.Wrapped;
                else inner.EntityRemoved -= sub.Wrapped;
            }

            foreach (EffectHandle fx in effects)
            {
                try { inner.Stop(fx, letParticlesFinish: false); }
                catch { }
            }

            foreach (uint id in ids)
            {
                try { inner.RemoveClientObject(id); }
                catch { }
            }
        }
    }

    private sealed class TrackedBuffsService(BuffsService inner, ClientModLoader loader, string modId) : IBuffsService, IDisposable
    {
        private readonly List<(bool IsAdded, Action<BuffChangedEventArgs> Original, Action<BuffChangedEventArgs> Wrapped)> _subs = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public IReadOnlyList<ActiveBuffInfo> GetBuffs(uint entityId = 0) => inner.GetBuffs(entityId);
        public bool HasBuff(string buffId, uint entityId = 0) => inner.HasBuff(buffId, entityId);

        public event Action<BuffChangedEventArgs>? BuffAdded
        {
            add
            {
                if (value is null) return;
                Action<BuffChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate) { if (_disposed) return; _subs.Add((true, value, wrapped)); }
                inner.BuffAdded += wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<BuffChangedEventArgs>? wrapped = RemoveSub(true, value);
                if (wrapped is not null) inner.BuffAdded -= wrapped;
            }
        }

        public event Action<BuffChangedEventArgs>? BuffRemoved
        {
            add
            {
                if (value is null) return;
                Action<BuffChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate) { if (_disposed) return; _subs.Add((false, value, wrapped)); }
                inner.BuffRemoved += wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<BuffChangedEventArgs>? wrapped = RemoveSub(false, value);
                if (wrapped is not null) inner.BuffRemoved -= wrapped;
            }
        }

        private Action<BuffChangedEventArgs>? RemoveSub(bool isAdded, Action<BuffChangedEventArgs> original)
        {
            lock (_gate)
            {
                for (int i = _subs.Count - 1; i >= 0; i--)
                {
                    if (_subs[i].IsAdded == isAdded && _subs[i].Original.Equals(original))
                    {
                        Action<BuffChangedEventArgs> w = _subs[i].Wrapped;
                        _subs.RemoveAt(i);
                        return w;
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            (bool IsAdded, Action<BuffChangedEventArgs> Original, Action<BuffChangedEventArgs> Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _subs];
                _subs.Clear();
            }

            foreach (var s in snapshot)
            {
                if (s.IsAdded) inner.BuffAdded -= s.Wrapped;
                else inner.BuffRemoved -= s.Wrapped;
            }
        }
    }

    private sealed class TrackedPlayerService(PlayerService inner, ClientModLoader loader, LoadedClientMod mod)
        : IPlayerService, IDisposable
    {
        private readonly string modId = mod.Manifest.Id;
        private enum PlayerEvtKind : byte { Died, Respawned, LevelUp, ActionChanged }
        private readonly List<(PlayerEvtKind Kind, Delegate Original, Delegate Wrapped)> _subs = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public PlayerIdentityInfo? GetIdentity(uint entityId = 0) => inner.GetIdentity(entityId);
        public ActorStateInfo? GetActorState(uint entityId = 0) => inner.GetActorState(entityId);
        public ActorSkillsSnapshot? GetActorSkills(uint entityId = 0) => inner.GetActorSkills(entityId);
        public IReadOnlyList<ActorSkillInfo> GetSkills(uint entityId = 0) => inner.GetSkills(entityId);
        public IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0) => inner.GetDeployedObjects(entityId);

        public event Action<PlayerDiedEventArgs>? PlayerDied
        {
            add
            {
                if (value is null) return;
                Action<PlayerDiedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate) { if (_disposed) return; _subs.Add((PlayerEvtKind.Died, value, wrapped)); }
                inner.PlayerDied += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSub(PlayerEvtKind.Died, value) is Action<PlayerDiedEventArgs> w) inner.PlayerDied -= w;
            }
        }

        public event Action<PlayerRespawnedEventArgs>? PlayerRespawned
        {
            add
            {
                if (value is null) return;
                Action<PlayerRespawnedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate) { if (_disposed) return; _subs.Add((PlayerEvtKind.Respawned, value, wrapped)); }
                inner.PlayerRespawned += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSub(PlayerEvtKind.Respawned, value) is Action<PlayerRespawnedEventArgs> w) inner.PlayerRespawned -= w;
            }
        }

        public event Action<PlayerLevelUpEventArgs>? LevelUp
        {
            add
            {
                if (value is null) return;
                Action<PlayerLevelUpEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate) { if (_disposed) return; _subs.Add((PlayerEvtKind.LevelUp, value, wrapped)); }
                inner.LevelUp += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSub(PlayerEvtKind.LevelUp, value) is Action<PlayerLevelUpEventArgs> w) inner.LevelUp -= w;
            }
        }

        public bool ActionEventsAvailable => inner.ActionEventsAvailable;

        public event Action<PlayerActionEvent>? ActionChanged
        {
            add
            {
                if (value is null) return;
                // Bound to this load of the mod, and attached under the lock so that an unload always finds it.
                Action<PlayerActionEvent> wrapped = args => loader.ExecuteWidgetCallback(mod, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subs.Add((PlayerEvtKind.ActionChanged, value, wrapped));
                    inner.ActionChanged += wrapped;
                }
            }
            remove
            {
                if (value is null) return;
                if (RemoveSub(PlayerEvtKind.ActionChanged, value) is Action<PlayerActionEvent> w)
                    inner.ActionChanged -= w;
            }
        }

        private Delegate? RemoveSub(PlayerEvtKind kind, Delegate original)
        {
            lock (_gate)
            {
                for (int i = _subs.Count - 1; i >= 0; i--)
                {
                    if (_subs[i].Kind == kind && _subs[i].Original.Equals(original))
                    {
                        Delegate w = _subs[i].Wrapped;
                        _subs.RemoveAt(i);
                        return w;
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            (PlayerEvtKind Kind, Delegate Original, Delegate Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _subs];
                _subs.Clear();
            }

            foreach (var s in snapshot)
            {
                switch (s.Kind)
                {
                    case PlayerEvtKind.Died: inner.PlayerDied -= (Action<PlayerDiedEventArgs>)s.Wrapped; break;
                    case PlayerEvtKind.Respawned: inner.PlayerRespawned -= (Action<PlayerRespawnedEventArgs>)s.Wrapped; break;
                    case PlayerEvtKind.LevelUp: inner.LevelUp -= (Action<PlayerLevelUpEventArgs>)s.Wrapped; break;
                    case PlayerEvtKind.ActionChanged:
                        inner.ActionChanged -= (Action<PlayerActionEvent>)s.Wrapped;
                        break;
                }
            }
        }
    }

    private sealed class TrackedPacketObserverService(PacketObserverService inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IPacketObserverService
    {
        public IDisposable ObservePackets(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            IDisposable sub = inner.ObservePackets(flags, args => loader.ExecuteFaultIsolated(modId, () => callback(args)));
            track(sub);
            return sub;
        }

        public IDisposable ObserveServerPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            IDisposable sub = inner.ObserveServerPackets(opcodeFilter, args => loader.ExecuteFaultIsolated(modId, () => callback(args)));
            track(sub);
            return sub;
        }

        public IDisposable ObserveClientPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            IDisposable sub = inner.ObserveClientPackets(opcodeFilter, args => loader.ExecuteFaultIsolated(modId, () => callback(args)));
            track(sub);
            return sub;
        }

        public IDisposable ObserveRulesetPackets(byte? rulesetIdFilter, Action<ObservedPacketEventArgs> callback, bool includeClientToServer = false)
        {
            ArgumentNullException.ThrowIfNull(callback);
            IDisposable sub = inner.ObserveRulesetPackets(rulesetIdFilter, args => loader.ExecuteFaultIsolated(modId, () => callback(args)), includeClientToServer);
            track(sub);
            return sub;
        }
    }

    private sealed class TrackedGameLifecycle(IGameLifecycle inner, ClientModLoader loader, string modId) : IGameLifecycle, IDisposable
    {
        private enum LifecycleEventKind : byte { Frame, AreaEntered, AreaLeft, Connected, Disconnected }

        private readonly List<(LifecycleEventKind Kind, Delegate Original, Delegate Wrapped)> _subscriptions = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public long FrameCount => inner.FrameCount;
        public bool IsConnected => inner.IsConnected;
        public string? CurrentAreaId => inner.CurrentAreaId;
        public AreaInfo? CurrentArea => inner.CurrentArea;

        public event Action<float>? Frame
        {
            add
            {
                if (value is null) return;
                Action<float> wrapped = dt => loader.ExecuteFaultIsolated(modId, () => value(dt));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((LifecycleEventKind.Frame, value, wrapped));
                }

                inner.Frame += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(LifecycleEventKind.Frame, value) is Action<float> wrapped)
                {
                    inner.Frame -= wrapped;
                }
            }
        }

        public event Action<AreaEventArgs>? AreaEntered
        {
            add
            {
                if (value is null) return;
                Action<AreaEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((LifecycleEventKind.AreaEntered, value, wrapped));
                }

                inner.AreaEntered += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(LifecycleEventKind.AreaEntered, value) is Action<AreaEventArgs> wrapped)
                {
                    inner.AreaEntered -= wrapped;
                }
            }
        }

        public event Action<string>? AreaLeft
        {
            add
            {
                if (value is null) return;
                Action<string> wrapped = areaId => loader.ExecuteFaultIsolated(modId, () => value(areaId));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((LifecycleEventKind.AreaLeft, value, wrapped));
                }

                inner.AreaLeft += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(LifecycleEventKind.AreaLeft, value) is Action<string> wrapped)
                {
                    inner.AreaLeft -= wrapped;
                }
            }
        }

        public event Action? Connected
        {
            add
            {
                if (value is null) return;
                Action wrapped = () => loader.ExecuteFaultIsolated(modId, value);
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((LifecycleEventKind.Connected, value, wrapped));
                }

                inner.Connected += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(LifecycleEventKind.Connected, value) is Action wrapped)
                {
                    inner.Connected -= wrapped;
                }
            }
        }

        public event Action<string?>? Disconnected
        {
            add
            {
                if (value is null) return;
                Action<string?> wrapped = reason => loader.ExecuteFaultIsolated(modId, () => value(reason));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((LifecycleEventKind.Disconnected, value, wrapped));
                }

                inner.Disconnected += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(LifecycleEventKind.Disconnected, value) is Action<string?> wrapped)
                {
                    inner.Disconnected -= wrapped;
                }
            }
        }

        private Delegate? RemoveSubscription(LifecycleEventKind kind, Delegate original)
        {
            lock (_gate)
            {
                for (int i = _subscriptions.Count - 1; i >= 0; i--)
                {
                    var entry = _subscriptions[i];
                    if (entry.Kind == kind && entry.Original.Equals(original))
                    {
                        _subscriptions.RemoveAt(i);
                        return entry.Wrapped;
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            (LifecycleEventKind Kind, Delegate Original, Delegate Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _subscriptions];
                _subscriptions.Clear();
            }

            foreach (var entry in snapshot)
            {
                switch (entry.Kind)
                {
                    case LifecycleEventKind.Frame:
                        inner.Frame -= (Action<float>)entry.Wrapped;
                        break;
                    case LifecycleEventKind.AreaEntered:
                        inner.AreaEntered -= (Action<AreaEventArgs>)entry.Wrapped;
                        break;
                    case LifecycleEventKind.AreaLeft:
                        inner.AreaLeft -= (Action<string>)entry.Wrapped;
                        break;
                    case LifecycleEventKind.Connected:
                        inner.Connected -= (Action)entry.Wrapped;
                        break;
                    case LifecycleEventKind.Disconnected:
                        inner.Disconnected -= (Action<string?>)entry.Wrapped;
                        break;
                }
            }
        }
    }

    private sealed class FaultIsolatedRulesetProxy(IClientRuleset inner, ClientModLoader loader, string modId) : IClientRuleset
    {
        public byte RulesetId => inner.RulesetId;
        public string Name => inner.Name;

        public void OnAreaEntered(AreaEventArgs area) =>
            loader.ExecuteFaultIsolated(modId, () => inner.OnAreaEntered(area));

        public void OnRulesetUpdate(ReadOnlySpan<byte> payload)
        {
            LoadedClientMod? mod = loader.GetMod(modId);
            if (mod is not null && mod.IsDisabled)
            {
                return;
            }

            try
            {
                inner.OnRulesetUpdate(payload);
            }
            catch (Exception ex)
            {
                loader.RecordExternalFault(modId, ex);
            }
        }

        public void OnFrame(float deltaSeconds) =>
            loader.ExecuteFaultIsolated(modId, () => inner.OnFrame(deltaSeconds));

        public void OnAreaLeft() =>
            loader.ExecuteFaultIsolated(modId, inner.OnAreaLeft);

        public void OnCreated(nint instanceClientHandle) =>
            loader.ExecuteFaultIsolated(modId, () => inner.OnCreated(instanceClientHandle));

        public void OnScriptEvent(uint sourceEntityId, string eventName) =>
            loader.ExecuteFaultIsolated(modId, () => inner.OnScriptEvent(sourceEntityId, eventName));

        public void OnTick(float fixedDeltaSeconds) =>
            loader.ExecuteFaultIsolated(modId, () => inner.OnTick(fixedDeltaSeconds));
    }

    private sealed class TrackedModRegistryService(
        IModRegistryService inner, ClientModLoader loader, string modId) : IModRegistryService, IDisposable
    {
        private readonly List<(Action<ModInfo> Orig, Action<ModInfo> Wrapped)> _loaded = [];
        private readonly List<(Action<string> Orig, Action<string> Wrapped)> _unloaded = [];
        private readonly List<(Action<string, Exception, bool> Orig, Action<string, Exception, bool> Wrapped)>
            _faulted = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public IReadOnlyList<ModInfo> GetLoadedMods() => inner.GetLoadedMods();
        public ModInfo? GetMod(string targetModId) => inner.GetMod(targetModId);
        public bool IsModLoaded(string targetModId) => inner.IsModLoaded(targetModId);
        public IModSettingsService? GetModSettings(string targetModId) => inner.GetModSettings(targetModId);
        public Task<bool> ReloadModAsync(string targetModId) => inner.ReloadModAsync(targetModId);

        public event Action<ModInfo>? ModLoaded
        {
            add
            {
                if (value is null) return;
                Action<ModInfo> wrapped = info => loader.ExecuteFaultIsolated(modId, () => value(info));
                lock (_gate)
                {
                    if (_disposed) return;
                    _loaded.Add((value, wrapped));
                }

                inner.ModLoaded += wrapped;
                bool detachNow = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _loaded.Remove((value, wrapped));
                        detachNow = true;
                    }
                }

                if (detachNow) inner.ModLoaded -= wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<ModInfo>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _loaded.Count - 1; i >= 0; i--)
                    {
                        if (_loaded[i].Orig.Equals(value)) { wrapped = _loaded[i].Wrapped; _loaded.RemoveAt(i); break; }
                    }
                }

                if (wrapped is not null) inner.ModLoaded -= wrapped;
            }
        }

        public event Action<string>? ModUnloaded
        {
            add
            {
                if (value is null) return;
                Action<string> wrapped = id => loader.ExecuteFaultIsolated(modId, () => value(id));
                lock (_gate)
                {
                    if (_disposed) return;
                    _unloaded.Add((value, wrapped));
                }

                inner.ModUnloaded += wrapped;
                bool detachNow = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _unloaded.Remove((value, wrapped));
                        detachNow = true;
                    }
                }

                if (detachNow) inner.ModUnloaded -= wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<string>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _unloaded.Count - 1; i >= 0; i--)
                    {
                        if (_unloaded[i].Orig.Equals(value))
                        {
                            wrapped = _unloaded[i].Wrapped;
                            _unloaded.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null) inner.ModUnloaded -= wrapped;
            }
        }

        public event Action<string, Exception, bool>? ModFaulted
        {
            add
            {
                if (value is null) return;
                Action<string, Exception, bool> wrapped = (id, ex, disabled) =>
                    loader.ExecuteFaultIsolated(modId, () => value(id, ex, disabled));
                lock (_gate)
                {
                    if (_disposed) return;
                    _faulted.Add((value, wrapped));
                }

                inner.ModFaulted += wrapped;
                bool detachNow = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _faulted.Remove((value, wrapped));
                        detachNow = true;
                    }
                }

                if (detachNow) inner.ModFaulted -= wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<string, Exception, bool>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _faulted.Count - 1; i >= 0; i--)
                    {
                        if (_faulted[i].Orig.Equals(value))
                        {
                            wrapped = _faulted[i].Wrapped;
                            _faulted.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null) inner.ModFaulted -= wrapped;
            }
        }

        public void Dispose()
        {
            Action<ModInfo>[] lSnap;
            Action<string>[] uSnap;
            Action<string, Exception, bool>[] fSnap;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                lSnap = [.. _loaded.Select(static x => x.Wrapped)];
                uSnap = [.. _unloaded.Select(static x => x.Wrapped)];
                fSnap = [.. _faulted.Select(static x => x.Wrapped)];
                _loaded.Clear();
                _unloaded.Clear();
                _faulted.Clear();
            }

            foreach (Action<ModInfo> w in lSnap) inner.ModLoaded -= w;
            foreach (Action<string> w in uSnap) inner.ModUnloaded -= w;
            foreach (Action<string, Exception, bool> w in fSnap) inner.ModFaulted -= w;
        }
    }

    private sealed class TrackedDatTableService(IDatTableService inner, string modId) : IDatTableService, IDisposable
    {
        private string? _setLanguage;
        private readonly Lock _gate = new();

        public string ActiveLanguage => inner.ActiveLanguage;
        public IReadOnlyCollection<string> KnownSchemaTables => inner.KnownSchemaTables;

        public void SetLanguageOverride(string? language)
        {
            if (inner is DatTableService dts)
            {
                dts.SetLanguageOverrideForOwner(modId, language);
                return;
            }

            string? normalized = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
            inner.SetLanguageOverride(language);
            lock (_gate)
            {
                _setLanguage = normalized;
            }
        }

        public IDatTable? GetTable(string tableName, string? language = null) => inner.GetTable(tableName, language);
        public IDatRow? GetRow(string tableName, int rowIndex, string? language = null) =>
            inner.GetRow(tableName, rowIndex, language);
        public IDatRow? FindRowById(string tableName, string id, string? language = null) =>
            inner.FindRowById(tableName, id, language);
        public string? GetClientString(string id, string? language = null) => inner.GetClientString(id, language);
        public DatTableSchemaInfo? GetSchema(string tableName) => inner.GetSchema(tableName);
        public void InvalidateCache(string? tableName = null) => inner.InvalidateCache(tableName);

        public void Dispose()
        {
            if (inner is DatTableService dts)
            {
                try { dts.ClearLanguageOverrideForOwner(modId); }
                catch { }
                return;
            }

            string? prevLanguage;
            lock (_gate)
            {
                prevLanguage = _setLanguage;
                _setLanguage = null;
            }

            if (prevLanguage is not null &&
                string.Equals(inner.ActiveLanguage, prevLanguage, StringComparison.OrdinalIgnoreCase))
            {
                try { inner.SetLanguageOverride(null); }
                catch { }
            }
        }
    }

    private sealed class TrackedStatsService(
        IStatsService inner,
        ClientModLoader loader,
        string modId,
        Action<IDisposable> track) : IStatsService, IDisposable
    {
        private readonly Dictionary<string, int> _namedPrev = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(uint EntityId, int StatId), int> _numericPrev = [];
        private readonly Lock _gate = new();

        public int GetStat(string statKey, int defaultValue = 0) => inner.GetStat(statKey, defaultValue);
        public void SetLocalStat(string statKey, int value)
        {
            if (inner is StatsService svc)
            {
                svc.SetLocalStatForOwner(modId, statKey, value);
                return;
            }

            bool needPrior = false;
            if (!string.IsNullOrWhiteSpace(statKey))
            {
                lock (_gate)
                {
                    needPrior = !_namedPrev.ContainsKey(statKey);
                }
            }

            int prior = needPrior ? inner.GetStat(statKey) : 0;
            inner.SetLocalStat(statKey, value);
            if (needPrior)
            {
                lock (_gate)
                {
                    _namedPrev.TryAdd(statKey, prior);
                }
            }
        }

        public IDisposable OnStatChanged(string statKey, Action<int> listener)
        {
            ArgumentNullException.ThrowIfNull(listener);
            IDisposable d = inner.OnStatChanged(statKey, val => loader.ExecuteFaultIsolated(modId, () => listener(val)));
            track(d);
            return d;
        }

        public int ReadStat(uint entityId, int statId) => inner.ReadStat(entityId, statId);
        public bool TryReadStat(uint entityId, int statId, out int value) => inner.TryReadStat(entityId, statId, out value);
        public void SetLocalStat(uint entityId, int statId, int value)
        {
            if (inner is StatsService svc)
            {
                svc.SetLocalStatForOwner(modId, entityId, statId, value);
                return;
            }

            var key = (entityId, statId);
            bool needPrior;
            lock (_gate)
            {
                needPrior = !_numericPrev.ContainsKey(key);
            }

            int prior = needPrior ? inner.ReadStat(entityId, statId) : 0;
            inner.SetLocalStat(entityId, statId, value);
            if (needPrior)
            {
                lock (_gate)
                {
                    _numericPrev.TryAdd(key, prior);
                }
            }
        }
        public IReadOnlyDictionary<int, int> GetAllStats(uint entityId) => inner.GetAllStats(entityId);
        public int ReadLocalPlayerStat(int statId) => inner.ReadLocalPlayerStat(statId);
        public bool TryReadLocalPlayerStat(int statId, out int value) => inner.TryReadLocalPlayerStat(statId, out value);
        public IReadOnlyDictionary<int, int> GetLocalPlayerStats() => inner.GetLocalPlayerStats();

        public IDisposable OnStatChanged(uint entityId, int statId, Action<int> listener)
        {
            ArgumentNullException.ThrowIfNull(listener);
            IDisposable d = inner.OnStatChanged(
                entityId, statId, val => loader.ExecuteFaultIsolated(modId, () => listener(val)));
            track(d);
            return d;
        }

        public IDisposable OnAnyStatChanged(Action<uint, int, int> listener)
        {
            ArgumentNullException.ThrowIfNull(listener);
            IDisposable d = inner.OnAnyStatChanged(
                (e, s, v) => loader.ExecuteFaultIsolated(modId, () => listener(e, s, v)));
            track(d);
            return d;
        }

        public void Dispose()
        {
            if (inner is StatsService svc)
            {
                try { svc.ClearLocalStatsForOwner(modId); }
                catch { }
                return;
            }

            KeyValuePair<string, int>[] named;
            KeyValuePair<(uint EntityId, int StatId), int>[] numeric;
            lock (_gate)
            {
                named = [.. _namedPrev];
                numeric = [.. _numericPrev];
                _namedPrev.Clear();
                _numericPrev.Clear();
            }

            foreach (KeyValuePair<string, int> kv in named)
            {
                try { inner.SetLocalStat(kv.Key, kv.Value); }
                catch { }
            }

            foreach (KeyValuePair<(uint EntityId, int StatId), int> kv in numeric)
            {
                try { inner.SetLocalStat(kv.Key.EntityId, kv.Key.StatId, kv.Value); }
                catch { }
            }
        }
    }

    private sealed record ControlTarget(ICustomUiControl Control, ClientModLoader Loader, LoadedClientMod Owner);

    private class FaultIsolatedCustomUiControlProxy(
        ConditionalWeakTable<IFaultIsolatedUiControl, ControlTarget> targets) : IFaultIsolatedUiControl
    {
        private ControlTarget? Target => targets.TryGetValue(this, out var target) ? target : null;
        public string ControlTypeName => Target?.Control.ControlTypeName ?? string.Empty;

        protected bool Invoke(Action<ICustomUiControl> callback, bool destroying = false)
        {
            var target = Target;
            return target is not null && target.Loader.ExecuteControlCallback(
                target.Owner, target.Control, callback, destroying);
        }

        public bool TryInitialize(IUiControl hostControl)
        {
            // A factory can itself return an instance from another tracked registration.
            bool initialized = false;
            return Invoke(c => initialized = IFaultIsolatedUiControl.Initialize(c, hostControl)) && initialized;
        }

        public void OnPropertyChanged(string propertyName, string value) =>
            Invoke(c => c.OnPropertyChanged(propertyName, value));

        public void OnFrame(float deltaSeconds) => Invoke(c => c.OnFrame(deltaSeconds));

        public void OnDestroy() => Invoke(static c => c.OnDestroy(), destroying: true);
    }

    private sealed class FaultIsolatedCustomUiDrawableProxy(
        ConditionalWeakTable<IFaultIsolatedUiControl, ControlTarget> targets)
        : FaultIsolatedCustomUiControlProxy(targets), ICustomUiDrawable
    {
        public void OnDraw(IUiDrawContext context) => Invoke(c => ((ICustomUiDrawable)c).OnDraw(context));
    }

    private sealed class TrackedGealBuiltinRegistry(IGealBuiltinRegistry inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IGealBuiltinRegistry
    {
        public IReadOnlyCollection<string> RegisteredNames => inner.RegisteredNames;

        public IDisposable Register(string name, Func<uint, GealArguments, GealValue> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable d = inner.Register(name, (objId, args) =>
            {
                GealValue result = GealValue.Null;
                loader.ExecuteFaultIsolated(modId, () => result = handler(objId, args));
                return result;
            });
            track(d);
            return d;
        }

        public IDisposable Register(string name, Action<uint, GealArguments> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable d = inner.Register(name, (objId, args) =>
                loader.ExecuteFaultIsolated(modId, () => handler(objId, args)));
            track(d);
            return d;
        }

        public bool IsRegistered(string name) => inner.IsRegistered(name);
        public GealInvocationResult Invoke(string name, uint objectId, params GealValue[] arguments) => inner.Invoke(name, objectId, arguments);
    }

    private sealed class TrackedUiControlRegistry(
        UiControlRegistry inner, ClientModLoader loader, LoadedClientMod owner, Action<IDisposable> track)
        : IUiControlRegistry, IDisposable
    {
        // A moved node can survive its mod's windows. Keep its callback target only
        // while both this load and the proxy are alive, even across repeated reloads.
        private readonly ConditionalWeakTable<IFaultIsolatedUiControl, ControlTarget> _targets = new();

        public IReadOnlyCollection<string> RegisteredControlTypes => inner.RegisteredControlTypes;

        public IDisposable Register<TControl>(string controlTypeName) where TControl : class, ICustomUiControl, new() =>
            Register(controlTypeName, static () => new TControl());

        public IDisposable Register(string controlTypeName, Func<ICustomUiControl> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            IDisposable d = inner.RegisterFactory(controlTypeName, () =>
            {
                ICustomUiControl? instance = null;
                if (!loader.ExecuteControlCallback(owner, factory, create => instance = create()) ||
                    instance is null) return null;

                lock (owner.SyncRoot)
                {
                    if (owner.IsUnloading || owner.IsDisabled || owner.ResourcesDisposed) return null;
                    IFaultIsolatedUiControl proxy = instance is ICustomUiDrawable
                        ? new FaultIsolatedCustomUiDrawableProxy(_targets)
                        : new FaultIsolatedCustomUiControlProxy(_targets);
                    _targets.Add(proxy, new ControlTarget(instance, loader, owner));
                    return proxy;
                }
            });
            track(d);
            return d;
        }

        public bool IsRegistered(string controlTypeName) => inner.IsRegistered(controlTypeName);
        public ICustomUiControl? CreateInstance(string controlTypeName) => inner.CreateInstance(controlTypeName);
        public void Dispose() => _targets.Clear();
    }

    private sealed class TrackedRulesetRegistry(IRulesetRegistry inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IRulesetRegistry
    {
        public IReadOnlyCollection<byte> RegisteredIds => inner.RegisteredIds;

        public IDisposable Register<TRuleset>() where TRuleset : class, IClientRuleset, new()
        {
            var probe = new TRuleset();
            return Register(probe.RulesetId, static () => new TRuleset());
        }

        public IDisposable Register(byte rulesetId, Func<IClientRuleset> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            IDisposable d = inner.Register(rulesetId, () => new FaultIsolatedRulesetProxy(factory(), loader, modId));
            track(d);
            return d;
        }

        public IDisposable RegisterNative<TRuleset>() where TRuleset : class, IClientRuleset, new()
        {
            var probe = new TRuleset();
            return RegisterNative(probe.RulesetId, static () => new TRuleset());
        }

        public IDisposable RegisterNative(byte rulesetId, Func<IClientRuleset> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);
            IDisposable d = inner.RegisterNative(rulesetId, () => new FaultIsolatedRulesetProxy(factory(), loader, modId));
            track(d);
            return d;
        }

        public bool IsRegistered(byte rulesetId) => inner.IsRegistered(rulesetId);
        public bool TryDispatchUpdate(byte rulesetId, ReadOnlySpan<byte> payload) => inner.TryDispatchUpdate(rulesetId, payload);
    }

    private sealed class TrackedOpcodeRegistry(IOpcodeRegistry inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IOpcodeRegistry
    {
        public IReadOnlyCollection<ushort> RegisteredOpcodes => inner.RegisteredOpcodes;

        public IDisposable RegisterHandler(ushort opcode, Action<ReadOnlyMemory<byte>> handler, string? groupName = null)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable d = inner.RegisterHandler(opcode, payload => loader.ExecuteFaultIsolated(modId, () => handler(payload)), groupName);
            track(d);
            return d;
        }

        public IDisposable RegisterGroup(ushort minOpcode, ushort maxOpcode, Action<ushort, ReadOnlyMemory<byte>> handler, string? groupName = null)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable d = inner.RegisterGroup(minOpcode, maxOpcode, (op, payload) => loader.ExecuteFaultIsolated(modId, () => handler(op, payload)), groupName);
            track(d);
            return d;
        }

        public IDisposable RegisterStreamHandler(ushort minOpcode, ushort maxOpcode, Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool> handler, string? groupName = null)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable d = inner.RegisterStreamHandler(
                minOpcode,
                maxOpcode,
                (op, stream, payload) =>
                {
                    bool handled = false;
                    loader.ExecuteFaultIsolated(modId, () => handled = handler(op, stream, payload));
                    return handled;
                },
                groupName);
            track(d);
            return d;
        }

        public bool IsRegistered(ushort opcode) => inner.IsRegistered(opcode);
        public bool TryDispatch(ushort opcode, ReadOnlyMemory<byte> payload) => inner.TryDispatch(opcode, payload);
    }

    private sealed class TrackedContentRegistry(IContentRegistry inner, Action<IDisposable> track) : IContentRegistry
    {
        public ContentRowMap? RowMap => inner.RowMap;
        public string? ContentRowMapDigest => inner.ContentRowMapDigest;
        public IReadOnlyList<DatRowDeclaration> DatRows => inner.DatRows;
        public IReadOnlyList<ItemBaseDeclaration> ItemBases => inner.ItemBases;
        public IReadOnlyList<WorldObjectDeclaration> WorldObjects => inner.WorldObjects;
        public IReadOnlyList<ObjectOverlayDeclaration> Overlays => inner.Overlays;
        public bool TryResolveRow(string tableName, string entryKey, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ContentRowEntry? entry) =>
            inner.TryResolveRow(tableName, entryKey, out entry);
        public IDisposable DeclareDatRow(DatRowDeclaration row) { IDisposable d = inner.DeclareDatRow(row); track(d); return d; }
        public IDisposable DeclareItemBase(ItemBaseDeclaration itemBase) { IDisposable d = inner.DeclareItemBase(itemBase); track(d); return d; }
        public IDisposable DeclareWorldObject(WorldObjectDeclaration worldObject) { IDisposable d = inner.DeclareWorldObject(worldObject); track(d); return d; }
        public IDisposable DeclareOverlay(ObjectOverlayDeclaration overlay) { IDisposable d = inner.DeclareOverlay(overlay); track(d); return d; }
        public uint ComputeDeterministicId(string modId, string entryKey) => inner.ComputeDeterministicId(modId, entryKey);
    }

    private sealed class TrackedScreensService(ScreensService inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IScreensService, IDisposable
    {
        private enum ScreenEventKind : byte { ScreenChanged, PreGameScreenChanged, ActiveStashTabChanged, LeagueOverlayFilled, HudChanged }

        private readonly List<(ScreenEventKind Kind, Delegate Original, Delegate Wrapped)> _subscriptions = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public PreGameScreen CurrentPreGameScreen => inner.CurrentPreGameScreen;
        public GamePanel ActivePanels => inner.ActivePanels;
        public bool IsPanelOpen(GamePanel panel) => inner.IsPanelOpen(panel);
        public IUiControl? GetPanelControl(GamePanel panel) => inner.GetPanelControl(panel);
        public StashTabInfo? ActiveStashTab => inner.ActiveStashTab;
        public IReadOnlyList<LeagueCardInfo> ActiveLeagueCards => inner.ActiveLeagueCards;
        public IReadOnlyList<ISlotAttachment> GetSlotAttachments(ScreenSlot slot) => inner.GetSlotAttachments(slot);
        public bool CloseAllPanels() => inner.CloseAllPanels();
        public bool OpenSplitStackDialog(uint inventoryId, uint itemId, uint maxStack, ushort flags = 0, ushort extra = 0) =>
            inner.OpenSplitStackDialog(inventoryId, itemId, maxStack, flags, extra);
        public bool SetInventoryCosmeticsTab(bool showCosmetics) => inner.SetInventoryCosmeticsTab(showCosmetics);

        public ISlotAttachment RegisterSlot(ScreenSlot slot, string id, string virtualUiPath, SlotAttachmentOptions? options = null)
        {
            ISlotAttachment attachment = inner.RegisterSlot(slot, id, virtualUiPath, options);
            track(attachment);
            return attachment;
        }

        public ISlotAttachment RegisterSlotButton(ScreenSlot slot, string id, string text, Action onClick, SlotAttachmentOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(onClick);
            ISlotAttachment attachment = inner.RegisterSlotButton(slot, id, text, () => loader.ExecuteFaultIsolated(modId, onClick), options);
            track(attachment);
            return attachment;
        }

        public ISlotAttachment RegisterSlotIconButton(
            ScreenSlot slot,
            string id,
            string normalSprite,
            Action onClick,
            string? hoverSprite = null,
            string? pressedSprite = null,
            SlotAttachmentOptions? options = null,
            Func<TooltipContent?>? tooltip = null)
        {
            ArgumentNullException.ThrowIfNull(onClick);
            Func<TooltipContent?>? wrappedTip = tooltip is null
                ? null
                : () =>
                {
                    TooltipContent? result = null;
                    loader.ExecuteFaultIsolated(modId, () => result = tooltip());
                    return result;
                };
            ISlotAttachment attachment = inner.RegisterSlotIconButton(
                slot,
                id,
                normalSprite,
                () => loader.ExecuteFaultIsolated(modId, onClick),
                hoverSprite,
                pressedSprite,
                options,
                wrappedTip);
            track(attachment);
            return attachment;
        }

        public IDisposable SuppressHudIconBar(string reason)
        {
            IDisposable token = inner.SuppressHudIconBar(string.IsNullOrWhiteSpace(reason) ? modId : $"{modId}:{reason.Trim()}");
            track(token);
            return token;
        }

        public bool TryGetSlotBounds(ScreenSlot slot, out UiRect bounds) => inner.TryGetSlotBounds(slot, out bounds);

        public bool TryGetPanelExteriorBounds(GamePanel panel, out UiRect bounds) => inner.TryGetPanelExteriorBounds(panel, out bounds);

        public IHudMenuEntry RegisterHudMenuEntry(string id, string label, string sprite, Action onClick, string? hoverSprite = null, string? pressedSprite = null)
        {
            ArgumentNullException.ThrowIfNull(onClick);
            IHudMenuEntry entry = inner.RegisterHudMenuEntryForMod(modId, id, label, sprite, () => loader.ExecuteFaultIsolated(modId, onClick), hoverSprite, pressedSprite);
            track(entry);
            return entry;
        }

        public ILeagueModeRegistration RegisterLeagueCardMode(LeagueModeCheckboxOptions options, Action<string, bool>? onChanged = null)
        {
            Action<string, bool>? wrapped = onChanged is null
                ? null
                : (leagueId, isChecked) => loader.ExecuteFaultIsolated(modId, () => onChanged(leagueId, isChecked));
            ILeagueModeRegistration reg = inner.RegisterLeagueCardMode(options, wrapped);
            track(reg);
            return reg;
        }

        public ISlotAttachment AttachToControl(nint parentHandle, string virtualUiPath, string? id = null, float x = 0f, float y = 0f)
        {
            ISlotAttachment attachment = inner.AttachToControl(parentHandle, virtualUiPath, id, x, y);
            track(attachment);
            return attachment;
        }

        public event Action<ScreenChangedEventArgs>? ScreenChanged
        {
            add
            {
                if (value is null) return;
                Action<ScreenChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((ScreenEventKind.ScreenChanged, value, wrapped));
                }

                inner.ScreenChanged += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(ScreenEventKind.ScreenChanged, value) is Action<ScreenChangedEventArgs> wrapped)
                {
                    inner.ScreenChanged -= wrapped;
                }
            }
        }

        public event Action<PreGameScreenChangedEventArgs>? PreGameScreenChanged
        {
            add
            {
                if (value is null) return;
                Action<PreGameScreenChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((ScreenEventKind.PreGameScreenChanged, value, wrapped));
                }

                inner.PreGameScreenChanged += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(ScreenEventKind.PreGameScreenChanged, value) is Action<PreGameScreenChangedEventArgs> wrapped)
                {
                    inner.PreGameScreenChanged -= wrapped;
                }
            }
        }

        public event Action<ActiveStashTabChangedEventArgs>? ActiveStashTabChanged
        {
            add
            {
                if (value is null) return;
                Action<ActiveStashTabChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((ScreenEventKind.ActiveStashTabChanged, value, wrapped));
                }

                inner.ActiveStashTabChanged += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(ScreenEventKind.ActiveStashTabChanged, value) is Action<ActiveStashTabChangedEventArgs> wrapped)
                {
                    inner.ActiveStashTabChanged -= wrapped;
                }
            }
        }

        public event Action<LeagueOverlayFilledEventArgs>? LeagueOverlayFilled
        {
            add
            {
                if (value is null) return;
                Action<LeagueOverlayFilledEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((ScreenEventKind.LeagueOverlayFilled, value, wrapped));
                }

                inner.LeagueOverlayFilled += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(ScreenEventKind.LeagueOverlayFilled, value) is Action<LeagueOverlayFilledEventArgs> wrapped)
                {
                    inner.LeagueOverlayFilled -= wrapped;
                }
            }
        }

        public event Action<HudChangedEventArgs>? HudChanged
        {
            add
            {
                if (value is null) return;
                Action<HudChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((ScreenEventKind.HudChanged, value, wrapped));
                }

                inner.HudChanged += wrapped;
            }
            remove
            {
                if (value is null) return;
                if (RemoveSubscription(ScreenEventKind.HudChanged, value) is Action<HudChangedEventArgs> wrapped)
                {
                    inner.HudChanged -= wrapped;
                }
            }
        }

        private Delegate? RemoveSubscription(ScreenEventKind kind, Delegate original)
        {
            lock (_gate)
            {
                for (int i = _subscriptions.Count - 1; i >= 0; i--)
                {
                    var entry = _subscriptions[i];
                    if (entry.Kind == kind && entry.Original.Equals(original))
                    {
                        _subscriptions.RemoveAt(i);
                        return entry.Wrapped;
                    }
                }
            }

            return null;
        }

        public void Dispose()
        {
            (ScreenEventKind Kind, Delegate Original, Delegate Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _subscriptions];
                _subscriptions.Clear();
            }

            foreach (var entry in snapshot)
            {
                switch (entry.Kind)
                {
                    case ScreenEventKind.ScreenChanged:
                        inner.ScreenChanged -= (Action<ScreenChangedEventArgs>)entry.Wrapped;
                        break;
                    case ScreenEventKind.PreGameScreenChanged:
                        inner.PreGameScreenChanged -= (Action<PreGameScreenChangedEventArgs>)entry.Wrapped;
                        break;
                    case ScreenEventKind.ActiveStashTabChanged:
                        inner.ActiveStashTabChanged -= (Action<ActiveStashTabChangedEventArgs>)entry.Wrapped;
                        break;
                    case ScreenEventKind.LeagueOverlayFilled:
                        inner.LeagueOverlayFilled -= (Action<LeagueOverlayFilledEventArgs>)entry.Wrapped;
                        break;
                    case ScreenEventKind.HudChanged:
                        inner.HudChanged -= (Action<HudChangedEventArgs>)entry.Wrapped;
                        break;
                }
            }
        }
    }

    private sealed class TrackedInputService : IInputService
    {
        private readonly InputService _inner;
        private readonly ClientModLoader _loader;
        private readonly LoadedClientMod _mod;
        private readonly string _modId;
        private readonly Action<IDisposable> _track;

        public TrackedInputService(InputService inner, ClientModLoader loader, LoadedClientMod mod, Action<IDisposable> track)
        {
            _inner = inner;
            _loader = loader;
            _mod = mod;
            _modId = mod.Manifest.Id;
            _track = track;
            var keybinds = new TrackedKeybindRegistry(inner.KeybindRegistry, loader, mod, track);
            track(keybinds);
            Keybinds = keybinds;
        }

        public bool IsTextInputFocused => _inner.IsTextInputFocused;
        public KeyModifiers ActiveModifiers => _inner.ActiveModifiers;
        public (int X, int Y) MousePosition => _inner.MousePosition;
        public IKeybindRegistry Keybinds { get; }
        public bool IsKeyDown(int virtualKey) => _inner.IsKeyDown(virtualKey);
        public bool IsMouseButtonDown(MouseButton button) => _inner.IsMouseButtonDown(button);

        public IDisposable OnKey(Action<KeyEventArgs> handler, int priority = 0, bool allowWhenTextInputFocused = false)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable sub = _inner.OnKey(args =>
            {
                long ts = Stopwatch.GetTimestamp();
                _loader.ExecuteFaultIsolated(_modId, () => handler(args));
                _mod.Profiler.RecordInput(Stopwatch.GetTimestamp() - ts);
            }, priority, allowWhenTextInputFocused);
            _track(sub);
            return sub;
        }

        public IDisposable OnMouse(Action<MouseEventArgs> handler, int priority = 0, bool allowWhenTextInputFocused = false)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable sub = _inner.OnMouse(args =>
            {
                long ts = Stopwatch.GetTimestamp();
                _loader.ExecuteFaultIsolated(_modId, () => handler(args));
                _mod.Profiler.RecordInput(Stopwatch.GetTimestamp() - ts);
            }, priority, allowWhenTextInputFocused);
            _track(sub);
            return sub;
        }

        public IDisposable OnChar(Action<CharEventArgs> handler, int priority = 0, bool allowWhenTextInputFocused = false)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable sub = _inner.OnChar(args =>
            {
                long ts = Stopwatch.GetTimestamp();
                _loader.ExecuteFaultIsolated(_modId, () => handler(args));
                _mod.Profiler.RecordInput(Stopwatch.GetTimestamp() - ts);
            }, priority, allowWhenTextInputFocused);
            _track(sub);
            return sub;
        }
    }

    private sealed class TrackedKeybindRegistry(KeybindRegistry inner, ClientModLoader loader, LoadedClientMod mod, Action<IDisposable> track) : IKeybindRegistry, IDisposable
    {
        private readonly string _modId = mod.Manifest.Id;
        private readonly List<(Action<KeybindConflict> Original, Action<KeybindConflict> Wrapped)> _conflictSubs = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public string ConfigPath => inner.ConfigPath;
        public IReadOnlyList<KeybindEntry> Entries => inner.Entries;
        public IReadOnlyList<KeybindConflict> Conflicts => inner.Conflicts;

        public IDisposable Register(
            string id,
            string displayName,
            KeyChord defaultChord,
            Action onTriggered,
            bool allowWhenTextInputFocused = false,
            bool suppressGameInput = false)
        {
            ArgumentNullException.ThrowIfNull(onTriggered);
            IDisposable sub = inner.RegisterForMod(
                _modId,
                id,
                displayName,
                defaultChord,
                () =>
                {
                    long ts = Stopwatch.GetTimestamp();
                    loader.ExecuteFaultIsolated(_modId, onTriggered);
                    mod.Profiler.RecordInput(Stopwatch.GetTimestamp() - ts);
                },
                allowWhenTextInputFocused,
                suppressGameInput);
            track(sub);
            return sub;
        }

        public IDisposable Register(
            string id,
            string displayName,
            KeyChord defaultChord,
            Func<bool> onTriggered,
            bool allowWhenTextInputFocused = false) =>
            Register(id, displayName, defaultChord, onTriggered, KeybindTriggerMode.Press, TimeSpan.Zero, allowWhenTextInputFocused);

        public IDisposable Register(
            string id,
            string displayName,
            KeyChord defaultChord,
            Func<bool> onTriggered,
            KeybindTriggerMode triggerMode,
            TimeSpan holdDuration = default,
            bool allowWhenTextInputFocused = false)
        {
            ArgumentNullException.ThrowIfNull(onTriggered);
            IDisposable sub = inner.RegisterForMod(
                _modId,
                id,
                displayName,
                defaultChord,
                () =>
                {
                    long ts = Stopwatch.GetTimestamp();
                    bool suppress = false;
                    loader.ExecuteFaultIsolated(_modId, () => suppress = onTriggered());
                    mod.Profiler.RecordInput(Stopwatch.GetTimestamp() - ts);
                    return suppress;
                },
                triggerMode,
                holdDuration,
                allowWhenTextInputFocused);
            track(sub);
            return sub;
        }

        public KeyChord? GetBinding(string id) => inner.GetBinding(id);
        public bool Rebind(string id, KeyChord newChord, out IReadOnlyList<KeybindConflict> conflicts) => inner.Rebind(id, newChord, out conflicts);
        public bool ResetBinding(string id) => inner.ResetBinding(id);
        public void Save() => inner.Save();
        public void Reload() => inner.Reload();

        public event Action<KeybindConflict>? ConflictDetected
        {
            add
            {
                if (value is null) return;
                Action<KeybindConflict> wrapped = c => loader.ExecuteFaultIsolated(_modId, () => value(c));
                lock (_gate)
                {
                    if (_disposed) return;
                    _conflictSubs.Add((value, wrapped));
                }

                inner.ConflictDetected += wrapped;
                bool detachNow = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _conflictSubs.Remove((value, wrapped));
                        detachNow = true;
                    }
                }

                if (detachNow) inner.ConflictDetected -= wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<KeybindConflict>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _conflictSubs.Count - 1; i >= 0; i--)
                    {
                        if (_conflictSubs[i].Original.Equals(value))
                        {
                            wrapped = _conflictSubs[i].Wrapped;
                            _conflictSubs.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null)
                {
                    inner.ConflictDetected -= wrapped;
                }
            }
        }

        public void Dispose()
        {
            (Action<KeybindConflict> Original, Action<KeybindConflict> Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _conflictSubs];
                _conflictSubs.Clear();
            }

            foreach (var item in snapshot)
            {
                inner.ConflictDetected -= item.Wrapped;
            }
        }
    }

    private sealed class TrackedHoverService(HoverService inner, ClientModLoader loader, string modId) : IHoverService, IDisposable
    {
        private readonly List<(Action<HoverChangedEventArgs> Original, Action<HoverChangedEventArgs> Wrapped)> _subscriptions = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public IUiControl? HoveredControl => inner.HoveredControl;
        public HoveredItemInfo? HoveredItem => inner.HoveredItem;
        public CursorItemInfo? CursorItem => inner.CursorItem;
        public HoveredItemInfo? RefreshHoveredItem() => inner.RefreshHoveredItem();
        public CursorItemInfo? RefreshCursorItem() => inner.RefreshCursorItem();

        public event Action<HoverChangedEventArgs>? HoverChanged
        {
            add
            {
                if (value is null) return;
                Action<HoverChangedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _subscriptions.Add((value, wrapped));
                }

                inner.HoverChanged += wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<HoverChangedEventArgs>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _subscriptions.Count - 1; i >= 0; i--)
                    {
                        if (_subscriptions[i].Original.Equals(value))
                        {
                            wrapped = _subscriptions[i].Wrapped;
                            _subscriptions.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null)
                {
                    inner.HoverChanged -= wrapped;
                }
            }
        }

        public void Dispose()
        {
            (Action<HoverChangedEventArgs> Original, Action<HoverChangedEventArgs> Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _subscriptions];
                _subscriptions.Clear();
            }

            foreach (var item in snapshot)
            {
                inner.HoverChanged -= item.Wrapped;
            }
        }
    }

    private sealed class TrackedToastService(ToastService inner, string modId) : IToastService, IDisposable
    {
        public IReadOnlyList<ToastMessage> ActiveToasts => inner.ActiveToasts;
        public int QueuedCount => inner.QueuedCount;
        public int MaxVisibleToasts { get => inner.MaxVisibleToasts; set => inner.MaxVisibleToasts = value; }
        public TimeSpan DefaultDuration { get => inner.DefaultDuration; set => inner.DefaultDuration = value; }

        public ulong Show(string title, string message, ToastSeverity severity = ToastSeverity.Info, TimeSpan? duration = null) =>
            inner.ShowForMod(modId, title, message, severity, duration);

        public bool Dismiss(ulong toastId) => inner.Dismiss(toastId);
        public void Clear() => inner.ClearForMod(modId);
        public void Dispose() => inner.ClearForMod(modId);
    }

    private sealed class TrackedPreGameService(PreGameService inner, ClientModLoader loader, string modId) : IPreGameService, IDisposable
    {
        private readonly List<(Action<CharacterCreateContext> Original, Action<CharacterCreateContext> Wrapped)> _creatingSubs = [];
        private readonly List<(Action<CharacterCreatedEventArgs> Original, Action<CharacterCreatedEventArgs> Wrapped)> _createdSubs = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public event Action<CharacterCreateContext>? CharacterCreating
        {
            add
            {
                if (value is null) return;
                Action<CharacterCreateContext> wrapped = ctx => loader.ExecuteFaultIsolated(modId, () => value(ctx));
                lock (_gate)
                {
                    if (_disposed) return;
                    _creatingSubs.Add((value, wrapped));
                }

                inner.CharacterCreating += wrapped;
                bool detachNow = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _creatingSubs.Remove((value, wrapped));
                        detachNow = true;
                    }
                }

                if (detachNow) inner.CharacterCreating -= wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<CharacterCreateContext>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _creatingSubs.Count - 1; i >= 0; i--)
                    {
                        if (_creatingSubs[i].Original.Equals(value))
                        {
                            wrapped = _creatingSubs[i].Wrapped;
                            _creatingSubs.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null)
                {
                    inner.CharacterCreating -= wrapped;
                }
            }
        }

        public event Action<CharacterCreatedEventArgs>? CharacterCreated
        {
            add
            {
                if (value is null) return;
                Action<CharacterCreatedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _createdSubs.Add((value, wrapped));
                }

                inner.CharacterCreated += wrapped;
                bool detachNow = false;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _createdSubs.Remove((value, wrapped));
                        detachNow = true;
                    }
                }

                if (detachNow) inner.CharacterCreated -= wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<CharacterCreatedEventArgs>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _createdSubs.Count - 1; i >= 0; i--)
                    {
                        if (_createdSubs[i].Original.Equals(value))
                        {
                            wrapped = _createdSubs[i].Wrapped;
                            _createdSubs.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null)
                {
                    inner.CharacterCreated -= wrapped;
                }
            }
        }

        public void Dispose()
        {
            (Action<CharacterCreateContext> Original, Action<CharacterCreateContext> Wrapped)[] creating;
            (Action<CharacterCreatedEventArgs> Original, Action<CharacterCreatedEventArgs> Wrapped)[] created;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                creating = [.. _creatingSubs];
                created = [.. _createdSubs];
                _creatingSubs.Clear();
                _createdSubs.Clear();
            }

            foreach (var item in creating)
            {
                inner.CharacterCreating -= item.Wrapped;
            }

            foreach (var item in created)
            {
                inner.CharacterCreated -= item.Wrapped;
            }
        }
    }

    private sealed class TrackedItemFilterService(ItemFilterService inner, ClientModLoader loader, string modId) : IItemFilterService, IDisposable
    {
        private readonly List<(Action<ItemFilterReloadedEventArgs> Original, Action<ItemFilterReloadedEventArgs> Wrapped)> _reloadSubs = [];
        private readonly Lock _gate = new();
        private bool _disposed;

        public ItemFilterState GetState() => inner.GetState();
        public bool Reload() => inner.Reload();
        public bool IsWorldItemVisible(uint entityId) => inner.IsWorldItemVisible(entityId);
        public ItemFilterResult GetWorldItemResult(uint entityId) => inner.GetWorldItemResult(entityId);
        public IReadOnlyList<WorldEntitySnapshot> GetVisibleGroundItems(float? maxDistance = null) => inner.GetVisibleGroundItems(maxDistance);
        public ItemFilterResult EvaluateItem(uint entityId) => inner.EvaluateItem(entityId);
        public IReadOnlyList<ItemFilterEntry> ListInstalledFilters() => inner.ListInstalledFilters();
        public bool SelectFilter(string nameOrPath, uint filterKind = 1) => inner.SelectFilter(nameOrPath, filterKind);
        public ItemFilterResult ParseAndEvaluate(string filterText, uint entityId, out string? customSound) =>
            inner.ParseAndEvaluate(filterText, entityId, out customSound);
        public string? GetWorldItemCustomSound(uint entityId) => inner.GetWorldItemCustomSound(entityId);

        public event Action<ItemFilterReloadedEventArgs>? FilterReloaded
        {
            add
            {
                if (value is null) return;
                Action<ItemFilterReloadedEventArgs> wrapped = args => loader.ExecuteFaultIsolated(modId, () => value(args));
                lock (_gate)
                {
                    if (_disposed) return;
                    _reloadSubs.Add((value, wrapped));
                }

                inner.FilterReloaded += wrapped;
            }
            remove
            {
                if (value is null) return;
                Action<ItemFilterReloadedEventArgs>? wrapped = null;
                lock (_gate)
                {
                    for (int i = _reloadSubs.Count - 1; i >= 0; i--)
                    {
                        if (_reloadSubs[i].Original.Equals(value))
                        {
                            wrapped = _reloadSubs[i].Wrapped;
                            _reloadSubs.RemoveAt(i);
                            break;
                        }
                    }
                }

                if (wrapped is not null)
                {
                    inner.FilterReloaded -= wrapped;
                }
            }
        }

        public void Dispose()
        {
            (Action<ItemFilterReloadedEventArgs> Original, Action<ItemFilterReloadedEventArgs> Wrapped)[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = [.. _reloadSubs];
                _reloadSubs.Clear();
            }

            foreach (var item in snapshot)
            {
                inner.FilterReloaded -= item.Wrapped;
            }
        }
    }

    private sealed class TrackedCameraService(CameraService inner, string modId) : ICameraService, IDisposable
    {
        private bool _disposed;

        public CameraState GetState() => inner.GetState();

        public bool TryWorldToScreen(float worldX, float worldY, float worldZ, out float screenX, out float screenY) =>
            inner.TryWorldToScreen(worldX, worldY, worldZ, out screenX, out screenY);

        public bool TryWorldToUiPosition(float worldX, float worldY, float worldZ, out float uiX, out float uiY) =>
            inner.TryWorldToUiPosition(worldX, worldY, worldZ, out uiX, out uiY);

        public bool TryClientPixelsToVirtualUi(float clientX, float clientY, out float uiX, out float uiY) =>
            inner.TryClientPixelsToVirtualUi(clientX, clientY, out uiX, out uiY);

        public bool TryVirtualUiToClientPixels(float uiX, float uiY, out float clientX, out float clientY) =>
            inner.TryVirtualUiToClientPixels(uiX, uiY, out clientX, out clientY);

        public bool TryClientPixelsToSwapchain(float clientX, float clientY, out float swapX, out float swapY) =>
            inner.TryClientPixelsToSwapchain(clientX, clientY, out swapX, out swapY);

        public CameraStateEx GetStateEx() => inner.GetStateEx();

        public void SetOverrides(CameraOverrides? overrides)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            inner.SetOverridesForOwner(modId, overrides);
        }

        public bool TryScreenToWorld(float screenX, float screenY, out WorldPosition3D worldPosition, out int gridX, out int gridY) =>
            inner.TryScreenToWorld(screenX, screenY, out worldPosition, out gridX, out gridY);

        public void SetZoomOverride(float? zoomOverride)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            inner.SetZoomOverrideForOwner(modId, zoomOverride);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, true))
            {
                return;
            }

            inner.ClearZoomOverrideForOwner(modId);
            inner.ClearOverridesForOwner(modId);
        }
    }

    private sealed class TrackedTooltipService(TooltipService inner, ClientModLoader loader, string modId, Action<IDisposable> track) : ITooltipService, IDisposable
    {
        private bool _disposed;

        public bool IsCustomTooltipVisible => inner.IsCustomTooltipVisible;
        public TooltipContent? ActiveCustomTooltip => inner.ActiveCustomTooltip;
        public (float X, float Y) CustomTooltipPosition => inner.CustomTooltipPosition;

        public IDisposable RegisterItemTooltipAugmenter(Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> augmenter, int priority = 0) =>
            RegisterItemTooltipAugmenter(augmenter, TooltipAugmentMode.Append, priority);

        public IDisposable RegisterItemTooltipAugmenter(
            Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> augmenter,
            TooltipAugmentMode mode,
            int priority = 0)
        {
            ArgumentNullException.ThrowIfNull(augmenter);
            IDisposable sub = inner.RegisterItemTooltipAugmenter(ctx =>
            {
                IReadOnlyList<TooltipSection> sections = [];
                loader.ExecuteFaultIsolated(modId, () => sections = augmenter(ctx) ?? []);
                return sections;
            }, mode, priority);
            track(sub);
            return sub;
        }

        public void ShowTooltip(TooltipContent content, float screenX, float screenY)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            inner.ShowTooltipForMod(modId, content, screenX, screenY);
        }

        public void HideTooltip() => inner.HideTooltipForMod(modId);

        public IDisposable AttachTooltip(IUiControl control, Func<TooltipContent?> contentProvider)
        {
            ArgumentNullException.ThrowIfNull(control);
            ArgumentNullException.ThrowIfNull(contentProvider);
            IDisposable sub = inner.AttachTooltipForMod(modId, control, () =>
            {
                TooltipContent? content = null;
                loader.ExecuteFaultIsolated(modId, () => content = contentProvider());
                return content;
            });
            track(sub);
            return sub;
        }

        public bool InvalidateHoveredItemTooltip() =>
            !Volatile.Read(ref _disposed) && inner.InvalidateHoveredItemTooltip();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, true))
            {
                return;
            }

            inner.HideTooltipForMod(modId);
        }
    }

    private sealed class TrackedStashAffinityService(StashAffinityService inner, ClientModLoader loader, string modId, Action<IDisposable> track) : IStashAffinityService
    {
        public IDisposable RegisterRoute(string id, Func<StashAffinityItemContext, StashAffinityRoute?> router, int priority = 0)
        {
            ArgumentNullException.ThrowIfNull(router);
            IDisposable sub = inner.RegisterRoute(id, ctx =>
            {
                StashAffinityRoute? route = null;
                loader.ExecuteFaultIsolated(modId, () => route = router(ctx));
                return route;
            }, priority);
            track(sub);
            return sub;
        }

        public IDisposable RegisterStockAffinityRule(string id, Func<StashAffinityItemContext, byte?> affinitySelector, int priority = 0)
        {
            ArgumentNullException.ThrowIfNull(affinitySelector);
            IDisposable sub = inner.RegisterStockAffinityRule(id, ctx =>
            {
                byte? bit = null;
                loader.ExecuteFaultIsolated(modId, () => bit = affinitySelector(ctx));
                return bit;
            }, priority);
            track(sub);
            return sub;
        }

        public IReadOnlyList<StashAffinityRoute> EvaluateRoutes(StashAffinityItemContext context) => inner.EvaluateRoutes(context);
        public uint EvaluateStockAffinityMask(StashAffinityItemContext context) => inner.EvaluateStockAffinityMask(context);
    }

    private sealed class TrackedStackExtensionService(StackExtensionService inner, string modId) : IStackExtensionService, IDisposable
    {
        private bool _disposed;

        public bool IsExtendedU32StacksEnabled => inner.IsExtendedU32StacksEnabled;
        public bool IsFormatMillionsEnabled => inner.IsFormatMillionsEnabled;

        public void SetExtendedU32StacksEnabled(bool enabled)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            inner.SetExtendedU32StacksEnabledForOwner(modId, enabled);
        }

        public void SetFormatMillionsEnabled(bool enabled)
        {
            if (Volatile.Read(ref _disposed))
            {
                return;
            }

            inner.SetFormatMillionsEnabledForOwner(modId, enabled);
        }

        public bool SetEntityStackOverride(uint entityId, uint stackSize)
        {
            if (Volatile.Read(ref _disposed))
            {
                return false;
            }

            return inner.SetEntityStackOverrideForOwner(modId, entityId, stackSize);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, true))
            {
                return;
            }

            inner.ClearForOwner(modId);
        }
    }

    internal sealed class TrackedOverlayService(
        OverlayService inner,
        ClientModLoader loader,
        LoadedClientMod mod,
        Action<IDisposable> track)
        : IOverlayService, IDisposable
    {
        private readonly string _modId = mod.Manifest.Id;
        private readonly List<OverlayTextureHandle> _ownedTextures = [];
        private readonly List<OverlayFontHandle> _ownedFonts = [];
        private readonly Lock _texGate = new();
        private readonly List<(Action<bool> Orig, Action<bool> Wrapped)> _visHandlers = [];
        private readonly List<(Action Orig, Action Wrapped)> _snapHandlers = [];
        private readonly List<(Action<OverlayShortcut> Orig, Action<OverlayShortcut> Wrapped)> _scHandlers = [];
        private readonly List<(Action<ushort> Orig, Action<ushort> Wrapped)> _ptHandlers = [];
        private readonly List<(Action<ushort> Orig, Action<ushort> Wrapped)> _capHandlers = [];
        private readonly List<(Action Orig, Action Wrapped)> _texInvHandlers = [];
        private bool _disposed;

        public bool IsAvailable => inner.IsAvailable;
        public bool IsVisible { get => inner.IsVisible; set => inner.IsVisible = value; }
        public OverlayConfig Config => inner.Config;
        public IReadOnlyList<OverlayRegisteredTab> RegisteredTabs => inner.RegisteredTabs;
        public int ControlPort => inner.ControlPort;

        public event Action<bool>? VisibilityChanged
        {
            add
            {
                if (value is null) return;
                Action<bool> w = v => loader.ExecuteFaultIsolated(_modId, () => value(v));
                lock (_texGate)
                {
                    if (_disposed) return;
                    _visHandlers.Add((value, w));
                    inner.VisibilityChanged += w;
                }
            }
            remove
            {
                if (value is null) return;
                lock (_texGate)
                {
                    int idx = _visHandlers.FindIndex(x => x.Orig == value);
                    if (idx >= 0) { inner.VisibilityChanged -= _visHandlers[idx].Wrapped; _visHandlers.RemoveAt(idx); }
                }
            }
        }

        public event Action? SnapshotRequested
        {
            add
            {
                if (value is null) return;
                Action w = () => loader.ExecuteFaultIsolated(_modId, value);
                lock (_texGate)
                {
                    if (_disposed) return;
                    _snapHandlers.Add((value, w));
                    inner.SnapshotRequested += w;
                }
            }
            remove
            {
                if (value is null) return;
                lock (_texGate)
                {
                    int idx = _snapHandlers.FindIndex(x => x.Orig == value);
                    if (idx >= 0)
                    {
                        inner.SnapshotRequested -= _snapHandlers[idx].Wrapped;
                        _snapHandlers.RemoveAt(idx);
                    }
                }
            }
        }

        public event Action<OverlayShortcut>? ShortcutPressed
        {
            add
            {
                if (value is null) return;
                Action<OverlayShortcut> w = s => loader.ExecuteFaultIsolated(_modId, () => value(s));
                lock (_texGate)
                {
                    if (_disposed) return;
                    _scHandlers.Add((value, w));
                    inner.ShortcutPressed += w;
                }
            }
            remove
            {
                if (value is null) return;
                lock (_texGate)
                {
                    int idx = _scHandlers.FindIndex(x => x.Orig == value);
                    if (idx >= 0) { inner.ShortcutPressed -= _scHandlers[idx].Wrapped; _scHandlers.RemoveAt(idx); }
                }
            }
        }

        public event Action<ushort>? PassthroughHotkeyPressed
        {
            add
            {
                if (value is null) return;
                Action<ushort> w = vk => loader.ExecuteFaultIsolated(_modId, () => value(vk));
                lock (_texGate)
                {
                    if (_disposed) return;
                    _ptHandlers.Add((value, w));
                    inner.PassthroughHotkeyPressed += w;
                }
            }
            remove
            {
                if (value is null) return;
                lock (_texGate)
                {
                    int idx = _ptHandlers.FindIndex(x => x.Orig == value);
                    if (idx >= 0)
                    {
                        inner.PassthroughHotkeyPressed -= _ptHandlers[idx].Wrapped;
                        _ptHandlers.RemoveAt(idx);
                    }
                }
            }
        }

        public event Action<ushort>? HotkeyCaptured
        {
            add
            {
                if (value is null) return;
                Action<ushort> w = vk => loader.ExecuteFaultIsolated(_modId, () => value(vk));
                lock (_texGate)
                {
                    if (_disposed) return;
                    _capHandlers.Add((value, w));
                    inner.HotkeyCaptured += w;
                }
            }
            remove
            {
                if (value is null) return;
                lock (_texGate)
                {
                    int idx = _capHandlers.FindIndex(x => x.Orig == value);
                    if (idx >= 0) { inner.HotkeyCaptured -= _capHandlers[idx].Wrapped; _capHandlers.RemoveAt(idx); }
                }
            }
        }

        public event Action? TexturesInvalidated
        {
            add
            {
                if (value is null) return;
                Action w = () => loader.ExecuteFaultIsolated(_modId, value);
                lock (_texGate)
                {
                    if (_disposed) return;
                    _texInvHandlers.Add((value, w));
                    inner.TexturesInvalidated += w;
                }
            }
            remove
            {
                if (value is null) return;
                lock (_texGate)
                {
                    int idx = _texInvHandlers.FindIndex(x => x.Orig == value);
                    if (idx >= 0)
                    {
                        inner.TexturesInvalidated -= _texInvHandlers[idx].Wrapped;
                        _texInvHandlers.RemoveAt(idx);
                    }
                }
            }
        }

        public OverlayState GetState() => inner.GetState();
        public void SetConfig(OverlayConfig config) => inner.SetConfig(config);

        public IDisposable RegisterRenderer(string id, Action<IOverlayDraw> onDraw, int priority = 0, bool drawWhenHidden = false)
        {
            ArgumentNullException.ThrowIfNull(onDraw);
            IDisposable sub = inner.RegisterRenderer(
                $"{_modId}:{id}",
                ui =>
                {
                    long ts = Stopwatch.GetTimestamp();
                    if (!loader.ExecuteFaultIsolated(_modId, () => onDraw(ui)))
                    {
                        OverlayService.MarkDrawFaulted(ui);
                    }

                    mod.Profiler.RecordOverlay(Stopwatch.GetTimestamp() - ts);
                },
                priority,
                drawWhenHidden);
            track(sub);
            return sub;
        }

        public IDisposable RegisterTab(OverlayTabDescriptor descriptor, Action<IOverlayDraw> onDraw)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            ArgumentNullException.ThrowIfNull(onDraw);
            OverlayTabDescriptor owned = descriptor with { OwnerModId = string.IsNullOrWhiteSpace(descriptor.OwnerModId) ? _modId : descriptor.OwnerModId };
            IDisposable sub = inner.RegisterTab(owned, ui =>
            {
                long ts = Stopwatch.GetTimestamp();
                if (!loader.ExecuteFaultIsolated(_modId, () => onDraw(ui)))
                {
                    OverlayService.MarkDrawFaulted(ui);
                }

                mod.Profiler.RecordOverlay(Stopwatch.GetTimestamp() - ts);
            });
            track(sub);
            return sub;
        }

        public OverlayTextureBudget GetTextureBudget() => inner.GetTextureBudgetForOwner(_modId);
        public OverlayFontBudget GetFontBudget() => inner.GetFontBudgetForOwner(_modId);

        public OverlayTextureHandle CreateOrUpdateTexture(
            uint width, uint height, ReadOnlySpan<byte> rgba32, OverlayTextureHandle existing = default)
        {
            if (Volatile.Read(ref _disposed)) return default;
            if (existing.IsValid)
            {
                bool owned;
                lock (_texGate) owned = _ownedTextures.Contains(existing);
                if (!owned)
                {
                    loader.LogWarn("overlay",
                        $"Mod '{_modId}' attempted to update unowned overlay texture {existing.Id}; request refused.");
                    return default;
                }
            }

            OverlayTextureHandle handle = inner.CreateOrUpdateTextureForOwner(_modId, width, height, rgba32, existing);
            return TrackOwnedTexture(handle);
        }

        public OverlayTextureHandle CreateTextureFromDds(
            ReadOnlySpan<byte> ddsBytes, OverlayTextureHandle existing = default)
        {
            if (Volatile.Read(ref _disposed)) return default;
            if (existing.IsValid)
            {
                bool owned;
                lock (_texGate) owned = _ownedTextures.Contains(existing);
                if (!owned)
                {
                    loader.LogWarn("overlay",
                        $"Mod '{_modId}' attempted to update unowned overlay texture {existing.Id}; request refused.");
                    return default;
                }
            }

            OverlayTextureHandle handle = inner.CreateTextureFromDdsForOwner(_modId, ddsBytes, existing);
            return TrackOwnedTexture(handle);
        }

        public OverlayTextureHandle CreateTextureFromPng(
            ReadOnlySpan<byte> pngBytes, OverlayTextureHandle existing = default)
        {
            if (Volatile.Read(ref _disposed)) return default;
            if (existing.IsValid)
            {
                bool owned;
                lock (_texGate) owned = _ownedTextures.Contains(existing);
                if (!owned)
                {
                    loader.LogWarn("overlay",
                        $"Mod '{_modId}' attempted to update unowned overlay texture {existing.Id}; request refused.");
                    return default;
                }
            }

            OverlayTextureHandle handle = inner.CreateTextureFromPngForOwner(_modId, pngBytes, existing);
            return TrackOwnedTexture(handle);
        }

        public OverlayTextureHandle LoadGameTexture(string virtualPath)
        {
            if (Volatile.Read(ref _disposed)) return default;
            OverlayTextureHandle handle = inner.LoadGameTextureForOwner(_modId, virtualPath);
            if (!handle.IsValid) return default;
            bool releaseNow;
            lock (_texGate) releaseNow = _disposed;
            if (releaseNow)
            {
                inner.ReleaseGameTexturesForOwner(_modId, virtualPath);
                return default;
            }

            return handle;
        }

        public bool TryGetTextureSize(OverlayTextureHandle handle, out uint width, out uint height) =>
            inner.TryGetTextureSize(handle, out width, out height);

        public void InvalidateGameTextureCache(string? virtualPath = null) =>
            inner.ReleaseGameTexturesForOwner(_modId, virtualPath);

        public void DestroyTexture(OverlayTextureHandle handle)
        {
            if (!handle.IsValid) return;
            bool owned;
            lock (_texGate) owned = _ownedTextures.Remove(handle);
            if (!owned) return;
            inner.DestroyTextureForOwner(_modId, handle, enforceOwnership: true);
        }

        public OverlayFontHandle LoadFontFromBytes(
            ReadOnlySpan<byte> fontBytes,
            float sizePixels = 16f,
            OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
            bool mergeIntoPrevious = false,
            uint customRangeMin = 0,
            uint customRangeMax = 0)
        {
            if (Volatile.Read(ref _disposed)) return default;
            OverlayFontHandle handle = inner.LoadFontFromBytesForOwner(
                _modId, fontBytes, sizePixels, glyphRange, mergeIntoPrevious, customRangeMin, customRangeMax);
            return TrackOwnedFont(handle);
        }

        public OverlayFontHandle LoadFontFromFile(
            string path,
            float sizePixels = 16f,
            OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
            bool mergeIntoPrevious = false,
            uint customRangeMin = 0,
            uint customRangeMax = 0)
        {
            if (Volatile.Read(ref _disposed)) return default;
            OverlayFontHandle handle = inner.LoadFontFromFileForOwner(
                _modId, path, sizePixels, glyphRange, mergeIntoPrevious, customRangeMin, customRangeMax);
            return TrackOwnedFont(handle);
        }

        public void DestroyFont(OverlayFontHandle handle)
        {
            if (!handle.IsValid) return;
            bool owned;
            lock (_texGate) owned = _ownedFonts.Remove(handle);
            if (!owned) return;
            inner.DestroyFontForOwner(_modId, handle, enforceOwnership: true);
        }

        private OverlayTextureHandle TrackOwnedTexture(OverlayTextureHandle handle)
        {
            if (!handle.IsValid) return handle;
            bool destroyNow = false;
            lock (_texGate)
            {
                if (_disposed)
                {
                    destroyNow = true;
                }
                else if (!_ownedTextures.Contains(handle))
                {
                    _ownedTextures.Add(handle);
                }
            }

            if (destroyNow)
            {
                inner.DestroyTextureForOwner(_modId, handle, enforceOwnership: true);
                return default;
            }

            return handle;
        }

        private OverlayFontHandle TrackOwnedFont(OverlayFontHandle handle)
        {
            if (!handle.IsValid) return handle;
            bool destroyNow = false;
            lock (_texGate)
            {
                if (_disposed)
                {
                    destroyNow = true;
                }
                else if (!_ownedFonts.Contains(handle))
                {
                    _ownedFonts.Add(handle);
                }
            }

            if (destroyNow)
            {
                inner.DestroyFontForOwner(_modId, handle, enforceOwnership: true);
                return default;
            }

            return handle;
        }

        public Task<byte[]?> CaptureScreenshotPngAsync(bool includeOverlay = true, int timeoutMs = 3000, CancellationToken cancellationToken = default) =>
            inner.CaptureScreenshotPngAsync(includeOverlay, timeoutMs, cancellationToken);

        public IReadOnlyList<OverlayLogEntry> GetRecentLogs(int maxCount = 500) => inner.GetRecentLogs(maxCount);
        public bool SetWindowMode(OverlayWindowMode mode, int width = 0, int height = 0) => inner.SetWindowMode(mode, width, height);
        public bool SendSyntheticInput(OverlaySyntheticInputKind kind, uint code = 0, int x = 0, int y = 0, int delta = 0) =>
            inner.SendSyntheticInput(kind, code, x, y, delta);

        public IDisposable RegisterControlAction(string name, Func<string?, string> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable sub = inner.RegisterControlAction(name, req =>
            {
                string result = "{}";
                loader.ExecuteFaultIsolated(_modId, () => result = handler(req));
                return result;
            });
            track(sub);
            return sub;
        }

        public IDisposable RegisterControlAction(string modId, string name, Func<string?, string> handler)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modId);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(handler);
            IDisposable sub = inner.RegisterControlAction(modId, name, req =>
            {
                string result = "{}";
                loader.ExecuteFaultIsolated(_modId, () => result = handler(req));
                return result;
            });
            track(sub);
            return sub;
        }

        public bool TryInvokeControlAction(string name, string? requestJson, out string responseJson) =>
            inner.TryInvokeControlAction(name, requestJson, out responseJson);

        public IReadOnlyList<string> GetRegisteredControlActions() => inner.GetRegisteredControlActions();

        public IReadOnlyList<string> GetLoadedModSummaries() => inner.GetLoadedModSummaries();

        public void Dispose()
        {
            List<OverlayTextureHandle> texturesToDestroy;
            List<OverlayFontHandle> fontsToDestroy;
            lock (_texGate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var (_, w) in _visHandlers) inner.VisibilityChanged -= w;
                foreach (var (_, w) in _snapHandlers) inner.SnapshotRequested -= w;
                foreach (var (_, w) in _scHandlers) inner.ShortcutPressed -= w;
                foreach (var (_, w) in _ptHandlers) inner.PassthroughHotkeyPressed -= w;
                foreach (var (_, w) in _capHandlers) inner.HotkeyCaptured -= w;
                foreach (var (_, w) in _texInvHandlers) inner.TexturesInvalidated -= w;
                _visHandlers.Clear();
                _snapHandlers.Clear();
                _scHandlers.Clear();
                _ptHandlers.Clear();
                _capHandlers.Clear();
                _texInvHandlers.Clear();
                texturesToDestroy = [.. _ownedTextures];
                _ownedTextures.Clear();
                fontsToDestroy = [.. _ownedFonts];
                _ownedFonts.Clear();
            }

            foreach (OverlayTextureHandle h in texturesToDestroy)
            {
                inner.DestroyTextureForOwner(_modId, h, enforceOwnership: true);
            }

            foreach (OverlayFontHandle f in fontsToDestroy)
            {
                inner.DestroyFontForOwner(_modId, f, enforceOwnership: true);
            }
            inner.ReleaseGameTexturesForOwner(_modId, null);
        }
    }
}
