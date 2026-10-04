Scripts run by `tools/gc-small-heap-gate.sh` with a 4 MB JS heap (2 MB semispaces,
`JS_HEAP_SIZE_MB=4`). `*.js` has the script, `*.expect` what must come out of it:
either `value: <log output>` (the script completes) or `fatal: <substring of the
out-of-memory message>` (the process must end with exit code 134 and that message -
never a crash, never a wrong value).

A single allocation that is larger than the heap can hold (an array, a string) is the
script's error, not the end of the engine: it throws a catchable RangeError and the
script goes on (`array-larger-than-the-nursery`, `string-larger-than-the-nursery`).
Live data that does not fit in a semispace is found in the middle of a collection and
still ends the process (`live-data-exceeds-the-semispace`).
