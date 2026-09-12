import { useEffect, useRef, useState } from 'react';
import { ArenaConnection, type ReplayDocument } from './protocol';

export function TrainingFeed({ jobId, status }: { jobId: string; status: string }) {
  const canvas = useRef<HTMLCanvasElement>(null);
  const player = useRef(new ArenaConnection());
  const [sample, setSample] = useState<{ checkpoint: number; opponent: string; replay: ReplayDocument }>();
  const [paused, setPaused] = useState(false); const [speed, setSpeed] = useState(4); const [error, setError] = useState('');
  useEffect(() => {
    let alive = true;
    const poll = async () => { try { const r = await fetch(`/api/studio/jobs/${jobId}/feed`); if (!r.ok) throw new Error('Practice feed unavailable.'); const feed = await r.json(); if (alive && feed) { setSample(previous => previous?.checkpoint === feed.checkpoint ? previous : feed); setError(''); } } catch (e) { if (alive) setError((e as Error).message); } };
    void poll(); const timer = ['running', 'cancelling'].includes(status) ? setInterval(poll, 1500) : undefined; return () => { alive = false; if (timer) clearInterval(timer); };
  }, [jobId, status]);
  useEffect(() => { if (sample) { player.current.openReplay(sample.replay); player.current.replayPlaying = true; } }, [sample]);
  useEffect(() => {
    let frame = 0; let previous = performance.now();
    const draw = (now: number) => {
      const p = player.current; p.replaySpeed = speed;
      if (p.replay && p.replayTick >= p.replay.summary.ticks && !paused) p.seekReplay(0);
      p.replayPlaying = !paused; p.advanceReplay(Math.min(80, now - previous)); previous = now;
      const ctx = canvas.current?.getContext('2d'); const state = p.latest;
      if (ctx && state) {
        ctx.fillStyle = '#26362c'; ctx.fillRect(0, 0, 1000, 600);
        ctx.strokeStyle = '#354a3a'; ctx.lineWidth = 1;
        for (let x = 24; x < 1000; x += 50) { ctx.beginPath(); ctx.moveTo(x, 24); ctx.lineTo(x, 576); ctx.stroke(); }
        for (let y = 24; y < 600; y += 50) { ctx.beginPath(); ctx.moveTo(24, y); ctx.lineTo(976, y); ctx.stroke(); }
        ctx.strokeStyle = '#83956b'; ctx.strokeRect(24, 24, 952, 552);
        for (const f of state.fighters) {
          const color = f.id === 0 ? '#d7f593' : '#f09a80';
          ctx.fillStyle = '#101c15'; ctx.beginPath(); ctx.ellipse(f.x, f.y + 10, 23, 12, 0, 0, Math.PI * 2); ctx.fill();
          ctx.fillStyle = color; ctx.beginPath(); ctx.arc(f.x, f.y, 15, 0, Math.PI * 2); ctx.fill();
          ctx.strokeStyle = color; ctx.lineWidth = 3; ctx.beginPath(); ctx.moveTo(f.x, f.y); ctx.lineTo(f.x + f.aimX * 36, f.y + f.aimY * 36); ctx.stroke();
          ctx.fillStyle = '#111b14'; ctx.fillRect(f.x - 25, f.y - 33, 50, 5); ctx.fillStyle = color; ctx.fillRect(f.x - 25, f.y - 33, f.health / 2, 5);
          if (f.chargeTicks > 0) { ctx.strokeStyle = '#ffd67a'; ctx.beginPath(); ctx.arc(f.x, f.y, 22, -Math.PI / 2, -Math.PI / 2 + f.chargeTicks / 60 * Math.PI * 2); ctx.stroke(); }
        }
        for (const a of state.arrows) { const length = Math.hypot(a.vx, a.vy) || 1; ctx.strokeStyle = a.owner === 0 ? '#d7f593' : '#f09a80'; ctx.lineWidth = 3; ctx.beginPath(); ctx.moveTo(a.x, a.y); ctx.lineTo(a.x - a.vx / length * 22, a.y - a.vy / length * 22); ctx.stroke(); }
        ctx.font = '16px sans-serif'; ctx.fillStyle = '#d7f593'; ctx.fillText(`${sample?.replay.summary.firstName} · ${state.fighters[0].health} HP`, 45, 55);
        ctx.textAlign = 'right'; ctx.fillStyle = '#f09a80'; ctx.fillText(`${sample?.opponent} · ${state.fighters[1].health} HP`, 955, 55); ctx.textAlign = 'left';
      }
      frame = requestAnimationFrame(draw);
    }; frame = requestAnimationFrame(draw); return () => cancelAnimationFrame(frame);
  }, [paused, speed, sample]);
  return <section className="training-feed"><div className="section-title"><div><div className="eyebrow">WATCH THE PRACTICE</div><h3>{sample ? `Learning to face ${sample.opponent}` : (['running', 'cancelling'].includes(status) ? 'Preparing the first practice replay…' : 'Practice replay')}</h3></div><div className="feed-controls"><button className="secondary-button" onClick={() => setPaused(!paused)}>{paused ? 'Play feed' : 'Pause feed'}</button><select aria-label="Practice replay speed" value={speed} onChange={e => setSpeed(Number(e.target.value))}>{[2, 4, 8].map(n => <option value={n} key={n}>{n}× speed</option>)}</select></div></div><canvas ref={canvas} width="1000" height="600" aria-label="Accelerated replay of a sampled AI practice match" /><p>{error || (sample ? `Sampled practice replay · after ${sample.checkpoint.toLocaleString()} decisions · loops until a newer sample arrives. ${status === 'running' ? 'Training continues independently.' : 'Session ' + status + '.'}` : (['running', 'cancelling'].includes(status) ? 'A real rollout will appear here as soon as the trainer records it.' : 'No practice replay was recorded for this session. New practice sessions include this feed.'))}</p></section>;
}
