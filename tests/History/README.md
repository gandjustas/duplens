# Examples from refactoring history

A set of pairs from the open repositories [OrchardCore](https://github.com/OrchardCMS/OrchardCore), [Jellyfin](https://github.com/jellyfin/jellyfin), [MassTransit](https://github.com/MassTransit/MassTransit), [Bitwarden](https://github.com/bitwarden/server), [NuGet.Client](https://github.com/NuGet/NuGet.Client), [Duplicati](https://github.com/duplicati/duplicati), [BTCPay Server](https://github.com/btcpayserver/btcpayserver), [Radarr](https://github.com/Radarr/Radarr), [nopCommerce](https://github.com/nopSolutions/nopCommerce), [Akka.NET](https://github.com/akkadotnet/akka.net) and [Umbraco](https://github.com/umbraco/Umbraco-CMS). DupLens took no part in the selection, so the set also shows what it misses. Only commits, paths, method names and method hashes are stored, there is no source code here.

| Part | Pairs | Source |
|---|---:|---|
| `H001`–`H058` | 58 | OrchardCore: 35 commits in which the authors themselves brought copies together in one place. 43 pairs for development, 15 for control |
| `H059`–`H132` | 74 | Jellyfin, MassTransit, Bitwarden, NuGet.Client and Duplicati: 40 commits of the same kind. 42 pairs for development, 32 for control |
| `C001`–`C060` | 60 | OrchardCore: random similar methods of one commit, 15 from each of four similarity ranges. All for control |
| `C061`–`C120` | 60 | The same five projects: 12 random pairs each, 3 from each range. All for control |
| `H133`–`H179` | 47 | BTCPay Server, Radarr, nopCommerce, Akka.NET and Umbraco: 36 commits. All for control |
| `C121`–`C180` | 60 | The same five projects: 12 random pairs each. All for control |

The last two rows are the fresh control. They were added after version 0.11.0, the rules were not changed based on them.

## Running

You need .NET SDK 11 (Jellyfin, nopCommerce and Umbraco are built for .NET 11), Git, Node.js, full clones of the eleven projects and Ollama with `qwen3-embedding:0.6b`. The clones are only read, `git clone --bare` will also do. A clone is looked up by the project name from the labelling in the listed folders: `OrchardCore`, `jellyfin`, `MassTransit`, `bitwarden`, `NuGet.Client`, `duplicati`, `btcpayserver`, `Radarr`, `nopCommerce`, `akka.net`, `Umbraco-CMS`.

```powershell
dotnet run --project tests/History -c Release -- check tests/History/labels.json D:/repos
node tests/History/report.mjs
```

The first run takes about a quarter of an hour and requires access to nuget.org. The prepared trees remain in `artifacts/history`. The results are suitable for [comparing releases](../Releases/README.md): `labels.json` has the same format, `artifacts/history/results.json` is a run.

`report.mjs` lists misses only in the development set. Do not go through the control pairs one by one and do not tune thresholds on them.

## How the pairs were selected

- **Commits.** `mine <clone> <output>` compares methods before and after each commit. A candidate is two similar methods (Jaccard coefficient over token triples of at least 0.35) that in one commit disappeared or shrank and either started calling the same method or handed their shared code to a single new one. In OrchardCore 111 of 4,693 commits qualified, their code was read in full, 35 were kept. In the next five projects 1,444 of 44,289 commits qualified, 24 random ones per project starting from 2018 were read, 40 of 120 were kept. In the last five, 1,569 of 50,549 qualified, 120 were read in the same way and 36 were kept. The reasons for rejection are the same: renames, moves to `async`, replacements of argument checks and commits where the shared code was written anew were discarded. No more than three pairs were taken from one commit.
- **Random pairs.** `sample <clone> <commit> <labelling> <pairs per range> <output>` picks them among the similar pairs of the latest commit: in OrchardCore there are 15,452 of them, in the other projects from 1,400 to 152,097. One file is part of only one pair, a combination of names does not repeat.
- **Sets.** A commit belongs entirely either to development or to control. The distribution was made before the first measurement. The last five projects were given entirely to control.

## Grades

- 2 — a shared implementation. For pairs from history: the method was replaced entirely, or only a call to the shared one remained of it.
- 1 — a shared fragment. For pairs from history: a part was moved out, the rest stayed.
- 0 — leave separate. There are no such pairs in history, so only the random part shows the share of unwanted findings.

The pairs from history are confirmed by the authors' actions. The random ones were graded by an assistant from the source code before DupLens was run, the code owners did not check them. The fresh control was read by separate agents: they saw only the code and history of the projects, and the person who compiled the set saw only the totals.

## How old code is read

Old versions of the solutions do not build. All sources of a commit go into one project with the packages of the latest commit of the same repository, only the files of the pairs are analyzed, and the projects and the references between them are taken from the `.csproj` files of the same commit. For commits with `project.json` the references are not read. Each pair is checked separately from the others, as in the [assessment of usefulness](../../docs/quality.md#usefulness-of-refactoring).

The check was verified against an ordinary scan of the whole solution at commit `709b24778f`: the answers matched for 59 of 60 random pairs. The remaining pair passes the thresholds, but in the report its methods ended up in different groups after chains were split. No such verification was done for the other projects.

The code inside methods was parsed without errors for 337 of 359 pairs. The other 22 lack types that are not on nuget.org or are absent from new versions of the packages, or names coincide between different projects. Most such pairs, 7, are in NuGet.Client: its tests depend on private Visual Studio packages. Fixing the references for another 20 pairs did not change a single answer of Strict or Default.

DupLens does not analyze database migrations or generated code. So 4 random pairs, all with grade 0, are always counted as not found.

## Places for report sections

The file `places.json` contains 629 places on which the report sections [“Shared fragments”](../../docs/quality.md#shared-fragments-of-different-methods) and [“Copies with extra code”](../../docs/quality.md#copies-with-extra-code) were tuned and checked. All of them are from the same eleven projects. Graded places from private solutions are not included, so the numbers are smaller than in `docs/quality.md`.

| Part | Places | Clearly useful | Debatable | Unwanted |
|---|---:|---:|---:|---:|
| `F001`–`F084` | 84 | 41 | 30 | 13 |
| `F085`–`F136` | 52 | 27 | 9 | 16 |
| `F137`–`F201` | 65 | 34 | 17 | 14 |
| `F202`–`F243` | 42 | 18 | 18 | 6 |
| `E001`–`E091` | 91 | 36 | 29 | 26 |
| `E092`–`E162` | 71 | 32 | 22 | 17 |
| `E163`–`E213` | 51 | 20 | 23 | 8 |
| `T001`–`T109` | 109 | 36 | 46 | 27 |
| `T110`–`T173` | 64 | 30 | 23 | 11 |

`F` is a shared fragment, `E` an almost complete copy, `T` a shared fragment in tests. The first row of each kind is marked as development: the conditions were chosen on it. The others are marked as control: the finished rule was only checked on them. The third row is the fresh control from five new projects: random places from the report sections (45 and 31) and 20 similar ones for each that did not meet the conditions.

`F202`–`F243` are fragments from different classes that version 0.11.1 showed. The condition about `null` checks was chosen on them, so they belong to the development set. The section does not show `T` places: a [measurement](../../docs/quality.md#repeats-in-tests) was deciding whether it needs tests. `T001`–`T109` take fragments of various kinds from the first six projects, `T110`–`T173` only those that meet the condition under test, from the five new ones.

```powershell
dotnet run --project tests/History -c Release -- places tests/History/places.json D:/repos
node tests/History/places.mjs
```

Ollama is not needed here. The sections depend on all methods of the solution, so each commit is scanned in full. The first run takes about 20 minutes, a repeated one about a minute and a half: the parsed methods are stored in `artifacts/history/whole` and are read anew only after the normalizer version changes. If code parsing has changed without that, delete the `.db` files there. The result is written to `artifacts/history/places-results.json`. To compare two versions of DupLens, save the file before the change and pass both to the [release comparison](../Releases/README.md):

```powershell
node tests/Releases/compare.mjs tests/History/places.json before.json artifacts/history/places-results.json
```

Limitations:

- The places were selected by DupLens itself or its prototype. The set shows the precision of the sections and the changes between versions, but not recall.
- Among the places there are deliberately some that do not meet the rule: short, without branching, with many results. They show what relaxing the conditions would give.
- A separate agent graded them from the source code, without knowing the rule. The justifications in the `reason` field are left in its words, in English. The code owners did not check the places.
- The earlier control has already been used. Check the next change of the rules on a new one.

Shown now, in an ordinary report without `--semantic`:

| Part | Clearly useful | Debatable | Unwanted |
|---|---:|---:|---:|
| Shared fragments, development | 49 of 59 | 30 of 48 | 4 of 19 |
| Shared fragments, earlier control | 21 of 27 | 6 of 9 | 1 of 16 |
| Shared fragments, new control | 28 of 34 | 11 of 17 | 7 of 14 |
| Copies with extra code, development | 14 of 36 | 7 of 29 | 0 of 26 |
| Copies with extra code, earlier control | 18 of 32 | 7 of 22 | 3 of 17 |
| Copies with extra code, new control | 17 of 20 | 12 of 23 | 4 of 8 |

A place counts as shown if both methods are together among clones, near copies or in one of the two sections. For a fragment the lines must also overlap. A copy that did not get into its own section may be shown as a shared fragment.

## New examples

1. Find candidates with the `mine` or `sample` command and read their code.
2. Add entries to `labels.json` without the `project`, `symbol` and `rawHash` fields.
3. For a new project, specify its latest commit in `Packages.cs` and, if needed, the .NET version and extra packages.
4. Run `check … --bind`: the command will fill in these fields. Without `--bind` a hash mismatch stops the check.
