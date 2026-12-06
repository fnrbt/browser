#!/usr/bin/env python3
"""Group test262 failures by root cause.

    python3 -I tools/test262-triage.py <results-baseline.tsv> <results-hl.tsv> [<test262 root>] [--area <prefix>]...

Each failing scenario (fail, timeout, crash) is put in the first root cause whose rule matches its failure reason
(and, for some causes, the test's includes / features). The count is of the scenarios whose *first* failure is that
cause: fixing it unblocks them, though some will then fail on something else. Prints a markdown table sorted by
baseline count, with the HL count and the count inside the --area prefixes.
"""
import os
import re
import sys

args = sys.argv[1:]
areas = []
while '--area' in args:
    i = args.index('--area')
    areas.append(args[i + 1])
    del args[i:i + 2]
base_path, hl_path = args[0], args[1]
root = args[2] if len(args) > 2 else os.path.expanduser('~/Dev/test262')

meta_cache = {}


def meta(path):
    m = meta_cache.get(path)
    if m is None:
        try:
            with open(os.path.join(root, 'test', path), encoding='utf-8', errors='replace') as f:
                src = f.read()
        except OSError:
            src = ''
        fm = src[src.find('/*---'):src.find('---*/')] if '/*---' in src else ''
        m = {'includes': set(re.findall(r'([\w./-]+\.js)', fm)), 'src': src, 'fm': fm}
        meta_cache[path] = m
    return m


def has(reason, *needles):
    return any(n in reason for n in needles)


# (name, predicate(path, reason, meta)) in priority order.
RULES = [
    ('propertyHelper.js fails at load: no %TypedArray% intrinsic (baseline) / HL `delete obj[k]` primop',
     lambda p, r, m: 'propertyHelper.js' in m['includes'] and (
         'Cannot read properties of undefined' in r or 'obj_delete_by_key' in r or 'isConfigurable' in r)),
    ('Parser: computed-key accessor in an object literal (`get [k]() {}`); blocks temporalHelpers.js / testIntl.js',
     lambda p, r, m: 'Expected TComma but got TLBracket' in r),
    ('HL: generators and async functions rejected ("suspendable function on HL tier")',
     lambda p, r, m: 'suspendable function on HL tier' in r),
    ('HL: `delete` compiles to an invalid primop (obj_delete_by_name / by_key)',
     lambda p, r, m: 'obj_delete_by' in r),
    ('Temporal not implemented', lambda p, r, m: 'Temporal is not defined' in r or '/Temporal/' in p),
    ('Async generators not supported (async function*, async *m(), class bodies)',
     lambda p, r, m: has(r, 'async generator methods are not supported', 'Expected function name at')
     or ('Expected TLParen but got TStar' in r)),
    ('`for await (... of ...)` does not parse', lambda p, r, m: 'Expected TLParen but got TAwait' in r),
    ('Private generator methods not supported in class bodies',
     lambda p, r, m: 'private generator methods are not supported' in r),
    ('Class fields / static blocks / computed class element names do not parse',
     lambda p, r, m: re.search(r'Expected TLParen but got (TAssign|TSemi|TLBracket|TLBrace|TRBrace)', r) is not None),
    ('Lexer: private names starting with `$` or `_` (`#$`, `#_`) do not lex',
     lambda p, r, m: re.search(r'got TIdent "\$_?"', r) is not None and '/decorator/' not in p),
    ('Numeric separators (`1_000`) not supported', lambda p, r, m: re.search(r'got TIdent "_[0-9_]*n?"', r) is not None),
    ('`for (<assignment pattern> of ...)` head does not parse', lambda p, r, m: 'Expected TSemi but got TOf' in r),
    ('`import.defer` / `import.source` (import phases) do not parse', lambda p, r, m: 'got TDot' in r and 'import' in p),
    ('Decorators do not parse', lambda p, r, m: '/decorator/' in p and r.startswith('compile:')),
    ('Lexer: Unicode identifier characters / escapes rejected ("Unexpected character")',
     lambda p, r, m: 'Unexpected character' in r),
    ('Rest element with a nested pattern (`...[a, b]`, `...{a}`) does not parse',
     lambda p, r, m: "Expected identifier after '...'" in r),
    ('Other parse failures of valid code', lambda p, r, m: r.startswith('compile:') and 'Exception:' in r),
    ('Early errors not detected (negative parse test ran)',
     lambda p, r, m: 'This statement should not be evaluated' in r and '/RegExp/' not in p and '/literals/regexp/' not in p),
    ('RegExp pattern early errors not detected (invalid regex literal / pattern accepted)',
     lambda p, r, m: 'This statement should not be evaluated' in r or (
         ('/RegExp/' in p or '/literals/regexp/' in p) and 'instanceof SyntaxError' in r)),
    ('Negative test rejected for an unsupported construct (not an early error)',
     lambda p, r, m: r.startswith('expected parse') and 'compiler failed otherwise' in r),
    ('BigInt64Array / BigUint64Array missing', lambda p, r, m: 'BigInt64Array is not defined' in r or 'BigUint64Array' in r),
    ('Iterator helpers (global Iterator) missing', lambda p, r, m: 'Iterator is not defined' in r),
    ('SharedArrayBuffer / Atomics missing', lambda p, r, m: has(r, 'SharedArrayBuffer is not defined', 'Atomics is not defined')
     or 'atomicsHelper.js' in m['includes']),
    ('ArrayBuffer.prototype.transfer / detach missing ($262.detachArrayBuffer)',
     lambda p, r, m: 'detachArrayBuffer' in r or 'transfer' in r and 'ArrayBuffer' in r),
    ('Explicit resource management (DisposableStack, using) missing',
     lambda p, r, m: has(r, 'DisposableStack is not defined', 'SuppressedError is not defined')),
    ('Other missing globals (ReferenceError: X is not defined)', lambda p, r, m: re.search(r'uncaught: ReferenceError: \S+ is not defined', r) is not None),
    ('Object.defineProperty / property attributes not enforced (no TypeError on a non-configurable / non-writable redefinition)',
     lambda p, r, m: ('/defineProperty/' in p or '/defineProperties/' in p) and 'Expected a TypeError to be thrown but no exception' in r),
    ('Missing TypeError (operation should throw, does not)', lambda p, r, m: 'Expected a TypeError to be thrown but no exception' in r),
    ('Wrong error type thrown', lambda p, r, m: re.search(r'Expected a \w+ but got a \w+', r) is not None),
    ('TypeError reading a property of undefined (engine internal)', lambda p, r, m: 'Cannot read properties of undefined' in r),
    ('Timeout', lambda p, r, m: r.startswith('timeout')),
    ('Worker crash (process died: segfault, stack overflow, unhandled .NET exception)', lambda p, r, m: True and r.startswith('worker exited')),
    ('Async test failed or $DONE never called', lambda p, r, m: r.startswith('async:')),
    ('RegExp Unicode property escapes (`\\p{...}`) not supported', lambda p, r, m: '/RegExp/property-escapes/' in p),
    ('RegExp pattern modifiers (`(?i:...)`) not supported', lambda p, r, m: '/regexp-modifiers/' in p),
    ('Function name inference (NamedEvaluation) of anonymous functions / classes in defaults and destructuring',
     lambda p, r, m: re.search(r'SameValue\(«""», «"', r) is not None),
    ('Object.defineProperty: key coercion and descriptor semantics (wrong values)',
     lambda p, r, m: ('/defineProperty/' in p or '/defineProperties/' in p) and 'Test262Error' in r),
    ('Wrong value (assertion failed)', lambda p, r, m: 'Test262Error' in r),
    ('Other', lambda p, r, m: True),
]


