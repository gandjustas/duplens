# DupLens settings

English | [Русский](ru/configuration.md)

```bash
duplens config
```

creates `duplens.json` with the defaults next to the solution. If the file exists, the command checks it and shows every setting in effect with its source.

## Sources

From the weakest to the strongest:

1. the defaults;
2. `duplens.json` next to the solution or project, or the file given by `--config`;
3. environment variables `DUPLENS_*`;
4. options of the command.

A list, such as `exclude`, is taken whole from the strongest source that has it, lists are not joined. Relative paths in `duplens.json` start from its folder, in variables and options from the current one.

A wrong value stops the run with code 3, and the message names the setting and where it was set. An unknown key in `duplens.json` is an error too, an unknown variable only gives a warning. The file may have comments and trailing commas. Editors that understand `$schema` suggest names and values.

## Environment variables

The name is `DUPLENS_` and the key in capitals, sections are separated by two underscores. Lists use commas. An empty variable counts as absent.

| Setting | Variable |
|---|---|
| `minTokens` | `DUPLENS_MINTOKENS=40` |
| `tests` | `DUPLENS_TESTS=include` |
| `exclude` | `DUPLENS_EXCLUDE=**/Migrations/**,**/Legacy/**` |
| `ci.failOn` | `DUPLENS_CI__FAILON=new` |
| `detection.t3TokenGate` | `DUPLENS_DETECTION__T3TOKENGATE=0.75` |

## All settings

| Key | Option | Default | Meaning |
|---|---|---|---|
| `lang` | `--lang` |  | Language of the messages and reports: en \| ru. Default: the language of the system |
| `profile` | `--profile` | `default` | How similar changed copies must be: strict \| default \| lenient |
| `loader` | `--loader` | `auto` | How to load the solution: auto \| msbuild \| buildalyzer |
| `tests` | `--tests` | `exclude` | Test projects: exclude \| separate (compared among themselves) \| include (compared with everything) |
| `exclude` | `--exclude` |  | File masks to skip, besides obj, bin and generated code |
| `projects` | `--project` |  | Check only projects that match these masks (name or path) |
| `minTokens` | `--min-tokens` | `30` | Skip methods shorter than this many tokens, unless they have enough statements |
| `minStatements` | `--min-statements` | `5` | Number of statements that makes a short method worth checking |
| `semantic` | `--semantic` | `false` | Also search for code with the same meaning, with a local Ollama model |
| `ollamaUrl` | `--ollama-url` | `http://localhost:11434` | Address of Ollama |
| `model` | `--model` | `qwen3-embedding:0.6b` | Embedding model |
| `dims` | `--dims` | `256` | Length of the vectors |
| `embedScope` | `--embed-scope` | `unclustered` | Methods for the semantic search: unclustered (without copies found already) \| all |
| `semanticMinutes` | `--semantic-minutes` | `10` | Time limit of the semantic search in minutes, 0 = no limit |
| `format` | `--format` | `["text", "html", "json"]` | Reports, separated by commas: text \| console \| html \| json \| sarif |
| `jsonDetails` | `--json-details` | `false` | Add tokens and fingerprints of every method to the JSON report |
| `informational` | `--informational` | `summary` | Findings that need no refactoring: summary (only counted) \| full |
| `failOn` | `--fail-on` | `none` | What gives exit code 1: none \| actionable (new exact copies) \| new (new or grown groups of similar code) \| any |
| `baseline` | `--baseline` |  | Known copies to compare with: a file of duplens ci baseline or an earlier JSON report. duplens ci takes duplens.baseline.json next to the solution by default |
| `out` | `--out` |  | Folder for report files. Default: .duplens/report next to the solution |
| `index` | `--index` |  | Path of the index. Default: .duplens/index.db next to the solution |
| `noCache` | `--no-cache` | `false` | Neither read nor write the index, vectors of the semantic search included |
| `strictLoad` | `--strict-load` | `false` | Exit code 2 when a part of the solution was not loaded |
| `verbose` | `--verbose` | `false` | Show load diagnostics and details of errors |

