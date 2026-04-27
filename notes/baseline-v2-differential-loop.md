# Baseline-v2 Differential Debug Loop

Use this loop when a reduced YouTube / player failure is ambiguous between bundle behavior and engine/runtime behavior.

1. Reduce the failing path to the smallest helper/snippet that still reproduces.
2. Run the same pure-JS snippet in Node.
3. If browser APIs are involved, run the same reduced repro in a real browser too.
4. Compare observable behavior only:
   - return value
   - thrown error
   - property presence / prototype lookup
   - array contents / length / sentinel/header fields
5. If Node/browser agree and baseline-v2 differs, fix shared runtime semantics first.
6. Only add a baseline-runtime-exec workaround when the issue is executor glue rather than shared semantics.

Current concrete case:
- Reduced player still throws `Error: mid` in the unhealed path.
- Differential check on extracted `q1L` shows `mid` is the expected result when the caller passes `h=[]` and `m!=null`.
- That means the bug is upstream value flow into `q1L`, not `q1L` itself.
- The healed path should continue to be used to expose later generic runtime bugs while the unhealed caller path is being repaired.
