import {test} from 'node:test';
import assert from 'node:assert/strict';
import {compare, markdown, promote, related, version} from './corpus.mjs';

const member = (file, n) => ({file, line: 1, project: file.startsWith('tests/') ? 'App.Tests' : 'App', symbol: 'M:' + n, rawHash: 'h' + n, name: n});
const pair = (id, grade, split, a, b) => ({id, repo: 'one', grade, split, reason: 'r', members: [a, b]});
const labels = [
  pair('P1', 2, 'development', member('src/A.cs', 'a'), member('src/B.cs', 'b')),
  pair('P2', 0, 'control', member('src/C.cs', 'c'), member('src/D.cs', 'd')),
  pair('P3', 1, 'control', member('src/D.cs', 'e'), member('tests/E.cs', 'f')),
  pair('P4', 0, 'control', member('tests/F.cs', 'g'), member('tests/G.cs', 'h')),
];
const run = (verdicts, normalizer = 'm1') => ({modelId: 'm', normalizer, rows: Object.entries(verdicts).map(([id, v]) => ({profile: 'default', id,
  members: labels.find(l => l.id === id).members, detected: v !== null, bestKind: v && 'GappedT3', review: v}))});

test('changes are listed by pair with their effect', () => {
  const r = compare(labels, run({P1: null, P2: null, P3: 'Extract', P4: 'Inspect'}), run({P1: 'Extract', P2: 'Inspect', P3: 'Inspect', P4: 'Inspect'}, 'm2'));
  assert.deepEqual(r.changes.map(c => [c.id, c.effect]), [['P1', 'лучше'], ['P2', 'хуже'], ['P3', 'лучше']]);
  const groups = Object.fromEntries(r.summary[0].groups.map(g => [g.name, g]));
  assert.deepEqual([groups['grade 2'].before.found, groups['grade 2'].after.found], [0, 1]);
  assert.deepEqual([groups.tests.before.total, groups.main.before.total], [1, 3]);
  assert.equal(groups.all.after.precision, 50);
  assert.match(markdown(r), /Лучше 2, хуже 1, нейтрально 0/);
});

test('runs over different data are refused', () => {
  const other = run({P1: null});
  other.rows[0].members = [member('src/A.cs', 'changed'), member('src/B.cs', 'b')];
  assert.throws(() => compare(labels, run({P1: null}), other), /на одной версии данных/);
});

test('a run over a part of the corpus is compared on that part', () => {
  const r = compare(labels, run({P1: null, P2: null}), run({P1: null}));
  assert.deepEqual([r.pairs, r.skipped, r.changes.length], [1, 1, 0]);
});

test('version depends on grades and splits, not on reasons', () => {
  assert.equal(version(labels), version(labels.map(l => ({...l, reason: 'other'})).reverse()));
  assert.notEqual(version(labels), version(labels.map(l => ({...l, grade: 0}))));
});

test('a used control pair takes its connected pairs along', () => {
  assert.deepEqual(related(labels, 'P2').sort(), ['P2', 'P3']);
  const {labels: next} = promote(labels, 'P2');
  assert.deepEqual(next.filter(l => l.split === 'control').map(l => l.id), ['P4']);
  assert.throws(() => promote(labels, 'P1'), /не из контрольной/);
  const snapshot = {P2: {units: [{shapeHashP: 's', canonicalHash: '1'}]}, P4: {units: [{shapeHashP: 's', canonicalHash: '2'}]}};
  assert.deepEqual(related(labels, 'P4', snapshot).sort(), ['P2', 'P3', 'P4']);
});
