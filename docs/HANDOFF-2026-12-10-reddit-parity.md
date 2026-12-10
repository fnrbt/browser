# Handoff: reddit parity with Chrome, 2026-12-10 (devbir1)

Standing goal from the user: reddit parity with Chrome (rendering, JS, performance). Commit verified
work on master as you go. Master: **7d359a27** (merge of jit-perf) plus this file. Working tree clean.

## Rules (CLAUDE.md first)
- Every build / test / gate / sweep through `tools/heavy.sh -t <s> -m <GiB>`, in the background. Never `pkill -f`, never `rm -rf`.
- **No source edits while the FCS sweep runs**: it compiles the live tree (about 1.5 h).
- The compiler never matches on names. Visual fixes need a screenshot. Commit with `git add -A` and `git commit -F file`;
  messages end with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.
- A gate must not lower a baseline.

## Commands
- Build: `cd ~/Dev/browser; export PATH=$HOME/.dotnet:$PATH; tools/heavy.sh -t 2400 -m 14 dotnet build app/App.fsproj > ~/Dev/reddit-parity/buildNN.log`.
  Success means the log contains `engine-snapshot] ready`. Then
  `rsync -a --delete --exclude '*.staging' app/bin/Debug/net10.0/` into `~/Dev/reddit-parity/gate59/` and `~/Dev/reddit-parity/app/`.
- Gate: `tools/heavy.sh -t 3000 -m 14 bash -c "cd ~/Dev/browser && ~/.dotnet/dotnet ~/Dev/reddit-parity/gate59/App.dll --test"`.
  Read it with `grep -a 'Results:'`. "Gate: FAIL" is expected because of the known failures.
- Conformance: the same binary with `--suspend-conformance-test`. For the HL tier, put `SUSPEND_TIER=hl` **inside** the `bash -c`.
- FCS sweep: `tools/heavy.sh -t 7200 -m 14 experiments/fcs-renderer/sweep.sh`. Expect `rows=241 green=240 typed-FAIL=1 WRONG=0`; `regex-replace` always fails.
- Reddit in our browser: `cd ~/Dev/reddit-parity && BROWSER_DOCUMENT_TIMEOUT_S=300 BROWSER_PAGE_CONSOLE=1 ~/.dotnet/dotnet app/App.dll --browse https://www.reddit.com/ --wait 15000 --out rendersNN`
  (through heavy.sh). It writes `rendersNN/browse-initial.png`.
  - `BROWSER_DUMP_SCRIPT=probe/x.js ... --dump-dom rendersNN/out.txt` writes a script's completion value.
  - `BROWSER_TRACE_NETWORK=1` logs statuses; `=2` adds request headers, bodies and failure bodies.
- Chrome (headless, 1920x1080), in `~/Dev/reddit-parity`:
  - `node chrome-shot.mjs URL out.png` takes a screenshot.
  - `node chrome-eval.mjs URL script.js` evaluates a script.
  - `chrome-probe.mjs` logs the console, `chrome-net.mjs` the network.
- Local probe pages: `~/Dev/reddit-parity/probe/`, served at http://127.0.0.1:8799.

## Baselines at 7d359a27
- `--test`: sim 357/363, with 6 known failures:
  - grid minmax
  - nested flex linear
  - Cascade inherits table aux
  - HtmlParser NULL
  - url() escapes
  - subgrid gap
- `--test`, other suites: chrome 83/83, dom-fixture 10/12, storage 53/53, jsruntime 481/481.
- Conformance, baseline tier: total=1093 pass=1076 xfail=17 fail=0.
- Conformance, HL tier: pass=725 xfail=365 fail=0 skipped=3.
- lang-name gate: ok.
- The FCS sweep on the merge (`~/Dev/reddit-parity/sweep96.log`) was still running when this was written. **Check it reports WRONG=0.**

## Done today (on master)
- 5b389cb3: CSSOM View geometry. It covers client*/scroll*/offset*, scrollTo/By/IntoView and rect toJSON; reddit's gallery carousel works.
  The same commit moves shadows, clip and transition onto the CSS component tree, and adds ::slotted and grid's automatic minimum.
- b76e9781: MessageChannel / MessagePort as event targets in the F# DOM, which fixed recaptcha's "addEventListener unavailable".
- 36dd3d73: `document.cookie` goes through the host's cookie jar (CookieQuery=205), and `--browse` now keeps a cookie jar.
  This removed reddit's GraphQL and client-errors 400s, which came from a missing csrf_token.
- 39704888: RegExp.
  - replace and split now use the match's own index. Before, `STATIC_BASE_URL.replace(/\/$/, '')` removed the wrong slash.
  - split follows @@split.
  - Named groups work: `groups`, `$<name>`, a groups argument to the callback, and `\k<name>`.
  - `reflect_get` is classified for the HL tier. That was my regression from 5cd4aaf8.
- 7d359a27: merge of the other agent's `jit-perf` branch. The one conflict, BuiltinMetadata, is resolved to the pack's classification.

## Reddit vs Chrome now (screenshots: `~/Dev/reddit-parity/chrome-now.png`, `renders123/browse-initial.png`)
The layout matches. What a user sees, worst first:

