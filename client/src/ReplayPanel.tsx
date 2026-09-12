import { useEffect, useState } from 'react';
import { ArenaConnection, type ReplaySummary } from './protocol';
import { arenaAudio } from './audio';

export function ReplayPanel({ connection, refreshKey }: { connection: ArenaConnection; refreshKey: string }) {
  const [replays, setReplays] = useState<ReplaySummary[]>([]);
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(false);
  const load = async () => {
    try {
      const response = await fetch('/api/replays');
      if (!response.ok) throw new Error('Could not load saved matches.');
      setReplays(await response.json()); setError('');
    } catch (e) { setError(e instanceof Error ? e.message : 'Could not load replays.'); }
  };
  useEffect(() => { void load(); }, [refreshKey]);
  const watch = async (id: string) => {
    setLoading(true); setError('');
    try {
      const response = await fetch(`/api/replays/${id}`);
      if (!response.ok) throw new Error('This replay is not available yet. Refresh the list and try again.');
      connection.openReplay(await response.json());
      document.querySelector('.arena-panel')?.scrollIntoView({ block: 'start', behavior: 'smooth' });
    } catch (e) { setError(e instanceof Error ? e.message : 'Could not open replay.'); }
    finally { setLoading(false); }
  };
  return <section className="replay-library" aria-label="Saved matches">
    <div className="replay-heading"><div><h2>Saved matches</h2><p>Finished and interrupted duels are recorded on this computer.</p></div><button className="secondary-button" onClick={() => void load()}>Refresh</button></div>
    {error && <p role="alert" className="replay-error">{error}</p>}
    {replays.length === 0 ? <p className="replay-empty">Play a duel to create your first recording.</p> :
      <div className="replay-list">{replays.map(replay => <div className="replay-row" key={replay.id}>
        <div><strong>{replay.firstName} <span>vs</span> {replay.secondName}</strong><small>{new Date(replay.createdAt).toLocaleString()} · {(replay.ticks / 60).toFixed(1)}s · {replay.reason === 'knockout' || replay.reason === 'time' ? replay.winner === null ? 'Draw' : `${replay.winner === 0 ? replay.firstName : replay.secondName} won` : 'Interrupted'}</small></div>
        <div className="replay-row-actions"><a href={`/api/replays/${replay.id}`} download={`bow-replay-${replay.id}.json`}>Download</a><button className="secondary-button" disabled={loading} onClick={() => void watch(replay.id)}>Watch</button></div>
      </div>)}</div>}
  </section>;
}

export function PlaybackControls({ connection }: { connection: ArenaConnection }) {
  const replay = connection.replay;
  if (!replay) return null;
  const format = (ticks: number) => `${Math.floor(ticks / 3600)}:${Math.floor(ticks / 60 % 60).toString().padStart(2, '0')}`;
  return <div className="playback-controls" aria-label="Replay controls">
    <div className="playback-top"><strong>REPLAY <span>{replay.summary.firstName} vs {replay.summary.secondName}</span></strong><button className="secondary-button" onClick={() => connection.closeReplay()}>Back to game</button></div>
    <div className="playback-timeline">
      <button className="secondary-button" onClick={() => { arenaAudio.unlock(); connection.toggleReplay(); }}>{connection.replayPlaying ? 'Pause replay' : connection.replayTick >= replay.summary.ticks ? 'Replay again' : 'Play replay'}</button>
      <input aria-label="Replay position" type="range" min="0" max={replay.summary.ticks} step="1" value={Math.floor(connection.replayTick)} onChange={e => connection.seekReplay(Number(e.target.value))} />
      <span>{format(connection.replayTick)} / {format(replay.summary.ticks)}</span>
      <select aria-label="Replay speed" value={connection.replaySpeed} onChange={e => { connection.replaySpeed = Number(e.target.value); connection.seekReplay(connection.replayTick); }}>
        {[.25, .5, 1, 2, 4].map(speed => <option key={speed} value={speed}>{speed}×</option>)}
      </select>
    </div>
  </div>;
}
