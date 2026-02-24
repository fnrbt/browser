// Tier 2: Functional programming patterns
// Run: dotnet run --project js -- --run tests/compat/test_functional.js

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

function assertArrayEquals(actual, expected, msg) {
  if (actual.length !== expected.length) {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (length " + actual.length + " != " + expected.length + ")");
    return;
  }
  for (var i = 0; i < actual.length; i++) {
    if (actual[i] !== expected[i]) {
      failed = failed + 1;
      console.log("FAIL: " + msg + " (index " + i + ": " + actual[i] + " != " + expected[i] + ")");
      return;
    }
  }
  passed = passed + 1;
}

function assertDeepEquals(actual, expected, msg) {
  if (deepEqual(actual, expected)) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

// === Curry ===
function curry2(fn) {
  return function(a) {
    return function(b) {
      return fn(a, b);
    };
  };
}

function curry3(fn) {
  return function(a) {
    return function(b) {
      return function(c) {
        return fn(a, b, c);
      };
    };
  };
}

var add = curry2(function(a, b) { return a + b; });
assertEquals(add(3)(4), 7, "curry2 add");

var mul = curry2(function(a, b) { return a * b; });
var double = mul(2);
var triple = mul(3);
assertEquals(double(5), 10, "curried double");
assertEquals(triple(5), 15, "curried triple");

var addThree = curry3(function(a, b, c) { return a + b + c; });
assertEquals(addThree(1)(2)(3), 6, "curry3");

// === Compose and Pipe ===
function compose() {
  var fns = [];
  for (var i = 0; i < arguments.length; i++) {
    fns.push(arguments[i]);
  }
  return function(x) {
    var result = x;
    for (var i = fns.length - 1; i >= 0; i--) {
      result = fns[i](result);
    }
    return result;
  };
}

function pipe() {
  var fns = [];
  for (var i = 0; i < arguments.length; i++) {
    fns.push(arguments[i]);
  }
  return function(x) {
    var result = x;
    for (var i = 0; i < fns.length; i++) {
      result = fns[i](result);
    }
    return result;
  };
}

var inc = function(x) { return x + 1; };
var dbl = function(x) { return x * 2; };
var sqr = function(x) { return x * x; };

var composed = compose(sqr, dbl, inc);
assertEquals(composed(3), 64, "compose sqr(dbl(inc(3)))"); // inc(3)=4, dbl(4)=8, sqr(8)=64

var piped = pipe(inc, dbl, sqr);
assertEquals(piped(3), 64, "pipe inc->dbl->sqr(3)");

// pipe in different order
var piped2 = pipe(dbl, inc, sqr);
assertEquals(piped2(3), 49, "pipe dbl->inc->sqr(3)"); // dbl(3)=6, inc(6)=7, sqr(7)=49

// === Partial application ===
function partial(fn) {
  var outerArgs = [];
  for (var i = 1; i < arguments.length; i++) {
    outerArgs.push(arguments[i]);
  }
  return function() {
    var innerArgs = [];
    for (var j = 0; j < arguments.length; j++) {
      innerArgs.push(arguments[j]);
    }
    var allArgs = outerArgs.concat(innerArgs);
    return fn.apply(null, allArgs);
  };
}

function sum3(a, b, c) { return a + b + c; }
var sum3with10 = partial(sum3, 10);
assertEquals(sum3with10(20, 30), 60, "partial sum3 with 10");
var sum3with10and20 = partial(sum3, 10, 20);
assertEquals(sum3with10and20(30), 60, "partial sum3 with 10, 20");

// === Lazy evaluation with thunks ===
function lazy(fn) {
  var evaluated = false;
  var result;
  return {
    value: function() {
      if (!evaluated) {
        result = fn();
        evaluated = true;
      }
      return result;
    }
  };
}

var callCount = 0;
var expensive = lazy(function() {
  callCount = callCount + 1;
  return 42;
});

assertEquals(callCount, 0, "lazy not evaluated yet");
assertEquals(expensive.value(), 42, "lazy first call");
assertEquals(callCount, 1, "lazy evaluated once");
assertEquals(expensive.value(), 42, "lazy second call");
assertEquals(callCount, 1, "lazy still evaluated once");

// === Maybe monad-like ===
function Maybe(value) {
  return {
    value: value,
    isNothing: function() { return value === null || value === undefined; },
    map: function(fn) {
      if (value === null || value === undefined) return Maybe(null);
      return Maybe(fn(value));
    },
    flatMap: function(fn) {
      if (value === null || value === undefined) return Maybe(null);
      return fn(value);
    },
    getOrElse: function(defaultVal) {
      if (value === null || value === undefined) return defaultVal;
      return value;
    }
  };
}

assertEquals(Maybe(5).map(function(x) { return x * 2; }).value, 10, "Maybe map some");
assertEquals(Maybe(null).map(function(x) { return x * 2; }).value, null, "Maybe map nothing");
assertEquals(Maybe(null).getOrElse(42), 42, "Maybe getOrElse nothing");
assertEquals(Maybe(10).getOrElse(42), 10, "Maybe getOrElse some");

var result = Maybe(5)
  .map(function(x) { return x + 3; })
  .map(function(x) { return x * 2; })
  .value;
assertEquals(result, 16, "Maybe chain maps");

var flatResult = Maybe(5).flatMap(function(x) {
  if (x > 3) return Maybe(x * 10);
  return Maybe(null);
}).value;
assertEquals(flatResult, 50, "Maybe flatMap some");

var flatNone = Maybe(2).flatMap(function(x) {
  if (x > 3) return Maybe(x * 10);
  return Maybe(null);
}).value;
assertEquals(flatNone, null, "Maybe flatMap to nothing");

// === Result type ===
function Ok(value) {
  return { ok: true, value: value, error: null };
}

function Err(error) {
  return { ok: false, value: null, error: error };
}

function resultMap(result, fn) {
  if (result.ok) return Ok(fn(result.value));
  return result;
}

function resultFlatMap(result, fn) {
  if (result.ok) return fn(result.value);
  return result;
}

function safeDivide(a, b) {
  if (b === 0) return Err("division by zero");
  return Ok(a / b);
}

var r1 = safeDivide(10, 2);
assert(r1.ok, "safeDivide ok");
assertEquals(r1.value, 5, "safeDivide value");

var r2 = safeDivide(10, 0);
assert(!r2.ok, "safeDivide error");
assertEquals(r2.error, "division by zero", "safeDivide error msg");

var r3 = resultFlatMap(safeDivide(100, 5), function(v) {
  return safeDivide(v, 4);
});
assert(r3.ok, "chained divide ok");
assertEquals(r3.value, 5, "chained divide value");

var r4 = resultFlatMap(safeDivide(100, 0), function(v) {
  return safeDivide(v, 4);
});
assert(!r4.ok, "chained divide error propagates");

// === Memoization ===
function memoize(fn) {
  var cache = {};
  return function() {
    var key = "";
    for (var i = 0; i < arguments.length; i++) {
      if (i > 0) key = key + ",";
      key = key + arguments[i];
    }
    if (cache[key] !== undefined) {
      return cache[key];
    }
    var result = fn.apply(null, arguments);
    cache[key] = result;
    return result;
  };
}

var fibCalls = 0;
var memoFib = memoize(function(n) {
  fibCalls = fibCalls + 1;
  if (n <= 1) return n;
  return memoFib(n - 1) + memoFib(n - 2);
});

assertEquals(memoFib(10), 55, "memoized fib(10)");
var callsFor10 = fibCalls;
assertEquals(memoFib(10), 55, "memoized fib(10) cached");
assertEquals(fibCalls, callsFor10, "no additional calls for cached fib");

// === Function combinators ===
function once(fn) {
  var called = false;
  var result;
  return function() {
    if (!called) {
      called = true;
      result = fn.apply(null, arguments);
    }
    return result;
  };
}

var onceCount = 0;
var onceAdd = once(function(a, b) {
  onceCount = onceCount + 1;
  return a + b;
});

assertEquals(onceAdd(3, 4), 7, "once first call");
assertEquals(onceAdd(10, 20), 7, "once second call returns first result");
assertEquals(onceCount, 1, "once called once");

// negate combinator
function negate(fn) {
  return function() {
    return !fn.apply(null, arguments);
  };
}

var isEven = function(n) { return n % 2 === 0; };
var isOdd = negate(isEven);
assert(isOdd(3), "negate: 3 is odd");
assert(!isOdd(4), "negate: 4 is not odd");

// tap combinator (for side effects in pipeline)
function tap(fn) {
  return function(x) {
    fn(x);
    return x;
  };
}

var tapped = [];
var tapFn = tap(function(x) { tapped.push(x); });
assertEquals(tapFn(42), 42, "tap returns value");
assertEquals(tapped[0], 42, "tap side effect");

// === Transducers (map/filter as reducers) ===
function mapReducer(fn) {
  return function(reducer) {
    return function(acc, item) {
      return reducer(acc, fn(item));
    };
  };
}

function filterReducer(pred) {
  return function(reducer) {
    return function(acc, item) {
      if (pred(item)) return reducer(acc, item);
      return acc;
    };
  };
}

function composeTransducers(t1, t2) {
  return function(reducer) {
    return t1(t2(reducer));
  };
}

var pushReducer = function(acc, item) {
  acc.push(item);
  return acc;
};

var doubleXf = mapReducer(function(x) { return x * 2; });
var evenXf = filterReducer(function(x) { return x % 2 === 0; });
var xf = composeTransducers(evenXf, doubleXf);

var data = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
var transduced = data.reduce(xf(pushReducer), []);
assertArrayEquals(transduced, [4, 8, 12, 16, 20], "transducer filter-even then double");

// === Deep clone ===
function deepClone(obj) {
  if (obj === null || typeof obj !== "object") return obj;
  if (Array.isArray(obj)) {
    var arrCopy = [];
    for (var i = 0; i < obj.length; i++) {
      arrCopy.push(deepClone(obj[i]));
    }
    return arrCopy;
  }
  var copy = {};
  var keys = Object.keys(obj);
  for (var j = 0; j < keys.length; j++) {
    copy[keys[j]] = deepClone(obj[keys[j]]);
  }
  return copy;
}

var original = { a: 1, b: { c: 2, d: [3, 4, { e: 5 }] } };
var cloned = deepClone(original);
assertEquals(cloned.a, 1, "deep clone a");
assertEquals(cloned.b.c, 2, "deep clone b.c");
assertEquals(cloned.b.d[0], 3, "deep clone b.d[0]");
assertEquals(cloned.b.d[2].e, 5, "deep clone nested");

// Modify clone, original untouched
cloned.b.c = 99;
cloned.b.d[0] = 100;
assertEquals(original.b.c, 2, "deep clone isolation b.c");
assertEquals(original.b.d[0], 3, "deep clone isolation b.d[0]");

// === Deep equality ===
function deepEqual(a, b) {
  if (a === b) return true;
  if (a === null || b === null) return false;
  if (typeof a !== typeof b) return false;
  if (typeof a !== "object") return false;
  if (Array.isArray(a) !== Array.isArray(b)) return false;
  if (Array.isArray(a)) {
    if (a.length !== b.length) return false;
    for (var i = 0; i < a.length; i++) {
      if (!deepEqual(a[i], b[i])) return false;
    }
    return true;
  }
  var keysA = Object.keys(a);
  var keysB = Object.keys(b);
  if (keysA.length !== keysB.length) return false;
  for (var j = 0; j < keysA.length; j++) {
    if (!deepEqual(a[keysA[j]], b[keysA[j]])) return false;
  }
  return true;
}

assert(deepEqual(1, 1), "deepEqual numbers");
assert(!deepEqual(1, 2), "deepEqual different numbers");
assert(deepEqual("abc", "abc"), "deepEqual strings");
assert(deepEqual([1, 2, 3], [1, 2, 3]), "deepEqual arrays");
assert(!deepEqual([1, 2], [1, 2, 3]), "deepEqual arrays diff len");
assert(deepEqual({ a: 1, b: { c: 2 } }, { a: 1, b: { c: 2 } }), "deepEqual nested objects");
assert(!deepEqual({ a: 1 }, { a: 2 }), "deepEqual diff objects");
assert(deepEqual(null, null), "deepEqual nulls");
assert(!deepEqual(null, 1), "deepEqual null vs num");

// === Immutable update helpers ===
function setIn(obj, path, value) {
  if (path.length === 0) return value;
  var key = path[0];
  var rest = path.slice(1);
  var copy = {};
  var keys = Object.keys(obj);
  for (var i = 0; i < keys.length; i++) {
    copy[keys[i]] = obj[keys[i]];
  }
  copy[key] = rest.length === 0 ? value : setIn(obj[key] || {}, rest, value);
  return copy;
}

var state = { user: { name: "Alice", age: 30 }, items: [1, 2] };
var newState = setIn(state, ["user", "age"], 31);
assertEquals(newState.user.age, 31, "setIn updated");
assertEquals(state.user.age, 30, "setIn original preserved");
assertEquals(newState.user.name, "Alice", "setIn other fields preserved");

// === Zip ===
function zip(a, b) {
  var len = a.length < b.length ? a.length : b.length;
  var result = [];
  for (var i = 0; i < len; i++) {
    result.push([a[i], b[i]]);
  }
  return result;
}

var zipped = zip([1, 2, 3], ["a", "b", "c"]);
assertEquals(zipped.length, 3, "zip length");
assertEquals(zipped[0][0], 1, "zip [0][0]");
assertEquals(zipped[0][1], "a", "zip [0][1]");
assertEquals(zipped[2][0], 3, "zip [2][0]");

var zippedUneven = zip([1, 2], ["a", "b", "c"]);
assertEquals(zippedUneven.length, 2, "zip uneven length");

// === GroupBy ===
function groupBy(arr, fn) {
  var groups = {};
  for (var i = 0; i < arr.length; i++) {
    var key = fn(arr[i]);
    if (!groups[key]) groups[key] = [];
    groups[key].push(arr[i]);
  }
  return groups;
}

var people = [
  { name: "Alice", age: 30 },
  { name: "Bob", age: 25 },
  { name: "Charlie", age: 30 },
  { name: "Dave", age: 25 }
];
var byAge = groupBy(people, function(p) { return p.age; });
assertEquals(byAge["30"].length, 2, "groupBy age 30");
assertEquals(byAge["25"].length, 2, "groupBy age 25");
assertEquals(byAge["30"][0].name, "Alice", "groupBy first in 30");

// === Flatten ===
function flatten(arr) {
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    if (Array.isArray(arr[i])) {
      var inner = flatten(arr[i]);
      for (var j = 0; j < inner.length; j++) {
        result.push(inner[j]);
      }
    } else {
      result.push(arr[i]);
    }
  }
  return result;
}

