// Test: simulate esm.sh CJS factory pattern with var hoisting
// This mimics the scheduler/Vue pattern where a CJS factory assigns to
// module.exports properties using hoisted vars

var D = function(factory) {
    var n = { exports: {} };
    factory(n.exports, n);
    return n;
};

var K = D(function(r) {
    // Function declarations inside factory (hoisted)
    function L(e, n) { return e + n; }
    function k(e) { return e * 2; }

    // typeof check + ternary + var declared later (scheduler pattern)
    typeof Date == "function"
        ? (q = Date, r.now = function() { return q.now(); })
        : (r.now = function() { return 0; });
    var q;

    // Use hoisted vars in closures
    r.add = function(a, b) { return L(a, b); };
    r.double = function(x) { return k(x); };
});

// Access through the module's exports
var S = D(function(ie, Q) {
    Q.exports = K();
});

var x = { default: S() };
console.log("now type: " + typeof x.default.now);
console.log("now(): " + x.default.now());
console.log("add: " + x.default.add(3, 4));
console.log("double: " + x.default.double(5));
console.log("PASS");
