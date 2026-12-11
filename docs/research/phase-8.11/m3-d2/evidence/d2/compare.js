const fs=require('fs'), path=require('path');
const d=__dirname;
const output=process.argv[2];
if(!output)throw Error('Usage: node compare.js <new-output.json>');
function read(file) {
 const [head,...rows]=fs.readFileSync(file,'utf8').trim().split(/\r?\n/);
 const keys=head.split(',');
 return rows.map(line=>Object.fromEntries(line.split(',').map((v,i)=>[keys[i],v])));
}
const rows={};
for(const k of ['legacy','pure','coordinated','reverse-create','reverse-id','repeat']){
 const f=path.join(d,k+'-steps.csv');if(fs.existsSync(f))rows[k]=read(f);
}
function compare(a,b) {
 const keys=['startAx','startAy','startBx','startBy','preferredAx','preferredAy','preferredBx','preferredBy','resolvedAx','resolvedAy','resolvedBx','resolvedBy','candidateAx','candidateAy','candidateBx','candidateBy','applyAx','applyAy','applyBx','applyBy','correctionAx','correctionAy','correctionBx','correctionBy','endAx','endAy','endBx','endBy','minApply','minOverlap','outcome','progressA','progressB','passing','sideAx','sideAy','adjustedAx','adjustedAy','adjustedBx','adjustedBy','observedAx','observedAy','observedBx','observedBy'].filter(k=>k in a[0] && k in b[0]);
 return {steps:a.length, matching:a.filter((r,i)=>keys.every(k=>r[k]===b[i]?.[k])).length};
}
const results={};
if(rows.pure) results.pureVsPrior=compare(rows.pure,read(path.join(d,'../prior-m3c/orca-steps.csv')));
for(const variant of ['reverse-create','reverse-id','repeat'])if(rows.coordinated&&rows[variant])results[variant]=compare(rows.coordinated,rows[variant]);
for(const [key,rs] of Object.entries(rows)){
 const r=rs[0], end=rs.at(-1);
 results[key+'-intent']={first:r, release:rs.find(r=>r.passing!=='Active')?.step,
  releaseReason:rs.find(r=>r.passing!=='Active')?.passing,last:end};
}
fs.writeFileSync(output,JSON.stringify(results,null,2),{flag:'wx'});
for(const [k,v] of Object.entries(results))if(!k.endsWith('-intent'))console.log(k,v);
