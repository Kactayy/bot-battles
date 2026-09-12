"""Batched bridge to the exact C# game simulation. No Python combat reimplementation."""
from pathlib import Path
import json
import subprocess
import numpy as np
import gymnasium as gym

ROOT = Path(__file__).resolve().parents[1]
WORKER = ROOT / 'server/BotBattles.Worker/bin/Release/net9.0/BotBattles.Worker.dll'
OBS_SIZE = 48
ACTION_SIZES = [9, 25, 2]


class ArenaBatch:
    def __init__(self):
        if not WORKER.exists():
            raise RuntimeError('Build the worker first: dotnet build server/BotBattles.Worker -c Release')
        self.process = subprocess.Popen(['dotnet', str(WORKER)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        text=True, encoding='utf-8', bufsize=1, cwd=ROOT,
                                        creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))

    def call(self, **request):
        self.process.stdin.write(json.dumps(request, separators=(',', ':'), allow_nan=False) + '\n')
        self.process.stdin.flush()
        line = self.process.stdout.readline()
        if not line:
            raise RuntimeError('Simulation worker exited unexpectedly')
        result = json.loads(line)
        if 'error' in result:
            raise RuntimeError(result['error'])
        return result

    def reset(self, seeds, opponent='sparring', auto_reset=True, record=False):
        result = self.call(op='reset', seeds=[int(s) for s in seeds], opponent=opponent, autoReset=auto_reset, record=record)
        assert result['contract'] == 'bow-policy-v1'
        return self.arrays(result)

    def step(self, actions):
        return self.arrays(self.call(op='step', actions=np.asarray(actions, dtype=np.int64).tolist()))

    @staticmethod
    def arrays(result):
        for key in ['observations', 'rewards']:
            if key in result: result[key] = np.asarray(result[key], dtype=np.float32)
        if 'teachers' in result: result['teachers'] = np.asarray(result['teachers'], dtype=np.int64)
        if 'dones' in result: result['dones'] = np.asarray(result['dones'], dtype=bool)
        return result

    def close(self):
        if self.process.poll() is None:
            self.process.stdin.close()
            try: self.process.wait(timeout=5)
            except subprocess.TimeoutExpired: self.process.kill(); self.process.wait()
        self.process.stdout.close()

    def __enter__(self): return self
    def __exit__(self, *_): self.close()


class BowArenaEnv(gym.Env):
    """Single-environment Gymnasium adapter. Use ArenaBatch for training throughput."""
    metadata = {'render_modes': []}

    def __init__(self, opponent='sparring'):
        self.bridge = ArenaBatch()
        self.opponent = opponent
        self.observation_space = gym.spaces.Box(-2, 2, (OBS_SIZE,), dtype=np.float32)
        self.action_space = gym.spaces.MultiDiscrete(ACTION_SIZES)

    def reset(self, seed=None, options=None):
        super().reset(seed=seed)
        result = self.bridge.reset([int(self.np_random.integers(1, 2**31))], self.opponent, auto_reset=False)
        return result['observations'][0], {}

    def step(self, action):
        result = self.bridge.step([action])
        return result['observations'][0], float(result['rewards'][0]), bool(result['dones'][0]), False, result['results'][0]

    def close(self): self.bridge.close()
