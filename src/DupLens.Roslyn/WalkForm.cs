using System.Collections.Immutable;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using DupLens.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace DupLens.Roslyn;

/// <summary>One notation for loops and LINQ chains: a source, conditions on the element and what is computed
/// from it. <c>foreach</c> with an accumulator, an indexed loop and <c>Where(…).Sum(…)</c> all become
/// <c>Sum(Walk(source;conditions;value))</c>. Equal forms mean the same computation, so anything the
/// notation cannot express exactly gives no form at all.</summary>
public static partial class BehaviorAnalyzer
{
    /// <summary>Hash of the walk form, or default for methods that walk nothing or are not covered.</summary>
    public static Hash128 WalkSignature(SyntaxNode unitNode, SemanticModel model)
    {
        if (WalkForm(unitNode, model) is not { } form) return default;
        var h = new XxHash128();
        h.Append(Encoding.UTF8.GetBytes(form));
        return Hash128.FromBytes(h.GetHashAndReset());
    }

    /// <summary>The form as text, or null. Local names are not part of it, and literals are not told apart, as in the summary.</summary>
    public static string? WalkForm(SyntaxNode unitNode, SemanticModel model) =>
        BodyOf(unitNode) is { } body && model.GetOperation(body) is IBlockOperation block ? new WalkPrinter(block).Print() : null;

    /// <param name="Conditions">What an element has to satisfy; their order does not matter.</param>
    /// <param name="Element">What is taken from the element; empty when only its presence counts.</param>
    private sealed record Walk(string Source, ImmutableArray<string> Conditions, string Element)
    {
        public Walk Where(IEnumerable<string> more) => this with { Conditions = Conditions.AddRange(more) };
        public Walk Presence => this with { Element = "" };
        public override string ToString() =>
            $"Walk({Source};{string.Join(" & ", Conditions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))};{Element})";
    }

    private sealed class WalkPrinter(IBlockOperation method) : Walker([])
    {
        /// <summary>Text that replaces a local. A walk belongs to the nesting level it was built on.</summary>
        private sealed record Value(string Text, Walk? Walk = null, int Depth = 0);

        /// <summary>The index of a canonical forward loop. Plain: data[i] is the current element (not after data[i++]).</summary>
        private sealed record Cursor(string Source, string Element, IOperation? Step, bool Plain);

        private enum EffectKind { Add, Count, Assign, Append, Flag, Exit, Yield }

        /// <summary>The only thing a loop does with its elements.</summary>
        private sealed record Effect(EffectKind Kind, Walk Walk, ILocalSymbol? Target = null, IOperation? Result = null);

        private readonly List<IOperation> _all = Descendants(method).ToList();
        private readonly HashSet<ISymbol> _written = new(SymbolEqualityComparer.Default);
        private Dictionary<ILocalSymbol, Value> _values = new(SymbolEqualityComparer.Default);
        // Accumulators: declared, but not printed until something other than a loop needs them.
        private Dictionary<ILocalSymbol, IOperation?> _pending = new(SymbolEqualityComparer.Default);
        // Inlined values that read shared state, with the number of uses still ahead: an effect in between would change them.
        private Dictionary<ILocalSymbol, int> _open = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<ILocalSymbol, Cursor> _cursors = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IParameterSymbol, string> _params = new(SymbolEqualityComparer.Default);
        private readonly List<string> _declared = [];
        private ILocalSymbol? _accumulator;
        private int _depth, _names, _effects;
        private bool _failed;

        public string? Print()
        {
            if (!_all.Any(o => o is ILoopOperation || o is IInvocationOperation inv && IsEnumerable(inv))) return null;
            foreach (var op in _all)
            {
                var target = op switch
                {
                    IAssignmentOperation a => a.Target,
                    IIncrementOrDecrementOperation i => i.Target,
                    IArgumentOperation { Parameter.RefKind: not (RefKind.None or RefKind.In) } arg => arg.Value,
                    _ => null,
                };
                if (target is ILocalReferenceOperation l) _written.Add(l.Local);
                else if (target is IParameterReferenceOperation p) _written.Add(p.Parameter);
                else if (target is ITupleOperation or IDeclarationExpressionOperation) return null;
            }
            string text = string.Join('\n', Block(Flatten(method)));
            return !_failed && text.Contains("Walk(", StringComparison.Ordinal) ? text : null;
        }

        private string Fail()
        {
            _failed = true;
            return "";
        }

        // ---- statements ----

