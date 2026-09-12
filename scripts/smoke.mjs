import assert from 'node:assert/strict';
import WebSocket from 'ws';
import { testAccount } from './test-account.mjs';

// Exercises the actual HTTP/WebSocket server without depending on rendering.
const base = process.env.ARENA_URL ?? 'http://127.0.0.1:5081';
const cookie = await testAccount(base);
const fetch = (url, options = {}) => globalThis.fetch(url, { ...options, headers: { ...options.headers, Cookie: cookie } });
const health = await fetch(`${base}/api/health`).then(response => response.json());
assert.equal(health.tickRate, 60);
const ws = new WebSocket(`${base.replace('http', 'ws')}/ws/play`, { headers: { Cookie: cookie } });
let state;
let heartbeat;
const pending = new Set();
ws.on('message', bytes => {
  state = JSON.parse(bytes);
  for (const waiter of pending) if (waiter.condition(state)) { clearTimeout(waiter.timeout); pending.delete(waiter); waiter.resolve(state); }
});
function until(condition, timeoutMs = 5000) {
  if (state && condition(state)) return Promise.resolve(state);
  return new Promise((resolve, reject) => {
    const waiter = { condition, resolve, timeout: setTimeout(() => { pending.delete(waiter); reject(new Error('Timed out waiting for server state')); }, timeoutMs) };
    pending.add(waiter);
  });
}
function send(command) { ws.send(JSON.stringify(command)); }
try {
  await new Promise((resolve, reject) => { ws.once('open', resolve); ws.once('error', reject); });
  await until(s => s.status === 'ready');
  let input = { type: 'input', moveX: 0, moveY: -1, aimX: 1, aimY: 0, draw: true };
  heartbeat = setInterval(() => send(input), 30);
  send(input); send({ type: 'start' });
  await until(s => s.status === 'playing' && s.fighters[0].chargeTicks >= 35);
  assert.ok(state.fighters[0].y < 280, 'Movement did not reach server');
  input = { ...input, moveY: 0, draw: false };
  send(input);
  await until(s => s.fighters[0].shots === 1);
  send({ type: 'pause' });
  await until(s => s.status === 'paused');
  const pausedTick = state.tick;
  await new Promise(resolve => setTimeout(resolve, 150));
  assert.equal(state.tick, pausedTick, 'Pause did not freeze simulation');
  send({ type: 'resume' });
  await until(s => s.status === 'playing' && s.tick > pausedTick);
  const recordedId = state.replayId;
  send({ type: 'restart' });
  await until(s => s.tick < pausedTick && s.fighters[0].shots === 0);
  assert.equal(state.fighters[0].health, 100);
  clearInterval(heartbeat); heartbeat = null;
  await until(s => s.status === 'paused', 4000);
  const replay = await fetch(`${base}/api/replays/${recordedId}`).then(r => { assert.equal(r.status, 200); return r.json(); });
  assert.equal(replay.formatVersion, 1);
  assert.equal(replay.inputs.length, replay.summary.ticks);
  const verification = await fetch(`${base}/api/replays/${recordedId}/verify`).then(r => r.json());
  assert.equal(verification.valid, true, JSON.stringify(verification));
  const demos = await fetch(`${base}/api/replays/${recordedId}/demonstrations`).then(r => r.json());
  assert.equal(demos.examples[0].tick, 0);
  assert.equal(demos.examples[0].observation.length, 48);
  assert.equal(demos.examples.length, replay.inputs.length);
  assert.equal((await fetch(`${base}/api/replays/not-a-valid-id`)).status, 404);
  console.log('PASS HTTP health, WebSocket connection, movement, draw/release, pause/resume, restart, input-timeout pause');
  console.log('PASS persisted replay, action count, deterministic replay verification, pre-action demonstration export, invalid replay ID');
} finally {
  if (heartbeat) clearInterval(heartbeat);
  ws.close();
}

const model = await fetch(`${base}/api/models`).then(r => r.json());
assert.equal(model.id, 'bow-v1');
const learned = new WebSocket(`${base.replace('http', 'ws')}/ws/play?opponent=learned`);
await new Promise((resolve, reject) => {
  let timer;
  const timeout = setTimeout(() => { clearInterval(timer); learned.close(); reject(new Error('Learned match did not complete')); }, 20000);
  learned.on('error', error => { clearTimeout(timeout); clearInterval(timer); reject(error); });
  learned.on('open', () => {
    learned.send(JSON.stringify({ type: 'start' }));
    timer = setInterval(() => learned.send(JSON.stringify({ type: 'input', aimX: 1 })), 50);
  });
  learned.on('message', bytes => {
    const snapshot = JSON.parse(bytes);
    if (snapshot.status === 'ended') {
      clearTimeout(timeout); clearInterval(timer); learned.close();
      try {
        assert.equal(snapshot.opponentName, 'Bow apprentice');
        assert.equal(snapshot.modelHash, model.sha256);
        assert.ok(snapshot.fighters[1].shots > 0);
        assert.equal(snapshot.winner, 1);
        console.log('PASS live C# ONNX opponent completed a match with the recorded model hash'); resolve();
      } catch (error) { reject(error); }
    }
  });
});
