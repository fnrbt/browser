"""Tier policies shared by the cold page and sustained JS benchmarks."""
import os

# Inherit the compiler's threshold for every enabled trigger.
POLICIES = {'off': (0, 0), 'call': (None, 0), 'loop': (0, None), 'both': (None, None)}


def tier_env(policy, trace):
    env = os.environ.copy()
    for name in ('JS_HOT_CALL', 'JS_HOT_BACKEDGE', 'JS_HOT_MAX_NODES'):
        env.pop(name, None)
    calls, loops = POLICIES[policy]
    if calls is not None:
        env['JS_HOT_CALL'] = str(calls)
    if loops is not None:
        env['JS_HOT_BACKEDGE'] = str(loops)
    env.update(JS_HOT_TIER='0' if policy == 'off' else '1', JS_HOT_TIER_SYNC='0',
               JS_SNAPSHOT_REQUIRED='1', JS_TIER_TRACE='1' if trace else '0')
    return env
