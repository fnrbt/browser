// Minimal test to check if React production bundle runs
// Load react.production.min.js first, then run this

console.log("Testing basic JS features React needs...");

// Test 1: Object.freeze
var obj = { a: 1 };
Object.freeze(obj);
console.log("freeze:", Object.isFrozen(obj));

// Test 2: Symbol
console.log("Symbol:", typeof Symbol === "function" ? "OK" : "MISSING");
console.log("Symbol.iterator:", typeof Symbol.iterator !== "undefined" ? "OK" : "MISSING");

// Test 3: Map/Set
console.log("Map:", typeof Map === "function" ? "OK" : "MISSING");
console.log("Set:", typeof Set === "function" ? "OK" : "MISSING");

// Test 4: Promise
console.log("Promise:", typeof Promise === "function" ? "OK" : "MISSING");

// Test 5: delete operator
var x = { a: 1, b: 2 };
delete x.a;
console.log("delete:", x.a === undefined ? "OK" : "FAIL");

// Test 6: for...in
var keys = [];
var obj2 = { x: 1, y: 2, z: 3 };
for (var k in obj2) { keys.push(k); }
console.log("for-in:", keys.join(","));

// Test 7: Object.defineProperty
var defined = {};
Object.defineProperty(defined, "test", { value: 42, writable: false, enumerable: true, configurable: false });
console.log("defineProperty:", defined.test);

// Test 8: try/catch
try {
    throw new Error("test");
} catch(e) {
    console.log("try/catch:", e.message);
}

console.log("All basic checks done");
