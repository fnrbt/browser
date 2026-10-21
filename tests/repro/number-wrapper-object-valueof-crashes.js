// STATUS 2026-10-21: STILL FAILS - the probe now hangs until the 900 s limit instead of exiting (not GC; not investigated).
// A Number / String wrapper object kills the process (no exception, no output) at its first use.
// Observed 2026-10-04 (baseline tier, `SUSPEND_PROBE=<this file> --suspend-conformance-test`): the
// process exits without printing a PROBE line. `new Boolean(false).valueOf()` answers true.
// Expected (Node 24): object,3,4,s:1,false
// Consequences seen: JSON.stringify(new Number(3)) is "{}" (cannot unwrap), Object(symbol) is
// the symbol itself (typeof 'symbol'), Object.prototype.toString.call(new Number(1)) is
// "[object Object]", Object.assign(1, {}) returns the number.
var b = new Number(3);
log(typeof b);
log(b.valueOf());
log(b + 1);
var s = new String('s');
log(s.valueOf() + ':' + s.length);
log(new Boolean(false).valueOf());
