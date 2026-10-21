// STATUS 2026-10-21: STILL FAILS (same wrong values as below; not GC).
// String -> number conversion accumulates the digits in an int64, so a string with more than
// 18 significant digits (integer or fraction part) converts to a wrong number.
// Observed 2026-10-04: -4362896299872286000,-4362896299872286000,-6101065172474983000,0,1590897978359414800
// Expected (Node 24):  1.2345678901234568e+29,1.2345678901234568e+29,12345678901234567000,1.2345e-23,1e+25
// (number LITERALS are right: the compiler converts them.) compiler/QuoteLang/NumberRuntime.fs
// `parseFloatValue` (intPart / fracPart are int64) and the Number() / unary-plus string path.
// JSON.parse now uses parseFloat for non-trivial numbers and inherits this.
log([parseFloat('123456789012345678901234567890'), Number('123456789012345678901234567890'), Number('12345678901234567890.5'), parseFloat('0.000000000000000000000012345'), Number('1' + '0'.repeat(25))].join());
