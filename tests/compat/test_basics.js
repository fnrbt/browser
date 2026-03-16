// Basic JS compatibility tests - exercises core language features
// Run: dotnet run --project js -- tests/compat/test_basics.js

var passed = 0;
var failed = 0;

function assert(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

function assertEquals(actual, expected, msg) {
  if (actual === expected) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (expected " + expected + ", got " + actual + ")");
  }
}

// === Closures and scoping ===
var makeCounter = function() {
  var count = 0;
  return {
    inc: function() { count = count + 1; },
    get: function() { return count; }
  };
};
var c = makeCounter();
c.inc();
c.inc();
c.inc();
assertEquals(c.get(), 3, "closure counter");

// === Higher-order functions ===
function compose(f, g) {
  return function(x) { return f(g(x)); };
}
var double = function(x) { return x * 2; };
var addOne = function(x) { return x + 1; };
var doubleThenAdd = compose(addOne, double);
assertEquals(doubleThenAdd(5), 11, "compose(addOne, double)(5)");

// === Array methods chain ===
var arr = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
var result = arr.filter(function(x) { return x % 2 === 0; })
               .map(function(x) { return x * x; })
               .reduce(function(acc, x) { return acc + x; }, 0);
assertEquals(result, 220, "filter-map-reduce chain");

// === Object property manipulation ===
var obj = { a: 1, b: 2, c: 3 };
var keys = Object.keys(obj);
assertEquals(keys.length, 3, "Object.keys length");
var sum = 0;
for (var i = 0; i < keys.length; i++) {
  sum = sum + obj[keys[i]];
}
assertEquals(sum, 6, "Object property sum");

// === String operations ===
var s = "Hello, World!";
assertEquals(s.length, 13, "string length");
assertEquals(s.indexOf("World"), 7, "indexOf");
assertEquals(s.slice(0, 5), "Hello", "slice");
assertEquals(s.toUpperCase(), "HELLO, WORLD!", "toUpperCase");
assertEquals(s.toLowerCase(), "hello, world!", "toLowerCase");

// === Recursive fibonacci ===
function fib(n) {
  if (n <= 1) return n;
  return fib(n - 1) + fib(n - 2);
}
assertEquals(fib(10), 55, "fib(10)");
assertEquals(fib(15), 610, "fib(15)");

// === Try-catch ===
var caught = false;
try {
  throw "error";
} catch (e) {
  caught = true;
  assertEquals(e, "error", "caught error value");
}
assert(caught, "try-catch executed");

// === Prototype chain ===
function Animal(name) {
  this.name = name;
}
Animal.prototype.speak = function() {
  return this.name + " speaks";
};
var dog = new Animal("Rex");
assertEquals(dog.speak(), "Rex speaks", "prototype method");
assertEquals(dog.name, "Rex", "constructor property");

// === typeof ===
assertEquals(typeof 42, "number", "typeof number");
assertEquals(typeof "hello", "string", "typeof string");
assertEquals(typeof true, "boolean", "typeof boolean");
assertEquals(typeof undefined, "undefined", "typeof undefined");
assertEquals(typeof null, "object", "typeof null");
assertEquals(typeof {}, "object", "typeof object");
assertEquals(typeof function(){}, "function", "typeof function");

// === Ternary and logical operators ===
assertEquals(true ? "yes" : "no", "yes", "ternary true");
assertEquals(false ? "yes" : "no", "no", "ternary false");
assertEquals(null || "default", "default", "null || default");
assertEquals(0 || "default", "default", "0 || default");
assertEquals("value" || "default", "value", "value || default");
assertEquals(null ?? "default", "default", "null ?? default");
assertEquals(0 ?? "default", 0, "0 ?? default");
assertEquals(false ?? "default", false, "false ?? default");

// === for-of ===
var forOfSum = 0;
var forOfArr = [10, 20, 30];
for (var x of forOfArr) {
  forOfSum = forOfSum + x;
}
assertEquals(forOfSum, 60, "for-of sum");

// === Destructuring ===
var [da, db, dc] = [100, 200, 300];
assertEquals(da, 100, "array destruct a");
assertEquals(db, 200, "array destruct b");
assertEquals(dc, 300, "array destruct c");

var {x: dx, y: dy} = {x: 42, y: 99};
assertEquals(dx, 42, "object destruct x");
assertEquals(dy, 99, "object destruct y");

// === Template literals ===
var name = "World";
assertEquals("Hello, " + name + "!", "Hello, World!", "string concat template");

// === Spread ===
var arr1 = [1, 2, 3];
var arr2 = [4, 5, 6];
var merged = [...arr1, ...arr2];
assertEquals(merged.length, 6, "spread array length");
assertEquals(merged[5], 6, "spread last elem");

// === Default parameters ===
function greet(name, greeting) {
  if (greeting === undefined) greeting = "Hello";
  return greeting + ", " + name;
}
assertEquals(greet("Alice"), "Hello, Alice", "default param");
assertEquals(greet("Bob", "Hi"), "Hi, Bob", "override default");

console.log("Passed: " + passed + "/" + (passed + failed));
