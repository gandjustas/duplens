# Отчёт JSON

[English](../json-report.md) | Русский

`duplens .` записывает `.duplens/report/duplens-report.json`. Папку меняет `--out`, для `duplens ci` отчёт включается через `--format text,sarif,json`. Поле `schemaVersion` меняется только при несовместимых изменениях, сейчас оно равно `2`. Новые поля могут появляться без смены версии.

```json
{
  "tool": "DupLens", "schemaVersion": 2, "toolVersion": "0.12.0", "generatedAtUtc": "…", "language": "ru",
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

- **`language`** — язык текстов: `hint`, `reason`, `keep`, `refactorLocation`, предупреждения. Имена полей и коды вроде `kind`, `review`, `action` от него не зависят, опирайтесь на них.
- **`units`** — единый справочник методов, вошедших в семейства, копии с дополнительным кодом и общие фрагменты. Метод описан один раз, даже если встречается в нескольких семействах.
- **Ссылки.** `members`, `satellites`, `addedMembers`, `evidencePair`, `exactSubgroups[].members`, `copySets[].members` и концы связей `edges[].a`, `edges[].b` — номера в `units`, начиная с нуля.
- **`informational`** — сводка находок, которые не требуют рефакторинга: категория, причина, число групп и методов. Сами группы остаются в `families`.
- **`nearCopies`** — группы [почти копий](../quality.md#near-copies): методы `members`, число пар `pairs`, признак тестов `isTest`. Сами пары остаются в `families` с `kind: "BehaviorDivergent"` и `review: "Inspect"`. В `informational` они не входят.
- **`extendedCopies`** — [копии с дополнительным кодом](../quality.md#copies-with-extra-code): методы `members` и пары `pairs[]`, где `shorter` почти целиком есть в `longer`, а `commonTokens` — число общих токенов. Методы заданы номерами в `units`.
- **`sharedFragments`** — [общие фрагменты](../quality.md#shared-fragments-of-different-methods) разных методов. В `listed[]` перечислены места `places[]`: метод `member` (номер в `units`) и строки фрагмента `startLine`, `endLine`. `tokens`, `statements` и `outputs` относятся к самой длинной общей части двух методов. `others` — сколько ещё мест не вошло в список, потому что фрагмент короткий, возвращает несколько значений или не содержит ни одного ветвления.
- **`semanticScopes`** — охват T4 по областям поиска: число методов и кандидатов, причина пропуска в `skipped`.
- **`copySets`** — наборы копий внутри группы похожих методов, начиная с самого большого. При `literalsDiffer: true` копии отличаются ещё и значениями литералов, иначе только именами. Поля нет, если вся группа состоит из одного набора или копий в ней нет.
- **`cost`** — цена объединения, не связанная с оценкой сходства: размер общего кода `sharedTokens`, число побочных эффектов `effects`, вызываемые операции проекта `dependencies`, граница `scope` (`SameType`, `SameProject`, `CommonDependency`, `LinkedSource`, `NewDependency`).
- **`topic`** — отпечаток первой находки темы. Одинаковое значение у соседних семейств означает, что в них скопированы методы одной и той же пары типов. У одиночных находок поля нет.
- **`advice`** — совет: действие `action` (`ExtractMethod`, `ExtractFragment`, `Parameterize`, `ShareTestSetup`, `ShareType`, `CallProductionCode`, `KeepSeparate`), основание `reason`, различия `keep`. `fragment` содержит границы общего фрагмента для пары `evidencePair` или первых двух участников: `lines`, `statements`, число возвращаемых переменных `outputs`, `wholeBody`.
- **Оценки** в `evidence` округлены до четырёх знаков.
- Поля без значения не записываются.

## Подробные признаки

`--json-details` (`"jsonDetails": true` в [конфигурации](configuration.md)) добавляет каждому методу объект `details`: токены, отпечатки поддеревьев и winnowing, набор API, исходящие ссылки, поведение и канонический текст. Они нужны для разбора работы самого DupLens и увеличивают отчёт в десятки раз.

## Сравнение с прежним отчётом

`--baseline` принимает и файл `duplens ci baseline`, и полный отчёт. Подходят отчёты со `schemaVersion: 2` и отчёты версий до 0.8 включительно, где методы вложены в семейства. Отчёт более нового формата отклоняется с кодом `3`.

## Перенос собственных обработчиков с версии 0.8

| 0.8 | 0.9 |
|---|---|
| `families[].members[].info` | `units[families[].members[]].info` |
| `edges[].a` — строка `Проект · Символ` | номер в `units` |
| `evidencePair: { a, b }` | `evidencePair: [a, b]` |
| `members[].tokens`, `subtreeBag`, `fps` и другие признаки | `units[].details` при `--json-details` |
| `coreMembers` | `members` без `satellites` |
