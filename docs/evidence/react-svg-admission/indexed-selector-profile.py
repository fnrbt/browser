"""Partition folded first-width samples below matchRulesIndexedUsing (no double counting)."""
import collections
import gzip
import sys


def classify(frames):
    path = ';'.join(frames)
    if 'JS_Browser_Cascade_matches;' in path + ';':
        return 'matches predicate'
    if any(name in path for name in ('Cascade_preparedRuleDeclarations', 'Cascade_specificity', 'Cascade_pseudoClassSpecificity')):
        return 'matched declarations/specificity'
    if 'typed_collectRuleDecls_' in path:
        return 'rule processing, unresolved'
    if 'Cascade_groupedRuleIndexFor' in path:
        return 'group index acquisition'
    # Only direct callees here: a tree/hash helper under the matcher or a
    # declaration lookup is not evidence for candidate bucket collection.
    direct = frames[0] if frames else ''
    if (direct.startswith(('JS___typed_hash_', 'JS___typed_tree_find_')) or
        any('Cascade_' + t in path for t in ('classTokens', 'htmlAttr')) or
        ('Cascade_collectGroupedDeclsIndexed' in path and 'typed_addAll_' in path)):
        return 'candidate key/bucket work'
    return 'mixed driver/other'


for filename in sys.argv[1:]:
    counts = collections.Counter()
    total = 0
    with gzip.open(filename, 'rt') as src:
        for line in src:
            stack, n = line.rstrip().rsplit(' ', 1)
            frames = stack.split(';')
            n = int(n)
            total += n
            for i, frame in enumerate(frames):
                if frame.startswith('JS_Browser_Cascade_matchRulesIndexedUsing'):
                    counts[classify(frames[i + 1:])] += n
                    break
    print(filename, 'worker', total, 'indexed', sum(counts.values()), dict(sorted(counts.items())))
