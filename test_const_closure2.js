// Simpler test - just one const capture
function test() {
    var fn = function() { return x; };
    const x = 42;
    console.log("x direct:", x);
    console.log("fn():", fn());
    return fn();
}
var r = test();
console.log("result:", r, "(expected 42)");
