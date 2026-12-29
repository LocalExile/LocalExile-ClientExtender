using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LocalExile.Client.Sdk.Analyzers;

/// <summary>
/// Flags ignored <see cref="IDisposable"/> return values from LECE SDK registration, subscription,
/// and hook installation methods in client mod assemblies.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UntrackedDisposableAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "LECE002";

    private static readonly string[] TrackedPrefixes =
    [
        "Register",
        "On",
        "Subscribe",
        "Install",
        "Attach",
        "Suppress",
        "RunAfter",
        "RunEvery",
        "Observe",
        "Declare",
        "Override",
        "Set",
    ];

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "Track or dispose IDisposable handle returned by LECE SDK service",
        messageFormat:
            "The IDisposable handle returned by '{0}.{1}' is ignored. " +
            "Pass it to 'context.TrackDisposable(...)', store it for Unload(), or dispose it with 'using'.",
        category: "LocalExile.Reliability",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description:
            "Subscription, registration, and hook handles returned by LECE SDK services should be stored, " +
            "disposed, or registered with IClientContext.TrackDisposable so resources are released cleanly.");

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

            INamedTypeSymbol disposableInterface =
                compilation.GetSpecialType(SpecialType.System_IDisposable);
            if (disposableInterface.TypeKind == TypeKind.Error)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                opContext => AnalyzeExpressionStatement(opContext, disposableInterface),
                OperationKind.ExpressionStatement);
        });
    }

    private static void AnalyzeExpressionStatement(
        OperationAnalysisContext context,
        INamedTypeSymbol disposableInterface)
    {
        if (context.Operation is not IExpressionStatementOperation statement)
        {
            return;
        }

        IOperation expr = statement.Operation;
        while (expr is IConditionalAccessOperation cond)
        {
            expr = cond.WhenNotNull;
        }

        if (expr is not IInvocationOperation invocation)
        {
            return;
        }

        IMethodSymbol method = invocation.TargetMethod;
        if (!ClientModAnalysisHelpers.IsInSdkNamespace(method.ContainingType))
        {
            return;
        }

        if (!HasTrackedPrefix(method.Name))
        {
            return;
        }

        if (!ClientModAnalysisHelpers.ImplementsDisposable(method.ReturnType, disposableInterface))
        {
            return;
        }

        string typeName = method.ContainingType?.Name ?? "Sdk";
        context.ReportDiagnostic(
            Diagnostic.Create(Rule, invocation.Syntax.GetLocation(), typeName, method.Name));
    }

    private static bool HasTrackedPrefix(string methodName)
    {
        for (int i = 0; i < TrackedPrefixes.Length; i++)
        {
            if (methodName.StartsWith(TrackedPrefixes[i], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