1. **Reddit does not load with default settings.** Reddit currently serves its JS challenge page every time
   (`?solution=…&js_challenge=1&jsc_token=…`). We solve it and navigate, but one document call on the real page
   runs past the worker's 30 s operation deadline. The supervisor then kills the VM worker:
   - Where: app/src/EngineProcessSupervisor.fs, the deadline callback around line 384, with `Worker.StartAsync(..., 30 s)`
     in EngineDocumentSession.fs:188.
   - Result: `OperationCanceledException`, and the process aborts (exit 134).
   - With `BROWSER_DOCUMENT_TIMEOUT_S=300` it renders, but the whole run took 236 s, partly because the sweep was using the CPU.
   - **Next step:** find which call is slow (frame vs script turn, and which script). Measure without the sweep running.
     Compare with the run before the merge (renders119, no challenge, fine) to rule jit-perf in or out.
   - Separately, a timed-out call should not crash `--browse`.
2. **Wrong font everywhere.** Reddit's stack is `-apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "Helvetica Neue", Arial, …, sans-serif`.
   - Ours: engine/Fonts.fs `resolveFontUncached` takes fontconfig's answer for the first family. For "Segoe UI" that is
     the weak fallback DejaVu Sans. `effectiveFamilies` skips families that aren't installed only ahead of a web font.
   - Chrome (measured with chrome-eval and text widths):
     - A family's answer is used only if the font is that family or a Skia metric-compatible equivalent:
       Arial/Arimo/Liberation Sans, Times New Roman/Tinos/Liberation Serif, Courier New/Cousine/Liberation Mono,
       Cambria/Caladea, Calibri/Carlito.
     - Otherwise Chrome tries Blink's alternate name (Arial↔Helvetica, Times↔Times New Roman, Courier↔Courier New),
       then the next family.
     - Generics: `sans-serif` → Arial → Liberation Sans (not DejaVu); `system-ui` → DejaVu Sans.
     - When nothing matches, Chrome uses the standard font, serif (Liberation Serif). "Segoe UI" alone renders as serif.
   - `fc-match` debug output shows the binding: `FC_DEBUG=4 fc-match -- X`, last `family:` line.
     Arial gives "Liberation Sans"(s); "Segoe UI" gives "DejaVu Sans"(w); Helvetica gives "Liberation Sans"(w),
     which Chrome accepts through the Arial alternate name.
     The answer's family list (`SystemMatch.Families`, filled by engine/host/FontCache.fs `fcMatchOutput`) is enough for
     the equivalence-table rule.
   - Also: `fcMatchOutput` passes `-apple-system` as a bare argument, so fc-match reads it as options and prints usage.
     Put `--` before the spec.
   - This is engine/: run the sweep, and expect text-width changes. Check the sim tests, which may use an offline font store.
3. "Continue with Google" button missing from the login card (Google Identity Services; leaves an empty gap).
4. Feed sort buttons lack their labels: Chrome has "Best ▾" and "Everywhere ▾"; we show bare chevrons.
5. Compact counts: we show "1.7k", Chrome "1.6K". This is probably Intl.NumberFormat compact notation casing.
6. The left login card is flush at x=0, 283 px wide. Chrome insets it 16 px with rounded corners, 299 px wide.
7. The right sidebar footer follows the community list. Chrome pins it to the bottom of the viewport (sticky).

## JS leftovers (also in docs/STATUS.md item 000)
- **Shared pre-built TypeError.** jit-perf has landed, so this is unblocked.
  - The problem: a property read of null or undefined throws the same object every time (context slots
    TypeErrorNullValue/UndefinedValue). There is no `(reading 'x')`, and its stack comes from the last throw;
    async reads capture no frames. Reddit's 4 or 5 in-promise TypeErrors can't be traced until this is fixed.
  - The thrower: js/Compile/Compile.fs `initTypeErrorThrow` (around 3485), hand-assembled. It receives the value at `[RSP+8]`.
  - Call sites:
    - BaselineV4 around lines 3118, 3713, 4578, 4807 and 5118.
    - Compile.fs around 5425 and 6441.
    - LowerToLowIR `coercibleReadWrapper`.
  - The key name: the named-read sites store the IC's prop hash in the diagnostic slots before calling the thrower
    (`emitTypeErrorDiagFromICSlot`). The IC slot also holds the interned name string (`ICDataNameStrOffset`).
  - Plan: replace Phase 1, where the thrower picks the singleton, with a call to a runtime builtin. The builtin allocates a
    fresh TypeError "Cannot read properties of undefined (reading 'x')" through the normal error path, so
    error_capture_stack runs. Pass the name string from the call sites (the IC's NameStr) or through a diagnostic slot.
  - Mind GC: the thrower allocates, so the alloc pointer must be synced (it already stores R12), and the root-frame chain
    must be published at the call sites. Run the stress gates afterwards.
- RegExp lookbehind (`(?<=`, `(?<!`) never matches, silently (regex_compile in js/Runtime/BuiltinRegistry.fs).
- `structuredClone` and `postMessage` data are the identity, not copies.
- performance, screen, visualViewport, document.fonts and connection are not EventTargets.
- The timing of `unhandledrejection` is unchecked.

## Later
CSS component-tree phases still open: backgrounds, the remaining keyword groups, shorthand expansion on tokens.
