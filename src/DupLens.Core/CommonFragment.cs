using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Hashing;
using System.Text;

namespace DupLens.Core;

/// <summary>The largest run of whole statements that two methods share, and what lies around it.</summary>
/// <param name="Lines">Bounds in both methods and the number of tokens.</param>
/// <param name="Outputs">Variables set inside and used after the run; an extracted method has to return them.</param>
/// <param name="WholeBody">The run is the entire body of both methods.</param>
public sealed record CommonFragment(FragmentPair Lines, int Statements, int Outputs, bool WholeBody)
{
    /// <summary>The same floor as for whole methods: a shorter fragment costs more than it saves.</summary>
    public const int MinTokens = 50;

    /// <summary>The run decides something: it has a branch, a loop, an exception handler or a combined condition.
    /// Without them it is mostly a list of assignments, mappings or registrations. Checks of arguments for null do not count.</summary>
    internal bool HasLogic { get; init; }

    /// <summary>
    /// Compares normalized statements: member names must match, literals are masked, parameters and locals may
    /// be renamed consistently. Statements that leave the method (return, yield) or resolve to different calls
    /// split the run, so everything inside can move to one method and every difference stays outside.
    /// </summary>
    public static CommonFragment? Find(ExtractedUnit a, ExtractedUnit b)
    {
        if (a.Tokens.IsDefaultOrEmpty || b.Tokens.IsDefaultOrEmpty) return null;
        // Two runs may be equal in everything the ranking below looks at. Then the first one found wins, so the walk has one order.
        if (ReportOrder.Instance.Compare(a.Info, b.Info) > 0)
            return Find(b, a) is { } found
                ? found with { Lines = new FragmentPair(found.Lines.StartLineB, found.Lines.EndLineB, found.Lines.StartLineA, found.Lines.EndLineA, found.Lines.TokensMatched) } : null;
        var left = StatementLists(a.Tokens);
        var right = StatementLists(b.Tokens);
        var callsA = CallsByName(a);
        var callsB = CallsByName(b);
        var forward = new Dictionary<string, string>(StringComparer.Ordinal);
        var backward = new Dictionary<string, string>(StringComparer.Ordinal);
        CommonFragment? best = null;
        (int Tokens, bool HasLogic, int Outputs, int Starts) bestRank = default;
        foreach (var x in left)
            foreach (var y in right)
                for (int i = 0; i < x.Count; i++)
                    for (int j = 0; j < y.Count; j++)
                    {
                        int length = MatchLength(x, i, y, j);
                        if (length == 0) continue;
                        bool whole = x.IsBody && y.IsBody && i == 0 && j == 0 && length == x.Count && length == y.Count;
                        bool tail = x.IsBody && y.IsBody && i + length == x.Count && j + length == y.Count;
                        // A run up to the end of both methods may return; otherwise stop before the first exit.
                        if (!tail)
                        {
                            int stay = 0;
                            while (stay < length && !x[i + stay].Exits && !y[j + stay].Exits) stay++;
                            length = stay;
                        }
                        if (length == 0) continue;
                        int start = x[i].Start, end = x[i + length - 1].End;
                        int startB = y[j].Start, endB = y[j + length - 1].End;
                        int tokens = end - start;
                        if (tokens < MinTokens || tokens < bestRank.Tokens) continue;
                        // Runs of one size are ranked by what the reports look at.
                        var rank = (tokens, HasLogic: Decides(a.Tokens, start, end),
                            Outputs: -Math.Max(CountOutputs(a.Tokens, start, end), CountOutputs(b.Tokens, startB, endB)), Starts: -(start + startB));
                        if (best is not null && rank.CompareTo(bestRank) <= 0) continue;
                        bestRank = rank;
                        best = new CommonFragment(new FragmentPair(
                                a.Info.StartLine + a.Tokens[start].Line, a.Info.StartLine + a.Tokens[end - 1].Line,
                                b.Info.StartLine + b.Tokens[startB].Line, b.Info.StartLine + b.Tokens[endB - 1].Line, tokens),
                            length, -rank.Outputs, whole) { HasLogic = rank.HasLogic };
                    }
        return best;

        int MatchLength(StatementList x, int i, StatementList y, int j)
        {
            forward.Clear();
            backward.Clear();
            int n = 0;
            while (i + n < x.Count && j + n < y.Count && Same(x[i + n], y[j + n])) n++;
            return n;
        }

        bool Same(Statement s, Statement t)
        {
            if (s.End - s.Start != t.End - t.Start) return false;
            for (int k = 0; k < s.End - s.Start; k++)
            {
                var ta = a.Tokens[s.Start + k];
                var tb = b.Tokens[t.Start + k];
                if (ta.Kind != tb.Kind) return false;
                if (IsSlot(ta.Text) && IsSlot(tb.Text))
                {
                    if (forward.TryGetValue(ta.Text, out var known) ? known != tb.Text : backward.ContainsKey(tb.Text)) return false;
                    forward[ta.Text] = tb.Text;
                    backward[tb.Text] = ta.Text;
                }
                else if (ta.Text != tb.Text) return false;
                // The same name may resolve to different methods.
                else if (callsA.TryGetValue(ta.Text, out var ca) && callsB.TryGetValue(tb.Text, out var cb) && !ca.Overlaps(cb)) return false;
            }
            return true;
        }
    }

