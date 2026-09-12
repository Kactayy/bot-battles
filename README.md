# Bot Battles — Train. Compete. Adapt.

A working single-server AI competition alpha: home/onboarding, accounts, private training studios, learning from live human play, accelerated practice replays, ranked AI matchmaking, leaderboards, personal stats, and elimination tournaments. Combat remains the same 2D bow arena. There are no payments, purchasable stats, or economy features.

## Run

Requires Node.js 20.19+ and the .NET 9 SDK (the SDK already installed on the development machine). Before a public deployment, move to a supported .NET LTS release.

```sh
npm install
npm run dev
```

Open http://127.0.0.1:5173. The home page offers account creation or a guest arena trial. Creating an account gives you a personal trained fighter. The development launcher starts both the React/Phaser client and the C# server. Stop it with Ctrl+C.

To build and serve without the development client:

```sh
npm run build
npm start
```

Then open http://127.0.0.1:5080. The build must exist before starting the server to serve the compiled client.

## Controls

| Action | Control |
| --- | --- |
| Move | WASD or arrow keys |
| Aim | Mouse |
| Draw bow | Hold left mouse button over the arena |
| Fire | Release left mouse button |
| Pause / resume | Escape or the toolbar button |
| New duel | Restart / Another duel |
| Touch movement | Drag the left pad |
| Touch bow | Drag the right pad to aim; hold to draw, release to fire |

Leaving the browser window pauses the duel. Reconnecting creates a new session. Live sessions are in memory; completed, restarted, and disconnected matches are saved in `data/replays` on this computer.

The crosshair shows an amber draw-progress ring, turns green with an extra ring at full draw, and shows coral recovery progress. Combat balance is unchanged.

Choose **Bow apprentice** from the Opponent menu before a match (or while paused). Changing opponents starts a fresh session. Its weights are loaded and hash-checked by the C# server; no Python process is required to play it.

Under **Saved matches**, select **Watch**. Replay controls support pause/play, seeking, and 0.25×–4× speed. **Back to game** returns to your live session, which remains paused if you opened a recording during a match. Replays also have a JSON download. A verified learned-fighter demonstration is included in the local recordings.

## Initial rules

- Arena: 1000 × 600 units, 24-unit boundary, 28 × 28 fighter collision boxes.
- Both fighters: 100 health, 235 units/second movement, normalized diagonal movement.
- Drawing reduces movement to 65% speed.
- Draw: minimum 6 ticks (0.1 seconds), maximum 60 ticks (1 second). Full draw remains held until released.
- Arrow speed: 460–800 units/second; damage: rounded `18 + 22 × chargeFraction`.
- Recovery: 24 ticks (0.4 seconds), no drawing or firing during recovery.
- Arrows use swept segment/AABB collision to avoid passing through targets between ticks.
- 120-second rounds. Knockout wins; at timeout, higher remaining health wins. Equal health or simultaneous knockout is a draw.
- No dodge, cover, other weapons, or randomized stats in this slice. Progress comes from training and comparing saved AI versions.

## Project structure

- `client/src/main.tsx`: React interface, lifecycle, HUD, and touch controls.
- `client/src/ArenaScene.ts`: Phaser rendering and keyboard/mouse input. No authoritative combat here.
- `client/src/protocol.ts`: typed snapshot/input contracts and WebSocket client.
- `server/BotBattles.Simulation`: fixed-step, headless C# combat and seeded scripted bot.
- `server/BotBattles.Server`: ASP.NET Core, one isolated arena per WebSocket connection, 60 simulation ticks/second and 30 snapshots/second.
- `server/BotBattles.Worker`: persistent batched headless training process using the same simulation.
- `server/BotBattles.Inference`: validated ONNX loading and C# inference.
- `training`: Gymnasium adapter, demonstration collection, behaviour cloning, PPO, and evaluation.
- `models/bow-v1`: deployed model, metadata, evaluation results, and numerical parity probes.
- `tests/BotBattles.Simulation.Tests`: executable combat checks, with no external test dependencies.

## Verification

```sh
npm test
npm run test:inference
npm run build
```

With the server running, test the real protocol:

```sh
node scripts/smoke.mjs
```

Tests cover combat, immutable snapshots, recorded-action reproducibility through pause/resume and JSON serialization, observation contracts, and 128 numerical/action comparisons between PyTorch and C# ONNX. The integration check exercises actual replay persistence and verification, demonstration export, and a completed match against the learned opponent.

## Train and evaluate

The bundled model is already trained. To reproduce the experiment on Windows:

```sh
python -m venv --system-site-packages .venv
.venv/Scripts/python.exe -m pip install -r training/requirements.txt
npm run build:worker
.venv/Scripts/python.exe training/test_bridge.py
.venv/Scripts/python.exe training/train.py
.venv/Scripts/python.exe training/evaluate_heldout.py
npm run test:inference
```

`--system-site-packages` reuses the installed PyTorch on this development machine. Omit it for a fully isolated environment and install all requirements. The recorded run used PyTorch 2.7.0, NumPy 2.2.2, and CPU training with four threads. The reproduction command replaces the starter artifact in `models/bow-v1`; regenerate its studio benchmark with `.venv/Scripts/python.exe training/session.py --baseline` afterwards. Browser training instead creates separate, immutable versions in `data/studio/versions` and never overwrites its starting version.

## Training studio (step 5)

Open **Train** after signing in. Your fighter starts with a measured, trained bow policy. The first account can explicitly import the original local fighters using the studio's import button; their models and history are preserved.

