using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace QClr.Analyzers
{
    /// <summary>
    /// QCLR2011: every unsafe modifier, unsafe block, native import and call into Unsafe or MemoryMarshal carries a
    /// comment containing "SAFETY:", the reviewer's reason the unchecked code is sound (the trusted base, listed by
    /// tools/qclr_tcb.py). A warning, or an error when build_property.QClrSafetyCommentsAsErrors is true.
    /// </summary>
    public sealed partial class Tier0Analyzer
    {
        #region Methods
        private static void InitializeSafety(CompilationStartAnalysisContext context, bool asErrors)
        {
            var severity = asErrors ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning;
            context.RegisterSyntaxNodeAction(c => AnalyzeUnsafeBlock(c, severity), SyntaxKind.UnsafeStatement);
            context.RegisterSyntaxNodeAction(c => AnalyzeUnsafeDeclaration(c, severity),
                SyntaxKind.ClassDeclaration, SyntaxKind.StructDeclaration, SyntaxKind.RecordDeclaration,
                SyntaxKind.RecordStructDeclaration, SyntaxKind.InterfaceDeclaration, SyntaxKind.DelegateDeclaration,
                SyntaxKind.MethodDeclaration, SyntaxKind.ConstructorDeclaration, SyntaxKind.DestructorDeclaration,
                SyntaxKind.OperatorDeclaration, SyntaxKind.ConversionOperatorDeclaration, SyntaxKind.PropertyDeclaration,
                SyntaxKind.IndexerDeclaration, SyntaxKind.FieldDeclaration, SyntaxKind.EventFieldDeclaration,
                SyntaxKind.EventDeclaration, SyntaxKind.LocalFunctionStatement);
            // strict (QClrSafetyCommentsAsErrors): a type's comment no longer covers its calls, so each method or statement
            // with one justifies it (ADR 0006 item 5)
            context.RegisterOperationAction(c => AnalyzeUncheckedCall(c, severity, typeCovers: !asErrors), OperationKind.Invocation);
        }

        private static void AnalyzeUnsafeBlock(SyntaxNodeAnalysisContext c, DiagnosticSeverity severity)
        {
            var block = (UnsafeStatementSyntax)c.Node;
            if (!Documented(block))
            {
                c.ReportDiagnostic(Unchecked(block.UnsafeKeyword.GetLocation(), severity,
                    "This unsafe block needs a // SAFETY: comment before it saying why its pointer use is sound"));
            }
        }

        // Unsafe, MemoryMarshal, Marshal, CollectionsMarshal and NativeMemory: no unsafe context needed, so the modifier
        // and block rules miss them. Covered by a comment on the call's statement, on a statement, accessor or member
        // around it, or (unless strict) on a containing type.
        private static void AnalyzeUncheckedCall(OperationAnalysisContext c, DiagnosticSeverity severity, bool typeCovers)
        {
            var call = (IInvocationOperation)c.Operation;
            var type = call.TargetMethod.ContainingType;
            // a namespace's comment doesn't count: a module is a type or narrower
            if (!IsUncheckedType(type) || IsErrorCode(call.TargetMethod) || SymbolEqualityComparer.Default.Equals(c.ContainingSymbol.ContainingType, type)
                || call.Syntax.Ancestors().Any(a => (a is StatementSyntax || a is AccessorDeclarationSyntax
                    || (a is MemberDeclarationSyntax && !(a is BaseNamespaceDeclarationSyntax) && (typeCovers || !(a is BaseTypeDeclarationSyntax))))
                    && Documented(a)))
            {
                return;
            }

            var where = typeCovers ? "on its statement, an enclosing statement or member, or its type" : "on its statement or an enclosing statement or member";
            c.ReportDiagnostic(Unchecked(call.Syntax.GetLocation(), severity,
                $"'{type.Name}.{call.TargetMethod.Name}' isn't checked by the compiler: it needs a // SAFETY: comment ({where}) saying why its use is sound"));
        }

        // System.Runtime.CompilerServices.Unsafe, System.Runtime.InteropServices.MemoryMarshal, Marshal,
        // CollectionsMarshal and NativeMemory (top-level types only)
        private static bool IsUncheckedType(INamedTypeSymbol? type) =>
            type is { ContainingType: null } && IsUncheckedName(type);

        private static bool IsUncheckedName(INamedTypeSymbol type) =>
            type is { Name: "Unsafe", ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } }
            || type is { Name: "MemoryMarshal" or "Marshal" or "CollectionsMarshal" or "NativeMemory", ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } };

        // Marshal's error-code readers and writers touch no memory
        private static bool IsErrorCode(IMethodSymbol method) =>
            method.ContainingType.Name == "Marshal" && method.Name is "GetLastPInvokeError" or "SetLastPInvokeError"
                or "GetLastWin32Error" or "GetLastSystemError" or "SetLastSystemError";

        private static Diagnostic Unchecked(Location location, DiagnosticSeverity severity, string message) =>
            Diagnostic.Create(Tier0Descriptors.undocumentedUnsafe, location, severity, null, null, message);

        private static void AnalyzeUnsafeDeclaration(SyntaxNodeAnalysisContext c, DiagnosticSeverity severity)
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
                c.ReportDiagnostic(Unchecked(@unsafe.GetLocation(), severity,
                    $"'unsafe' on {Describe(c.Node)} needs a // SAFETY: comment before the declaration saying why its pointer use is sound"));
            }
            // an import may share its containing type's comment, like a Rust extern block's
            else if (!(c.Node.Parent is BaseTypeDeclarationSyntax type && Documented(type)))
            {
                var name = c.Node is MethodDeclarationSyntax method ? method.Identifier : ((LocalFunctionStatementSyntax)c.Node).Identifier;
                c.ReportDiagnostic(Unchecked(name.GetLocation(), severity,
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
