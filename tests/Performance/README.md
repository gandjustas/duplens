# DupLens performance measurements

The bench repeats all the stages that follow method extraction, on an index left over from `duplens --index`. Loading the solution through MSBuild is not part of the measurement, so a run on 20 thousand methods takes less than a minute. The work is done on a copy of the index.

```powershell
dotnet run --project tests/Performance -c Release -- D:/work/App/.duplens/index.db --profile default --formats json,html,sarif,text
```

For each stage the output shows the time, the amount of allocated memory and the peak process size by the end of the stage.

- `--semantic` adds T4 and shows separately obtaining the vectors (`t4:vectors`), the candidate search (`t4:search`) and the pair verification (`t4:verify`). A repeated run requires an index with vectors.
- `--cold` removes the vectors from the copy of the index and measures a cold run with calls to Ollama.
- `--search` selects the implementation of candidate search: `blocked` (default) or `reference`, which compares all pairs with the reference function.
- `--threads` limits the number of threads of the blocked search.
- `--baselines a.json,b.json` compares the findings with several baseline reports and checks that the CI decisions match.
- `--out` sets the report directory, `artifacts/performance` by default.

The results are published in [docs/quality.md](../../docs/quality.md#limitations-on-large-solutions).
