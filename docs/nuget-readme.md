# DupLens

Finds duplicate C# code in .NET solutions: exact and renamed copies, copies with changes, near copies and repeated steps. It compares what the code does, not only the text, and says what to extract and what to keep separate. CI fails only on new exact copies.

## Quick start

The .NET SDK 10 or newer is required. Tested on Windows and Linux; macOS should work, but is not tested.

```bash
dotnet tool install --global DupLens
duplens .
```

The recommendations are printed, and HTML and JSON reports go to `.duplens/report`.

| Command | What it does |
|---|---|
| `duplens .` | Checks the solution or project of the current folder. A path to `.sln`, `.slnx`, `.slnf` or `.csproj` works too |
| `duplens config` | Creates `duplens.json`, or checks it and shows the settings in effect |
| `duplens ci` | Fails with code 1 on new exact copies in production code |
| `duplens ci baseline` | Records the copies that exist now, so that only new ones fail |
| `duplens ci install-hook` | Runs `duplens ci` before every commit |

## What is found

- **T1, T2, T2p**: exact copies, renamed copies, copies with other literals.
- **T3**: copies with changes, confirmed by structure, tokens and used API.
- **T4**, only with `--semantic`: code with the same meaning, by local [Ollama](https://ollama.com) embeddings. Without this option DupLens makes no network requests of its own.
- Similar code that behaves differently is shown separately, with the difference.
- Every finding has advice: what to do, what it costs and which differences to keep.

Only new exact copies of 50 or more tokens in production code fail `duplens ci`. Similar code, tests and copies from the baseline do not.

## Settings

Defaults, then `duplens.json`, then `DUPLENS_*` variables, then options. Reports are in English, or in Russian where the system language is Russian (`--lang en|ru`).

Documentation: [settings](https://github.com/gandjustas/duplens/blob/main/docs/configuration.md), [CI](https://github.com/gandjustas/duplens/blob/main/docs/ci.md), [JSON report](https://github.com/gandjustas/duplens/blob/main/docs/json-report.md), [changelog](https://github.com/gandjustas/duplens/blob/main/CHANGELOG.md).

MIT licence.
