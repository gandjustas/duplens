# Changelog

## 0.12.0

The first public release. It includes the changes of 0.11.2, which was not published.

### Upgrading

- `duplens <path>` replaces `duplens scan <path>`. The old form still works.
- An ordinary run is a report now: it returns 0 whatever it finds. To fail on findings use `duplens ci`, or give `--fail-on`.
- Tests are not checked unless `--tests separate` or `--tests include` is given.
- By default the report is printed and written as HTML and JSON to `.duplens/report` next to the solution. The folder ignores itself in git.
- An unknown key in `duplens.json` is an error. Relative paths in the file start from its folder.
- A wrong command line returns 3, it was 1.
- Reports and messages are in English, or in Russian where the system language is Russian. Texts of the JSON report, such as `hint` and `refactorLocation`, follow the language. Codes and names of fields are the same as before.
- Output is always UTF-8.
- Clones and their order are unchanged, and baselines of 0.9.0 and later stay valid. The first scan rebuilds the index. Saved vectors stay.

### Commands

- `duplens` shows help, `duplens .` checks the only solution or project of the folder. Solution filters (`.slnf`) are supported.
- `duplens config` creates `duplens.json` with comments and a schema for editors. If the file exists, it is checked, and the settings in effect are shown with their sources.
- `duplens ci` fails on new exact copies in production code. In GitHub Actions they are shown in the pull request and in the summary of the run.
- `duplens ci baseline` records known copies in a small file for the repository, without line numbers and dates.
- `duplens ci install-hook` runs the check before every commit.

### Settings

- Every setting can be given by a `DUPLENS_*` variable. The order is: defaults, `duplens.json`, variables, options.
- `--lang en|ru` chooses the language.
- The section `ci` of `duplens.json` holds the settings of `duplens ci`.
- All mistakes in the settings are reported at once, each with its source.

### Reports

- SARIF: only the copies that fail the build have the level `error`.
- JSON: the field `language`.

### Documentation

- The documentation is in English. README, settings, CI and the JSON report are available in Russian too.

## 0.11.2

### Upgrading

- Clones and their order are unchanged, and baselines of 0.9.0 and later stay valid. The index of 0.11 is used as it is.

### Reports

- Shared fragments: a run of null checks of arguments is no longer listed as a common step of different classes, it is only counted. Checks with any other condition are listed as before.

### Installing

- The tool also runs where only a newer .NET than 10 is installed.
- The package contains the licences of the libraries it is built with.

## 0.11.1

### Upgrading

- Upgrade from 0.11.0 if one step is repeated in more than 60 methods of a solution: the section of shared fragments could miss some of them.
- Clones and their order are unchanged, and baselines of 0.9.0, 0.10 and 0.11.0 stay valid. The index of 0.11.0 is used as it is.

### Fixes

- Shared fragments: in a group of more than 60 methods with the same step only neighbours were compared, so repeats inside a class could be lost. Each method is now compared with the next 60, and methods of a class stay together. Some findings of such a group are now joined into one.
- Shared fragments: when two fragments of a pair were equal in everything, the result depended on the order of the methods. A repeated scan of the same code was not affected, but a rename could change the findings.

## 0.11.0

### Upgrading

- Clones and their order are unchanged, and baselines of 0.9.0 and 0.10 stay valid. New findings are only in sections that never fail CI.
- The first scan rebuilds the index. Saved vectors stay.

### Reports

- Copies with extra code: a method of 100 or more tokens that is almost entirely contained in a longer one, which got a check, a wrapper or one more step, has its own section (JSON: extendedCopies). It never fails CI.
- Shared fragments: a repeated step is now listed for different classes and projects too, if it has 75 or more tokens and a branch, a loop or an exception handler. The projects are named.
- Whether a shared fragment is listed no longer depends on which method comes first. When two methods share several fragments of one length, the advice may now point to another of them.

### Fixes

- A referenced library or a source generator that lies in an obj folder is watched by the cache. Before, a scan after it was deleted or replaced returned the saved result.

## 0.10.1

### Upgrading

- Upgrade from 0.10.0 if you scan with the cache, which is on by default: a deleted package or a replaced library did not reset a saved result.
- Detection is unchanged and baselines of 0.9.0 and 0.10.0 stay valid. The first scan rebuilds the index. Saved vectors stay.

### Cache

- Restore results, packages, referenced assemblies, source generators and generated sources are checked before a saved result is used. Files outside packages and the SDK are compared by content, so a library replaced at the same path is noticed.
- A solution that loads with problems is no longer opened on every scan: the result is reused together with its messages until something that may repair it changes, such as a restore, a build or an installed SDK. After a failure of MSBuild two scans of the same state must agree first.
- Environment variables whose names start with MSBuild, Exists conditions without quotes and files read by System.IO.File functions are noticed too.
- --verbose shows why a result was not saved.

## 0.10.0

### Upgrading

