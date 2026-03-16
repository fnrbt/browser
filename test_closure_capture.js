// Test: does closure capture of 't' break the assignment?

// Test 1: closure captures t, but closure is never called
function test1() {
  let t, n = { x: 1 };
  var fn = function() { return t; };  // captures t
  t = n;
  console.log("test1: " + typeof t + " x=" + t.x);
  return t;
}
console.log("test1 result: " + typeof test1());

// Test 2: closure captures t inside ternary
function test2() {
  let t, n = { x: 2 };
  return false ? (function() { return t; }) : t = n, t;
}
console.log("test2: " + typeof test2());

// Test 3: closure captures t inside unreachable ternary branch
function test3() {
  let t, n = { x: 3 };
  var l = [];
  return false ? (t = {}, l.forEach(function(e) { return t; })) : t = n, t;
}
console.log("test3: " + typeof test3());

// Test 4: EXACT pattern from rhC - closure captures t in ternary truthy
function test4() {
  let t, n = { x: 4 };
  var a = undefined, l = [], r = undefined, i = undefined, o = {};
  function rp(e) { return e; }
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) { rp(t, e, o, true); }), rp(t, n, o)) : t = n, typeof n === "object" && n, t;
}
console.log("test4: " + typeof test4());

// Test 5: Does boxing of 't' affect the return?
function test5() {
  let t = undefined;
  var n = { x: 5 };
  // Create a closure that captures t
  var fn = function() { return t; };
  // Now assign t via ternary
  false ? 0 : t = n;
  console.log("test5 t=" + typeof t + " fn()=" + typeof fn());
  return t;
}
console.log("test5 result: " + typeof test5());

// Test 6: Multiple closures capturing t
function test6() {
  let t;
  var n = { x: 6 };
  var fn1 = function() { return t; };
  var fn2 = function() { t = {}; };
  t = n;
  console.log("test6 t=" + typeof t + " fn1()=" + typeof fn1());
  return t;
}
console.log("test6 result: " + typeof test6());

// Test 7: The REAL difference - closure defined inside unreachable branch + return comma
function test7() {
  let t, n = { x: 7 };
  var l = 0;
  // The key: function literal inside first ternary operand, return comma at the end
  return l ? (t = {}, l && [].forEach(function(e) { t; })) : t = n, t;
}
console.log("test7: " + typeof test7());
