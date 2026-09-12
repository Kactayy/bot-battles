# First learned bow fighter

The combat rules are unchanged. `Arena.Step` is used by both the playable server and the headless worker. The first model is bootstrapped from scripted demonstrations, then fine-tuned with PPO. It is not a model learned from scratch or from human demonstration data.

## Reproduce

From the repository root, build with `npm run build:worker`, then run `.venv/Scripts/python.exe training/train.py`. Defaults are seeds 7, 19, and 31, 49,152 shared demonstration decisions, 1,200 behaviour-cloning updates per seed, and 65,536 PPO decisions per seed. This uses the CPU and does not rent cloud compute.

Run `.venv/Scripts/python.exe training/evaluate_heldout.py` for additional opponent behaviours excluded from training/selection. `npm run test:inference` checks the exported model against saved PyTorch outputs and completes a C#-only match. Add `-- --save-demo` when invoking the inference test directly through dotnet to save its verified replay.

The `.pt` checkpoints in `training/runs` are local training products. The playable server only loads the hash-checked `models/bow-v1/policy.onnx` and its manifest. Do not load untrusted PyTorch pickle checkpoints.

## Observation contract: bow-policy-v1

48 float32 values. Fighter 1's coordinates and vectors are rotated 180 degrees so the policy has the same perspective from either starting side. The empty rectangular arena has full visibility; there is no hidden opponent state or cover in these rules.

| Indices | Values |
| --- | --- |
| 0–1 | Self x/1000 and y/600 in canonical perspective |
| 2–3 | Self velocity /235 |
| 4–6 | Self health/100, draw ticks/60, recovery ticks/24 |
| 7–8 | Self aim unit vector |
| 9–10 | Relative opponent x/1000, y/600 |
| 11–12 | Opponent velocity /235 |
| 13–15 | Opponent health, visible draw, recovery, normalized as above |
| 16–17 | Opponent aim unit vector |
| 18–19 | Distance/1000, remaining round fraction |
| 20–23 | Distances to left/right/top/bottom walls, normalized by arena dimensions |
| 24–47 | Four nearest arrows, six values each: relative x/1000, y/600, vx/800, vy/800, enemy-owner flag, presence mask |

Arrows are ordered by squared distance, then ID; missing slots are zero-filled, and further arrows are omitted. Rectangular wall distances replace raycasting for this obstacle-free ruleset. No LSTM is needed for this first fully observable experiment.

## Action contract

Three categorical heads: `[9,25,2]`, output as 36 logits.

- Movement: stationary plus eight compass directions; diagonal speed is normalized by the simulator.
- Aim: 25 offsets from the **current visible opponent bearing**, spaced 0.05 radians from −0.6 to +0.6. This reduces the initial learning problem. The decoder does not predict future positions; the learned offset must account for movement.
- Bow: hold draw or release. Existing minimum draw, recovery, speed, and damage rules still apply.

Decisions occur every four simulation ticks (15 Hz). The decoded action, including its aim vector, is held for those ticks. Human input is not restricted to this categorical action space.

## Training and evaluation

The persistent C# worker accepts one line of JSON per request: `reset` creates a batch with explicit seeds and opponent type; `step` applies one action per environment for four ticks. Training auto-resets completed episodes; evaluation disables automatic reset and keeps final states. Python owns the network and optimizer, never the combat rules.

The demonstration teacher predicts movement and chooses an aim offset through the same action decoder. Its labels are collected against stationary targets, non-firing strafers, and the original sparring bot. Small movement/aim perturbations broaden the visited states. Behaviour cloning uses weighted categorical cross-entropy.

PPO uses a 32-environment batch, 128-decision rollouts, generalized advantage estimates, clipped policy updates, a value baseline, and demonstration regularization. Reward per decision is damage dealt/40 minus damage taken/40 minus 0.001, plus +3 for a win or −3 for a loss. There is no reward for merely aiming at the target.

