using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LocalExile.Client.Sdk.Analyzers;

/// <summary>
/// Flags direct <c>System.Text.Json.JsonSerializer.Serialize*</c> and <c>Deserialize*</c> calls
/// in assemblies implementing <c>IClientMod</c>, which pin collectible <c>AssemblyLoadContext</c>s on .NET 10.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StjCollectibleAlcAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "LECE001";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Avoid System.Text.Json.JsonSerializer in collectible client mods",
        messageFormat:
            "Avoid calling 'JsonSerializer.{0}' in client mod code; it pins collectible " +
            "AssemblyLoadContexts on .NET 10. Use 'CollectibleJsonCodec' or " +
            "'JsonDocument'/'Utf8JsonWriter' instead.",
        category: "LocalExile.Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description:
            "On .NET 10, System.Text.Json.JsonSerializer caches metadata in a way that permanently pins " +
            "collectible AssemblyLoadContexts and prevents clean mod hot-reload. Use CollectibleJsonCodec " +
            "or low-level JsonDocument/Utf8JsonWriter APIs instead.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            return;
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static compilationContext =>
        {
            Compilation compilation = compilationContext.Compilation;
            if (!ClientModAnalysisHelpers.CompilationContainsClientMod(compilation))
            {
                return;
            }

            INamedTypeSymbol? jsonSerializerType =
                compilation.GetTypeByMetadataName("System.Text.Json.JsonSerializer");
            if (jsonSerializerType is null)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeInvocation(opContext, jsonSerializerType),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(
        OperationAnalysisContext context,
        INamedTypeSymbol jsonSerializerType)
    {
        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        IMethodSymbol method = invocation.TargetMethod;
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, jsonSerializerType))
        {
            return;
        }

        string name = method.Name;
        if (!name.StartsWith("Serialize", StringComparison.Ordinal)
            && !name.StartsWith("Deserialize", StringComparison.Ordinal))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, invocation.Syntax.GetLocation(), name));
    }
}
