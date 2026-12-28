using System.Globalization;
using System.Text;
using DupLens.Core;

namespace DupLens.Quality;

/// <summary>What every T4 gate costs: removes or moves one gate at a time and counts found and false pairs.</summary>
internal static class GateReport
{
    private sealed record Pair(string Set, bool Truth, bool Structural, double Cos, CloneEvidence Evidence, bool ApiDisjoint, BehaviorCompat Behavior, bool SameWalk);

    /// <summary>A pair is linked by T1–T3, or passes every T4 gate that is not switched off.</summary>
    private sealed record Gates(double Cos, double StructOrApi, double MinStruct, bool Api = true, bool Behavior = true, bool SameWalk = true)
    {
        public bool Link(Pair p, DetectionProfile profile)
        {
            if (p.Structural) return true;
            if (SameWalk && p.SameWalk) return true;
            if (Api && p.ApiDisjoint || Behavior && p.Behavior == BehaviorCompat.Different) return false;
            return p.Cos >= Cos && p.Evidence.Struct >= MinStruct &&
                (StructOrApi == 0 || p.Evidence.Struct >= profile.T4StructGate || p.Evidence.ApiJaccard >= profile.T4ApiGate);
        }
    }

    public static string Build(IEnumerable<Case> cases, IReadOnlyDictionary<string, ExtractedUnit> units, UnitBatch batch,
        Func<ExtractedUnit, float[]> vector)
    {
        var text = new StringBuilder("# Вклад порогов T4\n\nНайденные и ложные пары, если убрать или сдвинуть один порог. Остальные пороги не меняются.\n");
        foreach (string name in new[] { "strict", "default", "lenient" })
        {
            var profile = DetectionProfile.ByName(name)!;
            var pairs = cases.Where(c => c.Kind != "CI" && c.Ids.Length == 2).Select(c =>
            {
                var (a, b) = (units[c.Seed + c.Ids[0]], units[c.Seed + c.Ids[1]]);
                bool structural = DuplicateGrouper.Group([a, b], TestsMode.Separate, profile, batch.ProjectReferences, batch.LinkedSources).Any(Baseline.IsLogical);
                return new Pair(c.Kind is "Independent" or "Traversal" or "Chain" ? c.Kind : "Original", c.Pairs.Length > 0, structural,
                    SemanticMatcher.Cosine(vector(a), vector(b)), PairVerifier.ComputeEvidence(a, b, profile),
                    !a.ApiSet.IsDefaultOrEmpty && !b.ApiSet.IsDefaultOrEmpty && PairVerifier.ApiJaccard(a, b) == 0,
                    BehaviorDiff.Classify(a.Behavior, b.Behavior), a.WalkSig != default && a.WalkSig == b.WalkSig && !PairVerifier.OwnApiDisjoint(a, b));
            }).ToList();
            var current = new Gates(profile.T4CosGate, 1, profile.T4MinStruct);
            text.Append(CultureInfo.InvariantCulture, $"\n## {name}\n\n| Пороги | Исходные | Независимые | Обходы | LINQ |\n|---|---:|---:|---:|---:|\n");
            foreach (var (label, gates) in new (string, Gates)[]
            {
                ("все пороги", current),
                ("без порога косинуса", current with { Cos = -1 }),
                ("косинус −0,05", current with { Cos = profile.T4CosGate - 0.05 }),
                ("косинус +0,02", current with { Cos = profile.T4CosGate + 0.02 }),
                ("без порога «структура или API»", current with { StructOrApi = 0 }),
                ("без минимума структуры", current with { MinStruct = 0 }),
                ("без запрета непересекающихся API", current with { Api = false }),
                ("без поведенческого фильтра", current with { Behavior = false }),
                ("без правила одинакового обхода", current with { SameWalk = false }),
            })
            {
                string Count(string set) => $"{pairs.Count(p => p.Set == set && p.Truth && gates.Link(p, profile))} / {pairs.Count(p => p.Set == set && p.Truth)}, " +
                    $"ложных {pairs.Count(p => p.Set == set && !p.Truth && gates.Link(p, profile))}";
                text.Append(CultureInfo.InvariantCulture, $"| {label} | {Count("Original")} | {Count("Independent")} | {Count("Traversal")} | {Count("Chain")} |\n");
            }
        }
        return text.ToString();
    }
}
