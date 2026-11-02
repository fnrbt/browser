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
`global-object-dictionary-grows-past-the-reserve` uses 12,000 globals: from about 16,000 the dictionary's next growth
needs its old bucket array, the names and a new 1 MB bucket array live at once (about 1.9 MB), more than a 1.75 MB old
space holds (the two-space layout had 2 MB semispaces). With 30,000 it throws the RangeError of an allocation that does
not fit, as it should; an 8 MB heap runs the 30,000 version.

`typed-arrays-hold-raw-bytes` keeps typed arrays of 65535 elements and more (the large-array layout), filled with
values that look like heap offsets, across collections with old-to-young stores around them. Besides the value, the
gate bounds the array elements the collector read as possible references (`PROBE array-slots-scanned`, the perf slot 178
counted in `gcScanObject`) with the script's `.max-slots` file: an ArrayBuffer's backing store is raw data and must add nothing.
