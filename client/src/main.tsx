import React, { useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import Phaser from 'phaser';
import { ArenaScene } from './ArenaScene';
import { ArenaConnection, type Fighter } from './protocol';
import { arenaAudio } from './audio';
import './style.css';
import './platform.css';
import { ReplayPanel, PlaybackControls } from './ReplayPanel';
import { TrainingStudio } from './TrainingStudio';
import { Platform, AccountPage, api, type Account, type Page } from './Platform';

const connection = new ArenaConnection();

function Icon({ name, size = 18 }: { name: 'bow' | 'sound' | 'mute' | 'restart' | 'pause' | 'play' | 'arrow'; size?: number }) {
  return <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    {name === 'bow' && <><path d="M6 3q19 9 0 18l6-9z" /><path d="M2 12h19m-4-4 4 4-4 4" /></>}
    {name === 'restart' && <><path d="M3 10a9 9 0 1 1 2 8M3 4v6h6" /></>}
    {name === 'pause' && <><path d="M8 5v14M16 5v14" strokeWidth="3" /></>}
    {name === 'play' && <path d="m8 4 12 8-12 8z" />}
    {name === 'arrow' && <path d="M4 12h16m-6-6 6 6-6 6" />}
    {(name === 'sound' || name === 'mute') && <><path d="M4 9h4l5-4v14l-5-4H4z" />{name === 'sound' ? <><path d="M17 8a6 6 0 0 1 0 8m3-11a10 10 0 0 1 0 14" /></> : <path d="m17 9 5 6m0-6-5 6" />}</>}
  </svg>;
}

function FighterHud({ fighter, opponent = false, name, learned = false }: { fighter?: Fighter; opponent?: boolean; name?: string; learned?: boolean }) {
  const health = fighter?.health ?? 100;
  return <div className={`fighter-hud ${opponent ? 'opponent' : ''}`}>
    <div className="fighter-icon"><Icon name="bow" size={24} /></div>
    <div className="fighter-info">
      <div className="fighter-title"><span>{name ?? (opponent ? 'Sparring bot' : 'You')}</span><span className="health-number">{health}<small> / 100</small></span></div>
      <div className="health-track" role="meter" aria-label={`${opponent ? 'Bot' : 'Your'} health`} aria-valuenow={health} aria-valuemin={0} aria-valuemax={100}><div style={{ width: `${health}%` }} /></div>
      <div className="fighter-subtitle">{learned ? 'LEARNED FIGHTER' : opponent ? 'SCRIPTED OPPONENT' : 'HUMAN CONTROLLED'}</div>
    </div>
  </div>;
}

function TouchPad({ kind }: { kind: 'move' | 'aim' }) {
  const [offset, setOffset] = useState({ x: 0, y: 0 });
  const pointer = useRef<number | null>(null);
  const update = (event: React.PointerEvent<HTMLDivElement>) => {
    const rect = event.currentTarget.getBoundingClientRect();
    const x = (event.clientX - rect.left - rect.width / 2) / (rect.width * .38);
    const y = (event.clientY - rect.top - rect.height / 2) / (rect.height * .38);
    const scale = Math.max(1, Math.hypot(x, y));
    setOffset({ x: x / scale * 24, y: y / scale * 24 });
    if (kind === 'move') {
      connection.input.moveX = x / scale;
      connection.input.moveY = y / scale;
      connection.touchMoving = true;
    } else {
      if (Math.hypot(x, y) > .15) { connection.input.aimX = x / scale; connection.input.aimY = y / scale; }
      connection.input.draw = true;
    }
  };
  const release = (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.pointerId !== pointer.current) return;
    pointer.current = null;
    setOffset({ x: 0, y: 0 });
    if (kind === 'move') { connection.touchMoving = false; connection.input.moveX = connection.input.moveY = 0; }
    else connection.input.draw = false;
  };
  return <div className="touch-control"><div className={`touch-pad ${kind}`} role="group" aria-label={kind === 'move' ? 'Drag to move' : 'Drag to aim, release to shoot'}
    onPointerDown={event => {
      if (connection.replay || connection.latest?.status !== 'playing' || pointer.current !== null) return;
      pointer.current = event.pointerId;
      event.currentTarget.setPointerCapture(event.pointerId);
      arenaAudio.unlock();
      update(event);
    }}
    onPointerMove={event => { if (event.pointerId === pointer.current) update(event); }}
    onPointerUp={release} onPointerCancel={release} onLostPointerCapture={release}>
    <span className="touch-knob" style={{ transform: `translate(${offset.x}px, ${offset.y}px)` }}><Icon name={kind === 'move' ? 'arrow' : 'bow'} /></span>
  </div><span>{kind === 'move' ? 'MOVE' : 'AIM · RELEASE TO FIRE'}</span></div>;
}

