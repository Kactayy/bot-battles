import assert from 'node:assert/strict';
import WebSocket from 'ws';
const base = process.env.ARENA_URL ?? 'http://127.0.0.1:5081';
const suffix = Date.now().toString(36);
const password = 'Local-verification-' + suffix;
async function request(path, body, cookie, expected = 200, method = 'POST') {
  const response = await fetch(base + path, { method: body !== undefined ? method : method === 'DELETE' ? method : 'GET', headers: { ...(cookie ? { Cookie: cookie } : {}), ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) }, ...(body !== undefined ? { body: JSON.stringify(body) } : {}) });
  const data = await response.json().catch(() => null); assert.equal(response.status, expected, `${path}: ${JSON.stringify(data)}`);
  return { data, cookie: response.headers.get('set-cookie')?.split(';')[0] };
}
async function waitFor(fn, label, timeout = 120000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) { const value = await fn(); if (value) return value; await new Promise(r => setTimeout(r, 400)); }
  throw new Error('Timed out: ' + label);
}
await request('/api/studio', undefined, undefined, 401);
const players = [];
for (const letter of ['a', 'b', 'c', 'd']) {
  const auth = await request('/api/account/register', { username: `check_${letter}_${suffix}`, password });
  const studio = (await request('/api/studio', undefined, auth.cookie)).data;
  assert.equal(studio.fighters.length, 1); assert.equal(studio.versions.length, 1);
  players.push({ ...auth.data, cookie: auth.cookie, fighter: studio.fighters[0], version: studio.versions[0] });
}
const [a, b, c, d] = players;
await request(`/api/studio/fighters/${a.fighter.id}/deploy`, { versionId: a.version.id }, b.cookie, 403);
await request('/api/competition/queue', { fighterId: a.fighter.id }, b.cookie, 403);
assert.equal((await fetch(base + '/api/competition/queue', { method: 'POST', headers: { Origin: 'https://unrelated.example', 'Content-Type': 'application/json', Cookie: a.cookie }, body: JSON.stringify({ fighterId: a.fighter.id }) })).status, 403);
const login = await request('/api/account/login', { username: a.username, password }); assert.equal(login.data.id, a.id);
await request('/api/account/logout', {}, login.cookie);
await request('/api/studio', undefined, login.cookie, 401);
console.log('PASS account persistence, login/logout, private studios, cross-owner and cross-site rejection');

// Teach through the live authoritative duel; no fabricated observations or direct trainer injection.
let state; let heartbeat;
const ws = new WebSocket(base.replace('http', 'ws') + `/ws/play?opponent=learned&fighter=${a.fighter.id}&learn=true`, { headers: { Cookie: a.cookie } });
ws.on('message', data => { state = JSON.parse(data); });
try {
  await new Promise((resolve, reject) => { ws.once('open', resolve); ws.once('error', reject); });
  await waitFor(() => state?.status === 'ready', 'live arena ready', 5000);
  ws.send(JSON.stringify({ type: 'start' }));
  heartbeat = setInterval(() => { if (ws.readyState !== WebSocket.OPEN || !state) return; const [me, enemy] = state.fighters; ws.send(JSON.stringify({ type: 'input', moveY: Math.floor(state.tick / 90) % 2 ? -1 : 1, aimX: enemy.x - me.x, aimY: enemy.y - me.y, draw: state.tick % 90 < 60 })); }, 30);
  const jobId = await waitFor(() => state?.learning?.jobId, 'duel-generated learning job', 25000);
  const own = await waitFor(async () => { const s = (await request('/api/studio', undefined, a.cookie)).data; const j = s.jobs.find(j => j.id === jobId); if (j?.status === 'failed') throw new Error(j.error); return j?.status === 'completed' && { studio: s, job: j }; }, 'live learning completion');
  assert.ok(own.job.acceptedSamples >= 8);
  const trained = own.studio.versions.find(v => v.id === own.job.versionId);
  assert.notEqual(trained.sha256, a.version.sha256);
  assert.equal(own.studio.fighters[0].activeVersionId, a.version.id);
  const feed = (await request(`/api/studio/jobs/${jobId}/feed`, undefined, a.cookie)).data;
  assert.ok(feed.replay.frames.length > 1); assert.ok(feed.checkpoint > 0);
  await request(`/api/studio/jobs/${jobId}/feed`, undefined, b.cookie, 403);
  ws.send(JSON.stringify({ type: 'restart' }));
  await waitFor(() => state?.modelHash === trained.sha256, 'learned model applied on restart', 7000);
  a.trained = trained;
  console.log(`PASS live player actions trained ${own.job.acceptedSamples} examples, changed model, produced practice feed, applied updated opponent next round`);
} finally { clearInterval(heartbeat); ws.close(); }