def classify(path, reason):
    m = meta(path)
    for name, rule in RULES:
        if rule(path, reason, m):
            return name
    return 'Other'


def load(path):
    out = {}
    with open(path, encoding='utf-8', errors='replace') as f:
        for line in f:
            if line.startswith('#'):
                continue
            parts = line.rstrip('\n').split('\t')
            if len(parts) < 3:
                continue
            out[(parts[0], parts[1])] = (parts[2], parts[3] if len(parts) > 3 else '')
    return out


base = load(base_path)
hl = load(hl_path)


def tally(results):
    counts, in_area = {}, {}
    for (path, mode), (status, reason) in results.items():
        if status in ('pass', 'skip'):
            continue
        c = classify(path, reason)
        counts[c] = counts.get(c, 0) + 1
        if any(path.startswith(a) for a in areas):
            in_area[c] = in_area.get(c, 0) + 1
    return counts, in_area


bc, ba = tally(base)
hc, ha = tally(hl)
names = sorted(set(bc) | set(hc), key=lambda n: (-bc.get(n, 0), -hc.get(n, 0)))
area_label = ', '.join(areas) if areas else ''
print('| root cause | failing scenarios, baseline | HL | baseline, in the triaged areas |')
print('|---|---|---|---|')
for n in names:
    print('| %s | %d | %d | %d |' % (n, bc.get(n, 0), hc.get(n, 0), ba.get(n, 0)))
print('| **total** | %d | %d | %d |' % (sum(bc.values()), sum(hc.values()), sum(ba.values())))
