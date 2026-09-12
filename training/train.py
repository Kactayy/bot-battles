"""Small reproducible experiment: scripted demonstrations -> behaviour cloning -> PPO.

No claim of general competitive strength: report stationary, moving-target, and sparring
results separately, with validation seeds distinct from final evaluation seeds.
"""
import argparse
import copy
import gzip
import hashlib
import json
import time
from pathlib import Path
import numpy as np
import torch
from torch import nn
from torch.distributions import Categorical
from arena_env import ArenaBatch, OBS_SIZE, ACTION_SIZES, ROOT

torch.set_num_threads(4)
torch.set_num_interop_threads(1)


class Policy(nn.Module):
    def __init__(self):
        super().__init__()
        self.body = nn.Sequential(nn.Linear(OBS_SIZE, 128), nn.Tanh(), nn.Linear(128, 128), nn.Tanh())
        self.actor = nn.Linear(128, sum(ACTION_SIZES))
        self.critic = nn.Linear(128, 1)

    def forward(self, observations):
        hidden = self.body(observations)
        return self.actor(hidden), self.critic(hidden).squeeze(-1)

    def action(self, observations, actions=None, deterministic=False):
        logits, values = self(observations)
        distributions = [Categorical(logits=x) for x in logits.split(ACTION_SIZES, dim=-1)]
        if actions is None:
            actions = torch.stack([d.logits.argmax(-1) if deterministic else d.sample() for d in distributions], -1)
        log_prob = sum(d.log_prob(actions[:, i]) for i, d in enumerate(distributions))
        entropy = sum(d.entropy() for d in distributions)
        return actions, log_prob, entropy, values


def clone_loss(policy, observations, actions):
    logits, _ = policy(observations)
    return sum(weight * nn.functional.cross_entropy(part, actions[:, i])
               for i, (part, weight) in enumerate(zip(logits.split(ACTION_SIZES, -1), [.5, 1., 2.])))


def evaluate(policy, bridge, seed_start, count=24):
    report = {}
    policy.eval()
    for opponent in ['stationary', 'strafer', 'sparring']:
        state = bridge.reset(range(seed_start, seed_start + count), opponent, auto_reset=False)
        finished = np.zeros(count, dtype=bool)
        records = [None] * count
        for _ in range(1801):
            with torch.no_grad(): actions = policy.action(torch.from_numpy(state['observations']), deterministic=True)[0].numpy()
            state = bridge.step(actions)
            for i, done in enumerate(state['dones']):
                if done and not finished[i]: records[i] = state['results'][i]; finished[i] = True
            if finished.all(): break
        assert finished.all(), 'An evaluation did not terminate'
        report[opponent] = {
            'matches': count, 'wins': sum(r['winner'] == 0 for r in records),
            'draws': sum(r['winner'] is None for r in records),
            'winRate': sum(r['winner'] == 0 for r in records) / count,
            'meanDamage': round(np.mean([r['damage'] for r in records]).item(), 2),
            'meanDamageTaken': round(np.mean([r['taken'] for r in records]).item(), 2),
            'meanSeconds': round(np.mean([r['tick'] / 60 for r in records]).item(), 2),
            'accuracy': round(sum(r['hits'] for r in records) / max(1, sum(r['shots'] for r in records)), 4),
        }
    return report


def quality(report):
    return sum(r['winRate'] + .001 * r['meanDamage'] for r in report.values())


