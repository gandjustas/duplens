// Сводка по результатам History places: сколько оценённых мест видно в отчёте. Контрольные места поимённо не выводятся.
import fs from 'node:fs';
const [labelsPath = 'tests/History/places.json', resultsPath = 'artifacts/history/places-results.json'] = process.argv.slice(2);
const labels = JSON.parse(fs.readFileSync(labelsPath));
const rows = new Map(JSON.parse(fs.readFileSync(resultsPath)).rows.map(r => [r.id, r]));
const sections = {SharedFragment: 'общие фрагменты', ExtendedCopy: 'копии с дополнительным кодом'};
// Свежий контроль: правила по нему не подбирались.
const fresh = new Set(['btcpayserver', 'Radarr', 'nopCommerce', 'akka.net', 'Umbraco-CMS']);
const parts = [['Общие фрагменты', 'F'], ['Копии с дополнительным кодом', 'E'], ['Повторы в тестах', 'T']]
  .flatMap(([name, letter]) => [['разработка', l => l.split === 'development'], ['прежний контроль', l => l.split === 'control' && !fresh.has(l.repo)], ['новый контроль', l => l.split === 'control' && fresh.has(l.repo)]]
    .map(([part, belongs]) => [`${name}, ${part}`, l => l.id[0] === letter && belongs(l)]));

console.log('| Часть | Мест | Видно: явно полезные | Видно: спорные | Видно: лишние |\n|---|---:|---:|---:|---:|');
for (const [name, belongs] of parts) {
  const places = labels.filter(belongs);
  if (places.length === 0) continue;
  const of = grade => {
    const all = places.filter(l => l.grade === grade);
    return `${all.filter(l => rows.get(l.id).detected).length} из ${all.length}`;
  };
  console.log(`| ${name} | ${places.length} | ${of(2)} | ${of(1)} | ${of(0)} |`);
}

console.log('\nГде видно:\n');
const where = {};
for (const l of labels) {
  const r = rows.get(l.id);
  if (r.detected) (where[sections[r.bestKind] ?? 'клоны и почти копии'] ??= [0, 0, 0])[l.grade]++;
}
console.log('| Раздел | Явно полезны | Спорны | Лишние |\n|---|---:|---:|---:|');
for (const [name, [surplus, arguable, useful]] of Object.entries(where)) console.log(`| ${name} | ${useful} | ${arguable} | ${surplus} |`);

const missing = labels.filter(l => !rows.get(l.id).measured).length;
if (missing) console.log(`\nНет метода в анализе: ${missing}`);
console.log('\nЯвно полезные места разработки, которых в отчёте нет:\n');
for (const l of labels)
  if (l.split === 'development' && l.id[0] !== 'T' && l.grade === 2 && !rows.get(l.id).detected) console.log(`${l.id} ${l.repo} ${l.members.map(m => m.name).join(' / ')}`);
