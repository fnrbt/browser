function assertEq(name, got, expected) {
  if (got !== expected) {
    failures = failures + 1;
    console.log("FAIL " + name + " expected " + expected + ", got " + got);
  }
}

function assert(name, cond) {
  if (!cond) {
    failures = failures + 1;
    console.log("FAIL " + name);
  }
}

var failures = 0;
var c0 = __compiledCount();
console.log("After load: " + c0 + " compiled");
console.log("_ type: " + typeof _);

if (!(typeof _ === "function" || typeof _ === "object")) {
  failures = failures + 1;
  console.log("FAIL lodash '_' not loaded; run this test with lodash preloaded");
}

if (typeof _ === "function" || typeof _ === "object") {
  var r1 = _.isArray([1, 2, 3]);
  var c1 = __compiledCount();
  assertEq("_.isArray", r1, true);
  assert("compiled count monotonic (1)", c1 >= c0);
  console.log("_.isArray([1,2,3]) = " + r1 + " | compiled: " + c1 + " (+" + (c1 - c0) + ")");

  var r2 = _.map([1, 2, 3], function(n) { return n * 2; });
  var c2 = __compiledCount();
  assert("_.map result is array", _.isArray(r2));
  assertEq("_.map len", r2.length, 3);
  assertEq("_.map[0]", r2[0], 2);
  assertEq("_.map[1]", r2[1], 4);
  assertEq("_.map[2]", r2[2], 6);
  assert("compiled count monotonic (2)", c2 >= c1);
  console.log("_.map(*2) = " + r2 + " | compiled: " + c2 + " (+" + (c2 - c1) + ")");

  var r3 = _.filter([1, 2, 3, 4, 5], function(n) { return n > 2; });
  var c3 = __compiledCount();
  assert("_.filter result is array", _.isArray(r3));
  assertEq("_.filter len", r3.length, 3);
  assertEq("_.filter[0]", r3[0], 3);
  assertEq("_.filter[1]", r3[1], 4);
  assertEq("_.filter[2]", r3[2], 5);
  assert("compiled count monotonic (3)", c3 >= c2);
  console.log("_.filter(>2) = " + r3 + " | compiled: " + c3 + " (+" + (c3 - c2) + ")");

  var r4 = _.reduce([1, 2, 3], function(sum, n) { return sum + n; }, 0);
  var c4 = __compiledCount();
  assertEq("_.reduce", r4, 6);
  assert("compiled count monotonic (4)", c4 >= c3);
  console.log("_.reduce(sum) = " + r4 + " | compiled: " + c4 + " (+" + (c4 - c3) + ")");

  console.log("---");
  console.log("Total compiled: " + c4);
}

if (failures === 0) {
  console.log("PASS");
} else {
  console.log("FAILURES: " + failures);
}
