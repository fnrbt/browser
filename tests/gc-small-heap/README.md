Scripts run by `tools/gc-small-heap-gate.sh` with a 4 MB JS heap (`JS_HEAP_SIZE_MB=4`: two
256 KB nursery spaces, two 1.75 MB old spaces). `*.js` has the script, `*.expect` what must come out of it:
either `value: <log output>` (the script completes) or `fatal: <substring of the
out-of-memory message>` (the process must end with exit code 134 and that message -
never a crash, never a wrong value).

A single allocation that is larger than the heap can hold (an array, a string) is the
script's error, not the end of the engine: it throws a catchable RangeError and the
script goes on (`array-larger-than-the-nursery`, `string-larger-than-the-nursery`).
Live data that does not fit in old space is found in the middle of a collection and
still ends the process (`live-data-exceeds-old-space`). `old-to-young-stores` stores young
values into old objects in every way a script can.
