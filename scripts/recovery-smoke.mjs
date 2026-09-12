import assert from 'node:assert/strict';
import { readFile, writeFile } from 'node:fs/promises';
import { testAccount } from './test-account.mjs';
const base = 'http://127.0.0.1:5081';
const fixture = new URL('../data/recovery-check.json', import.meta.url);
async function request(path, cookie, body, method = 'POST') {
  const r = await fetch(base + path, { method: body ? method : method === 'DELETE' ? method : 'GET', headers: { Cookie: cookie, 'Content-Type': 'application/json' }, ...(body ? { body: JSON.stringify(body) } : {}) });
  assert.ok(r.ok, `${path}: ${r.status}`); return r.json().catch(() => null);
}
if (process.argv[2] === 'prepare') {
  const cookie = await testAccount(base); const studio = await request('/api/studio', cookie); const account = await request('/api/account', cookie);
  await request('/api/competition/queue', cookie, undefined, 'DELETE');
  await request('/api/competition/queue', cookie, { fighterId: studio.fighters[0].id });
  const snapshot = await request('/api/competition', cookie);
  await writeFile(fixture, JSON.stringify({ cookie, account, versions: studio.versions.map(v => v.id), queue: snapshot.queue, matches: snapshot.matches.filter(m => m.status === 'completed').map(m => m.id) }));
  console.log('Prepared a persisted queue entry, session, saved versions, ratings, and completed matches. Restart the isolated test server, then run this script with verify.');
} else {
  const expected = JSON.parse(await readFile(fixture, 'utf8'));
  const actual = await request('/api/competition', expected.cookie); const studio = await request('/api/studio', expected.cookie);
  assert.deepEqual(actual.me, expected.account, 'Session/account/rating changed across restart');
  assert.deepEqual(studio.versions.map(v => v.id), expected.versions, 'Saved model versions changed across restart');
  assert.deepEqual(actual.queue, expected.queue, 'Queue did not survive restart');
  for (const id of expected.matches) assert.ok(actual.matches.some(m => m.id === id && m.status === 'completed'));
  await request('/api/competition/queue', expected.cookie, undefined, 'DELETE');
  console.log('PASS persisted session, account stats, model versions, queue entry, and completed results survived a real server restart without double settlement');
}
