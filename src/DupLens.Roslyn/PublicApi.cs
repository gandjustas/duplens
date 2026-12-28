using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace DupLens.Roslyn;

/// <summary>Hash of everything a dependent project can bind to (§9). It changes rarely, so editing a library's
/// internals does not invalidate its dependents, and a missed detail would serve them stale units.</summary>
public static class PublicApi
{
    private static readonly SymbolDisplayFormat Format = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints |
            SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters |
            SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeAccessibility |
            SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeRef |
            SymbolDisplayMemberOptions.IncludeConstantValue | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
        extensionMethodStyle: SymbolDisplayExtensionMethodStyle.StaticMethod,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut |
            SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue |
            SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeMemberKeyword,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static string Hash(Compilation compilation)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string line) => sha.AppendData(Encoding.UTF8.GetBytes(line + "\n"));

        var friends = compilation.Assembly.GetAttributes()
            .Where(a => a.AttributeClass?.Name == "InternalsVisibleToAttribute")
            .Select(a => a.ConstructorArguments.FirstOrDefault().Value as string ?? "").Order(StringComparer.Ordinal).ToList();
        friends.ForEach(f => Add("friend " + f));
        bool Visible(ISymbol s) => s.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal ||
            friends.Count > 0 && s.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedAndInternal;

        // Overload priority, obsolete errors, caller info and other attributes change what a call binds to.
        void AddAttributes(ISymbol symbol, string place)
        {
            foreach (string attribute in symbol.GetAttributes().Select(a => a.ToString() ?? "").Order(StringComparer.Ordinal)) Add($"[{place}{attribute}]");
        }

        void Walk(INamespaceOrTypeSymbol container)
        {
            foreach (var type in container.GetTypeMembers().Where(Visible))
            {
                Add($"{type.DeclaredAccessibility} static={type.IsStatic} abstract={type.IsAbstract} sealed={type.IsSealed} {type.ToDisplayString(Format)}" +
                    $" : {type.BaseType?.ToDisplayString(Format)}, {string.Join(", ", type.Interfaces.Select(i => i.ToDisplayString(Format)))}" +
                    $" enum={type.EnumUnderlyingType?.ToDisplayString(Format)}");
                AddAttributes(type, "");
                foreach (var member in type.GetMembers().Where(m => m is not INamedTypeSymbol && Visible(m)))
                {
                    Add(member.ToDisplayString(Format));
                    AddAttributes(member, "");
                    foreach (var parameter in (member as IMethodSymbol)?.Parameters ?? (member as IPropertySymbol)?.Parameters ?? [])
                        AddAttributes(parameter, parameter.Name + " ");
                }
                Walk(type);
            }
            if (container is INamespaceSymbol ns)
                foreach (var child in ns.GetNamespaceMembers()) Walk(child);
        }
        Walk(compilation.Assembly.GlobalNamespace);
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
