"""Report worker CPU samples between the first full-width frame begin/end (Linux ns).
Usage: python3 first-width-profile.py BUILD.map WORKER.map WORKER.samples trace [folded.gz]
BUILD.map MUST be from the compile that produced the snapshot used by this worker.
"""
import bisect
from collections import Counter
from functools import cache
import gzip
from pathlib import Path
import re
import struct
import sys


class PerfMap:
    def __init__(self, path):
        self.starts, self.ends, self.names = [], [], []
        with open(path) as rows:
            for row in rows:
                a, n, name = row.rstrip().split(' ', 2)
                a, end = int(a, 16), int(a, 16) + int(n, 16)
                name = name.partition('::')[0].partition('$')[0]
                if self.names and self.ends[-1] == a and self.names[-1] == name:
                    self.ends[-1] = end
                else:
                    assert not self.starts or self.starts[-1] <= a
                    self.starts.append(a)
                    self.ends.append(end)
                    self.names.append(name)

    def lookup(self, pc):
        i = bisect.bisect_right(self.starts, pc) - 1
        return self.names[i] if i >= 0 and pc < self.ends[i] else None


build, live, samples, trace, *folded_output = sys.argv[1:]
snapshot, worker = PerfMap(build), PerfMap(live)


@cache
def symbol(pc):
    return snapshot.lookup(pc) or worker.lookup(pc) or '?'


markers = Path(trace).read_text().splitlines()
i = next(i for i, s in enumerate(markers) if ' begin frame ' in s)
assert 'width=1024 ' in markers[i] and 'entries=0 ' in markers[i]
lo = int(markers[i].split()[0])
hi = int(next(s for s in markers[i+1:] if ' end frame ' in s).split()[0])
buckets, detail, leaves, incl = (Counter() for _ in range(4))
folded = Counter()
cascade_tree, resolved_tree = Counter(), Counter()
for ts, *pcs in struct.iter_unpack('<50Q', Path(samples).read_bytes()):
    if not lo <= ts < hi:
        continue
    stack = [symbol(pc) for pc in pcs if pc]
    if folded_output:
        folded[';'.join(reversed(stack))] += 1
    leaves[stack[0]] += 1
    incl.update(set(stack))
    names = ' '.join(set(stack))
    limits = 'typed_mainLimits_' in names
    intrinsic = 'IncrementalLayout_minContentInlineSize' in names or 'IncrementalLayout_minContentBlockSize' in names
    width = 'TextMetrics_measureTextForStyle' in names or 'Fonts_measureTextForStyle' in names
    lines = 'TextLayout_layoutSegmentsWithBreak' in names
    inline = 'IncrementalLayout_layoutInlineFormattingContext' in names
    greedy = 'TextLayout_breakIntoLines' in names
    text = any(tag in names for tag in ('TextLayout_', 'Fonts_', 'TextMetrics_', 'IncrementalLayout_textLines',
                                         'IncrementalLayout_preparedTextLines', 'IncrementalLayout_prepareSegments'))
    selector = re.search(r'Cascade_(?:matches|matchRulesIndexedUsing|matchNthPattern)', names)
    cascade = 'Cascade_' in names or 'StyleCache' in names
    key = ('intrinsic subtree / flex main limits' if limits or intrinsic else
           'width / font / text metric' if width or 'Fonts_' in names or 'TextMetrics_' in names else
           'line breaking, preparation or inline formatting' if lines or greedy or inline or text else
           'selector matching' if selector else 'other cascade / style cache' if cascade else
           'remaining layout subtree' if 'IncrementalLayout_' in names else 'other / unknown')
    buckets[key] += 1
    if key == 'selector matching':
        cascade_tree['selector matching'] += 1
    elif key == 'other cascade / style cache':
        if 'Cascade_resolveCascadedCached' in names:
            cascade_tree['resolveCascadedCached'] += 1
            branch = next((k for k in ('valueToStyle', 'styleCacheIntern', 'ComputedStyleKey_Equals',
                          'ComputedStyleKey_GetHashCode', 'computeStyleWithRegistrations', 'htmlAttr')
                          if 'Cascade_' + k in names), 'remaining')
            resolved_tree[branch] += 1
        else:
            cascade_tree['remaining cascade'] += 1
    for label, present in (
            ('mainLimits', limits), ('minContent', intrinsic), ('mainLimits AND minContent', limits and intrinsic),
            ('width under mainLimits', limits and width), ('width under minContent', intrinsic and width),
            ('width outside minContent/mainLimits', width and not intrinsic and not limits),
            ('prepareSegments', 'IncrementalLayout_prepareSegments' in names),
            ('shapeCodepoints', 'Shaper_shapeCodepoints' in names),
            ('layoutSegmentsWithBreak', lines), ('inline formatting context', inline),
            ('breakIntoLines', greedy), ('breakIntoLines under layoutSegmentsWithBreak', greedy and lines),
            ('breakIntoLines under inline formatting context', greedy and inline),
            ('line wrapper or inline context under minContent/mainLimits', (lines or inline) and (intrinsic or limits)),
            ('width under line wrapper or inline context', width and (lines or inline))):
        detail[label] += int(present)

n = leaves.total()
print(f'1024px wall {(hi-lo)/1e6:.2f} ms, worker CPU samples {n}, mapped leaf {n-leaves["?"]}')
for title, counts in [('disjoint, priority in source', buckets), ('cascade partition', cascade_tree),
                      ('resolveCascadedCached partition', resolved_tree), ('inclusive, overlaps', detail)]:
    print(title)
    for name, count in counts.most_common():
        print(f'{count:5d} {100*count/n:5.1f}%  {name}')
print('top leaf', leaves.most_common(12))
print('top inclusive', incl.most_common(20))
if folded_output:
    with open(folded_output[0], 'wb') as dst, gzip.GzipFile(filename='', fileobj=dst, mode='wb', mtime=0) as gz:
        for stack, count in sorted(folded.items()):
            gz.write(f'{stack} {count}\n'.encode())
