// Test ternary with comma-expression assignment
var q;
true ? (q = Date, console.log("assigned")) : (console.log("not assigned"));
console.log("q type: " + typeof q);
console.log("q.now: " + typeof q.now);

// Simpler test - just the var hoisting + ternary assignment
var r = {};
typeof Date == "function" ? (q2 = Date) : (q2 = null);
var q2;
console.log("q2 type: " + typeof q2);

// Even simpler - comma expression in ternary
var q3;
true ? (q3 = 42, console.log("comma ok")) : 0;
console.log("q3: " + q3);

console.log("PASS");
