import { spawn, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';

const root = dirname(dirname(fileURLToPath(import.meta.url)));
const wrangler = join(root, 'node_modules/wrangler/bin/wrangler.js');
const sha = text => createHash('sha256').update(text).digest('hex');

// Starts the service locally with a disposable database and one linked store.
export async function startService(port = 20000 + Math.floor(Math.random() * 20000)) {
  const state = mkdtempSync(join(tmpdir(), 'vigia-live-'));
  const sql = join(state, 'schema.sql');
  writeFileSync(sql, ['schema.sql', 'migrations/002-invite-codes.sql', 'migrations/003-event-thumbnails.sql', 'migrations/004-android-thumbnails.sql',
    'migrations/005-directional-counting.sql', 'migrations/006-arrival-group-size.sql'].map(file => readFileSync(join(root, file), 'utf8')).join('\n'));
  const env = { ...process.env, WRANGLER_SEND_METRICS: 'false', CI: '1' };
  const seeded = spawnSync(process.execPath, [wrangler, 'd1', 'execute', 'vigia-local', '--local', '--persist-to', state, '--file', sql], { cwd: root, env, encoding: 'utf8' });
  if (seeded.status !== 0) throw new Error(seeded.stdout + seeded.stderr);
  const enroll = 'b'.repeat(64), writer = 'a'.repeat(64), reader = sha('read:' + writer);
  const child = spawn(process.execPath, [wrangler, 'dev', '--local', '--ip', '127.0.0.1', '--port', String(port), '--inspector-port', String(port + 1),
    '--persist-to', state, '--var', 'ENROLL_KEY:' + enroll, '--show-interactive-dev-session=false'], { cwd: root, env, stdio: ['ignore', 'pipe', 'pipe'] });
  let log = '';
  child.stdout.on('data', data => log += data); child.stderr.on('data', data => log += data);
  const origin = `http://127.0.0.1:${port}/api/`;
  const post = (path, token, data, extra) => fetch(origin + path, { method: 'POST', body: data ? JSON.stringify(data) : undefined,
    headers: { ...(token && { Authorization: 'Bearer ' + token }), 'Content-Type': 'application/json', ...extra } });
  let ready = false;
  for (let i = 0; i < 80 && !ready; i++) {
    await new Promise(done => setTimeout(done, 500));
    ready = await post('activate', writer, null, { 'X-Vigia-Enrollment': enroll }).then(r => r.ok, () => false);
  }
  const stop = async () => {
    const gone = new Promise(done => child.once('exit', done));
    child.kill();
    await Promise.race([gone, new Promise(done => setTimeout(done, 3000))]);
    try { rmSync(state, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }); } catch { /* temporary folder */ }
  };
  if (!ready) { await stop(); throw new Error('O serviço local não iniciou.\n' + log); }
  const password = 'loja-de-teste';
  await post('password', writer, { password });
  const { token: viewer } = await (await post('login', null, { password })).json();
  return { port, post, password, writer, reader, viewer, stop, log: () => log, connect: (path, token) => connect(`ws://127.0.0.1:${port}/api/live/${path}`, token) };
}

function connect(url, token) {
  const socket = new WebSocket(url, { headers: token ? { Authorization: 'Bearer ' + token } : {} });
  socket.binaryType = 'arraybuffer';
  const queue = [], waiting = [];
  socket.onmessage = ({ data }) => waiting.length ? waiting.shift()(data) : queue.push(data);
  const raw = () => queue.length ? Promise.resolve(queue.shift()) : new Promise((done, fail) => {
    const timer = setTimeout(() => fail(new Error('Nenhuma mensagem em 5 s.')), 5000);
    waiting.push(data => { clearTimeout(timer); done(data); });
  });
  const api = {
    raw, send: data => socket.send(data), close: () => socket.close(),
    text: async () => JSON.parse(await raw()),
    binary: async () => { const data = await raw(); if (typeof data === 'string') throw new Error('Imagem esperada: ' + data); return data; },
    quiet: async () => { await new Promise(done => setTimeout(done, 300)); return queue.length === 0; }
  };
  return new Promise((done, fail) => { socket.onopen = () => done(api); socket.onerror = () => fail(new Error('Conexão recusada.')); });
}