`--no-tests` is short for `--tests exclude` and is stronger than `--tests`. In masks `**/` stands for whole folders: `**/Api.cs` does not match `OldApi.cs`. A method is checked if it reaches either `minTokens` or `minStatements`.

The language of help and of errors in the command line is chosen before `duplens.json` is read, so only the option, the variable and the system count there.

### `ci`

`duplens ci` uses these values instead of the common ones with the same name: `failOn`, `minTokens`, `minStatements`, `baseline`, `format`, `strictLoad`. They are described in [DupLens in CI](ci.md#settings). Here `minTokens` and `minStatements` are the least size of a copy that fails the build, they do not change what is searched.

## Profiles

A profile sets how similar changed copies must be. Exact and renamed copies do not depend on it.

| Gate | `strict` | `default` | `lenient` |
|---|---|---|---|
| `t3TokenGate` | 0.8 | 0.7 | 0.6 |
| `t3StructGate` | 0.7 | 0.6 | 0.5 |
| `subsetContainmentGate` | 0.9 | 0.8 | 0.7 |
| `subsetTokenGate` | 0.6 | 0.5 | 0.4 |
| `t4CosGate` | 0.95 | 0.93 | 0.90 |
| `t4MinStruct` | 0.3 | 0.2 | 0.15 |
| `cosCandidateGate` | 0.88 | 0.85 | 0.80 |

`strict` gives fewer findings with more certainty, `lenient` gives more candidates for a manual review.

### `detection`

Single values on top of the profile. Weights and gates are within 0–1.

| Key | Default | Meaning |
|---|---|---|
| `structWeight` | 0.55 | Weight of the structure in the similarity of T3 |
| `tokenWeight` | 0.30 | Weight of the tokens |
| `apiWeight` | 0.15 | Weight of the used API |
| `t3TokenGate`, `t3StructGate` | 0.7, 0.6 | T3: both the tokens and the structure must be at least this similar |
| `subsetContainmentGate`, `subsetTokenGate` | 0.8, 0.5 | T3, the other way: one method is contained in the other |
| `shapeOnlyApiGate` | 0.3 | With a less similar API only the shape is common, the finding is informational |
| `t4CosGate` | 0.93 | T4: similarity of the vectors. Does not apply to the same walk over a whole collection |
| `t4StructGate`, `t4ApiGate` | 0.6, 0.7 | T4: the structure or the API must be at least this similar |
| `t4MinStruct` | 0.2 | T4: the least similarity of the structure |
| `cosCandidateGate` | 0.85 | T4: similarity of the vectors that makes a pair a candidate |
| `fanInCap` | 16 | How many callers can raise the priority |

## Index

`.duplens/index.db` keeps the analyzed methods. A report with the index is the same as with `--no-cache`. A changed profile or gate does not need a new index: pairs are compared in every run.

A project is analyzed again when it changes itself or when the visible part of the API of its dependencies changes. If nothing changed, the solution is not even opened. For that DupLens compares:

- the solution, projects, imported files, `Directory.Build.*` and sources, also those linked from other folders;
- results of `dotnet restore`, packages, referenced assemblies and source generators;
- environment variables and files that the projects read. Only a common hash of the values is stored.

Files are compared by content, so an index restored in CI works. If the text of a project does not show which files it takes, DupLens opens the solution every time and analyzes only the changed projects. The reason is shown by `--verbose`.

After [an incomplete load](ci.md#incomplete-load) the result is reused until something changes that may repair the load.

Several runs may share an index, but it keeps only the result of the last one.

## Examples

A review of an old project, with more candidates and with tests:

```bash
duplens . --profile lenient --tests separate --informational full
```

One stricter gate for everybody:

```json
{
  "profile": "strict",
  "exclude": ["**/Migrations/**"],
  "detection": { "t3TokenGate": 0.85 }
}
```

More files are in [examples](../examples/).
