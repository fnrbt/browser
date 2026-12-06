# Baseline tier speed plan

Status: plan, not implemented (2026-12-06). Measurements are from branch `js-engine-gaps-3`
on devbir1.

## Where the time goes

Page JS runs on the baseline tier (js/Compile/BaselineV4.fs). It is a subroutine-threaded
compiler: a function body is mostly a sequence of `call` instructions to shared *words*,
each followed by its operands as inline data. A word finds its operands through its own
return address and then moves that address past them. The load of a local
(`compileLoadLocalWord`) is the typical case:

```
pop  r10                ; return address = address of the operand
movsxd rax, [r10]       ; frame displacement
add  r10, 4             ; skip the operand
push r10                ; new return address
mov  r11, rbp
add  r11, rax
mov  rax, [r11]
mov  [r13], rax         ; push on the value stack
add  r13, 8
ret
```

The body itself emits `mov r11, imm64; call r11` for every word (`emitThreadedCallUnchecked`).
Values travel through the memory value stack at R13. A stack cache keeps the top one or two
values in RAX / RDX for some words (`*CachedWord`).

Three costs come with this design and add up on every operation:

1. **Return mispredictions.** The return stack buffer predicts that `ret` goes to the
   instruction after the `call`. A word that pops and pushes an adjusted return address
   breaks that prediction, so every word with an operand ends in a mispredicted return:
   about 15 to 20 cycles each on current x86 cores.
2. **Indirect call and argument decoding.** Each word costs an indirect `call r11`, the pop,
   the operand loads and the push back. None of it is visible to the branch predictor or
   the out-of-order window as straight-line work.
3. **No constants and no registers across words.** A local lives in its frame slot, a
   constant is decoded at run time from the instruction stream, and every intermediate
   goes through `[r13]`. A word cannot specialize on its operand (a fixed displacement, a
   known Smi, a known shape) because the operand is data, not code.

## Measurements

The benchmark is seven loops of 100,000 iterations each (scratch file `prof/v.js`; each
function runs once to warm up, then 20 times, and the mean per call is reported). Results
are in ms per 100,000 iterations.

```
function emptyLocalSmi(){ var n=N; var s=0; for (var i=0;i<n;i++){ s+=1 } return s }
function emptyGlobalSmi(){ var s=0; for (var i=0;i<N;i++){ s+=1 } return s }
function emptyLocalBig(){ var n=N; var s=0; for (var i=0;i<n;i++){ s+=i } return s }
function plainSmi(){ ... o.b=i; s=o.a+o.b+o.c ... }
function plainBig(){ ... o.b=i; s+=o.a+o.b+o.c ... }
function plainOrig(){ same as plainBig, with the global N as the bound }
function readsOnly(){ ... s=o.a+o.b+o.c ... }
```

| loop            | baseline | HL tier | Node v22 |
|-----------------|---------:|--------:|---------:|
| emptyLocalSmi   | 14.3     | 2.75    | 0.10     |
| emptyGlobalSmi  | 20.95    | 45.75   | 0.15     |
| emptyLocalBig   | 21.85    | 4.85    | 0.15     |
| plainSmi        | 22.05    | 61.1    | 0.15     |
| plainBig        | 30.9     | 63.85   | 0.15     |
| plainOrig       | 38.45    | 109.05  | 0.25     |
| readsOnly       | 19.4     | 50.45   | 0.10     |

What these numbers show:

- **The loop alone costs about 140 ns per iteration** (emptyLocalSmi: `i < n`, `i++`,
  `s += 1`, the back branch). That is about 10 words at about 40 cycles each. Node's whole
  iteration costs about 1 ns.
- **Reading a global costs about 65 ns** (emptyGlobalSmi minus emptyLocalSmi). Its
  inline cache hits; the cost is the word and its two operands (name symbol and cache
  slot address).
- **Boxing a heap number costs about 75 ns** (emptyLocalBig: `s` outgrows a Smi and every
  `+=` allocates a heap number through `js_add_slow`).
- **A property access costs about 17 to 20 ns**, with the inline caches hitting (readsOnly
  and plainSmi against emptyLocalSmi). The loads and stores themselves are cheap; the words
  around them are not.
