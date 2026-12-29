using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

[Collection("LeceCacheBridgeSerial")]
public sealed class WaypointInstallerAndExtenderTests
{
    private sealed class FakePePatcherBridge : IPePatcherBridge
    {
        public bool IsPatched { get; private set; }
        public string? PatchedHostDll { get; private set; }
        public byte[]? OriginalBytes { get; private set; }
        public bool FailNextPatch { get; set; }
        public Action? OnCheck { get; set; }

        public Task<PePatchResult> CheckAsync(string patchedExePath, CancellationToken ct = default)
        {
            OnCheck?.Invoke();
            if (!File.Exists(patchedExePath))
                return Task.FromResult(new PePatchResult(false, "Executable missing."));
            return Task.FromResult(new PePatchResult(true, "Valid 3.29.3d executable.", IsPatched, "3.29.3d",
                DualModPackageValidator.ComputeFileSha256(patchedExePath)));
        }

        public Task<PePatchResult> PatchAsync(string patchedExePath, string hostDllName, CancellationToken ct = default)
        {
            if (FailNextPatch)
                return Task.FromResult(new PePatchResult(false, "Simulated patch failure."));
            OriginalBytes ??= File.ReadAllBytes(patchedExePath);
            byte[] patched = [.. OriginalBytes, .. Encoding.ASCII.GetBytes($"\0IMPORT:{hostDllName}\0")];
            File.WriteAllBytes(patchedExePath, patched);
            IsPatched = true;
            PatchedHostDll = hostDllName;
            return Task.FromResult(new PePatchResult(true, "Patched successfully.", true, "3.29.3d",
                DualModPackageValidator.ComputeFileSha256(patchedExePath)));
        }

        public Task<PePatchResult> UnpatchAsync(string patchedExePath, CancellationToken ct = default)
        {
            if (OriginalBytes is not null)
                File.WriteAllBytes(patchedExePath, OriginalBytes);
            IsPatched = false;
            PatchedHostDll = null;
            return Task.FromResult(new PePatchResult(true, "Restored original bytes.", false, "3.29.3d",
                DualModPackageValidator.ComputeFileSha256(patchedExePath)));
        }

        public Task<PePatchResult> VerifyAsync(string patchedExePath, CancellationToken ct = default) =>
            Task.FromResult(new PePatchResult(true, IsPatched ? "Import entry verified." : "Not patched.", IsPatched, "3.29.3d"));
    }

