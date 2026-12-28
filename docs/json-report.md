# JSON report

English | [Русский](ru/json-report.md)

`duplens .` writes `.duplens/report/duplens-report.json`. `--out` changes the folder, and `duplens ci` writes the report with `--format text,sarif,json`. The field `schemaVersion` changes only when the format becomes incompatible, now it is `2`. New fields may appear without a new version.

```json
{
  "tool": "DupLens", "schemaVersion": 2, "toolVersion": "0.12.0", "generatedAtUtc": "…", "language": "en",
  "result": {
    "unitsAnalyzed": 7, "loaderUsed": "msbuild", "semanticStatus": "Disabled",
    "units": [
      { "info": { "filePath": "…/Orders.cs", "projectName": "SampleCorp.Core", "symbolKey": "M:…", "startLine": 12, "tokenCount": 61 },
        "shapeHash": "…", "contentSig": "…", "callsHash": "…" }
    ],
    "families": [
      { "kind": "RenamedT2", "review": "Extract", "priority": 9.4, "familyFingerprint": "…",
        "members": [0, 1, 2], "exactSubgroups": [{ "members": [0, 1], "blocks": false }],
        "edges": [{ "a": 0, "b": 1, "kind": "RenamedT2" }] }
    ]
  }
}
```

- **`language`**: language of the texts, which are `hint`, `reason`, `keep`, `refactorLocation` and warnings. Names of fields and codes such as `kind`, `review`, `action` do not depend on it, so rely on them.
- **`units`**: one list of the methods that are in families, copies with extra code and shared fragments. A method is described once, even if several families have it.
- **References.** `members`, `satellites`, `addedMembers`, `evidencePair`, `exactSubgroups[].members`, `copySets[].members` and the ends of links `edges[].a`, `edges[].b` are numbers in `units`, from zero.
- **`informational`**: findings that need no refactoring in numbers: category, reason, how many groups and methods. The groups themselves are in `families`.
- **`nearCopies`**: groups of [near copies](quality.md#near-copies): methods `members`, number of pairs `pairs`, `isTest`. The pairs are in `families` with `kind: "BehaviorDivergent"` and `review: "Inspect"`. They are not in `informational`.
- **`extendedCopies`**: [copies with extra code](quality.md#copies-with-extra-code): methods `members` and pairs `pairs[]`, where `shorter` is almost entirely contained in `longer`, and `commonTokens` is the number of common tokens. Methods are numbers in `units`.
- **`sharedFragments`**: [shared fragments](quality.md#shared-fragments-of-different-methods) of different methods. `listed[]` has places `places[]`: the method `member` (a number in `units`) and the lines `startLine`, `endLine`. `tokens`, `statements` and `outputs` belong to the longest common part of two methods. `others` is how many more places are not listed, because the fragment is short, returns several values or has no branch.
- **`semanticScopes`**: what T4 covered: number of methods and candidates, the reason of a skip in `skipped`.
- **`copySets`**: sets of copies inside a family of similar methods, the largest first. With `literalsDiffer: true` the copies differ in literals too, otherwise only in names. The field is absent if the whole family is one set or has no copies.
- **`cost`**: price of uniting, apart from similarity: size of the common code `sharedTokens`, number of side effects `effects`, called operations of the project `dependencies`, boundary `scope` (`SameType`, `SameProject`, `CommonDependency`, `LinkedSource`, `NewDependency`).
- **`topic`**: fingerprint of the first finding of the topic. Equal values mean that methods of the same pair of types are copied. Single findings do not have the field.
- **`advice`**: what to do, `action` (`ExtractMethod`, `ExtractFragment`, `Parameterize`, `ShareTestSetup`, `ShareType`, `CallProductionCode`, `KeepSeparate`), why, `reason`, and which differences to keep, `keep`. `fragment` has the lines of the common fragment for the pair `evidencePair` or the first two members: `lines`, `statements`, number of returned variables `outputs`, `wholeBody`.
- **Scores** in `evidence` are rounded to four digits.
- Fields without a value are not written.

## Details of every method

`--json-details` (`"jsonDetails": true` in [the settings](configuration.md)) adds an object `details` to every method: tokens, fingerprints of subtrees and winnowing, the API set, outgoing references, behavior and the canonical text. They help to study DupLens itself and make the report tens of times larger.

## Comparing with an earlier report

`--baseline` takes both a file of `duplens ci baseline` and a full report. Reports with `schemaVersion: 2` suit, and so do reports up to 0.8, where methods are inside families. A report of a newer format is rejected with code `3`.

## Moving your own scripts from 0.8

| 0.8 | 0.9 |
|---|---|
| `families[].members[].info` | `units[families[].members[]].info` |
| `edges[].a`, a string `Project · Symbol` | a number in `units` |
| `evidencePair: { a, b }` | `evidencePair: [a, b]` |
| `members[].tokens`, `subtreeBag`, `fps` and other features | `units[].details` with `--json-details` |
| `coreMembers` | `members` without `satellites` |
