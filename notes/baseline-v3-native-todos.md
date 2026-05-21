# Baseline V3 Native Runtime Todos

Hard rule:
- Runtime execution must be native code only: generated machine code plus native builtin-registry entrypoints.
- No managed JS semantics on the runtime path.
- Managed code is allowed only at explicit primitive host/service boundaries.
  Storage/IndexedDB must not inspect JIT heap state; if restored, they need
  QuoteLang/JIT-visible objects over primitive IPC, immutable buffers, or
  opaque host handles.

## Current removals in progress

- [x] Remove delegate-backed helper pointer caches from `BaselineJIT3.fs`
- [x] Replace exercised property/call/literal helper path with direct builtin-address calls
- [x] Remove managed function-object allocation from `BaselineJIT3.fs`
- [x] Remove managed post-allocation function naming from `BaselineJIT3.fs`
- [x] Remove pending-await managed delegate escape from `BaselineJIT3.fs`

## Required `BaselineJIT3` invariants

- [ ] No `LegacyManagedRuntime.*` calls on emitted execution paths
- [ ] No `Heap.*` calls on emitted execution paths
- [x] No pinned delegates / `Marshal.GetFunctionPointerForDelegate`
- [ ] No managed trampoline calls for JS semantics
- [ ] Function/closure creation goes through native closure builtins
- [ ] Property access/mutation goes through native builtin addresses
- [ ] Arrays/calls go through native builtin addresses
- [ ] Comparisons/coercions/arithmetic go through native builtins or inline native code

## Remaining compiler-side cleanup

- [x] Replace compile-time function-object creation with runtime `closure_create_nocaptures`
- [~] Decide literal strategy:
  - string literals currently use compile-time permanent pooling only
  - heap-number literals now allocate through native runtime builtin `allocNumber`
  - runtime semantics must not depend on managed helpers
- [ ] Audit every builtin used by `BaselineJIT3` and classify:
  - native builtin
  - forbidden managed escape
  - approved host/service boundary

## Audit checks

- [ ] `rg "LegacyManagedRuntime|Heap\\.|GetFunctionPointerForDelegate|Delegate|invoke.*Managed"` over `js/Compile/BaselineJIT3.fs` should be empty or explicitly justified
- [ ] Document the explicit host/service ABI exceptions in the v3 roadmap
