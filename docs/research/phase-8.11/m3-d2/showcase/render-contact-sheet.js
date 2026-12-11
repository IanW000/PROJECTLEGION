const fs = require("node:fs");
const path = require("node:path");
const [archive,output] = process.argv.slice(2);
const ticks=[36,79,180];
const modes=["legacy","pure","coordinated"];
const titles=["Legacy: Progress, unsafe","Pure ORCA: Safe, stalled","Passing Intent + ORCA: Safe passage"];
function read(mode) {
  const [header,...lines]=fs.readFileSync(path.join(archive,mode+"-steps.csv"),"utf8").trim().split(/\r?\n/);
  const keys=header.split(",");
  const rows=lines.map(l=>Object.fromEntries(l.split(",").map((v,i)=>[keys[i],Number(v)])));
  if(rows.length!==180 || rows.some((r,i)=>r.step!==i+1))throw Error("Invalid archive");
  return rows;
}
let svg='<svg xmlns="http://www.w3.org/2000/svg" width="1260" height="690" viewBox="0 0 1260 690"><rect width="1260" height="690" fill="#101821"/>';
const label=(x,y,s,size=16,color="#e9eff5")=>{
  svg+='<text x="'+x+'" y="'+y+'" font-family="Segoe UI, sans-serif" font-size="'+size+'" fill="'+color+'">'+s+'</text>';
};
label(30,45,"S1 / Three outcomes from the same start",32);
label(32,77,"Replayed ECS test evidence   |   30 Hz   |   0.70 m separation (2e-5 m tolerance)   |   2.50 m progress each",17,"#aabccc");
ticks.forEach((t,j)=>label(325+j*305,135,"Tick "+t,21));
modes.forEach((mode,i)=>{
  const rows=read(mode), y=160+162*i;
  if(i===2){label(29,y+34,"Passing Intent + ORCA",18);label(29,y+58,"Safe passage",18);}
  else label(29,y+34,titles[i],18);
  ticks.forEach((tick,j)=>{
    const r=rows[tick-1],x=315+j*305;
    const unsafe=rows.slice(0,tick).some(s=>Math.min(s.minApply,s.minOverlap)<.69998);
    const passed=r.progressA>=2.5&&r.progressB>=2.5;
    svg+='<rect x="'+x+'" y="'+y+'" width="292" height="144" rx="8" fill="#1b2937"/><path d="M'+(x+12)+' '+(y+63)+'h268" stroke="#52687b"/>';
    for(const side of ["A","B"]){
      const cx=x+146+(r["end"+side+"x"]-5.5)*24,cy=y+63+(6.5-r["end"+side+"y"])*24;
      svg+='<circle cx="'+cx+'" cy="'+cy+'" r="8.4" fill="'+(side==="A"?"#6cb8ff":"#ffa76c")+'"/>';
    }
    label(x+12,y+107,unsafe?"Unsafe recorded":passed?"Safe passage":"Safe so far",17,unsafe?"#ff7474":"#80e0a2");
    label(x+12,y+130,"A "+r.progressA.toFixed(2)+" m    B "+r.progressB.toFixed(2)+" m",16);
  });
});
fs.writeFileSync(output,svg+"</svg>","utf8");
