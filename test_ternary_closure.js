// Minimal reproduction of the bug

// Test 1: closure in ternary truthy, return comma - FAILS
function test1() {
  let t, n = { x: 1 };
  return false ? function() { return t; } : t = n, t;
}
console.log("test1: " + typeof test1());  // should be "object"

// Test 2: no closure - WORKS
function test2() {
  let t, n = { x: 2 };
  return false ? 0 : t = n, t;
}
console.log("test2: " + typeof test2());  // should be "object"

// Test 3: closure exists but not in ternary - WORKS
function test3() {
  let t, n = { x: 3 };
  var fn = function() { return t; };
  return false ? 0 : t = n, t;
}
console.log("test3: " + typeof test3());  // should be "object"

// Test 4: closure in ternary, no comma return
function test4() {
  let t, n = { x: 4 };
  var result = false ? function() { return t; } : t = n;
  console.log("test4 result=" + typeof result + " t=" + typeof t);
  return t;
}
console.log("test4: " + typeof test4());

// Test 5: arrow function instead
function test5() {
  let t, n = { x: 5 };
  return false ? (function() { return t; }) : t = n, t;
}
console.log("test5: " + typeof test5());

// Test 6: closure captures t but doesn't reference it
function test6() {
  let t, n = { x: 6 };
  return false ? function() { return 0; } : t = n, t;
}
console.log("test6: " + typeof test6());

// Test 7: closure captures n instead of t
function test7() {
  let t, n = { x: 7 };
  return false ? function() { return n; } : t = n, t;
}
console.log("test7: " + typeof test7());
