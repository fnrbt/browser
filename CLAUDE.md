# Architecture Rules

## COMPILE/RUNTIME SEPARATION — NAMES ARE OPAQUE

**ALL names are opaque to the compiler.** The compiler MUST NOT inspect, match, or branch on:

- Property names (e.g. "call", "apply", "bind", "toString")
- Variable names (e.g. "Object", "Array", "Math", "Promise")
- Method names
- Global names
- ANY string identifier to decide what code to emit

Names are meaningless to the compiler. The compiler emits generic IR for property access, function calls, and variable lookup. It does not know and must not care what any name resolves to at runtime.

### Wrong (DO NOT DO THIS)
- `| ECall(EProperty(obj, "call"), args) ->` — matching a property name
- `| ECall(EProperty(EVar "Object", "keys"), args) ->` — matching a global + property name
- `| EVar "Math" ->` — matching a variable name
- Any pattern that inspects a string to decide compilation behavior

### Right
- Implement behavior in runtime (builtins, prelude JS code calling `__` builtins)
- Let the existing generic method dispatch in the compiler handle it
- The compiler emits the same IR regardless of what the name is

### When adding new JS features
1. Define the behavior in runtime (builtins, prelude JS code calling `__` builtins)
2. The existing generic compiler codegen handles it automatically
3. NEVER add special-case pattern matches in the compiler for specific names

DO NOT KILL THE VM - always run everything IN THE BACKGROUND with TIME AND MEMORY LIMITS. YOU KEEP KILLING THE VM

## NO ABI

We do NOT follow any ABI (SysV, Windows, etc.). We have our own calling convention inside JIT code. The ONLY boundary that matters is jumping into JIT from managed (.NET) code and returning back. At that boundary we must preserve whatever registers .NET expects to survive a function call — but that's just "don't clobber the caller's registers", not "follow an ABI". Inside JIT code, we use our own conventions. Never reference or reason about "the ABI" — just think about what the managed caller needs preserved.

## Build & Test

- Build: `dotnet build app/App.fsproj`
- Run tests: `dotnet run --project app/App.fsproj -- --test` — runs every suite and prints a gate summary; exit 0 only when all pass.
  Baseline as of 2026-10-03 (exit 1): sim 258/262, chrome 51/51, dom-fixture 10/13, storage 44/44, jsruntime 431/433.
  A change must not lower any of these. Known failures: 4 CSS layout tests; 3 DOM fixtures for surface the thin DOM dropped
  (TextEncoder & co, getComputedStyle property access, canvas 2D); 2 named-write IC counter tests.
- JS runtime only: `-- --jsruntime-test` (431/433). Await: `-- --await-deferred-body-test` (16), `-- --await-behaviour-test` (23).
- Suspension conformance (generators, async, finally, ordinary JS): `-- --suspend-conformance-test` — 561 cases checked against Node
  (`tools/suspend-conformance-oracle.sh`). Baseline 2026-10-04: pass=523 xfail=38 skipped=0, exit 0. `JS_B4_SUSPEND_GC_STRESS=1` forces a collection at every suspend and resume. An xfail that starts
  passing fails the gate until its xfail mark is removed; see `docs/SUSPENSION-DESIGN.md`.
- Tiers: page JS and every `--jsruntime-test` test run on the baseline tier. The HL/CPS tier compiles the runtime (QuoteLang) and
  is exercised for JS only by `SUSPEND_TIER=hl -- --suspend-conformance-test` (each case proved HL-compiled from the compile log;
  expectations in `HlTierExpectations`: pass=183 xfail=373 skipped=5, exit 0). Generators and async functions are baseline-only:
  the HL front-end rejects them ("suspendable function on HL tier: unsupported").
