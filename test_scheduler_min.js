// Minimal reproduction of scheduler pattern
// This is the core pattern from scheduler@0.23.2
var K = (function(r) {
    // The scheduler detects performance.now
    typeof performance == "object" && typeof performance.now == "function"
        ? (q = performance, r.unstable_now = function() { return q.now(); })
        : (C = Date, O = C.now(), r.unstable_now = function() { return C.now() - O; });
    var q, C, O;

    console.log("unstable_now type: " + typeof r.unstable_now);
    console.log("unstable_now(): " + r.unstable_now());
    return r;
})({});

console.log("K.unstable_now: " + typeof K.unstable_now);
console.log("K.unstable_now(): " + K.unstable_now());
console.log("PASS");
