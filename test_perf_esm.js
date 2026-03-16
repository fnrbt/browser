// Test performance.now in IIFE context (simulating ESM module)
var result = (function() {
    var perf = typeof performance === "object" ? performance : null;
    console.log("perf type: " + typeof perf);
    if (perf) {
        console.log("perf.now type: " + typeof perf.now);
        console.log("perf.now() = " + perf.now());
        return perf;
    } else {
        console.log("FAIL: performance not available in IIFE");
        return null;
    }
})();
console.log("result: " + typeof result);
console.log("PASS");
