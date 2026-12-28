// Labels, versions and splits of a corpus of real pairs. No corpus data is kept in the repository.
import {createHash} from 'node:crypto';

/** Version of the data: changes with any pair, grade or split, but not with the wording of reasons. */
export function version(labels) {
  const rows = labels.map(l => [l.id, l.grade, l.split, ...l.members.map(m => m.rawHash).sort()].join('|')).sort();
  return createHash('sha256').update(rows.join('\n')).digest('hex').slice(0, 12);
}

/** What makes two pairs dependent: a common file, method or text. With a snapshot of features, also a common shape. */
function keys(label, snapshot) {
  const list = label.members.flatMap(m => ['file:' + label.repo + '/' + m.file, 'symbol:' + m.symbol, 'raw:' + m.rawHash]);
  for (const u of snapshot?.[label.id]?.units ?? []) list.push('shape:' + u.shapeHashP, 'canonical:' + u.canonicalHash);
  return list.map(k => k.toLowerCase());
}

/** Ids of the pairs connected with the given one, itself included. */
export function related(labels, id, snapshot) {
  if (!labels.some(l => l.id === id)) throw new Error('Нет пары ' + id);
  const all = new Map(labels.map(l => [l.id, keys(l, snapshot)]));
  const found = new Set([id]), seen = new Set(all.get(id));
  for (let grew = true; grew;) {
    grew = false;
    for (const [other, own] of all)
      if (!found.has(other) && own.some(k => seen.has(k))) {
        found.add(other);
        own.forEach(k => seen.add(k));
        grew = true;
      }
  }
  return [...found];
}

/** Moves a used control pair to development together with everything it is connected with. */
export function promote(labels, id, snapshot) {
  if (labels.find(l => l.id === id)?.split !== 'control') throw new Error(`Пара ${id} не из контрольной выборки`);
  const moved = new Set(related(labels, id, snapshot));
  return {moved: [...moved], labels: labels.map(l => moved.has(l.id) ? {...l, split: 'development'} : l)};
}

const pct = (n, d) => d ? 100 * n / d : null;

function score(items) {
  const hit = items.filter(x => x.detected), useful = items.filter(x => x.grade > 0);
  const tp = hit.filter(x => x.grade > 0).length, extract = items.filter(x => x.review === 'Extract');
  return {total: items.length, found: hit.length, precision: pct(tp, hit.length), recall: pct(tp, useful.length),
    strong: items.filter(x => x.grade === 2 && x.detected).length, extract: extract.length,
    extractPrecision: pct(extract.filter(x => x.grade === 2).length, extract.length)};
}

/** Compares two runs pair by pair. Only pairs measured in both take part. */
export function compare(labels, before, after, snapshot) {
  const byId = new Map(labels.map(l => [l.id, l]));
  const index = run => new Map(run.rows.map(r => [r.profile + '|' + r.id, r]));
  const [a, b] = [index(before), index(after)];
  const common = [...a.keys()].filter(k => b.has(k));
  if (common.length === 0) throw new Error('В запусках нет общих пар');
  for (const run of [before, after])
    for (const r of run.rows) {
      const label = byId.get(r.id);
      const same = label && label.members.every((m, i) => m.rawHash === r.members[i]?.rawHash);
      if (!same) throw new Error(`Пара ${r.id} не совпадает с разметкой: запуски сравнимы только на одной версии данных`);
    }
  const isTest = l => {
    const units = snapshot?.[l.id]?.units;
    return units ? units.every(u => u.info.isTest) : l.members.every(m => /(^|[\/.])tests?([\/.]|$)/i.test(m.file) || /tests?$/i.test(m.project));
  };
  const joined = common.map(k => {
    const [x, y] = [a.get(k), b.get(k)], l = byId.get(x.id);
    return {profile: x.profile, id: x.id, grade: l.grade, split: l.split, test: isTest(l), x, y};
  });
  const groups = {all: () => true, 'grade 2': p => p.grade === 2, 'grade 1': p => p.grade === 1, 'grade 0': p => p.grade === 0,
    development: p => p.split === 'development', control: p => p.split === 'control', main: p => !p.test, tests: p => p.test};
  const profiles = [...new Set(joined.map(p => p.profile))];
  const view = (p, side) => ({grade: p.grade, detected: p[side].detected, review: p[side].review});
  const summary = profiles.map(profile => ({profile, groups: Object.entries(groups).map(([name, test]) => {
    const items = joined.filter(p => p.profile === profile && test(p));
    return {name, before: score(items.map(p => view(p, 'x'))), after: score(items.map(p => view(p, 'y')))};
  }).filter(g => g.before.total > 0)}));
  const verdict = r => r.detected ? `${r.bestKind} ${r.review}` : '—';
  const changes = joined.filter(p => verdict(p.x) !== verdict(p.y)).map(p => ({profile: p.profile, id: p.id, grade: p.grade, split: p.split,
    test: p.test, before: verdict(p.x), after: verdict(p.y), effect: effect(p)}));
  return {version: version(labels), pairs: new Set(joined.map(p => p.id)).size, skipped: a.size + b.size - 2 * common.length,
    normalizer: [before.normalizer, after.normalizer], modelId: [before.modelId, after.modelId], summary, changes};
}

