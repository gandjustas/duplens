# Comparison of releases on real pairs

The scripts compare two DupLens runs on one labelled set of pairs and maintain the composition of the control set. The set itself contains information about private code, so it is not in the repository: its path is passed as an argument.

```powershell
node tests/Releases/compare.mjs labels.json before.json after.json --pairs pairs.json --out report.md
```

For each profile the report shows findings, precision, recall and `Extract` advice separately by grade, set, main code and tests. Below that all pairs whose decision changed are listed, regressions first. With `--fail-on-worse` the exit code is 1 if there is at least one regression.

Only pairs present in both runs are compared. If the hash of a method in a run does not match the labelling, the comparison stops: numbers from different versions of the data cannot be compared. The report states the version of the labelling. It changes when the composition of pairs, a grade or a set changes, but not when the text of a justification does.

## Data format

- `labels.json`: an array of pairs `{id, repo, grade, split, reason, members: [{file, line, project, symbol, rawHash, name}, …]}`. Grade 2 means a shared implementation, 1 a partial merge, 0 leave separate. `split` is `development` or `control`.
- Run results: `{modelId, normalizer, rows: [{profile, id, members, detected, bestKind, review}]}`.
- `pairs.json`, optional: method features by pair number. It is used to identify tests and related pairs more precisely.

## A control pair has become an example

A pair that was used to fix the algorithm no longer controls anything. The command moves it to the development set together with all pairs that share a file, a method or text with it:

```powershell
node tests/Releases/promote.mjs labels.json R123 --reason "the order of conditions was fixed using it" --pairs pairs.json --write
```

Without `--write` the command only shows what would be moved. With it, the history in `labels-history.jsonl` is appended: date, version before and after, pairs, reason. After that the control set must be replenished by hand with unused examples.

Tests: `node --test tests/Releases/corpus.test.mjs`.
