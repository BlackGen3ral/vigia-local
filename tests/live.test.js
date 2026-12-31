import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startService } from './live-service.mjs';

const jpeg = (camera, size = 2000) => { const data = new Uint8Array(size); data[0] = camera; data[1] = 0xff; data[2] = 0xd8; return data; };

// Runs the real Worker, D1 and Durable Object on this machine; never contacts the live service.
test('live pictures reach only authorized phones, only while they watch', { timeout: 90000 }, async () => {
  const service = await startService();
  try {
    await assert.rejects(service.connect('watch', 'c'.repeat(64)), 'unknown stores are refused');
    await assert.rejects(service.connect('watch?camera=1', null), 'a token is required');
    await assert.rejects(service.connect('host', service.viewer), 'an invited phone cannot pose as the shop');
    await assert.rejects(service.connect('host', service.reader), 'a reader cannot pose as the shop');

    const early = await service.connect('watch?camera=1', service.viewer);
    assert.deepEqual(await early.text(), { online: false, cameras: [], camera: 1 });

    const host = await service.connect('host', service.writer);
    assert.deepEqual(await host.text(), { watch: [], viewers: 1 }, 'nothing is requested before cameras are shared');
    host.send(JSON.stringify({ cameras: [{ id: 1, name: 'Entrada da loja' }, { id: 4, name: 'Área externa' }] }));
    assert.deepEqual(await host.text(), { watch: [1], viewers: 1 });
    const state = await early.text();
    assert.equal(state.online, true);
    assert.deepEqual(state.cameras.map(item => item.id), [1, 4]);

    host.send(jpeg(1));
    assert.equal(await host.raw(), 'ok');
    assert.deepEqual(new Uint8Array(await early.binary()), jpeg(1));

    // Without confirmations only three pictures travel; the rest are skipped, not queued.
    for (let i = 0; i < 10; i++) { host.send(jpeg(1)); assert.equal(await host.raw(), 'ok'); }
    await early.binary(); await early.binary();
    assert.equal(await early.quiet(), true);
    for (let i = 0; i < 3; i++) early.send('ok');
    await new Promise(done => setTimeout(done, 200));
    host.send(jpeg(1)); await host.raw();
    assert.equal((await early.binary()).byteLength, 2000, 'flow resumes after confirmations');

    // A phone waiting for notices hears about them at once, when they can already be fetched, and never asks for video.
    const waiting = await service.connect('notices', service.viewer);
    await assert.rejects(service.connect('notices', 'c'.repeat(64)), 'unknown stores are refused');
    const sent = Date.now();
    await service.post('events', service.writer, { id: crypto.randomUUID(), kind: 'gate' });
    assert.equal(await waiting.raw(), 'novo');
    assert.ok(Date.now() - sent < 2000, 'told within two seconds');
    const listed = await (await fetch(`http://127.0.0.1:${service.port}/api/events?alerts=2`, { headers: { Authorization: 'Bearer ' + service.viewer } })).json();
    assert.equal(listed.events[0].kind, 'gate');
    host.send(jpeg(1)); await host.raw(); await early.binary();
    assert.equal(await waiting.quiet(), true);
    waiting.close();

    // Only shared cameras can be watched.
    early.send(JSON.stringify({ camera: 2 }));
    assert.equal((await early.text()).camera, 1);
    assert.deepEqual((await host.text()).watch, [1]);
    early.send(JSON.stringify({ camera: 4 }));
    assert.equal((await early.text()).camera, 4);
    assert.deepEqual((await host.text()).watch, [4]);
    host.send(jpeg(1)); await host.raw();
    assert.equal(await early.quiet(), true, 'pictures of another camera are not delivered');

    const second = await service.connect('watch?camera=1', service.reader);
    assert.equal((await second.text()).camera, 1);
    assert.deepEqual(await host.text(), { watch: [1, 4], viewers: 2 });
    second.close();
    assert.deepEqual(await host.text(), { watch: [4], viewers: 1 });
    early.close();
    assert.deepEqual(await host.text(), { watch: [], viewers: 0 }, 'the shop stops sending when nobody watches');

    const last = await service.connect('watch?camera=4', service.viewer);
    await last.text();
    host.close();
    assert.equal((await last.text()).online, false);
    last.close();
  } finally { await service.stop(); }
});
