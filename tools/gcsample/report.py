#!/usr/bin/env python3
# usage: report.py <GCSAMPLE_OUT prefix> <run log with "[perfmap] wrote ... to /tmp/perf-N.map"> [symbol-substring] [lines]
# Prints samples per JIT symbol; with a symbol substring, that function's disassembly with the samples per instruction.
import sys, re, os, bisect, subprocess, tempfile, collections
pre, log = sys.argv[1], sys.argv[2]
want = sys.argv[3] if len(sys.argv) > 3 else None
rips = collections.Counter()
for l in open(pre + '.rips'):
    a, c = l.split(); rips[int(a, 16)] = int(c)
total = sum(rips.values())
syms = []
for mp in set(re.findall(r'\[perfmap\] wrote .* to (\S+)', open(log, errors='replace').read())):
    if os.path.exists(mp):
        for l in open(mp, errors='replace'):
            p = l.split(' ', 2)
            if len(p) == 3:
                try: syms.append((int(p[0], 16), int(p[1], 16), p[2].strip()))
                except ValueError: pass
syms.sort(); starts = [s[0] for s in syms]
def look(a):
    i = bisect.bisect_right(starts, a) - 1
    if i >= 0 and a < syms[i][0] + max(syms[i][1], 1): return syms[i]
    return None
by = collections.Counter(); other = 0
for a, c in rips.items():
    s = look(a)
    if s: by[s[2]] += c
    else: other += c
print('samples', total, 'in JIT symbols', sum(by.values()), 'elsewhere (runtime, kernel, native)', other)
for n, c in by.most_common(25): print('%6d %5.1f%%  %s' % (c, 100.0 * c / total, n))
if want:
    cands = [s for s in syms if want in s[2]]
    mem = {}
    for l in open(pre + '.mem'):
        try:
            a, h = l.split(); mem[int(a, 16)] = bytes.fromhex(h)
        except ValueError: pass
    for (st, sz, name) in cands[:1]:
        code = bytearray()
        for pg in range(st & ~0xfff, st + sz + 4096, 4096):
            if pg in mem: code += mem[pg]
            else: break
        first = st & ~0xfff
        code = bytes(code[st - first: st - first + sz])
        with tempfile.NamedTemporaryFile(suffix='.bin', delete=False) as f: f.write(code); fn = f.name
        out = subprocess.run(['objdump', '-D', '-b', 'binary', '-mi386:x86-64', '-Mintel', '--adjust-vma=0x%x' % st, fn], capture_output=True, text=True).stdout
        print('--- %s @%x size %d, samples in it %d' % (name, st, sz, sum(c for a, c in rips.items() if st <= a < st + sz)))
        for l in out.splitlines():
            m = re.match(r'\s+([0-9a-f]+):', l)
            if m:
                a = int(m.group(1), 16)
                # samples land on the instruction after the one that stalled; count on the exact address
                c = rips.get(a, 0)
                print('%5s %s' % (c if c else '', l.rstrip()))

# --- functions of the collector window: call targets inside [lo, hi) are function starts
if os.environ.get('GC_WINDOW'):
    lo = int(os.environ['GC_WINDOW'].split(',')[0], 16); hi = int(os.environ['GC_WINDOW'].split(',')[1], 16)
    mem = {}
    for l in open(pre + '.mem'):
        try:
            a, h = l.split(); mem[int(a, 16)] = bytes.fromhex(h)
        except ValueError: pass
    code = b''.join(mem.get(pg, b'\0' * 4096) for pg in range(lo & ~0xfff, hi + 4096, 4096))
    first = lo & ~0xfff
    code = code[lo - first: hi - first]
    with tempfile.NamedTemporaryFile(suffix='.bin', delete=False) as f: f.write(code); fn = f.name
    out = subprocess.run(['objdump', '-D', '-b', 'binary', '-mi386:x86-64', '-Mintel', '--adjust-vma=0x%x' % lo, fn], capture_output=True, text=True).stdout
    targets = set()
    for l in out.splitlines():
        m = re.search(r'\bcall\s+0x([0-9a-f]+)', l)
        if m:
            t = int(m.group(1), 16)
            if lo <= t < hi: targets.add(t)
    targets.add(lo)
    ts = sorted(targets)
    cnt = collections.Counter()
    for a, c in rips.items():
        if lo <= a < hi: cnt[ts[bisect.bisect_right(ts, a) - 1]] += c
    tot = sum(cnt.values())
    print('--- window samples', tot)
    for t in ts:
        nxt = [x for x in ts if x > t]
        print('  %x size %5d  samples %6d %5.1f%%' % (t, (nxt[0] if nxt else hi) - t, cnt[t], 100.0 * cnt[t] / max(tot, 1)))
