// Test the exact condition React scheduler uses
var hasPerformanceNow = typeof performance === "object" && typeof performance.now === "function";
console.log("typeof performance: " + typeof performance);
console.log("typeof performance.now: " + typeof performance.now);
console.log("hasPerformanceNow: " + hasPerformanceNow);

// Simulate the scheduler pattern
var getCurrentTime;
var localPerformance;
if (hasPerformanceNow) {
    localPerformance = performance;
    getCurrentTime = function() { return localPerformance.now(); };
    console.log("using performance.now");
} else {
    var localDate = Date;
    getCurrentTime = function() { return localDate.now(); };
    console.log("using Date.now");
}

console.log("getCurrentTime: " + typeof getCurrentTime);
console.log("time: " + getCurrentTime());
console.log("PASS");
