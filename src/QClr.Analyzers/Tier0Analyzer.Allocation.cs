using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace QClr.Analyzers
{
    /// <summary>
    /// QCLR2010 (task 0022): allocation is an effect a method declares with [QClr.Rt.Allocates], and only a declaring
    /// function may reach another. Checked one function at a time: every use of an [Allocates] member (a call, a
    /// constructor, a property, an operator or conversion, a method's address or delegate, a using's Dispose, a
    /// foreach's enumerator) must sit in a function that is [Allocates] itself; an override or interface implementation
    /// can't be [Allocates] unless what it replaces is (callers through the base would miss it); and an import of a known
    /// allocating native function must be marked. Attributes travel in metadata, so libraries' marks reach programs.
    /// Not followed: calls through function pointers, and native code (trusted to be marked).
    /// </summary>
    public sealed partial class Tier0Analyzer
    {
        #region Methods
        private static void InitializeAllocation(CompilationStartAnalysisContext context)
        {
            context.RegisterOperationAction(AnalyzeAllocatingUse,
                OperationKind.Invocation, OperationKind.ObjectCreation, OperationKind.PropertyReference, OperationKind.MethodReference,
                OperationKind.Binary, OperationKind.Unary, OperationKind.Conversion, OperationKind.CompoundAssignment,
                OperationKind.Increment, OperationKind.Decrement, OperationKind.Using, OperationKind.UsingDeclaration,
                OperationKind.DeconstructionAssignment, OperationKind.RecursivePattern);
            context.RegisterSyntaxNodeAction(AnalyzeAllocatingForEach, SyntaxKind.ForEachStatement, SyntaxKind.ForEachVariableStatement);
            context.RegisterSymbolAction(AnalyzeAllocatingMember, SymbolKind.Method, SymbolKind.Property);
            // symbol actions skip local functions: an extern local function can import an allocator too
            context.RegisterOperationAction(c => CheckKnownAllocator(((ILocalFunctionOperation)c.Operation).Symbol, c.ReportDiagnostic),
                OperationKind.LocalFunction);
        }

        // a use of an [Allocates] member from a function that isn't
        private static void AnalyzeAllocatingUse(OperationAnalysisContext c)
        {
            var op = c.Operation;
            var (verb, targets) = AllocatingTargets(op, c.Compilation);
            var target = targets.FirstOrDefault(t => t != null && Allocates(t));
            if (target is null || UnderAttribute(op) || UnderNameOf(op))
            {
                return;
            }

            var function = EnclosingFunction(op, c.ContainingSymbol);
            if (AllowsAllocation(function))
            {
                return;
            }

            var location = op is IUsingOperation u ? u.Resources.Syntax.GetLocation()
                : op is IUsingDeclarationOperation d ? d.DeclarationGroup.Syntax.GetLocation()
                : op.Syntax.GetLocation();
            c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.allocation, location, Message(function, verb, target)));
        }

        // foreach's GetEnumerator, MoveNext, Current and Dispose
        private static void AnalyzeAllocatingForEach(SyntaxNodeAnalysisContext c)
        {
            var node = (CommonForEachStatementSyntax)c.Node;
            var info = c.SemanticModel.GetForEachStatementInfo(node);
            // DisposeMethod is IDisposable.Dispose for an enumerator that implements it: check the enumerator's own
            var dispose = info.DisposeMethod is { } d && IsDisposableDispose(d) && info.GetEnumeratorMethod?.ReturnType is { } enumerator
                ? DisposeMethod(enumerator, c.SemanticModel.Compilation)
                : info.DisposeMethod;
            var deconstruct = node is ForEachVariableStatementSyntax variables
                ? DeconstructMethods(c.SemanticModel.GetDeconstructionInfo(variables))
                : Enumerable.Empty<ISymbol?>();
            var members = new ISymbol?[] { info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty, dispose }.Concat(deconstruct);
            var target = members.FirstOrDefault(m => m != null && Allocates(m));
            if (target is null)
            {
                return;
            }

            var function = c.SemanticModel.GetEnclosingSymbol(node.SpanStart, c.CancellationToken);
            if (!AllowsAllocation(function))
            {
                c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.allocation, node.ForEachKeyword.GetLocation(),
                    Message(function, "enumerates with", target)));
            }
        }

        // overrides and implementations that add [Allocates], and unmarked imports of known allocating functions
        private static void AnalyzeAllocatingMember(SymbolAnalysisContext c)
        {
            var symbol = c.Symbol;
            if (symbol is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet })
            {
                return;
            }

            var location = symbol.Locations.FirstOrDefault();
            if (symbol is IMethodSymbol method)
            {
                CheckKnownAllocator(method, c.ReportDiagnostic);
            }

            if (!Allocates(symbol))
            {
                return;
            }

            // IDisposable.Dispose is exempt: using and foreach are checked against the concrete Dispose instead, and
            // Tier 0 can't box to reach it through the interface (a generic `where T : IDisposable` call is the gap)
            foreach (var replaced in Replaced(symbol).Where(r => !Allocates(r) && !IsDisposableDispose(r)))
            {
                c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.allocation, location,
                    $"'{symbol.Name}' is [Allocates] but replaces '{replaced.ContainingType?.Name}.{replaced.Name}', which isn't: code calling through '{replaced.ContainingType?.Name}' would allocate unchecked. Mark '{replaced.Name}' [Allocates] too, or don't allocate here"));
            }
        }

        // an import of a known allocating native function must be [Allocates]; without EntryPoint, the method's name is
        // the symbol (Unix P/Invoke binds it exactly)
        private static void CheckKnownAllocator(IMethodSymbol method, System.Action<Diagnostic> report)
        {
            if (method.GetDllImportData() is { } import && knownAllocators.Contains(import.EntryPointName ?? method.Name)
                && !Allocates(method))
            {
                var entry = import.EntryPointName ?? method.Name;
                report(Diagnostic.Create(Tier0Descriptors.allocation, method.Locations.FirstOrDefault(),
                    $"Native function '{entry}' allocates or frees memory or a kernel resource: mark '{method.Name}' [Allocates] (QClr.Rt), so its callers must be too"));
            }
        }

        // what the operation uses, and how
        private static (string Verb, IEnumerable<ISymbol?> Targets) AllocatingTargets(IOperation op, Compilation compilation) => op switch
        {
            IInvocationOperation call => ("calls", new ISymbol?[] { call.TargetMethod }),
            IObjectCreationOperation creation => ("calls constructor", new ISymbol?[] { creation.Constructor }),
            IPropertyReferenceOperation property => ("uses property", new ISymbol?[] { AccessorUsed(property) }),
            IMethodReferenceOperation reference => ("takes a reference to", new ISymbol?[] { reference.Method }),
            IBinaryOperation binary => ("uses operator", new ISymbol?[] { binary.OperatorMethod }),
            IUnaryOperation unary => ("uses operator", new ISymbol?[] { unary.OperatorMethod }),
            IConversionOperation conversion => ("uses conversion", new ISymbol?[] { conversion.OperatorMethod }),
            ICompoundAssignmentOperation compound => ("uses operator", new ISymbol?[] { compound.OperatorMethod }),
            IIncrementOrDecrementOperation step => ("uses operator", new ISymbol?[] { step.OperatorMethod }),
            IUsingOperation usingStatement => ("disposes with", ResourceTypes(usingStatement.Resources).Select(t => DisposeMethod(t, compilation))),
            IUsingDeclarationOperation declaration => ("disposes with", ResourceTypes(declaration.DeclarationGroup).Select(t => DisposeMethod(t, compilation))),
            IDeconstructionAssignmentOperation deconstruction when deconstruction.Syntax is AssignmentExpressionSyntax assignment
                && deconstruction.SemanticModel is { } model => ("deconstructs with", DeconstructMethods(model.GetDeconstructionInfo(assignment))),
            IRecursivePatternOperation pattern => ("deconstructs with", new ISymbol?[] { pattern.DeconstructSymbol }),
            _ => ("uses", Enumerable.Empty<ISymbol?>()),
        };

        // a read uses the getter, an assignment the setter, a compound assignment or ++/-- both (the property, which
        // counts a mark on either accessor); a mark on the property itself covers every use
        private static ISymbol AccessorUsed(IPropertyReferenceOperation reference)
        {
            var property = reference.Property;
            var parent = reference.Parent;
            return parent switch
            {
                ISimpleAssignmentOperation assignment when assignment.Target == reference => (ISymbol?)property.SetMethod ?? property,
                ICompoundAssignmentOperation compound when compound.Target == reference => property,
                ICoalesceAssignmentOperation coalesce when coalesce.Target == reference => property,
                IIncrementOrDecrementOperation step when step.Target == reference => property,
                IDeconstructionAssignmentOperation or ITupleOperation => property,
                _ => (ISymbol?)property.GetMethod ?? property,
            };
        }

        // a deconstruction's Deconstruct methods, nested ones included
        private static IEnumerable<ISymbol?> DeconstructMethods(DeconstructionInfo info) =>
            new ISymbol?[] { info.Method }.Concat(info.Nested.SelectMany(DeconstructMethods));

        private static IEnumerable<ITypeSymbol> ResourceTypes(IOperation resources) => resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(d => d.Declarators).Select(d => d.Symbol.Type)
            : resources.Type is { } type ? new[] { type } : Enumerable.Empty<ITypeSymbol>();

        // IDisposable.Dispose's implementation, or a ref struct's pattern Dispose()
        private static IMethodSymbol? DisposeMethod(ITypeSymbol type, Compilation compilation)
        {
            var dispose = compilation.GetSpecialType(SpecialType.System_IDisposable).GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault();
            return (dispose != null ? type.FindImplementationForInterfaceMember(dispose) as IMethodSymbol : null)
                ?? type.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault(m => !m.IsStatic && m.Parameters.Length == 0);
        }

        // the members a method or property overrides or implements
        private static IEnumerable<ISymbol> Replaced(ISymbol symbol)
        {
            var overridden = symbol switch
            {
                IMethodSymbol m => (ISymbol?)m.OverriddenMethod,
                IPropertySymbol p => p.OverriddenProperty,
                _ => null,
            };
            if (overridden != null)
            {
                yield return overridden;
            }

            if (symbol.ContainingType is not { } type)
            {
                yield break;
            }

            foreach (var member in type.AllInterfaces.SelectMany(i => i.GetMembers()).Where(m => m.Kind == symbol.Kind))
            {
                if (SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(member), symbol))
                {
                    yield return member;
                }
            }
        }

        // the innermost local function or lambda, else the member the operation is in
        private static ISymbol? EnclosingFunction(IOperation op, ISymbol? containing)
        {
            for (var p = op.Parent; p != null; p = p.Parent)
            {
                if (p is ILocalFunctionOperation local)
                {
                    return local.Symbol;
                }

                if (p is IAnonymousFunctionOperation lambda)
                {
                    return lambda.Symbol;
                }
            }

            return containing;
        }

        // only a function (method, constructor, accessor, local function, lambda) can be marked; initializers can't
        private static bool AllowsAllocation(ISymbol? function) => function is IMethodSymbol method && Allocates(method);

        private static bool Allocates(ISymbol symbol) => symbol switch
        {
            IMethodSymbol m => Marked(m.OriginalDefinition) || (m.AssociatedSymbol is IPropertySymbol p && Marked(p.OriginalDefinition))
                || (m.ReducedFrom != null && Marked(m.ReducedFrom)),
            IPropertySymbol p => Marked(p.OriginalDefinition) || (p.GetMethod != null && Marked(p.GetMethod.OriginalDefinition))
                || (p.SetMethod != null && Marked(p.SetMethod.OriginalDefinition)),
            _ => false,
        };

        private static bool Marked(ISymbol symbol) => symbol.GetAttributes().Any(a => a.AttributeClass is
        {
            Name: "AllocatesAttribute",
            ContainingNamespace: { Name: "Rt", ContainingNamespace: { Name: "QClr", ContainingNamespace.IsGlobalNamespace: true } },
        });

        private static bool IsDisposableDispose(ISymbol symbol) =>
            symbol is IMethodSymbol { Name: "Dispose", ContainingType.SpecialType: SpecialType.System_IDisposable };

        private static bool UnderNameOf(IOperation op)
        {
            for (var p = op.Parent; p != null; p = p.Parent)
            {
                if (p is INameOfOperation)
                {
                    return true;
                }
            }

            return false;
        }

        private static string Message(ISymbol? function, string verb, ISymbol target)
        {
            var caller = function switch
            {
                IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } => "This lambda",
                IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet, AssociatedSymbol: { } p } => $"'{p.Name}'",
                IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } m => $"'{m.ContainingType.Name}' constructor",
                IMethodSymbol m => $"'{m.Name}'",
                { } other => $"The initializer of '{other.Name}'",
                null => "This code",
            };
            var name = target switch
            {
                IMethodSymbol { MethodKind: MethodKind.Constructor } ctor => ctor.ContainingType.Name,
                IMethodSymbol { AssociatedSymbol: IPropertySymbol p } => $"{p.ContainingType?.Name}.{p.Name}",
                _ => $"{target.ContainingType?.Name}.{target.Name}",
            };
            var fix = function is IMethodSymbol
                ? "mark it [Allocates] (QClr.Rt) as start-up or shutdown code, or move the call into such a method"
                : "move it into a method marked [Allocates] (QClr.Rt)";
            return $"{caller} {verb} '{name}', which allocates or frees ([Allocates]), but isn't [Allocates] itself: {fix}";
        }
        #endregion

        #region Fields
        /// <summary>
        /// libc and QNX functions that allocate or free memory or kernel objects (mappings, channels, connections, names,
        /// threads, timers): an import of one must be [Allocates]. File descriptors aren't included.
        /// </summary>
        internal static readonly ImmutableHashSet<string> knownAllocators = ImmutableHashSet.Create(System.StringComparer.Ordinal,
            "malloc", "calloc", "realloc", "reallocarray", "free", "posix_memalign", "aligned_alloc", "memalign", "valloc",
            "strdup", "strndup", "mmap", "mmap64", "munmap", "mremap", "mmap_device_memory", "munmap_device_memory",
            "posix_typed_mem_open", "shm_open", "shm_unlink", "ChannelCreate", "ChannelCreate_r", "ChannelDestroy",
            "ChannelDestroy_r", "ConnectAttach", "ConnectAttach_r", "ConnectDetach", "ConnectDetach_r", "name_attach",
            "name_detach", "name_open", "name_close", "pthread_create", "timer_create", "timer_delete", "TimerCreate",
            "TimerDestroy", "TimerCreate_r", "TimerDestroy_r", "InterruptAttach", "InterruptAttachEvent", "InterruptDetach",
            "InterruptAttach_r", "InterruptAttachEvent_r", "InterruptDetach_r", "ThreadCreate", "ThreadCreate_r",
            "ChannelCreatePulsePool", "sem_open", "mq_open", "dlopen", "dlclose", "posix_spawn", "shm_ctl");
        #endregion
    }
}
