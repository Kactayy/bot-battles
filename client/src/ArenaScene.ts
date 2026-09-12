import Phaser from 'phaser';
import { ArenaConnection, type Fighter } from './protocol';
import { arenaAudio } from './audio';

const GREEN = 0xd7f593;
const RED = 0xf09a80;
const INK = 0x28352f;

export class ArenaScene extends Phaser.Scene {
  private world!: Phaser.GameObjects.Graphics;
  private actors!: Phaser.GameObjects.Graphics;
  private labels: Phaser.GameObjects.Text[] = [];
  private keys = new Set<string>();
  private positions = [{ x: 210, y: 300 }, { x: 790, y: 300 }];
  private pointer = { x: 700, y: 300, active: false };
  private draw = false;
  private lastTick = -1;
  private lastEvent = 0;
  private lastStatus = '';
  private viewRevision = -1;
  private floatingTexts = new Set<Phaser.GameObjects.Text>();

  constructor(private connection: ArenaConnection) { super('arena'); }

  create() {
    this.world = this.add.graphics();
    this.paintFloor();
    this.actors = this.add.graphics();
    this.labels = ['YOU', 'SPARRING BOT'].map(text => this.add.text(0, 0, text, {
      fontFamily: 'monospace', fontSize: '11px', color: '#3a4a40', fontStyle: 'bold', letterSpacing: 2,
    }).setOrigin(.5));
    const canvas = this.game.canvas;
    canvas.setAttribute('aria-label', 'Bow arena. Move with WASD or arrow keys, aim with mouse, hold left mouse button then release to fire. Escape pauses.');
    canvas.setAttribute('role', 'img');

    const position = (event: PointerEvent) => {
      const rect = canvas.getBoundingClientRect();
      this.pointer = { x: (event.clientX - rect.left) / rect.width * 1000, y: (event.clientY - rect.top) / rect.height * 600, active: true };
    };
    const pointermove = (event: PointerEvent) => { if (event.pointerType !== 'touch') position(event); };
    const pointerdown = (event: PointerEvent) => {
      if (event.button !== 0 || event.pointerType === 'touch' || this.connection.replay || this.connection.latest?.status !== 'playing') return;
      position(event);
      this.draw = true;
      arenaAudio.unlock();
      canvas.setPointerCapture(event.pointerId);
      event.preventDefault();
    };
    const pointerup = (event: PointerEvent) => { if (event.pointerType !== 'touch') { this.draw = false; this.connection.input.draw = false; } };
    const contextmenu = (event: Event) => event.preventDefault();
    const clear = () => { this.keys.clear(); this.draw = false; this.pointer.active = false; this.connection.clearInput(); };
    const blur = () => { clear(); if (this.connection.latest?.status === 'playing') this.connection.command('pause'); };
    const visibility = () => { if (document.hidden) blur(); };
    const keydown = (event: KeyboardEvent) => {
      if ((event.target as HTMLElement)?.matches('input, textarea, select')) return;
      const key = event.key.toLowerCase();
      if (['w', 'a', 's', 'd', 'arrowup', 'arrowdown', 'arrowleft', 'arrowright', 'escape'].includes(key)) event.preventDefault();
      if (key === 'escape' && !event.repeat) {
        if (this.connection.replay) { this.connection.toggleReplay(); clear(); return; }
        const status = this.connection.latest?.status;
        if (status === 'playing' || status === 'paused') this.connection.command(status === 'playing' ? 'pause' : 'resume');
        clear();
      }
      this.keys.add(key);
    };
    const keyup = (event: KeyboardEvent) => this.keys.delete(event.key.toLowerCase());
    canvas.addEventListener('pointermove', pointermove);
    canvas.addEventListener('pointerdown', pointerdown);
    canvas.addEventListener('contextmenu', contextmenu);
    window.addEventListener('pointerup', pointerup);
    window.addEventListener('pointercancel', pointerup);
    window.addEventListener('keydown', keydown);
    window.addEventListener('keyup', keyup);
    window.addEventListener('blur', blur);
    document.addEventListener('visibilitychange', visibility);
    this.events.once('shutdown', () => {
      canvas.removeEventListener('pointermove', pointermove);
      canvas.removeEventListener('pointerdown', pointerdown);
      canvas.removeEventListener('contextmenu', contextmenu);
      window.removeEventListener('pointerup', pointerup);
      window.removeEventListener('pointercancel', pointerup);
      window.removeEventListener('keydown', keydown);
      window.removeEventListener('keyup', keyup);
      window.removeEventListener('blur', blur);
      document.removeEventListener('visibilitychange', visibility);
    });
  }

