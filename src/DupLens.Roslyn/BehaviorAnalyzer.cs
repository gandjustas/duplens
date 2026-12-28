using System.Collections.Immutable;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace DupLens.Roslyn;

/// <summary>Behavior layer (0.7.0): ordered statement summaries from the IOperation tree.
/// Captures what ContentSig cannot see — operators, operand roles/order, conditions, control flow,
/// loop iteration domain, effects — while staying blind to names and (outside loop headers) literal
/// values, so T2p parameterization stays compatible. Normalizations that preserve behavior:
/// canonical forward for/while/foreach/Where → one Iter marker, `if(!c) continue;` ≡ `if(c){…}`,
/// rethrow-only try-wraps spliced open, dead calls and pure local declarations neutral.
/// Guards are benign only when they throw (validation) or return an existing reference under an
/// emptiness/null check ON THE ITERATED COLLECTION; returning a fresh constant, or returning the
/// accumulator when the input is non-empty, changes the result and diverges.</summary>
public static partial class BehaviorAnalyzer
{
    public static (ImmutableArray<string> Behavior, Hash128 Sig) Analyze(SyntaxNode unitNode, SemanticModel model)
    {
        if (BodyOf(unitNode) is not { } body) return ([], default);

        var op = model.GetOperation(body);
        if (op is null) return ([], default);

        var walker = new Walker(CollectSources(op));
        var statements = new List<string>();
        if (op is IBlockOperation block)
            statements.AddRange(walker.BlockStatementsList(block));
        else
            statements.Add("S|Return " + walker.Atoms(op));

        var arr = statements.ToImmutableArray();
        var h = new XxHash128();
        h.Append(Encoding.UTF8.GetBytes(string.Join("\n", arr)));
        return (arr, Hash128.FromBytes(h.GetHashAndReset()));
    }

    private static SyntaxNode? BodyOf(SyntaxNode unitNode) => unitNode switch
    {
        // The operation of an arrow clause is a block: "return x;" or, in a void member, "x;" — as with braces.
        BaseMethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
        AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
        LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.Body ?? lf.ExpressionBody,
        _ => null,
    };

    /// <summary>Symbols of the collections the method actually iterates — a neutral early-exit
    /// guard must check one of THESE, not an unrelated collection (review-6da5e2d).</summary>
    private static HashSet<ISymbol> CollectSources(IOperation op)
    {
        var sources = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        void Walk(IOperation? o)
        {
            if (o is null) return;
            switch (o)
            {
                case IForEachLoopOperation fe:
                    Add(SymbolOf(CollectionSource(fe.Collection)));
                    break;
                case IForLoopOperation fo:
                    if (fo.Condition is IBinaryOperation fb) Add(SymbolOf(BoundSource(fb.RightOperand)));
                    break;
                case IWhileLoopOperation wh:
                    if (wh.Condition is IBinaryOperation wb) Add(SymbolOf(BoundSource(wb.RightOperand)));
                    break;
            }
            foreach (var child in o.ChildOperations) Walk(child);
        }
        void Add(ISymbol? s) { if (s is not null) sources.Add(s); }
        Walk(op);
        return sources;
    }

    /// <summary>The collection a loop walks, without conversions and <c>Where</c> filters.</summary>
    private static IOperation? CollectionSource(IOperation? collection)
    {
        while (true)
        {
            if (collection is IConversionOperation c) collection = c.Operand;
            else if (collection is IInvocationOperation { TargetMethod.Name: "Where", Arguments: [var source, ..] }) collection = source.Value;
            else return collection;
        }
    }

    /// <summary>The collection whose length bounds a loop, otherwise the bound itself.</summary>
    private static IOperation? BoundSource(IOperation? bound)
    {
        while (bound is IConversionOperation c) bound = c.Operand;
        return bound is IPropertyReferenceOperation { Property.Name: "Length" or "Count" } p ? CollectionSource(p.Instance) : bound;
    }

    private static ISymbol? SymbolOf(IOperation? op)
    {
        while (op is IConversionOperation c) op = c.Operand;
        return op switch
        {
            IParameterReferenceOperation p => p.Parameter,
            ILocalReferenceOperation l => l.Local,
            IFieldReferenceOperation f => f.Field,
            IPropertyReferenceOperation pr => pr.Property,
            _ => null,
        };
    }

