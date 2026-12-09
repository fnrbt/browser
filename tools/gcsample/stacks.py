#!/usr/bin/env python3
# usage: stacks.py <GCSAMPLE_OUT prefix> <perf map>... [--callers NAME] [--top N]
# Inclusive samples per JIT function from <prefix>.stacks (GCSAMPLE_STACKS=1): a function counts once
# per sample in which it is on the stack. --callers NAME: the immediate callers of NAME's samples.
# Function = the perf-map symbol up to "::" (labels inside a function share it), "$<n>" suffix dropped.
import sys, bisect, collections, re
args = sys.argv[1:]
pre = args.pop(0)
callers = None; top = 50; maps = []
while args:
    a = args.pop(0)
    if a == '--callers': callers = args.pop(0)
    elif a == '--top': top = int(args.pop(0))
    else: maps.append(a)
syms = []
for mp in maps:
    for l in open(mp, errors='replace'):
        q = l.split(' ', 2)
        try: syms.append((int(q[0], 16), int(q[1], 16), q[2].strip()))
        except (ValueError, IndexError): pass
syms.sort(); starts = [s[0] for s in syms]
cache = {}
def name(a):
    if a in cache: return cache[a]
    i = bisect.bisect_right(starts, a) - 1
    r = None
    if i >= 0 and a < syms[i][0] + max(syms[i][1], 1):
        r = re.sub(r'\$\d+$', '', syms[i][2].split('::')[0])
    cache[a] = r
    return r
incl = collections.Counter(); self_ = collections.Counter(); calls = collections.Counter(); total = 0
for line in open(pre + '.stacks'):
    addrs = [int(x, 16) for x in line.split()]
    if not addrs: continue
    total += 1
    names = [name(a) or '?' for a in addrs]
    self_[names[0]] += 1
    for n in set(names): incl[n] += 1
    if callers:
        for i, n in enumerate(names):
            if n == callers:
                caller = next((m for m in names[i + 1:] if m != n), '<top>')
                calls[caller] += 1
                break
print('samples', total)
if callers:
    for n, c in calls.most_common(top): print('%6d %5.1f%%  %s' % (c, 100.0 * c / max(1, incl[callers]), n))
else:
    print('inclusive:')
    for n, c in incl.most_common(top): print('%6d %5.1f%%  %s  (self %d)' % (c, 100.0 * c / total, n, self_[n]))
