// node tests/Releases/compare.mjs <labels.json> <before.json> <after.json> [--pairs pairs.json] [--out report.md] [--fail-on-worse]
import {readFileSync, writeFileSync} from 'node:fs';
import {parseArgs} from 'node:util';
import {compare, markdown} from './corpus.mjs';

const {positionals, values} = parseArgs({allowPositionals: true,
  options: {pairs: {type: 'string'}, out: {type: 'string'}, 'fail-on-worse': {type: 'boolean'}}});
if (positionals.length !== 3) {
  console.error('Нужны три файла: разметка, результаты до, результаты после.');
  process.exit(3);
}
const read = path => JSON.parse(readFileSync(path, 'utf8'));
const [labels, before, after] = positionals.map(read);
const result = compare(labels, before, after, values.pairs ? read(values.pairs) : undefined);
const text = markdown(result);
if (values.out) writeFileSync(values.out, text);
else console.log(text);
const worse = result.changes.filter(c => c.effect === 'хуже').length;
console.error(`Изменилось ${result.changes.length} решений, хуже ${worse}.`);
if (values['fail-on-worse'] && worse > 0) process.exit(1);
