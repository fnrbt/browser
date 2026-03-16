// Test .call(this) patterns
var result1 = (function() { return typeof this; }).call(this);
console.log("call(this) typeof:", result1);

var result2 = (function() { return this; }).call(42);
console.log("call(42):", result2);

// More complex: .call(this) on a factory function
var factory = function() {
    console.log("factory this:", typeof this);
    this.x = 42;
    return this;
};
// This should set globalThis.x
try {
    var r = factory.call(this);
    console.log("factory result:", r.x);
} catch(e) {
    console.log("factory error:", e);
}

// Lodash pattern: (function(){...}).call(this)
var result3 = (function() {
    var inner = 42;
    return inner;
}).call(this);
console.log("iife.call(this):", result3);

// Large IIFE pattern
var result4 = (function() {
    var a = {};
    a.x = 1;
    a.y = 2;
    a.z = 3;
    // Set global
    this.myLib = a;
    return a;
}).call(this);
console.log("large iife:", result4.x);
console.log("global myLib:", typeof this.myLib);

console.log("DONE");
