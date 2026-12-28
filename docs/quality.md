# DupLens quality checks

The synthetic checks were run on version 0.9.0. The refactoring usefulness table refers to version 0.7.6 (`eb04ac2`); later changes are listed separately. The model is `qwen3-embedding:0.6b`, with vectors of dimension 256. The measurements use different success criteria. The synthetic corpus checks detection of given transformations, the real one checks whether a match is useful for refactoring.

## Synthetic checks

The [corpus of 932 scenarios](../tests/Quality/README.md) contains 982 labelled pairs and 50 CI transitions.

| Profile | Precision | Recall | F1 |
|---|---:|---:|---:|
| Strict | 100% | 93.67% | 96.73% |
| Default | 100% | 98.05% | 99.02% |
| Lenient | 100% | 98.05% | 99.02% |

Most examples are built on 50 reused bases. In a separate group of 32 independently written pairs, each profile found only 4 of the 16 positive examples. The overall metric over the whole corpus hides this difference.

Before the T4 thresholds were analysed, the recall of the Default profile was 75.97%. Almost all of the gain came from 150 pairs where `foreach` was rewritten as `for`, `while` or `Where`. These are exactly the transformations that DupLens can reduce to one form, so numbers close to 100% cannot be carried over to ordinary code.

### Contribution of the T4 thresholds

The bench removes one threshold at a time and counts found and false pairs. Default profile before the changes, 550 positive pairs of the original corpus:

| Thresholds | Found | False on the original and independent sets |
|---|---:|---:|
| All | 415 | 0 |
| Without the cosine threshold | 420 | 0 |
| Without the structure minimum | 455 | 0 |
| Without the "structure or API" threshold | 415 | 0 |
| Without the ban on non-overlapping APIs | 415 | 0 |
| Without the behavior filter | 415 | 177 |
| Identical traversal instead of thresholds | 500 | 0 |

The behavior filter holds back the false pairs, while the correct ones are lost on cosine and structure. A general lowering of the thresholds gives little, so the thresholds themselves did not change. Instead, methods with the same computation in a full traversal of a collection are accepted without checking cosine and structure.

For methods without a loop such a rule does not work: on real solutions, of 36 labelled pairs with the same behavior summary that T1–T3 did not find, two deserve a shared implementation. Short summaries coincide for unrelated methods.

Separately, 20 pairs with collection traversals and LINQ were written; in half of them the traversal is similar but the answer is different. Before the changes two of the ten correct ones were found, after them seven, with no false ones. The normalization gaps were fixed against this same set, so it shows what exactly has been repaired but does not replace a control. The three remaining pairs compared a loop with a LINQ chain; now they are found too.

On six real solutions the first version of the rule gave five new groups, all in the largest one, and each turned out to be a real copy. The summary was not updated for all methods: in the largest solution it was updated for 15 723 of 20 645, the remaining projects did not load completely. Of the T1–T3 findings one pair changed: the summary now reveals the contents of `[.. expression]`, and two methods with different spreads are assigned to different behavior. On the 400 development pairs the precision and recall of Default are the same as before, 62.45% and 76.71%.

### Loops and LINQ

A loop and a LINQ chain are reduced to one notation: source, conditions on an element, result. This is how `foreach` with accumulation, `for` by index and `Where(…).Sum(…)` come to match. Supported are `Sum`, `Count`, `Any`, `All`, `Contains`, `First`, `FirstOrDefault`, `Aggregate`, `Select`, `Where`, `Distinct`, `ToHashSet`, `ToList` and the `from` syntax. If a method has an operation that the notation does not convey exactly, the method does not take part in the comparison. Values of numeric and string literals are not distinguished, as in the other T4 rules.

Before the implementation, 24 "loop and LINQ" pairs were written, and the labels were checked by running both versions. All 12 equivalent pairs are found, and among the 12 similar ones with a different answer there are no false ones. Without this rule none is found. From the independent set, a pair with `HashSet` and `Distinct` is found in addition.

| Solution | Methods with a traversal | New groups | Real copies |
|---|---:|---:|---:|
| 15 723 methods | 2 013 | 6 | 6 |
| 3 276 methods | 242 | 1 | 1 |
| 4 477, 856 and 689 methods | 365 | 0 | — |

All seven groups were reviewed by hand. The notation is stricter than the previous one: it distinguishes the properties a loop writes to, and enum values. So two of the five groups found by the first version are no longer accepted: the copies differ in the property written or in the kind of report.

### Different algorithms

In the independent set 12 pairs of 16 are not found. These are different algorithms for one task: searching for a colon with `IndexOf` or `Split`, comparing characters from both ends or `Array.Reverse`. They cannot be expressed in one notation, and lowering the T4 thresholds does not add a single pair.

Another way was tried: pure functions that use only safe `System` APIs are executed on 60 identical sets of inputs, and the answers are compared.

| | Found by T1–T4 | Together with execution |
|---|---:|---:|
| Correct pairs of the independent set | 4 of 16 | 13 of 16 |
| False pairs of the independent set | 0 of 16 | 2 of 16 |

On five real solutions this way it was possible to execute 276 methods of 24 920, that is, 1.1%. The rest access their own code, a database or external libraries. Among the executed ones there were three real copies that T1–T4 had missed, for example `Math.Min(1, x)` and `x > 1 ? 1 : x`.