- GC stress gate: `tools/gc-stress-gate.sh [interval]` (default 65536; about 1.5 minutes). It makes sure a runtime snapshot
  exists WITHOUT the knob, then runs the conformance gate (`SUSPEND_RESET=1`) and `--jsruntime-test` with
  `JS_GC_STRESS=<bytes>` (a collection every N bytes of allocation, both tiers) and `JS_GC_POISON=1` (the evacuated
  semispace is overwritten after every collection, so a pointer the collector did not update fails at its first use).
  The collector is a two-space copier that moves everything: any reference or address that is not in a root set is a bug.
  KNOWN RED (2026-10-04): at 65536 the conformance leg fails `many-sequential-awaits` and `fifty-suspended-async-functions`
  - a latent promise/async GC fault (it already failed at 32768-80000 before; allocation timing moved it onto 65536).
  Do not "fix" it by changing the interval.
  Expected at 65536: conformance identical to the unstressed gate; jsruntime 384/387 - the two named-write IC counter tests
  plus `function companion IC caches lazy prototype` (a real stale read in objGetFunctionPrototype, visible only with
  poisoning; 385/387 with `GC_STRESS_POISON=0`). At 16384 conformance has one failure (`fifty-suspended-async-functions`).
  NOT clean at 4096: conformance has 6 failures and a crash in the
  collector's root-frame walk (async / generator / for-of-finally cases), jsruntime 382/387.
  What keeps runtime code safe: the backend re-derives raw heap addresses across safepoints, never roots a value that is
  only used as an integer, never collects at `allocPtr()` while an allocation is in progress, and never moves the allocation
  pointer backwards (compiler/CodeGen/LowCodeGen.fs: "Raw heap addresses across safepoints", "Raw integers are not roots").
  `JS_GC_RAWPTR_LINT=1` (with `JS_SNAPSHOT_AUTO=0`) lists the addresses it could not handle; `JS_GC_REMAT=0` / `JS_GC_RAWINT=0`
  switch the two passes off for comparison. Baseline builtin-call words root the frame unless the builtin is registered no-GC.
- FCS (F# through the JIT backend): `experiments/fcs-renderer/sweep.sh` — must report 0 WRONG.
  The backend is generic: F#-specific builtins, inline emitters and optimizer passes live in `compiler/FSharp/` and
  `js/FSharpRuntime/` (separate assemblies the JS engine does not reference) and are installed by the F# compiler and
  `test-cps` through `Js.Runtime.FSharpRuntimeBuiltins.install ()`. Do not add F#-specific code to the shared files.
- Run browser headed: `dotnet run --project app/App.fsproj -- <url>`
- Headless browse: `dotnet run --project app/App.fsproj -- --browse <url>`

## Visual Bug Workflow

When fixing a visual issue, you MUST verify visually before claiming it's fixed:

1. Run the browser **headed** (not `--browse`) with a relevant URL in the background:
   `dotnet run --project app/App.fsproj -- https://lobste.rs &`
2. Take a screenshot via `tools/browser-ctl.fsx` (auto-detects running instance):
   `dotnet fsi tools/browser-ctl.fsx screenshot /tmp/browser-screenshot.png`
3. Read the screenshot PNG and confirm the fix visually
4. Leave the browser running
5. Only then report the fix to the user

Do NOT claim a visual fix based solely on code analysis or passing tests.

## Control Protocol

The browser exposes a binary control protocol over named pipes (`/tmp/browser-ctl-{pid}` and `/tmp/browser-ctl-{pid}-resp`). The client library lives in `tools/browser-ctl.fsx` — an F# script that shares the protocol encoding with the server (`app/src/ControlServer.fs`).

Available commands:
- `dotnet fsi tools/browser-ctl.fsx screenshot /tmp/shot.png [--viewport] [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx navigate <url> [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx url [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx html /tmp/page.html [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx css /tmp/page.css [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx exit [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx zoom <level> [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx get-zoom [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx scroll <offset> [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx get-scroll [--pid PID]`
- `dotnet fsi tools/browser-ctl.fsx viewport [--pid PID]`

PID is auto-detected if only one browser instance is running.
