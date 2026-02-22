// Comprehensive JS compatibility test (avoids incremental prototype)
var passed = 0;
var failed = 0;

function check(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

// === Closures ===
var makeCounter = function() {
  var count = 0;
  return {
    inc: function() { count = count + 1; },
    dec: function() { count = count - 1; },
    get: function() { return count; }
  };
};
var c = makeCounter();
c.inc(); c.inc(); c.inc(); c.dec();
check(c.get() === 2, "closure counter");

// === Higher-order functions ===
function compose(f, g) {
  return function(x) { return f(g(x)); };
}
var double = function(x) { return x * 2; };
var addOne = function(x) { return x + 1; };
var doubleThenAdd = compose(addOne, double);
check(doubleThenAdd(5) === 11, "compose");
check(doubleThenAdd(0) === 1, "compose(0)");

// === Array map/filter/reduce ===
var arr = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
var doubled = arr.map(function(x) { return x * 2; });
check(doubled[0] === 2, "map[0]");
check(doubled[9] === 20, "map[9]");

var evens = arr.filter(function(x) { return x % 2 === 0; });
check(evens.length === 5, "filter length");
check(evens[0] === 2, "filter[0]");
check(evens[4] === 10, "filter[4]");

var sum = arr.reduce(function(a, x) { return a + x; }, 0);
check(sum === 55, "reduce sum");

var product = [1, 2, 3, 4].reduce(function(a, x) { return a * x; }, 1);
check(product === 24, "reduce product");

// === forEach ===
var forEachSum = 0;
arr.forEach(function(x) { forEachSum = forEachSum + x; });
check(forEachSum === 55, "forEach sum");

// === find/findIndex/some/every ===
var found = arr.find(function(x) { return x > 7; });
check(found === 8, "find > 7");

var idx = arr.findIndex(function(x) { return x > 7; });
check(idx === 7, "findIndex > 7");

check(arr.some(function(x) { return x > 9; }), "some > 9");
check(!arr.some(function(x) { return x > 10; }), "!some > 10");
check(arr.every(function(x) { return x > 0; }), "every > 0");
check(!arr.every(function(x) { return x > 5; }), "!every > 5");

// === Recursive fibonacci ===
function fib(n) {
  if (n <= 1) return n;
  return fib(n - 1) + fib(n - 2);
}
check(fib(0) === 0, "fib(0)");
check(fib(1) === 1, "fib(1)");
check(fib(10) === 55, "fib(10)");
check(fib(15) === 610, "fib(15)");

// === Constructor + object literal prototype ===
function Animal(name) { this.name = name; }
Animal.prototype = {
  speak: function() { return this.name + " speaks"; },
  getName: function() { return this.name; }
};
var dog = new Animal("Rex");
check(dog.speak() === "Rex speaks", "proto speak");
check(dog.getName() === "Rex", "proto getName");
check(dog.name === "Rex", "own prop");

// === String operations ===
var s = "Hello, World!";
check(s.length === 13, "str length");
check(s.indexOf("World") === 7, "indexOf");
check(s.slice(0, 5) === "Hello", "slice");
check(s.toUpperCase() === "HELLO, WORLD!", "toUpperCase");
check(s.toLowerCase() === "hello, world!", "toLowerCase");
check(s.includes("World"), "includes true");
check(!s.includes("xyz"), "includes false");
check(s.trim() === "Hello, World!", "trim no-op");
check("  hi  ".trim() === "hi", "trim");
check("abc".charAt(1) === "b", "charAt");
check("abc".charCodeAt(0) === 97, "charCodeAt");

// === typeof ===
check(typeof 42 === "number", "typeof number");
check(typeof "hello" === "string", "typeof string");
check(typeof true === "boolean", "typeof boolean");
check(typeof undefined === "undefined", "typeof undefined");
check(typeof null === "object", "typeof null");
check(typeof function(){} === "function", "typeof function");

// === Ternary and logical operators ===
check((true ? "yes" : "no") === "yes", "ternary true");
check((false ? "yes" : "no") === "no", "ternary false");
check((null || "default") === "default", "null || default");
check((0 || "default") === "default", "0 || default");
check(("value" || "default") === "value", "value || default");
check((1 && 2) === 2, "1 && 2");
check((0 && 2) === 0, "0 && 2");

// === Nullish coalescing ===
check((null ?? 42) === 42, "null ?? 42");
check((undefined ?? 42) === 42, "undef ?? 42");
check((0 ?? 42) === 0, "0 ?? 42");
check((false ?? 42) === false, "false ?? 42");
check(("" ?? 42) === "", "empty ?? 42");

// === String coercion ===
check("val: " + true === "val: true", "str + true");
check("val: " + false === "val: false", "str + false");
check("val: " + null === "val: null", "str + null");
check("val: " + 42 === "val: 42", "str + num");
check(42 + " is it" === "42 is it", "num + str");

// === Try-catch ===
var caught = false;
var caughtVal = null;
try {
  throw "test error";
} catch (e) {
  caught = true;
  caughtVal = e;
}
check(caught, "try-catch ran");
check(caughtVal === "test error", "caught value");

// === for-of ===
var forOfSum = 0;
for (var x of [10, 20, 30]) {
  forOfSum = forOfSum + x;
}
check(forOfSum === 60, "for-of sum");

// === Destructuring ===
var [da, db, dc] = [100, 200, 300];
check(da === 100, "destruct a");
check(db === 200, "destruct b");
check(dc === 300, "destruct c");

var {x: dx, y: dy} = {x: 42, y: 99};
check(dx === 42, "obj destruct x");
check(dy === 99, "obj destruct y");

// === Spread ===
var a1 = [1, 2, 3];
var a2 = [4, 5, 6];
var merged = [...a1, ...a2];
check(merged.length === 6, "spread length");
check(merged[0] === 1, "spread[0]");
check(merged[5] === 6, "spread[5]");

// === Object.keys / values / entries ===
var obj = {a: 1, b: 2, c: 3};
var keys = Object.keys(obj);
check(keys.length === 3, "Object.keys length");
var vals = Object.values(obj);
check(vals.length === 3, "Object.values length");
var valSum = 0;
for (var i = 0; i < vals.length; i++) {
  valSum = valSum + vals[i];
}
check(valSum === 6, "values sum");

// === Array concat ===
var c1 = [1, 2].concat([3, 4]);
check(c1.length === 4, "concat length");
check(c1[3] === 4, "concat[3]");

// === Array fill ===
var filled = [0, 0, 0, 0, 0];
filled.fill(7);
check(filled[0] === 7, "fill[0]");
check(filled[4] === 7, "fill[4]");

// === Chained methods ===
var chain = [1, 2, 3, 4, 5, 6]
  .filter(function(x) { return x % 2 === 0; })
  .map(function(x) { return x * x; })
  .reduce(function(a, x) { return a + x; }, 0);
check(chain === 56, "chain filter-map-reduce");

// === Mutual recursion ===
function isEven(n) {
  if (n === 0) return true;
  return isOdd(n - 1);
}
function isOdd(n) {
  if (n === 0) return false;
  return isEven(n - 1);
}
check(isEven(10), "mutual recursion even");
check(isOdd(7), "mutual recursion odd");
check(!isEven(3), "mutual recursion !even");

// === Nested closures ===
function makeAdder(x) {
  return function(y) {
    return function(z) {
      return x + y + z;
    };
  };
}
check(makeAdder(1)(2)(3) === 6, "nested closures");

// === Accumulator pattern ===
function makeAccum() {
  var total = 0;
  return function(n) {
    total = total + n;
    return total;
  };
}
var acc = makeAccum();
check(acc(10) === 10, "accum 10");
check(acc(20) === 30, "accum +20");
check(acc(5) === 35, "accum +5");

// === Array.includes ===
check([1, 2, 3].includes(2), "arr includes true");
check(![1, 2, 3].includes(4), "arr includes false");

// === Array.indexOf ===
check([10, 20, 30].indexOf(20) === 1, "arr indexOf found");
check([10, 20, 30].indexOf(40) === -1, "arr indexOf not found");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
