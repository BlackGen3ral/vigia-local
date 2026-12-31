import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startService } from './live-service.mjs';

// Runs the real Worker and Durable Object on this machine; never contacts the live service.
test('the store password opens the store, and guessing is slowed down', { timeout: 90000 }, async () => {
  const service = await startService();
  const login = password => service.post('login', null, { password });
  try {
    assert.match(service.viewer, /^v1\./);
    assert.equal((await login(' LOJA-de-teste ')).status, 200, 'capitals and spaces around it are ignored');
    assert.equal((await login('curta')).status, 400);
    assert.equal((await service.post('password', service.writer, { password: 'curta' })).status, 400);
    assert.equal((await service.post('password', service.viewer, { password: 'outra-senha' })).status, 401, 'a phone cannot change it');
    assert.equal((await service.post('invite/redeem', null, { code: '7K3M9T6Q2H4R' })).status, 410, 'old invites no longer open anything');

    const other = 'd'.repeat(64);
    await service.post('activate', other, null, { 'X-Vigia-Enrollment': 'b'.repeat(64) });
    assert.equal((await service.post('password', other, { password: service.password })).status, 409, 'two stores never share a password');

    assert.equal((await service.post('password', service.writer, { password: 'senha-nova' })).status, 200);
    assert.equal((await login(service.password)).status, 401, 'the previous password stops working');
    assert.equal((await login('senha-nova')).status, 200);

    const answers = [];
    for (let i = 0; i < 9; i++) answers.push((await login('errada-' + i)).status);
    assert.deepEqual(answers, [401, 401, 401, 401, 401, 401, 401, 429, 429]);
    assert.equal((await login('senha-nova')).status, 429, 'even the right password waits after too many errors');
    assert.equal((await service.post('heartbeat', service.writer)).status, 200, 'the shop computer is not affected');
  } finally { await service.stop(); }
});
