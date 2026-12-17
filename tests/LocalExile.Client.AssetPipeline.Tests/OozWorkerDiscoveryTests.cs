using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class OozWorkerDiscoveryTests
{
    [Fact]
    public void DiscoverOozWorker_GitWorktreeWithoutNodeModules_FallsBackToMainRepoWithNodeModules()
    {
        string tempDir = CreateTempDir("wt-fallback");
        try
        {
            string mainRepo = Path.Combine(tempDir, "server");
            string mainOozDir = Path.Combine(mainRepo, "Tools", "ooz");
            string mainWorker = Path.Combine(mainOozDir, "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(mainOozDir, "node_modules"));
            File.WriteAllText(mainWorker, "// main ooz worker");

            string gitWorktreeMeta = Path.Combine(mainRepo, ".git", "worktrees", "spike-wt");
            Directory.CreateDirectory(gitWorktreeMeta);
            File.WriteAllText(Path.Combine(gitWorktreeMeta, "commondir"), "../..\n");

            string worktree = Path.Combine(tempDir, "worktrees", "spike-wt");
            string wtOozDir = Path.Combine(worktree, "Tools", "ooz");
            string wtWorker = Path.Combine(wtOozDir, "ooz_worker.mjs");
            Directory.CreateDirectory(wtOozDir);
            File.WriteAllText(wtWorker, "// worktree ooz worker without node_modules");
            File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {gitWorktreeMeta.Replace('\\', '/')}\n");

            string clientDir = Path.Combine(worktree, "Client");
            Directory.CreateDirectory(clientDir);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                clientDir,
                currentDirectory: worktree,
                appBaseDirectory: null,
                envOozWorker: null);

            Assert.Equal(Path.GetFullPath(mainWorker), resolved);
            Assert.True(Bundles2Reader.HasSiblingNodeModules(resolved));
            Assert.False(Bundles2Reader.HasSiblingNodeModules(wtWorker));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_RelativeGitdirInWorktree_ResolvesMainRepo()
    {
        string tempDir = CreateTempDir("wt-rel-gitdir");
        try
        {
            string mainRepo = Path.Combine(tempDir, "main");
            string mainWorker = Path.Combine(mainRepo, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(mainRepo, "Tools", "ooz", "node_modules"));
            File.WriteAllText(mainWorker, "// main");

            string wtMeta = Path.Combine(mainRepo, ".git", "worktrees", "branch1");
            Directory.CreateDirectory(wtMeta);
            File.WriteAllText(Path.Combine(wtMeta, "commondir"), "../..\n");

            string worktree = Path.Combine(tempDir, "wt");
            Directory.CreateDirectory(worktree);
            File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: ../main/.git/worktrees/branch1\n");

            string unrelatedClient = Path.Combine(tempDir, "external-client");
            Directory.CreateDirectory(unrelatedClient);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                unrelatedClient,
                currentDirectory: worktree,
                appBaseDirectory: null,
                envOozWorker: null);

            Assert.Equal(Path.GetFullPath(mainWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_RespectsEnvOverride()
    {
        string tempDir = CreateTempDir("env-override");
        try
        {
            string customWorker = Path.Combine(tempDir, "custom_ooz_worker.mjs");
            File.WriteAllText(customWorker, "// custom");
            string clientDir = Path.Combine(tempDir, "client");
            Directory.CreateDirectory(clientDir);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                clientDir,
                currentDirectory: tempDir,
                appBaseDirectory: null,
                envOozWorker: customWorker);

            Assert.Equal(Path.GetFullPath(customWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_ReturnsUninstalledWorker_WhenNoInstalledFallbackExists()
    {
        string tempDir = CreateTempDir("no-node-modules");
        try
        {
            string wtWorker = Path.Combine(tempDir, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.GetDirectoryName(wtWorker)!);
            File.WriteAllText(wtWorker, "// no node_modules");

            string clientDir = Path.Combine(tempDir, "Client");
            Directory.CreateDirectory(clientDir);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                clientDir,
                currentDirectory: tempDir,
                appBaseDirectory: null,
                envOozWorker: null);

            Assert.Equal(Path.GetFullPath(wtWorker), resolved);
            Assert.False(Bundles2Reader.HasSiblingNodeModules(resolved));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_PrefersClientColocatedWorkerOverAmbientCheckout()
    {
        string tempDir = CreateTempDir("client-colocated");
        try
        {
            string stockRoot = Path.Combine(tempDir, "stock");
            string stockData = Path.Combine(stockRoot, "Data");
            string stockWorker = Path.Combine(stockRoot, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(stockData);
            Directory.CreateDirectory(Path.GetDirectoryName(stockWorker)!);
            File.WriteAllText(stockWorker, "// stock-colocated worker without node_modules");

            string ambientRepo = Path.Combine(tempDir, "ambient-repo");
            string ambientWorker = Path.Combine(ambientRepo, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(ambientRepo, "Tools", "ooz", "node_modules"));
            File.WriteAllText(ambientWorker, "// ambient repo worker with node_modules");

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                stockData,
                currentDirectory: ambientRepo,
                appBaseDirectory: ambientRepo,
                envOozWorker: null);

            Assert.Equal(Path.GetFullPath(stockWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_FallsBackToLocalExileServerDir_WhenOutsideServerRepo()
    {
        string tempDir = CreateTempDir("server-dir-fallback");
        try
        {
            string externalClient = Path.Combine(tempDir, "poe-client");
            string leceWorktree = Path.Combine(tempDir, "lece-wt");
            string serverDir = Path.Combine(tempDir, "custom-server");
            string serverWorker = Path.Combine(serverDir, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(externalClient);
            Directory.CreateDirectory(leceWorktree);
            Directory.CreateDirectory(Path.Combine(serverDir, "Tools", "ooz", "node_modules"));
            File.WriteAllText(serverWorker, "// server dir worker");

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                externalClient,
                currentDirectory: leceWorktree,
                appBaseDirectory: leceWorktree,
                envOozWorker: null,
                envServerDir: serverDir);

            Assert.Equal(Path.GetFullPath(serverWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_LocalExileServerDir_WorktreeWithoutNodeModules_FallsBackToMainRepo()
    {
        string tempDir = CreateTempDir("server-dir-wt");
        try
        {
            string mainServer = Path.Combine(tempDir, "main-server");
            string mainWorker = Path.Combine(mainServer, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(mainServer, "Tools", "ooz", "node_modules"));
            File.WriteAllText(mainWorker, "// main server worker");

            string wtMeta = Path.Combine(mainServer, ".git", "worktrees", "feature");
            Directory.CreateDirectory(wtMeta);
            File.WriteAllText(Path.Combine(wtMeta, "commondir"), "../..\n");

            string serverWorktree = Path.Combine(tempDir, "server-wt");
            string wtWorker = Path.Combine(serverWorktree, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.GetDirectoryName(wtWorker)!);
            File.WriteAllText(wtWorker, "// server wt worker without node_modules");
            File.WriteAllText(Path.Combine(serverWorktree, ".git"), $"gitdir: {wtMeta.Replace('\\', '/')}\n");

            string externalClient = Path.Combine(tempDir, "poe-client");
            string leceDir = Path.Combine(tempDir, "lece");
            Directory.CreateDirectory(externalClient);
            Directory.CreateDirectory(leceDir);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                externalClient,
                currentDirectory: leceDir,
                appBaseDirectory: leceDir,
                envOozWorker: null,
                envServerDir: serverWorktree);

            Assert.Equal(Path.GetFullPath(mainWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_FallsBackToSiblingServerDir_RelativeToLeceRepoAndExecutable()
    {
        string tempDir = CreateTempDir("sibling-server");
        try
        {
            string siblingServer = Path.Combine(tempDir, "server");
            string siblingWorker = Path.Combine(siblingServer, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(siblingServer, "Tools", "ooz", "node_modules"));
            File.WriteAllText(siblingWorker, "// sibling server worker");

            // Simulate a deep CLI executable path inside a temp/lece-worktree layout.
            string appBase = Path.Combine(
                tempDir, "temp", "lece-wt", "src", "LocalExile.Client.Cli", "bin", "Release", "net10.0");
            string externalClient = Path.Combine(tempDir, "unrelated-client");
            string unrelatedCwd = Path.Combine(tempDir, "unrelated-cwd");
            Directory.CreateDirectory(appBase);
            Directory.CreateDirectory(externalClient);
            Directory.CreateDirectory(unrelatedCwd);

            string? resolvedFromAppBase = Bundles2Reader.DiscoverOozWorker(
                externalClient,
                currentDirectory: unrelatedCwd,
                appBaseDirectory: appBase,
                envOozWorker: null,
                envServerDir: null);

            Assert.Equal(Path.GetFullPath(siblingWorker), resolvedFromAppBase);

            string leceRepo = Path.Combine(tempDir, "LocalExile-ClientExtender");
            Directory.CreateDirectory(leceRepo);
            string? resolvedFromCwd = Bundles2Reader.DiscoverOozWorker(
                externalClient,
                currentDirectory: leceRepo,
                appBaseDirectory: unrelatedCwd,
                envOozWorker: null,
                envServerDir: null);

            Assert.Equal(Path.GetFullPath(siblingWorker), resolvedFromCwd);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_PreservesFullPrecedenceChain()
    {
        string tempDir = CreateTempDir("precedence");
        try
        {
            // 5. Sibling server fallback
            string siblingWorker = Path.Combine(tempDir, "server", "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(tempDir, "server", "Tools", "ooz", "node_modules"));
            File.WriteAllText(siblingWorker, "// sibling");

            // 4. LOCALEXILE_SERVER_DIR
            string envServerDir = Path.Combine(tempDir, "env-server");
            string envServerWorker = Path.Combine(envServerDir, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(envServerDir, "Tools", "ooz", "node_modules"));
            File.WriteAllText(envServerWorker, "// env-server");

            // 3. Ambient CWD / repo
            string ambientRepo = Path.Combine(tempDir, "ambient-repo");
            string ambientWorker = Path.Combine(ambientRepo, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(ambientRepo, "Tools", "ooz", "node_modules"));
            File.WriteAllText(ambientWorker, "// ambient");

            // 2. Client-colocated
            string stockRoot = Path.Combine(tempDir, "stock-root");
            string stockClient = Path.Combine(stockRoot, "Client");
            string stockWorker = Path.Combine(stockRoot, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(stockClient);
            Directory.CreateDirectory(Path.Combine(stockRoot, "Tools", "ooz", "node_modules"));
            File.WriteAllText(stockWorker, "// client-colocated");

            // 1. LOCALEXILE_OOZ_WORKER
            string envWorker = Path.Combine(tempDir, "explicit_env_worker.mjs");
            File.WriteAllText(envWorker, "// explicit env");

            string emptyClient = Path.Combine(tempDir, "empty-client");
            string emptyCwd = Path.Combine(tempDir, "lece");
            Directory.CreateDirectory(emptyClient);
            Directory.CreateDirectory(emptyCwd);

            // Tier 5: sibling server
            Assert.Equal(Path.GetFullPath(siblingWorker), Bundles2Reader.DiscoverOozWorker(
                emptyClient, emptyCwd, emptyCwd, envOozWorker: null, envServerDir: null));

            // Tier 4: LOCALEXILE_SERVER_DIR beats sibling server
            Assert.Equal(Path.GetFullPath(envServerWorker), Bundles2Reader.DiscoverOozWorker(
                emptyClient, emptyCwd, emptyCwd, envOozWorker: null, envServerDir: envServerDir));

            // Tier 3: ambient repo beats LOCALEXILE_SERVER_DIR and sibling server
            Assert.Equal(Path.GetFullPath(ambientWorker), Bundles2Reader.DiscoverOozWorker(
                emptyClient, ambientRepo, emptyCwd, envOozWorker: null, envServerDir: envServerDir));

            // Tier 2: client-colocated beats ambient, LOCALEXILE_SERVER_DIR, and sibling server
            Assert.Equal(Path.GetFullPath(stockWorker), Bundles2Reader.DiscoverOozWorker(
                stockClient, ambientRepo, emptyCwd, envOozWorker: null, envServerDir: envServerDir));

            // Tier 1: LOCALEXILE_OOZ_WORKER beats everything in DiscoverOozWorker
            Assert.Equal(Path.GetFullPath(envWorker), Bundles2Reader.DiscoverOozWorker(
                stockClient, ambientRepo, emptyCwd, envOozWorker: envWorker, envServerDir: envServerDir));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_MalformedOrMissingEnvServerDir_FallsBackToSiblingServer()
    {
        string tempDir = CreateTempDir("malformed-server-dir");
        try
        {
            string siblingWorker = Path.Combine(tempDir, "server", "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(tempDir, "server", "Tools", "ooz", "node_modules"));
            File.WriteAllText(siblingWorker, "// sibling");

            string emptyClient = Path.Combine(tempDir, "empty-client");
            string leceDir = Path.Combine(tempDir, "lece");
            Directory.CreateDirectory(emptyClient);
            Directory.CreateDirectory(leceDir);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                emptyClient,
                currentDirectory: leceDir,
                appBaseDirectory: leceDir,
                envOozWorker: null,
                envServerDir: Path.Combine(tempDir, "does-not-exist"));

            Assert.Equal(Path.GetFullPath(siblingWorker), resolved);

            string? resolvedAfterMalformed = Bundles2Reader.DiscoverOozWorker(
                emptyClient,
                currentDirectory: leceDir,
                appBaseDirectory: leceDir,
                envOozWorker: null,
                envServerDir: "bad\0path");

            Assert.Equal(Path.GetFullPath(siblingWorker), resolvedAfterMalformed);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_GitWorktreeOutsideParent_FallsBackToMainRepoParentSiblingServer()
    {
        string tempDir = CreateTempDir("wt-sibling-server");
        try
        {
            string workspaceRoot = Path.Combine(tempDir, "workspace");
            string siblingServer = Path.Combine(workspaceRoot, "server");
            string siblingWorker = Path.Combine(siblingServer, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(siblingServer, "Tools", "ooz", "node_modules"));
            File.WriteAllText(siblingWorker, "// sibling server beside main LECE repo");

            string mainLeceRepo = Path.Combine(workspaceRoot, "LocalExile-ClientExtender");
            string wtMeta = Path.Combine(mainLeceRepo, ".git", "worktrees", "cli-wt");
            Directory.CreateDirectory(wtMeta);
            File.WriteAllText(Path.Combine(wtMeta, "commondir"), "../..\n");

            string detachedWorktree = Path.Combine(tempDir, "other-place", "cli-wt");
            Directory.CreateDirectory(detachedWorktree);
            File.WriteAllText(Path.Combine(detachedWorktree, ".git"), $"gitdir: {wtMeta.Replace('\\', '/')}\n");

            string externalClient = Path.Combine(tempDir, "external-client");
            Directory.CreateDirectory(externalClient);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                externalClient,
                currentDirectory: detachedWorktree,
                appBaseDirectory: detachedWorktree,
                envOozWorker: null,
                envServerDir: null);

            Assert.Equal(Path.GetFullPath(siblingWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void DiscoverOozWorker_SiblingServerIsGitWorktree_PrefersMainServerRepoWithNodeModules()
    {
        string tempDir = CreateTempDir("sibling-server-wt");
        try
        {
            string mainServerRepo = Path.Combine(tempDir, "main-server");
            string mainWorker = Path.Combine(mainServerRepo, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.Combine(mainServerRepo, "Tools", "ooz", "node_modules"));
            File.WriteAllText(mainWorker, "// main server worker");
            string wtMeta = Path.Combine(mainServerRepo, ".git", "worktrees", "server-wt");
            Directory.CreateDirectory(wtMeta);
            File.WriteAllText(Path.Combine(wtMeta, "commondir"), "../..\n");

            string workspaceRoot = Path.Combine(tempDir, "workspace");
            string siblingServerWt = Path.Combine(workspaceRoot, "server");
            string wtWorker = Path.Combine(siblingServerWt, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.GetDirectoryName(wtWorker)!);
            File.WriteAllText(wtWorker, "// worktree worker without node_modules");
            File.WriteAllText(Path.Combine(siblingServerWt, ".git"), $"gitdir: {wtMeta.Replace('\\', '/')}\n");

            string leceDir = Path.Combine(workspaceRoot, "LocalExile-ClientExtender");
            string externalClient = Path.Combine(tempDir, "external-client");
            Directory.CreateDirectory(leceDir);
            Directory.CreateDirectory(externalClient);

            string? resolved = Bundles2Reader.DiscoverOozWorker(
                externalClient,
                currentDirectory: leceDir,
                appBaseDirectory: leceDir,
                envOozWorker: null,
                envServerDir: null);

            Assert.Equal(Path.GetFullPath(mainWorker), resolved);
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void NodeFor_BundledNodeBesideOoz_ReturnsBundledNode()
    {
        string tempDir = CreateTempDir("bundled-node");
        try
        {
            string worker = Path.Combine(tempDir, "Tools", "ooz", "ooz_worker.mjs");
            string node = Path.Combine(tempDir, "Tools", "node", OperatingSystem.IsWindows() ? "node.exe" : "node");
            Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
            Directory.CreateDirectory(Path.GetDirectoryName(node)!);
            File.WriteAllText(worker, "// worker");
            File.WriteAllText(node, "node");

            Assert.Equal(Path.GetFullPath(node), Bundles2Reader.NodeFor(worker));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void NodeFor_NoBundledNode_ReturnsNodeFromPath()
    {
        string tempDir = CreateTempDir("path-node");
        try
        {
            string worker = Path.Combine(tempDir, "Tools", "ooz", "ooz_worker.mjs");
            // A 'node' folder without the program is not a bundled Node.
            Directory.CreateDirectory(Path.Combine(tempDir, "Tools", "node"));

            Assert.Equal("node", Bundles2Reader.NodeFor(worker));
            Assert.Equal("node", Bundles2Reader.NodeFor("ooz_worker.mjs"));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"lece-ooz-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
