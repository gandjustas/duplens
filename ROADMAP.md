# DupLens roadmap

## P0 · Report reliability

- [x] Streaming [JSON output](src/DupLens.Reporting/JsonReportWriter.cs) to a temporary file that replaces the previous report only after successful completion (0.8.0).
- [x] Versioned [compact JSON](docs/json-report.md) with a single method directory and references to it from families and edges. Detailed features are exported with `--json-details`, old baseline reports are still read (0.9.0).
- [x] Informational matches are collapsed into a summary by reason, the details are opened with `--informational full` or a click in HTML. Every format shows the number of T4 candidates, the skipped scopes and the reasons for skipping (0.9.0).
- [x] [Measurement](docs/quality.md#memory-and-report-size) of peak memory, writing time and report size on a solution with 20 thousand methods. The sets of pairs and the CI decisions matched for both JSON variants.

## P1 · Usefulness of recommendations

- [x] The similarity score and the [cost of refactoring](src/DupLens.Core/RefactoringCost.cs) are separated (0.9.0). The size of the shared fragment, side effects, invoked operations, assembly boundaries and the price of a new dependency are taken into account.
- [x] The [advice](src/DupLens.Core/RefactoringAdvice.cs) distinguishes extracting a method, extracting a fragment, parameterization, shared test setup and keeping independent implementations. Each shows its grounds and the specific differences that must be preserved (0.9.0).
- [x] For methods with different behavior, a useful [shared fragment](src/DupLens.Core/CommonFragment.cs) is shown with its boundaries. The differing operations stay outside, the finding remains informational (0.9.0).
- [x] [Ranking was assessed](docs/quality.md#order-of-recommendations) on whole solutions with a call graph: usefulness of the first 10 and 50 recommendations, missed strong candidates and the share of overly categorical `Extract` advice.
- [x] Findings about one pair of copied classes are gathered into [topics](src/DupLens.Core/Topics.cs). [9 strong findings out of 35](docs/quality.md#order-of-recommendations) remain below 50th place instead of 14. The order of the rest hardly changed: nDCG 0.800 instead of 0.805.
- [x] The effect of how often files change in Git was checked on the same sample. It makes the order worse and is not included in the priority.

## P1 · Completeness and speed of semantic search

1. ✅ **Measurements are separated.** Candidate search is moved behind an [interface](src/DupLens.Embeddings/CandidateSearch.cs), getting the vectors, comparison, pair checking and report writing are [measured](docs/quality.md#semantic-search-time) for cold and repeated runs.
2. ✅ **Exact search on the CPU is faster** thanks to blocked comparison with SIMD: [20,645 methods in 1.7 s instead of 107 s](docs/quality.md#semantic-search-time) with fully matching reports. Reusing candidates between profiles was not needed: a repeated search costs less than two seconds.
3. ✅ **GPU acceleration is [measured](docs/quality.md#gpu-and-approximate-search).** CUDA through ILGPU gives the same pairs but saves half a second on 20,645 methods and spends a second on startup. Not included in DupLens. OpenCL was not measured: no suitable device was found.
4. ✅ **Approximate search is [assessed](docs/quality.md#gpu-and-approximate-search).** HNSW is slower than brute force and loses 6 to 13% of confirmed pairs. Not included in DupLens.
5. ✅ **The limit of 2000 candidates is removed.** Instead there is the `--semantic-minutes` time budget and a memory check. Matching of groups with the reference search, cancellation and model unavailability are covered by tests.
6. ✅ **T4 misses are [analysed](docs/quality.md#contribution-of-the-t4-thresholds)** for each threshold. Identical collection traversal is found however the loop is written, Default recall on synthetics rose from 75.97% to 98.05% without false pairs.
   - [x] Loops are [matched with LINQ chains](docs/quality.md#loops-and-linq): all 12 pairs of the new set are found, with no false ones.
   - [x] Search for different algorithms of one task is [assessed](docs/quality.md#different-algorithms). Running pure functions finds 13 of 16 independent pairs instead of 4, but applies to 1.1% of real methods and requires executing someone else's code. Not included in DupLens.
7. ✅ **Getting the vectors is [faster](docs/quality.md#getting-the-vectors).** Batch size, parallel requests and text length gave no noticeable gain. Vectors are requested only for methods that have a possible pair by structure and API: 154 s → 18 s on 3,276 methods with the same composition of groups.
8. ✅ **The T3 search is now [complete](docs/quality.md#completeness-of-the-t3-search).** The limit of 200,000 candidate pairs hid a third of the clones already at 3,276 methods and 90% at 20,645. Exact selection by fingerprints does not lose a single pair.
9. ✅ **Oversized groups.**
   - [x] Chains of similar methods are [split](docs/quality.md#chains-of-similar-methods): a group of 163 methods broke into 24, not a single method is lost.
   - [x] Reports show sets of copies inside a group and shorten long lists.

## P2 · Independent quality assessment

- [ ] Get a second assessment of debatable pairs from the code owners. Document disagreements, the conditions for safe merging and the history of label changes.
- [x] Added [examples from history](tests/History/README.md) of OrchardCore: 58 pairs that the authors merged themselves and 60 random pairs of a new control. DupLens took no part in the selection.
- [x] The rules were checked on [five other projects](docs/quality.md#examples-from-other-projects): 74 pairs from history and 60 random ones. 14 of 28 strong candidates are found, and there are no unnecessary findings among the 32 "keep separate" pairs.
- [x] The "keep separate" advice is [refined](docs/quality.md#copies-in-tests-and-copied-classes) for a copy of a production method in a test and for a class copied as a whole. Four of five wrong pieces of advice are fixed.
- [x] The [misses found through the history](docs/quality.md#what-remains-of-the-orchardcore-misses) of OrchardCore are reduced: 25 of 37 strong candidates are visible. The other 12 are short methods, on which the rules give too much noise.
  - [x] Copies with [other types in the same calls](docs/quality.md#same-calls-with-other-types) are found: it was 7 of 37.
  - [x] Pairs where only names and calls differ are shown separately as [near copies](docs/quality.md#near-copies).
  - [x] [Identical steps](docs/quality.md#shared-fragments-of-different-methods) of different methods of one class are shown in a separate section. Of 25 checked findings, 19 are clearly useful and one is unnecessary.
  - [x] [Shared fragments in different classes](docs/quality.md#fragments-in-different-classes) are shown if they are large and contain branching. Of 35 new checked places, 25 are clearly useful and 4 unnecessary.
  - [x] [Copies with an extra check or wrapper](docs/quality.md#copies-with-extra-code) are shown in a separate section. Of 26 new checked pairs, 19 are clearly useful and one is unnecessary. Short copies are still not found.
- [x] [Comparison of releases](tests/Releases/README.md) on a real corpus is automated: changes are visible by individual pairs, grade groups, production code and tests.
- [x] A used control pair [moves into the development set](tests/Releases/README.md#a-control-pair-has-become-an-example) together with the related ones, releases are compared only on the same version of the data.
- [x] The places on which the new report sections were checked are [saved](tests/History/README.md#places-for-report-sections): 629 from eleven open source projects. They show what changed between versions.
- [x] The control set is extended with [examples from five new projects](docs/quality.md#fresh-control): 107 pairs and 116 places. The rules were not changed based on them. New ones will be needed after the next change of the rules.
- [x] The shared fragments section is [rechecked](docs/quality.md#fragments-in-different-classes) on 42 new places: argument checks for `null` are no longer considered a decision and do not get into the list.
- [x] Shared fragments in tests are [measured](docs/quality.md#repeats-in-tests) on 173 places. Half are clearly useful, so they are not added to the report.