assertArrayEquals(flatten([1, [2, 3], [4, [5, 6]]]), [1, 2, 3, 4, 5, 6], "flatten nested");
assertArrayEquals(flatten([1, 2, 3]), [1, 2, 3], "flatten already flat");
assertArrayEquals(flatten([]), [], "flatten empty");

// === Range generator ===
function range(start, end, step) {
  if (step === undefined) step = 1;
  var result = [];
  for (var i = start; i < end; i = i + step) {
    result.push(i);
  }
  return result;
}

assertArrayEquals(range(0, 5), [0, 1, 2, 3, 4], "range 0-5");
assertArrayEquals(range(1, 10, 2), [1, 3, 5, 7, 9], "range step 2");
assertArrayEquals(range(0, 0), [], "range empty");

// === Unfold ===
function unfold(fn, seed) {
  var result = [];
  var state = seed;
  while (true) {
    var pair = fn(state);
    if (pair === null) break;
    result.push(pair[0]);
    state = pair[1];
  }
  return result;
}

var fibs = unfold(function(s) {
  if (s[2] >= 10) return null;
  return [s[0], [s[1], s[0] + s[1], s[2] + 1]];
}, [0, 1, 0]);
assertArrayEquals(fibs, [0, 1, 1, 2, 3, 5, 8, 13, 21, 34], "unfold fibonacci");

