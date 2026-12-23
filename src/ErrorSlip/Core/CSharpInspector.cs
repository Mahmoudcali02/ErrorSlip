using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ErrorSlip.Core;

internal enum CSharpVerdict { TriviaOnly, ImportsOnly, PublicApi, Literals, Internal }

/// <summary>Uses the C# parser to tell what kind of change a file had.</summary>
internal static class CSharpInspector
{
    public static CSharpVerdict Compare(string before, string after)
    {
        var a = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(before).GetRoot();
        var b = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(after).GetRoot();

        if (SyntaxFactory.AreEquivalent(a, b, topLevel: false)) return CSharpVerdict.TriviaOnly;
        if (SyntaxFactory.AreEquivalent(WithoutUsings(a), WithoutUsings(b), topLevel: false)) return CSharpVerdict.ImportsOnly;
        if (!PublicSurface(a).SequenceEqual(PublicSurface(b))) return CSharpVerdict.PublicApi;
        // Environment variable names, routes, option names and ports live in literals.
        return Literals(a).SequenceEqual(Literals(b)) ? CSharpVerdict.Internal : CSharpVerdict.Literals;
    }

    private static CompilationUnitSyntax WithoutUsings(CompilationUnitSyntax root) => root.WithUsings(default);

    private static IEnumerable<string> Literals(SyntaxNode root) =>
        root.DescendantTokens()
            .Where(t => t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.NumericLiteralToken)
                        || t.IsKind(SyntaxKind.InterpolatedStringTextToken)
                        || t.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                        || t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken))
            .Select(t => t.ValueText)
            .Order(StringComparer.Ordinal);

    private static List<string> PublicSurface(SyntaxNode root)
    {
        var list = new List<string>();
        foreach (var member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (member is BaseNamespaceDeclarationSyntax or GlobalStatementSyntax || !IsVisible(member)) continue;
            var owner = string.Join(".", member.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text));
            SyntaxNode signature = member switch
            {
                TypeDeclarationSyntax t => t.WithMembers(default).WithAttributeLists(t.AttributeLists),
                MethodDeclarationSyntax m => m.WithBody(null).WithExpressionBody(null).WithSemicolonToken(default),
                ConstructorDeclarationSyntax c => c.WithBody(null).WithExpressionBody(null).WithInitializer(null).WithSemicolonToken(default),
                PropertyDeclarationSyntax { AccessorList: { } accessors } p =>
                    p.WithInitializer(null).WithSemicolonToken(default).WithAccessorList(accessors.WithAccessors(SyntaxFactory.List(
                        accessors.Accessors.Where(x => !x.Modifiers.Any(SyntaxKind.PrivateKeyword))
                            .Select(x => x.WithBody(null).WithExpressionBody(null))))),
                PropertyDeclarationSyntax p => p.WithExpressionBody(null).WithSemicolonToken(default),
                _ => member,
            };
            list.Add(owner + "|" + signature.WithoutTrivia().NormalizeWhitespace().ToFullString());
        }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    private static bool IsVisible(MemberDeclarationSyntax member)
    {
        // Enum members and interface members are public without saying so.
        if (member is EnumMemberDeclarationSyntax) return member.Parent is MemberDeclarationSyntax e && IsVisible(e);
        if (member.Parent is InterfaceDeclarationSyntax i) return IsVisible(i);
        if (!member.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword))) return false;
        return member.Ancestors().OfType<BaseTypeDeclarationSyntax>().All(t =>
            t.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword)));
    }
}
