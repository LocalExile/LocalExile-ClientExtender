using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;

namespace LocalExile.Client.Host;

/// <summary>
/// Managed entry point invoked by the native shim's CoreCLR bootstrapper (<c>nm_bootstrap_managed_host</c>).
/// Matches the contract documented in <c>nativemods_abi.h</c> and <c>coreclr_bootstrap.cpp</c>:
/// <c>int LocalExile.Client.Host.NativeEntryPoint.Initialize(IntPtr abiTablePtr)</c>.
/// </summary>
public static class NativeEntryPoint
{
    private static readonly Lock Gate = new();
    private static readonly Lock LogGate = new();
    private static FileStream? s_logStream;
    private static string? s_logPath;

    private static AudioService.PlaybackSession PlaybackFor(nint table) => new(table);

    /// <summary>Gets the active managed runtime booted via <see cref="Initialize"/>, if any.</summary>
    public static ClientHostRuntime? ActiveRuntime { get; private set; }

    /// <summary>
    /// Native bootstrap entry point invoked by <c>LocalExile.ClientHost.dll</c>.
    /// Configures file logging, discovers the matching 3.29 JSON address library, boots
    /// <see cref="ClientHostRuntime"/>, and auto-loads staged client mods.
    /// </summary>
    /// <param name="abiTablePtr">Pointer to a valid <c>nm_abi_table_t</c> structure.</param>
    /// <returns><c>0</c> (<see cref="NmStatus.Ok"/>) on success, or a negative <see cref="NmStatus"/> error code.</returns>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int Initialize(nint abiTablePtr)
    {
        return InitializeForNativeHost(abiTablePtr);
    }

    /// <summary>
    /// Native-callable diagnostic query returning active managed host counts (loaded mods,
    /// processed frame ticks, and resolved address-library symbols).
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int GetDiagnostics(int* outLoadedMods, long* outFrameCount, int* outAddressSymbols)
    {
        lock (Gate)
        {
            if (ActiveRuntime is null)
            {
                return (int)NmStatus.ErrNotInitialized;
            }

            if (outLoadedMods is not null)
            {
                *outLoadedMods = ActiveRuntime.Loader.LoadedMods.Count;
            }

            if (outFrameCount is not null)
            {
                *outFrameCount = ActiveRuntime.FrameCount;
            }

            if (outAddressSymbols is not null)
            {
                *outAddressSymbols = ActiveRuntime.Addresses.Entries.Count;
            }

            return (int)NmStatus.Ok;
        }
    }

    /// <summary>Native-callable shutdown helper mirroring <see cref="Shutdown"/>.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static int ShutdownNative()
    {
        Shutdown();
        return (int)NmStatus.Ok;
    }

    /// <summary>
    /// Managed-callable entry point mirroring <see cref="Initialize"/> (used for testing and direct host activation).
    /// </summary>
    public static int InitializeManaged(nint abiTablePtr, ClientHostOptions? options = null)
    {
        if (abiTablePtr == nint.Zero)
        {
            return (int)NmStatus.ErrInvalidArg;
        }

        try
        {
            unsafe
            {
                NmAbiTable* table = (NmAbiTable*)abiTablePtr;
                if (table->StructSize < (uint)sizeof(NmAbiTable) || table->AbiVersion != NativeShimConstants.AbiVersion)
                {
                    return (int)NmStatus.ErrInvalidArg;
                }
            }

            lock (Gate)
            {
                ActiveRuntime?.Dispose();
                CloseLogStream();
                var bridge = new NativeShimBridge(abiTablePtr);
                var runtime = new ClientHostRuntime(bridge, options, PlaybackFor(abiTablePtr));
                runtime.Start();
                ActiveRuntime = runtime;
                return (int)NmStatus.Ok;
            }
        }
        catch
        {
            return (int)NmStatus.ErrRuntimeBootFailed;
        }
    }

