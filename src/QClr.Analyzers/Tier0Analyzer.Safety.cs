using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace QClr.Analyzers
{
    /// <summary>
    /// QCLR2011: every unsafe modifier, unsafe block and native import carries a comment containing "SAFETY:", the
    /// reviewer's reason the unchecked code is sound (the trusted base, listed by tools/qclr_tcb.py).
    /// </summary>
    public sealed partial class Tier0Analyzer
    {
        #region Methods
        private static void InitializeSafety(AnalysisContext context)
        {
            context.RegisterSyntaxNodeAction(AnalyzeUnsafeBlock, SyntaxKind.UnsafeStatement);
            context.RegisterSyntaxNodeAction(AnalyzeUnsafeDeclaration,
                SyntaxKind.ClassDeclaration, SyntaxKind.StructDeclaration, SyntaxKind.RecordDeclaration,
                SyntaxKind.RecordStructDeclaration, SyntaxKind.InterfaceDeclaration, SyntaxKind.DelegateDeclaration,
                SyntaxKind.MethodDeclaration, SyntaxKind.ConstructorDeclaration, SyntaxKind.DestructorDeclaration,
                SyntaxKind.OperatorDeclaration, SyntaxKind.ConversionOperatorDeclaration, SyntaxKind.PropertyDeclaration,
                SyntaxKind.IndexerDeclaration, SyntaxKind.FieldDeclaration, SyntaxKind.EventFieldDeclaration,
                SyntaxKind.EventDeclaration, SyntaxKind.LocalFunctionStatement);
        }

        private static void AnalyzeUnsafeBlock(SyntaxNodeAnalysisContext c)
        {
            var block = (UnsafeStatementSyntax)c.Node;
            if (!Documented(block))
            {
                c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.undocumentedUnsafe, block.UnsafeKeyword.GetLocation(),
                    "This unsafe block needs a // SAFETY: comment before it saying why its pointer use is sound"));
            }
        }

        private static void AnalyzeUnsafeDeclaration(SyntaxNodeAnalysisContext c)
        {
            var modifiers = c.Node is MemberDeclarationSyntax member ? member.Modifiers
                : ((LocalFunctionStatementSyntax)c.Node).Modifiers;
            var @unsafe = modifiers.FirstOrDefault(m => m.IsKind(SyntaxKind.UnsafeKeyword));
            var @extern = modifiers.FirstOrDefault(m => m.IsKind(SyntaxKind.ExternKeyword));
            if (@unsafe == default && @extern == default || Documented(c.Node))
            {
                return;
            }

            if (@unsafe != default)
            {
                c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.undocumentedUnsafe, @unsafe.GetLocation(),
                    $"'unsafe' on {Describe(c.Node)} needs a // SAFETY: comment before the declaration saying why its pointer use is sound"));
            }
            // an import may share its containing type's comment, like a Rust extern block's
            else if (!(c.Node.Parent is BaseTypeDeclarationSyntax type && Documented(type)))
            {
                var name = c.Node is MethodDeclarationSyntax method ? method.Identifier : ((LocalFunctionStatementSyntax)c.Node).Identifier;
                c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.undocumentedUnsafe, name.GetLocation(),
                    $"The native import '{name.ValueText}' needs a // SAFETY: comment (on it or its type) saying what the native code does with its arguments and memory"));
            }
        }

        /// <summary>
        /// A comment containing "SAFETY:" before the node (before its attributes), or between its attributes and its
        /// modifiers.
        /// </summary>
        private static bool Documented(SyntaxNode node)
        {
            var modifiers = node switch
            {
                MemberDeclarationSyntax m when m.AttributeLists.Count > 0 => m.Modifiers,
                LocalFunctionStatementSyntax f when f.AttributeLists.Count > 0 => f.Modifiers,
                _ => default,
            };
            return Safety(node.GetLeadingTrivia()) || (modifiers.Count > 0 && Safety(modifiers[0].LeadingTrivia));
        }

        private static bool Safety(SyntaxTriviaList trivia) =>
            trivia.Any(t =>
                (t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                 t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)) &&
                t.ToFullString().Contains("SAFETY:"));

        private static string Describe(SyntaxNode node) => node switch
        {
            BaseTypeDeclarationSyntax type => $"'{type.Identifier.ValueText}'",
            DelegateDeclarationSyntax d => $"'{d.Identifier.ValueText}'",
            MethodDeclarationSyntax m => $"'{m.Identifier.ValueText}'",
            LocalFunctionStatementSyntax f => $"'{f.Identifier.ValueText}'",
            ConstructorDeclarationSyntax ctor => $"the '{ctor.Identifier.ValueText}' constructor",
            PropertyDeclarationSyntax p => $"'{p.Identifier.ValueText}'",
            EventDeclarationSyntax e => $"'{e.Identifier.ValueText}'",
            BaseFieldDeclarationSyntax f => $"'{string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.ValueText))}'",
            _ => "this declaration",
        };
        #endregion
    }
}