  private paintFloor() {
    const g = this.world;
    g.fillStyle(0x718175).fillRect(0, 0, 1000, 600);
    g.fillStyle(0xb6c3ad).fillRect(14, 14, 972, 572);
    g.fillStyle(0xc7d1bc).fillRect(24, 24, 952, 552);
    // Geometry is deliberately simple: a single unobstructed rectangular combat surface.
    g.lineStyle(1, 0x84947c, .19);
    for (let x = 50; x < 980; x += 50) g.lineBetween(x, 24, x, 576);
    for (let y = 50; y < 580; y += 50) g.lineBetween(24, y, 976, y);
    g.lineStyle(2, 0xeff3d9, .55).strokeRect(42, 42, 916, 516);
    g.lineStyle(1, 0xeff3d9, .45).strokeCircle(500, 300, 85);
    for (let y = 55; y < 560; y += 20) g.lineBetween(500, y, 500, y + 8);
    g.lineStyle(2, 0xeff3d9, .6).strokeCircle(500, 300, 5);
    for (const x of [130, 870]) {
      g.lineBetween(x - 9, 300, x + 9, 300);
      g.lineBetween(x, 291, x, 309);
    }
    g.fillStyle(0x4b6050).fillRect(2, 250, 8, 100).fillRect(990, 250, 8, 100);
    g.fillStyle(GREEN).fillRect(2, 278, 8, 44);
    g.fillStyle(RED).fillRect(990, 278, 8, 44);
    this.add.text(57, 57, '01 / BOW ARENA', { fontFamily: 'monospace', fontSize: '12px', color: '#74866d', letterSpacing: 2 });
    this.add.text(943, 543, 'NO COVER. KEEP MOVING.', { fontFamily: 'monospace', fontSize: '11px', color: '#74866d', letterSpacing: 1 }).setOrigin(1, 1);
  }

  update(_time: number, delta: number) {
    this.connection.advanceReplay(delta);
    const state = this.connection.latest;
    if (!state) return;
    if (this.viewRevision !== this.connection.viewRevision) {
      this.viewRevision = this.connection.viewRevision;
      for (const text of this.floatingTexts) { this.tweens.killTweensOf(text); text.destroy(); }
      this.floatingTexts.clear();
      this.positions = state.fighters.map(f => ({ x: f.x, y: f.y }));
      this.lastEvent = Math.max(0, ...state.events.map(e => e.id));
      this.lastTick = state.tick;
      this.draw = false;
      this.keys.clear();
    }
    if (state.tick < this.lastTick) { this.lastEvent = 0; this.positions = state.fighters.map(f => ({ x: f.x, y: f.y })); }
    if (state.status !== this.lastStatus) {
      this.draw = false;
      this.keys.clear();
      this.connection.clearInput();
      this.lastStatus = state.status;
    }
    const self = state.fighters[0];
    this.labels[0].setText(this.connection.replay?.summary.firstName.toUpperCase() ?? 'YOU');
    this.labels[1].setText(state.opponentName?.toUpperCase() ?? 'SPARRING BOT');
    if (!this.connection.replay && state.status === 'playing' && this.connection.status === 'connected') {
      const down = (...keys: string[]) => keys.some(key => this.keys.has(key)) ? 1 : 0;
      if (this.keys.size) {
        this.connection.input.moveX = down('d', 'arrowright') - down('a', 'arrowleft');
        this.connection.input.moveY = down('s', 'arrowdown') - down('w', 'arrowup');
      } else if (!this.connection.touchMoving) {
        this.connection.input.moveX = this.connection.input.moveY = 0;
      }
      if (this.pointer.active) {
        const dx = this.pointer.x - self.x;
        const dy = this.pointer.y - self.y;
        const length = Math.hypot(dx, dy) || 1;
        this.connection.input.aimX = dx / length;
        this.connection.input.aimY = dy / length;
        this.connection.input.draw = this.draw;
      }
    }
    const g = this.actors;
    g.clear();
    // Smooth snapshots for display only. Hit detection stays on the server.
    const blend = 1 - Math.exp(-delta / 35);
    for (const fighter of state.fighters) {
      const p = this.positions[fighter.id];
      p.x += (fighter.x - p.x) * blend;
      p.y += (fighter.y - p.y) * blend;
      this.drawFighter(fighter, p.x, p.y, state.tick);
    }
    for (const arrow of state.arrows) {
      const angle = Math.atan2(arrow.vy, arrow.vx);
      const ax = Math.cos(angle), ay = Math.sin(angle);
      g.lineStyle(2, INK, .12).lineBetween(arrow.x - ax * 55, arrow.y - ay * 55 + 3, arrow.x, arrow.y + 3);
      g.lineStyle(3, arrow.owner === 0 ? 0x537425 : 0xa04a35).lineBetween(arrow.x - ax * 20, arrow.y - ay * 20, arrow.x, arrow.y);
      g.lineStyle(2, 0xf7f7e9).lineBetween(arrow.x - ax * 16, arrow.y - ay * 16, arrow.x - ax * 10, arrow.y - ay * 10);
      g.fillStyle(INK).fillTriangle(arrow.x + ax * 4, arrow.y + ay * 4, arrow.x - ax * 5 - ay * 4, arrow.y - ay * 5 + ax * 4, arrow.x - ax * 5 + ay * 4, arrow.y - ay * 5 - ax * 4);
    }
    for (const event of state.events) {
      const age = state.tick - event.tick;
      if (event.kind !== 'shot' && age < 20) {
        const alpha = 1 - age / 20;
        g.lineStyle(2, event.kind === 'hit' ? 0xfdfef0 : 0x718175, alpha);
        g.strokeCircle(event.x, event.y, 3 + age * .9);
        for (let i = 0; i < 5; i++) {
          const angle = i * Math.PI * 2 / 5;
          g.lineBetween(event.x + Math.cos(angle) * (4 + age), event.y + Math.sin(angle) * (4 + age), event.x + Math.cos(angle) * (8 + age), event.y + Math.sin(angle) * (8 + age));
        }
      }
      if (event.id > this.lastEvent) {
        this.lastEvent = event.id;
        if (age < 8) {
          arenaAudio.play(event.kind, event.owner === 0);
          if (event.kind === 'hit') {
            const text = this.add.text(event.x, event.y - 30, `−${event.value}`, { fontFamily: 'monospace', fontSize: '21px', fontStyle: 'bold', color: event.owner === 0 ? '#31491b' : '#873d2d', stroke: '#dce3d0', strokeThickness: 3 }).setOrigin(.5);
            this.floatingTexts.add(text);
            this.tweens.add({ targets: text, y: text.y - 35, alpha: 0, duration: 700, onComplete: () => { this.floatingTexts.delete(text); text.destroy(); } });
          }
        }
      }
    }
    if (!this.connection.replay && state.status === 'playing' && this.pointer.active) {
      const { x, y } = this.pointer;
      const charge = self.chargeTicks / 60;
      const recovering = self.recoveryTicks > 0;
      const color = recovering ? RED : charge >= 1 ? GREEN : charge > 0 ? 0xffd875 : INK;
      g.lineStyle(4, INK, .75).strokeCircle(x, y, 18);
      if (charge > 0 || recovering) {
        const progress = recovering ? 1 - self.recoveryTicks / 24 : charge;
        g.lineStyle(3, color, 1);
        g.beginPath(); g.arc(x, y, 18, -Math.PI / 2, -Math.PI / 2 + Math.PI * 2 * progress, false); g.strokePath();
      }
      if (charge >= 1) g.lineStyle(1.5, GREEN, 1).strokeCircle(x, y, 22);
      g.lineStyle(2, color, 1).strokeCircle(x, y, 8);
      g.lineBetween(x - 14, y, x - 5, y); g.lineBetween(x + 5, y, x + 14, y);
      g.lineBetween(x, y - 14, x, y - 5); g.lineBetween(x, y + 5, x, y + 14);
    }
    this.lastTick = state.tick;
  }