/** Whether a changed verdict is an improvement. Advice to extract is right only for grade 2. */
function effect({grade, x, y}) {
  if (x.detected !== y.detected) return y.detected === grade > 0 ? 'лучше' : 'хуже';
  if ((x.review === 'Extract') !== (y.review === 'Extract')) return (y.review === 'Extract') === (grade === 2) ? 'лучше' : 'хуже';
  return 'нейтрально';
}

const num = v => v === null ? '—' : v.toFixed(1).replace('.', ',') + '%';
const change = (f, x, y) => f(x) === f(y) ? f(x) : `${f(x)} → ${f(y)}`;
const names = {all: 'все', 'grade 2': 'оценка 2', 'grade 1': 'оценка 1', 'grade 0': 'оценка 0', development: 'разработка',
  control: 'контроль', main: 'основной код', tests: 'тесты'};

export function markdown(result, title = 'Сравнение релизов') {
  const md = [`# ${title}`, '', `Разметка ${result.version}, общих пар ${result.pairs}. Нормализатор ${change(String, ...result.normalizer)}.`];
  if (result.modelId[0] !== result.modelId[1]) md.push('', `Модели разные: ${result.modelId.join(' → ')}. Изменения могут быть вызваны моделью.`);
  if (result.skipped) md.push('', `Не сравнивались ${result.skipped} проверок: они есть только в одном запуске.`);
  for (const {profile, groups} of result.summary) {
    md.push('', `## ${profile}`, '', '| Группа | Пар | Найдено | Precision | Recall | Сильных | Extract | Точность Extract |', '|---|---:|---:|---:|---:|---:|---:|---:|');
    for (const {name, before: x, after: y} of groups)
      md.push(`| ${[names[name], x.total, change(String, x.found, y.found), change(num, x.precision, y.precision), change(num, x.recall, y.recall),
        change(String, x.strong, y.strong), change(String, x.extract, y.extract), change(num, x.extractPrecision, y.extractPrecision)].join(' | ')} |`);
  }
  md.push('', '## Изменившиеся пары', '');
  if (result.changes.length === 0) md.push('Решения по всем парам прежние.');
  else {
    const count = e => result.changes.filter(c => c.effect === e).length;
    md.push(`Лучше ${count('лучше')}, хуже ${count('хуже')}, нейтрально ${count('нейтрально')}.`, '',
      '| Пара | Профиль | Оценка | Выборка | Код | Было | Стало | Изменение |', '|---|---|---:|---|---|---|---|---|');
    const order = ['хуже', 'лучше', 'нейтрально'];
    for (const c of [...result.changes].sort((p, q) => order.indexOf(p.effect) - order.indexOf(q.effect) || p.id.localeCompare(q.id, 'en', {numeric: true}) || p.profile.localeCompare(q.profile)))
      md.push(`| ${[c.id, c.profile, c.grade, names[c.split], c.test ? 'тесты' : 'основной', c.before, c.after, c.effect].join(' | ')} |`);
  }
  return md.join('\n') + '\n';
}
