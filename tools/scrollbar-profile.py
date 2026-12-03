#!/usr/bin/env python3
"""Read BROWSER_VM_SCROLLBAR_PROFILE=<file> from a single document worker.
Compares final box geometry, not paint, line contents, or intermediate measurements.
Work means calls that recomputed layout, not CPU samples. Node IDs may span fragments.
"""
import struct
import sys
from collections import Counter, defaultdict
from dataclasses import dataclass


@dataclass(eq=False)
class Box:
    key: tuple
    rect: tuple
    children: list


def load(path):
    with open(path, 'rb') as f:
        def integer():
            return struct.unpack('<i', f.read(4))[0]

        def tree():
            node = integer()
            tag = f.read(integer() * 2).decode('utf-16le')
            rect = struct.unpack('<4d', f.read(32))
            return Box((node, tag), rect, [tree() for _ in range(integer())])

        if f.read(1) != bytes([203]):
            raise ValueError('not a scrollbar profile')
        wide, narrow = tree(), tree()
        work = dict(struct.iter_unpack('<ii', f.read(8 * integer())))
        if f.read(1):
            raise ValueError('unexpected trailing data')
        return wide, narrow, work


def compare(wide, narrow):
    """Align siblings by (node ID, tag, ordinal) only when multiplicities agree.
    Never attribute a changed fragment count to an arbitrary matching fragment.
    Internal stability ignores only the root box's translation, not its size.
    """
    region_tags = {'pre', 'nav', 'aside', 'main', 'article', 'header', 'footer', 'svg', 'table'}
    result = {}

    def walk(a, b, region):
        tag = b.key[1]
        if tag in region_tags:
            region = tag
        old = defaultdict(list)
        if a is not None:
            for child in a.children:
                old[child.key].append(child)
        counts = Counter(c.key for c in b.children)
        same_tree = a is not None and [c.key for c in a.children] == [c.key for c in b.children]
        seen = Counter()
        for child in b.children:
            group = old[child.key]
            other = group[seen[child.key]] if len(group) == counts[child.key] else None
            seen[child.key] += 1
            equal = walk(other, child, region)
            same_tree = same_tree and equal
        shape = ('unmatched' if a is None else 'resized' if a.rect[2:] != b.rect[2:] else
                 'moved' if a.rect[:2] != b.rect[:2] else 'same')
        stable = same_tree and shape in ('same', 'moved')
        result[b] = region, shape, stable
        return stable and shape == 'same'

    walk(wide if wide.key == narrow.key else None, narrow, 'other')
    return result


def report(wide, narrow, work):
    result = compare(wide, narrow)
    shapes = Counter(shape for _, shape, _ in result.values())
    print('final narrow boxes:', dict(shapes), 'internally stable:', sum(s for _, _, s in result.values()))
    groups = defaultdict(set)
    roots = defaultdict(set)

    def visit(b, stable_root=None):
        region, _, stable = result[b]
        if stable and stable_root is None:
            stable_root = b
        groups[b.key[0]].add((region, stable))
        roots[b.key[0]].add(stable_root)
        for c in b.children:
            visit(c, stable_root)

    visit(narrow)
    totals, stable_work, islands = Counter(), Counter(), Counter()
    for node, n in work.items():
        entries = groups[node]
        regions = {r for r, _ in entries}
        region = next(iter(regions)) if len(regions) == 1 else 'mixed' if regions else 'no final box'
        totals[region] += n
        if entries and all(s for _, s in entries):
            stable_work[region] += n
        if len(roots[node]) == 1:
            root = next(iter(roots[node]))
            if root is not None:
                islands[root] += n
    print('recomputations:', sum(work.values()), 'on internally stable final subtrees:', sum(stable_work.values()))
    print('region\twork\tstable-work\tfinal-boxes\tresized\tmoved\tunmatched')
    for r, n in totals.most_common():
        c = Counter(s for area, s, _ in result.values() if area == r)
        print(r, n, stable_work[r], sum(c.values()), c['resized'], c['moved'], c['unmatched'], sep='\t')
    print('largest disjoint internally stable subtrees by unambiguously associated work:')
    for root, n in islands.most_common(10):
        print('%s#%s' % (root.key[1], root.key[0]), result[root][0], n)


if __name__ == '__main__':
    report(*load(sys.argv[1]))
