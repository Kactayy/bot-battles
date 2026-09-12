class ArenaAudio {
  context: AudioContext | null = null;
  muted = false;
  unlock() {
    if (!this.context) this.context = new AudioContext();
    if (this.context.state === 'suspended') void this.context.resume();
  }
  play(kind: 'shot' | 'hit' | 'wall', player: boolean) {
    if (!this.context || this.muted || this.context.state !== 'running' || kind === 'wall') return;
    const ctx = this.context;
    const oscillator = ctx.createOscillator();
    const gain = ctx.createGain();
    const now = ctx.currentTime;
    oscillator.type = kind === 'hit' ? 'triangle' : 'sine';
    oscillator.frequency.setValueAtTime(kind === 'hit' ? (player ? 280 : 130) : 650, now);
    oscillator.frequency.exponentialRampToValueAtTime(kind === 'hit' ? 60 : 170, now + .10);
    gain.gain.setValueAtTime(kind === 'hit' ? .12 : .045, now);
    gain.gain.exponentialRampToValueAtTime(.001, now + .14);
    oscillator.connect(gain);
    gain.connect(ctx.destination);
    oscillator.start(now);
    oscillator.stop(now + .15);
  }
}
export const arenaAudio = new ArenaAudio();