def demonstrations(bridge, decisions=49152):
    rng = np.random.default_rng(1042)
    observations, labels = [], []
    started = time.perf_counter()
    ticks = 0
    for opponent in ['stationary', 'strafer', 'sparring']:
        state = bridge.reset(range(100, 132), opponent)
        for _ in range(decisions // 96):
            observations.append(state['observations']); labels.append(state['teachers'])
            actions = state['teachers'].copy()
            # Broaden state coverage without changing the teacher labels.
            noise = rng.random(32) < .12
            actions[noise, 0] = rng.integers(0, 9, noise.sum())
            actions[noise, 1] = rng.integers(0, 25, noise.sum())
            result = bridge.step(actions)
            ticks += 32 * 4
            state = result
    elapsed = time.perf_counter() - started
    obs = torch.from_numpy(np.concatenate(observations)); acts = torch.from_numpy(np.concatenate(labels))
    print(f'Demonstrations: {len(obs):,} decisions in {elapsed:.1f}s, {ticks / elapsed:,.0f} simulation ticks/s', flush=True)
    return obs, acts, {'decisions': len(obs), 'seconds': elapsed, 'simulationTicksPerSecond': ticks / elapsed,
                       'aggregateRealtimeEquivalent': ticks / elapsed / 60, 'batchSize': 32, 'includesBridgeOverhead': True}


def ppo(policy, bridge, demo_obs, demo_actions, seed, steps):
    optimizer = torch.optim.Adam(policy.parameters(), lr=4e-5)
    batch = 32; horizon = 128
    state = bridge.reset(range(seed * 1000 + 4000, seed * 1000 + 4000 + batch), 'sparring')
    completed = 0
    for update in range(max(1, steps // (batch * horizon))):
        obs_log, act_log, prob_log, reward_log, done_log, value_log = [], [], [], [], [], []
        for _ in range(horizon):
            obs = torch.from_numpy(state['observations'])
            with torch.no_grad(): action, logp, _, value = policy.action(obs)
            state = bridge.step(action.numpy())
            obs_log.append(obs); act_log.append(action); prob_log.append(logp); value_log.append(value)
            reward_log.append(torch.from_numpy(state['rewards'])); done_log.append(torch.from_numpy(state['dones']))
            completed += int(state['dones'].sum())
        rewards = torch.stack(reward_log); dones = torch.stack(done_log); values = torch.stack(value_log)
        with torch.no_grad(): next_value = policy(torch.from_numpy(state['observations']))[1]
        advantages = torch.zeros_like(rewards); gae = torch.zeros(batch)
        for t in reversed(range(horizon)):
            mask = (~dones[t]).float()
            delta = rewards[t] + .99 * next_value * mask - values[t]
            gae = delta + .99 * .95 * mask * gae
            advantages[t] = gae; next_value = values[t]
        returns = (advantages + values).flatten()
        adv = advantages.flatten(); adv = (adv - adv.mean()) / (adv.std() + 1e-8)
        observations = torch.stack(obs_log).reshape(-1, OBS_SIZE)
        actions = torch.stack(act_log).reshape(-1, 3)
        old_probs = torch.stack(prob_log).flatten()
        for _ in range(3):
            for indices in torch.randperm(len(adv)).split(512):
                _, logp, entropy, value = policy.action(observations[indices], actions[indices])
                ratio = (logp - old_probs[indices]).exp()
                actor_loss = -torch.minimum(ratio * adv[indices], ratio.clamp(.8, 1.2) * adv[indices]).mean()
                demo_indices = torch.randint(len(demo_obs), (256,))
                loss = actor_loss + .5 * (value - returns[indices]).square().mean() - .002 * entropy.mean()
                loss += .25 * clone_loss(policy, demo_obs[demo_indices], demo_actions[demo_indices])
                optimizer.zero_grad(); loss.backward(); nn.utils.clip_grad_norm_(policy.parameters(), .5); optimizer.step()
        if update % 4 == 0:
            print(f'  seed {seed}: PPO {(update + 1) * batch * horizon:,} decisions, {completed} completed episodes', flush=True)
    return max(1, steps // (batch * horizon)) * batch * horizon


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--seeds', nargs='+', type=int, default=[7, 19, 31])
    parser.add_argument('--ppo-steps', type=int, default=65536)
    parser.add_argument('--clone-updates', type=int, default=1200)
    parser.add_argument('--eval-matches', type=int, default=32)
    args = parser.parse_args()
    run_dir = ROOT / 'training/runs'; run_dir.mkdir(parents=True, exist_ok=True)
    output = ROOT / 'models/bow-v1'; output.mkdir(parents=True, exist_ok=True)
    started = time.perf_counter(); reports = []; winner = None; best = -float('inf')
    with ArenaBatch() as bridge:
        demo_obs, demo_actions, benchmark = demonstrations(bridge)
        for seed in args.seeds:
            torch.manual_seed(seed); np.random.seed(seed)
            policy = Policy()
            # Validation is used for checkpoint selection. Final test seeds are never used here.
            baseline = evaluate(policy, bridge, 20000, 12)
            optimizer = torch.optim.Adam(policy.parameters(), lr=.001)
            policy.train()
            for update in range(args.clone_updates):
                indices = torch.randint(len(demo_obs), (512,))
                loss = clone_loss(policy, demo_obs[indices], demo_actions[indices])
                optimizer.zero_grad(); loss.backward(); optimizer.step()
            cloned = copy.deepcopy(policy.state_dict())
            bc_report = evaluate(policy, bridge, 20000, 12)
            print(f'Seed {seed} cloned validation: {json.dumps(bc_report)}', flush=True)
            policy.train()
            trained_steps = ppo(policy, bridge, demo_obs, demo_actions, seed, args.ppo_steps)
            ppo_report = evaluate(policy, bridge, 20000, 12)
            stage = 'behaviour-cloning+ppo'
            selected = ppo_report
            if quality(bc_report) > quality(ppo_report):
                policy.load_state_dict(cloned); stage = 'behaviour-cloning'; selected = bc_report
            torch.save(policy.state_dict(), run_dir / f'seed-{seed}.pt')
            test_report = evaluate(policy, bridge, 50000, args.eval_matches)
            reports.append({'seed': seed, 'selectedStage': stage, 'ppoDecisions': trained_steps,
                            'baselineValidation': baseline, 'clonedValidation': bc_report,
                            'ppoValidation': ppo_report, 'heldOutTest': test_report})
            print(f'Seed {seed} final test: {json.dumps(test_report)}', flush=True)
            # Select across seeds using validation only, not the final test results.
            if quality(selected) > best:
                winner = copy.deepcopy(policy).eval(); best = quality(selected); selected_seed = seed; selected_stage = stage

        assert winner is not None
        class ExportActor(nn.Module):
            def __init__(self, model): super().__init__(); self.model = model
            def forward(self, observations): return self.model(observations)[0]
        actor = ExportActor(winner).eval()
        model_path = output / 'policy.onnx'
        torch.onnx.export(actor, demo_obs[:1], str(model_path), input_names=['observations'], output_names=['logits'],
                          dynamic_axes={'observations': {0: 'batch'}, 'logits': {0: 'batch'}}, opset_version=17, dynamo=False)
        import onnxruntime as ort
        session = ort.InferenceSession(str(model_path), providers=['CPUExecutionProvider'])
        probes = demo_obs[::max(1, len(demo_obs) // 128)][:128]
        with torch.no_grad(): expected = actor(probes).numpy()
        actual = session.run(None, {'observations': probes.numpy()})[0]
        max_error = float(np.max(np.abs(expected - actual)))
        assert np.allclose(expected, actual, atol=1e-4), f'ONNX mismatch: {max_error}'
        offsets = np.cumsum([0] + ACTION_SIZES)
        expected_actions = np.stack([expected[:, offsets[i]:offsets[i + 1]].argmax(1) for i in range(3)], 1)
        actual_actions = np.stack([actual[:, offsets[i]:offsets[i + 1]].argmax(1) for i in range(3)], 1)
        assert np.array_equal(expected_actions, actual_actions), 'ONNX changed deterministic actions'
        model_hash = hashlib.sha256(model_path.read_bytes()).hexdigest()
        parity = {'observations': probes.tolist(), 'logits': expected.tolist(), 'actions': expected_actions.tolist(), 'tolerance': 1e-4}
        (output / 'parity.json').write_text(json.dumps(parity), encoding='utf-8')
        report = {'method': 'Scripted demonstrations, behaviour cloning, then PPO with demonstration regularization',
                  'trainingSeeds': args.seeds, 'validationSeeds': [20000, 20011], 'testSeeds': [50000, 50000 + args.eval_matches - 1],
                  'benchmark': benchmark, 'runs': reports, 'selectedSeed': selected_seed, 'selectedStage': selected_stage,
                  'wallSeconds': time.perf_counter() - started, 'onnxMaxLogitError': max_error,
                  'limitations': ['Small fixed arena and opponent pool; not evidence of general competitive strength.',
                                 'No cloud costs measured; benchmark is on the local machine.',
                                 'Aim actions are offsets from visible opponent bearing, not unrestricted absolute angles.',
                                 'Training is bootstrapped by scripted demonstrations; PPO improvement is reported separately.']}
        (output / 'evaluation.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
        manifest = {'id': 'bow-v1', 'name': 'Bow apprentice', 'rulesVersion': 'bow-arena-v1', 'contractVersion': 'bow-policy-v1',
                    'observationSize': OBS_SIZE, 'actionSizes': ACTION_SIZES, 'decisionTicks': 4, 'sha256': model_hash,
                    'seed': selected_seed, 'stage': selected_stage, 'createdAt': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())}
        (output / 'manifest.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
        # A real learned-policy match, saved in the same replay format as human matches.
        state = bridge.reset([60001], 'sparring', auto_reset=False, record=True)
        while True:
            with torch.no_grad(): actions = winner.action(torch.from_numpy(state['observations']), deterministic=True)[0].numpy()
            state = bridge.step(actions)
            if state['dones'][0]: break
        replay = bridge.call(op='replay'); replay['summary']['modelHash'] = model_hash
        replay['summary']['firstName'] = 'Bow apprentice'; replay['summary']['secondName'] = 'Sparring bot'
        replay_dir = ROOT / 'data/replays'; replay_dir.mkdir(parents=True, exist_ok=True)
        replay_id = replay['summary']['id']
        with gzip.open(replay_dir / f'{replay_id}.json.gz', 'wt', encoding='utf-8') as f: json.dump(replay, f)
        (replay_dir / f'{replay_id}.meta.json').write_text(json.dumps(replay['summary']), encoding='utf-8')
        print(f'Exported {model_path}; selected seed {selected_seed}, {selected_stage}; elapsed {report["wallSeconds"]:.1f}s', flush=True)


if __name__ == '__main__': main()