        private List<string> Block(List<IOperation> ops)
        {
            var lines = new List<string>();
            for (int i = 0; i < ops.Count && !_failed; i++)
            {
                int effects = _effects;
                string line;
                switch (ops[i])
                {
                    case IEmptyOperation:
                    case IExpressionStatementOperation { Operation: var dead } when IsDeadCall(dead):
                        continue;
                    case IVariableDeclarationGroupOperation group:
                        foreach (var v in group.Declarations.SelectMany(d => d.Declarators)) Declare(v, ops, i + 1, lines);
                        continue;
                    case ILoopOperation loop:
                        if (Fold(loop, i + 1 < ops.Count ? ops[i + 1] : null, i + 2 >= ops.Count, lines, out bool tookNext))
                        {
                            if (tookNext) i++;
                            continue;
                        }
                        Settle(ops[i], lines);
                        line = Each(loop);
                        break;
                    case IConditionalOperation c:
                        Settle(c, lines);
                        line = $"If {Test(c.Condition)}{{{string.Join(' ', Block(Flatten(c.WhenTrue)))}}}" +
                            (c.WhenFalse is null ? "" : $"Else{{{string.Join(' ', Block(Flatten(c.WhenFalse)))}}}");
                        break;
                    case IReturnOperation { Kind: OperationKind.Return } r:
                        line = "Return " + Atoms(r.ReturnedValue);
                        break;
                    case IThrowOperation t:
                        line = "Throw " + Atoms(t.Exception);
                        break;
                    case IBranchOperation { BranchKind: BranchKind.Break or BranchKind.Continue } b:
                        line = b.BranchKind.ToString();
                        break;
                    case IExpressionStatementOperation es:
                        line = "Do " + Atoms(es.Operation);
                        _effects++;
                        break;
                    default:
                        Fail();
                        return lines;
                }
                Flush(lines);
                lines.Add(line);
                if (_effects != effects && _open.Values.Any(left => left > 0)) Fail();
            }
            return lines;
        }

        /// <summary>Prints the accumulators a compound statement needs before it: inside, they would read as created anew.</summary>
        private void Settle(IOperation statement, List<string> lines)
        {
            var index = statement is IWhileLoopOperation { Condition: IBinaryOperation { LeftOperand: ILocalReferenceOperation i } } ? i.Local : null;
            foreach (var used in Descendants(statement).OfType<ILocalReferenceOperation>())
                if (_pending.ContainsKey(used.Local) && !SymbolEqualityComparer.Default.Equals(used.Local, index)) LocalRole(used.Local);
            Flush(lines);
        }

        private void Flush(List<string> lines)
        {
            lines.AddRange(_declared);
            _declared.Clear();
        }

        private void Declare(IVariableDeclaratorOperation v, List<IOperation> ops, int next, List<string> lines)
        {
            var init = Bare(v.GetVariableInitializer()?.Value);
            bool written = _written.Contains(v.Symbol);
            if (init is null || IsConstant(init))
            {
                if (written) _pending[v.Symbol] = init;
                else _values[v.Symbol] = new Value("C");
            }
            else if (IsNewCollection(init)) _pending[v.Symbol] = init;
            else if (written || !Inline(v.Symbol, init, next < ops.Count ? ops[next] : null))
            {
                string text = Atoms(v.GetVariableInitializer()!.Value);
                Flush(lines);
                lines.Add(Named(v.Symbol, text));
            }
        }

        private string Named(ILocalSymbol local, string text)
        {
            string name = "V" + _names++;
            _values[local] = new Value(name);
            return $"Decl {name} = {text}";
        }

        /// <summary>Replaces a local by its value when that cannot change the result: the value is computed without
        /// effects, or it is used once, by the very next statement, and nothing else happens there.</summary>
        private bool Inline(ILocalSymbol local, IOperation init, IOperation? next)
        {
            int uses = Uses(local, method);
            // Two uses of a new list are uses of one object, not of two equal ones.
            if (IsPure(init) ? uses != 1 && !IsImmutable(local.Type) && Descendants(init).Any(o => o is IInvocationOperation)
                : uses != 1 || next is null or ILoopOperation || Uses(local, next) != 1 ||
                  Descendants(next).Any(o => IsImpure(o) && Uses(local, o) == 0)) return false;
            Bind(local, init, uses, ReadsState(init) || !IsPure(init));
            return true;
        }

        private void Bind(ILocalSymbol local, IOperation init, int uses, bool readsState)
        {
            var walk = TryWalk(init);
            _values[local] = new Value(walk?.ToString() ?? Atoms(init), walk, _depth);
            if (readsState) _open[local] = uses;
        }

        // ---- loops ----

        /// <summary>Turns a loop with a single purpose into the value it computes. False leaves everything as it was.</summary>
        private bool Fold(ILoopOperation loop, IOperation? next, bool nextIsLast, List<string> lines, out bool tookNext)
        {
            tookNext = false;
            var (values, pending, open, declared, names) = (Copy(_values), Copy(_pending), Copy(_open), _declared.Count, _names);
            if (TryFold(loop, next, nextIsLast, lines, ref tookNext)) return true;
            (_values, _pending, _open, _names, _failed, _accumulator) = (values, pending, open, names, false, null);
            _declared.RemoveRange(declared, _declared.Count - declared);
            tookNext = false;
            return false;

            static Dictionary<ILocalSymbol, T> Copy<T>(Dictionary<ILocalSymbol, T> from) => new(from, SymbolEqualityComparer.Default);
        }

