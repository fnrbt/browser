// Test global var without initializer
var x;
console.log("x: " + typeof x);  // should be "undefined"

x = 42;
console.log("x: " + x);  // should be 42

// Test global var without init, then another script accesses it
var y;
y = "hello";
var y;
console.log("y: " + y);  // should be "hello" (not clobbered)

// Test that var with init still works for globals
var z = 100;
console.log("z: " + z);  // should be 100

console.log("PASS");
