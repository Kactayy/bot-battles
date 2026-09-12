"""One bounded, user-directed training session. Output is staged until the server validates it."""
import argparse
import gzip
import hashlib
import json
import os
import time
from pathlib import Path
import numpy as np
import onnx
import onnxruntime as ort
import torch
from torch import nn
from train import Policy, clone_loss
from arena_env import ArenaBatch, ROOT, ACTION_SIZES, OBS_SIZE

OPPONENTS = ['stationary', 'strafer', 'sparring', 'rusher', 'sniper']
DRILLS = {'aim': ['stationary', 'strafer'], 'pressure': ['rusher'], 'range': ['sniper'], 'balanced': OPPONENTS}
NAMES = {'stationary': 'Target practice', 'strafer': 'Moving targets', 'sparring': 'Sparring bot', 'rusher': 'Rusher', 'sniper': 'Sniper'}
BENCHMARK = 'studio-benchmark-v1'

def write_json(path, value):
    path = Path(path); path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix(path.suffix + '.tmp')
    temporary.write_text(json.dumps(value, allow_nan=False), encoding='utf-8')
    os.replace(temporary, path)

def load_policy(directory):
    policy = Policy()
    weights = Path(directory) / 'weights.npz'
    if weights.exists():
        with np.load(weights, allow_pickle=False) as archive:
            policy.load_state_dict({key: torch.from_numpy(archive[key].copy()) for key in archive.files})
    else:
        # Import the trusted starting actor without relying on a pickle checkpoint.
        arrays = {v.name.removeprefix('model.'): onnx.numpy_helper.to_array(v).copy()
                  for v in onnx.load(str(Path(directory) / 'policy.onnx')).graph.initializer}
        state = policy.state_dict()
        for key in state:
            if key.startswith('critic.'): state[key] = torch.zeros_like(state[key])
            else: state[key] = torch.from_numpy(arrays[key])
        policy.load_state_dict(state)
    return policy

def assess(policy, bridge):
    by_opponent = {}
    policy.eval()
    for opponent in OPPONENTS:
        state = bridge.reset(range(90000, 90016), opponent, auto_reset=False)
        records = [None] * 16
        for _ in range(1801):
            with torch.no_grad(): actions = policy.action(torch.from_numpy(state['observations']), deterministic=True)[0].numpy()
            state = bridge.step(actions)
            for i, done in enumerate(state['dones']):
                if done and records[i] is None: records[i] = state['results'][i]
            if all(record is not None for record in records): break
        assert all(record is not None for record in records)
        by_opponent[opponent] = {
            'matches': 16, 'wins': sum(r['winner'] == 0 for r in records), 'draws': sum(r['winner'] is None for r in records),
            'damage': float(np.mean([r['damage'] for r in records])), 'taken': float(np.mean([r['taken'] for r in records])),
            'accuracy': sum(r['hits'] for r in records) / max(1, sum(r['shots'] for r in records)),
            'seconds': float(np.mean([r['tick'] / 60 for r in records])),
        }
    return {'benchmarkId': BENCHMARK, 'matches': 80, 'wins': sum(r['wins'] for r in by_opponent.values()),
            'accuracy': float(np.mean([r['accuracy'] for r in by_opponent.values()])),
            'damage': float(np.mean([r['damage'] for r in by_opponent.values()])),
            'taken': float(np.mean([r['taken'] for r in by_opponent.values()])), 'opponents': by_opponent}