    [Fact]
    public void Installer_FullInstallUpgradeUninstallLifecycle_EncodesOverlaysAndNeverTouchesStockClient()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "nm-install-test-" + Guid.NewGuid().ToString("N"));
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string pkgV1 = Path.Combine(workspace, "pkg-v1");
        string pkgV2 = Path.Combine(workspace, "pkg-v2");

        try
        {
            // Seed realistic LocalExile directory with stock Client/ files that MUST NEVER be modified
            string clientDir = Path.Combine(serverRoot, "Client");
            Directory.CreateDirectory(Path.Combine(clientDir, "Bundles2"));
            byte[] stockExeBytes = Encoding.UTF8.GetBytes("STOCK_GAME_EXE_3_29_3D");
            byte[] stockIndexBytes = Encoding.UTF8.GetBytes("STOCK_INDEX_BIN_BYTES");
            File.WriteAllBytes(Path.Combine(clientDir, "Game.exe"), stockExeBytes);
            File.WriteAllBytes(Path.Combine(clientDir, "Bundles2", "_.index.bin"), stockIndexBytes);

            // Build v1 dual-side mod package from real examples/DualMod.HarvestGarden
            CopyDirectory(Path.Combine(FindRepoRoot(), "examples", "DualMod.HarvestGarden"), pkgV1);
            File.WriteAllBytes(Path.Combine(pkgV1, "harvest-garden.dll"), "FAKE_SERVER_DLL_V1"u8.ToArray());
            File.WriteAllBytes(Path.Combine(pkgV1, "harvest-garden.Client.dll"), "FAKE_CLIENT_DLL_V1"u8.ToArray());

            var installer = new WaypointModInstaller();
            var options = new InstallOptions
            {
                CurrentSdkVersion = SemVer.Parse("0.1.0-poc"),
                PackClientBundle = true,
                DeployLooseOverlays = true
            };

            // 1. Install v1
            var reportV1 = installer.Install(pkgV1, serverRoot, options);
            Assert.True(reportV1.Succeeded, reportV1.ToHumanReadableSummary());
            Assert.False(reportV1.IsUpgrade);
            Assert.Equal("harvest-garden", reportV1.ModId);
            Assert.Equal("1.0.0", reportV1.Version);
            Assert.False(reportV1.RawAccessRequested);
            Assert.NotNull(reportV1.BundleFile);
            Assert.Contains("NativeMods Install Audit", reportV1.ToHumanReadableSummary());

            // Verify server deployment & mod-state.txt
            string serverModDir = Path.Combine(serverRoot, "Mods", "Binaries", "harvest-garden");
            Assert.True(File.Exists(Path.Combine(serverModDir, "mod.json")));
            Assert.True(File.Exists(Path.Combine(serverModDir, "harvest-garden.dll")));
            Assert.False(File.Exists(Path.Combine(serverModDir, "harvest-garden.Client.dll"))); // client DLL stays out of server dir
            var choices = WaypointModInstaller.ReadModStateChoices(Path.Combine(serverRoot, "Mods", "Binaries"));
            Assert.True(choices["harvest-garden"]);

            // Verify client deployment: UTF-16LE BOM CRLF loose overlay + deterministic verified bundle
            string clientModDir = Path.Combine(serverRoot, "Client", "Mods", "harvest-garden");
            Assert.True(File.Exists(Path.Combine(clientModDir, "harvest-garden.Client.dll")));
            string deployedUi = Path.Combine(clientModDir, "files", "metadata", "ui", "mods", "garden", "stockpile.ui");
            Assert.True(File.Exists(deployedUi));
            byte[] uiBytes = File.ReadAllBytes(deployedUi);
            Assert.Equal(0xFF, uiBytes[0]);
            Assert.Equal(0xFE, uiBytes[1]);
            string uiDecoded = Encoding.Unicode.GetString(uiBytes, 2, uiBytes.Length - 2);
            Assert.Contains("\r\n", uiDecoded);
            Assert.Contains("garden_stockpile_window", uiDecoded);

            string deployedBundle = Path.Combine(clientModDir, reportV1.BundleFile!);
            string deployedManifest = Path.Combine(clientModDir, "manifest.json");
            Assert.True(ModBundlePacker.Verify(deployedBundle, deployedManifest).IsValid);

            // Verify ledger recorded the mod
            var ledgerAfterV1 = WaypointModInstaller.ReadLedger(serverRoot);
            Assert.Single(ledgerAfterV1.Mods);
            Assert.Equal("1.0.0", ledgerAfterV1.Mods[0].Version);

            // 2. Upgrade to v1.1.0 with an additional stock replace and verify stale files are cleaned
            CopyDirectory(pkgV1, pkgV2);
            var v2Manifest = DualModManifest.LoadFromFile(Path.Combine(pkgV2, "mod.json")) with { Version = "1.1.0" };
            File.WriteAllText(Path.Combine(pkgV2, "mod.json"), v2Manifest.ToJson());
            File.WriteAllBytes(Path.Combine(pkgV2, "harvest-garden.dll"), "FAKE_SERVER_DLL_V2"u8.ToArray());

            var reportV2 = installer.Install(pkgV2, serverRoot, options);
            Assert.True(reportV2.Succeeded, reportV2.ToHumanReadableSummary());
            Assert.True(reportV2.IsUpgrade);
            Assert.Equal("1.0.0", reportV2.PreviousVersion);
            Assert.Equal("1.1.0", reportV2.Version);
            Assert.Equal("FAKE_SERVER_DLL_V2", File.ReadAllText(Path.Combine(serverModDir, "harvest-garden.dll")));

            // 3. Install conflicting second mod -> must be blocked and reported in InstallAuditReport
            string conflictingPkg = Path.Combine(workspace, "pkg-conflict");
            Directory.CreateDirectory(conflictingPkg);
            var conflictManifest = new DualModManifest
            {
                Id = "rival-garden",
                Name = "Rival Garden",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    CustomOpcodes = [new(1001, "RivalPlant")],
                    GealBuiltins = ["GardenRipen"]
                }
            };
            File.WriteAllText(Path.Combine(conflictingPkg, "mod.json"), conflictManifest.ToJson());

            var conflictReport = installer.Install(conflictingPkg, serverRoot, options);
            Assert.False(conflictReport.Succeeded);
            Assert.Equal(2, conflictReport.Conflicts.Count); // Opcode 1001 + GEAL GardenRipen
            Assert.Contains("Cross-Mod Conflicts (2)", conflictReport.ToHumanReadableSummary());

            // 4. Uninstall cleanly
            var uninstall = installer.Uninstall("harvest-garden", serverRoot);
            Assert.True(uninstall.Succeeded);
            Assert.True(uninstall.RemovedServerDir);
            Assert.True(uninstall.RemovedClientDir);
            Assert.False(Directory.Exists(serverModDir));
            Assert.False(Directory.Exists(clientModDir));
            Assert.Empty(WaypointModInstaller.ReadLedger(serverRoot).Mods);
            Assert.False(WaypointModInstaller.ReadModStateChoices(Path.Combine(serverRoot, "Mods", "Binaries")).ContainsKey("harvest-garden"));

            // Stock client files MUST remain byte-for-byte untouched!
            Assert.Equal(stockExeBytes, File.ReadAllBytes(Path.Combine(clientDir, "Game.exe")));
            Assert.Equal(stockIndexBytes, File.ReadAllBytes(Path.Combine(clientDir, "Bundles2", "_.index.bin")));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Installer_InstallsFromZipAndBlocksUnapprovedRawAccess()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "nm-zip-test-" + Guid.NewGuid().ToString("N"));
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string pkgDir = Path.Combine(workspace, "raw-mod");
        string zipPath = Path.Combine(workspace, "raw-mod-1.0.0.zip");
        Directory.CreateDirectory(pkgDir);

        try
        {
            var manifest = new DualModManifest
            {
                Id = "raw-mod",
                Name = "Raw Diagnostics",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    RawAccess = true,
                    RawAccessJustification = "Reads diagnostic frame timing struct for profiler overlay."
                }
            };
            File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());
            File.WriteAllBytes(Path.Combine(pkgDir, "raw-mod.dll"), "SERVER_DLL"u8.ToArray());

            ZipFile.CreateFromDirectory(pkgDir, zipPath, CompressionLevel.Optimal, includeBaseDirectory: true);

            var installer = new WaypointModInstaller();

            // Blocked by default safe posture (InstallOptions.AllowRawAccess defaults to false)
            var defaultOptions = new InstallOptions
            {
                CurrentSdkVersion = SemVer.Parse("0.1.0-poc")
            };
            Assert.False(defaultOptions.AllowRawAccess);
            var blocked = installer.InstallFromZip(zipPath, serverRoot, defaultOptions);
            Assert.False(blocked.Succeeded);
            Assert.True(blocked.RawAccessRequested);
            Assert.Contains("Raw Memory/Hook Access: YES", blocked.ToHumanReadableSummary());

            // Succeeds once player explicitly approves RawAccess
            var approved = installer.InstallFromZip(zipPath, serverRoot, new InstallOptions
            {
                CurrentSdkVersion = SemVer.Parse("0.1.0-poc"),
                AllowRawAccess = true
            });
            Assert.True(approved.Succeeded, approved.ToHumanReadableSummary());
            Assert.True(File.Exists(Path.Combine(serverRoot, "Mods", "Binaries", "raw-mod", "raw-mod.dll")));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Installer_RejectsDuplicateZipPayloadPaths()
    {
        string workspace = Directory.CreateTempSubdirectory("nm-duplicate-path-").FullName;
        try
        {
            string zip = Path.Combine(workspace, "mod.zip");
            string installRoot = Path.Combine(workspace, "install");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntry("wrap/client/readme.txt");
                archive.CreateEntry(@"wrap\CLIENT\README.TXT");
            }

            var installer = new WaypointModInstaller();
            var error = Assert.Throws<InvalidDataException>(() => installer.InstallFromZip(zip, installRoot));
            Assert.Contains("duplicate entry path", error.Message);
            Assert.False(Directory.Exists(installRoot));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Installer_RejectsZipSlipTraversalAndAuditsDeclaredStockReplaces()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "nm-sec-test-" + Guid.NewGuid().ToString("N"));
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string badZip = Path.Combine(workspace, "evil.zip");
        string replacePkg = Path.Combine(workspace, "replace-pkg");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(replacePkg);

        try
        {
            // 1. Zip-slip traversal archive must throw InvalidDataException before extracting
            using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../../escape.dll");
                using var w = new StreamWriter(entry.Open());
                w.Write("evil");
            }

            var installer = new WaypointModInstaller();
            Assert.Throws<InvalidDataException>(() => installer.InstallFromZip(badZip, serverRoot));

            // 2. Declared stock replace appears explicitly in InstallAuditReport
            var manifest = new DualModManifest
            {
                Id = "escape-theme",
                Name = "Escape Theme",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    PayloadDir = "client",
                    Replaces = ["Metadata/UI/InGameState/EscapeMenu.ui"]
                }
            };
            File.WriteAllText(Path.Combine(replacePkg, "mod.json"), manifest.ToJson());
            string overrideUi = Path.Combine(replacePkg, "client", "Metadata", "UI", "InGameState", "EscapeMenu.ui");
            Directory.CreateDirectory(Path.GetDirectoryName(overrideUi)!);
            File.WriteAllText(overrideUi, "// theme\n<DEFINITIONS>\nbegin Frame\n\tid = esc_override;\nend\n");

            var report = installer.Install(replacePkg, serverRoot, new InstallOptions
            {
                CurrentSdkVersion = SemVer.Parse("0.1.0-poc")
            });
            Assert.True(report.Succeeded, report.ToHumanReadableSummary());
            Assert.Contains("Metadata/UI/InGameState/EscapeMenu.ui", report.ReplacedStockPaths);
            Assert.Contains("[OVERRIDE] Metadata/UI/InGameState/EscapeMenu.ui", report.ToHumanReadableSummary());
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ExtenderManager_InstallStatusAndRemove_WorksInBothImportTableAndProxyModes()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "nm-extender-test-" + Guid.NewGuid().ToString("N"));
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string bundleSrc = Path.Combine(workspace, "extender-dist");
        string hostSrc = Path.Combine(bundleSrc, "host");
        string addrSrc = Path.Combine(bundleSrc, "addresses");

        Directory.CreateDirectory(Path.Combine(serverRoot, "Client"));
        Directory.CreateDirectory(hostSrc);
        Directory.CreateDirectory(addrSrc);

        try
        {
            byte[] stockGameExe = "STOCK_GAME_EXE"u8.ToArray();
            byte[] patchedGameExe = "LOCALEXILE_PATCHED_EXE"u8.ToArray();
            File.WriteAllBytes(Path.Combine(serverRoot, "Client", "Game.exe"), stockGameExe);
            File.WriteAllBytes(Path.Combine(serverRoot, "Client", "Game.patched.exe"), patchedGameExe);

            string shimSrc = Path.Combine(bundleSrc, "LocalExile.ClientHost.dll");
            string proxySrc = Path.Combine(bundleSrc, "version.dll");
            File.WriteAllBytes(shimSrc, "NATIVE_SHIM_DLL"u8.ToArray());
            File.WriteAllBytes(proxySrc, "PROXY_VERSION_DLL"u8.ToArray());
            File.WriteAllBytes(Path.Combine(hostSrc, "LocalExile.Client.Host.dll"), "MANAGED_HOST"u8.ToArray());
            File.WriteAllText(Path.Combine(addrSrc, "3.29.3d.json"), "{}");

            var patcher = new FakePePatcherBridge();
            var manager = new WaypointExtenderManager(patcher);

            // Initial status: not installed
            var initial = await manager.GetStatusAsync(serverRoot);
            Assert.False(initial.IsInstalled);
            Assert.True(initial.StockClientPresent);
            Assert.True(initial.PatchedClientPresent);

            // Install in primary ImportTable mode
            var install = await manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                ExtenderVersion: "0.1.0-poc",
                NativeShimDllSourcePath: shimSrc,
                ManagedHostBundleDir: hostSrc,
                Mode: ExtenderInstallMode.ImportTable,
                AddressLibraryDir: addrSrc));

            Assert.True(install.Succeeded, install.Message);
            Assert.True(install.Status.IsInstalled);
            Assert.True(install.Status.IsHealthy);
            Assert.True(install.Status.PeImportVerified);
            Assert.Equal("3.29.3d", install.Status.DetectedBuild);
            Assert.Equal("LocalExile.ClientHost.dll", patcher.PatchedHostDll);
            Assert.True(File.Exists(Path.Combine(serverRoot, "Client", "nativemods-host", "addresses", "3.29.3d.json")));

            // Remove restores Game.patched.exe byte-for-byte and removes shim + host bundle
            var removed = await manager.RemoveAsync(serverRoot);
            Assert.True(removed.Succeeded, removed.Message);
            Assert.False(removed.Status.IsInstalled);
            Assert.False(removed.Status.PeImportVerified);
            Assert.Equal(patchedGameExe, File.ReadAllBytes(Path.Combine(serverRoot, "Client", "Game.patched.exe")));
            Assert.Equal(stockGameExe, File.ReadAllBytes(Path.Combine(serverRoot, "Client", "Game.exe")));

            // Install in ProxyVersionDll fallback mode
            var proxyInstall = await manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                ExtenderVersion: "0.1.0-poc",
                NativeShimDllSourcePath: shimSrc,
                ManagedHostBundleDir: hostSrc,
                Mode: ExtenderInstallMode.ProxyVersionDll,
                ProxyVersionDllSourcePath: proxySrc));

            Assert.True(proxyInstall.Succeeded, proxyInstall.Message);
            Assert.True(proxyInstall.Status.IsHealthy);
            Assert.True(proxyInstall.Status.ProxyDllPresent);
            Assert.Equal(ExtenderInstallMode.ProxyVersionDll, proxyInstall.Status.Mode);

            // Remove proxy mode cleanly
            var proxyRemoved = await manager.RemoveAsync(serverRoot);
            Assert.True(proxyRemoved.Succeeded);
            Assert.False(File.Exists(Path.Combine(serverRoot, "Client", "version.dll")));
            Assert.Equal(stockGameExe, File.ReadAllBytes(Path.Combine(serverRoot, "Client", "Game.exe")));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void Installer_DeploysSmMatAmdWithoutBomAndPreservesBomOnUiOt()
    {
        string workspace = Path.Combine(Path.GetTempPath(), "nm-bom-install-test-" + Guid.NewGuid().ToString("N"));
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string pkgDir = Path.Combine(workspace, "pkg-bom");

        try
        {
            Directory.CreateDirectory(Path.Combine(serverRoot, "Client"));
            Directory.CreateDirectory(Path.Combine(pkgDir, "client", "Metadata", "UI", "Mods", "Cat"));
            Directory.CreateDirectory(Path.Combine(pkgDir, "client", "Metadata", "Pet", "Mods", "Cat"));
            Directory.CreateDirectory(Path.Combine(pkgDir, "client", "Art", "Models", "Mods", "Cat", "textures"));

            var manifest = new DualModManifest
            {
                Id = "cat",
                Name = "BOM Check",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    SupportedBuilds = ["3.29.3d"],
                    PayloadDir = "client"
                }
            };
            File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

            // .ui / .ot (UTF-8 source) -> must get UTF-16LE BOM + CRLF
            File.WriteAllText(Path.Combine(pkgDir, "client", "Metadata", "UI", "Mods", "Cat", "Panel.ui"), "// cat\n<DEFINITIONS>\nbegin Frame\n\tid = cat;\nend\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(pkgDir, "client", "Metadata", "Pet", "Mods", "Cat", "Cat.ot"), "version 3\nextends \"Metadata/Pet/Pet\"\n", new UTF8Encoding(false));

            // .sm (BOM-contaminated UTF-16LE!) -> must strip BOM and keep UTF-16LE CRLF without \0-doubling
            byte[] contaminatedSm = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("version 6\nBoneGroups 0\n")];
            File.WriteAllBytes(Path.Combine(pkgDir, "client", "Art", "Models", "Mods", "Cat", "cat.sm"), contaminatedSm);

            // .mat (already BOM-less UTF-16LE) -> must stay BOM-less UTF-16LE without \0-doubling
            byte[] noBomMat = new UnicodeEncoding(false, false).GetBytes("{\"version\":4}");
            File.WriteAllBytes(Path.Combine(pkgDir, "client", "Art", "Models", "Mods", "Cat", "textures", "cat.mat"), noBomMat);

            // .amd (UTF-8 input) -> must convert to BOM-less UTF-16LE CRLF
            File.WriteAllText(Path.Combine(pkgDir, "client", "Art", "Models", "Mods", "Cat", "cat.amd"), "version 5\n0\nBoneGroups 0\n", new UTF8Encoding(false));

            var installer = new WaypointModInstaller();
            var report = installer.Install(pkgDir, serverRoot, new InstallOptions
            {
                CurrentSdkVersion = SemVer.Parse("0.1.0-poc"),
                PackClientBundle = true,
                DeployLooseOverlays = true
            });
            Assert.True(report.Succeeded, report.ToHumanReadableSummary());

            string clientModDir = Path.Combine(serverRoot, "Client", "Mods", "cat");
            string bundlePath = Path.Combine(clientModDir, report.BundleFile!);
            string bundleManifestPath = Path.Combine(clientModDir, "manifest.json");
            Assert.True(ModBundlePacker.Verify(bundlePath, bundleManifestPath).IsValid);

            void AssertBomFile(string relPath, string expectedText)
            {
                byte[] loose = File.ReadAllBytes(Path.Combine(clientModDir, "files", Path.Combine(relPath.Split('/'))));
                byte[] packed = ModBundlePacker.ReadEntry(bundlePath, bundleManifestPath, relPath);
                Assert.Equal(loose, packed);
                Assert.Equal(0xFF, loose[0]);
                Assert.Equal(0xFE, loose[1]);
                Assert.Equal(expectedText, Encoding.Unicode.GetString(loose, 2, loose.Length - 2));
            }

            void AssertNoBomFile(string relPath, string expectedText)
            {
                byte[] loose = File.ReadAllBytes(Path.Combine(clientModDir, "files", Path.Combine(relPath.Split('/'))));
                byte[] packed = ModBundlePacker.ReadEntry(bundlePath, bundleManifestPath, relPath);
                Assert.Equal(loose, packed);
                Assert.Equal(0, loose.Length & 1);
                Assert.False(loose[0] == 0xFF && loose[1] == 0xFE, $"Unexpected BOM in {relPath}");
                string decoded = Encoding.Unicode.GetString(loose);
                Assert.DoesNotContain('\0', decoded);
                Assert.DoesNotContain('\uFEFF', decoded);
                Assert.Equal(expectedText, decoded);
            }

            AssertBomFile("metadata/ui/mods/cat/panel.ui", "// cat\r\n<DEFINITIONS>\r\nbegin Frame\r\n\tid = cat;\r\nend\r\n");
            AssertBomFile("metadata/pet/mods/cat/cat.ot", "version 3\r\nextends \"Metadata/Pet/Pet\"\r\n");
            AssertNoBomFile("art/models/mods/cat/cat.sm", "version 6\r\nBoneGroups 0\r\n");
            AssertNoBomFile("art/models/mods/cat/textures/cat.mat", "{\"version\":4}");
            AssertNoBomFile("art/models/mods/cat/cat.amd", "version 5\r\n0\r\nBoneGroups 0\r\n");
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void InstallFromZip_OversizedDecompressedStream_AbortsOnActualDecompressedBytes()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"nm-zipbomb-{Guid.NewGuid():N}");
        string serverRoot = Path.Combine(workspace, "LocalExile");
        Directory.CreateDirectory(Path.Combine(serverRoot, "Client"));
        string zipPath = Path.Combine(workspace, "bomb.zip");

        try
        {
            // 1. Streaming byte counter aborts regardless of declared header metadata.
            string directDest = Path.Combine(workspace, "direct.bin");
            using (var src = new MemoryStream(new byte[512 * 1024]))
            {
                long total = 0;
                byte[] buf = new byte[16 * 1024];
                var ex = Assert.Throws<InvalidDataException>(() =>
                    WaypointModInstaller.ExtractStreamWithByteLimit(
                        src, directDest, maxPackageBytes: 256 * 1024, buf, ref total));
                Assert.Contains("exceeds configured limit", ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.True(new FileInfo(directDest).Length <= 256 * 1024);
            }

            // 2. End-to-end InstallFromZip rejects a highly-compressed archive whose payload exceeds MaxPackageBytes.
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("client/payload.bin", CompressionLevel.SmallestSize);
                using Stream s = entry.Open();
                byte[] zeros = new byte[2 * 1024 * 1024];
                s.Write(zeros, 0, zeros.Length);
            }

            Assert.True(new FileInfo(zipPath).Length < 64 * 1024);

            var installer = new WaypointModInstaller();
            var opts = new InstallOptions
            {
                ValidationOptions = new PackageValidationOptions(MaxPackageBytes: 256 * 1024),
            };

            Assert.Throws<InvalidDataException>(() => installer.InstallFromZip(zipPath, serverRoot, opts));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ExtenderInstallAsync_PatchFailure_RollsBackExistingShimAndHostDirectory()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"nm-ext-rollback-{Guid.NewGuid():N}");
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string clientDir = Path.Combine(serverRoot, "Client");
        string v1Dist = Path.Combine(workspace, "v1");
        string v2Dist = Path.Combine(workspace, "v2");
        Directory.CreateDirectory(clientDir);
        Directory.CreateDirectory(Path.Combine(v1Dist, "host"));
        Directory.CreateDirectory(Path.Combine(v2Dist, "host"));

        try
        {
            File.WriteAllBytes(Path.Combine(clientDir, "Game.exe"), "STOCK_EXE"u8.ToArray());
            File.WriteAllBytes(Path.Combine(clientDir, "Game.patched.exe"), "PATCHED_EXE"u8.ToArray());

            byte[] v1Shim = "SHIM_V1"u8.ToArray();
            byte[] v1Host = "HOST_V1"u8.ToArray();
            byte[] v2Shim = "SHIM_V2"u8.ToArray();
            byte[] v2Host = "HOST_V2"u8.ToArray();

            File.WriteAllBytes(Path.Combine(v1Dist, "LocalExile.ClientHost.dll"), v1Shim);
            File.WriteAllBytes(Path.Combine(v1Dist, "host", "LocalExile.Client.Host.dll"), v1Host);
            File.WriteAllBytes(Path.Combine(v2Dist, "LocalExile.ClientHost.dll"), v2Shim);
            File.WriteAllBytes(Path.Combine(v2Dist, "host", "LocalExile.Client.Host.dll"), v2Host);

            var patcher = new FakePePatcherBridge();
            var manager = new WaypointExtenderManager(patcher);

            var first = await manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                ExtenderVersion: "1.0.0",
                NativeShimDllSourcePath: Path.Combine(v1Dist, "LocalExile.ClientHost.dll"),
                ManagedHostBundleDir: Path.Combine(v1Dist, "host"),
                Mode: ExtenderInstallMode.ImportTable));
            Assert.True(first.Succeeded, first.Message);

            // Inject failure during Step 3 (PatchAsync) on upgrade to v2.
            patcher.FailNextPatch = true;
            var upgrade = await manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                ExtenderVersion: "2.0.0",
                NativeShimDllSourcePath: Path.Combine(v2Dist, "LocalExile.ClientHost.dll"),
                ManagedHostBundleDir: Path.Combine(v2Dist, "host"),
                Mode: ExtenderInstallMode.ImportTable));

            Assert.False(upgrade.Succeeded);
            Assert.Equal(v1Shim, File.ReadAllBytes(Path.Combine(clientDir, "LocalExile.ClientHost.dll")));
            Assert.Equal(
                v1Host,
                File.ReadAllBytes(Path.Combine(clientDir, "nativemods-host", "LocalExile.Client.Host.dll")));
            Assert.Empty(Directory.GetFiles(clientDir, "*.bak-*"));
            Assert.Empty(Directory.GetDirectories(clientDir, ".backup-host-*"));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ExtenderInstallAsync_ShimBackupOrCopyFailure_PreservesExistingShimAndLeavesNoBackup()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"nm-ext-shimbak-{Guid.NewGuid():N}");
        string serverRoot = Path.Combine(workspace, "LocalExile");
        string clientDir = Path.Combine(serverRoot, "Client");
        string v1Dist = Path.Combine(workspace, "v1");
        string v2Dist = Path.Combine(workspace, "v2");
        Directory.CreateDirectory(clientDir);
        Directory.CreateDirectory(Path.Combine(v1Dist, "host"));
        Directory.CreateDirectory(Path.Combine(v2Dist, "host"));

        try
        {
            File.WriteAllBytes(Path.Combine(clientDir, "Game.exe"), "STOCK_EXE"u8.ToArray());
            File.WriteAllBytes(Path.Combine(clientDir, "Game.patched.exe"), "PATCHED_EXE"u8.ToArray());

            byte[] v1Shim = "SHIM_V1"u8.ToArray();
            byte[] v2Shim = "SHIM_V2"u8.ToArray();
            string v1ShimSrc = Path.Combine(v1Dist, "LocalExile.ClientHost.dll");
            string v2ShimSrc = Path.Combine(v2Dist, "LocalExile.ClientHost.dll");
            File.WriteAllBytes(v1ShimSrc, v1Shim);
            File.WriteAllBytes(Path.Combine(v1Dist, "host", "LocalExile.Client.Host.dll"), "HOST_V1"u8.ToArray());
            File.WriteAllBytes(v2ShimSrc, v2Shim);
            File.WriteAllBytes(Path.Combine(v2Dist, "host", "LocalExile.Client.Host.dll"), "HOST_V2"u8.ToArray());

            var patcher = new FakePePatcherBridge();
            var manager = new WaypointExtenderManager(patcher);
            var first = await manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                ExtenderVersion: "1.0.0",
                NativeShimDllSourcePath: v1ShimSrc,
                ManagedHostBundleDir: Path.Combine(v1Dist, "host"),
                Mode: ExtenderInstallMode.ImportTable));
            Assert.True(first.Succeeded, first.Message);

            string destShim = Path.Combine(clientDir, "LocalExile.ClientHost.dll");

            // Case 1: Backup File.Copy fails -> shimBackupReady stays false.
            if (OperatingSystem.IsWindows())
            {
                using (new FileStream(destShim, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    await Assert.ThrowsAsync<IOException>(() => manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                        ExtenderVersion: "2.0.0",
                        NativeShimDllSourcePath: v2ShimSrc,
                        ManagedHostBundleDir: Path.Combine(v2Dist, "host"),
                        Mode: ExtenderInstallMode.ImportTable)));
                }
            }
            else if (!Environment.IsPrivilegedProcess)
            {
                File.SetUnixFileMode(destShim, UnixFileMode.None);
                try
                {
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                        ExtenderVersion: "2.0.0",
                        NativeShimDllSourcePath: v2ShimSrc,
                        ManagedHostBundleDir: Path.Combine(v2Dist, "host"),
                        Mode: ExtenderInstallMode.ImportTable)));
                }
                finally
                {
                    File.SetUnixFileMode(destShim, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }

            Assert.Equal(v1Shim, File.ReadAllBytes(destShim));
            Assert.Empty(Directory.GetFiles(clientDir, "*.bak-*"));

            // Case 2: Backup succeeds (shimBackupReady = true), then source copy fails before shimWritten = true.
            // Remove v2ShimSrc during CheckAsync (after the upfront File.Exists check) for a cross-platform IOException.
            patcher.OnCheck = () =>
            {
                patcher.OnCheck = null;
                File.Delete(v2ShimSrc);
            };
            await Assert.ThrowsAsync<FileNotFoundException>(() => manager.InstallAsync(serverRoot, new ExtenderInstallOptions(
                ExtenderVersion: "2.0.0",
                NativeShimDllSourcePath: v2ShimSrc,
                ManagedHostBundleDir: Path.Combine(v2Dist, "host"),
                Mode: ExtenderInstallMode.ImportTable)));

            Assert.Equal(v1Shim, File.ReadAllBytes(destShim));
            Assert.Empty(Directory.GetFiles(clientDir, "*.bak-*"));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void InstallFromZip_DeclaredSizesOverflowingInt64_RejectedBeforeExtraction()
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"nm-zip-i64-{Guid.NewGuid():N}");
        string serverRoot = Path.Combine(workspace, "LocalExile");
        Directory.CreateDirectory(Path.Combine(serverRoot, "Client"));
        string zipPath = Path.Combine(workspace, "overflow64.zip");

        try
        {
            const long hugeDeclared = (long.MaxValue / 2) + 1024;
            WriteSyntheticZip64WithDeclaredSizes(zipPath, ("client/a.bin", hugeDeclared), ("client/b.bin", hugeDeclared));

            var installer = new WaypointModInstaller();
            var opts = new InstallOptions
            {
                ValidationOptions = new PackageValidationOptions(MaxPackageBytes: long.MaxValue),
            };

            var ex = Assert.Throws<InvalidDataException>(() => installer.InstallFromZip(zipPath, serverRoot, opts));
            Assert.Contains("exceeds configured limit", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static void WriteSyntheticZip64WithDeclaredSizes(string path, params (string Name, long DeclaredUncompressedSize)[] entries)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var bw = new BinaryWriter(fs, System.Text.Encoding.UTF8, leaveOpen: true);

        var cdRecords = new List<(byte[] NameBytes, long LocalOffset, long DeclaredSize)>();
        foreach (var (name, declaredSize) in entries)
        {
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
            long localOffset = fs.Position;

            // Local file header (empty stored payload, ZIP64 extra field for uncompressed size).
            bw.Write(0x04034B50u);
            bw.Write((ushort)45); // version needed 4.5 (ZIP64)
            bw.Write((ushort)0);  // flags
            bw.Write((ushort)0);  // method: stored
            bw.Write((ushort)0);  // mod time
            bw.Write((ushort)0);  // mod date
            bw.Write(0u);         // crc32
            bw.Write(0u);         // compressed size = 0
            bw.Write(uint.MaxValue); // uncompressed size -> ZIP64 extra
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)12); // extra length (4 header + 8 uncompressedSize)
            bw.Write(nameBytes);
            bw.Write((ushort)0x0001); // ZIP64 extra tag
            bw.Write((ushort)8);      // payload size
            bw.Write(declaredSize);

            cdRecords.Add((nameBytes, localOffset, declaredSize));
        }

        long cdStart = fs.Position;
        foreach (var (nameBytes, localOffset, declaredSize) in cdRecords)
        {
            bw.Write(0x02014B50u);
            bw.Write((ushort)45);
            bw.Write((ushort)45);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(uint.MaxValue);
            bw.Write((ushort)nameBytes.Length);
            bw.Write((ushort)12);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write(0u);
            bw.Write((uint)localOffset);
            bw.Write(nameBytes);
            bw.Write((ushort)0x0001);
            bw.Write((ushort)8);
            bw.Write(declaredSize);
        }

        long cdSize = fs.Position - cdStart;
        bw.Write(0x06054B50u);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)cdRecords.Count);
        bw.Write((ushort)cdRecords.Count);
        bw.Write((uint)cdSize);
        bw.Write((uint)cdStart);
        bw.Write((ushort)0);
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "NativeMods.slnx")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate NativeMods repository root.");
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(source, file);
            if (rel.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
                continue;
            string target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
