namespace DupLens.Core;

/// <summary>Where one method contains the shared run of statements.</summary>
public sealed record FragmentPlace(ExtractedUnit Unit, int StartLine, int EndLine);

/// <summary>Methods that differ as a whole but repeat one step.</summary>
/// <param name="Places">Lines of the step in every method.</param>
/// <param name="Largest">The longest run two of the methods share; with more methods the part common to all can be shorter.</param>
public sealed record SharedFragment(IReadOnlyList<FragmentPlace> Places, CommonFragment Largest);

/// <summary>Repeated steps in methods that no family unites. Listed are the cheap ones, a private method of the same class
/// with at most one result, and the large ones with logic wherever they are. The others are counted: they are short,
/// return many values or only list assignments. Neither affects families, their order or the exit code.</summary>
/// <param name="Listed">The largest first.</param>
/// <param name="Others">Places in main code that do not meet the conditions of the list.</param>
public sealed record SharedFragments(IReadOnlyList<SharedFragment> Listed, int Others)
{
    /// <summary>With how many of the next methods with the same step a method is compared. A larger group still becomes one finding:
    /// methods of a class are next to each other, and every method is linked with its neighbours.</summary>
    private const int MaxComparedMethods = 60;

    /// <summary>A step of different classes needs a new home and often a second result, so it has to be larger to pay off.</summary>
    private const int MinLargeTokens = 75;

    /// <param name="copies">Shown as whole methods, so their common steps are not repeated here.</param>
    public static SharedFragments Find(IReadOnlyList<ExtractedUnit> units, IEnumerable<CloneFamily> families,
        IReadOnlyList<ExtendedCopy>? copies = null, CancellationToken ct = default)
    {
        var methods = MainMethods(units);
        var starts = new IReadOnlySet<Hash128>[methods.Length];
        Parallel.For(0, methods.Length, new ParallelOptions { CancellationToken = ct }, i => starts[i] = CommonFragment.Starts(methods[i]));
        var byStart = new Dictionary<Hash128, List<int>>();
        for (int i = 0; i < methods.Length; i++)
            foreach (var hash in starts[i])
                (byStart.TryGetValue(hash, out var list) ? list : byStart[hash] = []).Add(i);

        var candidates = new HashSet<(int A, int B)>();
        foreach (var same in byStart.Values)
            for (int i = 0; i < same.Count; i++)
                for (int j = i + 1; j < same.Count && j <= i + MaxComparedMethods; j++)
                    candidates.Add((same[i], same[j]));

        var reported = ByPlace(families.Select(f => f.Members).Concat((copies ?? []).SelectMany(c => c.Pairs).Select(p => new[] { p.Shorter, p.Longer })));
        var pairs = candidates.Where(c => !PairVerifier.OverlapsInSameFile(methods[c.A], methods[c.B]) && !Together(reported, methods[c.A].Info, methods[c.B].Info))
            .Order().ToArray();
        var found = new CommonFragment?[pairs.Length];
        Parallel.For(0, pairs.Length, new ParallelOptions { CancellationToken = ct }, i => found[i] = CommonFragment.Find(methods[pairs[i].A], methods[pairs[i].B]));

        var local = LocalFunctions(methods);
        var shared = pairs.Zip(found).Where(x => x.Second is not null).Select(x => new Pair(methods[x.First.A], methods[x.First.B], x.Second!))
            .Where(p => !RepeatsLocalFunction(p, local, reported)).ToList();
        return new SharedFragments(Group(shared.Where(IsListed))
            .OrderByDescending(f => f.Largest.Lines.TokensMatched * (f.Places.Count - 1)).ThenBy(f => f.Places[0].Unit.Info.FilePath, StringComparer.Ordinal)
            .ThenBy(f => f.Places[0].StartLine).ToList(), Group(shared.Where(p => !IsListed(p))).Count);
    }

    private sealed record Pair(ExtractedUnit A, ExtractedUnit B, CommonFragment Fragment)
    {
        public FragmentPlace PlaceA => new(A, Fragment.Lines.StartLineA, Fragment.Lines.EndLineA);
        public FragmentPlace PlaceB => new(B, Fragment.Lines.StartLineB, Fragment.Lines.EndLineB);
    }

    private static bool IsListed(Pair p) => IsCheap(p)
        || (p.Fragment is { Outputs: <= 2, HasLogic: true } && p.Fragment.Lines.TokensMatched >= MinLargeTokens);

    private static bool IsCheap(Pair p) => p.Fragment.Outputs <= 1
        && p.A.Info.OwnerType == p.B.Info.OwnerType && p.A.Info.ProjectName == p.B.Info.ProjectName;

