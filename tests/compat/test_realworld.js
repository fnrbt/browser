// Real-world JS patterns found in popular libraries
var passed = 0;
var failed = 0;

function check(cond, msg) {
  if (cond) { passed = passed + 1; }
  else { failed = failed + 1; console.log("FAIL: " + msg); }
}

// === Lodash-style identity and constant ===
function identity(value) { return value; }
function constant(value) { return function() { return value; }; }
check(identity(42) === 42, "identity");
check(constant(42)() === 42, "constant");

// === Lodash-style once ===
function once(fn) {
  var called = false;
  var result;
  return function() {
    if (!called) { called = true; result = fn(); }
    return result;
  };
}
var counter = 0;
var incOnce = once(function() { counter = counter + 1; return counter; });
check(incOnce() === 1, "once first call");
check(incOnce() === 1, "once second call");
check(counter === 1, "once side effect once");

// === Lodash-style flatten ===
function flatten(arr) {
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    if (Array.isArray(arr[i])) {
      var inner = arr[i];
      for (var j = 0; j < inner.length; j++) { result.push(inner[j]); }
    } else { result.push(arr[i]); }
  }
  return result;
}
var flat = flatten([1, [2, 3], 4, [5, 6]]);
check(flat.length === 6, "flatten length");
check(flat[0] === 1, "flatten[0]");
check(flat[2] === 3, "flatten[2]");
check(flat[5] === 6, "flatten[5]");

// === Lodash-style uniq ===
function uniq(arr) {
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    if (result.indexOf(arr[i]) === -1) { result.push(arr[i]); }
  }
  return result;
}
var u = uniq([1, 2, 3, 2, 1, 4, 3]);
check(u.length === 4, "uniq length");
check(u[0] === 1, "uniq[0]");
check(u[3] === 4, "uniq[3]");

// === Lodash-style groupBy ===
function groupBy(arr, fn) {
  var result = {};
  for (var i = 0; i < arr.length; i++) {
    var key = fn(arr[i]);
    if (!result[key]) result[key] = [];
    result[key].push(arr[i]);
  }
  return result;
}
var groups = groupBy([1, 2, 3, 4, 5, 6], function(n) { return n % 2 === 0 ? "even" : "odd"; });
check(groups.even.length === 3, "groupBy even length");
check(groups.odd.length === 3, "groupBy odd length");
check(groups.even[0] === 2, "groupBy even[0]");

// === Lodash-style zip ===
function zip(a, b) {
  var result = [];
  var len = a.length < b.length ? a.length : b.length;
  for (var i = 0; i < len; i++) { result.push([a[i], b[i]]); }
  return result;
}
var zipped = zip([1, 2, 3], ["a", "b", "c"]);
check(zipped.length === 3, "zip length");
check(zipped[0][0] === 1, "zip[0][0]");
check(zipped[0][1] === "a", "zip[0][1]");
check(zipped[2][0] === 3, "zip[2][0]");

// === State machine ===
function StateMachine(initial) {
  this.state = initial;
  this.transitions = {};
}
StateMachine.prototype = {
  addTransition: function(from, event, to) {
    if (!this.transitions[from]) this.transitions[from] = {};
    this.transitions[from][event] = to;
  },
  dispatch: function(event) {
    var t = this.transitions[this.state];
    if (t && t[event]) { this.state = t[event]; return true; }
    return false;
  }
};
var sm = new StateMachine("idle");
sm.addTransition("idle", "start", "running");
sm.addTransition("running", "pause", "paused");
sm.addTransition("paused", "resume", "running");
sm.addTransition("running", "stop", "idle");
check(sm.state === "idle", "sm initial state");
sm.dispatch("start");
check(sm.state === "running", "sm after start");
sm.dispatch("pause");
check(sm.state === "paused", "sm after pause");
sm.dispatch("resume");
check(sm.state === "running", "sm after resume");
sm.dispatch("stop");
check(sm.state === "idle", "sm after stop");

// === Pipeline/compose pattern ===
function pipe() {
  var fns = Array.prototype.slice.call(arguments);
  return function(x) {
    var result = x;
    for (var i = 0; i < fns.length; i++) { result = fns[i](result); }
    return result;
  };
}
var transform = pipe(
  function(x) { return x * 2; },
  function(x) { return x + 10; },
  function(x) { return x * 3; }
);
check(transform(5) === 60, "pipe transform");

// === Deep clone ===
function deepClone(obj) {
  if (obj === null || typeof obj !== "object") return obj;
  if (Array.isArray(obj)) {
    var arr = [];
    for (var i = 0; i < obj.length; i++) { arr.push(deepClone(obj[i])); }
    return arr;
  }
  var clone = {};
  var keys = Object.keys(obj);
  for (var j = 0; j < keys.length; j++) { clone[keys[j]] = deepClone(obj[keys[j]]); }
  return clone;
}
var original = { a: 1, b: [2, 3], c: { d: 4 } };
var cloned = deepClone(original);
check(cloned.a === 1, "clone a");
check(cloned.b[0] === 2, "clone b[0]");
check(cloned.b[1] === 3, "clone b[1]");
check(cloned.c.d === 4, "clone c.d");
cloned.a = 99;
check(original.a === 1, "clone independence a");

// === String interning / dedup ===
var strings = ["hello", "world", "hello", "test", "world"];
var unique = [];
for (var i = 0; i < strings.length; i++) {
  if (unique.indexOf(strings[i]) === -1) { unique.push(strings[i]); }
}
check(unique.length === 3, "string dedup length");
check(unique[0] === "hello", "string dedup[0]");

// === Fibonacci with closure (generator-like) ===
function fibGenerator() {
  var a = 0, b = 1;
  return {
    next: function() {
      var val = a;
      var temp = a + b;
      a = b;
      b = temp;
      return val;
    }
  };
}
var gen = fibGenerator();
check(gen.next() === 0, "fibGen 0");
check(gen.next() === 1, "fibGen 1");
check(gen.next() === 1, "fibGen 2");
check(gen.next() === 2, "fibGen 3");
check(gen.next() === 3, "fibGen 4");
check(gen.next() === 5, "fibGen 5");
check(gen.next() === 8, "fibGen 6");

// === Matrix operations ===
function matMul(a, b) {
  var rows = a.length;
  var cols = b[0].length;
  var n = a[0].length;
  var result = [];
  for (var i = 0; i < rows; i++) {
    result.push([]);
    for (var j = 0; j < cols; j++) {
      var sum = 0;
      for (var k = 0; k < n; k++) { sum = sum + a[i][k] * b[k][j]; }
      result[i].push(sum);
    }
  }
  return result;
}
var m1 = [[1, 2], [3, 4]];
var m2 = [[5, 6], [7, 8]];
var mr = matMul(m1, m2);
check(mr[0][0] === 19, "matMul[0][0]");
check(mr[0][1] === 22, "matMul[0][1]");
check(mr[1][0] === 43, "matMul[1][0]");
check(mr[1][1] === 50, "matMul[1][1]");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