    /// <summary>Shuts down the active managed host runtime if one was booted.</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            ActiveRuntime?.Dispose();
            ActiveRuntime = null;
            CloseLogStream();
        }
    }

    private static void CloseLogStream()
    {
        lock (LogGate)
        {
            try
            {
                s_logStream?.Dispose();
            }
            catch
            {
                // Best-effort log stream cleanup on shutdown.
            }
            finally
            {
                s_logStream = null;
                s_logPath = null;
            }
        }
    }

    private static string FormatLogLine(string level, string source, string message) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "[MANAGED] [{0}] [{1}] {2}{3}",
            level,
            source,
            message,
            Environment.NewLine);

    private static void WriteLogLine(string logPath, bool logToConsole, string level, string source, string message)
    {
        string line = FormatLogLine(level, source, message);

        lock (LogGate)
        {
            try
            {
                if (s_logStream is not null &&
                    !string.Equals(
                        s_logPath,
                        logPath,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    try { s_logStream.Dispose(); } catch { }
                    s_logStream = null;
                    s_logPath = null;
                }

                // One open stream: opening and closing the file per line (and the virus scan on close) cost ms on the game thread.
                s_logStream ??= new FileStream(
                    logPath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite,
                    bufferSize: 1);
                s_logPath = logPath;
                byte[] utf8 = Encoding.UTF8.GetBytes(line);
                s_logStream.Write(utf8, 0, utf8.Length);
            }
            catch
            {
                // Logging must never break native host bootstrap.
                try
                {
                    s_logStream?.Dispose();
                }
                catch
                {
                    // Best-effort log stream cleanup on write failure.
                }
                finally
                {
                    s_logStream = null;
                    s_logPath = null;
                }
            }

            if (logToConsole)
            {
                Console.Write(line);
            }
        }
    }

    internal static void WriteLog(string message)
    {
        string logPath = ResolveLogPath(ResolveHostDirectory());
        bool logToConsole = string.Equals(GetEnvAlias("LECE_LOG_CONSOLE", "NATIVEMODS_LOG_CONSOLE"), "1", StringComparison.Ordinal);
        WriteLogLine(logPath, logToConsole, "INFO", "managed", message);
    }

    internal static int InitializeForNativeHost(nint abiTablePtr)
    {
        string hostDir = ResolveHostDirectory();
        string logPath = ResolveLogPath(hostDir);
        bool logToConsole = string.Equals(GetEnvAlias("LECE_LOG_CONSOLE", "NATIVEMODS_LOG_CONSOLE"), "1", StringComparison.Ordinal);

        void WriteBootstrapRejectionLog(string message)
        {
            string line = FormatLogLine("ERROR", "bootstrap", message);
            lock (LogGate)
            {
                try
                {
                    using var stream = new FileStream(
                        logPath,
                        FileMode.Append,
                        FileAccess.Write,
                        FileShare.ReadWrite,
                        bufferSize: 1);
                    byte[] utf8 = Encoding.UTF8.GetBytes(line);
                    stream.Write(utf8, 0, utf8.Length);
                }
                catch
                {
                    // Logging must never break native host bootstrap.
                }

                if (logToConsole)
                {
                    Console.Write(line);
                }
            }
        }

        void WriteLog(string level, string source, string message) =>
            WriteLogLine(logPath, logToConsole, level, source, message);

        if (abiTablePtr == nint.Zero)
        {
            WriteBootstrapRejectionLog("NativeEntryPoint.Initialize received null abiTablePtr.");
            return (int)NmStatus.ErrInvalidArg;
        }

        try
        {
            unsafe
            {
                NmAbiTable* table = (NmAbiTable*)abiTablePtr;
                if (table->StructSize < (uint)sizeof(NmAbiTable) || table->AbiVersion != NativeShimConstants.AbiVersion)
                {
                    WriteBootstrapRejectionLog($"ABI mismatch: structSize={table->StructSize}, abiVersion=0x{table->AbiVersion:X8}.");
                    return (int)NmStatus.ErrInvalidArg;
                }
            }

            lock (Gate)
            {
                ActiveRuntime?.Dispose();
                CloseLogStream();
                var bridge = new NativeShimBridge(abiTablePtr);
                WriteLog("INFO", "bootstrap", $"NativeShimBridge attached (build={bridge.BuildVersion}, imageBase=0x{(ulong)bridge.ImageBase:X}, sha256={bridge.ExecutableSha256 ?? "<none>"}).");

                JsonAddressLibrary? addressLib = TryDiscoverAddressLibrary(hostDir, bridge, WriteLog);
                string modsDir = ResolveModsDirectory(hostDir);
                int ctlPort = 0;
                string? ctlPortRaw = GetEnvAlias("LECE_CTL_PORT", "NATIVEMODS_CTL_PORT");
                if (!string.IsNullOrWhiteSpace(ctlPortRaw) &&
                    int.TryParse(ctlPortRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) &&
                    parsedPort is >= 1 and <= 65535)
                {
                    ctlPort = parsedPort;
                }

                string? ctlToken = GetEnvAlias("LECE_CTL_TOKEN", "NATIVEMODS_CTL_TOKEN");
                string tokenDir = IsNestedHostDirectory(Path.GetFullPath(hostDir))
                    ? Path.GetFullPath(Path.Combine(hostDir, ".."))
                    : Path.GetFullPath(hostDir);

                string? hotReloadRaw = GetEnvAlias("LECE_HOT_RELOAD", "NATIVEMODS_HOT_RELOAD");
                bool enableHotReload = string.Equals(hotReloadRaw?.Trim(), "1", StringComparison.Ordinal)
                    || string.Equals(hotReloadRaw?.Trim(), "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(hotReloadRaw?.Trim(), "on", StringComparison.OrdinalIgnoreCase);

                var options = new ClientHostOptions
                {
                    AddressLibrary = addressLib,
                    ModsRootDirectory = modsDir,
                    LogSink = WriteLog,
                    ControlPort = ctlPort,
                    ControlToken = ctlToken,
                    ControlTokenDirectory = tokenDir,
                    EnableHotReload = enableHotReload,
                };

                var runtime = new ClientHostRuntime(bridge, options, PlaybackFor(abiTablePtr));
                runtime.Start();
                ActiveRuntime = runtime;

                bool enqueued = bridge.EnqueueGameThread(() =>
                {
                    try
                    {
                        lock (Gate)
                        {
                            if (!ReferenceEquals(ActiveRuntime, runtime) || runtime.IsDisposed)
                            {
                                return;
                            }

                            AutoLoadClientMods(hostDir, runtime, WriteLog);
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLog("ERROR", "loader", $"Client mod auto-load failed: {ex}");
                    }
                });
                if (!enqueued)
                {
                    WriteLog("ERROR", "loader", "Failed to enqueue client mod auto-load onto game thread queue.");
                }

                return (int)NmStatus.Ok;
            }
        }
        catch (Exception ex)
        {
            WriteLog("ERROR", "bootstrap", $"NativeEntryPoint.Initialize failed: {ex.GetType().Name}: {ex.Message}");
            return (int)NmStatus.ErrRuntimeBootFailed;
        }
    }

    private static string ResolveHostDirectory()
    {
        string? location = typeof(NativeEntryPoint).Assembly.Location;
        if (!string.IsNullOrWhiteSpace(location))
        {
            string? dir = Path.GetDirectoryName(location);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                return dir;
            }
        }

        return AppContext.BaseDirectory;
    }

    private static string? GetEnvAlias(string primary, string legacy)
    {
        string? value = Environment.GetEnvironmentVariable(primary);
        return !string.IsNullOrWhiteSpace(value) ? value : Environment.GetEnvironmentVariable(legacy);
    }

    private static string ResolveLogPath(string hostDir)
    {
        string? managedEnv = GetEnvAlias("LECE_MANAGED_LOG_PATH", "NATIVEMODS_MANAGED_LOG_PATH");
        if (!string.IsNullOrWhiteSpace(managedEnv))
        {
            return managedEnv;
        }

        string? sharedEnv = GetEnvAlias("LECE_LOG_PATH", "NATIVEMODS_LOG_PATH");
        if (!string.IsNullOrWhiteSpace(sharedEnv))
        {
            return sharedEnv;
        }

        return Path.Combine(hostDir, "nativemods-shim.log");
    }

    private static JsonAddressLibrary? TryDiscoverAddressLibrary(
        string hostDir,
        NativeShimBridge bridge,
        Action<string, string, string> log)
    {
        List<string> candidates = [];
        string? envDir = GetEnvAlias("LECE_ADDRESSES_DIR", "NATIVEMODS_ADDRESSES_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            candidates.Add(envDir);
        }

        candidates.Add(Path.Combine(hostDir, "addresses"));
        candidates.Add(Path.Combine(hostDir, "data", "addresses"));

        foreach (string dir in candidates)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            JsonAddressLibrary? loaded;
            try
            {
                loaded = LoadAddressLibraryFromDirectory(
                    dir, bridge.BuildVersion, bridge.NativeBuildId, bridge.ImageBase, bridge.ExecutableSha256, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log("WARN", "addresses", $"Failed to read address library directory '{dir}': {ex.Message}");
                continue;
            }
            if (loaded is not null)
            {
                log("INFO", "addresses", $"Loaded JsonAddressLibrary from '{dir}' (build={loaded.BuildVersion}, symbols={loaded.Entries.Count}, offsets={loaded.Offsets.Count}).");
                return loaded;
            }
        }

        log("INFO", "addresses", "No external JSON address library found; using embedded shim symbol table.");
        return null;
    }

    internal static JsonAddressLibrary? LoadAddressLibraryFromDirectory(
        string directory, string buildVersion, NmBuildId nativeBuildId, nint imageBase, string? executableSha256,
        Action<string, string, string>? log = null)
    {
        int? buildNumber = nativeBuildId switch
        {
            NmBuildId.Build3293c327984 => 327984,
            NmBuildId.Build3293c328126 => 328126,
            NmBuildId.Build3293d328228 => 328228,
            _ => null,
        };
        string? versionFile = ResolveAddressLibraryFilePath(directory, buildVersion, nativeBuildId);
        return JsonAddressLibrary.TryLoadMatchingFile(directory, executableSha256, imageBase, buildNumber, versionFile, log);
    }

    internal static string? ResolveAddressLibraryFilePath(
        string directory,
        string? buildVersion,
        NmBuildId nativeBuildId = NmBuildId.Unknown)
    {
        // Build 328126 (3.29.3.5 hotfix) shifts 24 data/vtable RVAs vs build 327984; never cross-load 3.29.3c.json.
        if (nativeBuildId == NmBuildId.Build3293c328126)
        {
            string hotfix = Path.Combine(directory, "3.29.3c-328126.json");
            return File.Exists(hotfix) ? hotfix : null;
        }

        if (!string.IsNullOrWhiteSpace(buildVersion))
        {
            string exact = Path.Combine(directory, $"{buildVersion}.json");
            if (File.Exists(exact))
            {
                return exact;
            }
        }

        // Never cross-load 3.29.3d.json for another real game build such as 3.29.3c.
        if (string.Equals(buildVersion, "synthetic", StringComparison.OrdinalIgnoreCase))
        {
            string synth = Path.Combine(directory, "3.29.3d.json");
            if (File.Exists(synth))
            {
                return synth;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the active client mods directory using <c>LECE_MODS_DIR</c> / <c>NATIVEMODS_MODS_DIR</c> when set, or probing
    /// the self-contained client <c>Mods/</c> folder beside the game client first:
    /// <list type="number">
    /// <item><description><c>&lt;hostDir&gt;/Mods</c> (flat client layout where <c>LocalExile.Client.Host.dll</c> sits directly inside <c>Client/</c>)</description></item>
    /// <item><description><c>&lt;hostDir&gt;/../Mods</c> (Waypoint / release layout <c>Client/nativemods-host/</c> → <c>Client/Mods/</c>; skips server <c>Mods/Binaries/</c> roots)</description></item>
    /// <item><description>Legacy fallbacks: <c>&lt;hostDir&gt;/Mods/Client</c>, <c>&lt;hostDir&gt;/../Mods/Client</c>, and <c>&lt;hostDir&gt;/../../Mods/Client</c></description></item>
    /// </list>
    /// </summary>
    public static string ResolveModsDirectory(string hostDir, string? envModsDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostDir);

        string? configured = envModsDir ?? GetEnvAlias("LECE_MODS_DIR", "NATIVEMODS_MODS_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        string fullHostDir = Path.GetFullPath(hostDir);
        string direct = Path.Combine(fullHostDir, "Mods");
        if (Directory.Exists(direct))
        {
            return IsLegacyClientBucket(direct)
                ? Path.Combine(direct, "Client")
                : direct;
        }

        string sibling = Path.GetFullPath(Path.Combine(fullHostDir, "..", "Mods"));
        if (Directory.Exists(sibling))
        {
            if (IsServerModsRoot(sibling))
            {
                string legacySiblingClient = Path.Combine(sibling, "Client");
                if (Directory.Exists(legacySiblingClient))
                {
                    return legacySiblingClient;
                }
            }
            else if (IsLegacyClientBucket(sibling))
            {
                return Path.Combine(sibling, "Client");
            }
            else
            {
                return sibling;
            }
        }

        string legacyParent = Path.GetFullPath(Path.Combine(fullHostDir, "..", "Mods", "Client"));
        if (Directory.Exists(legacyParent))
        {
            return legacyParent;
        }

        string legacyWaypointRoot = Path.GetFullPath(Path.Combine(fullHostDir, "..", "..", "Mods", "Client"));
        if (Directory.Exists(legacyWaypointRoot))
        {
            return legacyWaypointRoot;
        }

        return IsNestedHostDirectory(fullHostDir) ? sibling : direct;
    }

    private static bool IsServerModsRoot(string modsDir)
    {
        string binariesDir = Path.Combine(modsDir, "Binaries");
        return Directory.Exists(binariesDir) && !File.Exists(Path.Combine(binariesDir, "mod.json"));
    }

    private static bool IsLegacyClientBucket(string modsDir)
    {
        string clientSubdir = Path.Combine(modsDir, "Client");
        if (!Directory.Exists(clientSubdir) || File.Exists(Path.Combine(clientSubdir, "mod.json")))
        {
            return false;
        }

        if (Directory.Exists(Path.Combine(modsDir, ".merged-cache")))
        {
            return false;
        }

        try
        {
            foreach (string sub in Directory.EnumerateDirectories(modsDir))
            {
                if (File.Exists(Path.Combine(sub, "mod.json")))
                {
                    return false;
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return true;
    }

    private static bool IsNestedHostDirectory(string fullHostDir)
    {
        string trimmed = fullHostDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string folderName = Path.GetFileName(trimmed);
        if (string.Equals(folderName, "nativemods-host", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(folderName, "host", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? parent = Path.GetDirectoryName(trimmed);
        if (string.IsNullOrWhiteSpace(parent))
        {
            return false;
        }

        return File.Exists(Path.Combine(parent, "LocalExile.ClientHost.dll"))
            || File.Exists(Path.Combine(parent, "Game.patched.exe"))
            || File.Exists(Path.Combine(parent, "Game.exe"));
    }

    private static void AutoLoadClientMods(
        string hostDir,
        ClientHostRuntime runtime,
        Action<string, string, string> log)
    {
        string modsDir = ResolveModsDirectory(hostDir);

        if (!Directory.Exists(modsDir))
        {
            log("INFO", "loader", $"Mods directory '{modsDir}' not found; skipping client mod auto-load.");
            return;
        }

        IReadOnlyList<ModLoadDiagnostic> results = runtime.Loader.LoadModsFromDirectory(modsDir);
        int loadedCount = 0;
        foreach (ModLoadDiagnostic diag in results)
        {
            if (diag.Status == ModLoadStatus.Loaded && diag.LoadedMod is { } mod)
            {
                loadedCount++;
                log("INFO", "loader", $"Loaded client mod '{mod.Manifest.Id}' v{mod.Manifest.Version} (gen={mod.Generation}, assembly='{Path.GetFileName(mod.AssemblyPath ?? "<data-only>")}', collectibleAlc={mod.LoadContext?.IsCollectible ?? false}).");
            }
            else if (diag.Status == ModLoadStatus.Disabled)
            {
                log("INFO", "loader", $"Skipped disabled client mod '{diag.ModId}' in '{diag.ModDirectory}'.");
            }
            else
            {
                log("ERROR", "loader", $"Failed to load client mod '{diag.ModId}' from '{diag.ModDirectory}' [{diag.Status}]: {diag.Message}");
            }
        }

        log("INFO", "loader", $"Client mod auto-load complete: {loadedCount} mod(s) loaded from '{modsDir}'.");
    }
}
