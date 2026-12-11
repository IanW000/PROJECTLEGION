'use strict';

const fs = require('node:fs');
const path = require('node:path');

const archive = path.resolve(__dirname, '../evidence/d2');
const modes = ['legacy', 'pure', 'coordinated'];
const total = 180;
const radius = .35;
const safetyLimit = 2 * radius - 2e-5;
const passage = 2.5;
const agents = ['A', 'B'];

function read(mode) {
  const [header, ...lines] = fs.readFileSync(path.join(archive, mode + '-steps.csv'), 'utf8').trim().split(/\r?\n/);
  const keys = header.split(',');
  if (lines.length !== total || new Set(keys).size !== keys.length) throw Error(mode + ': invalid CSV shape');
  let firstUnsafe = null;
  let firstPassage = null;
  const frames = lines.map((line, index) => {
    const cells = line.split(',');
    const tick = index + 1;
    const row = Object.fromEntries(keys.map((key, i) => [key, cells[i]]));
    const number = key => {
      if (!row[key]?.trim() || !Number.isFinite(Number(row[key]))) throw Error(mode + ': invalid ' + key + ' at ' + tick);
      return Number(row[key]);
    };
    const vector = key => [number(key + 'x'), number(key + 'y')];
    if (cells.length !== keys.length || number('step') !== tick || number('idA') !== 1 || number('idB') !== 2) {
      throw Error(mode + ': step or agent identity mismatch at ' + tick);
    }
    if (mode === 'coordinated' && !['Active', 'Crossed'].includes(row.passing)) throw Error('Unexpected passing state');
    const separation = Math.min(number('minApply'), number('minOverlap'));
    if (separation < 0) throw Error(mode + ': invalid separation');
    const progress = agents.map(agent => number('progress' + agent));
    const unsafeNow = separation < safetyLimit;
    if (unsafeNow && firstUnsafe === null) firstUnsafe = tick;
    if (progress.every(value => value >= passage) && firstPassage === null) firstPassage = tick;
    return {
      start: agents.map(agent => vector('start' + agent)),
      positions: agents.map(agent => vector('end' + agent)),
      raw: agents.map(agent => vector('preferred' + agent)),
      ...(mode === 'coordinated' ? { adjusted: agents.map(agent => vector('adjusted' + agent)), passing: row.passing } : {}),
      ...(mode !== 'legacy' && row.solved === 'True' ? { resolved: agents.map(agent => vector('resolved' + agent)) } : {}),
      separation, progress, unsafeNow, firstUnsafe, firstPassage
    };
  });
  return [{ positions: frames[0].start, progress: [0, 0], firstUnsafe: null, firstPassage: null }, ...frames];
}

const tracks = modes.map(read);
const finals = tracks.map(track => track[total]);
if (new Set(tracks.map(track => JSON.stringify(track[0].positions))).size !== 1 ||
    !tracks[0][36].unsafeNow || finals[0].firstUnsafe !== 36 || finals[0].firstPassage !== 81 ||
    finals[1].firstUnsafe !== null || finals[1].firstPassage !== null ||
    finals[2].firstUnsafe !== null || finals[2].firstPassage !== 79 ||
    tracks[2][1].passing !== 'Active' || tracks[2][61].passing !== 'Active' || tracks[2][62].passing !== 'Crossed') {
  throw Error('Archived S1 markers do not match reviewed evidence');
}
const positions = tracks.flatMap(track => track.flatMap(frame => frame.positions));
const bounds = [0, 1].map(axis => [
  Math.min(...positions.map(point => point[axis])),
  Math.max(...positions.map(point => point[axis]))
]);
const evidence = { tracks, bounds, total, radius, passage };
if (!process.argv[2]) throw Error('Usage: node render-s1-showcase.cjs <new-output.html>');
const output = path.resolve(process.argv[2]);

