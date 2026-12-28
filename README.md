# DupLens

English | [Русский](README.ru.md)

DupLens finds duplicate C# code in .NET solutions. It sees not only exact copies, but also renamed and changed ones, compares what the code does, and says what to extract and what to leave alone. Run it locally as often as you like, and let CI fail only on copies nobody would defend.

[Settings](docs/configuration.md) · [CI](docs/ci.md) · [JSON report](docs/json-report.md) · [Quality](docs/quality.md) · [Roadmap](ROADMAP.md) · [Changelog](CHANGELOG.md)

## Quick start

The .NET SDK 10 or newer is required.

```bash
dotnet tool install --global DupLens
cd MyProject
duplens .
```

The recommendations are printed, and the files for a human and for programs go to `.duplens/report`: `duplens-report.html`, `duplens-report.json`, `duplens-report.txt`. The folder `.duplens` ignores itself in git.

| Command | What it does |
|---|---|
| `duplens` | Shows help |
| `duplens .` | Checks the only `.sln`, `.slnx`, `.slnf` or `.csproj` of the current folder |
| `duplens src/App.slnx` | Checks this solution, filter or project |
| `duplens config` | Creates `duplens.json`, or checks it and shows the settings in effect |
| `duplens ci` | Fails with code 1 on new exact copies in production code |
| `duplens ci baseline` | Records the copies that exist now, so that only new ones fail |
| `duplens ci install-hook` | Runs `duplens ci` before every commit |
| `duplens cache stats`, `duplens cache clear` | Shows or clears the local index |

A folder named `ci`, `config` or `cache` is given as `./ci`.

## From the first day of a project

1. `duplens config` and commit `duplens.json`. Skip this step if the defaults suit you.
2. `duplens ci install-hook` to check every commit on your machine.
3. Add `duplens ci` to the pipeline, see [the example for GitHub Actions](examples/github-actions/duplens.yml).
4. In a project that already has copies, run `duplens ci baseline` once and commit `duplens.baseline.json`.

An ordinary run is a report and always returns 0, unless something breaks. Only `duplens ci` fails, and only on [a narrow list of findings](docs/ci.md#what-fails-the-build).

## For coding agents

Put this into the instructions of the agent:

```text
After changing C# code run `duplens ci`. Code 1 means that you added an exact copy of existing code:
extract the common method and run it again. Do not run `duplens ci baseline` without asking.
For more ideas run `duplens .` and read .duplens/report/duplens-report.json: "families" with
"review": "Extract" are worth uniting, "advice" says how and what to keep.
```

The first run opens the solution and takes from seconds to minutes. The next ones read the index: only changed projects are analyzed again.

## What is found

Roslyn supplies methods, constructors, accessors, local functions, operators and conversions. A method is checked if it has 30 tokens or 5 statements. Generated code and EF migrations are skipped. Test projects are skipped by default, `--tests separate` compares them among themselves, `--tests include` with everything.

| Kind | What is the same |
|---|---|
| T1 | Source tokens, without spaces and comments |
| T2 | The structure after identifiers are renamed |
| T2p | The structure after identifiers are renamed and literals are replaced |
| T3 | A large part of the code, in spite of insertions and gaps |
| T4 | The meaning: close embeddings, confirmed by structure and API, or the same walk over a collection written as another loop or a LINQ chain. Needs `--semantic` |

For T3 and T4 DupLens compares Roslyn operations: the order of operands, where a value comes from, conversions, exit conditions, side effects. Similar code that does something else is shown separately with the difference. The comparison is heuristic and does not prove that programs are equivalent.

## How to read the report

Confirmed pairs are joined into families. A family of similar methods can contain several sets of copies; the verdict and the priority belong to the largest one. Findings about the same pair of copied classes are joined into a topic, because their common part is extracted once.

| Verdict | What to do |
|---|---|
| `Extract` | Exact or renamed copies in production code with the same calls, from 50 tokens and 3 statements. Worth uniting. Copies that call two or more operations of the project, or need a new reference between projects for less than 100 tokens, get `Inspect` instead |
| `Inspect` | Compare the differences yourself |
| `Informational` | Similar, but not a duplicate to remove: a file linked into several projects, a framework template, different behavior |

Every finding has advice with a reason and a list of differences to keep:

- **extract a common method**: the code is the same, types, literals or notation differ;
- **turn into one method with parameters**: literals or a few names differ;
- **extract the common fragment**: statements in a row are the same, the report gives their lines;
- **extract the common part of the tests**: data and expected results stay in the scenarios;
- **unite the whole type**: the methods are short, but the class is repeated word for word;
- **call the production method in tests instead of a copy**: such a test does not notice changes in the real method;
- **keep separate**: only the skeleton is common, the code is short, or a new dependency would cost more.

Three more sections never affect CI: [near copies](docs/quality.md#near-copies) share 90% of the code but differ in names and calls, [copies with extra code](docs/quality.md#copies-with-extra-code) got a check, a wrapper or one more step, and [shared fragments](docs/quality.md#shared-fragments-of-different-methods) are the same step in methods that differ as a whole.

`--informational full` lists what is only counted by default. Texts are in English or, when the system language is Russian, in Russian; `--lang en` or `--lang ru` chooses. Keys and codes in JSON and SARIF do not depend on the language.

## Settings

Defaults, then `duplens.json`, then `DUPLENS_*` variables, then options: each next source overrides the previous one. `duplens config` shows where every value came from. The full list is in [the settings](docs/configuration.md).

## Semantic search

T4 needs a running [Ollama](https://ollama.com).

```bash
ollama pull qwen3-embedding:0.6b
duplens . --semantic
```

The canonical form of the code goes to `http://localhost:11434`, another address is set by `--ollama-url`. Without `--semantic` DupLens makes no network requests of its own. Vectors are kept in the index and requested only for methods with a possible pair, which was 8–27% of the methods in five real solutions. The search has 10 minutes (`--semantic-minutes`, 0 = no limit); if that is not enough, the next run continues with the saved vectors, and T1–T3 are reported anyway.

## Building and testing

```bash
dotnet build DupLens.slnx -c Release
dotnet test --solution DupLens.slnx -c Release
```

To check every commit with DupLens built from these sources, turn on the hook of the repository: `git config core.hooksPath .githooks`.

How the quality is measured, and what DupLens does not find, is described in [Quality](docs/quality.md).

[MIT licence](LICENSE.txt)
