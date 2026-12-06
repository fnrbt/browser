# test262 status

[test262](https://github.com/tc39/test262), the ECMAScript conformance suite, at commit
`b0f0d0972a66d8d35665c16edba725889faef15b` (2026-12-04), checked out outside the repository in `~/Dev/test262`
(pinned in `tests/test262/config`; the runner refuses another commit without `--any-commit`). Full run of
2026-12-06 on devbir1, branch `test262-runner` at 39ee5a61 (master 524bc666 merged; typed arrays to spec; the parser
and lexer items), both tiers, with the 4,359 scenarios the follow-up 543104e8 touches rerun and merged in (every
scenario whose result changed between the run before the parser items and this one). Raw per-case results:
`~/Dev/logs/test262/final/` (`results-<tier>.tsv`, `disagree.tsv`, `status.md`, `triage.md`); the full run itself in
`~/Dev/logs/test262/20261206-133832/`, the baseline run of the merge before the parser items in
`~/Dev/logs/test262/20261206-121753/`.

| | baseline | HL/CPS |
|---|---|---|
| files passing (of 53,369 run) | **26,584 (49.8 %)**, was 21,746 | **22,213 (41.6 %)**, was 17,059 |
| scenarios passing (of 103,414; a file runs strict and sloppy unless flagged) | 51,164, was 41,539 | 42,458, was 32,504 |
| timeouts / crashes | 117 / 47 | 131 / 100 |
| wall time | 68 min (2 workers) | 209 min (3 workers, full run beside baseline) |

Where the baseline gain comes from: 5,617 scenarios with master 524bc666 (js-engine-gaps-3) and the typed-array work
(canonical numeric keys, every element kind, BigInt64Array / BigUint64Array, DataView), measured by the baseline run
of the merge before the parser items (47,049); 4,182 with the parser and lexer items (computed-key accessors, Unicode
identifiers, private names, private generator methods, numeric separators, class static blocks / computed fields /
computed accessors), less the accidental passes below.

Tier disagreements: **9,850 scenarios** pass on one tier only (9,278 on baseline only, 572 on HL only).

Scenarios of the previous pass lists that fail now (baseline 154, HL 168):
- Passed by accident, because the syntax did not parse (a negative test "passed" on the parse error): 103 on baseline,
  72 on HL. Static-block early errors (`await` as an identifier, `return`, `super()`, `break` / `continue` without a
  target, duplicate labels), `super()` in a field initializer, escaped `await` / `yield` as a label or a class name in
  sloppy code, `escaped-let`, and `Function/prototype/toString/line-terminator-normalisation-CR.js` (a file with
  CR-only line ends was one comment before CR ended a single-line comment). On HL also 29 negative tests of generator
  and async syntax that now get past the parser to "suspendable function on HL tier: unsupported".
- With the master merge, measured on the merge run (not caused by this branch's commits): the Array length
  RangeError, `Cannot redefine property: prototype` (class / RegExp / DataView), private-method logical assignment,
  logical assignment to read-only / non-extensible targets in strict code, computed property names in object literals
  (`cpn-obj-lit-*`, `to-name-side-effects`), `in-branch-1.js`, RegExp CharacterClassEscapes timeouts.
- `language/statements/with/set-mutable-binding-binding-deleted-with-typed-array-in-proto-chain.js`: [[Set]] through
  a typed array on the prototype chain with a canonical numeric key that is no valid index must do nothing
  (TypedArray [[Set]] step 1.b.ii); the receiver gets the property. Open.
- HL: 18 `ctors-bigint` / `from` / `of` scenarios that passed because BigInt64Array did not exist (TypeErrors for a
  Symbol length or offset, undefined NewTarget, ToBigInt of a number); the constructors lack those checks on both tiers.
- `staging/sm/TypedArray/uint8clamped-constructor.js` (a negative Smi written through the constructor's array-like copy)
  is fixed by 33e8bd32, after the run.

## Running it

    tools/heavy.sh -t 7200 -m 12 app/bin/Debug/net10.0/App --test262 --tier baseline|hl [--filter <path substring>]
        [--jobs N] [--out <dir>] [--timeout <s>] [--mem-gib <GiB per worker>] [--only <file of paths>]
        [--compare tests/test262/pass-<tier>.txt] [--write-pass-list <file>]
    BASELINE_JOBS=2 HL_JOBS=3 tools/test262-full.sh          # both tiers + report, into ~/Dev/logs/test262/<stamp>/
    App --test262-report --baseline <tsv> --hl <tsv> --out <md> --disagree <tsv>

The supervisor runs no JavaScript. It feeds one scenario at a time to N worker processes (`--test262-worker`); a
worker resets the world before every case (`Js.Program.resetEngineForTesting`, the reset of the suspension
conformance gate), so cases cannot leak into each other. A case past its limit (12 s baseline, 30 s HL; the engine's
own baseline execution budget is set 2 s below it and ends the worker with exit 124), a worker past its memory guard
(RSS 4 GiB) or a worker that dies is recorded as timeout / crash and a fresh worker takes the next case. Results are
also appended to `results-<tier>.partial.tsv` as they come.

**Regression gate:** `--compare tests/test262/pass-<tier>.txt` exits 1 when a scenario in the checked-in pass list
ran and did not pass (it lists them); scenarios outside `--filter` / `--only` are not checked, so a subset is fast:
`--filter built-ins/Array/` takes about 3 minutes with 3 workers on baseline. Refresh the lists with
`--write-pass-list` after a full run (or copy `pass-<tier>.txt` from `tools/test262-full.sh`).

Harness protocol: front matter `includes`, `flags` (onlyStrict, noStrict, raw, module, async, CanBlockIsTrue/False),
`negative` (phase parse / resolution / runtime and type), `features`. A negative parse or resolution test passes when
the compiler rejects the script, unless the rejection is the compiler giving up (unsupported construct, internal
error); on these engines that also counts parser failures on syntax it does not support, so negative-parse rates
overstate early-error support. A negative runtime test needs an uncaught exception whose `name` matches. Async tests
pass when `print` (collected in-engine) reports `Test262:AsyncTestComplete`.

## Root causes

Every failing scenario of the full run (fail, timeout, crash) is put in the first root cause whose rule matches its
failure reason, and for some causes its includes, features or path (`tools/test262-triage.py`, ordered rules; run
`python3 -I tools/test262-triage.py results-baseline.tsv results-hl.tsv --area <prefix>...`). A count is of the
scenarios whose *first* failure is that cause. Fixing the cause unblocks them, though some will then fail on something
else. The last column counts the scenarios in the five areas triaged first: `language/statements/class/`,
`language/expressions/class/`, `language/statements/for-await-of/`, `built-ins/Object/defineProperty/` and
`built-ins/RegExp/`. The table is of the final results above.

Within the five areas the parse failures of the previous table are gone (computed-key accessors, Unicode
identifiers, private names `#$` / `#_`, private generator methods, class fields and static blocks, numeric
separators); what is left there is mostly async generators (2,242 of 3,089 failing scenarios) and early errors.
Temporal grew (13,488): the files that include temporalHelpers.js now load and fail on Temporal itself.

| root cause | failing scenarios, baseline | HL | baseline, in the triaged areas |
|---|---|---|---|
| Temporal not implemented | 13488 | 13284 | 0 |
| Wrong value (assertion failed) | 9592 | 11074 | 158 |
| Async generators not supported (async function*, async *m(), class bodies) | 8081 | 8081 | 2242 |
| TypeError reading a property of undefined (engine internal) | 4679 | 6370 | 30 |
| Missing TypeError (operation should throw, does not) | 1964 | 2013 | 32 |
| Early errors not detected (negative parse test ran) | 1884 | 1378 | 330 |
| Object.defineProperty: key coercion and descriptor semantics (wrong values) | 1291 | 1279 | 0 |
| Other parse failures of valid code | 1240 | 1311 | 38 |
| Wrong error type thrown | 1165 | 901 | 116 |
| Iterator helpers (global Iterator) missing | 1114 | 0 | 0 |
| Other | 931 | 1235 | 54 |
| RegExp Unicode property escapes (`\p{...}`) not supported | 896 | 898 | 0 |
| RegExp pattern early errors not detected (invalid regex literal / pattern accepted) | 890 | 890 | 0 |
| `for await (... of ...)` does not parse | 784 | 784 | 0 |
| SharedArrayBuffer / Atomics missing | 736 | 0 | 2 |
| Other missing globals (ReferenceError: X is not defined) | 577 | 98 | 48 |
| Async test failed or $DONE never called | 543 | 309 | 6 |
| Explicit resource management (DisposableStack, using) missing | 452 | 0 | 0 |
| Object.defineProperty / property attributes not enforced (no TypeError on a non-configurable / non-writable redefinition) | 277 | 277 | 0 |
| `import.defer` / `import.source` (import phases) do not parse | 271 | 271 | 0 |
| Function name inference (NamedEvaluation) of anonymous functions / classes in defaults and destructuring | 133 | 112 | 18 |
| Timeout | 117 | 131 | 0 |
| RegExp pattern modifiers (`(?i:...)`) not supported | 104 | 104 | 0 |
| Worker crash (process died: segfault, stack overflow, unhandled .NET exception) | 47 | 98 | 0 |
| Negative test rejected for an unsupported construct (not an early error) | 44 | 62 | 0 |
| Decorators do not parse | 23 | 23 | 13 |
| Numeric separators (`1_000`) not supported | 12 | 12 | 0 |
| Lexer: Unicode identifier characters / escapes rejected ("Unexpected character") | 9 | 9 | 0 |
| ArrayBuffer.prototype.transfer / detach missing ($262.detachArrayBuffer) | 8 | 6 | 0 |
| Lexer: private names starting with `$` or `_` (`#$`, `#_`) do not lex | 4 | 4 | 2 |
| BigInt64Array / BigUint64Array missing | 4 | 2 | 0 |
| HL: generators and async functions rejected ("suspendable function on HL tier") | 0 | 9050 | 0 |
| **total** | 51360 | 60066 | 3089 |

## Harness-level blockers

- **propertyHelper.js (5,242 files, about 8,000 scenarios).** Baseline: the harness reads
  `Object.getOwnPropertyDescriptor(Object.getPrototypeOf(Uint8Array.prototype), "byteLength").get` at load, and the
  engine had no %TypedArray% intrinsic: every including file failed with "TypeError: Cannot read properties of
  undefined" before its test ran. **Fixed** (dd285c3f, compiler/QuoteLang/TypedArrayIntrinsicRuntime.fs). There is
  now a real %TypedArray%: the constructors' [[Prototype]], with `from`, `of` and `@@species`. Its shared prototype
  holds the getters, `set` / `subarray` / `slice`, `@@toStringTag`, `map` / `filter` / `fill` / `copyWithin` and the
  generic Array methods. `BYTES_PER_ELEMENT` is on the constructors and prototypes. Instances no longer have own copies
  of these properties.
  HL: the harness still does not compile ("Error compiling function 'isConfigurable' ...: Invalid primop: LowBuiltin
  "obj_delete_by_key" with 2 args": `delete obj[name]` on the HL tier; `delete obj.name` fails the same way with
  `obj_delete_by_name`, another 543 scenarios). That is owned by the js-semantics-unify branch.
- **temporalHelpers.js (2,827 files), testIntl.js (186 files):** loaded since object-literal accessors with computed
  keys parse (bda3e63a); the Temporal files now fail on Temporal itself.
- **atomicsHelper.js:** fails at load on baseline (TypeError: Cannot read properties of undefined; the engine has no
  SharedArrayBuffer or Atomics) and does not compile on HL (it has an async function).
- **HL only:** generators and async functions are rejected ("suspendable function on HL tier: unsupported", about
  6,300 scenarios), so asyncHelpers-based and generator tests fail on HL; iteratorZipUtils.js does not compile on HL.
- The other 28 harness files load on both tiers.

## Host (`$262`) and skips

`$262` has `global`, `gc` (`__forceMinorGC`), `evalScript` (indirect eval: a script's `let`/`const` do not reach
the global lexical scope as a real evalScript's would) and `detachArrayBuffer` (through
`ArrayBuffer.prototype.transfer`, added in dd285c3f with `transferToFixedLength` and `detached`: a detached buffer
has a null backing store).
Missing: `createRealm`, `agent`, `IsHTMLDDA`, `AbstractModuleSource`. Files that use one are skipped (890 scenarios,
459 files), as are CanBlockIsTrue files (a browser main thread cannot block). Module tests run (the module loader
resolves imports from files) on both tiers; on HL the module body is not checked to be HL-compiled. Self-importing
modules fail ("Circular module dependency detected").

Note: the negative parse/resolution files (4,711) were re-run after the full run with a stricter rule (an HL compile
failure such as "Invalid primop" no longer counts as a parse rejection) and merged into the results; it changed 2 HL
scenarios.

# Generated report

Generated by `App --test262-report` from the results of `App --test262 --tier baseline` and `--tier hl`.
A file passes when every mode it runs in (strict, sloppy, raw or module) passes; timeouts and crashes count as failures.
Pass rates are of the files that ran (skipped files excluded).

- baseline: `test262 b0f0d0972a66d8d35665c16edba725889faef15b tier baseline filter '' wall 4068s`
- hl: `test262 b0f0d0972a66d8d35665c16edba725889faef15b tier hl filter '' wall 12517s`

## Totals

| tier | files run | files pass | rate | files skipped | scenarios | pass | fail | timeout | crash | skip |
|---|---|---|---|---|---|---|---|---|---|---|
| baseline | 53369 | 26584 | 26584/53369 (49.8%) | 459 | 103414 | 51164 | 51196 | 117 | 47 | 890 |
| hl | 53369 | 22213 | 22213/53369 (41.6%) | 459 | 103414 | 42458 | 59835 | 131 | 100 | 890 |

Tier disagreements (scenarios that pass on one tier and not the other): 9850 (pass on baseline only: 9278, on HL only: 572).

## By directory

| directory | files | baseline | hl |
|---|---|---|---|
| annexB/built-ins | 241 | 44/225 (19.6%) | 46/225 (20.4%) |
| annexB/language | 845 | 276/819 (33.7%) | 360/819 (44.0%) |
| built-ins/AbstractModuleSource | 8 | - | - |
| built-ins/AggregateError | 25 | 0/24 (0.0%) | 1/24 (4.2%) |
| built-ins/Array | 3084 | 2178/3068 (71.0%) | 2173/3068 (70.8%) |
| built-ins/ArrayBuffer | 221 | 92/220 (41.8%) | 93/220 (42.3%) |
| built-ins/ArrayIteratorPrototype | 28 | 27/28 (96.4%) | 27/28 (96.4%) |
| built-ins/AsyncDisposableStack | 104 | 0/103 (0.0%) | 1/103 (1.0%) |
| built-ins/AsyncFromSyncIteratorPrototype | 38 | 0/38 (0.0%) | 0/38 (0.0%) |
| built-ins/AsyncFunction | 18 | 11/17 (64.7%) | 0/17 (0.0%) |
| built-ins/AsyncGeneratorFunction | 23 | 0/21 (0.0%) | 0/21 (0.0%) |
| built-ins/AsyncGeneratorPrototype | 48 | 0/48 (0.0%) | 0/48 (0.0%) |
| built-ins/AsyncIteratorPrototype | 13 | 0/13 (0.0%) | 0/13 (0.0%) |
| built-ins/Atomics | 389 | 0/270 (0.0%) | 23/270 (8.5%) |
| built-ins/BigInt | 77 | 61/76 (80.3%) | 43/76 (56.6%) |
| built-ins/Boolean | 51 | 41/50 (82.0%) | 41/50 (82.0%) |
| built-ins/DataView | 560 | 407/558 (72.9%) | 391/558 (70.1%) |
| built-ins/Date | 610 | 249/607 (41.0%) | 249/607 (41.0%) |
| built-ins/DisposableStack | 93 | 0/92 (0.0%) | 1/92 (1.1%) |
| built-ins/Error | 93 | 35/88 (39.8%) | 35/88 (39.8%) |
| built-ins/FinalizationRegistry | 47 | 0/46 (0.0%) | 0/46 (0.0%) |
| built-ins/Function | 509 | 384/496 (77.4%) | 338/496 (68.1%) |
| built-ins/GeneratorFunction | 23 | 9/21 (42.9%) | 1/21 (4.8%) |
| built-ins/GeneratorPrototype | 61 | 53/61 (86.9%) | 0/61 (0.0%) |
| built-ins/Infinity | 6 | 1/6 (16.7%) | 1/6 (16.7%) |
| built-ins/Iterator | 684 | 18/683 (2.6%) | 44/683 (6.4%) |
| built-ins/JSON | 166 | 109/164 (66.5%) | 109/164 (66.5%) |
| built-ins/Map | 204 | 121/203 (59.6%) | 120/203 (59.1%) |
| built-ins/MapIteratorPrototype | 11 | 11/11 (100.0%) | 11/11 (100.0%) |
| built-ins/Math | 327 | 260/327 (79.5%) | 260/327 (79.5%) |
| built-ins/NaN | 6 | 1/6 (16.7%) | 1/6 (16.7%) |
| built-ins/NativeErrors | 94 | 69/88 (78.4%) | 69/88 (78.4%) |
| built-ins/Number | 340 | 266/339 (78.5%) | 265/339 (78.2%) |
| built-ins/Object | 3411 | 2105/3410 (61.7%) | 2056/3410 (60.3%) |
| built-ins/Promise | 732 | 313/731 (42.8%) | 313/731 (42.8%) |
| built-ins/Proxy | 311 | 116/274 (42.3%) | 115/274 (42.0%) |
| built-ins/Reflect | 153 | 99/153 (64.7%) | 98/153 (64.1%) |
| built-ins/RegExp | 1879 | 477/1867 (25.5%) | 482/1867 (25.8%) |
| built-ins/RegExpStringIteratorPrototype | 17 | 10/17 (58.8%) | 10/17 (58.8%) |
| built-ins/Set | 383 | 143/382 (37.4%) | 129/382 (33.8%) |
| built-ins/SetIteratorPrototype | 11 | 11/11 (100.0%) | 11/11 (100.0%) |
| built-ins/ShadowRealm | 64 | 0/61 (0.0%) | 0/61 (0.0%) |
| built-ins/SharedArrayBuffer | 104 | 0/103 (0.0%) | 9/103 (8.7%) |
| built-ins/String | 1223 | 894/1220 (73.3%) | 895/1220 (73.4%) |
| built-ins/StringIteratorPrototype | 7 | 7/7 (100.0%) | 7/7 (100.0%) |
| built-ins/SuppressedError | 22 | 0/21 (0.0%) | 1/21 (4.8%) |
| built-ins/Symbol | 98 | 59/79 (74.7%) | 59/79 (74.7%) |
| built-ins/Temporal | 4626 | 0/4626 (0.0%) | 36/4626 (0.8%) |
| built-ins/ThrowTypeError | 14 | 0/13 (0.0%) | 0/13 (0.0%) |
| built-ins/TypedArray | 1453 | 492/1453 (33.9%) | 479/1453 (33.0%) |
| built-ins/TypedArrayConstructors | 744 | 466/720 (64.7%) | 455/720 (63.2%) |
| built-ins/Uint8Array | 70 | 8/70 (11.4%) | 8/70 (11.4%) |
| built-ins/WeakMap | 141 | 63/140 (45.0%) | 63/140 (45.0%) |
| built-ins/WeakRef | 29 | 0/28 (0.0%) | 0/28 (0.0%) |
| built-ins/WeakSet | 85 | 40/84 (47.6%) | 40/84 (47.6%) |
| built-ins/decodeURI | 55 | 17/55 (30.9%) | 17/55 (30.9%) |
| built-ins/decodeURIComponent | 56 | 17/56 (30.4%) | 17/56 (30.4%) |
| built-ins/encodeURI | 31 | 19/31 (61.3%) | 19/31 (61.3%) |
| built-ins/encodeURIComponent | 31 | 19/31 (61.3%) | 19/31 (61.3%) |
| built-ins/eval | 10 | 7/10 (70.0%) | 7/10 (70.0%) |
| built-ins/global | 29 | 18/29 (62.1%) | 18/29 (62.1%) |
| built-ins/isFinite | 15 | 11/15 (73.3%) | 11/15 (73.3%) |
| built-ins/isNaN | 15 | 11/15 (73.3%) | 11/15 (73.3%) |
| built-ins/parseFloat | 54 | 48/54 (88.9%) | 48/54 (88.9%) |
| built-ins/parseInt | 55 | 46/55 (83.6%) | 46/55 (83.6%) |
| built-ins/undefined | 8 | 2/8 (25.0%) | 2/8 (25.0%) |
| harness | 117 | 113/115 (98.3%) | 90/115 (78.3%) |
| intl402 | 22 | 1/22 (4.5%) | 1/22 (4.5%) |
| intl402/Array | 2 | 1/2 (50.0%) | 1/2 (50.0%) |
| intl402/BigInt | 11 | 3/11 (27.3%) | 3/11 (27.3%) |
| intl402/Collator | 65 | 1/64 (1.6%) | 1/64 (1.6%) |
| intl402/Date | 12 | 5/12 (41.7%) | 5/12 (41.7%) |
| intl402/DateTimeFormat | 246 | 40/245 (16.3%) | 41/245 (16.7%) |
| intl402/DisplayNames | 57 | 4/56 (7.1%) | 4/56 (7.1%) |
| intl402/DurationFormat | 110 | 0/110 (0.0%) | 0/110 (0.0%) |
| intl402/FallbackSymbol | 2 | 0/1 (0.0%) | 0/1 (0.0%) |
| intl402/Intl | 66 | 1/66 (1.5%) | 1/66 (1.5%) |
| intl402/ListFormat | 81 | 1/80 (1.2%) | 1/80 (1.2%) |
| intl402/Locale | 191 | 2/190 (1.1%) | 2/190 (1.1%) |
| intl402/Number | 7 | 4/7 (57.1%) | 4/7 (57.1%) |
| intl402/NumberFormat | 251 | 36/250 (14.4%) | 36/250 (14.4%) |
| intl402/PluralRules | 53 | 1/52 (1.9%) | 1/52 (1.9%) |
| intl402/RelativeTimeFormat | 80 | 0/79 (0.0%) | 0/79 (0.0%) |
| intl402/Segmenter | 79 | 2/77 (2.6%) | 2/77 (2.6%) |
| intl402/String | 19 | 2/19 (10.5%) | 2/19 (10.5%) |
| intl402/Temporal | 2054 | 0/2054 (0.0%) | 4/2054 (0.2%) |
| intl402/TypedArray | 1 | 1/1 (100.0%) | 1/1 (100.0%) |
| language/arguments-object | 263 | 142/263 (54.0%) | 87/263 (33.1%) |
| language/asi | 102 | 89/102 (87.3%) | 88/102 (86.3%) |
| language/block-scope | 145 | 140/145 (96.6%) | 139/145 (95.9%) |
| language/comments | 52 | 39/52 (75.0%) | 41/52 (78.8%) |
| language/computed-property-names | 48 | 35/48 (72.9%) | 32/48 (66.7%) |
| language/destructuring | 19 | 15/19 (78.9%) | 15/19 (78.9%) |
| language/directive-prologue | 62 | 35/62 (56.5%) | 35/62 (56.5%) |
| language/eval-code | 347 | 152/346 (43.9%) | 76/346 (22.0%) |
| language/export | 3 | 2/3 (66.7%) | 2/3 (66.7%) |
| language/expressions | 11156 | 7669/11140 (68.8%) | 5435/11140 (48.8%) |
| language/function-code | 217 | 208/217 (95.9%) | 208/217 (95.9%) |
| language/future-reserved-words | 55 | 35/55 (63.6%) | 35/55 (63.6%) |
| language/global-code | 42 | 10/42 (23.8%) | 11/42 (26.2%) |
| language/identifier-resolution | 14 | 13/14 (92.9%) | 12/14 (85.7%) |
| language/identifiers | 268 | 252/268 (94.0%) | 238/268 (88.8%) |
| language/import | 129 | 13/129 (10.1%) | 13/129 (10.1%) |
| language/keywords | 25 | 24/25 (96.0%) | 24/25 (96.0%) |
| language/line-terminators | 41 | 31/41 (75.6%) | 31/41 (75.6%) |
| language/literals | 536 | 257/536 (47.9%) | 230/536 (42.9%) |
| language/module-code | 599 | 314/596 (52.7%) | 314/596 (52.7%) |
| language/punctuators | 11 | 11/11 (100.0%) | 11/11 (100.0%) |
| language/reserved-words | 27 | 26/27 (96.3%) | 26/27 (96.3%) |
| language/rest-parameters | 11 | 11/11 (100.0%) | 10/11 (90.9%) |
| language/source-text | 1 | 1/1 (100.0%) | 1/1 (100.0%) |
| language/statementList | 80 | 74/80 (92.5%) | 74/80 (92.5%) |
| language/statements | 9399 | 5780/9399 (61.5%) | 3931/9399 (41.8%) |
| language/types | 113 | 102/111 (91.9%) | 102/111 (91.9%) |
| language/white-space | 67 | 67/67 (100.0%) | 67/67 (100.0%) |
| staging | 4 | 0/4 (0.0%) | 0/4 (0.0%) |
| staging/Temporal | 2 | 0/2 (0.0%) | 0/2 (0.0%) |
| staging/Uint8Array | 1 | 0/1 (0.0%) | 0/1 (0.0%) |
| staging/built-ins | 8 | 2/8 (25.0%) | 2/8 (25.0%) |
| staging/decorators | 7 | 5/7 (71.4%) | 5/7 (71.4%) |
| staging/explicit-resource-management | 53 | 6/52 (11.5%) | 3/52 (5.8%) |
| staging/set-methods | 3 | 0/3 (0.0%) | 0/3 (0.0%) |
| staging/sm | 1406 | 564/1322 (42.7%) | 530/1322 (40.1%) |
| staging/source-phase-imports | 2 | 0/1 (0.0%) | 0/1 (0.0%) |
| staging/top-level-await | 1 | 1/1 (100.0%) | 1/1 (100.0%) |

## Top 30 failing directories (by baseline failures; three levels, four under a prototype)

| directory | baseline failing | hl failing | files |
|---|---|---|---|
| language/statements/class | 1560 | 2725 | 4419 |
| language/expressions/class | 1474 | 2612 | 4109 |
| language/statements/for-await-of | 1142 | 1142 | 1234 |
| built-ins/Temporal/ZonedDateTime | 906 | 900 | 906 |
| built-ins/Temporal/PlainDateTime | 778 | 774 | 778 |
| built-ins/Temporal/PlainDate | 656 | 652 | 656 |
| built-ins/RegExp/property-escapes | 612 | 612 | 613 |
| intl402/Temporal/ZonedDateTime | 594 | 594 | 594 |
| built-ins/Temporal/Duration | 545 | 541 | 545 |
| language/expressions/async-generator | 537 | 537 | 623 |
| built-ins/Temporal/PlainYearMonth | 511 | 506 | 511 |
| language/expressions/dynamic-import | 500 | 556 | 1005 |
| intl402/Temporal/PlainDate | 496 | 495 | 496 |
| built-ins/Temporal/PlainTime | 493 | 489 | 493 |
| intl402/Temporal/PlainDateTime | 486 | 486 | 486 |
| built-ins/Object/defineProperty | 483 | 494 | 1131 |
| built-ins/Temporal/Instant | 467 | 463 | 467 |
| language/expressions/object | 376 | 662 | 1170 |
| built-ins/Object/defineProperties | 343 | 345 | 632 |
| intl402/Temporal/PlainYearMonth | 328 | 327 | 328 |
| annexB/language/eval-code | 313 | 259 | 469 |
| language/statements/async-generator | 269 | 269 | 301 |
| built-ins/RegExp | 226 | 226 | 488 |
| language/literals/regexp | 222 | 222 | 240 |
| built-ins/Temporal/PlainMonthDay | 199 | 195 | 199 |
| language/module-code | 195 | 195 | 284 |
| language/eval-code/direct | 178 | 244 | 286 |
| staging/sm/Iterator | 154 | 146 | 174 |
| built-ins/Object/create | 133 | 133 | 320 |
| annexB/language/function-code | 103 | 92 | 159 |

## By feature tag

| feature | files | baseline | hl |
|---|---|---|---|
| AggregateError | 31 | 0/30 (0.0%) | 1/30 (3.3%) |
| Array.fromAsync | 95 | 0/95 (0.0%) | 0/95 (0.0%) |
| Array.prototype.at | 12 | 11/12 (91.7%) | 11/12 (91.7%) |
| Array.prototype.flat | 15 | 12/15 (80.0%) | 12/15 (80.0%) |
| Array.prototype.flatMap | 21 | 16/21 (76.2%) | 16/21 (76.2%) |
| Array.prototype.includes | 69 | 29/69 (42.0%) | 29/69 (42.0%) |
| Array.prototype.values | 4 | 3/4 (75.0%) | 2/4 (50.0%) |
| ArrayBuffer | 278 | 71/278 (25.5%) | 74/278 (26.6%) |
| Atomics | 386 | 0/266 (0.0%) | 24/266 (9.0%) |
| Atomics.pause | 5 | 0/5 (0.0%) | 0/5 (0.0%) |
| Atomics.waitAsync | 101 | 0/48 (0.0%) | 0/48 (0.0%) |
| BigInt | 1506 | 643/1448 (44.4%) | 496/1448 (34.3%) |
| DataView | 193 | 73/193 (37.8%) | 57/193 (29.5%) |
| DataView.prototype.getFloat32 | 7 | 7/7 (100.0%) | 7/7 (100.0%) |
| DataView.prototype.getFloat64 | 5 | 5/5 (100.0%) | 5/5 (100.0%) |
| DataView.prototype.getInt16 | 7 | 7/7 (100.0%) | 7/7 (100.0%) |
| DataView.prototype.getInt32 | 7 | 7/7 (100.0%) | 7/7 (100.0%) |
| DataView.prototype.getInt8 | 5 | 5/5 (100.0%) | 5/5 (100.0%) |
| DataView.prototype.getUint16 | 7 | 7/7 (100.0%) | 7/7 (100.0%) |
| DataView.prototype.getUint32 | 7 | 7/7 (100.0%) | 7/7 (100.0%) |
| DataView.prototype.setUint8 | 56 | 46/56 (82.1%) | 38/56 (67.9%) |
| Error.isError | 13 | 0/11 (0.0%) | 0/11 (0.0%) |
| FinalizationRegistry | 49 | 0/48 (0.0%) | 0/48 (0.0%) |
| Float16Array | 51 | 11/50 (22.0%) | 11/50 (22.0%) |
| Float32Array | 7 | 2/6 (33.3%) | 4/6 (66.7%) |
| Float64Array | 7 | 2/6 (33.3%) | 4/6 (66.7%) |
| Int16Array | 2 | 2/2 (100.0%) | 2/2 (100.0%) |
| Int32Array | 4 | 4/4 (100.0%) | 4/4 (100.0%) |
| Int8Array | 38 | 28/38 (73.7%) | 30/38 (78.9%) |
| Intl-enumeration | 35 | 0/35 (0.0%) | 0/35 (0.0%) |
| Intl.DateTimeFormat-datetimestyle | 16 | 0/16 (0.0%) | 0/16 (0.0%) |
| Intl.DateTimeFormat-dayPeriod | 12 | 1/12 (8.3%) | 1/12 (8.3%) |
| Intl.DateTimeFormat-extend-timezonename | 2 | 0/2 (0.0%) | 0/2 (0.0%) |
| Intl.DateTimeFormat-formatRange | 37 | 6/37 (16.2%) | 6/37 (16.2%) |
| Intl.DateTimeFormat-fractionalSecondDigits | 10 | 1/10 (10.0%) | 1/10 (10.0%) |
| Intl.DisplayNames | 47 | 4/46 (8.7%) | 4/46 (8.7%) |
| Intl.DisplayNames-v2 | 12 | 0/12 (0.0%) | 0/12 (0.0%) |
| Intl.DurationFormat | 111 | 0/111 (0.0%) | 0/111 (0.0%) |
| Intl.Era-monthcode | 1566 | 2/1566 (0.1%) | 3/1566 (0.2%) |
| Intl.ListFormat | 81 | 1/80 (1.2%) | 1/80 (1.2%) |
| Intl.Locale | 206 | 2/205 (1.0%) | 2/205 (1.0%) |
| Intl.Locale-info | 78 | 2/78 (2.6%) | 2/78 (2.6%) |
| Intl.NumberFormat-unified | 68 | 2/68 (2.9%) | 2/68 (2.9%) |
| Intl.NumberFormat-v3 | 99 | 5/99 (5.1%) | 5/99 (5.1%) |
| Intl.RelativeTimeFormat | 79 | 0/78 (0.0%) | 0/78 (0.0%) |
| Intl.Segmenter | 79 | 2/77 (2.6%) | 2/77 (2.6%) |
| IsHTMLDDA | 42 | - | - |
| Iterator.prototype.join | 18 | 1/18 (5.6%) | 2/18 (11.1%) |
| Map | 40 | 22/40 (55.0%) | 21/40 (52.5%) |
| Math.sumPrecise | 10 | 0/10 (0.0%) | 0/10 (0.0%) |
| Object.fromEntries | 25 | 17/25 (68.0%) | 17/25 (68.0%) |
| Object.hasOwn | 62 | 54/62 (87.1%) | 54/62 (87.1%) |
| Object.is | 2 | 1/2 (50.0%) | 1/2 (50.0%) |
| Promise | 4 | 2/4 (50.0%) | 2/4 (50.0%) |
| Promise.allSettled | 102 | 35/102 (34.3%) | 35/102 (34.3%) |
| Promise.any | 92 | 38/92 (41.3%) | 38/92 (41.3%) |
| Promise.prototype.finally | 29 | 9/29 (31.0%) | 9/29 (31.0%) |
| Proxy | 479 | 150/441 (34.0%) | 149/441 (33.8%) |
| Reflect | 478 | 175/396 (44.2%) | 172/396 (43.4%) |
| Reflect.construct | 704 | 52/702 (7.4%) | 51/702 (7.3%) |
| Reflect.set | 46 | 16/45 (35.6%) | 16/45 (35.6%) |
| Reflect.setPrototypeOf | 23 | 5/23 (21.7%) | 5/23 (21.7%) |
| RegExp.escape | 21 | 19/20 (95.0%) | 19/20 (95.0%) |
| Set | 38 | 12/38 (31.6%) | 12/38 (31.6%) |
| ShadowRealm | 64 | 0/61 (0.0%) | 0/61 (0.0%) |
| SharedArrayBuffer | 467 | 0/346 (0.0%) | 10/346 (2.9%) |
| String.fromCodePoint | 22 | 15/22 (68.2%) | 19/22 (86.4%) |
| String.prototype.at | 11 | 9/11 (81.8%) | 9/11 (81.8%) |
| String.prototype.endsWith | 27 | 23/27 (85.2%) | 23/27 (85.2%) |
| String.prototype.includes | 26 | 22/26 (84.6%) | 22/26 (84.6%) |
| String.prototype.isWellFormed | 8 | 0/8 (0.0%) | 0/8 (0.0%) |
| String.prototype.matchAll | 16 | 14/15 (93.3%) | 14/15 (93.3%) |
| String.prototype.replaceAll | 41 | 22/40 (55.0%) | 22/40 (55.0%) |
| String.prototype.toWellFormed | 8 | 0/8 (0.0%) | 0/8 (0.0%) |
| String.prototype.trimEnd | 24 | 22/24 (91.7%) | 22/24 (91.7%) |
| String.prototype.trimStart | 23 | 21/23 (91.3%) | 21/23 (91.3%) |
| Symbol | 1494 | 527/1445 (36.5%) | 501/1445 (34.7%) |
| Symbol.asyncIterator | 538 | 0/537 (0.0%) | 0/537 (0.0%) |
| Symbol.hasInstance | 17 | 14/16 (87.5%) | 14/16 (87.5%) |
| Symbol.isConcatSpreadable | 34 | 17/33 (51.5%) | 17/33 (51.5%) |
| Symbol.iterator | 1867 | 788/1864 (42.3%) | 558/1864 (29.9%) |
| Symbol.match | 88 | 15/86 (17.4%) | 15/86 (17.4%) |
| Symbol.matchAll | 63 | 33/61 (54.1%) | 33/61 (54.1%) |
| Symbol.prototype.description | 8 | 7/8 (87.5%) | 7/8 (87.5%) |
| Symbol.replace | 98 | 14/95 (14.7%) | 14/95 (14.7%) |
| Symbol.search | 37 | 8/35 (22.9%) | 8/35 (22.9%) |
| Symbol.species | 284 | 110/272 (40.4%) | 109/272 (40.1%) |
| Symbol.split | 58 | 2/54 (3.7%) | 2/54 (3.7%) |
| Symbol.toPrimitive | 233 | 118/217 (54.4%) | 86/217 (39.6%) |
| Symbol.toStringTag | 131 | 39/130 (30.0%) | 39/130 (30.0%) |
| Symbol.unscopables | 45 | 6/44 (13.6%) | 6/44 (13.6%) |
| Temporal | 6762 | 0/6762 (0.0%) | 41/6762 (0.6%) |
| TypedArray | 2537 | 997/2396 (41.6%) | 992/2396 (41.4%) |
| TypedArray.prototype.at | 13 | 6/13 (46.2%) | 6/13 (46.2%) |
| Uint16Array | 6 | 2/6 (33.3%) | 4/6 (66.7%) |
| Uint32Array | 2 | 2/2 (100.0%) | 2/2 (100.0%) |
| Uint8Array | 13 | 7/13 (53.8%) | 9/13 (69.2%) |
| Uint8ClampedArray | 6 | 2/6 (33.3%) | 4/6 (66.7%) |
| WeakMap | 79 | 34/79 (43.0%) | 34/79 (43.0%) |
| WeakRef | 37 | 0/36 (0.0%) | 0/36 (0.0%) |
| WeakSet | 34 | 17/34 (50.0%) | 17/34 (50.0%) |
| __getter__ | 27 | 0/27 (0.0%) | 0/27 (0.0%) |
| __proto__ | 20 | 3/20 (15.0%) | 3/20 (15.0%) |
| __setter__ | 27 | 0/27 (0.0%) | 0/27 (0.0%) |
| align-detached-buffer-semantics-with-web-reality | 158 | 94/146 (64.4%) | 92/146 (63.0%) |
| arbitrary-module-namespace-names | 16 | 7/16 (43.8%) | 7/16 (43.8%) |
| array-find-from-last | 109 | 53/109 (48.6%) | 53/109 (48.6%) |
| array-grouping | 28 | 26/28 (92.9%) | 24/28 (85.7%) |
| arraybuffer-transfer | 59 | 35/59 (59.3%) | 35/59 (59.3%) |
| arrow-function | 950 | 173/899 (19.2%) | 125/899 (13.9%) |
| async-functions | 705 | 500/656 (76.2%) | 143/656 (21.8%) |
| async-iteration | 4971 | 328/4967 (6.6%) | 326/4967 (6.6%) |
| await-dictionary | 89 | 2/89 (2.2%) | 2/89 (2.2%) |
| caller | 23 | 21/23 (91.3%) | 21/23 (91.3%) |
| canonical-tz | 19 | 0/19 (0.0%) | 0/19 (0.0%) |
| change-array-by-copy | 137 | 10/137 (7.3%) | 10/137 (7.3%) |
| class | 4916 | 3430/4901 (70.0%) | 2169/4901 (44.3%) |
| class-fields-private | 1144 | 924/1144 (80.8%) | 747/1144 (65.3%) |
| class-fields-private-in | 19 | 15/19 (78.9%) | 12/19 (63.2%) |
| class-fields-public | 2159 | 1627/2159 (75.4%) | 1077/2159 (49.9%) |
| class-methods-private | 1709 | 1118/1703 (65.6%) | 674/1703 (39.6%) |
| class-static-block | 66 | 38/66 (57.6%) | 35/66 (53.0%) |
| class-static-fields-private | 345 | 293/344 (85.2%) | 185/344 (53.8%) |
| class-static-fields-public | 295 | 245/295 (83.1%) | 226/295 (76.6%) |
| class-static-methods-private | 1513 | 909/1510 (60.2%) | 389/1510 (25.8%) |
| coalesce-expression | 26 | 19/25 (76.0%) | 21/25 (84.0%) |
| computed-property-names | 488 | 381/486 (78.4%) | 316/486 (65.0%) |
| const | 15 | 11/15 (73.3%) | 1/15 (6.7%) |
| cross-realm | 203 | - | - |
| decorators | 31 | 7/31 (22.6%) | 9/31 (29.0%) |
| default-parameters | 2269 | 2150/2268 (94.8%) | 880/2268 (38.8%) |
| destructuring-assignment | 141 | 127/141 (90.1%) | 127/141 (90.1%) |
| destructuring-binding | 6637 | 5370/6632 (81.0%) | 2735/6632 (41.2%) |
| dynamic-import | 1011 | 507/1011 (50.1%) | 451/1011 (44.6%) |
| error-cause | 5 | 0/5 (0.0%) | 0/5 (0.0%) |
| error-stack-accessor | 35 | 0/33 (0.0%) | 0/33 (0.0%) |
| explicit-resource-management | 483 | 42/475 (8.8%) | 36/475 (7.6%) |
| exponentiation | 105 | 65/105 (61.9%) | 60/105 (57.1%) |
| export-star-as-namespace-from-module | 19 | 4/19 (21.1%) | 4/19 (21.1%) |
| for-in-order | 9 | 9/9 (100.0%) | 9/9 (100.0%) |
| for-of | 5 | 4/5 (80.0%) | 4/5 (80.0%) |
| generators | 4129 | 3212/4123 (77.9%) | 291/4123 (7.1%) |
| globalThis | 148 | 58/148 (39.2%) | 10/148 (6.8%) |
| hashbang | 29 | 19/29 (65.5%) | 21/29 (72.4%) |
| host-gc-required | 15 | 9/14 (64.3%) | 8/14 (57.1%) |
| immutable-arraybuffer | 72 | 1/72 (1.4%) | 1/72 (1.4%) |
| import-attributes | 101 | 16/101 (15.8%) | 15/101 (14.9%) |
| import-bytes | 5 | 0/5 (0.0%) | 0/5 (0.0%) |
| import-defer | 252 | 94/252 (37.3%) | 94/252 (37.3%) |
| import-text | 6 | 0/6 (0.0%) | 0/6 (0.0%) |
| import.meta | 23 | 20/23 (87.0%) | 18/23 (78.3%) |
| intl-normative-optional | 8 | 0/7 (0.0%) | 0/7 (0.0%) |
| iterator-chunking | 82 | 5/82 (6.1%) | 2/82 (2.4%) |
| iterator-helpers | 586 | 13/571 (2.3%) | 39/571 (6.8%) |
| iterator-includes | 44 | 0/44 (0.0%) | 2/44 (4.5%) |
| iterator-sequencing | 40 | 0/40 (0.0%) | 3/40 (7.5%) |
| joint-iteration | 82 | 0/82 (0.0%) | 5/82 (6.1%) |
| json-modules | 14 | 1/14 (7.1%) | 1/14 (7.1%) |
| json-parse-with-source | 22 | 0/21 (0.0%) | 0/21 (0.0%) |
| json-superset | 4 | 4/4 (100.0%) | 4/4 (100.0%) |
| legacy-regexp | 26 | 1/19 (5.3%) | 1/19 (5.3%) |
| let | 77 | 45/77 (58.4%) | 23/77 (29.9%) |
| logical-assignment-operators | 111 | 75/108 (69.4%) | 66/108 (61.1%) |
| new.target | 63 | 15/63 (23.8%) | 15/63 (23.8%) |
| nonextensible-applies-to-private | 4 | 0/4 (0.0%) | 0/4 (0.0%) |
| numeric-separator-literal | 159 | 150/159 (94.3%) | 131/159 (82.4%) |
| object-rest | 358 | 219/358 (61.2%) | 151/358 (42.2%) |
| object-spread | 135 | 76/135 (56.3%) | 68/135 (50.4%) |
| optional-catch-binding | 5 | 5/5 (100.0%) | 4/5 (80.0%) |
| optional-chaining | 56 | 46/56 (82.1%) | 40/56 (71.4%) |
| promise-try | 15 | 8/15 (53.3%) | 8/15 (53.3%) |
| promise-with-resolvers | 10 | 3/10 (30.0%) | 3/10 (30.0%) |
| proxy-missing-checks | 3 | 0/3 (0.0%) | 0/3 (0.0%) |
| regexp-dotall | 17 | 1/16 (6.2%) | 1/16 (6.2%) |
| regexp-duplicate-named-groups | 19 | 0/19 (0.0%) | 0/19 (0.0%) |
| regexp-lookbehind | 19 | 2/19 (10.5%) | 2/19 (10.5%) |
| regexp-match-indices | 31 | 1/30 (3.3%) | 1/30 (3.3%) |
| regexp-modifiers | 230 | 18/230 (7.8%) | 18/230 (7.8%) |
| regexp-named-groups | 100 | 3/100 (3.0%) | 3/100 (3.0%) |
| regexp-unicode-property-escapes | 681 | 23/681 (3.4%) | 23/681 (3.4%) |
| regexp-v-flag | 187 | 46/186 (24.7%) | 46/186 (24.7%) |
| resizable-arraybuffer | 471 | 19/471 (4.0%) | 22/471 (4.7%) |
| rest-parameters | 96 | 84/96 (87.5%) | 84/96 (87.5%) |
| set-methods | 193 | 35/193 (18.1%) | 21/193 (10.9%) |
| source-phase-imports | 253 | 149/241 (61.8%) | 149/241 (61.8%) |
| source-phase-imports-module-source | 109 | 63/105 (60.0%) | 63/105 (60.0%) |
| stable-array-sort | 4 | 4/4 (100.0%) | 4/4 (100.0%) |
| stable-typedarray-sort | 1 | 0/1 (0.0%) | 0/1 (0.0%) |
| string-trimming | 54 | 50/54 (92.6%) | 50/54 (92.6%) |
| super | 19 | 1/19 (5.3%) | 1/19 (5.3%) |
| symbols-as-weakmap-keys | 29 | 8/29 (27.6%) | 8/29 (27.6%) |
| tail-call-optimization | 35 | 0/34 (0.0%) | 33/34 (97.1%) |
| template | 1 | 0/1 (0.0%) | 0/1 (0.0%) |
| top-level-await | 277 | 223/277 (80.5%) | 223/277 (80.5%) |
| u180e | 25 | 19/25 (76.0%) | 19/25 (76.0%) |
| uint8array-base64 | 71 | 8/71 (11.3%) | 8/71 (11.3%) |
| upsert | 72 | 23/72 (31.9%) | 23/72 (31.9%) |
| well-formed-json-stringify | 1 | 1/1 (100.0%) | 1/1 (100.0%) |

## Host

Every case runs in a fresh world (Js.Program.resetEngineForTesting) inside a worker process; the harness
(assert.js, sta.js, doneprintHandle.js for async tests, then the listed includes) is concatenated before the
test, with `"use strict";` in front for the strict run. Module tests run the harness as a classic script, then
the test file through the engine's module loader (Js.Program.runModuleToString), which resolves imports from files.
On the HL tier a passing case must show an HL/CPS compile in its compile log (module tests excepted).

`$262` provides `global`, `gc` (`__forceMinorGC`), `evalScript` (indirect eval: a script's `let`/`const` do
not reach the global lexical scope as a real evalScript's would) and `detachArrayBuffer` (through
`ArrayBuffer.prototype.transfer`, which the engine does not have yet, so it throws a TypeError).
Missing: `createRealm`, `agent`, `IsHTMLDDA`, `AbstractModuleSource`; files that use them are skipped (below).

## Skipped

| reason | scenarios (baseline) |
|---|---|
| host: no $262.createRealm | 555 |
| host: no $262.agent (no worker agents) | 224 |
| host: no $262.IsHTMLDDA | 84 |
| host: the main thread cannot block (browser host is CanBlockIsFalse) | 14 |
| host: no $262.AbstractModuleSource | 13 |