        private bool TryFold(ILoopOperation loop, IOperation? next, bool nextIsLast, List<string> lines, ref bool tookNext)
        {
            if (ReadEffect(loop) is not { } e || _failed) return false;
            string? line = null, value = null;
            Walk? walk = null;
            if (e.Target is { } target)
            {
                if (!_pending.Remove(target, out var init)) return false;
                object? start = init?.ConstantValue is { HasValue: true, Value: var s } ? s : null;
                bool collection = init is not null && IsNewCollection(init);
                switch (e.Kind)
                {
                    case EffectKind.Add when IsZero(start):
                        value = $"Sum:{target.Type.Name}({e.Walk})";
                        break;
                    case EffectKind.Count when IsZero(start):
                        value = $"Count({e.Walk.Presence})";
                        break;
                    case EffectKind.Add or EffectKind.Count or EffectKind.Assign when !collection:
                        string step = e.Kind switch { EffectKind.Add => Ordered($"A{_depth}", BinaryOperatorKind.Add, e.Walk.Element), EffectKind.Count => Ordered($"A{_depth}", BinaryOperatorKind.Add, "C"), _ => e.Walk.Element };
                        value = $"Fold({e.Walk.Presence};{(init is null ? "C" : Atoms(init))};{step})";
                        break;
                    case EffectKind.Append when collection:
                        walk = IsSet(init!.Type) ? Distinct(e.Walk, Comparer(init!)) : e.Walk;
                        value = walk.ToString();
                        break;
                    case EffectKind.Flag when !collection:
                        value = Found(e.Walk, e.Result!, start, init is null || init.ConstantValue.HasValue || init is IDefaultValueOperation);
                        break;
                }
                if (value is null) return false;
                int left = Uses(target, method) - Uses(target, loop);
                if (IsImmutable(target.Type) || left == 1)
                {
                    _values[target] = new Value(value, walk, _depth);
                    _open[target] = left;
                }
                else line = Named(target, value);
            }
            else if (e.Kind == EffectKind.Yield)
            {
                if (next is not null) return false;
                line = "Return " + e.Walk;
            }
            else if (nextIsLast && next is IReturnOperation { Kind: OperationKind.Return, ReturnedValue: { ConstantValue: { HasValue: true, Value: var otherwise } } } &&
                Found(e.Walk, e.Result!, otherwise, true) is { } found)
            {
                tookNext = true;
                line = "Return " + found;
            }
            if (value is null && line is null || _failed) return false;
            Flush(lines);
            if (line is not null) lines.Add(line);
            return true;
        }

        /// <summary>A search that stops at the first match: result when found, otherwise a constant.</summary>
        private static string? Found(Walk walk, IOperation result, object? otherwise, bool otherwiseIsConstant)
        {
            if (!otherwiseIsConstant) return null;
            if (Bare(result)!.ConstantValue is { HasValue: true, Value: var value })
                return (value, otherwise) switch { (true, false) => $"Any({walk.Presence})", (false, true) => $"Not Any({walk.Presence})", _ => null };
            // FirstOrDefault gives the default of the element: 0 for a number even where the method returns "int?".
            bool isValue = Bare(result)!.Type is { IsValueType: true, OriginalDefinition.SpecialType: not SpecialType.System_Nullable_T };
            return isValue == otherwise is not null && (otherwise is null or false || IsZero(otherwise)) ? $"FirstOrDefault({walk})" : null;
        }

