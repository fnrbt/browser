var passed = 0;

function check(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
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

// Array methods
var arr = [1, 2, 3, 4, 5];
var sum = arr.reduce(function(a, x) { return a + x; }, 0);
check(sum === 15, "reduce sum");

// Recursive fibonacci
function fib(n) {
  if (n <= 1) return n;
  return fib(n - 1) + fib(n - 2);
}
check(fib(10) === 55, "fib(10)");

console.log("Passed: " + passed);
