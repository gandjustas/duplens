import {readFileSync,writeFileSync} from 'node:fs';
import assert from 'node:assert/strict';
const dir='artifacts/quality/';
const read=name=>JSON.parse(readFileSync(dir+name+'.json','utf8'));
const labels=read('labels');
assert.equal(labels.length,976);
assert.equal(new Set(labels.map(x=>[x.seed,x.kind,x.ids].join('/'))).size,976);
const summary={}, csv=['profile,seed,kind,ids,expected,actual,expectedExtract,actualExtract,expectedBlock,actualBlock'];
function matrix(){return {tp:0,fp:0,tn:0,fn:0}}
function add(m,truth,found){m[truth?(found?'tp':'fn'):(found?'fp':'tn')]++}
function pct(n,d){return d?+(100*n/d).toFixed(2):null}
function score(m){
  const {tp,fp,fn}=m;
  return {...m,precision:pct(tp,tp+fp),recall:pct(tp,tp+fn),f1:pct(2*tp,2*tp+fp+fn)};
}
for(const profile of ['strict','default','lenient']){
  const rows=read('results-'+profile);
  assert.deepEqual(rows.map(x=>x.item),labels);
  const original=matrix(), pairs=matrix(), extraction=matrix(), ci=matrix(), byKind={}, errors={};
  let exactGroups=0,t4Added=0,t4False=0;
  for(const {item:x,edges,extract,block} of rows){
    const hits=new Set(edges.map(e=>e.pair));
    csv.push([profile,x.seed,x.kind,x.ids,x.pairs,edges.map(e=>e.pair+':'+e.kind).join('|'),x.extract,extract.join('|'),x.kind==='CI'?x.block:'',x.kind==='CI'?block:''].join(','));
    if(x.kind==='CI'){add(ci,x.block,block);continue}
    const m=byKind[x.kind]??=matrix();
    if(x.kind==='Group'&&hits.size===1&&hits.has(x.pairs))exactGroups++;
    for(let i=0;i<x.ids.length;i++)for(let j=i+1;j<x.ids.length;j++){
      const pair=x.ids[i]+x.ids[j], truth=x.pairs===pair;
      // Traversal pairs are scored apart: the other numbers stay comparable with earlier versions.
      const own=x.kind==='Traversal'||x.kind==='Chain', separate=own||x.kind==='Independent';
      add(m,truth,hits.has(pair)); if(!own) add(pairs,truth,hits.has(pair));
      if(!separate) add(original,truth,hits.has(pair));
      if(!separate) add(extraction,x.extract===pair,extract.includes(pair));
      if(truth!==hits.has(pair)){
        const key=separate?x.seed:x.ids;
        errors[key]=(errors[key]??0)+1;
      }
      if(edges.some(e=>e.pair===pair&&e.kind==='SemanticT4')){
        if(!truth)t4False++;
        else if(x.kind==='T4')t4Added++;
      }
    }
  }
  assert.equal(Object.values(pairs).reduce((a,b)=>a+b),982);
  assert.equal(byKind.Independent.tp+byKind.Independent.fn,16);
  assert.equal(byKind.Independent.tn+byKind.Independent.fp,16);
  assert.equal(byKind.Traversal.tp+byKind.Traversal.fn,10);
  assert.equal(byKind.Chain.tp+byKind.Chain.fn,12);
  summary[profile]={original:score(original),pairs:score(pairs),extraction:score(extraction),ci:score(ci),exactGroups,t4Added,t4False,
    byKind:Object.fromEntries(Object.entries(byKind).map(([k,v])=>[k,score(v)])),errors};
}
writeFileSync(dir+'metrics.json',JSON.stringify(summary,null,2));
writeFileSync(dir+'cases.csv',csv.join('\n')+'\n');
const report = ['# DupLens · 932 синтетических сценариев',
  'Модель qwen3-embedding:0.6b, 256 измерений. Для каждого профиля проверено 982 пары и 50 переходов CI.',
  '', '| Профиль | Precision, % | Recall, % | F1, % | TP | FP | FN | TN |',
  '|---|---:|---:|---:|---:|---:|---:|---:|'];
for (const [p,{pairs:m}] of Object.entries(summary))
  report.push([p,m.precision,m.recall,m.f1,m.tp,m.fp,m.fn,m.tn].join(' | '));
for(const [title,select] of [['Исходные 900 сценариев',m=>m.original],['32 независимые пары',m=>m.byKind.Independent],['20 пар с обходами коллекций',m=>m.byKind.Traversal],['24 пары «цикл и LINQ»',m=>m.byKind.Chain]]){
  report.push('', '## '+title, '',report[3],report[4]);
  for(const [p,value] of Object.entries(summary)){
    const m=select(value);
    report.push([p,m.precision,m.recall,m.f1,m.tp,m.fp,m.fn,m.tn].join(' | '));
  }
}
report.push('', '## Исходные группы и CI', '', '| Профиль | T3 / 150 | T4 / 150 | Из них на этапе T4 | Ложные пары / 250 отрицательных | Верные группы / 50 | Блокировки CI / 20 ожидаемых | Ложные блокировки / 30 |',
  '|---|---:|---:|---:|---:|---:|---:|---:|');
for (const [p,m] of Object.entries(summary))
  report.push([p,m.byKind.T3.tp,m.byKind.T4.tp,m.t4Added,m.byKind.Negative.fp,m.exactGroups,m.ci.tp,m.ci.fp].join(' | '));
report.push('', 'В разметке изменение поведения при сходном каркасе считается отрицательным примером. Ожидаемые блокировки включают короткие точные копии. Исходный набор использует 50 основ. Дополнительные 32 пары написаны отдельно.',
  '', '[Методика](../../tests/Quality/README.md) · [Все метрики](metrics.json) · [По сценариям](cases.csv)');
writeFileSync(dir+'comparison.md',report.join('\n')+'\n');
for(const [p,v] of Object.entries(summary)){
  console.log(p,JSON.stringify(v));
}