// === Scan (like reduce but keeps intermediates) ===
function scan(arr, fn, init) {
  var result = [init];
  var acc = init;
  for (var i = 0; i < arr.length; i++) {
    acc = fn(acc, arr[i]);
    result.push(acc);
  }
  return result;
}

var sums = scan([1, 2, 3, 4, 5], function(a, b) { return a + b; }, 0);
assertArrayEquals(sums, [0, 1, 3, 6, 10, 15], "scan running sum");

// === Take/Drop ===
function take(arr, n) {
  return arr.slice(0, n);
}

function drop(arr, n) {
  return arr.slice(n);
}

function takeWhile(arr, pred) {
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    if (!pred(arr[i])) break;
    result.push(arr[i]);
  }
  return result;
}

assertArrayEquals(take([1, 2, 3, 4, 5], 3), [1, 2, 3], "take 3");
assertArrayEquals(drop([1, 2, 3, 4, 5], 2), [3, 4, 5], "drop 2");
assertArrayEquals(
  takeWhile([1, 2, 3, 4, 5], function(x) { return x < 4; }),
  [1, 2, 3],
  "takeWhile < 4"
);

// === Unique ===
function unique(arr) {
  var seen = {};
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    var key = "" + arr[i];
    if (!seen[key]) {
      seen[key] = true;
      result.push(arr[i]);
    }
  }
  return result;
}

assertArrayEquals(unique([1, 2, 2, 3, 3, 3, 4]), [1, 2, 3, 4], "unique");
assertArrayEquals(unique([1]), [1], "unique single");

// === Chunk ===
function chunk(arr, size) {
  var result = [];
  for (var i = 0; i < arr.length; i = i + size) {
    result.push(arr.slice(i, i + size));
  }
  return result;
}

var chunks = chunk([1, 2, 3, 4, 5, 6, 7], 3);
assertEquals(chunks.length, 3, "chunk count");
assertArrayEquals(chunks[0], [1, 2, 3], "chunk 0");
assertArrayEquals(chunks[1], [4, 5, 6], "chunk 1");
assertArrayEquals(chunks[2], [7], "chunk 2 (partial)");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
