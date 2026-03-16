function M(e) { return null !== e && "object" == typeof e; }
function rp(e, t, n) { return e; }

// B works: no inline function
function testB() {
  let t, n = { x: 1 };
  var l = [], r = undefined, i = undefined;
  return undefined ? t = undefined : l.length || r || i ? (t = {}, rp(t, n, {})) : t = n, t;
}
console.log("B: " + typeof testB());

// C1: add inline function but DON'T call it
function testC1() {
  let t, n = { x: 2 };
  var l = [], r = undefined, i = undefined;
  return undefined ? t = undefined : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) {}), rp(t, n, {})) : t = n, t;
}
console.log("C1: " + typeof testC1());

// C2: even simpler - just an unused inline function
function testC2() {
  let t, n = { x: 3 };
  return false ? (t = {}, function(){}) : t = n, t;
}
console.log("C2: " + typeof testC2());

// C3: inline function in ternary truthy, not called
function testC3() {
  let t, n = { x: 4 };
  return false ? (function(){}, t = {}) : t = n, t;
}
console.log("C3: " + typeof testC3());

// C4: simplest possible - comma operator with function
function testC4() {
  let t, n = { x: 5 };
  return false ? function(){} : t = n, t;
}
console.log("C4: " + typeof testC4());

// C5: same without function
function testC5() {
  let t, n = { x: 6 };
  return false ? 0 : t = n, t;
}
console.log("C5: " + typeof testC5());

// C6: ternary with two alternatives, one with function
function testC6() {
  let t, n = { x: 7 };
  var l = 0;
  return l ? (t = {}, l && function(){}) : t = n, t;
}
console.log("C6: " + typeof testC6());
