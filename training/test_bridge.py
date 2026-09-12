import json
import tempfile
from pathlib import Path
import numpy as np
from gymnasium.utils.env_checker import check_env
from arena_env import ArenaBatch, BowArenaEnv

env = BowArenaEnv('sparring')
try:
    check_env(env, skip_render_check=True)
    print('PASS Gymnasium reset/step and seeded reproducibility')
finally:
    env.close()

with ArenaBatch() as batch:
    initial = batch.reset([7, 7], auto_reset=False)
    assert initial['observations'].shape == (2, 48)
    np.testing.assert_array_equal(initial['observations'][0], initial['observations'][1])
    for i in range(100):
        result = batch.step([[i % 9, 12, int(i % 20 < 15)]] * 2)
        np.testing.assert_array_equal(result['observations'][0], result['observations'][1])
    print('PASS batched environments remain deterministic and independent')
    state = batch.reset([42], 'stationary', auto_reset=False, record=True)
    while True:
        state = batch.step(state['teachers'])
        if state['dones'][0]: break
    replay = batch.call(op='replay')
    assert len(replay['inputs']) == replay['summary']['ticks']
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / 'replay.json'
        path.write_text(json.dumps(replay), encoding='utf-8')
        assert batch.call(op='verify', path=str(path))['valid']
    print('PASS worker recording round-trip and deterministic C# re-simulation')
