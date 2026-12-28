// node tests/Releases/promote.mjs <labels.json> <pair id> --reason "why" [--pairs pairs.json] [--history history.jsonl] [--write]
// A control pair that served as an example is no longer a control: it moves to development with all connected pairs.
import {appendFileSync, readFileSync, writeFileSync} from 'node:fs';
import {parseArgs} from 'node:util';
import {promote, version} from './corpus.mjs';

const {positionals: [path, id], values} = parseArgs({allowPositionals: true,
  options: {pairs: {type: 'string'}, reason: {type: 'string'}, history: {type: 'string'}, write: {type: 'boolean'}}});
if (!path || !id || !values.reason) {
  console.error('Нужны файл разметки, номер пары и --reason.');
  process.exit(3);
}
const text = readFileSync(path, 'utf8'), labels = JSON.parse(text);
const result = promote(labels, id, values.pairs ? JSON.parse(readFileSync(values.pairs, 'utf8')) : undefined);
const entry = {date: new Date().toISOString().slice(0, 10), from: version(labels), to: version(result.labels), moved: result.moved, reason: values.reason};
console.log(JSON.stringify(entry, null, 2));
console.log(`В контроле останется ${result.labels.filter(l => l.split === 'control').length} пар. Пополните его примерами, которые ещё не использовались.`);
if (values.write) {
  writeFileSync(path, JSON.stringify(result.labels, null, /\n( +)/.exec(text)?.[1].length ?? 2) + '\n');
  appendFileSync(values.history ?? path.replace(/\.json$/, '') + '-history.jsonl', JSON.stringify(entry) + '\n');
}