Execution is not included in DupLens. It adds a handful of pairs, makes mistakes where random inputs do not show the difference, and requires running the analysed code, which DupLens does not do now.

## Usefulness of refactoring

The sample contains 500 pairs from the output for six solutions. 400 pairs were set aside for development and 100 for control. In the control sample 9 pairs deserve a shared implementation, and another 41 deserve a discussion of a separate fragment or of the conditions for merging. The other 50 are better left separate.

| Profile | Useful findings | Unnecessary reviews | Precision | Recall | F1 | P@10 |
|---|---:|---:|---:|---:|---:|---:|
| Strict | 37 | 21 | 63.79% | 74% | 68.52% | 90% |
| Default | 39 | 28 | 58.21% | 78% | 66.67% | 90% |
| Lenient | 40 | 34 | 54.05% | 80% | 64.52% | 90% |

All profiles found the nine strong candidates in the control. Two of them got an Extract recommendation. On all 500 pairs, of 49 Extract recommendations a shared implementation is justified for 19 pairs, another 29 need clarification, and one is better left separate.

In 0.9.0 the cost of merging is separated from similarity. On the 400 development pairs the precision of `Extract` grew from 39.5% to 56% (14 of 25 instead of 17 of 43), and recall dropped from 41.5% to 34.1%. Three strong candidates with two or more project operations now get `Inspect`. The set of findings and the CI decisions did not change.

Among the found development pairs, the advice "leave separate" was given to 46 pairs of those that are better not merged, 17 debatable ones and 3 strong candidates. Among T3 near copies the ratio is 34, 12 and 0. In the solution with 20 645 methods, 271 shared fragments of 50 tokens or more were found among 2 586 pairs with different behavior. All fragments were checked against the source code: the text inside the boundaries matches up to variable names, literals and writing the body with `=>`.

The assessments are based on reviewing isolated pairs without independent verification by the code owners. The sample does not cover matches missed by all profiles. It cannot be used to determine the recall of the search over a whole repository.

### Order of recommendations

The [bench](../tests/Ranking/README.md) builds the full lists of T1–T3 findings for the same six solutions, with the call graph and project boundaries, and checks the positions of the labelled pairs. One position is taken by a [topic](../src/DupLens.Core/Topics.cs): all findings about the same pair of copied types. The first ten positions of each solution hold 75 findings, of which 43 are labelled; the first fifty hold 310 and 108. Unlabelled ones are skipped in the calculation. Numbers for the 400 development pairs:

| Order | nDCG | P@10 | P@50 | Strong in the top 10 | Strong in the top 50 |
|---|---:|---:|---:|---:|---:|
| Current: topics by priority | 0.800 | 62% | 52% | 19 | 26 |
| Each finding in its own position | 0.805 | 64% | 53% | 12 | 21 |
| Topics, "leave separate" lower | 0.812 | 62% | 53% | 19 | 26 |
| Topics without the number of calling methods | 0.772 | 60% | 52% | 19 | 25 |
| Topics by size of shared code | 0.718 | 64% | 52% | 16 | 25 |
| Topics with change frequency in Git over a year | 0.759 | 60% | 52% | 11 | 26 |
| Topics by change frequency only | 0.779 | 59% | 51% | 7 | 25 |

Of the 41 strong pairs, three are not found at stages T1–T3. The rest went into 35 findings. Without topics 14 of them stood below position 50: in the largest solution 83 `Extract` recommendations occupied all the top positions, several of them from one pair of classes. With topics 9 remain below position 50, all in the same solution. In the control sample 8 strong findings of 9 get into the top 50 positions instead of 7, and nDCG grew from 0.906 to 0.920. Of 28 assessed `Extract` pieces of advice on all 500 pairs, 15 are justified, another 11 need checking, and two copies are better left alone. 46% of the pieces of advice are too categorical.

The change frequency of files does not improve the order, so it was not added to the priority and DupLens does not need the repository history. Demoting "leave separate" gives a gain within the margin of error, and in the control sample pushes one strong candidate out of the top ten. The order was left as it was.

### Examples from the OrchardCore history

The previous 500 pairs were taken from DupLens reports, so its misses are not visible in them. A [new set](../tests/History/README.md) was collected without it: 58 pairs from 35 commits in which the OrchardCore authors themselves brought copies into one place, and 60 random similar pairs assessed before the run. The first measurement of the Default profile, before changes based on this data:

| Pairs | Total | Found as a clone | Shown among informational ones | Not found |
|---|---:|---:|---:|---:|
| History: shared implementation | 31 | 5 | 10 | 16 |
| History: shared fragment | 27 | 1 | 13 | 13 |
| Random: shared implementation | 6 | 2 | 3 | 1 |
| Random: shared fragment | 18 | 3 | 5 | 10 |
| Random: leave separate | 36 | 3 | 7 | 26 |

Of 37 strong candidates DupLens considers 7 to be clones, and another 13 are visible only in the summary of findings with different behavior. Lenient finds 13, with the same number of unnecessary findings in the random part, 3. In the previous control sample all nine strong candidates were found, but they had been chosen among pairs already found.

Among the 25 strong development pairs, 20 are missed:

- **One operation differs, 4 pairs.** The authors extracted the identical part and left the difference outside: reading a configuration section went into `GetSection`, while the `DisplayAsync` and `EditAsync` calls stayed in place. DupLens classes such pairs as informational.
- **Other types in identical calls, 7 pairs.** Service registration like `AddScoped<A, B>()`: token similarity is 0.70–0.80, and structure similarity 0.03–0.30 with a threshold of 0.6. A difference inside a call changes the fingerprints of all enclosing subtrees. [Fixed](#same-calls-with-other-types).
- **Similarity below the thresholds and other operations, 9 pairs.** For example, one of the copies has an added `Trim()` or a check at the start of the method.

Pairs from one commit resemble each other, so it is more accurate to count commits: of 17 with a shared implementation, clones are found in 5, and another 6 are visible among the informational ones. The selection relies on text similarity, so copies that are not similar at all did not get into the set.

### Examples from other projects

All the rules above were tuned on OrchardCore and the previous 500 pairs. To check them on other code, 74 pairs from 40 commits of Jellyfin, MassTransit, Bitwarden, NuGet.Client and Duplicati were collected the same way, plus another 60 random pairs. All assessments and the split into samples were done before the run, and the rules were not changed based on the new data. Default profile of version 0.9.0:

| Pairs | Total | Found as a clone | Shown among informational ones | Not found |
|---|---:|---:|---:|---:|
| History: shared implementation | 25 | 13 | 5 | 7 |
| History: shared fragment | 49 | 3 | 13 | 33 |
| Random: shared implementation | 3 | 1 | 2 | 0 |
| Random: shared fragment | 25 | 7 | 8 | 10 |
| Random: leave separate | 32 | 0 | 3 | 29 |

- **The rules are not fitted to one project.** 14 of 28 strong candidates are found, against 14 of 37 in OrchardCore. In the control part of the history 4 of 7 are found, in the development part 9 of 18.
- **There are almost no unnecessary findings.** Of 32 random pairs that are better not merged, not one is called a clone; in OrchardCore it was 3 of 36. Lenient added one unnecessary pair and not a single strong one.
- **Shared fragments are still missed.** In the history 3 pairs of 49 are found. Usually the authors extracted a small part of two different methods, while DupLens compared whole methods. Some of these places are now [shown separately](#shared-fragments-of-different-methods).

The strong pairs are taken from 17 commits: clones are found in 8, and in another 5 the copies are visible only among the informational ones.

Among the 18 strong development pairs, 9 are missed. In three one operation differs, and they are shown among the informational ones. In another three, from one Bitwarden commit, the argument check and the exception are identical, and the condition between them differs. In the remaining three one copy has other parameters, a different check of the result or new steps.

For five of the nine found pairs DupLens advised leaving the copies separate, although the authors merged them. The advice is [fixed](#copies-in-tests-and-copied-classes) for four of them:

- **A copy of a production method in a test, 2 pairs.** DupLens considered it an independent check. But if the code matches word for word, the test checks its own copy and will not notice an error in the production method.
- **A class copied into another project, 3 pairs.** Each method is short, so the shared code was considered too small. The authors moved the whole set of classes into a shared assembly.

The numbers are small: table rows for a single project contain from 3 to 15 pairs. The new random pairs are mostly tests, so they say less about the main code.

### Fresh control

After the release of 0.11.0, examples from five more projects were collected the same way: BTCPay Server, Radarr, nopCommerce, Akka.NET and Umbraco. These are 47 pairs from 36 history commits, 60 random pairs and 116 places for the report sections. All of them are control ones, and the rules were not changed based on them. The code was read by separate agents; the project owners did not check the pairs.

| Pairs, Default profile | Total | Clones | Near copies | Only among informational ones | Not found |
|---|---:|---:|---:|---:|---:|
| History: shared implementation | 23 | 6 | 5 | 5 | 7 |
| History: shared fragment | 24 | 2 | 5 | 1 | 16 |
| Random: shared implementation | 5 | 3 | 1 | 0 | 1 |
| Random: shared fragment | 15 | 1 | 6 | 2 | 6 |
| Random: leave separate | 40 | 4 | 2 | 5 | 29 |

- **Fewer strong candidates are found.** 9 of 28 are called clones; together with near copies 15 are visible. On the previous five projects 14 of 28 were clones.
- **There are unnecessary findings.** Of 40 pairs that are better not merged, 4 are called clones. Last time there was not one of 32. There is no `Extract` advice among them.

The report sections were checked on random places, no more than nine per project and section:

| Section | Places | Clearly useful | Debatable | Unnecessary |
|---|---:|---:|---:|---:|
| Shared fragments in one class | 35 | 23 | 7 | 5 |
| Shared fragments in different classes | 10 | 4 | 3 | 3 |
| Copies with extra code | 31 | 16 | 12 | 3 |
| Similar fragments outside the section | 20 | 7 | 7 | 6 |
| Similar copies outside the section | 20 | 4 | 11 | 5 |

The share of clearly useful ones turned out lower than when the rules themselves were checked: for fragments in one class 66% instead of 76%, in different classes 40% instead of 71%, for copies with extra code 52% instead of 73%. There are only ten places in different classes, so this number is the least reliable. What the rules leave outside the sections is useful less often, so the conditions still separate out the best.

### Copies in tests and copied classes

For two kinds of copies the advice "leave separate" has been replaced. The set of findings, the `Extract` and `Inspect` recommendations, the order and the CI decisions are the same as before.

- **`CallProductionCode`**: each test method of the group repeats a production method under the same name. In addition, the copy must be at least 50 tokens long or lie in a class with the same name. A check written independently is usually named differently, and a substitute class repeats only a few short lines.
- **`ShareType`**: the text of the whole class matches, and it has at least 100 tokens. This is the same boundary from which a new reference between projects pays off, only the cost is counted for the class and not for the method. The rule does not work for `partial` classes.

One file included in several projects is not considered a copy.

Of the five wrong pieces of advice in the development part, four are fixed. The fifth pair is a class constructor where one type is renamed in the copy, so the class texts do not match. On the control pairs no advice changed: not one fell under the new rules, so the new rules have no independent confirmation yet.

On seven full solutions with `--tests include`, 10 pieces of advice changed, and the rest of the report data matched:

| Advice | Total | Really copies | Debatable |
|---|---:|---:|---:|
| `CallProductionCode` | 8 | 7 | 1 |
| `ShareType` | 2 | 2 | 0 |

Seven copies in tests are methods of the `HttpRequestExtensions` and `HttpContentExtensions` classes repeated in the OrchardCore tests. The debatable finding is a speed measurement: it deliberately keeps another variant of a class, and DupLens considers benchmark projects to be test ones. The findings were reviewed by an assistant; the code owners did not check them.

### Same calls with other types

Type arguments of called methods and constructors no longer affect structure similarity, so `AddScoped<IOrders, Orders>()` and `AddScoped<IUsers, Users>()` have one shape. Token and API similarity still distinguish types, and registrations of unrelated services are not considered copies. The thresholds are the same as before.

Found as a clone, before and after:

| Pairs | Strict | Default | Lenient |
|---|---:|---:|---:|
| History, development: shared implementation, 25 | 5 → 11 | 5 → 12 | 11 → 12 |
| History, control: shared implementation, 6 | 0 | 0 | 0 |
| Random, control: leave separate, 36 | 1 → 2 | 3 | 3 |
| 500 pairs, development: useful | 148 → 151 | 168 → 169 | 170 |
| 500 pairs, development: unnecessary | 77 → 78 | 101 | 118 |
| 500 pairs, control: useful | 37 | 39 | 40 |
| 500 pairs, control: unnecessary | 21 → 26 | 28 → 29 | 34 |

In Default all seven pairs for which the change was made are found, and `Parameterize` is advised for each. On the control pairs no benefit is visible: not one new useful finding. Strict became less precise on the control, 58.73% instead of 63.79%. The control pairs were not analysed one by one, and in development the only new unnecessary finding is methods of 35 tokens with one differing type. Of the 500 pairs the features were recalculated for 445; the code of the other 55 could not be restored exactly, so the previous ones were taken for them. The metrics of the synthetic corpus did not change.

| Solution | Clone groups | Methods in them |
|---|---:|---:|
| 20 645 methods | 1 304 → 1 289 | 4 062 → 4 426 |
| OrchardCore, 7 844 methods | 318 → 326 | 1 079 → 1 105 |
| 4 572 methods | 114 → 115 | 269 → 272 |
| eShop, 689 methods | 14 → 16 | 28 → 32 |
| Mapperly, 2 544 methods | 153 | 1 439 |
| 3 276 methods | 59 | 153 |

In OrchardCore all 14 changed groups were reviewed, in the largest solution 11 of 64. Everywhere it is the same code with other types. In the largest solution two thirds of the changed groups are mostly short constructors and message handlers, for which DupLens advises `KeepSeparate`. The first 20 findings there are the same as before.

### Near copies

Pairs with different behavior used to stay entirely in the informational summary. They cannot all be raised: only half are useful. Now near copies are shown separately:

- at least 90% of the tokens of the longer method match, and the order matches too;
- the shorter method has at least 50 tokens;
- names or calls differ, and not only operators and keywords: replacing `+=` with `*=` or `continue` with `break` cannot be passed as a parameter.

The rule was fitted on the development pairs. Among the raised pairs in the Default profile:

| Pairs | Shared implementation | Shared fragment | Leave separate | Useful |
|---|---:|---:|---:|---:|
| Development: history | 3 | 7 | 0 | 10 of 10 |
| Development: 500 pairs | 1 | 7 | 3 | 8 of 11 |
| Control: history and random | 6 | 3 | 0 | 9 of 9 |
| Control: 500 pairs | 0 | 1 | 1 | 1 of 2 |

86% of the raised pairs are useful in development and 10 of 11 in control. There are few control pairs: five are taken from three history commits, four from the random set. The control was counted twice: before and after the condition about operators, which was added based on synthetic examples. Of 13 strong candidates previously visible only in the summary, 9 are raised. Of 250 synthetic pairs with a deliberately changed operation, the rule raises 5.

Near copies are not considered clones: the groups, their order, the recommendations and the CI decisions are the same as before; this was checked on six solutions and the synthetic corpus.

| Solution | Pairs with different behavior | Near copies | Near copy groups |
|---|---:|---:|---:|
| 20 645 methods | 6 081 | 1 381 | 521 |
| OrchardCore, 7 844 methods | 2 019 | 566 | 249 |
| 4 572 methods | 593 | 151 | 64 |
| 3 276 methods | 533 | 34 | 23 |
| Mapperly, 2 544 methods | 55 336 | 532 | 23 |
| eShop, 689 methods | 102 | 33 | 16 |

Of 28 randomly chosen groups of the main code of the two largest solutions, almost all are the same code with a different service, type or field. Some of them there is no reason to merge: menu items and mapping settings. So the recommendation is "Check", and the text report shows the first 20 groups.

### Copies with extra code

An extra check or wrapper lowers the share of shared code in the long method, and the pair does not pass the similarity thresholds. And an extra variable shifts the numbers of all following ones (`$v2` becomes `$v3`), so identical text stops matching. Such pairs are shown in a separate section if:

- the long method contains, in order, at least 90% of the short one, with variable numbers ignored;
- the short method has 100 tokens or more, and this is at least 70% of the length of the long one;
- the shared part has at least four branchings: `if`, `switch`, a loop, `catch`, `&&` or `||`;
- API similarity is 0.6 or higher, that is, the methods call and use mostly the same things;
- each of the methods has no more than two such twins. If there are more, it is a common technique and not a copy.

Tests, migrations and pairs already shown as clones or near copies are not checked. The section does not affect the CI decision.

#### How the rule was chosen

Earlier the rule was not adopted because half of the findings were unnecessary. Without the conditions about branchings and twins it gave 14 useful pairs of 28 with a similar API and 4 of 12 among the rest. The unnecessary ones were mapping constructors, service setup and controller actions: they are long but have almost no branchings.

Each variant was first fixed and then checked on new random pairs from seven solutions. The pairs from open projects are [saved](../tests/History/README.md#places-for-report-sections) for comparing versions. They were assessed by a separate agent: it saw the source code but knew neither the rule nor the features. The code owners did not check the pairs.

| Variant | Clearly useful | Debatable | Unnecessary |
|---|---:|---:|---:|
| From 75 tokens, at least one branching, no more than two twins, 40 pairs | 17 | 16 | 7 |
| From 100 tokens and four branchings, 38 new pairs | 22 | 11 | 5 |
| **Of these with API from 0.6, 26 pairs: the rule in DupLens** | **19** | **6** | **1** |
| Nearly equal methods from 75 tokens, one branching, 35 new pairs | 16 | 12 | 7 |
| The same with API from 0.6, 31 new pairs | 13 | 10 | 8 |

The API condition was chosen from the fourth row, before the second and third were assessed. The last two rows are an attempt to also find short copies of nearly equal length. It was not confirmed and did not go into DupLens.

On the [fresh control](#fresh-control), of 31 shown pairs 16 are clearly useful, 12 debatable and 3 unnecessary.

On the [pairs from the history](../tests/History/README.md) the section showed 10 pairs that had not been among clones and near copies before: 4 with a shared implementation and 6 with a shared fragment. Seven of them are control ones. Of 64 random pairs assessed as "leave separate", not one is shown.

| Solution | Groups | Methods |
|---|---:|---:|
| 20 645 methods | 67 | 139 |
| OrchardCore, 16 131 methods with tests | 37 | 77 |
| 3 276 methods | 4 | 8 |
| 4 572 methods | 2 | 5 |
| eShop | 1 | 2 |

The search in the largest solution takes 1.6 s. Families, their order and the recommendations in the reports of these solutions did not change.

#### What remains of the OrchardCore misses

Of 37 strong candidates 14 are recognised as clones, another 9 are shown as near copies and 2 as copies with extra code. 12 are not visible.

Eight of them have been analysed; the rest are control ones or visible among the informational ones. In all eight the short method is under 100 tokens: three copies of `GetActionContextAsync`, parsing the path and the bucket name in the AWS settings, reading a configuration section, choosing a form name. On random code of this size the rules give less than half clearly useful findings, and every fourth or fifth one is unnecessary, so these misses were left.

### Shared fragments of different methods

More often the authors extract not a whole method but one step out of two different ones. Such places are shown in a separate section if consecutive statements match up to variable names and literal values, the same methods are called, and the pair of methods itself is not yet shown in another family. In addition, one of two things is needed:

- **One class.** The methods lie in one class of one project, the fragment has 50 tokens or more, and it returns no more than one value.
- **Any classes.** The fragment has 75 tokens or more, returns no more than two values and contains a branching: `if`, `switch`, a loop, `catch`, `&&` or `||`. Checks of arguments for `null` are not counted as branching. If the methods lie in different projects, the report names them.

A local function is not compared with the method inside which it lies. If its copy is already shown among clones, the outer methods do not get into the section because of it.

For the other places in the main code only the number is printed. Tests and database migrations are not checked: a migration is recognised by the class name (`…Migration`, `…Migrations`) or a `Migrations` folder.

The findings were assessed by a separate agent. It saw the source code but knew neither the rule nor the features. The code owners did not check them. The places from open projects are [saved](../tests/History/README.md#places-for-report-sections) for comparing versions.

| Sample | Clearly useful | Debatable | Unnecessary |
|---|---:|---:|---:|
| Any classes and any number of values, 40 places | 17 | 15 | 8 |
| One class and no more than one value, 29 new places | 19 | 5 | 5 |
| Of these included in the section, 25 | 19 | 5 | 1 |

The conditions of the first variant, about the class and the number of values, were chosen from the first sample and confirmed on the second. Migrations were excluded only after it: four of the five unnecessary findings fell on them, so the precision of the last row may be overstated. Almost all places are taken from two solutions.

#### Fragments in different classes

At first such places were only counted: of 48 graded ones, 13 were clearly useful. Rarity of names does not separate useful places from unnecessary ones. Size and branching do: lists of assignments, mappings, registrations and tables repeat the shape of data, not a decision.

The size was chosen on these 48 places, the branching on the next sample. Then the rule was fixed and checked on new places, more than half of them from Bitwarden and NuGet.Client, where fragments had not been looked at before:

| Sample | Clearly useful | Debatable | Unneeded |
|---|---:|---:|---:|
| Selection: match the rule, 31 | 23 | 8 | 0 |
| Check: match the rule, 35 | 25 | 6 | 4 |
| Check: large without branching, 12 | 2 | 1 | 9 |
| Check: 50–74 tokens with branching, 10 | 2 | 4 | 4 |

The precision of the rule on the check is 71%, and 89% counting the debatable ones. On the [fresh control](#fresh-control) it is lower: 4 places out of 10 are clearly useful. Three of the four unnecessary findings are argument checks for `null` at the start of methods. For different projects the result is slightly worse: 9 useful, 3 debatable and 2 unnecessary. Every such pair had a common project that could be relied on.

Ten places are too few for a conclusion, so 42 more from nine open source projects were graded: 18 clearly useful, 18 debatable and 6 unnecessary. They confirmed the rule only partly: 43% are clearly useful, not 71%, but there are few unnecessary ones. A useful place usually repeats twice: there are 29 such places, of which 16 are useful and one is unnecessary. If a step is present in three or more methods, it is more often a habitual way of writing: of 13, 2 are useful and 5 unnecessary.

Four of the six unnecessary places are consecutive argument checks for `null` with `throw`. Since version 0.11.2 they do not count as branching, and such places remain only in the total number. Among the saved places together with the new ones, this condition removes eight unnecessary places and not a single useful or debatable one. Checks with another condition, for example of a range or of a URL scheme, still count.

On pairs from history the second variant adds only 2: authors usually extracted pieces shorter than 75 tokens.

#### Repeats in tests

The section checks only production code. To decide whether it needs tests, the same search and conditions were applied to the tests of eleven open source projects. The condition "75 tokens or more" was chosen on the first six projects and checked on five others.

| Sample | Clearly useful | Debatable | Unneeded |
|---|---:|---:|---:|
| Selection: one class, production code conditions, 60 | 24 | 21 | 15 |
| Selection: of them 75 tokens or more, 26 | 15 | 7 | 4 |
| Selection: one class, two or more values, 18 | 1 | 9 | 8 |
| Selection: different classes, production code conditions, 13 | 7 | 4 | 2 |
| Selection: different classes, the rest, 18 | 4 | 12 | 2 |
| Check: one class, 75 tokens or more, 54 | 26 | 18 | 10 |
| Check: different classes, production code conditions, 10 | 4 | 5 | 1 |

Tests were not added to the section. Only half of the places are clearly useful, and there are too many findings: in one class, at 75 tokens or more, there are 1,800 of them per 80 thousand test methods, and more than 500 in each of the two largest projects. Neither a size of 100 tokens or more nor the number of repeats raised the precision on the check. Some repeats in tests are useful in themselves: visible data and expectations are better not hidden in a shared method.

#### How many misses the section covers

On pairs from history, a fragment of 50 tokens or more exists in 33 of the 72 pairs graded "shared fragment" that DupLens does not consider clones. 11 of them meet the conditions of the first variant, 3 in the control part. Five were not shown anywhere before, the others are already visible among the informational ones. Of 65 random pairs of the same kind graded "keep separate", a fragment was found in none. So the section gives precise findings but does not cover most of the misses. With a threshold of 30 tokens there are 2–3 times more places.

| Solution | In the section: before → after | Number only |
|---|---:|---:|
| 20,645 methods | 108 → 136 | 222 → 172 |
| OrchardCore, 16,131 methods with tests | 32 → 44 | 59 → 37 |
| 4,572 methods | 1 → 3 | 11 → 8 |
| 3,276 methods | 2 → 4 | 12 → 9 |
| eShop | 1 | 1 |

Some of the new places are shown not here but among the [copies with extra code](#copies-with-extra-code). The search takes less than a second even on the largest solution. The families, their order and the recommendations in the reports of these five solutions did not change.

## Completeness of the T3 search

Before version 0.9.0 the fingerprint search stopped at 200,000 candidate pairs. The count included pairs with a single shared fingerprint, which almost never pass the check, so the limit was hit already at 3,276 methods, after 2% of the fingerprints. In addition, fingerprints that occurred in more than 128 methods were skipped without a warning.

Now DupLens selects only the pairs that have enough shared fingerprints for the T3 thresholds. Token similarity is the average of the share of shared fingerprints and LCS, and LCS is at most one, so with a threshold of 0.7 the share of shared fingerprints must be at least 0.4. The search starts with the rarest fingerprints and does not miss a single such pair.

Pairs that passed the T3 check but were not found by the search (Default profile, tests together with production code):

| Methods | T3 pairs | Lost before | Would be lost without the limit | Lost now |
|---:|---:|---:|---:|---:|
| 689 | 7 | 0 | 0 | 0 |
| 856 | 54 | 0 | 0 | 0 |
| 3,276 | 103 | 38 | 0 | 0 |
| 4,572 | 146 | 49 | 0 | 0 |
| 20,645 | 32,825 | 29,391 | 27,775 | 0 |

There are no losses in the Strict and Lenient profiles either. On two small solutions this was checked by comparing all pairs of methods without preliminary selection. Grouping 20,645 methods, including the splitting of chains, takes 8–9 s instead of 6: many more pairs have to be confirmed.

When tests are searched separately, three large solutions now have 59 groups instead of 58, 110 instead of 94 and 1,256 instead of 1,120. In the 14 new groups that were reviewed the methods really are similar, some of them are boilerplate constructors and short tests. On the largest solution no method dropped out of the groups.

The limit remains only as memory protection: 2,000,000 selected pairs. On 20,645 methods there are 152 thousand of them in the Default profile and 411 thousand in Lenient. When it is exceeded, the report warns that the search is incomplete.

### Chains of similar methods

If the first method is similar to the second and the second to the third, the first and the third may have little in common. On the largest solution this produced a group of 163 message handlers in which only 8% of the pairs are similar: creating a user stood next to deleting a curator.

So such a group is split into parts. Parts are merged only if at least half of the pairs between them are similar, and methods with common neighbours go first, not simply the most similar pair: it may be a bridge between different groups. Exact copies are never separated. A method left alone is added to the most similar part, so nothing disappears from the report. Groups of more than 512 methods are not split.

On the largest solution 23 of 1,256 groups were split, giving 1,303 groups in total. The group of 163 methods broke into 24, the largest of which has 52 methods with a core of nine. Only two methods separated from a group of 242 almost identical stubs: 98% of the pairs in it are similar. The first hundred groups, three smaller solutions and the control snapshots did not change. A baseline taken before the splitting blocks nothing with `--fail-on new`.

Inside a large group the report shows sets of copies. In the same group of stubs there are 31 of them, the sets include 228 of the 240 methods, and the largest contains 24. In 30 sets the copies differ in literals. Before, the report called the whole group exact copies and listed the other methods in a single line of 17 thousand characters.

## Semantic search time

T4 with a reference search that compares all pairs in one thread with double precision. 20,645 methods, 213,097,668 pairs, `embed-scope all`, tests in the common scope, vectors already in the index.

| Profile | Vectors | Candidate search | Pair check | Whole T4 | Peak memory | JSON writing |
|---|---:|---:|---:|---:|---:|---:|
| Strict | 0.2 s | 107.1 s | 2.1 s | 112.2 s | 903 MB | 0.7 s |
| Default | 0.2 s | 106.6 s | 3.6 s | 113.2 s | 907 MB | 0.9 s |
| Lenient | 0.2 s | 107.6 s | 5.6 s | 116.4 s | 916 MB | 1.6 s |

The three profiles were measured simultaneously. Almost all the time goes into comparing vectors.

So the search was moved to a blocked comparison of the upper triangle of the matrix with SIMD. Single precision only selects pairs, with a margin at the threshold, and the decision is made by the previous function with double precision. The JSON reports of all three profiles matched the reference ones completely, including edges, order and diagnostics.

| Profile | Candidate search | Pair check | Whole T4 |
|---|---:|---:|---:|
| Strict | 1.4 s | 0.5 s | 5.2 s |
| Default | 1.7 s | 0.6 s | 5.4 s |
| Lenient | 1.8 s | 1.1 s | 6.1 s |

The processor is an Intel Core i9-9900KF, 8 cores, AVX2. One thread spends 4.3 s on the search, two 2.6 s, four 1.4 s, eight 1.2 s, sixteen 1.0 s. By default half of the logical processors are used.

Candidates are not reused between profiles. One scan computes one profile, and a repeated search costs less than two seconds. Besides, in the `unclustered` mode the set of methods differs between profiles.

On a cold run, getting the vectors becomes the main cost. On a solution with 3,127 methods Ollama computed them in 170 s, the search took 2.3 s, the check 0.9 s, and the peak memory of DupLens was 241 MB. A repeated run of the same solution took 5 s.

### Getting the vectors

Request settings showed no noticeable gain. The measurements were made on a machine busy with other programs, so the speed of one and the same variant varied several times over, and they cannot tell a small difference apart:

- **Batch size and parallel requests.** Ollama runs the embedding model with one slot (`-np 1`) and processes texts one by one. Batches of 1 to 128 texts and up to 16 parallel requests differ no more than repeated measurements of one variant.
- **Text length.** A request takes about 22 ms plus 0.02 ms per token. With an average of 480 tokens, even cutting the length in half would save 15% but would change the vectors.
- **Another server.** The same engine with 16 slots was one and a half to three times faster, but the vectors change slightly: cosine with the original ones is 0.9988 or higher.

So DupLens reduces the number of requests. Besides the cosine, a T4 pair must pass the structure and API thresholds, and these need no vector. Before calling the model, DupLens finds the methods that have at least one partner that passes these thresholds or traverses a collection in the same way, and requests vectors only for them.

| Methods | Texts, `unclustered` mode | Need vectors | Texts, `all` mode | Need vectors |
|---:|---:|---:|---:|---:|
| 689 | 646 | 95 | 666 | 117 |
| 856 | 757 | 122 | 823 | 183 |
| 3,276 | 3,079 | 248 | 3,200 | 370 |
| 4,572 | 4,269 | 355 | 4,479 | 562 |
| 20,645 | 16,578 | 2,573 | 19,568 | 5,340 |

On the solution with 3,276 methods there are 11 times fewer requests, getting the vectors cold went down from 154 to 18 s (one run each), and the selection itself took 0.5 s. On 20,645 methods the selection takes about 2 s. The composition of the groups matched completely on five real solutions and on the control snapshots of all profiles. Only the diagnostics change: pairs cut off before the computation are shown in a separate line "no pair by structure and API".

### GPU and approximate search

The [bench](../tests/CandidateSearch/README.md) compares exact search on the CPU with two alternatives. An RTX 5080 graphics card, ILGPU 1.5.3, CUDA. Default profile, 20,645 methods, 199,865 candidates, 655 confirmed T4 pairs, 187 of them cross-project.

| Search | Time | Candidates lost | Confirmed pairs lost | Cross-project among them |
|---|---:|---:|---:|---:|
| CPU, blocked | 1.5 s | 0 | 0 | 0 |
| GPU, exact | 1.0 s and 1.0 s for startup | 0 | 0 | 0 |
| HNSW, 32 neighbours | 17.3 s | 95,558 | 82 | 60 |
| HNSW, 128 neighbours | 18.8 s | 63,399 | 37 | 25 |

On 100,000 vectors the CPU takes 21 s, the GPU 17 s, HNSW 139 s. A simple kernel was tested on the GPU, a blocked kernel with shared group memory would be faster. ILGPU found no suitable device for OpenCL, that path was not measured.

Adding the last thousand vectors to a ready HNSW index takes about a second, almost as long as a full brute-force pass over all 20,645 methods. The brute-force pass over pairs loses nothing, while large groups of similar methods do not fit into a bounded list of neighbours.

So DupLens uses only exact search on the CPU. T4 time is determined by getting the vectors: on a solution with 3,127 methods it was 170 s against 0.1 s for the search, and about 18 s after [reducing the number of requests](#getting-the-vectors). Instead of a limit of 2000 methods there is the `--semantic-minutes` time budget and a check of available memory.

## Limitations on large solutions

The measurements below were made before version 0.9.0, which skipped T4 for scopes with more than 2000 candidates. On three of the six solutions an experimental build with a raised limit was used for comparison. Default profile, tests included in the common search scope, embedding coverage `all`. The table shows the number of families.

| Methods | Standard T1–T3 search | Experiment with T4 | Additional families |
|---:|---:|---:|---:|
| 3,127 | 39 | 60 | 21 |
| 4,572 | 94 | 114 | 20 |
| 20,645 | 1,116 | 1,454 | 338 |

On the largest solution the first similarity threshold filtered out 212,897,816 of 213,097,668 comparisons. The semantic stage took about 785 seconds with building the vectors and 125–139 seconds in later runs with ready vectors. The profiles differed, so these measurements do not allow an accurate estimate of the gain from caching.

On the same solution Lenient ran out of memory while serializing the JSON as a whole. In a separate experimental build, streaming output saved a report of 1,373,729,612 bytes.

### Memory and report size

The [bench](../tests/Performance/README.md) was run on the index of the same solution: 20,645 methods, 193 projects, T1–T3 search with tests in the common scope. A 16-thread processor, 64 GB of memory.

| JSON | Profile | Families | Writing | Allocated while writing | Size |
|---|---|---:|---:|---:|---:|
| 0.8.0, methods inside families | Default | 3,760 | 2.4 s | 144 MB | 420 MB |
| 0.9.0, [compact](json-report.md) | Default | 3,762 | 0.3 s | 20 MB | 9.7 MB |
| 0.8.0, methods inside families | Lenient | 5,230 | 3.8 s | 189 MB | 551 MB |
| 0.9.0, compact | Lenient | 5,235 | 0.6 s | 25 MB | 12.4 MB |

Streaming output hardly changes the memory peak: 854 MB before writing and 862 MB after in 0.8.0, 853 and 858 MB in 0.9.0. Reading the baseline report went down from 1.5–1.9 s to 0.1 s, the peak while reading the old format reached 2.4 GB.

The sets of pairs and links matched, the scores differ only by rounding to four digits. The CI decisions with the old and the compact baseline report are the same for all families. The difference of 2 and 5 families is a fix in 0.9.0: before, pairs with different behavior from different projects were merged into one finding if their methods had the same name.

Loading the solution needs the most memory. A full run of 0.8.0 without an index took 283 s with a peak of 8.2 GB. By that time some of the solution's packages had not been restored, so the figure is approximate.