    /// <summary>Per-method walker; holds the iterated-collection symbols for guard neutrality.</summary>
    private class Walker(HashSet<ISymbol> sources)
    {
        private readonly HashSet<ISymbol> _sources = sources;
        // Value provenance: indexed roles distinguish a-b from b-a and call-argument swaps,
        // while staying rename-safe (positional slots, not names). Pure copies alias the source
        // role so intermediate-variable refactors stay equivalent; loop elements share role E.
        private readonly Dictionary<ILocalSymbol, string> _localRoles = new(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _loopIndices = new(SymbolEqualityComparer.Default);
        // Index of a canonical forward loop → the collection it walks: data[i] is the current element there.
        private readonly Dictionary<ISymbol, ISymbol> _walked = new(SymbolEqualityComparer.Default);
        private readonly HashSet<IParameterSymbol> _elementParams = new(SymbolEqualityComparer.Default);
        private int _nextLocal;
        private const string ElementRole = "E";

        protected virtual string LocalRole(ILocalSymbol local)
        {
            if (!_localRoles.TryGetValue(local, out var role))
                _localRoles[local] = role = "L" + _nextLocal++;
            return role;
        }

        protected virtual string ParamRole(IParameterSymbol param) => _elementParams.Contains(param) ? ElementRole : "P" + param.Ordinal;

        /// <summary>data[i] inside "for (i = 0; i &lt; data.Length; i++)": the element foreach would bind.</summary>
        private bool IsCurrentElement(IOperation? collection, IOperation? index)
        {
            while (index is IConversionOperation c) index = c.Operand;
            return index is ILocalReferenceOperation l && _walked.TryGetValue(l.Local, out var walked) &&
                SymbolEqualityComparer.Default.Equals(SymbolOf(collection), walked);
        }

        private void RegisterAlias(ILocalSymbol local, IOperation? init)
        {
            while (init is IConversionOperation c) init = c.Operand;
            string? role = init switch
            {
                ILocalReferenceOperation l => LocalRole(l.Local),
                IParameterReferenceOperation p => ParamRole(p.Parameter),
                IArrayElementReferenceOperation => ElementRole,
                _ => null,
            };
            if (role is not null) _localRoles[local] = role;
        }

        public string Statement(IOperation op)
        {
            switch (op)
            {
                case IVariableDeclarationGroupOperation g:
                    return string.Join(" ", g.Declarations.SelectMany(d => d.Declarators).Select(Declaration));
                case IVariableDeclarationOperation d:
                    return string.Join(" ", d.Declarators.Select(Declaration));
                case IVariableDeclaratorOperation v:
                    return Declaration(v);
                case IExpressionStatementOperation es:
                    return IsDeadCall(es.Operation) ? "D|DeadCall" : "S|" + Atoms(es.Operation);
                case IReturnOperation r:
                    return "S|Return " + Atoms(r.ReturnedValue);
                case IThrowOperation t:
                    return "S|Throw " + Atoms(t.Exception);
                case IBranchOperation b:
                    return "S|" + (b.BranchKind == BranchKind.Continue ? "Continue" : "Break");
                case IConditionalOperation c:
                    return IfStatement(c);
                case IForLoopOperation or IForEachLoopOperation or IWhileLoopOperation:
                    return Loop(op);
                case IEmptyOperation:
                    return "D|Empty";
                case ILabeledOperation l:
                    return l.Operation is null ? "D|Empty" : Statement(l.Operation);
                case ITryOperation tr:
                    string catches = string.Join("", tr.Catches.Select(c2 =>
                        "Catch:" + (c2.ExceptionType?.Name ?? "?") + "{" + BlockStatements(c2.Handler) + "}"));
                    string fin = tr.Finally is null or IEmptyOperation ? "" : "Finally{" + BlockStatements(tr.Finally) + "}";
                    return "S|Try{" + BlockStatements(tr.Body) + "}" + catches + fin;
                case IUsingOperation u:
                    return "S|Using " + Atoms(u.Resources) + "{" + BlockStatements(u.Body) + "}";
                case ISwitchOperation sw:
                    return "S|Switch " + Atoms(sw.Value) + "{" + string.Join(" ", sw.Cases.SelectMany(c2 => c2.Body).Select(Statement)) + "}";
                default:
                    return "S|" + op.Kind;
            }
        }

        public string BlockStatements(IOperation? body) => body switch
        {
            IBlockOperation b => string.Join(" ", BlockStatementsList(b)),
            null => "",
            _ => Statement(body),
        };

        /// <summary>Block statements with behavior-preserving try-wraps spliced open:
        /// try { X } catch { throw; } (no finally) is X. An EMPTY catch swallows exceptions — not a wrap.</summary>
        public IEnumerable<string> BlockStatementsList(IBlockOperation block)
        {
            foreach (var op in block.Operations)
            {
                if (op is ITryOperation tr && IsRethrowWrap(tr))
                {
                    foreach (var inner in BlockStatementsList(tr.Body)) yield return inner;
                    continue;
                }
                yield return Statement(op);
            }
        }

        protected static bool IsRethrowWrap(ITryOperation tr) =>
            tr.Finally is null or IEmptyOperation &&
            tr.Catches.Length == 1 &&
            tr.Catches[0].Filter is null &&
            tr.Catches[0].Handler is IBlockOperation cb &&
            cb.Operations.Any(o => o is IThrowOperation { Exception: null }) &&
            cb.Operations.All(o => o is IThrowOperation { Exception: null } or IEmptyOperation);

        protected static bool IsDeadCall(IOperation op) =>
            op is IInvocationOperation inv &&
            inv.TargetMethod.OriginalDefinition is { Name: "KeepAlive", ContainingType.Name: "GC" } m &&
            m.ContainingNamespace.ToDisplayString() == "System";

        /// <summary>Declaration summary + role registration. Benign (D|) only for pure copies
        /// (alias), constant initializers and loop element bindings — these are neutral additions
        /// or machinery. A COMPUTATIONAL initializer is non-benign (S|Decl): changing it changes
        /// behavior (review-6da5e2d: Access/Timestamp differences live inside declarations).</summary>
        private string Declaration(IVariableDeclaratorOperation v)
        {
            IOperation? init = v.Initializer?.Value;
            IOperation? bare = init;
            while (bare is IConversionOperation c) bare = c.Operand;
            switch (bare)
            {
                case ILocalReferenceOperation or IParameterReferenceOperation:
                    RegisterAlias(v.Symbol, init);
                    return "D|Alias";
                case IArrayElementReferenceOperation ae when IsIteratedSource(ae.ArrayReference) && IndexTiedToLoop(ae.Indices):
                    // Loop element binding (var x = iterated[loopIndex]) is machinery — share role E
                    // so foreach/for/while forms match. Any OTHER array or index keeps its identity
                    // (review-769eef7: data[j] with a non-iteration index is not the current element).
                    _localRoles[v.Symbol] = ElementRole;
                    return "D|Elem";
                case ILiteralOperation or IDefaultValueOperation or null:
                    LocalRole(v.Symbol);
                    return "D|Decl LAssign " + Atoms(init);
                default:
                    LocalRole(v.Symbol);
                    return "S|Decl LAssign " + Atoms(init);
            }
        }

        private string IfStatement(IConditionalOperation c)
        {
            string cond = Atoms(c.Condition);
            bool guard = c.WhenFalse is null or IEmptyOperation &&
                !cond.Contains("Call:", StringComparison.Ordinal) && IsNeutralExit(c.WhenTrue, c.Condition);
            if (guard) return "G|If " + cond;
            string then = c.WhenTrue is IBlockOperation tb
                ? string.Join(" ", tb.Operations.Select(Statement))
                : Statement(c.WhenTrue);
            string els = c.WhenFalse is null or IEmptyOperation ? "" :
                c.WhenFalse is IBlockOperation eb ? " Else{" + string.Join(" ", eb.Operations.Select(Statement)) + "}" : " Else{" + Statement(c.WhenFalse) + "}";
            return "S|If " + cond + " Then{" + then + "}" + els;
        }

        /// <summary>A neutral early exit: throw (input validation), or return of an EXISTING reference
        /// guarded by an emptiness/null check on the collection the method actually iterates.
        /// Returning the accumulator when the input is NON-empty, or guarding on an UNRELATED
        /// collection, skips the computation and changes the result — not neutral.</summary>
        private bool IsNeutralExit(IOperation? op, IOperation? condition) => op switch
        {
            IThrowOperation => true,
            IReturnOperation r => IsPureReference(r.ReturnedValue) && IsEmptinessOrNull(condition),
            IBlockOperation b => b.Operations.All(o => o is IEmptyOperation || IsNeutralExit(o, condition)),
            _ => false,
        };

        private static bool IsPureReference(IOperation? op)
        {
            while (op is IConversionOperation c) op = c.Operand;
            return op is ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation;
        }

        /// <summary>Neutral guard condition: the ITERATED collection is empty (Length/Count == 0) or null.
        /// The checked symbol must be one of the method's iteration sources (SymbolEqualityComparer).</summary>
        private bool IsEmptinessOrNull(IOperation? cond)
        {
            while (cond is IConversionOperation c) cond = c.Operand;
            if (cond is not IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals } b) return false;
            return (IsZero(b.LeftOperand) && IsIteratedLength(b.RightOperand)) ||
                   (IsZero(b.RightOperand) && IsIteratedLength(b.LeftOperand)) ||
                   (IsNull(b.LeftOperand) && IsIteratedSource(b.RightOperand)) ||
                   (IsNull(b.RightOperand) && IsIteratedSource(b.LeftOperand));
        }

