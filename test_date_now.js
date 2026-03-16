// Test Date.now pattern (React scheduler uses this)
var localDate = Date;
console.log("localDate type: " + typeof localDate);
console.log("localDate.now type: " + typeof localDate.now);
console.log("localDate.now() = " + localDate.now());

// Test performance.now
var localPerf = typeof performance !== "undefined" && typeof performance.now === "function" ? performance : Date;
console.log("chosen: " + typeof localPerf);
console.log("chosen.now: " + typeof localPerf.now);
console.log("chosen.now() = " + localPerf.now());
console.log("PASS");
