# test262 status

[test262](https://github.com/tc39/test262), the ECMAScript conformance suite, at commit
`b0f0d0972a66d8d35665c16edba725889faef15b` (2026-12-04), checked out outside the repository in `~/Dev/test262`
(pinned in `tests/test262/config`; the runner refuses another commit without `--any-commit`). Full run of
2026-12-06 on devbir1, branch `test262-runner`; raw per-case results in `~/Dev/logs/test262/20261206-054641/`
(`results-<tier>.tsv`, `disagree.tsv`).

| | baseline | HL/CPS |
|---|---|---|
| files passing (of 53,369 run) | **20,093 (37.6 %)** | **16,795 (31.5 %)** |
| scenarios passing (of 103,414; a file runs strict and sloppy unless flagged) | 38,260 | 31,977 |
| timeouts / crashes | 124 / 45 | 102 / 104 |
| wall time (2 workers baseline, 3 workers HL, run side by side) | 57 min | 131 min |

Tier disagreements: **7,405 scenarios** pass on one tier only (6,844 on baseline only, 561 on HL only).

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
`built-ins/RegExp/`. The table is of the full run before the %TypedArray% / transfer work below; that work removes
the first and the `transfer` rows on baseline (see "Harness-level blockers").

Within the five areas, the big causes are parse failures, not wrong semantics:
- async generators (`async *m() {}` in class bodies: 5,181 of the 17,642 failing scenarios);
- propertyHelper.js, on baseline the missing %TypedArray% (1,814);
- Unicode identifiers in the lexer (1,020);
- private generator methods (1,208);
- class fields and static blocks (680);
- private names `#$` / `#_` (680);
- `for await` (758);
- RegExp `\p{...}` (897) and RegExp early errors (524).

| root cause | failing scenarios, baseline | HL | baseline, in the triaged areas |
|---|---|---|---|
| Wrong value (assertion failed) | 8060 | 9642 | 939 |
| propertyHelper.js fails at load: no %TypedArray% intrinsic (baseline) / HL `delete obj[k]` primop | 8021 | 7501 | 1814 |
| Parser: computed-key accessor in an object literal (`get [k]() {}`); blocks temporalHelpers.js / testIntl.js | 7167 | 7167 | 630 |
| Async generators not supported (async function*, async *m(), class bodies) | 7049 | 7049 | 5181 |
| Temporal not implemented | 7004 | 6804 | 0 |
| TypeError reading a property of undefined (engine internal) | 4288 | 6821 | 322 |
| Missing TypeError (operation should throw, does not) | 1992 | 1925 | 141 |
| Early errors not detected (negative parse test ran) | 1937 | 1511 | 570 |
| BigInt64Array / BigUint64Array missing | 1613 | 0 | 8 |
| Other parse failures of valid code | 1271 | 1342 | 46 |
| Lexer: Unicode identifier characters / escapes rejected ("Unexpected character") | 1259 | 1259 | 1020 |
| Private generator methods not supported in class bodies | 1248 | 1248 | 1208 |
| Wrong error type thrown | 1213 | 495 | 338 |
| Function name inference (NamedEvaluation) of anonymous functions / classes in defaults and destructuring | 1071 | 652 | 524 |
| Iterator helpers (global Iterator) missing | 972 | 0 | 0 |
| Other | 941 | 1565 | 82 |
| RegExp Unicode property escapes (`\p{...}`) not supported | 897 | 898 | 897 |
| RegExp pattern early errors not detected (invalid regex literal / pattern accepted) | 890 | 890 | 524 |
| `for await (... of ...)` does not parse | 784 | 784 | 758 |
| Class fields / static blocks / computed class element names do not parse | 778 | 778 | 680 |
| Object.defineProperty: key coercion and descriptor semantics (wrong values) | 748 | 628 | 476 |
| Lexer: private names starting with `$` or `_` (`#$`, `#_`) do not lex | 680 | 680 | 680 |
| SharedArrayBuffer / Atomics missing | 590 | 0 | 4 |
| Rest element with a nested pattern (`...[a, b]`, `...{a}`) does not parse | 578 | 578 | 288 |
| Async test failed or $DONE never called | 515 | 306 | 12 |
| Other missing globals (ReferenceError: X is not defined) | 454 | 97 | 77 |
| Object.defineProperty / property attributes not enforced (no TypeError on a non-configurable / non-writable redefinition) | 434 | 434 | 270 |
| `for (<assignment pattern> of ...)` head does not parse | 407 | 407 | 2 |
| ArrayBuffer.prototype.transfer / detach missing ($262.detachArrayBuffer) | 332 | 318 | 0 |
| Explicit resource management (DisposableStack, using) missing | 326 | 0 | 0 |
| `import.defer` / `import.source` (import phases) do not parse | 271 | 271 | 0 |
| Numeric separators (`1_000`) not supported | 132 | 132 | 12 |
| Timeout | 124 | 102 | 10 |
| RegExp pattern modifiers (`(?i:...)`) not supported | 104 | 104 | 104 |
| Worker crash (process died: segfault, stack overflow, unhandled .NET exception) | 45 | 100 | 0 |
| Negative test rejected for an unsupported construct (not an early error) | 44 | 52 | 0 |
| Decorators do not parse | 25 | 25 | 25 |
| HL: generators and async functions rejected ("suspendable function on HL tier") | 0 | 6744 | 0 |
| HL: `delete` compiles to an invalid primop (obj_delete_by_name / by_key) | 0 | 1238 | 0 |
| **total** | 64264 | 70547 | 17642 |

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
- **temporalHelpers.js (2,827 files), testIntl.js (186 files):** parse error "Expected TComma but got TLBracket": object
  literal accessors with computed keys (`get [Symbol.species]() {}`) do not parse. 7,167 scenarios in all fail on it.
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

- baseline: `test262 b0f0d0972a66d8d35665c16edba725889faef15b tier baseline filter '' wall 3422s`
- hl: `test262 b0f0d0972a66d8d35665c16edba725889faef15b tier hl filter '' wall 7881s`

## Totals

| tier | files run | files pass | rate | files skipped | scenarios | pass | fail | timeout | crash | skip |
|---|---|---|---|---|---|---|---|---|---|---|
| baseline | 53369 | 20093 | 20093/53369 (37.6%) | 459 | 103414 | 38260 | 64095 | 124 | 45 | 890 |
| hl | 53369 | 16795 | 16795/53369 (31.5%) | 459 | 103414 | 31977 | 70341 | 102 | 104 | 890 |

Tier disagreements (scenarios that pass on one tier and not the other): 7405 (pass on baseline only: 6844, on HL only: 561).

## By directory

| directory | files | baseline | hl |
|---|---|---|---|
| annexB/built-ins | 241 | 32/225 (14.2%) | 34/225 (15.1%) |
| annexB/language | 845 | 260/819 (31.7%) | 312/819 (38.1%) |
| built-ins/AbstractModuleSource | 8 | - | - |
| built-ins/AggregateError | 25 | 0/24 (0.0%) | 1/24 (4.2%) |
| built-ins/Array | 3084 | 2041/3068 (66.5%) | 1940/3068 (63.2%) |
| built-ins/ArrayBuffer | 221 | 39/220 (17.7%) | 40/220 (18.2%) |
| built-ins/ArrayIteratorPrototype | 28 | 23/28 (82.1%) | 23/28 (82.1%) |
| built-ins/AsyncDisposableStack | 104 | 0/103 (0.0%) | 1/103 (1.0%) |
| built-ins/AsyncFromSyncIteratorPrototype | 38 | 0/38 (0.0%) | 0/38 (0.0%) |
| built-ins/AsyncFunction | 18 | 6/17 (35.3%) | 0/17 (0.0%) |
| built-ins/AsyncGeneratorFunction | 23 | 0/21 (0.0%) | 0/21 (0.0%) |
| built-ins/AsyncGeneratorPrototype | 48 | 0/48 (0.0%) | 0/48 (0.0%) |
| built-ins/AsyncIteratorPrototype | 13 | 0/13 (0.0%) | 0/13 (0.0%) |
| built-ins/Atomics | 389 | 0/270 (0.0%) | 17/270 (6.3%) |
| built-ins/BigInt | 77 | 45/76 (59.2%) | 27/76 (35.5%) |
| built-ins/Boolean | 51 | 35/50 (70.0%) | 35/50 (70.0%) |
| built-ins/DataView | 560 | 170/558 (30.5%) | 170/558 (30.5%) |
| built-ins/Date | 610 | 144/607 (23.7%) | 144/607 (23.7%) |
| built-ins/DisposableStack | 93 | 0/92 (0.0%) | 1/92 (1.1%) |
| built-ins/Error | 93 | 28/88 (31.8%) | 26/88 (29.5%) |
| built-ins/FinalizationRegistry | 47 | 0/46 (0.0%) | 0/46 (0.0%) |
| built-ins/Function | 509 | 348/496 (70.2%) | 283/496 (57.1%) |
| built-ins/GeneratorFunction | 23 | 5/21 (23.8%) | 1/21 (4.8%) |
| built-ins/GeneratorPrototype | 61 | 47/61 (77.0%) | 0/61 (0.0%) |
| built-ins/Infinity | 6 | 1/6 (16.7%) | 1/6 (16.7%) |
| built-ins/Iterator | 684 | 15/683 (2.2%) | 41/683 (6.0%) |
| built-ins/JSON | 166 | 98/164 (59.8%) | 97/164 (59.1%) |
| built-ins/Map | 204 | 82/203 (40.4%) | 80/203 (39.4%) |
| built-ins/MapIteratorPrototype | 11 | 8/11 (72.7%) | 8/11 (72.7%) |
| built-ins/Math | 327 | 147/327 (45.0%) | 147/327 (45.0%) |
| built-ins/NaN | 6 | 1/6 (16.7%) | 1/6 (16.7%) |
| built-ins/NativeErrors | 94 | 38/88 (43.2%) | 38/88 (43.2%) |
| built-ins/Number | 340 | 220/339 (64.9%) | 219/339 (64.6%) |
| built-ins/Object | 3411 | 1506/3410 (44.2%) | 1389/3410 (40.7%) |
| built-ins/Promise | 732 | 267/731 (36.5%) | 259/731 (35.4%) |
| built-ins/Proxy | 311 | 108/274 (39.4%) | 101/274 (36.9%) |
| built-ins/Reflect | 153 | 56/153 (36.6%) | 54/153 (35.3%) |
| built-ins/RegExp | 1879 | 449/1867 (24.0%) | 454/1867 (24.3%) |
| built-ins/RegExpStringIteratorPrototype | 17 | 6/17 (35.3%) | 6/17 (35.3%) |
| built-ins/Set | 383 | 111/382 (29.1%) | 96/382 (25.1%) |
| built-ins/SetIteratorPrototype | 11 | 8/11 (72.7%) | 8/11 (72.7%) |
| built-ins/ShadowRealm | 64 | 0/61 (0.0%) | 0/61 (0.0%) |
| built-ins/SharedArrayBuffer | 104 | 0/103 (0.0%) | 9/103 (8.7%) |
| built-ins/String | 1223 | 791/1220 (64.8%) | 786/1220 (64.4%) |
| built-ins/StringIteratorPrototype | 7 | 4/7 (57.1%) | 4/7 (57.1%) |
| built-ins/SuppressedError | 22 | 0/21 (0.0%) | 1/21 (4.8%) |
| built-ins/Symbol | 98 | 26/79 (32.9%) | 26/79 (32.9%) |
| built-ins/Temporal | 4626 | 0/4626 (0.0%) | 36/4626 (0.8%) |
| built-ins/ThrowTypeError | 14 | 0/13 (0.0%) | 0/13 (0.0%) |
| built-ins/TypedArray | 1453 | 104/1453 (7.2%) | 104/1453 (7.2%) |
| built-ins/TypedArrayConstructors | 744 | 120/720 (16.7%) | 146/720 (20.3%) |
| built-ins/Uint8Array | 70 | 6/70 (8.6%) | 6/70 (8.6%) |
| built-ins/WeakMap | 141 | 48/140 (34.3%) | 48/140 (34.3%) |
| built-ins/WeakRef | 29 | 0/28 (0.0%) | 0/28 (0.0%) |
| built-ins/WeakSet | 85 | 28/84 (33.3%) | 28/84 (33.3%) |
| built-ins/decodeURI | 55 | 14/55 (25.5%) | 14/55 (25.5%) |
| built-ins/decodeURIComponent | 56 | 14/56 (25.0%) | 14/56 (25.0%) |
| built-ins/encodeURI | 31 | 16/31 (51.6%) | 16/31 (51.6%) |
| built-ins/encodeURIComponent | 31 | 16/31 (51.6%) | 16/31 (51.6%) |
| built-ins/eval | 10 | 4/10 (40.0%) | 4/10 (40.0%) |
| built-ins/global | 29 | 18/29 (62.1%) | 18/29 (62.1%) |
| built-ins/isFinite | 15 | 11/15 (73.3%) | 11/15 (73.3%) |
| built-ins/isNaN | 15 | 11/15 (73.3%) | 11/15 (73.3%) |
| built-ins/parseFloat | 54 | 48/54 (88.9%) | 48/54 (88.9%) |
| built-ins/parseInt | 55 | 46/55 (83.6%) | 46/55 (83.6%) |
| built-ins/undefined | 8 | 2/8 (25.0%) | 2/8 (25.0%) |
| harness | 117 | 79/115 (68.7%) | 56/115 (48.7%) |
| intl402 | 22 | 0/22 (0.0%) | 0/22 (0.0%) |
| intl402/Array | 2 | 1/2 (50.0%) | 1/2 (50.0%) |
| intl402/BigInt | 11 | 0/11 (0.0%) | 0/11 (0.0%) |
| intl402/Collator | 65 | 1/64 (1.6%) | 1/64 (1.6%) |
| intl402/Date | 12 | 1/12 (8.3%) | 1/12 (8.3%) |
| intl402/DateTimeFormat | 246 | 22/245 (9.0%) | 22/245 (9.0%) |
| intl402/DisplayNames | 57 | 4/56 (7.1%) | 4/56 (7.1%) |
| intl402/DurationFormat | 110 | 0/110 (0.0%) | 0/110 (0.0%) |
| intl402/FallbackSymbol | 2 | 0/1 (0.0%) | 0/1 (0.0%) |
| intl402/Intl | 66 | 1/66 (1.5%) | 1/66 (1.5%) |
| intl402/ListFormat | 81 | 1/80 (1.2%) | 1/80 (1.2%) |
| intl402/Locale | 191 | 2/190 (1.1%) | 2/190 (1.1%) |
| intl402/Number | 7 | 2/7 (28.6%) | 2/7 (28.6%) |
| intl402/NumberFormat | 251 | 23/250 (9.2%) | 23/250 (9.2%) |
| intl402/PluralRules | 53 | 1/52 (1.9%) | 1/52 (1.9%) |
| intl402/RelativeTimeFormat | 80 | 0/79 (0.0%) | 0/79 (0.0%) |
| intl402/Segmenter | 79 | 2/77 (2.6%) | 2/77 (2.6%) |
| intl402/String | 19 | 2/19 (10.5%) | 2/19 (10.5%) |
| intl402/Temporal | 2054 | 0/2054 (0.0%) | 4/2054 (0.2%) |
| intl402/TypedArray | 1 | 1/1 (100.0%) | 1/1 (100.0%) |
| language/arguments-object | 263 | 121/263 (46.0%) | 83/263 (31.6%) |
| language/asi | 102 | 89/102 (87.3%) | 88/102 (86.3%) |
| language/block-scope | 145 | 140/145 (96.6%) | 139/145 (95.9%) |
| language/comments | 52 | 34/52 (65.4%) | 36/52 (69.2%) |
| language/computed-property-names | 48 | 24/48 (50.0%) | 20/48 (41.7%) |
| language/destructuring | 19 | 13/19 (68.4%) | 13/19 (68.4%) |
| language/directive-prologue | 62 | 35/62 (56.5%) | 28/62 (45.2%) |
| language/eval-code | 347 | 146/346 (42.2%) | 73/346 (21.1%) |
| language/export | 3 | 2/3 (66.7%) | 2/3 (66.7%) |
| language/expressions | 11156 | 5990/11140 (53.8%) | 4367/11140 (39.2%) |
| language/function-code | 217 | 208/217 (95.9%) | 105/217 (48.4%) |
| language/future-reserved-words | 55 | 35/55 (63.6%) | 35/55 (63.6%) |
| language/global-code | 42 | 10/42 (23.8%) | 10/42 (23.8%) |
| language/identifier-resolution | 14 | 13/14 (92.9%) | 12/14 (85.7%) |
| language/identifiers | 268 | 160/268 (59.7%) | 160/268 (59.7%) |
| language/import | 129 | 13/129 (10.1%) | 13/129 (10.1%) |
| language/keywords | 25 | 24/25 (96.0%) | 24/25 (96.0%) |
| language/line-terminators | 41 | 12/41 (29.3%) | 12/41 (29.3%) |
| language/literals | 536 | 153/536 (28.5%) | 145/536 (27.1%) |
| language/module-code | 599 | 314/596 (52.7%) | 313/596 (52.5%) |
| language/punctuators | 11 | 1/11 (9.1%) | 1/11 (9.1%) |
| language/reserved-words | 27 | 26/27 (96.3%) | 26/27 (96.3%) |
| language/rest-parameters | 11 | 10/11 (90.9%) | 9/11 (81.8%) |
| language/source-text | 1 | 1/1 (100.0%) | 1/1 (100.0%) |
| language/statementList | 80 | 74/80 (92.5%) | 74/80 (92.5%) |
| language/statements | 9399 | 3990/9399 (42.5%) | 2848/9399 (30.3%) |
| language/types | 113 | 97/111 (87.4%) | 95/111 (85.6%) |
| language/white-space | 67 | 38/67 (56.7%) | 38/67 (56.7%) |
| staging | 4 | 0/4 (0.0%) | 0/4 (0.0%) |
| staging/Temporal | 2 | 0/2 (0.0%) | 0/2 (0.0%) |
| staging/Uint8Array | 1 | 0/1 (0.0%) | 0/1 (0.0%) |
| staging/built-ins | 8 | 2/8 (25.0%) | 2/8 (25.0%) |
| staging/decorators | 7 | 5/7 (71.4%) | 5/7 (71.4%) |
| staging/explicit-resource-management | 53 | 6/52 (11.5%) | 3/52 (5.8%) |
| staging/set-methods | 3 | 0/3 (0.0%) | 0/3 (0.0%) |
| staging/sm | 1406 | 492/1322 (37.2%) | 442/1322 (33.4%) |
| staging/source-phase-imports | 2 | 0/1 (0.0%) | 0/1 (0.0%) |
| staging/top-level-await | 1 | 1/1 (100.0%) | 1/1 (100.0%) |

## Top 30 failing directories (by baseline failures; three levels, four under a prototype)

| directory | baseline failing | hl failing | files |
|---|---|---|---|
| language/statements/class | 2837 | 3357 | 4419 |
| language/expressions/class | 2699 | 3199 | 4109 |
| language/statements/for-await-of | 1142 | 1142 | 1234 |
| built-ins/Temporal/ZonedDateTime | 906 | 900 | 906 |
| built-ins/Object/defineProperty | 782 | 821 | 1131 |
| built-ins/Temporal/PlainDateTime | 778 | 774 | 778 |
| built-ins/Temporal/PlainDate | 656 | 652 | 656 |
| built-ins/RegExp/property-escapes | 612 | 612 | 613 |
| intl402/Temporal/ZonedDateTime | 594 | 594 | 594 |
| built-ins/Temporal/Duration | 545 | 541 | 545 |
| language/expressions/async-generator | 536 | 536 | 623 |
| built-ins/Temporal/PlainYearMonth | 511 | 506 | 511 |
| language/expressions/dynamic-import | 501 | 558 | 1005 |
| language/expressions/object | 497 | 736 | 1170 |
| intl402/Temporal/PlainDate | 496 | 495 | 496 |
| built-ins/Temporal/PlainTime | 493 | 489 | 493 |
| intl402/Temporal/PlainDateTime | 486 | 486 | 486 |
| built-ins/Object/defineProperties | 469 | 485 | 632 |
| built-ins/Temporal/Instant | 467 | 463 | 467 |
| language/statements/for-of | 355 | 475 | 751 |
| intl402/Temporal/PlainYearMonth | 328 | 327 | 328 |
| annexB/language/eval-code | 313 | 291 | 469 |
| language/statements/async-generator | 268 | 268 | 301 |
| built-ins/RegExp | 227 | 227 | 488 |
| language/literals/regexp | 223 | 223 | 240 |
| built-ins/TypedArrayConstructors/internals | 214 | 212 | 246 |
| built-ins/Temporal/PlainMonthDay | 199 | 195 | 199 |
| language/module-code | 195 | 196 | 284 |
| language/eval-code/direct | 181 | 246 | 286 |
| built-ins/Object/create | 174 | 187 | 320 |

## By feature tag

| feature | files | baseline | hl |
|---|---|---|---|
| AggregateError | 31 | 0/30 (0.0%) | 1/30 (3.3%) |
| Array.fromAsync | 95 | 0/95 (0.0%) | 0/95 (0.0%) |
| Array.prototype.at | 12 | 8/12 (66.7%) | 8/12 (66.7%) |
| Array.prototype.flat | 15 | 9/15 (60.0%) | 9/15 (60.0%) |
| Array.prototype.flatMap | 21 | 9/21 (42.9%) | 9/21 (42.9%) |
| Array.prototype.includes | 69 | 20/69 (29.0%) | 20/69 (29.0%) |
| Array.prototype.values | 4 | 0/4 (0.0%) | 0/4 (0.0%) |
| ArrayBuffer | 278 | 15/278 (5.4%) | 28/278 (10.1%) |
| Atomics | 386 | 0/266 (0.0%) | 18/266 (6.8%) |
| Atomics.pause | 5 | 0/5 (0.0%) | 0/5 (0.0%) |
| Atomics.waitAsync | 101 | 0/48 (0.0%) | 0/48 (0.0%) |
| BigInt | 1506 | 208/1448 (14.4%) | 140/1448 (9.7%) |
| DataView | 193 | 21/193 (10.9%) | 21/193 (10.9%) |
| DataView.prototype.getFloat32 | 7 | 2/7 (28.6%) | 2/7 (28.6%) |
| DataView.prototype.getFloat64 | 5 | 2/5 (40.0%) | 2/5 (40.0%) |
| DataView.prototype.getInt16 | 7 | 5/7 (71.4%) | 5/7 (71.4%) |
| DataView.prototype.getInt32 | 7 | 5/7 (71.4%) | 5/7 (71.4%) |
| DataView.prototype.getInt8 | 5 | 4/5 (80.0%) | 4/5 (80.0%) |
| DataView.prototype.getUint16 | 7 | 5/7 (71.4%) | 5/7 (71.4%) |
| DataView.prototype.getUint32 | 7 | 5/7 (71.4%) | 5/7 (71.4%) |
| DataView.prototype.setUint8 | 56 | 22/56 (39.3%) | 22/56 (39.3%) |
| Error.isError | 13 | 0/11 (0.0%) | 0/11 (0.0%) |
| FinalizationRegistry | 49 | 0/48 (0.0%) | 0/48 (0.0%) |
| Float16Array | 51 | 7/50 (14.0%) | 7/50 (14.0%) |
| Float32Array | 7 | 2/6 (33.3%) | 4/6 (66.7%) |
| Float64Array | 7 | 2/6 (33.3%) | 4/6 (66.7%) |
| Int16Array | 2 | 2/2 (100.0%) | 2/2 (100.0%) |
| Int32Array | 4 | 3/4 (75.0%) | 3/4 (75.0%) |
| Int8Array | 38 | 27/38 (71.1%) | 29/38 (76.3%) |
| Intl-enumeration | 35 | 0/35 (0.0%) | 0/35 (0.0%) |
| Intl.DateTimeFormat-datetimestyle | 16 | 0/16 (0.0%) | 0/16 (0.0%) |
| Intl.DateTimeFormat-dayPeriod | 12 | 0/12 (0.0%) | 0/12 (0.0%) |
| Intl.DateTimeFormat-extend-timezonename | 2 | 0/2 (0.0%) | 0/2 (0.0%) |
| Intl.DateTimeFormat-formatRange | 37 | 6/37 (16.2%) | 6/37 (16.2%) |
| Intl.DateTimeFormat-fractionalSecondDigits | 10 | 0/10 (0.0%) | 0/10 (0.0%) |
| Intl.DisplayNames | 47 | 4/46 (8.7%) | 4/46 (8.7%) |
| Intl.DisplayNames-v2 | 12 | 0/12 (0.0%) | 0/12 (0.0%) |
| Intl.DurationFormat | 111 | 0/111 (0.0%) | 0/111 (0.0%) |
| Intl.Era-monthcode | 1566 | 1/1566 (0.1%) | 2/1566 (0.1%) |
| Intl.ListFormat | 81 | 1/80 (1.2%) | 1/80 (1.2%) |
| Intl.Locale | 206 | 2/205 (1.0%) | 2/205 (1.0%) |
| Intl.Locale-info | 78 | 2/78 (2.6%) | 2/78 (2.6%) |
| Intl.NumberFormat-unified | 68 | 2/68 (2.9%) | 2/68 (2.9%) |
| Intl.NumberFormat-v3 | 99 | 5/99 (5.1%) | 5/99 (5.1%) |
| Intl.RelativeTimeFormat | 79 | 0/78 (0.0%) | 0/78 (0.0%) |
| Intl.Segmenter | 79 | 2/77 (2.6%) | 2/77 (2.6%) |
| IsHTMLDDA | 42 | - | - |
| Iterator.prototype.join | 18 | 1/18 (5.6%) | 2/18 (11.1%) |
| Map | 40 | 20/40 (50.0%) | 19/40 (47.5%) |
| Math.sumPrecise | 10 | 0/10 (0.0%) | 0/10 (0.0%) |
| Object.fromEntries | 25 | 13/25 (52.0%) | 13/25 (52.0%) |
| Object.hasOwn | 62 | 51/62 (82.3%) | 51/62 (82.3%) |
| Object.is | 2 | 1/2 (50.0%) | 1/2 (50.0%) |
| Promise | 4 | 2/4 (50.0%) | 2/4 (50.0%) |
| Promise.allSettled | 102 | 32/102 (31.4%) | 30/102 (29.4%) |
| Promise.any | 92 | 33/92 (35.9%) | 33/92 (35.9%) |
| Promise.prototype.finally | 29 | 4/29 (13.8%) | 4/29 (13.8%) |
| Proxy | 479 | 142/441 (32.2%) | 135/441 (30.6%) |
| Reflect | 478 | 78/396 (19.7%) | 79/396 (19.9%) |
| Reflect.construct | 704 | 45/702 (6.4%) | 44/702 (6.3%) |
| Reflect.set | 46 | 13/45 (28.9%) | 13/45 (28.9%) |
| Reflect.setPrototypeOf | 23 | 3/23 (13.0%) | 3/23 (13.0%) |
| RegExp.escape | 21 | 16/20 (80.0%) | 16/20 (80.0%) |
| Set | 38 | 12/38 (31.6%) | 12/38 (31.6%) |
| ShadowRealm | 64 | 0/61 (0.0%) | 0/61 (0.0%) |
| SharedArrayBuffer | 467 | 0/346 (0.0%) | 10/346 (2.9%) |
| String.fromCodePoint | 22 | 12/22 (54.5%) | 16/22 (72.7%) |
| String.prototype.at | 11 | 6/11 (54.5%) | 6/11 (54.5%) |
| String.prototype.endsWith | 27 | 20/27 (74.1%) | 20/27 (74.1%) |
| String.prototype.includes | 26 | 19/26 (73.1%) | 19/26 (73.1%) |
| String.prototype.isWellFormed | 8 | 0/8 (0.0%) | 0/8 (0.0%) |
| String.prototype.matchAll | 16 | 11/15 (73.3%) | 10/15 (66.7%) |
| String.prototype.replaceAll | 41 | 19/40 (47.5%) | 17/40 (42.5%) |
| String.prototype.toWellFormed | 8 | 0/8 (0.0%) | 0/8 (0.0%) |
| String.prototype.trimEnd | 24 | 14/24 (58.3%) | 14/24 (58.3%) |
| String.prototype.trimStart | 23 | 13/23 (56.5%) | 13/23 (56.5%) |
| Symbol | 1494 | 327/1445 (22.6%) | 323/1445 (22.4%) |
| Symbol.asyncIterator | 538 | 0/537 (0.0%) | 0/537 (0.0%) |
| Symbol.hasInstance | 17 | 10/16 (62.5%) | 10/16 (62.5%) |
| Symbol.isConcatSpreadable | 34 | 16/33 (48.5%) | 15/33 (45.5%) |
| Symbol.iterator | 1867 | 660/1864 (35.4%) | 438/1864 (23.5%) |
| Symbol.match | 88 | 14/86 (16.3%) | 14/86 (16.3%) |
| Symbol.matchAll | 63 | 25/61 (41.0%) | 24/61 (39.3%) |
| Symbol.prototype.description | 8 | 6/8 (75.0%) | 6/8 (75.0%) |
| Symbol.replace | 98 | 13/95 (13.7%) | 13/95 (13.7%) |
| Symbol.search | 37 | 7/35 (20.0%) | 7/35 (20.0%) |
| Symbol.species | 284 | 52/272 (19.1%) | 52/272 (19.1%) |
| Symbol.split | 58 | 1/54 (1.9%) | 1/54 (1.9%) |
| Symbol.toPrimitive | 233 | 96/217 (44.2%) | 66/217 (30.4%) |
| Symbol.toStringTag | 131 | 12/130 (9.2%) | 8/130 (6.2%) |
| Symbol.unscopables | 45 | 5/44 (11.4%) | 5/44 (11.4%) |
| Temporal | 6762 | 0/6762 (0.0%) | 41/6762 (0.6%) |
| TypedArray | 2537 | 287/2396 (12.0%) | 325/2396 (13.6%) |
| TypedArray.prototype.at | 13 | 0/13 (0.0%) | 0/13 (0.0%) |
| Uint16Array | 6 | 2/6 (33.3%) | 4/6 (66.7%) |
| Uint32Array | 2 | 2/2 (100.0%) | 2/2 (100.0%) |
| Uint8Array | 13 | 6/13 (46.2%) | 8/13 (61.5%) |
| Uint8ClampedArray | 6 | 2/6 (33.3%) | 4/6 (66.7%) |
| WeakMap | 79 | 34/79 (43.0%) | 33/79 (41.8%) |
| WeakRef | 37 | 0/36 (0.0%) | 0/36 (0.0%) |
| WeakSet | 34 | 17/34 (50.0%) | 16/34 (47.1%) |
| __getter__ | 27 | 0/27 (0.0%) | 0/27 (0.0%) |
| __proto__ | 20 | 3/20 (15.0%) | 3/20 (15.0%) |
| __setter__ | 27 | 0/27 (0.0%) | 0/27 (0.0%) |
| align-detached-buffer-semantics-with-web-reality | 158 | 8/146 (5.5%) | 9/146 (6.2%) |
| arbitrary-module-namespace-names | 16 | 7/16 (43.8%) | 7/16 (43.8%) |
| array-find-from-last | 109 | 32/109 (29.4%) | 30/109 (27.5%) |
| array-grouping | 28 | 22/28 (78.6%) | 20/28 (71.4%) |
| arraybuffer-transfer | 59 | 0/59 (0.0%) | 0/59 (0.0%) |
| arrow-function | 950 | 160/899 (17.8%) | 113/899 (12.6%) |
| async-functions | 705 | 342/656 (52.1%) | 140/656 (21.3%) |
| async-iteration | 4971 | 330/4967 (6.6%) | 328/4967 (6.6%) |
| await-dictionary | 89 | 2/89 (2.2%) | 2/89 (2.2%) |
| caller | 23 | 21/23 (91.3%) | 21/23 (91.3%) |
| canonical-tz | 19 | 0/19 (0.0%) | 0/19 (0.0%) |
| change-array-by-copy | 137 | 8/137 (5.8%) | 8/137 (5.8%) |
| class | 4916 | 1397/4901 (28.5%) | 1230/4901 (25.1%) |
| class-fields-private | 1144 | 446/1144 (39.0%) | 439/1144 (38.4%) |
| class-fields-private-in | 19 | 14/19 (73.7%) | 11/19 (57.9%) |
| class-fields-public | 2159 | 358/2159 (16.6%) | 346/2159 (16.0%) |
| class-methods-private | 1709 | 486/1703 (28.5%) | 408/1703 (24.0%) |
| class-static-block | 66 | 28/66 (42.4%) | 28/66 (42.4%) |
| class-static-fields-private | 345 | 31/344 (9.0%) | 31/344 (9.0%) |
| class-static-fields-public | 295 | 110/295 (37.3%) | 99/295 (33.6%) |
| class-static-methods-private | 1513 | 302/1510 (20.0%) | 222/1510 (14.7%) |
| coalesce-expression | 26 | 19/25 (76.0%) | 21/25 (84.0%) |
| computed-property-names | 488 | 136/486 (28.0%) | 109/486 (22.4%) |
| const | 15 | 7/15 (46.7%) | 1/15 (6.7%) |
| cross-realm | 203 | - | - |
| decorators | 31 | 7/31 (22.6%) | 8/31 (25.8%) |
| default-parameters | 2269 | 1475/2268 (65.0%) | 652/2268 (28.7%) |
| destructuring-assignment | 141 | 125/141 (88.7%) | 125/141 (88.7%) |
| destructuring-binding | 6637 | 3610/6632 (54.4%) | 1900/6632 (28.6%) |
| dynamic-import | 1011 | 506/1011 (50.0%) | 449/1011 (44.4%) |
| error-cause | 5 | 0/5 (0.0%) | 0/5 (0.0%) |
| error-stack-accessor | 35 | 0/33 (0.0%) | 0/33 (0.0%) |
| explicit-resource-management | 483 | 42/475 (8.8%) | 32/475 (6.7%) |
| exponentiation | 105 | 52/105 (49.5%) | 47/105 (44.8%) |
| export-star-as-namespace-from-module | 19 | 4/19 (21.1%) | 4/19 (21.1%) |
| for-in-order | 9 | 4/9 (44.4%) | 4/9 (44.4%) |
| for-of | 5 | 1/5 (20.0%) | 1/5 (20.0%) |
| generators | 4129 | 1851/4123 (44.9%) | 223/4123 (5.4%) |
| globalThis | 148 | 58/148 (39.2%) | 10/148 (6.8%) |
| hashbang | 29 | 14/29 (48.3%) | 16/29 (55.2%) |
| host-gc-required | 15 | 8/14 (57.1%) | 4/14 (28.6%) |
| immutable-arraybuffer | 72 | 0/72 (0.0%) | 0/72 (0.0%) |
| import-attributes | 101 | 16/101 (15.8%) | 15/101 (14.9%) |
| import-bytes | 5 | 0/5 (0.0%) | 0/5 (0.0%) |
| import-defer | 252 | 94/252 (37.3%) | 94/252 (37.3%) |
| import-text | 6 | 0/6 (0.0%) | 0/6 (0.0%) |
| import.meta | 23 | 19/23 (82.6%) | 17/23 (73.9%) |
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
| let | 77 | 35/77 (45.5%) | 21/77 (27.3%) |
| logical-assignment-operators | 111 | 54/108 (50.0%) | 45/108 (41.7%) |
| new.target | 63 | 15/63 (23.8%) | 15/63 (23.8%) |
| nonextensible-applies-to-private | 4 | 0/4 (0.0%) | 0/4 (0.0%) |
| numeric-separator-literal | 159 | 50/159 (31.4%) | 50/159 (31.4%) |
| object-rest | 358 | 13/358 (3.6%) | 11/358 (3.1%) |
| object-spread | 135 | 56/135 (41.5%) | 44/135 (32.6%) |
| optional-catch-binding | 5 | 5/5 (100.0%) | 4/5 (80.0%) |
| optional-chaining | 56 | 46/56 (82.1%) | 40/56 (71.4%) |
| promise-try | 15 | 5/15 (33.3%) | 5/15 (33.3%) |
| promise-with-resolvers | 10 | 2/10 (20.0%) | 2/10 (20.0%) |
| proxy-missing-checks | 3 | 0/3 (0.0%) | 0/3 (0.0%) |
| regexp-dotall | 17 | 1/16 (6.2%) | 1/16 (6.2%) |
| regexp-duplicate-named-groups | 19 | 0/19 (0.0%) | 0/19 (0.0%) |
| regexp-lookbehind | 19 | 2/19 (10.5%) | 2/19 (10.5%) |
| regexp-match-indices | 31 | 1/30 (3.3%) | 1/30 (3.3%) |
| regexp-modifiers | 230 | 18/230 (7.8%) | 18/230 (7.8%) |
| regexp-named-groups | 100 | 2/100 (2.0%) | 2/100 (2.0%) |
| regexp-unicode-property-escapes | 681 | 23/681 (3.4%) | 23/681 (3.4%) |
| regexp-v-flag | 187 | 46/186 (24.7%) | 46/186 (24.7%) |
| resizable-arraybuffer | 471 | 3/471 (0.6%) | 6/471 (1.3%) |
| rest-parameters | 96 | 84/96 (87.5%) | 84/96 (87.5%) |
| set-methods | 193 | 35/193 (18.1%) | 21/193 (10.9%) |
| source-phase-imports | 253 | 149/241 (61.8%) | 149/241 (61.8%) |
| source-phase-imports-module-source | 109 | 63/105 (60.0%) | 63/105 (60.0%) |
| stable-array-sort | 4 | 4/4 (100.0%) | 4/4 (100.0%) |
| stable-typedarray-sort | 1 | 0/1 (0.0%) | 0/1 (0.0%) |
| string-trimming | 54 | 30/54 (55.6%) | 30/54 (55.6%) |
| super | 19 | 1/19 (5.3%) | 1/19 (5.3%) |
| symbols-as-weakmap-keys | 29 | 8/29 (27.6%) | 8/29 (27.6%) |
| tail-call-optimization | 35 | 0/34 (0.0%) | 33/34 (97.1%) |
| template | 1 | 0/1 (0.0%) | 0/1 (0.0%) |
| top-level-await | 277 | 217/277 (78.3%) | 217/277 (78.3%) |
| u180e | 25 | 19/25 (76.0%) | 19/25 (76.0%) |
| uint8array-base64 | 71 | 6/71 (8.5%) | 6/71 (8.5%) |
| upsert | 72 | 23/72 (31.9%) | 23/72 (31.9%) |
| well-formed-json-stringify | 1 | 1/1 (100.0%) | 1/1 (100.0%) |

## Skipped

| reason | scenarios (baseline) |
|---|---|
| host: no $262.createRealm | 555 |
| host: no $262.agent (no worker agents) | 224 |
| host: no $262.IsHTMLDDA | 84 |
| host: the main thread cannot block (browser host is CanBlockIsFalse) | 14 |
| host: no $262.AbstractModuleSource | 13 |