    /// <summary>Pairs are about one step when they meet in the same lines of a method, not just in the same method.</summary>
    private static List<SharedFragment> Group(IEnumerable<Pair> pairs)
    {
        var ordered = pairs.OrderByDescending(p => p.Fragment.Lines.TokensMatched).ToList();
        var links = new UnionFind(ordered.Count);
        var seen = new Dictionary<UnitInfo, List<(FragmentPlace Place, int Pair)>>();
        for (int i = 0; i < ordered.Count; i++)
            foreach (var place in new[] { ordered[i].PlaceA, ordered[i].PlaceB })
            {
                var places = seen.TryGetValue(place.Unit.Info, out var known) ? known : seen[place.Unit.Info] = [];
                foreach (var (other, pair) in places)
                    if (place.StartLine <= other.EndLine && other.StartLine <= place.EndLine) links.Union(pair, i);
                places.Add((place, i));
            }
        return ordered.Select((p, i) => (Pair: p, Root: links.Find(i))).GroupBy(x => x.Root, x => x.Pair)
            .Select(g => new SharedFragment(g.SelectMany(p => new[] { p.PlaceA, p.PlaceB }).DistinctBy(p => p.Unit.Info)
                .OrderBy(p => p.Unit.Info.FilePath, StringComparer.Ordinal).ThenBy(p => p.StartLine).ToList(), g.First().Fragment)).ToList();
    }

    /// <summary>Methods worth an advice, in one order. A file linked into several projects, or built for several frameworks, is one text.</summary>
    internal static ExtractedUnit[] MainMethods(IEnumerable<ExtractedUnit> units) =>
        units.Where(u => !u.Info.IsTest && !u.IsFrameworkTemplate && !IsMigration(u.Info)).OrderBy(u => u.Info, ReportOrder.Instance)
            .DistinctBy(u => (u.Info.FilePath, u.Info.StartOffset)).ToArray();

    /// <summary>Applied migrations are history: they repeat each other and must not change together.</summary>
    internal static bool IsMigration(UnitInfo m)
    {
        string type = m.OwnerType.Split('.')[^1];
        return type.EndsWith("Migration", StringComparison.Ordinal) || type.EndsWith("Migrations", StringComparison.Ordinal)
            || m.FilePath.Split('/', '\\').SkipLast(1).Contains("Migrations", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Local functions that are methods of their own, by the method around them.</summary>
    private static ILookup<UnitInfo, ExtractedUnit> LocalFunctions(ExtractedUnit[] methods) =>
        methods.GroupBy(m => m.Info.FilePath, StringComparer.Ordinal).SelectMany(file =>
        {
            var around = new Stack<ExtractedUnit>();
            var found = new List<(UnitInfo Outer, ExtractedUnit Inner)>();
            foreach (var m in file.OrderBy(m => m.Info.StartOffset).ThenByDescending(m => m.Info.EndOffset))
            {
                while (around.Count > 0 && around.Peek().Info.EndOffset <= m.Info.StartOffset) around.Pop();
                found.AddRange(around.Select(outer => (outer.Info, m)));
                around.Push(m);
            }
            return found;
        }).ToLookup(x => x.Outer, x => x.Inner);

    /// <summary>The run belongs to a local function that is compared on its own, or it is little more than local functions
    /// whose copies some family already shows.</summary>
    private static bool RepeatsLocalFunction(Pair p, ILookup<UnitInfo, ExtractedUnit> local, Dictionary<(string, int), HashSet<int>> reported)
    {
        static bool Within(FragmentPlace place, UnitInfo m) => m.StartLine <= place.StartLine && place.EndLine <= m.EndLine;
        static bool Contains(FragmentPlace place, UnitInfo m) => place.StartLine <= m.StartLine && m.EndLine <= place.EndLine;
        if (local[p.A.Info].Any(m => Within(p.PlaceA, m.Info)) || local[p.B.Info].Any(m => Within(p.PlaceB, m.Info))) return true;
        var inB = local[p.B.Info].Where(m => Contains(p.PlaceB, m.Info)).ToList();
        int known = local[p.A.Info].Where(m => Contains(p.PlaceA, m.Info) && inB.Exists(other => Together(reported, m.Info, other.Info)))
            .Sum(m => m.Info.TokenCount);
        return p.Fragment.Lines.TokensMatched - known < CommonFragment.MinTokens;
    }

    /// <summary>By the place in the source: a family may hold the same text from another project or framework.</summary>
    internal static Dictionary<(string, int), HashSet<int>> ByPlace(IEnumerable<IReadOnlyList<ExtractedUnit>> groups)
    {
        var reported = new Dictionary<(string, int), HashSet<int>>();
        int id = 0;
        foreach (var members in groups)
        {
            foreach (var key in members.Select(m => (m.Info.FilePath, m.Info.StartOffset)))
                (reported.TryGetValue(key, out var ids) ? ids : reported[key] = []).Add(id);
            id++;
        }
        return reported;
    }

    internal static bool Together(Dictionary<(string, int), HashSet<int>> reported, UnitInfo a, UnitInfo b) =>
        reported.TryGetValue((a.FilePath, a.StartOffset), out var x) && reported.TryGetValue((b.FilePath, b.StartOffset), out var y) && x.Overlaps(y);
}