        private bool IsIteratedLength(IOperation? op) =>
            op is IPropertyReferenceOperation { Property.Name: "Length" or "Count" } p && IsIteratedSource(p.Instance);

        private bool IsIteratedSource(IOperation? op)
        {
            while (op is IConversionOperation c) op = c.Operand;
            ISymbol? sym = op switch
            {
                IParameterReferenceOperation p => p.Parameter,
                ILocalReferenceOperation l => l.Local,
                IFieldReferenceOperation f => f.Field,
                IPropertyReferenceOperation pr => pr.Property,
                _ => null,
            };
            return sym is not null && _sources.Contains(sym);
        }

        private static bool IsZero(IOperation? op) =>
            op is ILiteralOperation l && l.ConstantValue.HasValue && l.ConstantValue.Value is int i && i == 0;

        private static bool IsNull(IOperation? op) =>
            op is ILiteralOperation l && l.ConstantValue.HasValue && l.ConstantValue.Value is null;

        private string Loop(IOperation op)
        {
            string marker = IterationMarker(op);
            string filter = "";
            IOperation? consumed = null;
            IOperation? body = null;
            switch (op)
            {
                case IForEachLoopOperation fe:
                    body = fe.Body;
                    if (fe.LoopControlVariable is ILocalReferenceOperation iterRef) _localRoles[iterRef.Local] = ElementRole;
                    else if (fe.LoopControlVariable is IVariableDeclaratorOperation iterDecl) _localRoles[iterDecl.Symbol] = ElementRole;
                    IOperation? collection = fe.Collection;
                    while (collection is IConversionOperation conv) collection = conv.Operand;
                    if (collection is IInvocationOperation inv && inv.TargetMethod.Name == "Where" &&
                        inv.Arguments.Length >= 1 && UnwrapLambda(inv.Arguments[^1].Value) is { } lambda)
                    {
                        // The lambda parameter is the current element, like the foreach iteration local:
                        // unify its role to E so Where-filters match the equivalent foreach guard.
                        if (lambda.Symbol.Parameters.FirstOrDefault() is { } lp) _elementParams.Add(lp);
                        filter = "Filter(" + LambdaAtoms(lambda) + ") ";
                    }
                    break;
                case IForLoopOperation fo:
                    body = fo.Body;
                    break;
                case IWhileLoopOperation wh:
                    body = wh.Body;
                    consumed = wh.Condition is IBinaryOperation { LeftOperand: ILocalReferenceOperation idx } &&
                        FindStepByOne(wh.Body, idx.Local) is { } step ? step : null;
                    break;
            }
            ILocalSymbol? loopIdx = LoopIndexSymbol(op);
            if (loopIdx is not null) _loopIndices.Add(loopIdx);
            if (loopIdx is not null && marker.StartsWith("Iter(", StringComparison.Ordinal) && LoopBound(op) is { } walkedSource &&
                (op is IForLoopOperation || IsLastStatement(body, consumed)))
                _walked[loopIdx] = walkedSource;
            var bodyStatements = BuildBody(body, consumed);
            if (loopIdx is not null)
            {
                _loopIndices.Remove(loopIdx);
                _walked.Remove(loopIdx);
            }
            return "L|" + marker + "{" + filter + string.Join(" ", bodyStatements) + "}";
        }