- The HL tier is 5x faster on loops of locals and Smis (registers, no words), but slower
  on globals and properties: its generic paths are not cached the way the baseline's are.
  Page JS does not run on it.

Profile of the plain loops (`tools/gcsample`, `JS_PERFMAP=1`, 200 µs sampling):

| where                                  | share  |
|----------------------------------------|-------:|
| `b4_compileLoadLocalWord`              | 12.2 % |
| function bodies (the call sequences)   | ~15 %  |
| `js_add_slow` and the `coerce_*` helpers | ~20 % |
| the rest: property words, compare / branch words, inc / dec, stores | remainder |

`js_add_slow` is reached because `s += o.a + ...` adds a heap number in the Big variants;
the add word has no inline path for a heap number plus a Smi.

## Plan: inline code instead of words

The goal is to emit straight-line machine code for the hot operations in the function body.
A word stays available as an out-of-line slow path, but it takes its operands in registers
and returns normally. Steps, in order of the gain for the effort:

### 1. Return without adjusting the return address

Move every operand into registers *before* the call (`mov eax, disp; call word`), or into a
per-site constant table addressed by an immediate. The word then returns with a plain
`ret`, which the return stack buffer predicts. This is mechanical: it changes each word's
prologue and its emitter, not its logic. Expected gain: most of the mispredict cost, about
a third of the loop overhead.

### 2. Inline the common words

Emit these directly in the body, with no call:

- Load and store of a stack local or a constant (`mov rax, [rbp+disp]`, `mov [r13], rax`).
  This is the single most frequent word (12 % of the samples above).
- Push of a Smi, `undefined`, `true` or `false`.
- `i++`, `i--`, `i < n`, `i <= n`, `===` with a Smi on both sides: a tag test, the
  operation, an overflow check, and a jump to the out-of-line word when one fails.
- The conditional branch on a compare result: fuse `compare + jump-if-false` into
  `cmp; jcc` when both operands are Smis, so no boolean is materialized.
- Smi `+` and `-`, with a heap-number fast path for `number + Smi` (the Big loops' cost).

Each inline sequence has a single slow-path label that calls the existing word with the
operands in registers, so the generic semantics stay in one place.

### 3. Keep the top of the value stack in registers across inline code

The stack cache (RAX / RDX) already exists for cached words. With inline code it can extend
over whole expressions: an expression tree of locals, constants and Smi arithmetic then
never touches `[r13]`. Flush the cache only at calls, safepoints and branches that merge.
GC: the cache registers hold JS values, so every safepoint (any call that can allocate)
must flush them into the rooted value stack first, as the cached words do today. The
root-frame rules in CLAUDE.md ("Baseline tier") do not change.

### 4. Inline cache fast paths in the body

A property read with a monomorphic cache becomes: load the shape word, compare it with the
cache's shape, load the slot. A global read becomes a load from its cache cell with a check
of the cell's validity. The miss goes to today's word. This removes most of the 17 to 65 ns
per access measured above.

### 5. Loop variables in registers (later)

Once steps 1 to 4 are in, a loop whose induction variable is a local Smi that no closure
captures can keep it in a callee-saved register for the loop's duration, spilled at calls.
This needs a liveness pass over the JsIR loop and is the first step that is more than
local code generation; it is listed last on purpose.

## What stays the same

- The calling convention between baseline functions, the adapters and the frame layout.
- Suspension (generators, async): resume positions are code offsets in the body, so inline
  code only changes the offsets, not the mechanism. Invariant I2 (no live stack cache at a
  suspend) is kept by flushing before every suspend, as now.
- The GC rules: every allocation site keeps its limit check and collecting slow path; the
  value stack, env, rooted locals and `this` stay in the root frame.

## How to measure progress

- The seven loops above, on the baseline tier (`SUSPEND_PROBE=<file> --suspend-conformance-test`),
  against the table in this document.
- `tools/gcsample` shares: the word share should fall and the body share rise.
- Code size per function (`JS_PERFMAP=1` map sizes): inline code is bigger. A function body
  more than about 3x its present size is a reason to keep a word out of line.
- The gates in CLAUDE.md, in particular the suspension conformance gate and the GC stress
  gates, at every step.
