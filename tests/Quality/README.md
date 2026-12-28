# DupLens quality check

From the repository root run `pwsh -File tests/Quality/run.ps1`. You need Node.js, the project's .NET SDK and a running local Ollama with qwen3-embedding:0.6b. The vectors are stored in artifacts/quality/vectors.db. To recompute from existing results, run `node tests/Quality/metrics.mjs`.

The generator creates Cases.cs and labels.json in artifacts/quality. The labelling is defined by the transformation rules before the analysis. 50 bases are 10 operations on an array (sum, product, extremes, squares, absolute values, remainders, counter, range clamping and deviations) for 5 numeric types. Each gives 18 scenarios. These are related synthetic observations. Behavior is assumed to be checked on non-empty and empty arrays without null, overflows or non-numeric values. There is no independent expert labelling.

| Class | Variants | Count |
|---|---|---:|
| T1 | AB, a copy in another class | 50 |
| T2 | AR, AV, renaming of the method and variables | 100 |
| T2p | AL, AM, constants changed | 100 |
| T3 | AG, AH, AI, an empty array check or intermediate variables added | 150 |
| T4 | AJ, AK, AQ, a switch from foreach to for, while or Where | 150 |
| Negative | AN, AO, AP, AS, AT, the operation, condition, sign of the result, input array or loop control changed | 250 |
| Group | ABN, two copies and a different operation | 50 |
| CI | new pair, growth, shrinking, weak extension, repeat without changes | 50 |

The solution is extracted by Roslyn once. Vectors are computed in batches of 32 for unique canonical text. DuplicateGrouper, SemanticStage with scope all and Recommendations are called on each isolated set. The profiles use the same vectors. If T4 is skipped, the measurement stops. CI additionally calls FamilyComparison with the report of the previous state. BlocksNewCode is checked; running the CLI and process exit codes are not part of this metric.

## Independent set

independent.mjs contains another 32 hand-written pairs without SeedNN templates. Each has its own task and two implementations. 16 pairs must solve the same task, for the other 16 inputs with differing answers are given. Before scanning, a separate Checks application calls both methods on fresh inputs and verifies the labels. The examples do not prove equivalence on all inputs. Non-null objects, no overflow, valid dates, count ≥ 0, size > 0 and lo ≤ hi are assumed.

The set is synthetic, without external review. The Owner example checks a previously found error. This sample does not allow estimating how common errors are in real projects.

## Collection traversals

Another 20 pairs in `traversals` from independent.mjs compare different ways of writing one traversal: `foreach`, `for`, `while`, a `Where` filter and LINQ chains. Ten pairs solve the same task. The others have the same skeleton but a different filter, start, step, direction, source, field or stop condition. Checks verifies the labels in the same way as for the independent set. These pairs are not included in the overall metrics, so that the numbers stay comparable with earlier versions; their result is in byKind.Traversal.

The `chains` set of 24 pairs compares a loop with a LINQ chain: `Sum`, `Count`, `Any`, `All`, `FirstOrDefault`, `Aggregate`, `Distinct`, `Select`, a `from` query. It was written before this matching was implemented. Twelve pairs are equivalent, the others differ in a bound, field, fold order, stopping point or initial value. The result is in byKind.Chain. Four chains are shorter than 30 tokens, so the corpus is extracted with a threshold of 20.

## Contribution of the thresholds

The file gates.md shows how many correct and false pairs you get if one T4 threshold is removed or shifted while the others stay as they are.

## How to read the results

- cases.csv has one row per scenario and profile. results-*.json contains the original label, direct links, exact subgroups and verdict. The key of an example is seed, kind, ids. For example, Seed00 and AJ mean the classes Seed00A and Seed00J in Cases.cs.
- In metrics.json the pairs field covers 982 pairs, byKind.Independent the 32 additional pairs. The original field contains micro-metrics over the original 950 pairs. These are 800 single pairs and 150 pairs from 50 triples. Of them 600 are positive and 350 negative. Any direct logical link T1–T4 is counted. T2p is considered a useful parameterizable copy. For negative examples a matching skeleton with changed meaning is considered noise, even when the structural similarity is real.
- byKind measures finding of the expected pair by any algorithm. t4Added shows how many of the 150 alternative implementations the T4 stage linked, by vectors or by identical traversal. t4False counts negative T4 links over the whole set. exactGroups requires exactly one link AB in a triple.
- extraction, on the original corpus only, compares the pairs in ExactSubgroups with a given policy of extracting all exact and renamed copies, including short ones. The labelling has no size threshold. The metric assesses conformance to this policy, not expert usefulness. For ci, blocking of a new exact pair and of growth of an exact group is expected regardless of size. The other transitions must pass.
- Precision = TP/(TP+FP), recall = TP/(TP+FN), F1 = 2TP/(2TP+FP+FN). Values are in percent, null means a zero denominator.

Assessment on real repositories needs an independent sample. Scaling, accidental matches between unrelated scenarios and ranking of the overall report are not checked here.