fs.writeFileSync(output, '<!doctype html>' + String.raw`
<html lang="en">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>PROJECT LEGION — S1 Evidence Replay</title>
<style>
  body { margin: 0; background: #0b1016; color: #edf4fc; font: 16px system-ui, sans-serif; color-scheme: dark; }
  main { max-width: 1920px; margin: auto; }
  canvas { display: block; width: 100%; height: auto; }
  nav { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; padding: 12px 20px; }
  button { padding: 6px 12px; font: inherit; }
  input[type=range] { flex: 1 1 180px; }
  pre { display: none; }
</style>
<main>
<canvas id="frame" width="1920" height="1080" aria-label="Three synchronized S1 trajectory panels"></canvas>
<nav aria-label="Replay controls">
  <button id="play">Play 0.25×</button><button id="reset">Reset</button>
  <label for="tick">Tick</label><input type="range" id="tick" min="0" max="180" value="0">
  <output id="current" for="tick">0 / 180</output>
  <button data-tick="0">0</button><button data-tick="36">36</button><button data-tick="62">62</button>
  <button data-tick="79">79</button><button data-tick="180">180</button>
  <label><input id="trails" type="checkbox" checked> Trails</label>
  <label><input id="vectors" type="checkbox"> Velocity arrows</label>
  <button id="export">Export 1920×1080 PNG</button>
</nav>
</main>
<script id="evidence" type="application/json">` + JSON.stringify(evidence) + String.raw`</script>
<script>
'use strict';
const { tracks, bounds, total, radius, passage } = JSON.parse(document.querySelector('#evidence').textContent);
const canvas = document.querySelector('#frame');
const ctx = canvas.getContext('2d');
const slider = document.querySelector('#tick');
const play = document.querySelector('#play');
const trails = document.querySelector('#trails');
const vectors = document.querySelector('#vectors');
const names = ['Legacy ECS', 'Pure ORCA ECS', 'Passing Intent + ORCA ECS'];
const colors = ['#6cb8ff', '#ffa76c'];
const width = 584, gap = 24, left = 60;
const margin = .45;
const scale = Math.min((width - 48) / (bounds[0][1] - bounds[0][0] + 2 * (radius + margin)),
  314 / (bounds[1][1] - bounds[1][0] + 2 * (radius + margin)));
const center = bounds.map(([low, high]) => (low + high) / 2);
let tick = 0, request = null;

function box(x, y, w, h, fill) {
  ctx.fillStyle = fill;
  ctx.fillRect(x, y, w, h);
}

function text(value, x, y, size, fill = '#edf4fc', weight = 500) {
  ctx.font = weight + ' ' + size + 'px system-ui, sans-serif';
  ctx.fillStyle = fill;
  ctx.fillText(value, x, y);
}

function line(x1, y1, x2, y2, color, width = 1) {
  ctx.beginPath();
  ctx.moveTo(x1, y1);
  ctx.lineTo(x2, y2);
  ctx.strokeStyle = color;
  ctx.lineWidth = width;
  ctx.stroke();
}

function arrow(x, y, dx, dy, color) {
  if (Math.hypot(dx, dy) < 1) return;
  const angle = Math.atan2(dy, dx);
  const endX = x + dx, endY = y + dy;
  line(x, y, endX, endY, color, 3);
  for (const wing of [-.5, .5]) line(endX, endY, endX - 8 * Math.cos(angle + wing), endY - 8 * Math.sin(angle + wing), color, 3);
}

function drawTrails(track, screen) {
  for (let agent = 0; agent < colors.length; agent++) {
    ctx.beginPath();
    ctx.moveTo(...screen(track[0].positions[agent]));
    for (let sample = 1; sample <= tick; sample++) {
      ctx.lineTo(...screen(track[sample].positions[agent]));
    }
    ctx.strokeStyle = colors[agent] + '80';
    ctx.lineWidth = 2;
    ctx.stroke();
  }
}

function panel(frame, index) {
  const x = left + index * (width + gap);
  const screen = ([worldX, worldY]) => [x + width / 2 + (worldX - center[0]) * scale, 524 - (worldY - center[1]) * scale];
  const red = '#ff878b', amber = '#ffca76', green = '#88e7ad', muted = '#a5b7cb';
  const hasViolation = frame.firstUnsafe !== null;
  const passed = frame.firstPassage !== null;
  const final = tick === total;
  let status = frame.unsafeNow ? 'UNSAFE NOW' : hasViolation ? 'SAFETY VIOLATION RECORDED' :
    passed ? 'SAFE PASSAGE' : tick ? 'SAFE SO FAR' : 'READY';
  let summary = '';
  if (final) {
    if (hasViolation) {
      status = 'UNSAFE';
      summary = passed ? 'Progress achieved; continuous safety violated' : 'Continuous safety violated';
    } else if (passed) {
      summary = 'Both agents passed at tick ' + frame.firstPassage;
    } else {
      status = 'PASSAGE NOT REACHED';
      summary = 'Separation safe; insufficient progress';
    }
  }
  const highlight = frame.firstUnsafe !== null ? red : frame.firstPassage !== null ? green : tick === total ? amber : muted;
  box(x, 214, width, 696, '#131f2c');
  box(x, 214, width, 4, highlight);
  text(names[index], x + 26, 269, 32, '#edf4fc', 700);
  text(status, x + 26, 315, 24, highlight, 750);
  if (summary) text(summary, x + 26, 345, 21, muted);
  box(x + 16, 361, width - 32, 326, '#0c1721');
  const axisY = screen([0, tracks[0][0].positions[0][1]])[1];
  line(x + 27, axisY, x + width - 27, axisY, '#435a70', 2);
  if (trails.checked && tick) drawTrails(tracks[index], screen);
  frame.positions.forEach((position, agent) => {
    const [px, py] = screen(position);
    ctx.beginPath();
    ctx.arc(px, py, radius * scale, 0, 2 * Math.PI);
    ctx.fillStyle = colors[agent] + '55';
    ctx.fill();
    ctx.strokeStyle = frame.unsafeNow ? red : colors[agent];
    ctx.lineWidth = 3;
    ctx.stroke();
    text(agent ? 'B' : 'A', px - 6, py + 6, 17, '#fff', 750);
  });
  if (vectors.checked && tick) {
    for (const [key, color] of [['raw', '#f6cf75'], ['adjusted', '#69ddfa'], ['resolved', '#91e9a2']]) {
      frame[key]?.forEach(([vx, vy], agent) => {
        const [px, py] = screen(frame.start[agent]);
        arrow(px, py, vx * scale * .85, -vy * scale * .85, color);
      });
    }
  }
  text('DIRECTIONAL PROGRESS', x + 26, 732, 17, muted, 700);
  frame.progress.forEach((value, i) => {
    const display = value.toFixed(2) + ' m' + (value >= passage ? ' ✓' : '');
    text((i ? 'B  ' : 'A  ') + display, x + 26 + i * 249, 778, 28, colors[i], 650);
  });
  const detail = !tick ? 'Same start · zero actual initial velocity' :
    'Step minimum  ' + frame.separation.toFixed(3) + ' m' +
      (frame.firstUnsafe !== null ? '    ·    First violation  ' + frame.firstUnsafe : '');
  text(detail, x + 26, 832, 21, muted);
  if (frame.passing) {
    text(frame.passing === 'Active' ? 'Passing intent active · since tick 1' : 'Passing intent released · tick 62', x + 26, 872, 21, muted);
  } else if (frame.firstPassage !== null) {
    text('Both reached the progress gate · tick ' + frame.firstPassage, x + 26, 872, 21, muted);
  }
}

function render() {
  slider.value = tick;
  document.querySelector('#current').value = tick + ' / ' + total;
  box(0, 0, 1920, 1080, '#0b1016');
  text('PROJECT LEGION  ·  UNITY DOTS / BURST', 60, 54, 21, '#a5b7cb', 750);
  text('COLLISION AVOIDANCE ≠ COORDINATION', 60, 123, 57, '#edf4fc', 800);
  text('0.70 m combined radius  ·  2e-5 m safety tolerance  ·  2.50 m directional progress per agent', 60, 173, 23, '#b9cce0');
  text('TICK ' + String(tick).padStart(3, '0') + ' / 180', 1582, 123, 28, '#edf4fc', 750);
  text('30 Hz evidence', 1582, 166, 21, '#a5b7cb');
  tracks.forEach((track, index) => panel(track[tick], index));
  box(60, 944, 1800, 4, '#283d50');
  box(60, 944, 1800 * tick / total, 4, '#90b9dc');
  for (const [step, caption] of [[36, '36  Legacy violation'], [62, '62  Intent release'], [79, '79  Safe passage']]) {
    const x = 60 + 1800 * step / total;
    line(x, 940, x, 954, '#a5b7cb', 2);
    if (tick >= step) text(caption, x, 983, 17, '#a5b7cb');
  }
  text('Replayed ECS test evidence', 60, 1037, 23, '#b9cce0', 650);
  if (vectors.checked) {
    text('Pre-Apply vectors', 1070, 1037, 20, '#a5b7cb');
    text('Raw preferred', 1255, 1037, 20, '#f6cf75');
    text('Adjusted preferred', 1424, 1037, 20, '#69ddfa');
    text('ORCA resolved', 1655, 1037, 20, '#91e9a2');
  }
}

function pause() {
  if (request !== null) cancelAnimationFrame(request);
  request = null;
  play.textContent = 'Play 0.25×';
}

function jump(value) {
  pause();
  tick = value;
  render();
}

play.onclick = () => {
  if (request !== null) return pause();
  if (tick === total) jump(0);
  const start = performance.now(), from = tick;
  play.textContent = 'Pause';
  function step(now) {
    const next = Math.min(total, from + Math.max(0, Math.floor((now - start) * 30 * .25 / 1000)));
    if (next !== tick) {
      tick = next;
      render();
    }
    if (tick === total) pause();
    else request = requestAnimationFrame(step);
  }
  request = requestAnimationFrame(step);
};
document.querySelector('#reset').onclick = () => jump(0);
slider.oninput = () => jump(Number(slider.value));
document.querySelectorAll('[data-tick]').forEach(button => {
  button.onclick = () => jump(Number(button.dataset.tick));
});
trails.onchange = vectors.onchange = render;
document.querySelector('#export').onclick = () => {
  const exportTick = tick;
  canvas.toBlob(blob => {
    if (!blob) return;
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = 'S1-showcase-tick-' + String(exportTick).padStart(3, '0') + '.png';
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }, 'image/png');
};
render();

// Optional browser automation hook. It exports the same Canvas used by the controls.
if (new URLSearchParams(location.search).has('qa')) {
  const capture = document.createElement('pre');
  capture.id = 'qa-export';
  const lateralDeviation = frame => Math.max(...frame.positions.map((position, agent) =>
    Math.abs(position[1] - tracks[2][0].positions[agent][1])));
  const lateralPeak = tracks[2].reduce((peak, frame, index, track) =>
    frame.passing === 'Active' && lateralDeviation(frame) > lateralDeviation(track[peak]) ? index : peak, 0);
  const frames = [...new Set([0, 36, 62, 79, 180, lateralPeak])].map(value => {
    const button = document.querySelector('[data-tick="' + value + '"]');
    if (button) button.click();
    else {
      slider.value = value;
      slider.dispatchEvent(new Event('input'));
    }
    return [value, canvas.toDataURL('image/png')];
  });
  jump(36);
  trails.click();
  const withoutTrails = canvas.toDataURL('image/png');
  trails.click();
  vectors.click();
  capture.textContent = JSON.stringify({
    scale, bounds, lateralPeak, trailToggleChangesCanvas: withoutTrails !== frames[1][1],
    frames,
    technical: canvas.toDataURL('image/png')
  });
  document.body.append(capture);
}
</script>
`, { encoding: 'utf8', flag: 'wx' });
console.log(output, JSON.stringify(bounds));