Validation seeds 20000–20011 select between cloned and PPO checkpoints and between training seeds. Test seeds 50000–50031 do not participate in selection. All three runs use the same held-out test scenarios so results are paired, not 96 distinct seeds. Additional rusher/sniper behaviours use seeds 70000–70031 and are excluded from training and selection.

Recorded results in `models/bow-v1/evaluation.json`:

| Training seed | Stationary wins | Strafer wins | Sparring wins |
| --- | --- | --- | --- |
| 7 | 32/32 | 32/32 | 31/32 (one simultaneous draw) |
| 19 | 32/32 | 32/32 | 32/32 |
| 31 | 32/32 | 32/32 | 31/32 |

The initial untrained networks won no validation matches. Behaviour cloning already achieved strong results; this short experiment does **not** establish that PPO consistently improves on cloning. The selected model is seed 7 after PPO, selected by validation scores. C# inference matches all 128 saved PyTorch action probes with maximum logit error below 0.00001.

On this development machine, demonstration collection measured approximately 130,000 aggregate simulation ticks/second across 32 environments, including JSON bridge and observation/teacher overhead. The complete recorded experiment took about 42 seconds after dependencies and the worker were built. These are one local CPU measurement, not a cloud cost estimate or production capacity commitment. Only four CPU training threads were used.

The arena, opponents, and network are intentionally small. Success on this pool does not establish broad tactical ability, robustness against humans, or a sustainable competitive meta. Unseen-opponent results are stored separately in `models/bow-v1/unseen-opponents.json`. A stronger evaluation league and longer training are later work.

The frozen selected model won **16/32** against the unseen close-range rusher and **4/32** against the unseen predictive sniper. These results reveal limited generalization despite its strong sparring-bot results. Neither opponent's evaluation influenced training or checkpoint selection.

## Human demonstrations

Replay recordings preserve the first fighter's exact raw actions and pre-action observations. The export endpoint supplies those pairs with version tags. The studio importer samples every four ticks, quantizes movement to eight directions or idle, and accepts aim offsets only within ±0.6 radians of the current opponent bearing. Out-of-range moments are skipped, not clipped, and their count is shown to the player. At least eight usable moments are required. This approximation does not reproduce arbitrary human actions exactly.

## Player-directed sessions

`session.py` loads an immutable studio parent (safe NumPy weights, or actor weights from its trusted ONNX), optionally performs 80 human-cloning updates, then runs bounded PPO. Drills choose stationary/strafer, rusher, sniper, or a rotation through all five. Unlike the original frozen experiment above, studio training can explicitly practise against rusher and sniper.

The coaching focus changes reward: pressure multiplies dealt damage reward by 1.3 and the time penalty by three; survival multiplies damage-taken penalty by 1.7; accuracy adds 0.15 per hit and subtracts 0.02 per shot. Balanced uses the original reward. Teacher regularization has weight 0.08; selected human examples add 0.20 regularization. These are coaching incentives, not guarantees of the resulting style.

Every version is measured against `studio-benchmark-v1`, five opponents with seeds 90000–90015, before training, midway, and afterwards. Practice seeds are separately generated. The feedback suite is deliberately reused for comparison and is not a held-out generalization test. The final checkpoint is saved even if it regresses; deployment is the player's explicit choice. Five seed-90000 matches are recorded, one per opponent, rather than cherry-picking wins.

Output is staged per job, with 128 ONNX logit/action parity probes before publication. The C# host verifies model metadata/hash and all recorded simulation checkpoints before registering the version. Accounts own private studios in the platform database. No uploaded executable code, model pickle, or paid compute is involved.

Teaching mode supplies an authoritative partial/full recording of the current human duel to this same importer while play continues. These are human demonstrations, not fabricated trajectories or adversarial online PPO. Updated policies become available on the next round restart; ranked deployment is still explicit. A teaching connection allows up to four bounded learning attempts, and the global training slot remains exclusive.

`feed.json` contains a sampled rollout from the starting policy and each updated checkpoint, with a seed separate from the benchmark. It includes only the playback fields. The browser displays the newest available sample at accelerated speed and identifies the checkpoint; this is a sampled replay feed, not a rendering of every parallel environment.