def run(request, job_dir):
    started = time.perf_counter()
    seed = request['seed']; torch.manual_seed(seed); np.random.seed(seed)
    output = Path(request['outputDirectory']); output.mkdir(parents=True, exist_ok=True)
    progress = {'percent': 0, 'stage': 'Preparing', 'decisions': 0, 'episodes': 0, 'curve': []}
    def emit(percent, stage, **values):
        progress.update(percent=percent, stage=stage, elapsedSeconds=round(time.perf_counter() - started, 1), **values)
        write_json(job_dir / 'progress.json', progress)

    emit(3, 'Loading your chosen version')
    policy = load_policy(request['parentDirectory'])
    def record_practice(opponent, checkpoint):
        # A sampled rollout from this checkpoint, separate from the fixed assessment suite.
        with ArenaBatch() as viewer:
            state = viewer.reset([seed + checkpoint + 50000], opponent, auto_reset=False, record=True)
            while True:
                with torch.no_grad(): action = policy.action(torch.from_numpy(state['observations']), deterministic=True)[0].numpy()
                state = viewer.step(action)
                if state['dones'][0]: break
            replay = viewer.call(op='replay')
            replay['summary'].update(firstName=request['fighterName'], secondName=NAMES[opponent])
            view = {key: replay[key] for key in ['formatVersion', 'summary', 'initial', 'frames']}
            write_json(job_dir / 'feed.json', {'checkpoint': checkpoint, 'opponent': NAMES[opponent], 'replay': view})
    with ArenaBatch() as bridge:
        record_practice(DRILLS[request['drill']][0], 0)
        emit(6, 'Measuring the starting point · 80 benchmark matches')
        before = assess(policy, bridge)
        curve = [{'decisions': 0, 'wins': before['wins'], 'matches': 80}]
        emit(12, 'Preparing your practice opponents', before=before, curve=curve)
        obs_data, label_data = [], []
        for opponent in DRILLS[request['drill']]:
            state = bridge.reset(range(seed, seed + 32), opponent)
            for _ in range(32):
                obs_data.append(state['observations']); label_data.append(state['teachers'])
                state = bridge.step(state['teachers'])
        demo_obs = torch.from_numpy(np.concatenate(obs_data)); demo_actions = torch.from_numpy(np.concatenate(label_data))
        human = request.get('demonstrations', [])
        human_obs = torch.tensor([r['observation'] for r in human], dtype=torch.float32) if human else None
        human_actions = torch.tensor([r['action'] for r in human], dtype=torch.int64) if human else None
        if human:
            emit(15, f'Learning from your {len(human):,} demonstration moments')
            optimizer = torch.optim.Adam(policy.parameters(), lr=1e-4)
            for _ in range(80):
                i = torch.randint(len(human), (128,))
                loss = clone_loss(policy, human_obs[i], human_actions[i])
                optimizer.zero_grad(); loss.backward(); nn.utils.clip_grad_norm_(policy.parameters(), .5); optimizer.step()
        optimizer = torch.optim.Adam(policy.parameters(), lr=8e-5)
        total = request['decisions']; batch = 32; horizon = 128; updates = total // (batch * horizon)
        completed = 0; practice_wins = 0
        for update in range(updates):
            opponent = DRILLS[request['drill']][update % len(DRILLS[request['drill']])]
            state = bridge.reset(range(seed + 10000 + update * 32, seed + 10000 + (update + 1) * 32), opponent)
            obs_log, act_log, prob_log, reward_log, done_log, value_log = [], [], [], [], [], []
            prev_damage = np.zeros(batch); prev_taken = np.zeros(batch); prev_hits = np.zeros(batch); prev_shots = np.zeros(batch)
            policy.train()
            for _ in range(horizon):
                obs = torch.from_numpy(state['observations'])
                with torch.no_grad(): action, logp, _, value = policy.action(obs)
                state = bridge.step(action.numpy())
                results = state['results']; done = state['dones']
                damage = np.array([r['damage'] for r in results]); taken = np.array([r['taken'] for r in results])
                hits = np.array([r['hits'] for r in results]); shots = np.array([r['shots'] for r in results])
                focus = request['focus']
                reward = (damage - prev_damage) / 40 * (1.3 if focus == 'pressure' else 1)
                reward -= (taken - prev_taken) / 40 * (1.7 if focus == 'survival' else 1)
                reward -= .003 if focus == 'pressure' else .001
                if focus == 'accuracy': reward += .15 * (hits - prev_hits) - .02 * (shots - prev_shots)
                for i, ended in enumerate(done):
                    if ended:
                        completed += 1; practice_wins += int(results[i]['winner'] == 0)
                        reward[i] += 3 if results[i]['winner'] == 0 else -3 if results[i]['winner'] == 1 else 0
                prev_damage = np.where(done, 0, damage); prev_taken = np.where(done, 0, taken)
                prev_hits = np.where(done, 0, hits); prev_shots = np.where(done, 0, shots)
                obs_log.append(obs); act_log.append(action); prob_log.append(logp); value_log.append(value)
                reward_log.append(torch.tensor(reward, dtype=torch.float32)); done_log.append(torch.from_numpy(done))
            rewards = torch.stack(reward_log); dones = torch.stack(done_log); values = torch.stack(value_log)
            with torch.no_grad(): next_value = policy(torch.from_numpy(state['observations']))[1]
            advantages = torch.zeros_like(rewards); gae = torch.zeros(batch)
            for t in reversed(range(horizon)):
                mask = (~dones[t]).float(); delta = rewards[t] + .99 * next_value * mask - values[t]
                gae = delta + .99 * .95 * mask * gae; advantages[t] = gae; next_value = values[t]
            returns = (advantages + values).flatten(); adv = advantages.flatten(); adv = (adv - adv.mean()) / (adv.std() + 1e-8)
            observations = torch.stack(obs_log).reshape(-1, OBS_SIZE); actions = torch.stack(act_log).reshape(-1, 3)
            old_probs = torch.stack(prob_log).flatten()
            for _ in range(3):
                for indices in torch.randperm(len(adv)).split(512):
                    _, logp, entropy, value = policy.action(observations[indices], actions[indices])
                    ratio = (logp - old_probs[indices]).exp()
                    loss = -torch.minimum(ratio * adv[indices], ratio.clamp(.8, 1.2) * adv[indices]).mean()
                    loss += .5 * (value - returns[indices]).square().mean() - .003 * entropy.mean()
                    regularizer = torch.randint(len(demo_obs), (128,))
                    loss += .08 * clone_loss(policy, demo_obs[regularizer], demo_actions[regularizer])
                    if human:
                        i = torch.randint(len(human), (128,)); loss += .20 * clone_loss(policy, human_obs[i], human_actions[i])
                    optimizer.zero_grad(); loss.backward(); nn.utils.clip_grad_norm_(policy.parameters(), .5); optimizer.step()
            decisions = (update + 1) * batch * horizon
            record_practice(opponent, decisions)
            emit(18 + round(decisions / total * 57), f'Practising against {NAMES[opponent]}', decisions=decisions, episodes=completed, practiceWins=practice_wins)
            if update + 1 == max(1, updates // 2):
                emit(progress['percent'], 'Mid-session check · 80 benchmark matches')
                measured = assess(policy, bridge); curve.append({'decisions': decisions, 'wins': measured['wins'], 'matches': 80})
                emit(progress['percent'], 'Mid-session results recorded', curve=curve)
        emit(80, 'Final assessment · the same 80 benchmark matches')
        after = assess(policy, bridge); curve.append({'decisions': total, 'wins': after['wins'], 'matches': 80})
        emit(88, 'Saving your new version', curve=curve, after=after)
        policy.eval()
        class Actor(nn.Module):
            def __init__(self, model): super().__init__(); self.model = model
            def forward(self, observations): return self.model(observations)[0]
        actor = Actor(policy).eval()
        torch.onnx.export(actor, demo_obs[:1], str(output / 'policy.onnx'), input_names=['observations'], output_names=['logits'],
                          dynamic_axes={'observations': {0: 'batch'}, 'logits': {0: 'batch'}}, opset_version=17, dynamo=False)
        np.savez(output / 'weights.npz', **{key: tensor.detach().numpy() for key, tensor in policy.state_dict().items()})
        session = ort.InferenceSession(str(output / 'policy.onnx'), providers=['CPUExecutionProvider'])
        probes = demo_obs[:128]
        with torch.no_grad(): expected = actor(probes).numpy()
        actual = session.run(None, {'observations': probes.numpy()})[0]
        assert np.allclose(expected, actual, atol=1e-4), 'Export verification failed'
        offsets = np.cumsum([0] + ACTION_SIZES)
        assert all(np.array_equal(expected[:, offsets[i]:offsets[i+1]].argmax(1), actual[:, offsets[i]:offsets[i+1]].argmax(1)) for i in range(3))
        model_hash = hashlib.sha256((output / 'policy.onnx').read_bytes()).hexdigest()
        manifest = {'id': request['versionId'], 'name': request['fighterName'], 'rulesVersion': 'bow-arena-v1',
                    'contractVersion': 'bow-policy-v1', 'observationSize': 48, 'actionSizes': ACTION_SIZES,
                    'decisionTicks': 4, 'sha256': model_hash, 'stage': 'player-directed-ppo', 'seed': seed}
        write_json(output / 'manifest.json', manifest)
        replays = {}
        for n, opponent in enumerate(OPPONENTS):
            emit(90 + n, f'Recording a match against {NAMES[opponent]}')
            state = bridge.reset([90000], opponent, auto_reset=False, record=True)
            while True:
                with torch.no_grad(): action = policy.action(torch.from_numpy(state['observations']), deterministic=True)[0].numpy()
                state = bridge.step(action)
                if state['dones'][0]: break
            replay = bridge.call(op='replay')
            replay['summary'].update(firstName=f"{request['fighterName']} · v{request['number']}", secondName=NAMES[opponent], modelHash=model_hash)
            replay_dir = output / 'replays'; replay_dir.mkdir(exist_ok=True)
            with gzip.open(replay_dir / f"{replay['summary']['id']}.json.gz", 'wt', encoding='utf-8') as file: json.dump(replay, file)
            write_json(replay_dir / f"{replay['summary']['id']}.meta.json", replay['summary'])
            replays[opponent] = replay['summary']['id']
        result = {'metrics': after, 'before': before, 'curve': curve, 'replays': replays, 'episodes': completed,
                  'decisions': total, 'elapsedSeconds': round(time.perf_counter() - started, 2), 'humanSamples': len(human), 'sha256': model_hash}
        write_json(output / 'result.json', result)
        emit(98, 'Checking and registering your version', after=after, curve=curve)

if __name__ == '__main__':
    parser = argparse.ArgumentParser(); parser.add_argument('--request'); parser.add_argument('--baseline', action='store_true'); args = parser.parse_args()
    if args.baseline:
        torch.manual_seed(0)
        with ArenaBatch() as bridge:
            metrics = assess(load_policy(ROOT / 'models/bow-v1'), bridge)
        write_json(ROOT / 'models/bow-v1/studio-benchmark.json', metrics)
        print(json.dumps(metrics, indent=2))
    else:
        path = Path(args.request); request = json.loads(path.read_text(encoding='utf-8-sig'))
        run(request, path.parent)