- Upgrade from 0.9.0 if you scan with the cache, which is on by default: it could return an outdated or incomplete result.
- Baselines of 0.9.0 stay valid. From 0.8 and earlier take a new one.
- "**/" in exclude patterns matches whole folders only: "**/Api.cs" no longer hides OldApi.cs.
- The first scan rebuilds the index. Saved vectors stay.

### Cache

- A project is analyzed again when the visible API of any dependency changes, direct or indirect, including return types, base types and constants.
- Changes of linked sources (Compile Include="../Shared/*.cs"), imported .props and .targets files, projects outside the solution folder and environment variables used by the projects are noticed. When only MSBuild can tell what a project reads, the solution is opened, and --verbose shows why.
- Lost or damaged records are found by a checksum and written again instead of hiding methods. Damaged vectors are computed again.
- Solutions in one folder no longer get each other's result, and parallel scans may share an index.

### Reports

- Shared fragments: one step of 50 or more tokens repeated in otherwise different methods of a class has its own section (JSON: sharedFragments). It never fails CI.
- New advice: call the production method instead of its copy in a test (CallProductionCode), and share a type copied as a whole (ShareType).
- Methods are listed in one order with and without the cache.

### Fixes

- The behavior check gives the same verdict whichever method comes first.
- Advice where to move shared code follows the project references MSBuild really uses.
- T4 tells an exhausted time budget, an unavailable server and a missing model apart, and a broken vector cache no longer fails the scan.
- A Git process that hangs no longer hangs the scan.

## 0.9.0

### Upgrading

- Take a new baseline. Baselines of 0.8 and earlier still load, but 0.9.0 finds more clones, and old duplicates would count as new.
- Versions before 0.9.0 cannot read a JSON report of 0.9.0 (schema 2). Detection features of methods are written only with --json-details.

### Finding clones

- T3 compares every pair that can pass its gates instead of stopping at 200,000 candidates, which hid clones in solutions of 3,000 methods and more.
- Type arguments of calls no longer lower the similarity: registrations such as AddScoped<IOrders, Orders>() are found as copies with types to parameterize.
- T4 finds the same walk over a collection written as foreach, for, while or a LINQ chain (Sum, Count, Any, All, First, Aggregate, Select, Distinct).
- Expression-bodied void members compare equal to block bodies.
- T4 has no 2,000 method limit. --semantic-minutes limits its time (10 by default), and the next run continues with the saved vectors.
- T4 requests vectors only for methods that have a possible partner (8–27% of methods on real solutions) and compares 20,000 methods in under 2 s instead of 107 s.

### Reports

- Every finding carries the cost of uniting the copies and advice: extract a method or a fragment, parameterize, share test code or keep separate, with the differences to keep.
- Reports list the sets of copies inside a family (JSON: copySets). Chains of similar methods are split where most pairs are not clones.
- Near copies: pairs with different behavior that share 90% of the code and differ in names or calls (JSON: nearCopies). They never fail CI.
- Findings about the same copied types form one topic.
- Informational findings are folded by reason. --informational full lists them, SARIF counts them in notifications.
- Every report shows T4 coverage and skip reasons.
- The JSON report has one directory of methods referenced by index and is 40 times smaller on the DupLens repository.

### Fixes

- --strict-load no longer fails on warnings about vulnerable packages, NuGet source mapping and Razor support.
- Multi-target projects are analyzed for modern .NET rather than .NET Framework.
- Behavior-divergent pairs of different projects are no longer merged.
- The package no longer contains native libraries for phones and the browser.

## 0.8.0

cache no longer returns stale results after changing --exclude, build symbols or package versions; --strict-load detects skipped projects and unresolved references; --fail-on new ignores renames and shrinking families; reaching a T3 search limit is reported; JSON is streamed and replaces the previous report only when complete ("milestone" removed); fanInCap applies to T1–T3; the Buildalyzer loader no longer deletes build output and binds project references; "cache stats|clear" accept a solution path; detection.t4TopK (never used) removed.

## 0.7.6

indexer precision (review-769eef7) — property indexer arguments are part of the signature (List data[i] ≠ data[j], dictionaries/user indexers); an array access counts as iteration-element binding (role E) only when its index is tied to the loop induction variable, so data[j] with a foreign index inside a loop diverges. 932-corpus unchanged (precision 100% / FP 0 / recall identical); foreach/for/while/LINQ equivalence preserved. Normalizer m3.6.

## 0.7.5

value source identity (call receiver / property owner / indexer array).

## 0.7.4

indexed value roles + operation types + symbol identity (8 independent FPs).

## 0.7.3

iterated-collection guard link + undirected edges.

## 0.7.2

neutral early-exit + BehaviorDivergent dedup.

## 0.7.1

operand roles/order, loop domain, empty catch, guard constants.

## 0.7.0

behavior layer (IOperation) + T4 diagnostics.

## 0.6.x

pair graph + core/satellites + per-pair display.

## 0.5.x

CI gate fixes + config profiles (M4).