        /// <summary>The collection whose Length or Count bounds a for/while loop.</summary>
        private static ISymbol? LoopBound(IOperation op)
        {
            var condition = (op as IForLoopOperation)?.Condition ?? (op as IWhileLoopOperation)?.Condition;
            IOperation? bound = (condition as IBinaryOperation)?.RightOperand;
            while (bound is IConversionOperation c) bound = c.Operand;
            return bound is IPropertyReferenceOperation { Property.Name: "Length" or "Count" } p ? SymbolOf(p.Instance) : null;
        }

        /// <summary>A while loop steps its index somewhere in the body; before that point data[i] is the current element.</summary>
        private static bool IsLastStatement(IOperation? body, IOperation? step) =>
            step is not null && body is IBlockOperation { Operations: [.., var last] } && ContainsOperation(last, step) &&
            last is IExpressionStatementOperation;

        /// <summary>The induction variable of a for/while loop (the local compared against the bound).
        /// An array access counts as iteration-element binding only when its index uses this variable.</summary>
        private static ILocalSymbol? LoopIndexSymbol(IOperation op) => op switch
        {
            IForLoopOperation { Condition: IBinaryOperation { LeftOperand: ILocalReferenceOperation f } } => f.Local,
            IWhileLoopOperation { Condition: IBinaryOperation { LeftOperand: ILocalReferenceOperation w } } => w.Local,
            _ => null,
        };

