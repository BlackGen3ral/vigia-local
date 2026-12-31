import { test } from 'node:test';
import assert from 'node:assert/strict';
import { DatabaseSync } from 'node:sqlite';
import { readFileSync } from 'node:fs';
import worker from '../worker.js';

// Execute the real Worker SQL against SQLite; never connect to the live database.
test('entry counts, UUID deduplication and notification slots are independent', async () => {
  const db = new DatabaseSync(':memory:');
  for (const file of ['schema.sql','migrations/002-invite-codes.sql','migrations/003-event-thumbnails.sql','migrations/004-android-thumbnails.sql','migrations/005-directional-counting.sql','migrations/006-arrival-group-size.sql'])
    db.exec(readFileSync(new URL('../'+file,import.meta.url),'utf8'));
  const pending = []; let nudges = 0;
  const env = { ENROLL_KEY: 'b'.repeat(64), DB: { prepare(sql) {
    const stmt = db.prepare(sql);
    return { bind(...args) { return {
      async run() { const result=stmt.run(...args); return { meta:{changes:Number(result.changes)} }; },
      async all() { return {results:stmt.all(...args)}; },
      async first() { return stmt.get(...args) ?? null; }
    }; } };
  } }, LIVE: { idFromName: name => name, get: () => ({ async fetch() { nudges++; } }) } };
  const ctx = { waitUntil(promise) { pending.push(promise); } };
  const writer='a'.repeat(64);
  const reader=Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode('read:'+writer))),v=>v.toString(16).padStart(2,'0')).join('');
  let now=Date.now();const realNow=Date.now; Date.now=()=>now;
  async function request(path,method='GET',data,token=reader,extra={}) {
    const response = await worker.fetch(new Request('https://example.test/api/'+path,{
      method,headers:{Authorization:'Bearer '+token,'Content-Type':'application/json',...extra},
      ...(data ? {body:JSON.stringify(data)} : {})
    }),env,ctx);
    assert.equal(response.status,200,await response.clone().text());
    const result=await response.json();await Promise.all(pending.splice(0));return result;
  }
  try {
    await request('activate','POST',null,writer,{'X-Vigia-Enrollment':env.ENROLL_KEY});
    const id=crypto.randomUUID();
    const first=await request('events','POST',{id,kind:'arrival'},writer);
    assert.equal(first.accepted,true);assert.equal(first.notified,true);
    const duplicate=await request('events','POST',{id,kind:'arrival'},writer);
    assert.equal(duplicate.accepted,false);
    now+=200;
    const second=await request('events','POST',{id:crypto.randomUUID(),kind:'arrival'},writer);
    assert.equal(second.accepted,true);assert.equal(second.notified,false);
    const group=await Promise.all(Array.from({length:4},()=>request('events','POST',{id:crypto.randomUUID(),kind:'arrival'},writer)));
    assert.ok(group.every(e=>e.accepted&&!e.notified));
    let history=await request('events');
    assert.equal(history.totalEntries,6);assert.equal(history.events.length,6);
    assert.equal(history.events.filter(e=>e.notified).length,1);
    now+=20000;
    assert.equal((await request('events','POST',{id:crypto.randomUUID(),kind:'arrival'},writer)).notified,true);
    await request('events','POST',{id:crypto.randomUUID(),kind:'test'},writer);
    assert.equal((await request('events')).totalEntries,7,'tests never count as entries');
    for(let i=0;i<205;i++) {now++;await request('events','POST',{id:crypto.randomUUID(),kind:'arrival'},writer);}
    history=await request('events');
    assert.equal(history.totalEntries,212,'totals survive event retention cleanup');
    assert.equal(history.events.length,60);
    assert.equal(db.prepare('SELECT COUNT(*) AS n FROM events').get().n,200);
    assert.ok(history.countingSince>0);
    now+=20000;
    const groupId=crypto.randomUUID();
    const groupEvent={id:groupId,kind:'arrival',people:3};
    assert.equal((await request('events','POST',groupEvent,writer)).notified,true);
    assert.equal((await request('events','POST',groupEvent,writer)).accepted,false);
    history=await request('events');
    assert.equal(history.totalEntries,215);
    assert.equal(history.events.find(event=>event.id===groupId).people,3);
    // Notices about the building reach phones that ask for them and never count as entries.
    now+=1;const gate=await request('events','POST',{id:crypto.randomUUID(),kind:'gate'},writer);
    assert.equal(gate.accepted,true);assert.equal(gate.notified,true);
    now+=1;await request('events','POST',{id:crypto.randomUUID(),kind:'outside'},writer);
    const older=await request('events'),current=await request('events?alerts=1');
    assert.equal(current.totalEntries,215);
    assert.ok(older.events.every(event=>['arrival','test'].includes(event.kind)));
    assert.deepEqual(current.events.slice(0,2).map(event=>event.kind),['outside','gate']);
    now+=1;assert.equal((await request('events','POST',{id:crypto.randomUUID(),kind:'arrival'},writer)).notified,false,'a building notice does not free the arrival slot');
    // The service notices a silent computer once, and says when it is back.
    const kinds=async version=>(await request('events'+(version?'?alerts='+version:''))).events.map(event=>event.kind);
    const cron=()=>worker.scheduled({},env);
    now+=1000;await request('heartbeat','POST',null,writer);
    now+=170000;await cron();assert.ok(!(await kinds(2)).includes('offline'),'a short silence is not a stop');
    now+=20000;const quiet=nudges;await cron();await cron();now+=60000;await cron();
    assert.equal((await kinds(2)).filter(kind=>kind==='offline').length,1,'one notice per stop');
    assert.equal(nudges,quiet+1,'waiting phones are told once');
    assert.ok(!(await kinds(1)).includes('offline')&&!(await kinds()).includes('offline'),'older apps never show it as an arrival');
    now+=1000;await request('heartbeat','POST',null,writer);assert.equal((await kinds(2))[0],'online');
    now+=30000;await request('heartbeat','POST',null,writer);assert.equal((await kinds(2)).filter(kind=>kind==='online').length,1);
    now+=90000;await request('events','POST',{id:crypto.randomUUID(),kind:'camera'},writer);
    now+=200000;await cron();assert.equal((await kinds(2)).filter(kind=>kind==='offline').length,1,'a camera notice already explains the silence');
    now+=1000;await request('heartbeat','POST',null,writer);assert.equal((await kinds(2))[0],'online');
    now+=2*3600000;await cron();assert.equal((await kinds(2)).filter(kind=>kind==='offline').length,1,'a store left unused is not reported');
    assert.equal((await request('events')).totalEntries,216,'none of these count as people');
    const invalid=await worker.fetch(new Request('https://example.test/api/events',{method:'POST',headers:{Authorization:'Bearer '+writer,'Content-Type':'application/json'},body:JSON.stringify({id:'bad',kind:'arrival'})}),env,ctx);
    assert.equal(invalid.status,400);
  } finally {Date.now=realNow;db.close();}
});
