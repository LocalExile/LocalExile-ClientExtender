using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Cli;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

[CollectionDefinition("OozWorkerEnv", DisableParallelization = true)]
public sealed class OozWorkerEnvCollectionDefinition;

[Collection("OozWorkerEnv")]
public sealed class CliOozAndConvertAudioTests
{
    [Fact]
    public void RootHelp_DocumentsConvertAudioAndMergeOozWorker()
    {
        var (exit, stdout, stderr) = RunCli("--help");
        Assert.Equal(NativeModsCliApp.ExitSuccess, exit);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("nativemods merge", stdout, StringComparison.Ordinal);
        Assert.Contains("--ooz-worker", stdout, StringComparison.Ordinal);
        Assert.Contains("nativemods convert-audio", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_Help_DocumentsOozWorkerOption()
    {
        var (exit, stdout, stderr) = RunCli("merge", "--help");
        Assert.Equal(NativeModsCliApp.ExitSuccess, exit);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("--ooz-worker", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_OozWorkerOption_MissingValue_ReturnsUsageError()
    {
        var (exit, _, stderr) = RunCli("merge", "--stock", "s", "--out", "o", "--ooz-worker");
        Assert.Equal(NativeModsCliApp.ExitUsageError, exit);
        Assert.Contains("--ooz-worker", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_OozWorkerOption_MissingFile_ReturnsFailureWithClearError()
    {
        string tempDir = CreateTempDir("merge-ooz-missing");
        try
        {
            string missingWorker = Path.Combine(tempDir, "no_such_ooz_worker.mjs");
            var (exit, _, stderr) = RunCli(
                "merge",
                "--stock", tempDir,
                "--out", Path.Combine(tempDir, "out"),
                "--ooz-worker", missingWorker,
                Path.Combine(tempDir, "mod"));

            Assert.Equal(NativeModsCliApp.ExitFailure, exit);
            Assert.Contains("Ooz worker script not found", stderr, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void Merge_OozWorkerOption_DirectoryPath_ReturnsFailureWithClearError()
    {
        string tempDir = CreateTempDir("merge-ooz-dir");
        try
        {
            string workerDir = Path.Combine(tempDir, "ooz-dir");
            Directory.CreateDirectory(workerDir);

            var (exit, _, stderr) = RunCli(
                "merge",
                "--stock", tempDir,
                "--out", Path.Combine(tempDir, "out"),
                "--ooz-worker", workerDir,
                Path.Combine(tempDir, "mod"));

            Assert.Equal(NativeModsCliApp.ExitFailure, exit);
            Assert.Contains("is a directory", stderr, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void Merge_OozWorkerOption_ValidFile_SucceedsWithLooseStockTables()
    {
        string tempRoot = CreateTempDir("merge-ooz-ok");
        string modDir = Path.Combine(tempRoot, "ember-shards");
        string stockDir = Path.Combine(tempRoot, "stock");
        string outDir = Path.Combine(tempRoot, "merged");
        string workerPath = Path.Combine(tempRoot, "custom_ooz_worker.mjs");
        try
        {
            File.WriteAllText(workerPath, "// fake worker for explicit --ooz-worker CLI validation");

            var (newExit, _, newErr) = RunCli("new", "content", "EmberShards", "--out", modDir);
            Assert.Equal(NativeModsCliApp.ExitSuccess, newExit);
            Assert.Equal(string.Empty, newErr);

            NativeModsCliTests.WriteSyntheticStockDirectory(stockDir);

            var (mergeExit, mergeOut, mergeErr) = RunCli(
                "merge",
                "--stock", stockDir,
                "--out", outDir,
                "--ooz-worker", workerPath,
                "--json",
                modDir);

            Assert.Equal(NativeModsCliApp.ExitSuccess, mergeExit);
            Assert.Equal(string.Empty, mergeErr);
            using JsonDocument doc = JsonDocument.Parse(mergeOut);
            Assert.True(doc.RootElement.TryGetProperty("digest", out JsonElement digest));
            Assert.False(string.IsNullOrWhiteSpace(digest.GetString()));

            string aliasOutDir = Path.Combine(tempRoot, "merged-alias");
            var (aliasExit, _, aliasErr) = RunCli(
                "merge",
                "--stock", stockDir,
                "--out", aliasOutDir,
                "--ooz", workerPath,
                modDir);
            Assert.Equal(NativeModsCliApp.ExitSuccess, aliasExit);
            Assert.Equal(string.Empty, aliasErr);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void DirectoryDat64Source_ExplicitOozWorker_OverridesEnvVariables()
    {
        string tempDir = CreateTempDir("source-precedence");
        string? priorOoz = Environment.GetEnvironmentVariable("LOCALEXILE_OOZ_WORKER");
        string? priorServer = Environment.GetEnvironmentVariable("LOCALEXILE_SERVER_DIR");
        try
        {
            string explicitWorker = Path.Combine(tempDir, "explicit_worker.mjs");
            string envWorker = Path.Combine(tempDir, "env_worker.mjs");
            File.WriteAllText(explicitWorker, "// explicit");
            File.WriteAllText(envWorker, "// env");

            Environment.SetEnvironmentVariable("LOCALEXILE_OOZ_WORKER", envWorker);
            Environment.SetEnvironmentVariable("LOCALEXILE_SERVER_DIR", tempDir);

            using var source = new DirectoryDat64Source(tempDir, explicitWorker);
            Assert.Equal(explicitWorker, source.OozWorker);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALEXILE_OOZ_WORKER", priorOoz);
            Environment.SetEnvironmentVariable("LOCALEXILE_SERVER_DIR", priorServer);
            DeleteTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData()]
    [InlineData("-h")]
    [InlineData("--help")]
    public void ConvertAudio_HelpAndNoArgs_PrintsUsageAndExitsZero(params string[] extraArgs)
    {
        string[] args = ["convert-audio", .. extraArgs];
        var (exit, stdout, stderr) = RunCli(args);
        Assert.Equal(NativeModsCliApp.ExitSuccess, exit);
        Assert.Equal(string.Empty, stderr);
        Assert.Contains("Usage: nativemods convert-audio", stdout, StringComparison.Ordinal);
        Assert.Contains("--in <audioFile>", stdout, StringComparison.Ordinal);
        Assert.Contains("--out <file.ogg>", stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--out", "out.ogg")]
    [InlineData("--in", "in.wav")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--sample-rate", "0")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--sample-rate", "999999")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--sample-rate", "notanint")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--channels", "0")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--channels", "6")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--quality", "-1")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--quality", "11")]
    [InlineData("--in", "in.wav", "--out", "out.ogg", "--bogus")]
    [InlineData("--in", "in.wav", "--in", "in2.wav", "--out", "out.ogg")]
    [InlineData("in.wav", "--in", "in2.wav", "--out", "out.ogg")]
    [InlineData("in.wav", "extra.wav", "--out", "out.ogg")]
    [InlineData("--in", "in.wav", "--out", "a.ogg", "--out", "b.ogg")]
    public void ConvertAudio_InvalidArguments_ReturnsUsageError(params string[] extraArgs)
    {
        string[] args = ["convert-audio", .. extraArgs];
        var (exit, _, stderr) = RunCli(args);
        Assert.Equal(NativeModsCliApp.ExitUsageError, exit);
        Assert.Contains("Error:", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ConvertAudio_MissingInputDirectoryPathsAndSameInOut_ReturnsFailure()
    {
        string tempDir = CreateTempDir("convert-audio-invalid-paths");
        try
        {
            string missingIn = Path.Combine(tempDir, "missing.wav");
            string validIn = Path.Combine(tempDir, "source.wav");
            string outDir = Path.Combine(tempDir, "existing-dir");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(validIn, BuildSilentPcmWav());

            var (missingExit, _, missingErr) = RunCli("convert-audio", "--in", missingIn, "--out", Path.Combine(tempDir, "out.ogg"));
            Assert.Equal(NativeModsCliApp.ExitFailure, missingExit);
            Assert.Contains("not found", missingErr, StringComparison.OrdinalIgnoreCase);

            var (inDirExit, _, inDirErr) = RunCli("convert-audio", "--in", outDir, "--out", Path.Combine(tempDir, "out.ogg"));
            Assert.Equal(NativeModsCliApp.ExitFailure, inDirExit);
            Assert.Contains("is a directory", inDirErr, StringComparison.OrdinalIgnoreCase);

            var (outDirExit, _, outDirErr) = RunCli("convert-audio", "--in", validIn, "--out", outDir);
            Assert.Equal(NativeModsCliApp.ExitFailure, outDirExit);
            Assert.Contains("is a directory", outDirErr, StringComparison.OrdinalIgnoreCase);

            string nonexistentTrailingDir = Path.Combine(tempDir, "should-not-be-created") + Path.DirectorySeparatorChar;
            var (trailingExit, _, trailingErr) = RunCli("convert-audio", "--in", validIn, "--out", nonexistentTrailingDir);
            Assert.Equal(NativeModsCliApp.ExitFailure, trailingExit);
            Assert.Contains("is a directory", trailingErr, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(nonexistentTrailingDir.TrimEnd(Path.DirectorySeparatorChar)));

            var (sameExit, _, sameErr) = RunCli("convert-audio", "--in", validIn, "--out", validIn);
            Assert.Equal(NativeModsCliApp.ExitFailure, sameExit);
            Assert.Contains("must differ", sameErr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void ConvertAudio_ValidWav_TranscodesToValidOggVorbis_OrReportsMissingFfmpegCleanly()
    {
        string tempDir = CreateTempDir("convert-audio-run");
        try
        {
            string wavPath = Path.Combine(tempDir, "beep.wav");
            string oggPath = Path.Combine(tempDir, "nested", "beep.ogg");
            string oggMonoPath = Path.Combine(tempDir, "beep-mono.ogg");
            File.WriteAllBytes(wavPath, BuildSilentPcmWav());

            if (IsFfmpegAvailable())
            {
                var (jsonExit, jsonOut, jsonErr) = RunCli("convert-audio", "--in", wavPath, "--out", oggPath, "--json");
                Assert.Equal(NativeModsCliApp.ExitSuccess, jsonExit);
                Assert.Equal(string.Empty, jsonErr);
                Assert.True(File.Exists(oggPath));

                OggVorbisInfo validated = AudioTranscoder.ValidateOggVorbis(File.ReadAllBytes(oggPath));
                Assert.Equal(48000, validated.SampleRate);
                Assert.Equal(2, validated.Channels);

                using JsonDocument doc = JsonDocument.Parse(jsonOut);
                Assert.Equal(Path.GetFullPath(wavPath), doc.RootElement.GetProperty("input").GetString());
                Assert.Equal(Path.GetFullPath(oggPath), doc.RootElement.GetProperty("output").GetString());
                Assert.Equal(48000, doc.RootElement.GetProperty("sampleRate").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("channels").GetInt32());
                Assert.Equal(validated.FileSizeBytes, doc.RootElement.GetProperty("fileSizeBytes").GetInt32());

                var (textExit, textOut, textErr) = RunCli(
                    "convert-audio", wavPath, "--out", oggMonoPath, "--sample-rate", "44100", "--channels", "1", "--quality", "4");
                Assert.Equal(NativeModsCliApp.ExitSuccess, textExit);
                Assert.Equal(string.Empty, textErr);
                Assert.Contains("44100Hz, 1ch Vorbis", textOut, StringComparison.Ordinal);

                OggVorbisInfo monoValidated = AudioTranscoder.ValidateOggVorbis(File.ReadAllBytes(oggMonoPath));
                Assert.Equal(44100, monoValidated.SampleRate);
                Assert.Equal(1, monoValidated.Channels);

                // Verify a failed transcode does not clobber an existing output file and cleans up temp staging.
                string corruptIn = Path.Combine(tempDir, "corrupt.wav");
                File.WriteAllBytes(corruptIn, [0x00, 0x01, 0x02, 0x03]);
                byte[] originalOut = File.ReadAllBytes(oggMonoPath);
                var (failExit, _, failErr) = RunCli("convert-audio", "--in", corruptIn, "--out", oggMonoPath);
                Assert.Equal(NativeModsCliApp.ExitFailure, failExit);
                Assert.Contains("Error:", failErr, StringComparison.Ordinal);
                Assert.Equal(originalOut, File.ReadAllBytes(oggMonoPath));
                Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
            }
            else
            {
                var (exit, _, stderr) = RunCli("convert-audio", "--in", wavPath, "--out", oggPath);
                Assert.Equal(NativeModsCliApp.ExitFailure, exit);
                Assert.Contains("ffmpeg", stderr, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    private static bool IsFfmpegAvailable()
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = "-version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null) return false;
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            Task.WaitAll([outTask, errTask], 1000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] BuildSilentPcmWav(int sampleRate = 48000, short channels = 1, int sampleCount = 480)
    {
        int dataBytes = sampleCount * channels * 2;
        byte[] wav = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wav, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wav, 12);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        return wav;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = NativeModsCliApp.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"lece-cli-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDir(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