        private bool IndexTiedToLoop(ImmutableArray<IOperation> indices)
        {
            foreach (var index in indices)
            {
                IOperation? e = index;
                while (e is IConversionOperation c) e = c.Operand;
                if (e is IIncrementOrDecrementOperation inc) e = inc.Target;
                if (e is ILocalReferenceOperation l && _loopIndices.Contains(l.Local)) return true;
            }
            return false;
        }

        /// <summary>Canonical forward iteration (foreach, or for/while with idx=0; idx&lt;bound; idx+1)
        /// collapses to Iter(root) so equivalent loop forms match. Anything else keeps its header
        /// (with literal values — step/bounds define the iteration domain) and diverges on change.</summary>
        private string IterationMarker(IOperation op)
        {
            switch (op)
            {
                case IForEachLoopOperation fe:
                    return "Iter(" + Atoms(CollectionSource(fe.Collection)) + ")";
                case IForLoopOperation fo:
                    if (fo.Condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThan, LeftOperand: ILocalReferenceOperation fidx } fc &&
                        InitZero(fo.Before, fidx.Local) && StepOne(fo.AtLoopBottom, fidx.Local))
                        return "Iter(" + Atoms(BoundSource(fc.RightOperand)) + ")";
                    return "Loop{H(" + Join(AtomsSeq(fo.Before, true), ";", Atoms(fo.Condition, true), ";", AtomsSeq(fo.AtLoopBottom, true)) + ")}";
                case IWhileLoopOperation wh:
                    if (wh.Condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThan, LeftOperand: ILocalReferenceOperation widx } wc &&
                        FindStepByOne(wh.Body, widx.Local) is not null)
                        return "Iter(" + Atoms(BoundSource(wc.RightOperand)) + ")";
                    return "Loop{H(" + Atoms(wh.Condition, true) + ")}";
                default:
                    return "Loop";
            }
        }

        private string AtomsSeq(ImmutableArray<IOperation> ops, bool consts) =>
            string.Join(" ", ops.Select(o => Atoms(o, consts)));

        protected static bool InitZero(ImmutableArray<IOperation> before, ILocalSymbol idx)
        {
            if (before.Length != 1) return false;
            var declarators = before[0] switch
            {
                IVariableDeclarationGroupOperation g => g.Declarations.SelectMany(d => d.Declarators).ToList(),
                IVariableDeclarationOperation d => d.Declarators.ToList(),
                IVariableDeclaratorOperation v => [v],
                _ => [],
            };
            return declarators.Count == 1 &&
                SymbolEqualityComparer.Default.Equals(declarators[0].Symbol, idx) &&
                declarators[0].Initializer?.Value is ILiteralOperation lit && IsConst(lit, 0);
        }

        protected static bool StepOne(ImmutableArray<IOperation> atExit, ILocalSymbol idx) =>
            atExit.Length == 1 && IsStepByOne(atExit[0], idx);

        private static bool IsStepByOne(IOperation op, ILocalSymbol idx)
        {
            if (op is IExpressionStatementOperation es) op = es.Operation;
            return op switch
            {
                IIncrementOrDecrementOperation inc =>
                    !IsDecrement(inc) && inc.Target is ILocalReferenceOperation l && SymbolEqualityComparer.Default.Equals(l.Local, idx),
                ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add } ca =>
                    ca.Target is ILocalReferenceOperation l2 && SymbolEqualityComparer.Default.Equals(l2.Local, idx) &&
                    ca.Value is ILiteralOperation lit && IsConst(lit, 1),
                _ => false,
            };
        }

        private static bool IsConst(ILiteralOperation lit, int value) =>
            lit.ConstantValue.HasValue && lit.ConstantValue.Value is int i && i == value;

        protected static bool IsDecrement(IIncrementOrDecrementOperation id) =>
            id.Syntax.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression) ||
            id.Syntax.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression);

        protected static IOperation? FindStepByOne(IOperation? body, ILocalSymbol idx)
        {
            if (body is null) return null;
            if (IsStepByOne(body, idx)) return body;
            foreach (var child in body.ChildOperations)
                if (FindStepByOne(child, idx) is { } found) return found;
            return null;
        }

        private List<string> BuildBody(IOperation? body, IOperation? consumed)
        {
            var bodyStatements = new List<string>();
            if (body is null) return bodyStatements;
            var ops = new List<IOperation>();
            void Collect(IOperation? b)
            {
                if (b is IBlockOperation bl)
                    foreach (var o in bl.Operations)
                    {
                        if (o is ITryOperation t && IsRethrowWrap(t)) Collect(t.Body);
                        else ops.Add(o);
                    }
                else if (b is not null) ops.Add(b);
            }
            Collect(body);
            // Leading local bindings are loop machinery (var x = data[j]; int j = 0; …).
            int skip = 0;
            while (skip < ops.Count && IsLocalBinding(ops[skip])) skip++;
            // Canonicalize the loop filter: if(!c) continue; ≡ if(c){rest}.
            if (skip < ops.Count && ops[skip] is IConditionalOperation c)
            {
                if (IsContinue(c.WhenTrue) && c.WhenFalse is null or IEmptyOperation)
                {
                    string cond = c.Condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } u
                        ? Atoms(u.Operand)
                        : "Not " + Atoms(c.Condition);
                    bodyStatements.Add("Filter(" + cond + ")");
                    skip++;
                }
                else if (c.WhenFalse is null or IEmptyOperation && c.WhenTrue is not IBranchOperation)
                {
                    // Braces around a single statement change nothing.
                    var kept = c.WhenTrue is IBlockOperation tb ? tb.Operations : [c.WhenTrue];
                    if (!kept.Any(o => o is IBranchOperation))
                    {
                        bodyStatements.Add("Filter(" + Atoms(c.Condition) + ")");
                        foreach (var s in kept) AddNonBenign(s);
                        skip++;
                    }
                }
            }
            for (int i = skip; i < ops.Count; i++) AddNonBenign(ops[i]);
            return bodyStatements;

            void AddNonBenign(IOperation o)
            {
                if (consumed is not null && ContainsOperation(o, consumed)) return;
                string s = Statement(o);
                if (!s.StartsWith("D|", StringComparison.Ordinal)) bodyStatements.Add(s);
            }
        }

        private static bool ContainsOperation(IOperation root, IOperation target) =>
            ReferenceEquals(root, target) || root.ChildOperations.Any(ch => ContainsOperation(ch, target));

        private bool IsLocalBinding(IOperation op) =>
            // Pure declarations/empty statements, plus element-binding assignments (x = iterated[loopIndex])
            // that for/while loops introduce. An accumulator update (s = Math.Min(s, x)) or an access
            // with a non-iteration index is NOT machinery — it must stay in the summary.
            Statement(op).StartsWith("D|", StringComparison.Ordinal) ||
            op is IExpressionStatementOperation
            {
                Operation: ISimpleAssignmentOperation
                {
                    Target: ILocalReferenceOperation,
                    Value: IArrayElementReferenceOperation or IConversionOperation { Operand: IArrayElementReferenceOperation },
                },
            } && ElementAssignmentTiedToLoop(op);

        private bool ElementAssignmentTiedToLoop(IOperation op)
        {
            if (op is not IExpressionStatementOperation { Operation: ISimpleAssignmentOperation sa }) return false;
            IOperation? v = sa.Value;
            while (v is IConversionOperation c) v = c.Operand;
            return v is IArrayElementReferenceOperation ae && IsIteratedSource(ae.ArrayReference) && IndexTiedToLoop(ae.Indices);
        }

        protected static bool IsContinue(IOperation? op) => op switch
        {
            IBranchOperation { BranchKind: BranchKind.Continue } => true,
            IBlockOperation b => b.Operations.All(o => o is IBranchOperation { BranchKind: BranchKind.Continue } or IEmptyOperation),
            _ => false,
        };

        protected static IAnonymousFunctionOperation? UnwrapLambda(IOperation? op) => op switch
        {
            IAnonymousFunctionOperation l => l,
            IDelegateCreationOperation { Target: IAnonymousFunctionOperation l } => l,
            IConversionOperation c => UnwrapLambda(c.Operand),
            _ => null,
        };

        private string LambdaAtoms(IAnonymousFunctionOperation lambda) => lambda.Body switch
        {
            // Expression lambdas arrive as a block with a single return — use the expression itself.
            IBlockOperation b when b.Operations is [IReturnOperation r] => Atoms(r.ReturnedValue),
            IBlockOperation b => string.Join(" ", b.Operations.Select(Statement)),
            _ => Atoms(lambda.Body),
        };

        public virtual string Atoms(IOperation? op, bool consts = false)
        {
            if (op is null) return "";
            switch (op)
            {
                case IBinaryOperation b:
                    string left = Atoms(b.LeftOperand, consts), right = Atoms(b.RightOperand, consts);
                    // Operand order matters only for non-commutative operators (100/x ≠ x/100).
                    if (IsCommutative(b.OperatorKind) && string.CompareOrdinal(left, right) > 0)
                        (left, right) = (right, left);
                    return Join(left, Op(b.OperatorKind), right);
                case IUnaryOperation u:
                    return Join(Op(u.OperatorKind), Atoms(u.Operand, consts));
                case ICompoundAssignmentOperation ca:
                    return Join(Target(ca.Target), "Assign" + Op(ca.OperatorKind), Atoms(ca.Value, consts));
                case ISimpleAssignmentOperation sa:
                    return Join(Target(sa.Target), "Assign", Atoms(sa.Value, consts));
                case IIncrementOrDecrementOperation id:
                    return Join(IsDecrement(id) ? "Dec" : "Inc", Target(id.Target));
                case IInvocationOperation inv:
                    string callee = (inv.TargetMethod.OriginalDefinition.ContainingType?.Name is { } t ? t + "." : "") +
                        inv.TargetMethod.OriginalDefinition.Name;
                    // The receiver is part of the value source: left.Trim() ≠ right.Trim().
                    string recv = Atoms(inv.Instance, consts);
                    return "Call:" + (recv.Length > 0 ? recv + "." : "") + callee + "(" +
                        string.Join(",", inv.Arguments.Select(a => Atoms(a.Value, consts))) + ")";
                case IObjectCreationOperation oc:
                    return "New:" + (oc.Type?.Name ?? "?") + "(" +
                        string.Join(",", oc.Arguments.Select(a => Atoms(a.Value, consts))) + ")";
                case IArrayElementReferenceOperation { Indices: [var only] } cur when IsCurrentElement(cur.ArrayReference, only):
                    return ElementRole;
                case IArrayElementReferenceOperation ae:
                    // The array is part of the value source: left[i] ≠ right[i].
                    return "Elem(" + Atoms(ae.ArrayReference, consts) + "," +
                        string.Join(",", ae.Indices.Select(i => Atoms(i, consts))) + ")";
                case IConditionalOperation tc:
                    return Join("Ternary", Atoms(tc.Condition, consts), Atoms(tc.WhenTrue, consts), Atoms(tc.WhenFalse, consts));
                case ICoalesceOperation co:
                    // ?? is order-sensitive: a??b ≠ b??a (review-6da5e2d Priority).
                    return Join("Coalesce", Atoms(co.Value, consts), Atoms(co.WhenNull, consts));
                case IConversionOperation conv:
                    // A numeric category change alters semantics ((double)part/whole ≠ part/whole).
                    if (NumericCategory(conv.Type) is { } to && NumericCategory(conv.Operand.Type) is { } from && to != from)
                        return "To" + to + "(" + Atoms(conv.Operand, consts) + ")";
                    return Atoms(conv.Operand, consts);
                case IParenthesizedOperation:
                    return Atoms(op.ChildOperations.FirstOrDefault(), consts);
                case IAwaitOperation aw:
                    return Join("Await", Atoms(aw.Operation, consts));
                case IAnonymousFunctionOperation lf:
                    return "Lambda{" + LambdaAtoms(lf) + "}";
                case IDelegateCreationOperation dc:
                    return Atoms(dc.Target, consts);
                case IInterpolatedStringOperation istr:
                    return string.Join(" ", istr.Parts.Select(p => Atoms(p, consts)));
                case IIsPatternOperation ip:
                    return "Is" + ip.Pattern.Kind;
                // [.. query] carries the whole computation; plain element lists stay opaque like other literals.
                case ICollectionExpressionOperation ce when ce.Elements.Any(e => e is ISpreadOperation):
                    return "CollectionExpression(" + string.Join(",", ce.Elements.OfType<ISpreadOperation>().Select(s => Atoms(s.Operand, consts))) + ")";
                case ITypeOfOperation:
                    return "TypeOf";
                // Indexed value roles (rename-safe positional slots) expose operand identity/order:
                // a-b ≠ b-a, Concat(a,b) ≠ Concat(b,a). Loop elements share E; fields keep their name.
                case ILocalReferenceOperation lr:
                    return LocalRole(lr.Local);
                case IParameterReferenceOperation pr:
                    return ParamRole(pr.Parameter);
                case IInstanceReferenceOperation:
                    return "this";
                case IFieldReferenceOperation f:
                    string fowner = Atoms(f.Instance, consts);
                    return "F:" + (fowner.Length > 0 ? fowner + "." : "") + f.Field.Name;
                case IPropertyReferenceOperation { Property.IsIndexer: true, Arguments: [var at] } item when IsCurrentElement(item.Instance, at.Value):
                    return ElementRole;
                case IPropertyReferenceOperation p:
                    // The owner AND indexer arguments are part of the value source:
                    // left.Length ≠ right.Length; List data[i] ≠ data[j] (review-769eef7).
                    string owner = Atoms(p.Instance, consts);
                    string pargs = p.Arguments.Length > 0
                        ? "(" + string.Join(",", p.Arguments.Select(a => Atoms(a.Value, consts))) + ")"
                        : "";
                    return "F:" + (owner.Length > 0 ? owner + "." : "") + p.Property.Name + pargs;
                case ILiteralOperation l:
                    return consts && l.ConstantValue.HasValue
                        ? "C:" + Convert.ToString(l.ConstantValue.Value, CultureInfo.InvariantCulture)
                        : "C";
                case IDefaultValueOperation:
                    return "C";
                case IOperation { Kind: OperationKind.None }:
                    return "";
                default:
                    return op.Kind.ToString();
            }
        }

        protected static bool IsCommutative(BinaryOperatorKind k) => k is
            BinaryOperatorKind.Add or BinaryOperatorKind.Multiply or
            BinaryOperatorKind.And or BinaryOperatorKind.ConditionalAnd or
            BinaryOperatorKind.Or or BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.ExclusiveOr or
            BinaryOperatorKind.Equals or BinaryOperatorKind.ObjectValueEquals or
            BinaryOperatorKind.NotEquals or BinaryOperatorKind.ObjectValueNotEquals;

        protected virtual string Target(IOperation? op) => op switch
        {
            ILocalReferenceOperation l => LocalRole(l.Local),
            IParameterReferenceOperation p => ParamRole(p.Parameter),
            IArrayElementReferenceOperation => "E",
            IFieldReferenceOperation or IPropertyReferenceOperation => "F",
            _ => "?",
        };

        protected static string? NumericCategory(ITypeSymbol? type) => type?.SpecialType switch
        {
            SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal => "F",
            SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or
            SpecialType.System_Byte or SpecialType.System_UInt32 or SpecialType.System_UInt64 or
            SpecialType.System_UInt16 or SpecialType.System_SByte => "I",
            _ => null,
        };

        protected static string Op(BinaryOperatorKind k) => k switch
        {
            BinaryOperatorKind.Add => "Add",
            BinaryOperatorKind.Subtract => "Sub",
            BinaryOperatorKind.Multiply => "Mul",
            BinaryOperatorKind.Divide => "Div",
            BinaryOperatorKind.Remainder => "Rem",
            BinaryOperatorKind.And or BinaryOperatorKind.ConditionalAnd => "And",
            BinaryOperatorKind.Or or BinaryOperatorKind.ConditionalOr => "Or",
            BinaryOperatorKind.ExclusiveOr => "Xor",
            BinaryOperatorKind.Equals or BinaryOperatorKind.ObjectValueEquals => "Eq",
            BinaryOperatorKind.NotEquals or BinaryOperatorKind.ObjectValueNotEquals => "Ne",
            BinaryOperatorKind.GreaterThan => "Gt",
            BinaryOperatorKind.GreaterThanOrEqual => "Ge",
            BinaryOperatorKind.LessThan => "Lt",
            BinaryOperatorKind.LessThanOrEqual => "Le",
            BinaryOperatorKind.LeftShift => "Shl",
            BinaryOperatorKind.RightShift => "Shr",
            _ => k.ToString(),
        };

        private static string Op(UnaryOperatorKind k) => k switch
        {
            UnaryOperatorKind.Not => "Not",
            UnaryOperatorKind.BitwiseNegation => "BitNot",
            UnaryOperatorKind.Minus => "Neg",
            UnaryOperatorKind.Plus => "Pos",
            _ => k.ToString(),
        };

        private static string Join(params string[] parts) =>
            string.Join(" ", parts.Where(p => p.Length > 0));
    }
}
