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
