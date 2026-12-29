using Microsoft.CodeAnalysis;

namespace LocalExile.Client.Sdk.Analyzers;

internal static class ClientModAnalysisHelpers
{
    private const string ClientModMetadataName = "LocalExile.Client.Sdk.IClientMod";
    private const string SdkNamespacePrefix = "LocalExile.Client.Sdk";

    public static bool CompilationContainsClientMod(Compilation compilation)
    {
        INamedTypeSymbol? clientModInterface = compilation.GetTypeByMetadataName(ClientModMetadataName);
        if (clientModInterface is null)
        {
            return false;
        }

        return NamespaceContainsClientMod(compilation.Assembly.GlobalNamespace, clientModInterface);
    }

    public static bool IsInSdkNamespace(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        string ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return string.Equals(ns, SdkNamespacePrefix, System.StringComparison.Ordinal)
            || ns.StartsWith(SdkNamespacePrefix + ".", System.StringComparison.Ordinal);
    }

    public static bool ImplementsDisposable(ITypeSymbol? type, INamedTypeSymbol disposableInterface)
    {
        if (type is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(type, disposableInterface))
        {
            return true;
        }

        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface, disposableInterface))
            {
                return true;
            }
        }

        return false;
    }

    private static bool NamespaceContainsClientMod(
        INamespaceSymbol ns,
        INamedTypeSymbol clientModInterface)
    {
        foreach (INamedTypeSymbol type in ns.GetTypeMembers())
        {
            if (TypeOrNestedImplements(type, clientModInterface))
            {
                return true;
            }
        }

        foreach (INamespaceSymbol child in ns.GetNamespaceMembers())
        {
            if (NamespaceContainsClientMod(child, clientModInterface))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TypeOrNestedImplements(
        INamedTypeSymbol type,
        INamedTypeSymbol clientModInterface)
    {
        if (!type.IsAbstract && type.TypeKind is TypeKind.Class or TypeKind.Struct)
        {
            foreach (INamedTypeSymbol iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface, clientModInterface))
                {
                    return true;
                }
            }
        }

        foreach (INamedTypeSymbol nested in type.GetTypeMembers())
        {
            if (TypeOrNestedImplements(nested, clientModInterface))
            {
                return true;
            }
        }

        return false;
    }
}
