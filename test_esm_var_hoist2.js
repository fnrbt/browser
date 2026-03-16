// Test: var hoisting inside a function body
function test1() {
    typeof Date == "function"
        ? (q = Date, console.log("assigned q"))
        : console.log("not assigned");
    var q;
    console.log("test1 q type: " + typeof q);
    var fn = function() { return q.now(); };
    console.log("test1 fn(): " + fn());
}
test1();

// Test: same pattern inside IIFE
var result = (function() {
    typeof Date == "function"
        ? (q = Date)
        : 0;
    var q;
    console.log("iife q type: " + typeof q);
    return function() { return q.now(); };
})();
console.log("result(): " + result());

// Test: multiple vars declared after use
function test2() {
    a = 1;
    b = 2;
    c = a + b;
    var a, b, c;
    console.log("test2 c: " + c);
}
test2();

console.log("PASS");