  private drawFighter(f: Fighter, x: number, y: number, tick: number) {
    const g = this.actors;
    const color = f.id === 0 ? GREEN : RED;
    const charge = f.chargeTicks / 60;
    const ax = f.aimX, ay = f.aimY;
    const point = (forward: number, side: number) => ({ x: x + ax * forward - ay * side, y: y + ay * forward + ax * side });
    const line = (forwardA: number, sideA: number, forwardB: number, sideB: number) => {
      const a = point(forwardA, sideA), b = point(forwardB, sideB);
      g.lineBetween(a.x, a.y, b.x, b.y);
    };
    if (charge > 0 && f.id === 0) {
      g.lineStyle(1, INK, .22);
      for (let i = 45; i < 235; i += 18) line(i, 0, i + 8, 0);
    }
    g.fillStyle(0x354933, .16).fillEllipse(x + 3, y + 9, 43, 30);
    g.lineStyle(1, INK, .28).strokeCircle(x, y, 24);
    g.fillStyle(INK).fillCircle(x, y, 17);
    g.fillStyle(tick - f.lastHitTick < 7 ? 0xffffff : color).fillCircle(x, y, 13);
    g.lineStyle(3, INK);
    line(7, -5, 7, 5);
    g.lineStyle(4, INK);
    line(3, -12, 19, -14); line(3, 12, 16 - charge * 8, 0);
    // The bow and arrow rotate independently of movement, directly reflecting the aim vector.
    g.lineStyle(3, 0x72543b);
    const top = point(15, -23), middle = point(27, 0), bottom = point(15, 23);
    g.beginPath(); g.moveTo(top.x, top.y); g.lineTo(middle.x, middle.y); g.lineTo(bottom.x, bottom.y); g.strokePath();
    g.lineStyle(1, 0xf6f5df);
    line(15, -23, 16 - charge * 13, 0); line(16 - charge * 13, 0, 15, 23);
    if (f.recoveryTicks === 0) {
      g.lineStyle(2, INK); line(3 - charge * 13, 0, 37 - charge * 13, 0);
      line(31 - charge * 13, -4, 37 - charge * 13, 0); line(31 - charge * 13, 4, 37 - charge * 13, 0);
    }
    if (charge > 0) {
      g.lineStyle(3, charge >= 1 ? 0xfafce7 : 0x547c2b);
      g.beginPath(); g.arc(x, y, 24, -Math.PI / 2, -Math.PI / 2 + Math.PI * 2 * charge, false); g.strokePath();
    }
    this.labels[f.id].setPosition(x, y - 43);
  }
}
