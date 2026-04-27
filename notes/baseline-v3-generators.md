Baseline-v3 generators

Goal
- implement `function*`, `.next()`, `yield expr`, and `for..of` over generators
- do not suspend native baseline frames
- keep GC-visible generator state structural and explicit

Design
- a generator call returns a heap iterator object immediately
- suspended execution state lives in heap slots, not on the native stack
- every `yield` writes live JS locals/params/this/env into generator state before returning
- resume enters a dedicated generator-resume function and dispatches on a saved resume point

Phase 1 scope
- support:
  - `function*`
  - generator expressions
  - `.next()`
  - `yield expr`
  - `return`
  - `for..of` over generators
- defer:
  - `yield*`
  - `.throw()`
  - `.return()`
  - `.next(value)` send semantics
  - `try/finally` across yields

Shared runtime pieces already present
- `gen_create`
- `gen_save_cont`
- `gen_set_done`
- `gen_check_throw`

Required runtime additions
- `Generator.prototype`
- generator instance object shape
- hidden slots or explicit properties for:
  - generator state object
  - resume function / continuation
  - status
  - current resume point
- managed or native `next()` method that:
  - rejects reentry
  - resumes execution
  - returns `{ value, done }`

Compiler work
- `BaselineJIT3.fs`
  - generator function creation path
  - `SGeneratorFunction` and `EGeneratorFunction`
  - `EYield`
  - generator-specific function-body compilation
- `Compile.fs`
  - tier-up/lazy reconstruction already needs generator kind metadata
- `ObjectDef.fs`
  - live generator prototype + `next()`

Suggested implementation order
1. add generator-kind metadata through baseline-v3 compile/tier-up surfaces
2. add runtime `Generator.prototype` and generator object `next()`
3. add generator-body compilation as a resumable function with explicit resume labels
4. add `yield` lowering that saves locals and returns iterator results
5. certify:
   - two-yield linear generator
   - `for..of` over generator
   - generator stored in locals/globals

Important constraint
- do not fake generators as ordinary functions
- do not rely on native frame capture
- do not make GC correctness depend on inferred register liveness
