using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class SdkAnalyzersTests
{
    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzersAsync(
        string source,
        params DiagnosticAnalyzer[] analyzers)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(JsonSerializer).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IClientMod).Assembly.Location),
        };

        string? runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            string sysRuntime = Path.Combine(runtimeDir, "System.Runtime.dll");
            if (File.Exists(sysRuntime))
            {
                refs.Add(MetadataReference.CreateFromFile(sysRuntime));
            }

            string sysCollections = Path.Combine(runtimeDir, "System.Collections.dll");
            if (File.Exists(sysCollections))
            {
                refs.Add(MetadataReference.CreateFromFile(sysCollections));
            }
        }

        var compilation = CSharpCompilation.Create(
            assemblyName: "TestModAssembly",
            syntaxTrees: [tree],
            references: refs,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var withAnalyzers = compilation.WithAnalyzers(ImmutableArray.Create(analyzers));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task Lece001_FlagsJsonSerializerInClientMod()
    {
        const string source = """
            using System.Text.Json;
            using LocalExile.Client.Sdk;

            public sealed class SampleMod : IClientMod
            {
                public void Load(IClientContext context)
                {
                    string json = JsonSerializer.Serialize(new { A = 1 });
                    _ = JsonSerializer.Deserialize<int>(json);
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzersAsync(source, new StjCollectibleAlcAnalyzer());

        Assert.Equal(2, diags.Length);
        Assert.All(diags, d => Assert.Equal("LECE001", d.Id));
        Assert.Contains(
            diags,
            d => d.GetMessage(CultureInfo.InvariantCulture).Contains("CollectibleJsonCodec", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lece001_IgnoresCollectibleJsonCodecAndNonModAssemblies()
    {
        const string safeModSource = """
            using System.Text.Json;
            using LocalExile.Client.Sdk;
            using LocalExile.Client.Sdk.Protocol;

            public sealed class SafeMod : IClientMod
            {
                public void Load(IClientContext context)
                {
                    string json = CollectibleJsonCodec.Serialize(new { A = 1 });
                    using JsonDocument doc = JsonDocument.Parse(json);
                    _ = doc.RootElement.ValueKind;
                }
            }
            """;

        const string nonModSource = """
            using System.Text.Json;

            public sealed class RegularTool
            {
                public string Run() => JsonSerializer.Serialize(new { A = 1 });
            }
            """;

        Assert.Empty(await RunAnalyzersAsync(safeModSource, new StjCollectibleAlcAnalyzer()));
        Assert.Empty(await RunAnalyzersAsync(nonModSource, new StjCollectibleAlcAnalyzer()));
    }

    [Fact]
    public async Task Lece002_FlagsIgnoredSdkDisposableReturnValue()
    {
        const string source = """
            using LocalExile.Client.Sdk;

            public sealed class LeakyMod : IClientMod
            {
                public void Load(IClientContext context)
                {
                    context.Game.Input.OnKey(_ => { });
                    context.Game.Overlay.RegisterRenderer("test", _ => { });
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzersAsync(source, new UntrackedDisposableAnalyzer());

        Assert.Equal(2, diags.Length);
        Assert.All(diags, d => Assert.Equal("LECE002", d.Id));
        Assert.Contains(
            diags, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("OnKey", StringComparison.Ordinal));
        Assert.Contains(
            diags,
            d => d.GetMessage(CultureInfo.InvariantCulture).Contains("RegisterRenderer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lece002_AllowsTrackedStoredOrUsingDisposables()
    {
        const string source = """
            using System;
            using LocalExile.Client.Sdk;

            public sealed class CleanMod : IClientMod
            {
                private IDisposable? _sub;

                public void Load(IClientContext context)
                {
                    context.TrackDisposable(context.Game.Input.OnKey(_ => { }));
                    _sub = context.Game.Overlay.RegisterRenderer("clean", _ => { });
                    using IDisposable temp = context.Game.Input.OnKey(_ => { });
                }

                public void Unload() => _sub?.Dispose();
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzersAsync(source, new UntrackedDisposableAnalyzer());

        Assert.Empty(diags);
    }

    [Fact]
    public async Task Lece002_FlagsNullConditionalSdkDisposableCalls()
    {
        const string source = """
            using LocalExile.Client.Sdk;

            public sealed class NullCondLeakyMod : IClientMod
            {
                public void Load(IClientContext context)
                {
                    context.Game.Overlay?.RegisterRenderer("test", _ => { });
                    context.Game.Input?.OnKey(_ => { });
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzersAsync(source, new UntrackedDisposableAnalyzer());

        Assert.Equal(2, diags.Length);
        Assert.All(diags, d => Assert.Equal("LECE002", d.Id));
        Assert.Contains(
            diags,
            d => d.GetMessage(CultureInfo.InvariantCulture).Contains("RegisterRenderer", StringComparison.Ordinal));
        Assert.Contains(
            diags, d => d.GetMessage(CultureInfo.InvariantCulture).Contains("OnKey", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lece002_FlagsTimerObserverDeclarationAndOverrideSdkHandles()
    {
        const string source = """
            using System;
            using LocalExile.Client.Sdk;
            using LocalExile.Client.Sdk.Engine;
            using LocalExile.Client.Sdk.Extend;

            public sealed class ExtraLeakyMod : IClientMod
            {
                public void Load(IClientContext context)
                {
                    context.Scheduler.RunAfter(TimeSpan.FromSeconds(1), () => { });
                    context.Scheduler.RunEvery(TimeSpan.FromSeconds(1), () => { });
                    context.Game.PacketObserver.ObservePackets(PacketObserverFlags.All, _ => { });
                    context.Game.Content.DeclareOverlay(new ObjectOverlayDeclaration("test.ot", ""));
                    context.Game.LeagueCategory.Override(LeagueCategoryUse.SentinelPanel, 1);
                    context.Game.ActionPresentation.OverrideProjectileRow("fireball", 1);
                    context.Game.ActionPresentation.SetProjectilePolicy("fireball", new ProjectilePresentationPolicy(ProjectilePolicyMode.SuppressClientPredicted));
                    context.Game.ActionPresentation.SetAnimationOverride("fireball", new AnimationSelectionOverride());
                }
            }
            """;

        ImmutableArray<Diagnostic> diags = await RunAnalyzersAsync(source, new UntrackedDisposableAnalyzer());

        Assert.Equal(8, diags.Length);
        Assert.All(diags, d => Assert.Equal("LECE002", d.Id));
        string[] expectedMethods =
        [
            "RunAfter",
            "RunEvery",
            "ObservePackets",
            "DeclareOverlay",
            "Override",
            "OverrideProjectileRow",
            "SetProjectilePolicy",
            "SetAnimationOverride",
        ];
        foreach (string method in expectedMethods)
        {
            Assert.Contains(
                diags,
                d => d.GetMessage(CultureInfo.InvariantCulture).Contains(method, StringComparison.Ordinal));
        }
    }
}
