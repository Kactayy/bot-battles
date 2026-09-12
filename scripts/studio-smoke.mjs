import assert from 'node:assert/strict';
import WebSocket from 'ws';
import { testAccount } from './test-account.mjs';

const base = process.env.ARENA_URL ?? 'http://127.0.0.1:5081';
const cookie = await testAccount(base);
const fetch = (url, options = {}) => globalThis.fetch(url, { ...options, headers: { ...options.headers, Cookie: cookie } });
async function request(path, body, status = 200) {
  const r = await fetch(base + path, body ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : undefined);
  const value = await r.json().catch(() => null);
  assert.equal(r.status, status, JSON.stringify(value)); return value;
}
const initial = await request('/api/studio');
const fighter = initial.fighters.find(f => f.name === 'Practice partner') ?? await request('/api/studio/fighters', { name: 'Practice partner' });
const state = await request('/api/studio');
const parent = state.versions.find(v => v.id === fighter.activeVersionId);
const other = state.fighters.find(f => f.id !== fighter.id);
await request(`/api/studio/fighters/${fighter.id}/deploy`, { versionId: other.activeVersionId }, 400);
const config = { fighterId: fighter.id, parentId: parent.id, drill: 'pressure', focus: 'accuracy', budget: 'quick', demonstrationIds: [] };
await request('/api/studio/jobs', { ...config, drill: 'invalid' }, 400);
assert.equal((await fetch(base + '/api/studio/jobs', { method: 'POST', headers: { Origin: 'https://example.com', 'Content-Type': 'application/json' }, body: JSON.stringify(config) })).status, 403);
const recordings = await request('/api/replays');
const demo = recordings.find(r => r.firstName === 'You' && r.ticks >= 40);
assert.ok(demo, 'Run the protocol smoke test first to record a demonstration.');
const job = await request('/api/studio/jobs', { ...config, demonstrationIds: [demo.id] }, 202);
assert.ok(job.acceptedSamples >= 8);
await request('/api/studio/jobs', config, 409);
async function finished(id) {
  const deadline = Date.now() + 120000;
  while (Date.now() < deadline) {
    const result = await request('/api/studio'); const j = result.jobs.find(j => j.id === id);
    if (!['running', 'cancelling'].includes(j.status)) return { result, job: j };
    await new Promise(resolve => setTimeout(resolve, 1000));
  }
  throw new Error('Training timed out');
}
const done = await finished(job.id);
assert.equal(done.job.status, 'completed', JSON.stringify(done.job));
const version = done.result.versions.find(v => v.id === job.versionId);
assert.notEqual(version.sha256, parent.sha256);
assert.equal(version.metrics.matches, 80);
assert.equal(version.curve[0].wins, parent.metrics.wins);
assert.equal(version.humanSamples, job.acceptedSamples);
assert.equal(done.result.fighters.find(f => f.id === fighter.id).activeVersionId, parent.id);
assert.deepEqual(done.result.versions.find(v => v.id === parent.id), parent);
for (const id of Object.values(version.replays)) assert.equal((await request(`/api/replays/${id}/verify`)).valid, true);
await request(`/api/studio/fighters/${fighter.id}/deploy`, { versionId: version.id });
const ws = new WebSocket(`${base.replace('http', 'ws')}/ws/play?opponent=learned&fighter=${fighter.id}`, { headers: { Cookie: cookie } });
try {
  const snapshot = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error('Personal fighter did not connect')), 5000);
    ws.once('error', e => { clearTimeout(timer); reject(e); });
    ws.once('message', raw => { clearTimeout(timer); resolve(JSON.parse(raw)); });
  });
  assert.equal(snapshot.modelHash, version.sha256);
  assert.equal(snapshot.opponentName, `${fighter.name} · v${version.number}`);
} finally { ws.close(); }
await request(`/api/studio/fighters/${fighter.id}/deploy`, { versionId: parent.id });
const cancelled = await request('/api/studio/jobs', { ...config, budget: 'extended' }, 202);
await request(`/api/studio/jobs/${cancelled.id}/cancel`, {});
const stopped = await finished(cancelled.id);
assert.equal(stopped.job.status, 'cancelled');
assert.equal(stopped.result.versions.length, done.result.versions.length);
assert.equal(stopped.result.fighters.find(f => f.id === fighter.id).activeVersionId, parent.id);
console.log(`PASS real training with ${job.acceptedSamples} human examples: ${parent.metrics.wins}/80 → ${version.metrics.wins}/80; model changed, starting version preserved`);
console.log('PASS five replay verifications, deployed model served over WebSocket, rollback, cancellation, cross-fighter and invalid-request rejection');
