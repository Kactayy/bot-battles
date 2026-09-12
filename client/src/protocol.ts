export type MatchStatus = 'ready' | 'playing' | 'paused' | 'ended';

export interface Fighter {
  id: number;
  x: number;
  y: number;
  vx: number;
  vy: number;
  aimX: number;
  aimY: number;
  health: number;
  chargeTicks: number;
  recoveryTicks: number;
  hits: number;
  shots: number;
  damageDealt: number;
  lastHitTick: number;
}
export interface Arrow { id: number; owner: number; x: number; y: number; vx: number; vy: number; damage: number; age: number }
export interface CombatEvent { id: number; tick: number; kind: 'shot' | 'hit' | 'wall'; x: number; y: number; owner: number; value: number }
export interface Snapshot {
  learning?: { enabled: boolean; status: string; jobId?: string; samples: number; state: string; version?: number; updates: number; limit: number };
  replayId?: string;
  opponentName?: string;
  modelHash?: string;
  rulesVersion: string;
  tick: number;
  status: MatchStatus;
  winner: number | null;
  endReason: 'knockout' | 'time' | null;
  width: number;
  height: number;
  durationTicks: number;
  fighters: Fighter[];
  arrows: Arrow[];
  events: CombatEvent[];
}
export interface Input { moveX: number; moveY: number; aimX: number; aimY: number; draw: boolean }
export interface ReplaySummary { id: string; createdAt: string; firstName: string; secondName: string; ticks: number; winner: number | null; reason: string; rulesVersion: string; modelHash: string | null }
export interface ReplayDocument { formatVersion: number; summary: ReplaySummary; initial: Snapshot; frames: Snapshot[] }
export type ConnectionStatus = 'connecting' | 'connected' | 'disconnected';

export class ArenaConnection {
  socket: WebSocket | null = null;
  latest: Snapshot | null = null;
  status: ConnectionStatus = 'connecting';
  input: Input = { moveX: 0, moveY: 0, aimX: 1, aimY: 0, draw: false };
  touchMoving = false;
  opponent: 'sparring' | 'learned' = 'sparring';
  fighterId = '';
  learnFromPlayer = false;
  trainedName = 'Bow apprentice';
  replay: ReplayDocument | null = null;
  replayTick = 0;
  replayPlaying = false;
  replaySpeed = 1;
  viewRevision = 0;
  private live: Snapshot | null = null;
  private timer: ReturnType<typeof setInterval> | null = null;
  private listeners = new Set<() => void>();
  private lastNotify = 0;

  subscribe(fn: () => void) { this.listeners.add(fn); return () => { this.listeners.delete(fn); }; }
  private notify() { for (const fn of this.listeners) fn(); }

  connect() {
    this.disconnect();
    this.status = 'connecting';
    this.latest = null;
    this.live = null;
    this.replay = null;
    this.replayPlaying = false;
    this.viewRevision++;
    this.clearInput();
    this.notify();
    const socket = new WebSocket(`${location.protocol === 'https:' ? 'wss:' : 'ws:'}//${location.host}/ws/play?opponent=${this.opponent}${this.opponent === 'learned' && this.fighterId ? `&fighter=${encodeURIComponent(this.fighterId)}&learn=${this.learnFromPlayer}` : ''}`);
    this.socket = socket;
    socket.onopen = () => {
      if (this.socket !== socket) return;
      this.status = 'connected';
      this.notify();
    };
    socket.onmessage = event => {
      if (this.socket !== socket) return;
      const previous = this.latest?.status;
      this.live = JSON.parse(event.data) as Snapshot;
      if (!this.replay) this.latest = this.live;
      if (performance.now() - this.lastNotify > 80 || previous !== this.latest?.status) {
        this.lastNotify = performance.now();
        this.notify();
      }
    };
    socket.onclose = () => {
      if (this.socket !== socket) return;
      this.status = 'disconnected';
      this.clearInput();
      this.notify();
    };
    socket.onerror = () => socket.close();
    this.timer = setInterval(() => this.send({ type: 'input', ...this.input }), 1000 / 30);
  }

  send(command: object) {
    if (this.socket?.readyState === WebSocket.OPEN) this.socket.send(JSON.stringify(command));
  }
  command(type: string) { this.clearInput(); this.send({ type }); }
  openReplay(replay: ReplayDocument) {
    if (replay.formatVersion !== 1 || replay.summary.rulesVersion !== 'bow-arena-v1' || !replay.frames.length)
      throw new Error('This replay uses an unsupported format or rules version.');
    if (this.live?.status === 'playing') this.command('pause');
    this.clearInput(); this.replay = replay; this.replayPlaying = false; this.seekReplay(0);
  }
  closeReplay() { this.replay = null; this.replayPlaying = false; this.latest = this.live; this.viewRevision++; this.notify(); }
  toggleReplay() {
    if (!this.replay) return;
    if (this.replayTick >= this.replay.summary.ticks) this.seekReplay(0);
    this.replayPlaying = !this.replayPlaying; this.notify();
  }
  seekReplay(tick: number) {
    if (!this.replay) return;
    this.replayTick = Math.max(0, Math.min(tick, this.replay.summary.ticks));
    this.viewRevision++; this.updateReplayFrame(); this.notify();
  }
  advanceReplay(milliseconds: number) {
    if (!this.replay || !this.replayPlaying) return;
    this.replayTick = Math.min(this.replay.summary.ticks, this.replayTick + milliseconds / 1000 * 60 * this.replaySpeed);
    if (this.replayTick >= this.replay.summary.ticks) this.replayPlaying = false;
    this.updateReplayFrame();
    if (performance.now() - this.lastNotify > 80) { this.lastNotify = performance.now(); this.notify(); }
  }
  private updateReplayFrame() {
    if (!this.replay) return;
    const frames = this.replay.frames;
    let lo = 0, hi = frames.length - 1;
    while (lo < hi) { const mid = Math.ceil((lo + hi) / 2); if (frames[mid].tick <= this.replayTick) lo = mid; else hi = mid - 1; }
    const a = frames[lo], b = frames[Math.min(lo + 1, frames.length - 1)];
    const t = b.tick === a.tick ? 0 : (this.replayTick - a.tick) / (b.tick - a.tick);
    this.latest = { ...a, opponentName: this.replay.summary.secondName,
      fighters: a.fighters.map((f, i) => ({ ...f, x: f.x + (b.fighters[i].x - f.x) * t, y: f.y + (b.fighters[i].y - f.y) * t })),
      arrows: a.arrows.map(arrow => {
        const next = b.arrows.find(value => value.id === arrow.id);
        return next ? { ...arrow, x: arrow.x + (next.x - arrow.x) * t, y: arrow.y + (next.y - arrow.y) * t } : arrow;
      }) };
  }
  clearInput() { this.input = { ...this.input, moveX: 0, moveY: 0, draw: false }; this.touchMoving = false; }
  disconnect() {
    if (this.timer) clearInterval(this.timer);
    if (this.socket) {
      this.socket.onclose = null;
      this.socket.close();
    }
    this.socket = null;
  }
}
