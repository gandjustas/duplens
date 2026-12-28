import {independent,traversals,chains} from './independent.mjs';
import { mkdirSync, writeFileSync } from 'node:fs';
const dir = 'artifacts/quality';
mkdirSync(dir, {recursive:true});
writeFileSync(dir+'/Corpus.csproj','<Project Sdk="Microsoft.NET.Sdk" />\n');
const cases = [];
let source = 'namespace Benchmark;\n';
const updates = [
  's += x;', 's *= x;', 's = Math.Max(s, x);', 's = Math.Min(s, x);',
  's += x * x;', 's += Math.Abs(x);', 's += x % 7;', 's += 1;',
  's += Math.Clamp(x, 2, 20);', 's += (x - 3) * (x - 3);'
];
const filters = ['x > 0','x < 100','x % 2 == 0','x != 5','x >= 4'];
for (let i=0;i<50;i++) {
  const type=['int','long','decimal','double','float'][Math.floor(i/10)];
  const op=i%10, update=updates[op], condition=filters[(op+Math.floor(i/10))%5];
  const initial=op===1?1:op===2?-1000:op===3?1000:0;
  const seed='Seed'+String(i).padStart(2,'0');
  const step='if (!('+condition+')) continue; '+update;
  const loop='foreach (var x in data) { '+step+' }';
  const base=type+' s = '+initial+'; '+loop+' return s;';
  const indexLoop='for (int j=0; j<data.Length; j++) { var x=data[j]; '+step+' }';
  const variants={
    A:base, B:base, R:base, V:base,
    L:base.replace(condition,condition.replace(/\d+/,n=>String(+n+2))),
    M:base.replace('s = '+initial+';', 's = '+(initial+2)+';'),
    G:base.replace(loop,'if (data.Length == 0) return s; '+loop),
    H:base.replace(update,'var value = x; '+update.replace(/\bx\b/g,'value')),
    I:base.replace('return s;', 'var result = s; return result;'),
    J:base.replace(loop,indexLoop),
    K:base.replace(loop,'int j=0; while(j<data.Length) { var x=data[j++]; if ('+condition+') { '+update+' } }'),
    Q:base.replace(loop,'foreach(var x in data.Where(item => '+condition.replace(/\bx\b/g,'item')+')) { '+update+' }'),
    N:base.replace(update,updates[(op+1)%10]),
    O:base.replace('!('+condition+')','('+condition+')'),
    P:base.replace('return s;', 'return -s;'),
    S:base.replace('return s;', 'Array.Clear(data); return s;'),
    T:base.replace('continue;', 'break;')
  };
  for (const [id,body] of Object.entries(variants)) {
    const method=id==='B'?'A':id;
    let code='internal static '+type+' '+method+'('+type+'[] data) { '+body+' }';
    if(id==='V') code=code.replace(/\bx\b/g,'entry');
    if(id==='R') code=code.replace(/\bx\b/g,'amount').replace(/\bs\b/g,'acc').replace(/\bdata\b/g,'values');
    source+='internal static class '+seed+id+' { '+code+' }\n';
  }
  function add(kind, ids, pairs, extract='', before='', block=false) {
    cases.push({seed,kind,ids,pairs,extract,before,block});
  }
  add('T1','AB','AB','AB');
  add('T2','AR','AR','AR'); add('T2','AV','AV','AV');
  for(const id of 'LM') add('T2p','A'+id,'A'+id);
  for(const id of 'GHI') add('T3','A'+id,'A'+id);
  for(const id of 'JKQ') add('T4','A'+id,'A'+id);
  for(const id of 'NOPST') add('Negative','A'+id,'');
  add('Group','ABN','AB','AB');
  const ci=[['AB','',true],['ABR','AB',true],['AB','ABR',false],['ABG','AB',false],['AB','AB',false]][(op+Math.floor(i/10))%5];
  add('CI',ci[0],'','',ci[1],ci[2]);
}
if(cases.length!==900) throw Error('case count');

// Keep executable label checks outside the scanned project.
const checkDir = 'artifacts/quality-checks';
mkdirSync(checkDir, {recursive:true});
writeFileSync(checkDir+'/Checks.csproj',`<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>
  <ItemGroup><Compile Include="../quality/Independent.cs" /></ItemGroup>
</Project>\n`);
let methods='namespace Benchmark;\n', checks='// Each call gets fresh input, including mutable arrays.\n#pragma warning disable CA1861\nusing Benchmark;\n';
methods+=`internal sealed record Invoice(string Customer, decimal Amount, decimal Discount, int Due, bool Paid)
{
    internal static List<Invoice> Sample() => new() { new("a",10.55m,1m,3,false), new("b",7m,2m,9,true), new("a",20.25m,0m,4,false), new("c",1m,30m,1,true) };
}
`;
for(const [kind,set] of [['Independent',independent],['Traversal',traversals],['Chain',chains]])
for(const [seed,positive,type,args,inputs,left,right] of set){
  for(const [id,body] of [['A',left],['B',right]])
    methods+='internal static class '+seed+id+' { internal static '+type+' Run('+args+') { '+body+' } }\n';
  if(!inputs.length) throw Error(seed);
  for(const input of inputs)
    checks+=`if (Equals(${seed}A.Run(${input}), ${seed}B.Run(${input})) != ${positive}) throw new InvalidOperationException("${seed}");\n`;
  cases.push({seed,kind,ids:'AB',pairs:positive?'AB':'',extract:'',before:'',block:false});
}
writeFileSync(dir+'/Independent.cs',methods);
writeFileSync(checkDir+'/Program.cs',checks);
writeFileSync(dir+'/Cases.cs',source);
writeFileSync(dir+'/labels.json',JSON.stringify(cases,null,2));