await request('/api/competition/queue', { fighterId: a.fighter.id }, a.cookie, 202);
await request('/api/competition/queue', { fighterId: a.fighter.id }, a.cookie, 409);
await request(`/api/studio/fighters/${a.fighter.id}/deploy`, { versionId: a.trained.id }, a.cookie);
await request('/api/competition/queue', { fighterId: b.fighter.id }, b.cookie, 202);
const ranked = await waitFor(async () => { const s = (await request('/api/competition', undefined, a.cookie)).data; const m = s.matches.find(m => m.kind === 'ranked' && [m.a, m.b].includes(a.id)); if (m?.status === 'failed') throw new Error(m.error); return m?.status === 'completed' && m; }, 'ranked result');
assert.equal(ranked.a === a.id ? ranked.versionA : ranked.versionB, a.version.id, 'Queue must lock the entered model');
assert.equal(ranked.result.replays.length, 2);
for (const id of ranked.result.replays) assert.equal((await request(`/api/replays/${id}/verify`)).data.valid, true);
const standings = (await request('/api/competition', undefined, a.cookie)).data;
const ra = standings.leaderboard.find(p => p.id === a.id), rb = standings.leaderboard.find(p => p.id === b.id);
assert.equal(ra.games, 1); assert.equal(rb.games, 1); assert.equal(ra.elo + rb.elo, 2000);
await new Promise(r => setTimeout(r, 1000)); assert.equal((await request('/api/account', undefined, a.cookie)).data.games, 1);
await request('/api/competition/queue', { fighterId: c.fighter.id }, c.cookie, 202);
await request('/api/competition/queue', undefined, c.cookie, 200, 'DELETE');
assert.equal((await request('/api/competition', undefined, c.cookie)).data.queue, null);
console.log('PASS persistent ranked queue, cancellation, locked model versions, two verified legs, exactly-once zero-sum Elo settlement');

const tournament = (await request('/api/tournaments', { name: 'Integration Bow Cup ' + suffix, capacity: 4 }, a.cookie)).data.id;
for (const p of players) await request(`/api/tournaments/${tournament}/enter`, { fighterId: p.fighter.id }, p.cookie);
await request(`/api/tournaments/${tournament}/enter`, { fighterId: a.fighter.id }, a.cookie, 409);
await request(`/api/tournaments/${tournament}/start`, {}, b.cookie, 403);
await request(`/api/tournaments/${tournament}/start`, {}, a.cookie, 202);
const finished = await waitFor(async () => { const s = (await request('/api/competition', undefined, a.cookie)).data; const t = s.tournaments.find(t => t.id === tournament); if (t?.status === 'interrupted') throw new Error('Tournament interrupted'); return t?.status === 'completed' && s; }, 'complete four-player bracket');
const games = finished.matches.filter(m => m.tournamentId === tournament); assert.equal(games.length, 3); assert.equal(games.filter(m => m.round === 2).length, 1);
assert.ok(players.some(p => p.id === finished.tournaments.find(t => t.id === tournament).championId));
for (const m of games) for (const id of m.result.replays) assert.equal((await request(`/api/replays/${id}/verify`)).data.valid, true);
assert.equal((await request('/api/account', undefined, a.cookie)).data.games, 1, 'Tournaments must not mutate ranked Elo');
console.log('PASS four-player tournament registration, host permissions, semifinals, final, champion, six replay verifications, ranked isolation');
console.log(JSON.stringify({ database: 'isolated integration database', accounts: players.map(p => p.username), ranked: ranked.id, tournament }));
