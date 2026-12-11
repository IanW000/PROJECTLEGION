'use strict';

const fs = require('node:fs/promises');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { pathToFileURL } = require('node:url');

const edge = 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

async function withBrowser(run, root, page = path.join(__dirname, 'S1-showcase.html')) {
  const profile = await fs.mkdtemp(path.join(root, 'B3-edge-'));
  const browser = spawn(edge, [
    '--headless=new', '--no-first-run', '--disable-background-networking',
    '--disable-extensions', '--remote-debugging-port=0', '--user-data-dir=' + profile,
    pathToFileURL(page).href
  ], { stdio: 'ignore', windowsHide: true });
  let socket;
  try {
    let debuggerPort;
    for (let attempt = 0; attempt < 100 && !debuggerPort; attempt++) {
      try {
        debuggerPort = (await fs.readFile(path.join(profile, 'DevToolsActivePort'), 'utf8')).split(/\r?\n/)[0];
      } catch {
        await wait(100);
      }
    }
    if (!debuggerPort) throw Error('Edge did not open a DevTools port');
    const targets = await (await fetch('http://127.0.0.1:' + debuggerPort + '/json/list')).json();
    const target = targets.find(tab => tab.type === 'page' && tab.url === pathToFileURL(page).href);
    if (!target) throw Error('Replay page not found');
    socket = new WebSocket(target.webSocketDebuggerUrl);
    await new Promise((resolve, reject) => {
      socket.addEventListener('open', resolve, { once: true });
      socket.addEventListener('error', reject, { once: true });
    });
    let id = 0;
    function evaluate(expression) {
      const requestId = ++id;
      return new Promise((resolve, reject) => {
        const timeout = setTimeout(() => {
          socket.removeEventListener('message', receive);
          reject(Error('Edge evaluation timed out'));
        }, 60000);
        function receive(message) {
          const reply = JSON.parse(message.data);
          if (reply.id !== requestId) return;
          clearTimeout(timeout);
          socket.removeEventListener('message', receive);
          if (reply.error || reply.result.exceptionDetails) reject(Error(JSON.stringify(reply.error || reply.result.exceptionDetails)));
          else resolve(reply.result.result.value);
        }
        socket.addEventListener('message', receive);
        socket.send(JSON.stringify({
          id: requestId, method: 'Runtime.evaluate',
          params: { expression, awaitPromise: true, returnByValue: true }
        }));
      });
    }
    await run(evaluate);
  } finally {
    socket?.close();
    if (browser.exitCode === null) {
      const exited = new Promise(resolve => browser.once('exit', resolve));
      browser.kill();
      await Promise.race([exited, wait(3000)]);
    }
    await fs.rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 300 });
  }
}

function writePng(file, uri) {
  const bytes = Buffer.from(uri.split(',')[1], 'base64');
  if (bytes.readUInt32BE(16) !== 1920 || bytes.readUInt32BE(20) !== 1080) throw Error('Wrong PNG dimensions');
  return fs.writeFile(file, bytes);
}

async function capture() {
  if (!process.argv[2]) throw Error('Usage: node capture-b3.cjs <scratch-dir> [page.html]');
  const root = path.resolve(process.argv[2]);
  const page = process.argv[3] && path.resolve(process.argv[3]);
  const source = path.join(root, 'B3-source');
  await fs.mkdir(root, { recursive: true });
  await fs.mkdir(source);
  await withBrowser(async evaluate => {
    for (let index = 0; index <= 180; index++) {
      const uri = await evaluate('(() => { if (!trails.checked || vectors.checked) throw Error("Wrong display toggles"); jump(' +
        index + '); return canvas.toDataURL("image/png"); })()');
      await writePng(path.join(source, 'tick-' + String(index).padStart(3, '0') + '.png'), uri);
    }
  }, root, page);
  console.log('181 source frames captured');
}

if (require.main === module) capture().catch(error => { console.error(error); process.exitCode = 1; });
module.exports = { withBrowser, writePng };