1. Choose a drill and the behaviour you want to reward. Start with a quick experiment.
2. Optionally open **Teach by example**, record a human duel, and select up to three saved recordings. Finish or restart the duel to save it, then return to the studio. Poor demonstrations can make the model worse.
3. Start training. The screen shows actual practice decisions, completed matches, measured benchmark checkpoints, and elapsed time. The job runs locally and continues if you navigate away or refresh; keep the server running.
4. Review the new version: wins, accuracy, damage, five matchup breakdowns, and watchable assessment replays. A suggested drill targets its weakest matchup.
5. Select **Deploy** when you want to use that version, then **Challenge my AI**. Select an older version and deploy it to roll back. Existing duels keep their loaded version; a new challenge uses the current deployment.

All comparisons use the same 80 deterministic benchmark matches (16 per opponent), with separate practice seeds. Repeated tuning against this suite can overfit; it is feedback, not an unseen skill rating or a promise of improvement. Milestones reflect actual completed sessions and benchmark gains. Models begin from a shared trained starter, not a blank neural network.

The local studio supports 20 named fighters per account, one training job at a time, and bounded sessions of 8,192 / 24,576 / 65,536 practice decisions. Jobs time out after ten minutes. Cancellation and server interruption preserve previous versions; interrupted jobs can be restarted as a new session. Status and version metadata persist in the SQL `documents` table; the old `data/studio/state.json` is imported once and retained as a migration backup. Per-session requests, progress, and logs live in `data/studio/jobs`. Export parity and deterministic replay verification must pass before a new version appears.

**Teach by playing** now uses real observations/actions from the current authoritative human duel. After six seconds of play, or at round end, the server submits the recording to imitation learning followed by bounded practice. At least eight usable aiming moments are required. The arena indicates collection, learning, and a ready version. Restart to face the newly learned model; its weights stay fixed within each round so recordings remain reproducible. Up to four learning batches can be attempted per teaching connection. This is learning from demonstrations, not adversarial online PPO against the human. Ranked deployment remains an explicit choice.

Practice sessions record a sample rollout at the starting checkpoint and after each PPO update. The studio automatically plays the newest sample at 4× speed, with 2×/8× and pause controls. Samples are clearly labelled as looping replays; playback does not slow or control the training process.

After building the server and Release worker, start an isolated test server in a separate terminal with `npm run test:server`. It uses `data/integration-platform.db` and port 5081, leaving the actual platform's account database untouched. Then run:

```sh
npm run test:integration
npm run test:studio
npm run test:platform
```

The studio test creates/reuses **Practice partner**, trains with a human recording, verifies five replays, checks the model served to a live challenge, then tests rollback, cancellation, invalid choices, and cross-site request rejection. It intentionally retains the resulting versions for inspection.

See `training/README.md` for the contract, algorithm, results, and limitations. `Arena.Step(firstInput, secondInput)` remains the only combat implementation. Python communicates with a persistent C# process using batched inputs, and the server runs the exported ONNX directly.

Snapshots carry `bow-arena-v1`. Recordings include the initial state, seed, exact per-tick actions, draw cancellations from pauses, snapshots every six ticks, state hashes every 60 ticks, and a final state. Model-backed matches include the model hash. Identical inputs reproduce checkpoints on the supported runtime; cross-platform bit-exactness is not guaranteed. Playback uses snapshots, so it does not depend on rerunning a model.

`GET /api/replays/{id}/verify` re-simulates a recording and checks its hashes. `GET /api/replays/{id}/demonstrations` exports pre-action observations and the human's raw actions. The raw human action format is deliberately distinguished from the narrower categorical model action format.

## Competition and persistence

- **Accounts:** usernames/passwords, salted PBKDF2-SHA256 hashes (600,000 iterations), revocable 14-day server sessions, HttpOnly/SameSite cookies, and authentication rate limits. Each account sees and changes only its own fighters and training jobs. Human demonstrations are private; competitive replays are public.
- **Ranked:** one queue entry per coach, a locked deployed model version, and matchmaking by rating with a widening search range. Entries expire after 30 minutes. One server worker runs two legs with swapped sides; a series win/draw/loss updates coach Elo with K=32. Every player starts at 1000. The first five series are labelled provisional; they use the same K. Creating fighters does not reset rating.
- **Tournaments:** 4- or 8-place registration, one fighter per coach, host-only start with 2/4/8 entrants, model locking, automatic round advancement, and a persisted champion. Each match has two legs. Ties use total damage, then a recorded seeded draw if damage is equal. Tournament results do not affect ranked rating.
- **Stats:** wins/losses/draws, competitive accuracy, damage, recent rating changes, and watchable two-leg match histories. Leaderboard displays the top 100; recent match lists display the latest 100 global records. A selected tournament fetches its complete bracket separately.
- **Database:** `data/platform.db` uses SQLite WAL, foreign keys, a versioned schema, and transactions. Accounts, sessions, ownership, queue entries, rating/stat updates, match results, tournaments, and studio metadata persist there. Large immutable model/replay artifacts remain on disk under `data/studio/versions` and `data/replays`. No SQL Server installation is required for this alpha. `BB_DATABASE_PATH` overrides the database file for isolated testing.
- **Recovery:** pending matches and queued entries survive restarts. Claimed matches are returned to pending at startup. Results, both players' ratings/stats, and bracket advancement settle in one transaction, preventing half-applied or duplicate results. Failed verification makes no rating change. Interrupted training preserves its starting model.

Run **one app instance per database** in this alpha. A multi-worker deployment needs durable distributed claims and a production job queue. Password reset/email verification, operator moderation, anti-collusion measures, replay pagination, season resets, and public-launch operations remain future work. There is no human-versus-human live networking; multiplayer here means coaches entering their AIs against each other.

See [SETUP.md](SETUP.md) for inviting testers, importing existing fighters, backups, and the remaining external setup for a public beta.
