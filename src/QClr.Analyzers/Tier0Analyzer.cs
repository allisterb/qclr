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
    /// Reports C# that Tier 0 (netrt1.0) can't run, at the source line while editing (spec 0020): heap objects (QCLR2001),
    /// arrays (QCLR2002), boxing (QCLR2003), delegates and events (QCLR2004), throw (QCLR2005), catch (QCLR2006), string
    /// operations (QCLR2007), lock/async/typeof (QCLR2008) and DllImports other than libc or a declared module
    /// (QCLR2009). The link-time checks (QCLR1063) stay the authority; this is the early warning. Built against Roslyn
    /// 4.8, which has no ICollectionExpressionOperation, so collection expressions are read from syntax.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed partial class Tier0Analyzer : DiagnosticAnalyzer
    {
        #region Properties
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = Tier0Descriptors.All;
        #endregion

        #region Methods
        public override void Initialize(AnalysisContext context)
        {
            context.EnableConcurrentExecution();
            // generated code runs on Tier 0 too
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
            context.RegisterCompilationStartAction(start =>
            {
                var options = start.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
                // QClrAnalyzerRules=safety: QCLR2011 only, for QCLR's own trusted libraries (QClr.Rt, QClr.Qnx.Mono), which
                // aren't Tier 0 programs. Ignored where QClr.Rt is referenced (every Tier 0 program and library), so a
                // .globalconfig can't switch the Tier 0 rules off; QClr.Sdk also warns (QCLR1077) if the property is set.
                if (!SafetyOnly(options) || ReferencesQClrRt(start.Compilation))
                {
                    InitializeSubset(start);
                    InitializeAllocation(start);
                }

                InitializeSafety(start, SafetyAsErrors(options));
            });
        }

        /// <summary>build_property.QClrAnalyzerRules is "safety" (case-insensitive).</summary>
        internal static bool SafetyOnly(AnalyzerConfigOptions options) =>
            options.TryGetValue("build_property.QClrAnalyzerRules", out var value)
            && string.Equals(value.Trim(), "safety", System.StringComparison.OrdinalIgnoreCase);

        /// <summary>The compilation references an assembly named QClr.Rt: a Tier 0 program or library.</summary>
        internal static bool ReferencesQClrRt(Compilation compilation) =>
            compilation.ReferencedAssemblyNames.Any(a => a.Name == "QClr.Rt");

        /// <summary>build_property.QClrSafetyCommentsAsErrors is "true": QCLR2011 is reported as an error.</summary>
        internal static bool SafetyAsErrors(AnalyzerConfigOptions options) =>
            options.TryGetValue("build_property.QClrSafetyCommentsAsErrors", out var value)
            && string.Equals(value.Trim(), "true", System.StringComparison.OrdinalIgnoreCase);

        // QCLR2001-2009
        private static void InitializeSubset(CompilationStartAnalysisContext context)
        {
            context.RegisterOperationAction(AnalyzeObjectCreation,
                OperationKind.ObjectCreation, OperationKind.AnonymousObjectCreation, OperationKind.TypeParameterObjectCreation);
            context.RegisterOperationAction(AnalyzeArrayCreation, OperationKind.ArrayCreation);
            context.RegisterSyntaxNodeAction(AnalyzeCollectionExpression, SyntaxKind.CollectionExpression);
            context.RegisterOperationAction(AnalyzeConversion, OperationKind.Conversion);
            context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
            context.RegisterOperationAction(AnalyzePattern, OperationKind.DeclarationPattern, OperationKind.TypePattern, OperationKind.RecursivePattern);
            context.RegisterOperationAction(AnalyzeDelegate, OperationKind.DelegateCreation, OperationKind.EventAssignment);
            context.RegisterSymbolAction(AnalyzeEvent, SymbolKind.Event);
            context.RegisterOperationAction(AnalyzeThrow, OperationKind.Throw);
            context.RegisterOperationAction(AnalyzeCatch, OperationKind.CatchClause);
            context.RegisterOperationAction(AnalyzeString, OperationKind.Binary, OperationKind.CompoundAssignment, OperationKind.InterpolatedString);
            context.RegisterOperationAction(AnalyzeStringCase, OperationKind.ConstantPattern, OperationKind.CaseClause);
            context.RegisterOperationAction(AnalyzeUnsupported, OperationKind.Lock, OperationKind.TypeOf, OperationKind.Await);
            context.RegisterSyntaxNodeAction(AnalyzeAsync, SyntaxKind.MethodDeclaration, SyntaxKind.LocalFunctionStatement,
                SyntaxKind.ParenthesizedLambdaExpression, SyntaxKind.SimpleLambdaExpression, SyntaxKind.AnonymousMethodExpression);
            var modules = DeclaredModules(context.Options.AnalyzerConfigOptionsProvider.GlobalOptions);
            context.RegisterSymbolAction(c => CheckDllImport((IMethodSymbol)c.Symbol, modules, c.ReportDiagnostic, c.CancellationToken), SymbolKind.Method);
            // symbol actions skip local functions
            context.RegisterOperationAction(c => CheckDllImport(((ILocalFunctionOperation)c.Operation).Symbol, modules, c.ReportDiagnostic, c.CancellationToken),
                OperationKind.LocalFunction);
        }

        /// <summary>
        /// The project's QClrNativeSource modules (the SDK's QClrNativeModules, comma-separated: the editorconfig parser
        /// cuts a value at ';' or '#'; task 0022).
        /// </summary>
        internal static ImmutableHashSet<string> DeclaredModules(AnalyzerConfigOptions options) =>
            options.TryGetValue("build_property.QClrNativeModules", out var value)
                ? value.Split(',').Select(m => m.Trim()).Where(m => m.Length > 0).ToImmutableHashSet(System.StringComparer.Ordinal)
                : ImmutableHashSet<string>.Empty;

        /// <summary>
        /// Whether ILCompiler binds <paramref name="module"/> to a declared module: on Linux targets it also tries the name
        /// without ".so", without "lib", and without both (ConfigurablePInvokePolicy.ModuleNameVariations). Ordinal.
        /// </summary>
        internal static bool IsDeclared(string module, ImmutableHashSet<string> modules)
        {
            if (modules.IsEmpty)
            {
                return false;
            }

            var bare = module.EndsWith(".so", System.StringComparison.Ordinal) ? module.Substring(0, module.Length - 3) : module;
            return modules.Contains(module) || modules.Contains(bare) ||
                (bare.StartsWith("lib", System.StringComparison.Ordinal) && modules.Contains(bare.Substring(3)));
        }

        // QCLR2001
        private static void AnalyzeObjectCreation(OperationAnalysisContext c)
        {
            var op = c.Operation;
            if (UnderAttribute(op))
            {
                return;
            }

            switch (op)
            {
                // the exception of a throw (through its conversion to Exception): QCLR2005 reports the throw
                case IObjectCreationOperation when op.Parent is IThrowOperation || op.Parent is IConversionOperation { IsImplicit: true, Parent: IThrowOperation }:
                    break;
                case IObjectCreationOperation { Type: { IsReferenceType: true } type }:
                    var name = Display(type);
                    if (InStaticInitialization(op, c.ContainingSymbol))
                    {
                        Report(c, Tier0Descriptors.heapObject, op.Syntax, warning: true,
                            $"'new {name}' in static initialization links only if ILCompiler pre-initializes it; if it can't, the link fails (QCLR1063)");
                    }
                    else
                    {
                        Report(c, Tier0Descriptors.heapObject, op.Syntax, warning: false,
                            $"'new {name}' allocates on the heap, which Tier 0 doesn't have: use a struct, or create it once in a static readonly field");
                    }
                    break;
                case IAnonymousObjectCreationOperation:
                    Report(c, Tier0Descriptors.heapObject, op.Syntax, warning: false,
                        "An anonymous type allocates on the heap, which Tier 0 doesn't have: use a struct");
                    break;
                case ITypeParameterObjectCreationOperation { Type: { } type }:
                    Report(c, Tier0Descriptors.heapObject, op.Syntax, warning: false,
                        $"'new {type.Name}()' calls Activator.CreateInstance, which Tier 0 doesn't have: use default({type.Name}) or pass the value in");
                    break;
            }
        }

        // QCLR2002: explicit arrays and implicit params arrays
        private static void AnalyzeArrayCreation(OperationAnalysisContext c)
        {
            var array = (IArrayCreationOperation)c.Operation;
            if (UnderAttribute(array))
            {
                return;
            }

            var constantSizes = array.DimensionSizes.All(d => d.ConstantValue.HasValue);
            // a ReadOnlySpan<T> of constant elements compiles to static data (spec fact 11); one with no initializer
            // (new byte[8]) still allocates
            if (constantSizes && array.Initializer is { } elements && IsConstant(elements) && IsReadOnlySpanOfPrimitive(array.Parent?.Type, array.Type))
            {
                return;
            }

            var what = array.IsImplicit && array.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.ParamArray }
                ? $"This call's params array ('{Display(array.Type)}')"
                : $"'new {Display(array.Type)}'";
            var constant = constantSizes && (array.Initializer is null || IsConstant(array.Initializer));
            var length = array.DimensionSizes.Length == 1 ? array.DimensionSizes[0].ConstantValue.Value as int? : null;
            ReportArray(c.ReportDiagnostic, array.Syntax, what, array.Type as IArrayTypeSymbol, length,
                constant && IsStaticStore(array, c.ContainingSymbol), InStaticInitialization(array, c.ContainingSymbol));
        }

        // QCLR2002: a collection expression typed as an array (from syntax: Roslyn 4.8 has no ICollectionExpressionOperation)
        private static void AnalyzeCollectionExpression(SyntaxNodeAnalysisContext c)
        {
            var node = (CollectionExpressionSyntax)c.Node;
            // attribute arguments are metadata
            if (node.FirstAncestorOrSelf<AttributeSyntax>() != null
                || !(c.SemanticModel.GetTypeInfo(node, c.CancellationToken).ConvertedType is IArrayTypeSymbol type))
            {
                return;
            }

            var constant = node.Elements.All(e => e is ExpressionElementSyntax x && c.SemanticModel.GetConstantValue(x.Expression, c.CancellationToken).HasValue);
            var insideFunction = node.Ancestors().TakeWhile(a => !(a is MemberDeclarationSyntax))
                .Any(a => a is AnonymousFunctionExpressionSyntax || a is LocalFunctionStatementSyntax);
            ReportArray(c.ReportDiagnostic, node, $"This collection expression ('{Display(type)}')", type, node.Elements.Count,
                constant &&IsStaticStore(node, c.SemanticModel, c.ContainingSymbol, c.CancellationToken), !insideFunction && IsStaticInitializer(c.ContainingSymbol));
        }

        // QCLR2003: a concrete value type converted to object, an interface, ValueType or Enum
        private static void AnalyzeConversion(OperationAnalysisContext c)
        {
            var conversion = (IConversionOperation)c.Operation;
            // a type parameter's box is often removed by the JIT (T == null); unconstrained generic code stays allowed
            if (!conversion.GetConversion().IsBoxing || conversion.Operand.Type is null || conversion.Operand.Type is ITypeParameterSymbol
                || UnderAttribute(conversion) || InStringWork(conversion.Parent))
            {
                return;
            }

            Report(c, Tier0Descriptors.boxing, conversion.Syntax, warning: false,
                $"Converting '{Display(conversion.Operand.Type)}' to '{Display(conversion.Type)}' boxes it on the heap, which Tier 0 doesn't have: keep the value type, or use a generic method constrained to the interface");
        }

        // QCLR2003: an instance method inherited from a class (Object, ValueType, Enum) called on a concrete value type
        private static void AnalyzeInvocation(OperationAnalysisContext c)
        {
            var call = (IInvocationOperation)c.Operation;
            var method = call.TargetMethod;
            if (method.IsStatic || !method.ContainingType.IsReferenceType || !(call.Instance?.Type is { IsValueType: true } type)
                || type is ITypeParameterSymbol || UnderAttribute(call))
            {
                return;
            }

            // a type from source can override the method; QClr.Rt's (int, an enum) can't be changed by the user
            var fix = type.TypeKind != TypeKind.Enum && type.Locations.Any(l => l.IsInSource) ? $"override it in '{type.Name}'" : "avoid the call";
            Report(c, Tier0Descriptors.boxing, call.Syntax, warning: false,
                $"Calling '{method.ContainingType.Name}.{method.Name}' on '{Display(type)}', which doesn't override it, boxes the value on the heap, which Tier 0 doesn't have: {fix}");
        }

        // QCLR2003: a type pattern for a reference type (an interface, object) on a concrete value type
        private static void AnalyzePattern(OperationAnalysisContext c)
        {
            var pattern = (IPatternOperation)c.Operation;
            if (!(pattern.InputType is { IsValueType: true } input) || input is ITypeParameterSymbol || !pattern.NarrowedType.IsReferenceType)
            {
                return;
            }

            Report(c, Tier0Descriptors.boxing, pattern.Syntax, warning: false,
                $"Matching '{Display(input)}' against '{Display(pattern.NarrowedType)}' boxes it on the heap, which Tier 0 doesn't have: use a generic method constrained to the interface");
        }

        // QCLR2004: delegates, and += / -= on events
        private static void AnalyzeDelegate(OperationAnalysisContext c)
        {
            switch (c.Operation)
            {
                case IEventAssignmentOperation assignment:
                    var name = assignment.EventReference is IEventReferenceOperation reference ? reference.Event.Name : "an event";
                    Report(c, Tier0Descriptors.@delegate, assignment.Syntax, warning: false,
                        $"'{(assignment.Adds ? "+=" : "-=")}' on '{name}' needs a delegate and Delegate.Combine, which Tier 0 doesn't have: call the handler directly, or keep a function pointer (delegate*)");
                    break;
                // the event assignment above already covers its handler
                case IDelegateCreationOperation creation when !(creation.Parent is IEventAssignmentOperation):
                    var what = creation.Target is IMethodReferenceOperation method
                        ? $"Converting method '{method.Method.Name}' to '{Display(creation.Type)}'"
                        : $"A lambda or anonymous method converted to '{Display(creation.Type)}'";
                    Report(c, Tier0Descriptors.@delegate, creation.Syntax, warning: false,
                        $"{what} allocates a delegate on the heap, which Tier 0 doesn't have: call the method directly, or use a function pointer (delegate*, &Method)");
                    break;
            }
        }

        // QCLR2004: a field-like event's generated accessors call Delegate.Combine and Remove (an emit-time error otherwise)
        private static void AnalyzeEvent(SymbolAnalysisContext c)
        {
            var e = (IEventSymbol)c.Symbol;
            if (e.IsAbstract || !(e.AddMethod is { IsImplicitlyDeclared: true }) || e.Locations.Length == 0)
            {
                return;
            }

            c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.@delegate, e.Locations[0],
                $"Event '{e.Name}' stores delegates and combines them with Delegate.Combine, which Tier 0 doesn't have: keep a function pointer (delegate*) instead"));
        }

        // QCLR2005: throw statements and expressions, rethrow included
        private static void AnalyzeThrow(OperationAnalysisContext c) =>
            Report(c, Tier0Descriptors.@throw, c.Operation.Syntax, warning: false,
                "Throwing needs exception handling and a heap exception object, which Tier 0 doesn't have: call Runtime.Fail(reason, message), which prints the message and exits");

        // QCLR2006: at the catch keyword
        private static void AnalyzeCatch(OperationAnalysisContext c)
        {
            var syntax = c.Operation.Syntax;
            c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.@catch,
                syntax is CatchClauseSyntax clause ? clause.CatchKeyword.GetLocation() : syntax.GetLocation(),
                "This catch never runs: Tier 0 fails fast instead of throwing, so nothing reaches it. Remove it; try/finally stays allowed"));
        }

        // QCLR2007: concatenation, interpolation and equality of strings
        private static void AnalyzeString(OperationAnalysisContext c)
        {
            var op = c.Operation;
            switch (op)
            {
                // the outermost + of a chain, unless the compiler folds it (string and char constants)
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } add
                    when !add.ConstantValue.HasValue && !InReportedString(add.Parent) && !IsFolded(add):
                    Report(c, Tier0Descriptors.stringWork, op.Syntax, warning: false,
                        "Concatenating strings calls String.Concat, which Tier 0 doesn't have: write each part with Runtime.Write");
                    break;
                case ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }:
                    Report(c, Tier0Descriptors.stringWork, op.Syntax, warning: false,
                        "'+=' on a string calls String.Concat, which Tier 0 doesn't have: write each part with Runtime.Write");
                    break;
                // a handler (a ref struct of the user's) is fine; inside a concatenation, +=, or another interpolation, that
                // one is reported
                case IInterpolatedStringOperation interpolation when !interpolation.ConstantValue.HasValue
                    && !(interpolation.Parent is IInterpolatedStringHandlerCreationOperation) && !InReportedString(interpolation.Parent):
                    Report(c, Tier0Descriptors.stringWork, op.Syntax, warning: false,
                        "This interpolated string calls String.Format or String.Concat, which Tier 0 doesn't have: write each part with Runtime.Write");
                    break;
                // against null it's a reference comparison
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } equality
                    when equality.LeftOperand.Type?.SpecialType == SpecialType.System_String && equality.RightOperand.Type?.SpecialType == SpecialType.System_String
                    && !equality.ConstantValue.HasValue && !IsNullConstant(equality.LeftOperand) && !IsNullConstant(equality.RightOperand):
                    Report(c, Tier0Descriptors.stringWork, op.Syntax, warning: false,
                        $"Comparing strings with '{(equality.OperatorKind == BinaryOperatorKind.Equals ? "==" : "!=")}' calls String.op_Equality, which Tier 0 doesn't have: compare UTF-8 spans (\"x\"u8) element by element");
                    break;
            }
        }

        // QCLR2007: a case or pattern on a string constant; once per switch, at its first string case
        private static void AnalyzeStringCase(OperationAnalysisContext c)
        {
            var op = c.Operation;
            if (!(StringConstant(op) is { } text))
            {
                return;
            }

            var owner = op.Parent;
            while (owner != null && !(owner is ISwitchOperation || owner is ISwitchExpressionOperation || owner is IIsPatternOperation))
            {
                owner = owner.Parent;
            }

            if (owner is ISwitchOperation || owner is ISwitchExpressionOperation)
            {
                // the cases' own patterns, not their when clauses
                var cases = owner is ISwitchOperation statement
                    ? statement.Cases.SelectMany(k => k.Clauses).SelectMany(clause => clause is IPatternCaseClauseOperation p ? p.Pattern.DescendantsAndSelf() : new IOperation[] { clause })
                    : ((ISwitchExpressionOperation)owner).Arms.SelectMany(a => a.Pattern.DescendantsAndSelf());
                if (cases.Where(d => StringConstant(d) != null).OrderBy(d => d.Syntax.SpanStart).FirstOrDefault() != op)
                {
                    return;
                }

                Report(c, Tier0Descriptors.stringWork, op.Syntax, warning: false,
                    "This switch compares strings with String.op_Equality, which Tier 0 doesn't have: switch on a number, or compare UTF-8 spans (\"x\"u8) element by element");
                return;
            }

            Report(c, Tier0Descriptors.stringWork, op.Syntax, warning: false,
                $"Matching a string against \"{text}\" calls String.op_Equality, which Tier 0 doesn't have: compare UTF-8 spans (\"x\"u8) element by element");
        }

        private static string? StringConstant(IOperation op) => op switch
        {
            IConstantPatternOperation pattern => pattern.Value.ConstantValue.Value as string,
            ISingleValueCaseClauseOperation clause => clause.Value?.ConstantValue.Value as string,
            _ => null,
        };

        // QCLR2008: lock, typeof, and await outside an async function (top-level statements); async functions are reported
        // at their modifier
        private static void AnalyzeUnsupported(OperationAnalysisContext c)
        {
            var op = c.Operation;
            switch (op)
            {
                case ILockOperation:
                    c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.unsupported,
                        op.Syntax is LockStatementSyntax statement ? statement.LockKeyword.GetLocation() : op.Syntax.GetLocation(),
                        "'lock' needs Monitor, which Tier 0 doesn't have: use a pthread mutex through a libc DllImport"));
                    break;
                case ITypeOfOperation when !UnderAttribute(op):
                    Report(c, Tier0Descriptors.unsupported, op.Syntax, warning: false,
                        "'typeof' needs System.Type at run time (Type.GetTypeFromHandle), which Tier 0 doesn't have");
                    break;
                case IAwaitOperation when !op.Syntax.Ancestors().Any(a => a is AnonymousFunctionExpressionSyntax || a is LocalFunctionStatementSyntax || a is BaseMethodDeclarationSyntax):
                    Report(c, Tier0Descriptors.unsupported, op.Syntax, warning: false,
                        "'await' needs the task machinery (Task, AsyncTaskMethodBuilder), which Tier 0 doesn't have: run the work in a loop");
                    break;
            }
        }

        // QCLR2008: the async modifier of a method, local function, lambda or anonymous method
        private static void AnalyzeAsync(SyntaxNodeAnalysisContext c)
        {
            var modifiers = c.Node switch
            {
                MethodDeclarationSyntax method => method.Modifiers,
                LocalFunctionStatementSyntax function => function.Modifiers,
                AnonymousFunctionExpressionSyntax lambda => lambda.Modifiers,
                _ => default,
            };
            foreach (var modifier in modifiers.Where(m => m.IsKind(SyntaxKind.AsyncKeyword)))
            {
                c.ReportDiagnostic(Diagnostic.Create(Tier0Descriptors.unsupported, modifier.GetLocation(),
                    "'async' needs the task machinery (Task, AsyncTaskMethodBuilder), which Tier 0 doesn't have: run the work in a loop"));
            }
        }

        // QCLR2009: ILCompiler links directly only libc's imports and the declared modules' (--directpinvoke, compared
        // case-sensitively)
        private static void CheckDllImport(IMethodSymbol method, ImmutableHashSet<string> modules, System.Action<Diagnostic> report,
            System.Threading.CancellationToken cancel)
        {
            var module = method.GetDllImportData()?.ModuleName;
            if (module is null || module == "libc" || module == "libc.so" || module == "*" || IsDeclared(module, modules))
            {
                return;
            }

            // suggest the item only for a name its Module accepts ([A-Za-z0-9_]+, QCLR1074)
            var declare = module.Length > 0 && module.All(ch => ch == '_' || (ch < 0x80 && char.IsLetterOrDigit(ch)))
                ? $"Declare <QClrNativeSource Include=\"….c\" Module=\"{module}\" />, or import the function from \"libc\""
                : "Import it from a QClrNativeSource module, or from \"libc\"";
            var attribute = method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "DllImportAttribute")?.ApplicationSyntaxReference;
            report(Diagnostic.Create(Tier0Descriptors.dllImport,
                attribute?.GetSyntax(cancel).GetLocation() ?? method.Locations.FirstOrDefault(),
                $"DllImport(\"{module}\") can't be linked: Tier 0 binds imports only from libc (named exactly \"libc\", \"libc.so\" or \"*\") and the project's QClrNativeSource modules, case-sensitively. {declare}"));
        }

        // constantStore: constant sizes and elements, stored as is in a static field or property, which task 0017 measured
        // pre-initializing to static data; other arrays in static initialization get the warning. ILCompiler's
        // pre-initializer (TypePreinit.cs) freezes only one-dimensional arrays of up to 8192 elements without references;
        // QClr.Rt can't compile multi-dimensional arrays at all
        private static void ReportArray(System.Action<Diagnostic> report, SyntaxNode node, string what, IArrayTypeSymbol? type, int? length,
            bool constantStore, bool staticInitialization)
        {
            var location = node.GetLocation();
            if (type is { Rank: > 1 })
            {
                report(Diagnostic.Create(Tier0Descriptors.heapArray, location,
                    $"{what} is a multi-dimensional array, which Tier 0 doesn't have: use a one-dimensional array indexed row * width + column"));
                return;
            }

            // an empty array of references freezes too; Align8 limits apply only to 32-bit targets, which QCLR has none of
            var preinitializable = type is { Rank: 1 } && (length == 0 || type.ElementType.IsUnmanagedType && (length ?? 0) <= 8192);
            if (staticInitialization && constantStore && preinitializable)
            {
                return;
            }

            report(staticInitialization && preinitializable
                ? Diagnostic.Create(Tier0Descriptors.heapArray, location, DiagnosticSeverity.Warning, null, null,
                    $"{what} in static initialization links only if ILCompiler pre-initializes it; if it can't, the link fails (QCLR1063)")
                : staticInitialization
                ? Diagnostic.Create(Tier0Descriptors.heapArray, location,
                    $"{what} in static initialization can't be pre-initialized by ILCompiler (its elements hold references, or it has more than 8192), so it allocates on the heap, which Tier 0 doesn't have")
                : Diagnostic.Create(Tier0Descriptors.heapArray, location,
                    $"{what} allocates an array on the heap, which Tier 0 doesn't have: use stackalloc with Span<T>, or a static readonly array with constant elements"));
        }

        private static void Report(OperationAnalysisContext c, DiagnosticDescriptor descriptor, SyntaxNode node, bool warning, string message) =>
            c.ReportDiagnostic(warning
                ? Diagnostic.Create(descriptor, node.GetLocation(), DiagnosticSeverity.Warning, null, null, message)
                : Diagnostic.Create(descriptor, node.GetLocation(), message));

        private static bool UnderAttribute(IOperation op)
        {
            for (var p = op.Parent; p != null; p = p.Parent)
            {
                if (p is IAttributeOperation)
                {
                    return true;
                }
            }

            return false;
        }

        // inside a static field or property initializer or a static constructor, and not in a lambda or local function there
        private static bool InStaticInitialization(IOperation op, ISymbol containing)
        {
            for (var p = op.Parent; p != null; p = p.Parent)
            {
                if (p is IAnonymousFunctionOperation || p is ILocalFunctionOperation)
                {
                    return false;
                }
            }

            return IsStaticInitializer(containing);
        }

        private static bool IsStaticInitializer(ISymbol? containing) => containing switch
        {
            IFieldSymbol field => field.IsStatic,
            IPropertySymbol property => property.IsStatic,
            IMethodSymbol method => method.MethodKind == MethodKind.StaticConstructor,
            _ => false,
        };

        private static bool IsConstant(IArrayInitializerOperation initializer) =>
            initializer.ElementValues.All(v => v is IArrayInitializerOperation inner ? IsConstant(inner) : v.ConstantValue.HasValue);

        // primitives and enums of them: what the compiler turns into blob data (no Decimal)
        private static bool IsReadOnlySpanOfPrimitive(ITypeSymbol? target, ITypeSymbol? arrayType) =>
            target is INamedTypeSymbol { Name: "ReadOnlySpan", Arity: 1, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
            && arrayType is IArrayTypeSymbol { Rank: 1, ElementType: var element }
            && ((element as INamedTypeSymbol)?.EnumUnderlyingType?.SpecialType ?? element.SpecialType) is var special
            && special >= SpecialType.System_Boolean && special <= SpecialType.System_Double && special != SpecialType.System_Decimal;

        // the array is the value of a static field or property initializer, or of an assignment to a static field or
        // property of the type being initialized (the pre-initializer writes only its own statics), with only implicit
        // conversions between
        private static bool IsStaticStore(IOperation op, ISymbol? containing)
        {
            var parent = op.Parent;
            while (parent is IConversionOperation { IsImplicit: true })
            {
                parent = parent.Parent;
            }

            return parent switch
            {
                IFieldInitializerOperation field => field.InitializedFields.All(f => f.IsStatic),
                IPropertyInitializerOperation property => property.InitializedProperties.All(p => p.IsStatic),
                ISimpleAssignmentOperation assignment => (assignment.Target as IMemberReferenceOperation)?.Member is { IsStatic: true, Kind: SymbolKind.Field or SymbolKind.Property } member
                    && SymbolEqualityComparer.Default.Equals(member.ContainingType, containing?.ContainingType),
                _ => false,
            };
        }

        // the same from syntax, for a collection expression
        private static bool IsStaticStore(ExpressionSyntax node, SemanticModel model, ISymbol? containing, System.Threading.CancellationToken cancel) => node.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax field } } =>
                field.Modifiers.Any(SyntaxKind.StaticKeyword) || field.Modifiers.Any(SyntaxKind.ConstKeyword),
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => property.Modifiers.Any(SyntaxKind.StaticKeyword),
            AssignmentExpressionSyntax assignment when assignment.Right == node =>
                model.GetSymbolInfo(assignment.Left, cancel).Symbol is { IsStatic: true, Kind: SymbolKind.Field or SymbolKind.Property } member
                && SymbolEqualityComparer.Default.Equals(member.ContainingType, containing?.ContainingType),
            _ => false,
        };

        // a box that QCLR2007 (string work) reports instead: an operand of string +, or of an interpolation
        private static bool InStringWork(IOperation? parent) =>
            parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }
            || parent is ICompoundAssignmentOperation { Type.SpecialType: SpecialType.System_String }
            || parent is IInterpolationOperation;

        private static IOperation? SkipImplicitConversions(IOperation? op)
        {
            while (op is IConversionOperation { IsImplicit: true })
            {
                op = op.Parent;
            }

            return op;
        }

        private static bool IsStringAdd(IOperation? op) =>
            op is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String };

        // part of a string +, a string +=, or an interpolation hole, which QCLR2007 reports as a whole
        private static bool InReportedString(IOperation? parent) => SkipImplicitConversions(parent) switch
        {
            var p when IsStringAdd(p) => true,
            ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } => true,
            IInterpolationOperation => true,
            _ => false,
        };

        // every operand a string or char constant (or null): the compiler joins them into one literal
        private static bool IsFolded(IOperation op) => op switch
        {
            IBinaryOperation add when IsStringAdd(add) => IsFolded(add.LeftOperand) && IsFolded(add.RightOperand),
            IConversionOperation { IsImplicit: true } conversion => IsFolded(conversion.Operand),
            _ => op.ConstantValue.HasValue
                && (op.ConstantValue.Value is null || op.Type?.SpecialType == SpecialType.System_String || op.Type?.SpecialType == SpecialType.System_Char),
        };

        private static bool IsNullConstant(IOperation op) => op.ConstantValue.HasValue && op.ConstantValue.Value is null;

        // multi-dimensional arrays as C# writes them (int[,], not int[*,*])
        private static string Display(ITypeSymbol? type) => type is IArrayTypeSymbol { Rank: > 1 } array
            ? $"{Display(array.ElementType)}[{new string(',', array.Rank - 1)}]"
            : type?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat) ?? "?";
        #endregion
    }
}