function App() {
  const [view, setView] = useState<Page>('home');
  const [account, setAccount] = useState<Account | null>(null);
  const [accountReady, setAccountReady] = useState(false);
  const navigate = (page: Page) => { setView(page === 'studio' && !account ? 'account' : page); };
  const watch = async (id: string) => { const response = await fetch(`/api/replays/${id}`); if (!response.ok) throw new Error('This replay could not be opened.'); connection.openReplay(await response.json()); setView('arena'); };
  const [, refresh] = useState(0);
  const [muted, setMuted] = useState(false);
  const [modelAvailable, setModelAvailable] = useState(false);
  const gameContainer = useRef<HTMLDivElement>(null);
  useEffect(() => {
    void api('/api/account').then(setAccount).catch(() => setAccount(null)).finally(() => setAccountReady(true));
    const unsubscribe = connection.subscribe(() => refresh(value => value + 1));
    connection.connect();
    void fetch('/api/models').then(r => r.json()).then(model => setModelAvailable(model.id === 'bow-v1')).catch(() => setModelAvailable(false));
    return () => { unsubscribe(); connection.disconnect(); };
  }, []);
  useEffect(() => {
    window.scrollTo(0, 0);
    if (view !== 'arena') return;
    const game = new Phaser.Game({
      type: Phaser.AUTO,
      parent: gameContainer.current!,
      width: 1000,
      height: 600,
      backgroundColor: '#c7d1bc',
      antialias: true,
      scale: { mode: Phaser.Scale.FIT, autoCenter: Phaser.Scale.CENTER_BOTH },
      scene: new ArenaScene(connection),
      audio: { noAudio: true },
      render: { powerPreference: 'low-power' },
    });
    return () => { connection.clearInput(); if (connection.latest?.status === 'playing' && !connection.replay) connection.command('pause'); connection.replayPlaying = false; game.destroy(true); };
  }, [view]);

  const state = connection.latest;
  const replay = connection.replay;
  const status = state?.status ?? 'ready';
  const connected = connection.status === 'connected' && !!state;
  const player = state?.fighters[0];
  const seconds = Math.max(0, Math.ceil(((state?.durationTicks ?? 7200) - (state?.tick ?? 0)) / 60));
  const timer = `${Math.floor(seconds / 60).toString().padStart(2, '0')}:${(seconds % 60).toString().padStart(2, '0')}`;
  const won = state?.winner === 0;
  const draw = state?.winner == null;
  const accuracy = player?.shots ? Math.round(player.hits / player.shots * 100) : 0;
  const command = (type: string) => { arenaAudio.unlock(); connection.command(type); };
  const toggleSound = () => { arenaAudio.unlock(); arenaAudio.muted = !muted; setMuted(!muted); };

  return <div className="app-shell">
    <header className="masthead">
      <a className="brand" href="/" aria-label="Bot Battles home"><span className="brand-icon"><Icon name="bow" size={26} /></span><span>BOT<span className="brand-light">BATTLES</span></span></a>
      <div className="account-nav">{account ? <><button onClick={() => navigate('profile')}>{account.username} ↗</button><button onClick={async () => { await api('/api/account/logout', {}); setAccount(null); connection.fighterId = ''; connection.learnFromPlayer = false; connection.opponent = 'sparring'; connection.connect(); setView('home'); }}>Sign out</button></> : <button disabled={!accountReady} onClick={() => navigate('account')}>Join / Sign in →</button>}<span className="alpha-tag">ALPHA</span></div>
    </header>
    <nav className="studio-nav" aria-label="Main navigation">{([['home', 'Home'], ['studio', 'Train'], ['arena', 'Play'], ['ranked', 'Ranked'], ['leaderboard', 'Leaderboard'], ['tournaments', 'Tournaments'], ['profile', 'My stats']] as [Page, string][]).map(([page, label]) => <button key={page} aria-current={view === page ? 'page' : undefined} onClick={() => navigate(page)}>{label}</button>)}</nav>

    <main>
      {view === 'account' ? <AccountPage onAccount={setAccount} navigate={setView} /> : !['studio', 'arena'].includes(view) ? <Platform key={account?.id ?? 'guest'} page={view} account={account} navigate={navigate} onWatch={watch} /> : view === 'studio' ? <TrainingStudio key={account?.id} onPlay={(id, name, training) => { connection.fighterId = id; connection.trainedName = name; connection.opponent = 'learned'; connection.learnFromPlayer = training; connection.connect(); setView('arena'); }} onDemonstrate={() => { connection.opponent = 'sparring'; connection.learnFromPlayer = false; connection.connect(); setView('arena'); }} onWatch={watch} /> : <>
      {!replay && state?.learning && <div className="live-training-banner" role="status"><span className={state.learning.state === 'running' ? 'training-pulse' : ''} /> <strong>TEACHING MODE</strong><span>{state.learning.status}</span><span>{state.learning.samples} usable moments · {state.learning.updates}/{state.learning.limit} learning batches</span><button className="secondary-button" onClick={() => navigate('studio')}>Review learning →</button></div>}
      {!replay && state?.learning && <p className="teaching-note">Your movement, aim, and draw timing become examples while you play. Learning begins after 6 seconds or at round end. Restart when a version is ready to face the updated AI. Ranked deployment changes only when you choose it.</p>}
      <div className="arena-heading"><div><div className="eyebrow">THE TRAINING GROUNDS</div><h1>Bow arena<span className="mode-tag">1 VS 1</span></h1></div>
        <div className="arena-actions">
          <button className="icon-button" onClick={toggleSound} title={muted ? 'Enable sound' : 'Mute sound'} aria-label={muted ? 'Enable sound' : 'Mute sound'} aria-pressed={muted}><Icon name={muted ? 'mute' : 'sound'} /></button>
          <select className="opponent-select" aria-label="Opponent" disabled={!!replay || status === 'playing'} value={connection.opponent} onChange={e => { connection.opponent = e.target.value as 'sparring' | 'learned'; connection.connect(); }}>
            <option value="sparring">Sparring bot</option><option value="learned" disabled={!modelAvailable}>{connection.trainedName}{modelAvailable ? '' : ' (unavailable)'}</option>
          </select>
          <button className="secondary-button" aria-label={status === 'paused' ? 'Resume duel' : 'Pause duel'} disabled={!!replay || !connected || status === 'ready' || status === 'ended'} onClick={() => command(status === 'paused' ? 'resume' : 'pause')}><Icon name={status === 'paused' ? 'play' : 'pause'} /><span>{status === 'paused' ? 'Resume' : 'Pause'}</span></button>
          <button className="secondary-button restart-button" aria-label="Restart duel" disabled={!!replay || !connected || status === 'ready'} onClick={() => command('restart')}><Icon name="restart" /><span>Restart</span></button>
        </div>
      </div>

      <section className="arena-panel" aria-label="Playable bow duel">
        <div className="match-hud">
          <FighterHud fighter={player} name={replay?.summary.firstName} learned={!!replay?.summary.modelHash && replay.summary.firstName !== 'You'} />
          <div className={`match-clock ${seconds <= 20 ? 'urgent' : ''}`}><span>{timer}</span><small>{status === 'paused' ? 'PAUSED' : status === 'ended' ? 'ROUND OVER' : 'BOW DUEL'}</small></div>
          <FighterHud fighter={state?.fighters[1]} opponent name={state?.opponentName} learned={!!state?.modelHash && (!replay || replay.summary.firstName === 'You')} />
        </div>

        <div className={`arena-viewport ${!replay && status === 'playing' && connected ? 'is-playing' : ''}`}>
          <div className="phaser-container" ref={gameContainer} />
          {!replay && (!connected || status !== 'playing') && <div className="arena-overlay">
            <div className={`overlay-card ${status === 'ended' ? 'result-card' : ''}`}>
              {!connected ? <>
                <div className="overlay-symbol"><Icon name="bow" size={32} /></div>
                <div className="eyebrow">BOW ARENA</div>
                <h2>{connection.status === 'disconnected' ? 'Arena disconnected' : 'Opening the arena…'}</h2>
                <p>{connection.status === 'disconnected' ? 'The game server connection closed. Reconnect to start a fresh duel.' : 'Getting your opponent ready.'}</p>
                {connection.status === 'disconnected' && <button className="primary-button" onClick={() => connection.connect()}>Reconnect <Icon name="arrow" /></button>}
              </> : status === 'ready' ? <>
                <div className="overlay-symbol"><Icon name="bow" size={32} /></div>
                <div className="eyebrow">YOU VS {state?.opponentName?.toUpperCase() ?? 'SPARRING BOT'}</div>
                <h2>Make your shot count.</h2>
                <p>Keep moving. Lead your target.<br />Draw longer for a faster, stronger arrow.</p>
                <button className="primary-button" onClick={() => command('start')}>Enter arena <Icon name="arrow" /></button>
                <div className="overlay-note desktop-note">WASD to move · Mouse to aim · Hold & release to fire</div>
                <div className="overlay-note touch-note">Left pad to move · Right pad to aim & fire</div>
              </> : status === 'paused' ? <>
                <div className="eyebrow">TAKE A BREATHER</div><h2>Duel paused.</h2><p>Your opponent can wait.</p>
                <button className="primary-button" onClick={() => command('resume')}>Back to the duel <Icon name="play" /></button>
                <div className="overlay-note">The game pauses when you leave the window.</div>
              </> : <>
                <div className="eyebrow">{state?.endReason === 'time' ? 'TIME’S UP' : 'ROUND COMPLETE'}</div>
                <h2>{draw ? 'An even match.' : won ? 'Nicely aimed.' : 'The bot takes this one.'}</h2>
                <p>{draw ? 'Neither fighter takes the win.' : won ? 'You won the duel.' : 'Try leading your shots and moving between draws.'}</p>
                <div className="result-stats"><div><strong>{player?.hits ?? 0}<small> / {player?.shots ?? 0}</small></strong><span>SHOTS LANDED</span></div><div><strong>{accuracy}<small>%</small></strong><span>ACCURACY</span></div><div><strong>{player?.damageDealt ?? 0}</strong><span>DAMAGE</span></div></div>
                <button className="primary-button" onClick={() => command('restart')}>Another duel <Icon name="restart" /></button>
              </>}
            </div>
          </div>}
        </div>

        <div className="weapon-strip">
          <div className="weapon-name"><Icon name="bow" size={22} /><div><strong>Training bow</strong><span>HOLD TO DRAW · RELEASE TO FIRE</span></div></div>
          <div className="draw-meter"><span>{player?.recoveryTicks ? 'RECOVERING' : (player?.chargeTicks ?? 0) >= 60 ? 'FULL DRAW' : player?.chargeTicks ? 'DRAWING' : 'BOW READY'}</span><div className={`draw-track ${player?.recoveryTicks ? 'recovering' : ''}`}><div style={{ width: `${player?.recoveryTicks ? (1 - player.recoveryTicks / 24) * 100 : (player?.chargeTicks ?? 0) / 60 * 100}%` }} /></div></div>
          <div className="shot-counter"><strong>{player?.hits ?? 0}<span> / {player?.shots ?? 0}</span></strong><small>SHOTS LANDED</small></div>
        </div>
      </section>
      <PlaybackControls connection={connection} />

      <div className="touch-controls"><TouchPad kind="move" /><span>Hold the aim pad<br />to draw your bow.</span><TouchPad kind="aim" /></div>
      <div className="controls-row">
        <div className="control"><span className="key-group"><kbd>W</kbd><kbd>A</kbd><kbd>S</kbd><kbd>D</kbd></span><div><strong>Move</strong><span>Arrow keys also work</span></div></div>
        <div className="control"><span className="mouse-key">↗</span><div><strong>Aim & shoot</strong><span>Hold left click, release to fire</span></div></div>
        <div className="control"><kbd className="escape-key">ESC</kbd><div><strong>Pause</strong><span>Take a moment</span></div></div>
        <div className="combat-tip">A full draw takes 1 second.<br /><strong>You move slower while drawing.</strong></div>
      </div>
      <div className="screen-reader-status" role="status" aria-live="polite">{replay ? `Replay ${connection.replayPlaying ? 'playing' : 'paused'}` : !connected ? 'Connecting to arena' : status === 'playing' ? 'Duel in progress' : status === 'ended' ? draw ? 'Duel ended in a draw' : won ? 'You won the duel' : 'The bot won the duel' : status === 'paused' ? 'Duel paused' : 'Ready to start'}</div>
      <ReplayPanel connection={connection} refreshKey={`${connection.status}-${status}-${state?.replayId ?? ''}`} />
      </>}
    </main>
    <footer><span>BOT BATTLES <span className="footer-divider">/</span> PROVING GROUNDS</span><span>One arena. Equal footing.</span></footer>
  </div>;
}

createRoot(document.getElementById('root')!).render(<App />);
