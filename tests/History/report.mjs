// Сводка по результатам History check. Пары контрольной выборки поимённо не выводятся.
import fs from 'node:fs';
const [labelsPath = 'tests/History/labels.json', resultsPath = 'artifacts/history/results.json'] = process.argv.slice(2);
const labels = JSON.parse(fs.readFileSync(labelsPath));
const rows = new Map(JSON.parse(fs.readFileSync(resultsPath)).rows.map(r => [r.profile + r.id, r]));
const share = (n, d) => d ? `${n} из ${d}` : '—';
const sets = {
  'История, разработка': l => l.merged && l.split === 'development',
  'История, контроль': l => l.merged && l.split === 'control',
  'Случайные пары, контроль': l => !l.merged,
};
const first = 'OrchardCore';
// Свежий контроль: правила по нему ещё ни разу не проверялись и не менялись.
const fresh = new Set(['btcpayserver', 'Radarr', 'nopCommerce', 'akka.net', 'Umbraco-CMS']);
const parts = [
  [first, l => l.repo === first],
  ['Пять прежних проектов', l => l.repo !== first && !fresh.has(l.repo)],
  ['Пять новых проектов', l => fresh.has(l.repo)],
].flatMap(([origin, from]) => Object.entries(sets).map(([name, belongs]) => [`${origin}. ${name}`, l => from(l) && belongs(l)]));
for (const [name, belongs] of parts) {
  const pairs = labels.filter(belongs);
  if (!pairs.length) continue;
  console.log(`\n${name}: ${pairs.length} пар\n`);
  console.log('Найдено как клон, в скобках — показано среди информационных с другим поведением.\n');
  console.log('| Профиль | Общая реализация | Общий фрагмент | Оставить раздельно | Extract верно | Extract всего |\n|---|---:|---:|---:|---:|---:|');
  for (const profile of ['strict', 'default', 'lenient']) {
    const found = pairs.filter(l => rows.get(profile + l.id).detected);
    const of = grade => {
      const all = pairs.filter(l => l.grade === grade);
      const differs = all.filter(l => rows.get(profile + l.id).bestKind === 'BehaviorDivergent').length;
      return share(found.filter(l => l.grade === grade).length, all.length) + (differs ? ` (${differs})` : '');
    };
    const extract = found.filter(l => rows.get(profile + l.id).review === 'Extract');
    console.log(`| ${profile} | ${of(2)} | ${of(1)} | ${of(0)} | ${extract.filter(l => l.grade === 2).length} | ${extract.length} |`);
  }
}
console.log('\nПрофиль Default по проектам, найдено как клон:\n');
console.log('| Проект | История: общая реализация | История: общий фрагмент | Случайные: полезные | Случайные: оставить раздельно |\n|---|---:|---:|---:|---:|');
for (const repo of new Set(labels.map(l => l.repo))) {
  const of = belongs => {
    const all = labels.filter(l => l.repo === repo && belongs(l));
    return share(all.filter(l => rows.get('default' + l.id).detected).length, all.length);
  };
  console.log(`| ${repo} | ${of(l => l.merged && l.grade === 2)} | ${of(l => l.merged && l.grade === 1)} | ${of(l => !l.merged && l.grade > 0)} | ${of(l => !l.merged && l.grade === 0)} |`);
}
console.log('\nПропуски Default в разработке:\n');
for (const l of labels.filter(sets['История, разработка'])) {
  const r = rows.get('default' + l.id);
  if (!r.detected) console.log(`${l.id} ${l.repo} оценка ${l.grade} ${l.members.map(m => m.name).join(' / ')}: ${r.measured ? r.bestKind ?? 'нет связи' : 'метод короче порога'}`);
}
