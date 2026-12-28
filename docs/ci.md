# DupLens in CI

English | [Русский](ru/ci.md)

```bash
dotnet restore
duplens ci
```

`duplens ci` checks the solution of the current folder and fails on new exact copies in production code. Give a path if the folder has several solutions: `duplens ci src/App.slnx`.

## What fails the build

Exit code 1 means that production code has a pair of methods where all of this is true:

- the code is the same, or only names differ (T1, T2). The literals are equal;
- both methods call the same operations;
- both have at least 50 tokens and 3 statements;
- it is neither generated code nor a framework template;
- the pair is not in the baseline.

Nothing else fails the build by default:

- copies that are in the baseline, also after lines move, a method is renamed or one of the copies is removed;
- similar code: copies with changes or other literals (T2p, T3, T4), near copies, copies with extra code, shared fragments. They are counted in the output;
- tests, even when `tests` in the settings includes them;
- a part of the solution that was not loaded, unless `--strict-load` is given;
- baseline entries that are no longer in the code. The output advises to record it again.

If no project was analyzed at all, the result is code 3 and not a green build. If the projects have no methods to check, for example because of a too wide `exclude`, the output warns about it.

| Code | Meaning |
|---|---|
| `0` | Passed |
| `1` | There are copies to remove |
| `2` | A part of the solution was not loaded, with `--strict-load`. Stronger than code 1 |
| `3` | Wrong settings or command, a damaged baseline, an error of the analysis, or Ctrl+C |

## Baseline

A project that has used DupLens from the start needs no baseline: every exact copy fails.

In a project that already has copies:

```bash
duplens ci baseline
git add duplens.baseline.json
```

The file is next to the solution and lists the known groups: project, method and a hash of its structure. It is sorted and has no line numbers or dates, so the same code gives the same file, and a diff shows exactly what was accepted.

- **A copy is made on purpose.** Run `duplens ci baseline` again and commit the file. The reviewer sees it.
- **Known copies were removed.** Do the same, otherwise they could return unnoticed.
- **DupLens was updated or the settings were changed.** `duplens ci` warns about it. If old copies are reported as new, record the baseline again.
- **A merge conflict in the file.** Take either side and run `duplens ci baseline`.

`--baseline <file>` takes another file. It may also be a full JSON report of an earlier run, for example of the target branch. Reports of 0.9.0 and later suit; for older ones record a new baseline, because more pairs are found now.

With `--semantic` record the baseline when all the vectors are ready, otherwise T4 pairs found later count as new under the `new` policy. Keep the index between runs.

## Settings

```json
{
  "ci": {
    "failOn": "actionable",
    "minTokens": 50,
    "minStatements": 3,
    "baseline": "duplens.baseline.json",
    "format": ["text", "sarif"],
    "strictLoad": false
  }
}
```

These are the defaults. The rest of [the settings](configuration.md) is common for both kinds of runs. Variables work too, for example `DUPLENS_CI__FAILON=new`, and the options `--fail-on`, `--baseline`, `--format`, `--strict-load`.

| `failOn` | What fails |
|---|---|
| `actionable` | New exact copies, as described above |
| `new` | Any new or grown family of similar code, T1–T4. Stricter, and needs manual decisions more often |
| `any` | Any family, known ones too |
| `none` | Nothing |

Inside a family of similar methods every set of exact copies is compared separately. A new similar method does not hide a new exact pair and does not make a known pair new.

## Before a commit

```bash
duplens ci install-hook
```

The command adds a block to the pre-commit hook of git. An existing shell hook stays, and a hook in another language is not changed. A repeated run updates the block, `--remove` takes it away. If `duplens` is not installed on a machine, the hook prints a hint and lets the commit pass. A local tool from `dotnet-tools.json` works as well.

- Files of the working folder are checked, not only those staged for the commit.
- The first run is cold and may take minutes.
- `git commit --no-verify` skips the check once.
- If `core.hooksPath` points outside of the repository, nothing is changed: other repositories may use these hooks. The command prints the text to add by hand.

## GitHub Actions

[A ready workflow](../examples/github-actions/duplens.yml) installs the tool and runs `duplens ci`.

In GitHub Actions the copies that fail the build are also shown as errors in the changed files of the pull request, up to 10 of them, and as a table in the summary of the run. This works in every repository. Uploading SARIF to code scanning needs GitHub Code Security in a private repository, so in the example this step is commented out. In SARIF such copies have the level `error`.

Other notes:

- The runner needs an SDK that can build your solution. If it does not build on Linux, use `windows-latest`.
- To make runs faster, keep `.duplens` with `actions/cache` and run `dotnet restore` before the check: without packages the saved result is not used.
- `actions/upload-artifact` skips folders that start with a dot. For an artifact give another folder: `duplens ci --format text,sarif,html --out duplens-report`.

## Other systems

The command does not depend on GitHub:

```bash
dotnet tool install --global DupLens
dotnet restore
duplens ci --format text,json,html --out report
```

Publish the folder `report` as an artifact. The fields for your own processing are described in [JSON report](json-report.md).

## Incomplete load

With `--strict-load` the check returns 2 if a part of the solution was not read. The causes are in `loadIssues` of the JSON report:

- `WorkspaceFailure`: MSBuild did not open a project. Projects in F#, VB and other languages do not count, nor do warnings about vulnerable packages, package sources and Razor support;
- `ProjectSkipped`: a project was left out because of an error;
- `UnresolvedReferences`: types or assemblies are not found, usually because `dotnet restore` was not run;
- `LoaderFallback`: Buildalyzer was used instead of MSBuildWorkspace.

An incomplete result is saved too. DupLens opens the solution again as soon as something changes that may repair it: a restore, a build, an installed SDK, a missing file. If the cause is gone and the messages are not, run `duplens cache clear`.
