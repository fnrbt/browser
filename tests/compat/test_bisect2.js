var passed = 0;

function check(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
    console.log("FAIL: " + msg);
  }
}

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

console.log("Passed: " + passed + "/" + (passed + 0));
