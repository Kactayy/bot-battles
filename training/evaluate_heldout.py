"""Test the frozen ONNX artifact against opponent behaviours never used for training."""
import json
import hashlib
from pathlib import Path
import numpy as np
import onnxruntime as ort
from arena_env import ArenaBatch, ROOT, ACTION_SIZES

directory = ROOT / 'models/bow-v1'
session = ort.InferenceSession(str(directory / 'policy.onnx'), providers=['CPUExecutionProvider'])
offsets = np.cumsum([0] + ACTION_SIZES)
report = {'modelSha256': hashlib.sha256((directory / 'policy.onnx').read_bytes()).hexdigest(),
          'seedRange': [70000, 70031], 'usedForTrainingOrSelection': False, 'opponents': {}}
with ArenaBatch() as bridge:
    for opponent in ['rusher', 'sniper']:
        state = bridge.reset(range(70000, 70032), opponent, auto_reset=False)
        records = [None] * 32
        for _ in range(1801):
            logits = session.run(None, {'observations': state['observations']})[0]
            actions = np.stack([logits[:, offsets[i]:offsets[i + 1]].argmax(1) for i in range(3)], 1)
            state = bridge.step(actions)
            for i, done in enumerate(state['dones']):
                if done and records[i] is None: records[i] = state['results'][i]
            if all(r is not None for r in records): break
        assert all(r is not None for r in records)
        report['opponents'][opponent] = {'matches': 32, 'wins': sum(r['winner'] == 0 for r in records),
            'draws': sum(r['winner'] is None for r in records),
            'meanDamage': float(np.mean([r['damage'] for r in records])),
            'meanDamageTaken': float(np.mean([r['taken'] for r in records])),
            'meanSeconds': float(np.mean([r['tick'] / 60 for r in records]))}
(directory / 'unseen-opponents.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
print(json.dumps(report, indent=2))
