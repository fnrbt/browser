// Medium-complexity JS test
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

// Closures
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
check(c.get() === 3, "closure counter");

// Higher-order
function compose(f, g) {
  return function(x) { return f(g(x)); };
}
var double = function(x) { return x * 2; };
var addOne = function(x) { return x + 1; };
var h = compose(addOne, double);
check(h(5) === 11, "compose");

// Array methods
var arr = [1, 2, 3, 4, 5];
var doubled = arr.map(function(x) { return x * 2; });
check(doubled[0] === 2, "map[0]");
check(doubled[4] === 10, "map[4]");

var evens = arr.filter(function(x) { return x % 2 === 0; });
check(evens.length === 2, "filter length");

var sum = arr.reduce(function(a, x) { return a + x; }, 0);
check(sum === 15, "reduce sum");

// Recursive fibonacci
function fib(n) {
  if (n <= 1) return n;
  return fib(n - 1) + fib(n - 2);
}
check(fib(10) === 55, "fib(10)");

// Prototype
function Point(x, y) {
  this.x = x;
  this.y = y;
}
Point.prototype.dist = function() {
  return this.x * this.x + this.y * this.y;
};
var p = new Point(3, 4);
check(p.dist() === 25, "prototype dist");
check(p.x === 3, "constructor x");

// String ops
check("hello".length === 5, "str length");
check("hello".indexOf("ll") === 2, "indexOf");
check("hello".slice(1, 3) === "el", "slice");

// Nullish coalescing
check((null ?? 42) === 42, "null ?? 42");
check((0 ?? 42) === 0, "0 ?? 42");
check((false ?? 42) === false, "false ?? 42");

// String coercion
check("val: " + true === "val: true", "str + true");
check("val: " + null === "val: null", "str + null");
check("val: " + 42 === "val: 42", "str + num");

// Try-catch
var caught = false;
try {
  throw "err";
} catch (e) {
  caught = true;
}
check(caught, "try-catch");

// typeof
check(typeof 42 === "number", "typeof number");
check(typeof "hi" === "string", "typeof string");
check(typeof true === "boolean", "typeof boolean");
check(typeof undefined === "undefined", "typeof undefined");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
