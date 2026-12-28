# Assessment of the recommendation order

The bench builds the full list of T1–T3 findings from the solution index, with the call graph and project boundaries, and checks which places the labelled pairs ended up in. This shows what the assessment of isolated pairs does not: the effect of the number of calling methods and of neighboring findings.

```powershell
dotnet run --project tests/Ranking -c Release -- labels.json D:/indexes --split development --repos D:/work
```

- `labels.json` is an array of pairs: `repo`, `grade` (2 — extract the shared code, 1 — check, 0 — leave separate), `split`, `members` with the fields `project` and `symbol`.
- `D:/indexes/<repo>/index.db` are the indexes from `duplens --index`. The bench works on copies.
- `--repos` is the directory with the repositories. The number of commits per file over a year is read from it. Without this option the `churn` variants are computed without history.
- `--split` is `development`, `control` or `all`. The order should be tuned on `development`, and `control` should be opened once, for the finished solution.
- `--top <repo>` prints the first 50 findings of a solution.

One place in the list is taken by a topic — the findings about one pair of copied types. Its grade equals the best grade inside it. The `separate` variant gives each finding its own place.

`nDCG`, `P@10` and `P@50` are computed over the labelled findings in list order, unlabelled ones are skipped. `2@10` and `2@50` are the share of strong candidates. The last two columns show how many strong candidates got into the first 10 and 50 places of the full list.

The results are in [docs/quality.md](../../docs/quality.md#order-of-recommendations).