    /// <summary>Hashes of every shortest run of whole statements with at least <see cref="MinTokens"/> tokens.
    /// Two methods with a common fragment share the hash of its beginning, so only such pairs need <see cref="Find"/>.</summary>
    internal static IReadOnlySet<Hash128> Starts(ExtractedUnit u)
    {
        var hashes = new HashSet<Hash128>();
        if (u.Tokens.IsDefaultOrEmpty || u.Tokens.Length < MinTokens) return hashes;
        foreach (var list in StatementLists(u.Tokens))
            for (int i = 0, last = 0; i < list.Count; i++)
            {
                last = Math.Max(last, i);
                while (last < list.Count && list[last].End - list[i].Start < MinTokens) last++;
                if (last == list.Count) break;
                hashes.Add(RunHash(u.Tokens, list[i].Start, list[last].End));
            }
        return hashes;
    }

    /// <summary>Parameters and locals count by the order in which the run mentions them.</summary>
    private static Hash128 RunHash(ImmutableArray<NormToken> tokens, int start, int end)
    {
        var hasher = new XxHash128();
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        Span<byte> head = stackalloc byte[6];
        for (int i = start; i < end; i++)
        {
            string text = tokens[i].Text;
            byte[] bytes = IsSlot(text) ? [] : Encoding.UTF8.GetBytes(text);
            int size = bytes.Length;
            if (IsSlot(text))
            {
                if (!slots.TryGetValue(text, out int slot)) slots[text] = slot = slots.Count;
                size = -slot - 1;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(head[..2], tokens[i].Kind);
            BinaryPrimitives.WriteInt32LittleEndian(head[2..], size);
            hasher.Append(head);
            hasher.Append(bytes);
        }
        return Hash128.FromBytes(hasher.GetHashAndReset());
    }

    private readonly record struct Statement(int Start, int End, bool Exits);

    private sealed class StatementList(bool isBody) : List<Statement>
    {
        public bool IsBody { get; } = isBody;
    }

    internal static bool IsBranch(NormToken t) => t.Text is "if" or "for" or "foreach" or "while" or "switch" or "catch" or "&&" or "||";

    private static bool Decides(ImmutableArray<NormToken> tokens, int start, int end)
    {
        for (int i = start; i < end; i++)
            if (NullCheckEnd(tokens, i, end) is var next and > 0) i = next - 1;
            else if (IsBranch(tokens[i])) return true;
        return false;
    }

    /// <summary>The end of <c>if (x is null) throw …;</c> that starts here, or 0. Any other condition is a rule of the method.</summary>
    private static int NullCheckEnd(ImmutableArray<NormToken> tokens, int start, int end)
    {
        if (tokens[start].Text != "if") return 0;
        int i = start + 1, depth = 0;
        bool aboutNull = false;
        for (; i < end; i++)
        {
            string text = tokens[i].Text;
            if (text == "(") depth++;
            else if (text == ")") { if (--depth == 0) break; }
            else if (text is "$lit:null" or "IsNullOrEmpty" or "IsNullOrWhiteSpace") aboutNull = true;
            else if (text is "==" or "is" or "||" or "." || IsSlot(text)) continue;
            else if (!text.All(c => char.IsLetterOrDigit(c) || c == '_') || (i + 1 < end && tokens[i + 1].Text == "(")) return 0; // another operator or call
        }
        bool block = ++i < end && tokens[i].Text == "{";
        if (block) i++;
        if (!aboutNull || i >= end || tokens[i].Text != "throw") return 0;
        for (depth = 0; i < end && (depth > 0 || tokens[i].Text != ";"); i++)
            depth += tokens[i].Text switch { "(" or "{" or "[" => 1, ")" or "}" or "]" => -1, _ => 0 };
        i += block ? 2 : 1;
        return i <= end && (i == tokens.Length || tokens[i].Text != "else") ? i : 0;
    }

    internal static bool IsSlot(string text) =>
        text.Length > 2 && text[0] == '$' && text[1] is 'p' or 'v' && char.IsAsciiDigit(text[2]);

    private static Dictionary<string, HashSet<string>> CallsByName(ExtractedUnit u) =>
        RefactoringCost.Calls(u).GroupBy(id => RefactoringCost.ShortName(id).Split('.').Last(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>Locals first seen inside the run, or reassigned there, and used after it.</summary>
    private static int CountOutputs(ImmutableArray<NormToken> tokens, int start, int end)
    {
        var before = tokens.Take(start).Select(t => t.Text).Where(IsSlot).ToHashSet(StringComparer.Ordinal);
        var after = tokens.Skip(end).Select(t => t.Text).Where(IsSlot).ToHashSet(StringComparer.Ordinal);
        var outputs = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < end; i++)
            if (IsSlot(tokens[i].Text) && after.Contains(tokens[i].Text) &&
                (!before.Contains(tokens[i].Text) || (i + 1 < end && IsAssignment(tokens[i + 1].Text))))
                outputs.Add(tokens[i].Text);
        return outputs.Count;
    }

    private static bool IsAssignment(string text) =>
        text is "++" or "--" || (text.EndsWith('=') && text is not ("==" or "!=" or "<=" or ">="));

    /// <summary>The body and every nested block as lists of statements, found from the token stream alone.</summary>
    private static List<StatementList> StatementLists(ImmutableArray<NormToken> tokens)
    {
        var lists = new List<StatementList>();
        int open = 0, round = 0;
        for (; open < tokens.Length; open++)
        {
            string text = tokens[open].Text;
            if (text == "(") round++;
            else if (text == ")") round--;
            else if (text == "{" && round == 0) break;
        }
        if (open < tokens.Length) Parse(open, isBody: true);
        return lists;

        // Returns the index of the closing brace.
        int Parse(int brace, bool isBody)
        {
            var list = new StatementList(isBody);
            lists.Add(list);
            int i = brace + 1;
            while (i < tokens.Length && tokens[i].Text != "}")
            {
                int start = i;
                bool exits = false, loop = false;
                int depth = 0, lambda = 0;
                var blocks = new Stack<bool>(); // true = body of a lambda, whose return stays inside
                for (; i < tokens.Length; i++)
                {
                    string text = tokens[i].Text;
                    if (text is "(" or "[") depth++;
                    else if (text is ")" or "]") depth--;
                    else if (text == "{")
                    {
                        bool isLambda = i > 0 && tokens[i - 1].Text == "=>";
                        if (depth == 0 && blocks.Count == 0 && IsBlockStart(tokens[i - 1].Text)) Parse(i, isBody: false);
                        blocks.Push(isLambda);
                        if (isLambda) lambda++;
                        depth++;
                    }
                    else if (text == "}")
                    {
                        if (blocks.Count == 0) { i--; break; } // malformed, give the brace back
                        if (blocks.Pop()) lambda--;
                        depth--;
                        if (depth == 0 && !Continues(tokens[start].Text, i + 1)) break;
                    }
                    else if (text == ";" && depth == 0 && !Continues("", i + 1)) break;
                    else if (lambda == 0)
                    {
                        loop |= text is "for" or "foreach" or "while" or "do" or "switch";
                        exits |= text is "return" or "yield" or "goto" || (text is "break" or "continue" && !loop);
                    }
                }
                i = Math.Min(i + 1, tokens.Length);
                if (i <= start) break;
                list.Add(new Statement(start, i, exits));
            }
            return i;
        }

        bool Continues(string first, int next) => next < tokens.Length &&
            (tokens[next].Text is "else" or "catch" or "finally" or ";" or "." or "," or "?" or "!" or "?." or "??" or "is" or "as" or "with" ||
             (first == "do" && tokens[next].Text == "while"));

        static bool IsBlockStart(string previous) => previous is ")" or "else" or "try" or "finally" or "do" or "catch";
    }
}