        private Effect? ReadEffect(ILoopOperation loop)
        {
            if (Enter(loop) is not var (walk, rest)) return null;
            _depth++;
            try
            {
                if (rest.Count == 2 && rest[1] is IBranchOperation { BranchKind: BranchKind.Break } &&
                    rest[0] is IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { Target: ILocalReferenceOperation flag } mark })
                    return new Effect(EffectKind.Flag, walk with { Element = Atoms(mark.Value) }, flag.Local, mark.Value);
                if (rest.Count != 1) return null;
                switch (rest[0])
                {
                    case IExpressionStatementOperation { Operation: ICompoundAssignmentOperation { Target: ILocalReferenceOperation acc } add }:
                        bool plain = add.OperatorKind == BinaryOperatorKind.Add && acc.Type?.SpecialType != SpecialType.System_String;
                        if (plain && add.Value.ConstantValue is { HasValue: true, Value: 1 }) return new Effect(EffectKind.Count, walk, acc.Local);
                        string value = Accumulated(acc.Local, add.Value, out bool self);
                        return plain && !self
                            ? new Effect(EffectKind.Add, walk with { Element = value }, acc.Local)
                            : new Effect(EffectKind.Assign, walk with { Element = Ordered($"A{_depth - 1}", add.OperatorKind, value) }, acc.Local);
                    case IExpressionStatementOperation { Operation: IIncrementOrDecrementOperation { Target: ILocalReferenceOperation counter } inc } when !IsDecrement(inc):
                        return new Effect(EffectKind.Count, walk, counter.Local);
                    case IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { Target: ILocalReferenceOperation acc } set }:
                        if (set.Value.ConstantValue is { HasValue: true, Value: bool }) return new Effect(EffectKind.Flag, walk, acc.Local, set.Value);
                        string next = Accumulated(acc.Local, set.Value, out bool folds);
                        // Without the previous value this is "the last element", which no chain here says.
                        return folds ? new Effect(EffectKind.Assign, walk with { Element = next }, acc.Local) : null;
                    case IExpressionStatementOperation { Operation: IInvocationOperation { TargetMethod.Name: "Add", Instance: ILocalReferenceOperation list, Arguments: [var item] } } when IsCollection(list.Type):
                        string added = Accumulated(list.Local, item.Value, out bool uses);
                        return uses ? null : new Effect(EffectKind.Append, walk with { Element = added }, list.Local);
                    case IReturnOperation { Kind: OperationKind.YieldReturn } y:
                        return new Effect(EffectKind.Yield, walk with { Element = Atoms(y.ReturnedValue) });
                    case IReturnOperation { Kind: OperationKind.Return, ReturnedValue: { } returned }:
                        return new Effect(EffectKind.Exit, walk with { Element = Atoms(returned) }, null, returned);
                    case ILoopOperation nested when ReadEffect(nested) is { Kind: EffectKind.Add or EffectKind.Count, Target: { } total } inner:
                        return new Effect(EffectKind.Add, walk with { Element = inner.Kind == EffectKind.Count ? $"Count({inner.Walk.Presence})" : $"Sum:{total.Type.Name}({inner.Walk})" }, total);
                    default:
                        return null;
                }
            }
            finally
            {
                _depth--;
            }
        }

        private string Accumulated(ILocalSymbol accumulator, IOperation value, out bool self)
        {
            _accumulator = accumulator;
            string text = Atoms(value);
            _accumulator = null;
            self = Uses(accumulator, value) > 0;
            return text;
        }

        /// <summary>A loop that is not a single computation keeps its statements.</summary>
        private string Each(ILoopOperation loop)
        {
            if (Enter(loop) is not var (walk, rest)) return Fail();
            _depth++;
            var lines = Block(rest);
            _depth--;
            return $"Each {walk.Presence}{{{string.Join(' ', lines)}}}";
        }

        /// <summary>Recognizes a full forward walk, binds the element and moves leading conditions into the walk.</summary>
        private (Walk Walk, List<IOperation> Body)? Enter(ILoopOperation loop)
        {
            Walk walk;
            IOperation? step = null;
            switch (loop)
            {
                case IForEachLoopOperation { IsAsynchronous: false, LoopControlVariable: IVariableDeclaratorOperation item } fe:
                    walk = WalkOf(fe.Collection);
                    _values[item.Symbol] = new Value(walk.Element);
                    break;
                case IForLoopOperation { Condition: IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThan, LeftOperand: ILocalReferenceOperation i } bound } fo
                    when InitZero(fo.Before, i.Local) && StepOne(fo.AtLoopBottom, i.Local) && Writes(i.Local, fo.Body) == 0 && Bounded(bound) is { } source:
                    walk = source;
                    _cursors[i.Local] = new Cursor(source.Source, source.Element, null, true);
                    break;
                case IWhileLoopOperation { ConditionIsTop: true, ConditionIsUntil: false, Condition: IBinaryOperation { OperatorKind: BinaryOperatorKind.LessThan, LeftOperand: ILocalReferenceOperation i } bound } wh
                    when _pending.TryGetValue(i.Local, out var start) && start?.ConstantValue is { HasValue: true, Value: 0 } &&
                        Writes(i.Local, method) == 1 && FindStepByOne(wh.Body, i.Local) is { } next && Bounded(bound) is { } source:
                    var body = Flatten(wh.Body);
                    bool last = body[^1] is IExpressionStatementOperation es && (ReferenceEquals(es, next) || ReferenceEquals(es.Operation, next));
                    bool first = !last && next.Parent is IArrayElementReferenceOperation or IArgumentOperation && Descendants(body[0]).Contains(next) && Uses(i.Local, wh.Body) == 1;
                    // With the step at the end, "continue" would skip it.
                    if (!first && (!last || Descendants(wh.Body).Any(o => o is IBranchOperation { BranchKind: BranchKind.Continue }))) return null;
                    walk = source;
                    step = last ? body[^1] : null;
                    _pending.Remove(i.Local);
                    _cursors[i.Local] = new Cursor(source.Source, source.Element, next, last);
                    break;
                default:
                    return null;
            }

            _depth++;
            var ops = Flatten(loop.Body);
            if (step is not null) ops.RemoveAt(ops.Count - 1);
            while (ops.Count > 0 && !_failed)
            {
                if (ops[0] is IVariableDeclarationGroupOperation group && group.Declarations.SelectMany(d => d.Declarators).ToList() is [var v] &&
                    Bare(v.GetVariableInitializer()?.Value) is { } init && !_written.Contains(v.Symbol) && !IsConstant(init) && !IsNewCollection(init) &&
                    (IsElement(v.Symbol, init, walk) || Inline(v.Symbol, init, ops.Count > 1 ? ops[1] : null)))
                    ops.RemoveAt(0);
                else if (ops[0] is IConditionalOperation { WhenFalse: null } skip && IsContinue(skip.WhenTrue))
                {
                    walk = walk.Where(Condition(skip.Condition, true));
                    ops.RemoveAt(0);
                }
                else if (ops is [IConditionalOperation { WhenFalse: null } only])
                {
                    walk = walk.Where(Condition(only.Condition, false));
                    ops = Flatten(only.WhenTrue);
                }
                else if (ops[0] is IEmptyOperation) ops.RemoveAt(0);
                else break;
            }
            _depth--;
            return (walk, ops);
        }

        /// <summary>var x = data[i]: another name of the element, as in foreach.</summary>
        private bool IsElement(ILocalSymbol local, IOperation init, Walk walk)
        {
            var index = init switch
            {
                IArrayElementReferenceOperation { Indices: [var only] } => only,
                IPropertyReferenceOperation { Property.IsIndexer: true, Arguments: [var only] } => only.Value,
                _ => null,
            };
            if (index is null || !Descendants(index).Any(o => o is ILocalReferenceOperation l && _cursors.ContainsKey(l.Local)) || Atoms(init) != walk.Element) return false;
            _values[local] = new Value(walk.Element);
            return true;
        }

        private Walk? Bounded(IBinaryOperation condition) =>
            Bare(condition.RightOperand) is IPropertyReferenceOperation { Property.Name: "Length" or "Count", Instance: { } collection } ? WalkOf(collection) : null;

        // ---- chains ----

        private Walk WalkOf(IOperation? op) => TryWalk(op) ?? new Walk(Atoms(op), [], "E" + _depth);

        private Walk Distinct(Walk walk, string comparer) => new($"Distinct({walk},{comparer})", [], "E" + _depth);

        /// <summary>The walk an expression stands for, or null when it is an ordinary value.</summary>
        private Walk? TryWalk(IOperation? expression)
        {
            var op = Bare(expression);
            if (op is ILocalReferenceOperation l && _values.TryGetValue(l.Local, out var known) && known.Walk is { } bound)
            {
                Used(l.Local);
                if (known.Depth != _depth) Fail();
                return bound;
            }
            if (op is not IInvocationOperation inv || !IsEnumerable(inv)) return null;
            var args = inv.Arguments;
            switch (inv.TargetMethod.Name)
            {
                case "ToList" or "ToArray" or "AsEnumerable" when args.Length == 1:
                    return WalkOf(args[0].Value);
                case "Distinct" or "ToHashSet":
                    return Distinct(WalkOf(args[0].Value), args.Length > 1 ? Atoms(args[1].Value) : "");
                case "Where":
                    var source = WalkOf(args[0].Value);
                    return source.Where(Matches(args[1].Value, source.Element, false));
                case "Select":
                    var items = WalkOf(args[0].Value);
                    return items with { Element = Apply(args[1].Value, items.Element) };
                default:
                    return null;
            }
        }

        private string? Terminal(IInvocationOperation inv)
        {
            var args = inv.Arguments;
            string name = inv.TargetMethod.Name;
            bool byValue = name is "Sum" or "Contains", known = byValue || name is "Count" or "Any" or "All" or "First" or "FirstOrDefault" or "Aggregate";
            if (!known) return null;
            var walk = WalkOf(args[0].Value);
            if (args.Length == 2 && !byValue)
            {
                // FirstOrDefault(collection, fallback) takes a value there.
                if (name != "Aggregate" && inv.TargetMethod.Parameters[1].Type.TypeKind != TypeKind.Delegate) return Fail();
                if (name != "Aggregate") walk = walk.Where(Matches(args[1].Value, walk.Element, name == "All"));
            }
            switch (name, args.Length)
            {
                case ("Sum", 1 or 2) when inv.Type?.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T:
                    if (args.Length == 2) walk = walk with { Element = Apply(args[1].Value, walk.Element) };
                    return $"Sum:{inv.Type!.Name}({walk})";
                case ("Count", 1 or 2): return $"Count({walk.Presence})";
                case ("Any", 1 or 2): return $"Any({walk.Presence})";
                case ("All", 2): return $"Not Any({walk.Presence})";
                case ("First" or "FirstOrDefault", 1 or 2): return $"{name}({walk})";
                case ("Contains", 2) when IsImmutable(args[1].Value.Type):
                    return $"Any({walk.Where([Commuted(walk.Element, "Eq", Atoms(args[1].Value))]).Presence})";
                case ("Aggregate", 3):
                    return $"Fold({walk.Presence};{Atoms(args[1].Value)};{Apply(args[2].Value, "A" + _depth, walk.Element)})";
                default: return Fail();
            }
        }

        private string Apply(IOperation function, params string[] arguments)
        {
            if (UnwrapLambda(function) is { } lambda) return InLambda(lambda, arguments, body => Atoms(body));
            return Called(function, arguments);
        }

        private IReadOnlyList<string> Matches(IOperation function, string element, bool negate)
        {
            if (UnwrapLambda(function) is { } lambda) return InLambda(lambda, [element], body => Condition(body, negate));
            return [(negate ? "Not " : "") + Called(function, [element])];
        }

        private string Called(IOperation function, string[] arguments)
        {
            var target = function;
            while (target is IConversionOperation or IDelegateCreationOperation) target = target.ChildOperations.First();
            if (target is not IMethodReferenceOperation m) return $"Invoke:{Atoms(target)}({string.Join(",", arguments)})";
            string receiver = Atoms(m.Instance);
            return $"Call:{(receiver.Length > 0 ? receiver + "." : "")}{m.Method.OriginalDefinition.ContainingType?.Name}.{m.Method.Name}({string.Join(",", arguments)})";
        }

        private T InLambda<T>(IAnonymousFunctionOperation lambda, string[] arguments, Func<IOperation, T> read)
        {
            var parameters = lambda.Symbol.Parameters;
            if (parameters.Length != arguments.Length) Fail();
            for (int i = 0; i < parameters.Length; i++) _params[parameters[i]] = i < arguments.Length ? arguments[i] : "";
            IOperation body = lambda.Body;
            if (lambda.Body.Operations is [IReturnOperation { ReturnedValue: { } value }]) body = value;
            else Fail();
            _depth++;
            var result = read(body);
            _depth--;
            return result;
        }

        // ---- conditions ----

        private string Test(IOperation? condition) => string.Join(" & ", Condition(condition, false).Order(StringComparer.Ordinal));

        /// <summary>The condition as parts that must all hold, with negation pushed inside.</summary>
        private IReadOnlyList<string> Condition(IOperation? condition, bool negate)
        {
            var op = Bare(condition);
            switch (op)
            {
                case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not:
                    return Condition(not.Operand, !negate);
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } b:
                    var left = Condition(b.LeftOperand, negate);
                    var right = Condition(b.RightOperand, negate);
                    if (b.OperatorKind == BinaryOperatorKind.ConditionalAnd != negate) return [.. left, .. right];
                    return ["(" + string.Join(" | ", new[] { left, right }.Select(p => string.Join(" & ", p.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal)) + ")"];
                case IBinaryOperation b when Comparison(b.OperatorKind) is { } compare:
                    return [Compared(b, compare, negate)];
                case IIsPatternOperation { Pattern: var pattern } p:
                    if (pattern is INegatedPatternOperation inner) (pattern, negate) = (inner.Pattern, !negate);
                    return pattern is IConstantPatternOperation constant ? [Commuted(Atoms(p.Value), negate ? "Ne" : "Eq", Atoms(constant.Value))] : [Fail()];
                default:
                    return [(negate ? "Not " : "") + Atoms(op)];
            }
        }

        private string Compared(IBinaryOperation b, string compare, bool negate)
        {
            string left = Atoms(b.LeftOperand), right = Atoms(b.RightOperand);
            // A size is never negative: "> 0", ">= 1" and "!= 0" say the same.
            if (SizeAgainst(b, compare) is { } nonEmpty)
                return $"{(IsConstant(Bare(b.LeftOperand)!) ? right : left)} {(nonEmpty != negate ? "Ne" : "Eq")} Zero";
            if (compare is "Eq" or "Ne") return Commuted(left, compare == "Eq" != negate ? "Eq" : "Ne", right);
            if (negate)
            {
                // !(a < b) is not "a >= b" for NaN and null.
                if (!IsOrdered(b.LeftOperand.Type) || !IsOrdered(b.RightOperand.Type)) return $"Not ({Directed(left, compare, right)})";
                compare = compare switch { "Lt" => "Ge", "Le" => "Gt", "Gt" => "Le", _ => "Lt" };
            }
            return Directed(left, compare, right);
        }

        private static bool? SizeAgainst(IBinaryOperation b, string compare)
        {
            var (size, number) = (Bare(b.LeftOperand)!, Bare(b.RightOperand)!);
            if (size.ConstantValue.HasValue)
            {
                (size, number) = (number, size);
                compare = compare switch { "Lt" => "Gt", "Le" => "Ge", "Gt" => "Lt", "Ge" => "Le", _ => compare };
            }
            if (size is not IPropertyReferenceOperation { Property.Name: "Length" or "Count" } and not IInvocationOperation { TargetMethod.Name: "Count" }) return null;
            return (compare, number.ConstantValue.HasValue ? number.ConstantValue.Value : null) switch
            {
                ("Gt" or "Ne", 0) or ("Ge", 1) => true,
                ("Eq" or "Le", 0) or ("Lt", 1) => false,
                _ => null,
            };
        }

        private static string Directed(string left, string compare, string right) => compare switch
        {
            "Gt" => $"{right} Lt {left}",
            "Ge" => $"{right} Le {left}",
            _ => $"{left} {compare} {right}",
        };

        private static string Commuted(string left, string op, string right) =>
            string.CompareOrdinal(left, right) <= 0 ? $"{left} {op} {right}" : $"{right} {op} {left}";

        private static string Ordered(string left, BinaryOperatorKind kind, string right) =>
            "(" + (IsCommutative(kind) ? Commuted(left, Op(kind), right) : $"{left} {Op(kind)} {right}") + ")";

        private static string? Comparison(BinaryOperatorKind kind) => kind switch
        {
            BinaryOperatorKind.Equals or BinaryOperatorKind.ObjectValueEquals => "Eq",
            BinaryOperatorKind.NotEquals or BinaryOperatorKind.ObjectValueNotEquals => "Ne",
            BinaryOperatorKind.LessThan => "Lt",
            BinaryOperatorKind.LessThanOrEqual => "Le",
            BinaryOperatorKind.GreaterThan => "Gt",
            BinaryOperatorKind.GreaterThanOrEqual => "Ge",
            _ => null,
        };

        // ---- expressions ----

        protected override string LocalRole(ILocalSymbol local)
        {
            if (SymbolEqualityComparer.Default.Equals(local, _accumulator)) return "A" + (_depth - 1);
            if (_values.TryGetValue(local, out var value))
            {
                Used(local);
                if (value.Walk is not null && value.Depth != _depth) Fail();
                return value.Text;
            }
            if (!_pending.Remove(local, out var init)) return Fail();
            _declared.Add(Named(local, init is null ? "" : Atoms(init)));
            return _values[local].Text;
        }

        protected override string ParamRole(IParameterSymbol param) => _params.GetValueOrDefault(param) ?? base.ParamRole(param);

        private void Used(ILocalSymbol local)
        {
            if (_open.TryGetValue(local, out int left)) _open[local] = left - 1;
        }

        protected override string Target(IOperation? op) => op is null or IDiscardOperation ? "_" : Atoms(op);

        /// <summary>Unlike the summary, names every operand: what cannot be written in full has no form.</summary>
        public override string Atoms(IOperation? op, bool consts = false)
        {
            if (op is null || _failed) return "";
            switch (op)
            {
                case IBinaryOperation { Type.SpecialType: SpecialType.System_Boolean } or IUnaryOperation { OperatorKind: UnaryOperatorKind.Not }:
                    return op is IBinaryOperation b && Comparison(b.OperatorKind) is null &&
                        b.OperatorKind is not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr) ? $"({base.Atoms(op)})" : $"({Test(op)})";
                case IIsPatternOperation:
                    return $"({Test(op)})";
                case IBinaryOperation or IConditionalOperation or ICoalesceOperation:
                    return $"({base.Atoms(op)})";
                case IConversionOperation { OperatorMethod: { } } or IConversionOperation { IsImplicit: false } when op.Type is { } to && !SymbolEqualityComparer.Default.Equals(to, op.ChildOperations.First().Type):
                    return $"To{to.Name}({Atoms(op.ChildOperations.First())})";
                case ITranslatedQueryOperation query:
                    return Atoms(query.Operation);
                case IInvocationOperation inv:
                    if (IsEnumerable(inv))
                    {
                        if (TryWalk(inv) is { } walk) return walk.ToString();
                        if (Terminal(inv) is { } value) return value;
                    }
                    // GetService<A>() and GetService<B>() differ in nothing else.
                    return base.Atoms(inv) + (!inv.TargetMethod.OriginalDefinition.TypeParameters.All(t => inv.TargetMethod.OriginalDefinition.Parameters.Any(p => Mentions(p.Type, t)))
                        ? $"<{string.Join(",", inv.TargetMethod.TypeArguments.Select(t => t.Name))}>" : "");
                case IPropertyReferenceOperation { Property.Name: "Count" or "Length", Instance: { } sized } when TryWalk(sized) is { } counted:
                    return $"Count({counted.Presence})";
                case IPropertyReferenceOperation { Property.IsIndexer: true, Arguments: [var at], Instance: { } list } when Current(list, at.Value) is { } item:
                    return item;
                case IArrayElementReferenceOperation { Indices: [var index] } cell when Current(cell.ArrayReference, index) is { } element:
                    return element;
                case IAnonymousFunctionOperation lambda:
                    string[] roles = [.. lambda.Symbol.Parameters.Select((_, i) => $"X{_depth}_{i}")];
                    return $"Lambda{{{InLambda(lambda, roles, body => Atoms(body))}}}";
                case IDelegateCreationOperation { Target: IMethodReferenceOperation } or IMethodReferenceOperation:
                    return Called(op, []);
                case IObjectCreationOperation created:
                    return base.Atoms(created) + Members(created.Initializer);
                case IAnonymousObjectCreationOperation anonymous:
                    return $"New:{{{string.Join(",", anonymous.Initializers.Select(i => Atoms(i)))}}}";
                case ITupleOperation tuple:
                    return $"Tuple({string.Join(",", tuple.Elements.Select(e => Atoms(e)))})";
                case IArrayCreationOperation { Initializer: { } values }:
                    return $"Array({string.Join(",", values.ElementValues.Select(e => Atoms(e)))})";
                case IInterpolationOperation hole:
                    return $"{{{Atoms(hole.Expression)}:{hole.FormatString?.Syntax}}}";
                case ILiteralOperation { ConstantValue: { HasValue: true, Value: null or bool } } l:
                    return l.ConstantValue.Value is bool flag ? (flag ? "true" : "false") : "null";
                case IInterpolatedStringTextOperation:
                    return "C";
                case IConditionalAccessOperation access:
                    return $"({Atoms(access.Operation)})?{Atoms(access.WhenNotNull)}";
                case IConditionalAccessInstanceOperation:
                    return "";
                case ISimpleAssignmentOperation or ICompoundAssignmentOperation or IIncrementOrDecrementOperation or IUnaryOperation or
                    IArrayElementReferenceOperation or IConversionOperation or IParenthesizedOperation or IAwaitOperation or IDelegateCreationOperation or
                    IInterpolatedStringOperation or ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation or
                    IFieldReferenceOperation or IPropertyReferenceOperation or ILiteralOperation or IDefaultValueOperation or IArgumentOperation:
                    return op is IArgumentOperation a ? Atoms(a.Value) : base.Atoms(op);
                default:
                    return Fail();
            }
        }

        private string Members(IObjectOrCollectionInitializerOperation? initializer) =>
            // Literals are not told apart, so neither are lists of them.
            initializer is null ? "" : initializer.Initializers.All(i => i is IInvocationOperation { Arguments: [{ Value.ConstantValue.HasValue: true }] }) ? "{C}" : $"{{{string.Join(",", initializer.Initializers.Select(i => Atoms(i)))}}}";

        /// <summary>The element a loop index points at.</summary>
        private string? Current(IOperation collection, IOperation index)
        {
            var at = Bare(index);
            var local = at is IIncrementOrDecrementOperation step ? step.Target as ILocalReferenceOperation : at as ILocalReferenceOperation;
            if (local is null || !_cursors.TryGetValue(local.Local, out var cursor)) return null;
            bool stepped = at is IIncrementOrDecrementOperation && ReferenceEquals(at, cursor.Step) &&
                at.Syntax.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression);
            return (stepped || cursor.Plain && at is ILocalReferenceOperation) && Atoms(collection) == cursor.Source ? cursor.Element : Fail();
        }

        // ---- facts ----

        private static List<IOperation> Flatten(IOperation? body)
        {
            var list = new List<IOperation>();
            void Add(IOperation? op)
            {
                if (op is IBlockOperation b)
                    foreach (var o in b.Operations)
                    {
                        if (o is ITryOperation t && IsRethrowWrap(t)) Add(t.Body);
                        else if (o is IBlockOperation) Add(o);
                        else list.Add(o);
                    }
                else if (op is not null) list.Add(op);
            }
            Add(body);
            return list;
        }

        private static IOperation? Bare(IOperation? op)
        {
            while (true)
            {
                if (op is IConversionOperation { OperatorMethod: null } c && (NumericCategory(c.Type) is not { } to || NumericCategory(c.Operand.Type) is not { } from || from == to)) op = c.Operand;
                else if (op is IParenthesizedOperation p) op = p.Operand;
                else if (op is ITranslatedQueryOperation q) op = q.Operation;
                else return op;
            }
        }

        private static IEnumerable<IOperation> Descendants(IOperation op)
        {
            yield return op;
            foreach (var child in op.ChildOperations)
                foreach (var inner in Descendants(child)) yield return inner;
        }

        private static int Uses(ILocalSymbol local, IOperation op) =>
            Descendants(op).Count(o => o is ILocalReferenceOperation l && SymbolEqualityComparer.Default.Equals(l.Local, local));

        private static int Writes(ILocalSymbol local, IOperation op) => Descendants(op).Count(o => o switch
        {
            IAssignmentOperation a => a.Target,
            IIncrementOrDecrementOperation i => i.Target,
            IArgumentOperation { Parameter.RefKind: not RefKind.None } arg => arg.Value,
            _ => null,
        } is ILocalReferenceOperation l && SymbolEqualityComparer.Default.Equals(l.Local, local));

        private static bool IsEnumerable(IInvocationOperation inv) =>
            inv.TargetMethod.ContainingType is { Name: "Enumerable", ContainingNamespace: { Name: "Linq", ContainingNamespace.Name: "System" } };

        /// <summary>Whether a call names the type parameter in its arguments; then they already tell the types apart.</summary>
        private static bool Mentions(ITypeSymbol type, ITypeParameterSymbol parameter) => type switch
        {
            IArrayTypeSymbol array => Mentions(array.ElementType, parameter),
            INamedTypeSymbol named => named.TypeArguments.Any(t => Mentions(t, parameter)),
            _ => SymbolEqualityComparer.Default.Equals(type, parameter),
        };

        private static bool IsConstant(IOperation op) => op is ILiteralOperation or IDefaultValueOperation || op.ConstantValue.HasValue && op is IUnaryOperation;

        private static bool IsZero(object? value) => value is int or long or short or byte or uint or ulong or ushort or sbyte or decimal or double or float &&
            Convert.ToDouble(value, CultureInfo.InvariantCulture) == 0;

        private static bool IsList(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "List", Arity: 1, ContainingNamespace.Name: "Generic" };
        private static bool IsSet(ITypeSymbol? type) => type is INamedTypeSymbol { Name: "HashSet", Arity: 1, ContainingNamespace.Name: "Generic" };

        private static bool IsCollection(ITypeSymbol? type) => IsList(type) || IsSet(type) ||
            type is INamedTypeSymbol { Name: "ICollection" or "IList", Arity: 1, ContainingNamespace.Name: "Generic" };

        private static bool IsNewCollection(IOperation init) => IsCollection(init.Type) && init switch
        {
            IObjectCreationOperation { Initializer: null } c => c.Arguments.Length == 0 || IsSet(c.Type) && c.Arguments is [{ Parameter.Type.Name: "IEqualityComparer" }],
            ICollectionExpressionOperation { Elements.Length: 0 } => true,
            _ => false,
        };

        private string Comparer(IOperation init) => init is IObjectCreationOperation { Arguments: [var comparer] } ? Atoms(comparer.Value) : "";

        private static bool IsImmutable(ITypeSymbol? type) => type is { IsValueType: true } or { SpecialType: SpecialType.System_String };

        private static bool IsOrdered(ITypeSymbol? type) => type is { TypeKind: TypeKind.Enum } or
            { SpecialType: >= SpecialType.System_Char and <= SpecialType.System_Decimal or SpecialType.System_DateTime };

        private static bool IsPure(IOperation op) => !Descendants(op).Any(IsImpure);

        private static bool IsImpure(IOperation op) => op switch
        {
            IInvocationOperation inv => !IsEnumerable(inv) && !(inv.TargetMethod.ContainingType is { } type &&
                (IsValue(type) || type is { Name: "Math" or "MathF" or "Convert" or "StringComparer", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })),
            IPropertyReferenceOperation p => p.Property.Name is "Now" or "UtcNow",
            IObjectCreationOperation or IAnonymousObjectCreationOperation or IAssignmentOperation or IIncrementOrDecrementOperation or IAwaitOperation or
                IDynamicInvocationOperation or ICollectionExpressionOperation or IArrayCreationOperation => true,
            _ => false,
        };

        // Numbers, strings, dates: their methods return a result and change nothing.
        private static bool IsValue(ITypeSymbol type) => type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String or SpecialType.System_DateTime ||
            type is { Name: "TimeSpan" or "DateOnly" or "TimeOnly" or "DateTimeOffset", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

        private bool ReadsState(IOperation op) => Descendants(op).Any(o => o switch
        {
            IPropertyReferenceOperation p => !IsValue(p.Property.ContainingType),
            IFieldReferenceOperation f => !f.Field.IsReadOnly && !f.Field.IsConst,
            IInvocationOperation inv => IsEnumerable(inv),
            IArrayElementReferenceOperation => true,
            IParameterReferenceOperation p => _written.Contains(p.Parameter),
            ILocalReferenceOperation l => _written.Contains(l.Local),
            _ => false,
        });
    }
}
