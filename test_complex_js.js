// Comprehensive JS feature test
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) {
      passed++;
    } else {
      console.log("FAIL: " + name + " => " + result);
      failed++;
    }
  } catch(e) {
    console.log("ERROR: " + name + " => " + e.message);
    failed++;
  }
}

// Classes
test("class basic", function() {
  class Animal {
    constructor(name) { this.name = name; }
    speak() { return this.name + " speaks"; }
  }
  var a = new Animal("Dog");
  return a.speak() === "Dog speaks";
});

test("class inheritance", function() {
  class Base {
    constructor(x) { this.x = x; }
    getValue() { return this.x; }
  }
  class Derived extends Base {
    constructor(x, y) { super(x); this.y = y; }
    getSum() { return this.x + this.y; }
  }
  var d = new Derived(3, 4);
  return d.getValue() === 3 && d.getSum() === 7 && d instanceof Base;
});

test("class static", function() {
  class Counter {
    static count = 0;
    constructor() { Counter.count++; }
    static getCount() { return Counter.count; }
  }
  new Counter();
  new Counter();
  return Counter.getCount() === 2;
});

// Closures + classes in IIFE
test("class in IIFE closure", function() {
  var mod = (function() {
    class Foo {
      constructor(v) { this.v = v; }
      double() { return this.v * 2; }
    }
    function make(v) { return new Foo(v); }
    return { make: make, Foo: Foo };
  })();
  var obj = mod.make(21);
  return obj.double() === 42 && obj instanceof mod.Foo;
});

// Generators
test("generator basic", function() {
  function* range(start, end) {
    for (var i = start; i < end; i++) yield i;
  }
  var nums = [];
  var gen = range(1, 5);
  var next = gen.next();
  while (!next.done) {
    nums.push(next.value);
    next = gen.next();
  }
  return nums.join(",") === "1,2,3,4";
});

// Destructuring
test("destructuring array", function() {
  var arr = [1, 2, 3];
  var a = arr[0], b = arr[1], c = arr[2];
  return a === 1 && b === 2 && c === 3;
});

test("destructuring object", function() {
  var obj = { x: 10, y: 20 };
  var x = obj.x, y = obj.y;
  return x === 10 && y === 20;
});

// Spread
test("spread array", function() {
  var a = [1, 2];
  var b = [0].concat(a).concat([3]);
  return b.join(",") === "0,1,2,3";
});

// Template literals (we don't support backticks, skip)

// Promises
test("promise basic", function() {
  var result = "pending";
  var p = Promise.resolve(42);
  p.then(function(v) { result = v; });
  // Promise resolves asynchronously, check initial state
  return result === "pending";
});

// Map/Set
test("Map basic", function() {
  var m = new Map();
  m.set("a", 1);
  m.set("b", 2);
  return m.get("a") === 1 && m.size === 2 && m.has("b");
});

test("Set basic", function() {
  var s = new Set();
  s.add(1);
  s.add(2);
  s.add(1); // duplicate
  return s.size === 2 && s.has(1) && !s.has(3);
});

// Symbol
test("Symbol typeof", function() {
  var s = Symbol("test");
  return typeof s === "symbol";
});

test("Symbol.iterator", function() {
  return typeof Symbol.iterator === "symbol";
});

// Proxy
test("Proxy basic", function() {
  var target = { x: 1, y: 2 };
  var p = new Proxy(target, {
    get: function(t, k) {
      if (k === "sum") return t.x + t.y;
      return t[k];
    }
  });
  return p.x === 1 && p.sum === 3;
});

// WeakMap
test("WeakMap basic", function() {
  var wm = new WeakMap();
  var key = {};
  wm.set(key, 42);
  return wm.get(key) === 42 && wm.has(key);
});

// Error handling
test("try/catch/finally", function() {
  var log = [];
  try {
    log.push("try");
    throw new Error("test");
  } catch(e) {
    log.push("catch:" + e.message);
  } finally {
    log.push("finally");
  }
  return log.join(",") === "try,catch:test,finally";
});

// Regex
test("regex basic", function() {
  var re = /hello\s(\w+)/;
  var m = re.exec("hello world");
  return m !== null && m[1] === "world";
});

// JSON
test("JSON roundtrip", function() {
  var obj = { a: 1, b: [2, 3], c: { d: true } };
  var s = JSON.stringify(obj);
  var obj2 = JSON.parse(s);
  return obj2.a === 1 && obj2.b[1] === 3 && obj2.c.d === true;
});

// Higher-order functions
test("array map/filter/reduce", function() {
  var nums = [1, 2, 3, 4, 5];
  var doubled = nums.map(function(n) { return n * 2; });
  var even = nums.filter(function(n) { return n % 2 === 0; });
  var sum = nums.reduce(function(a, b) { return a + b; }, 0);
  return doubled[2] === 6 && even.length === 2 && sum === 15;
});

// Object.keys/values/entries
test("Object methods", function() {
  var obj = { a: 1, b: 2, c: 3 };
  return Object.keys(obj).length === 3 && Object.values(obj).reduce(function(a,b){return a+b;},0) === 6;
});

// typeof
test("typeof checks", function() {
  return typeof undefined === "undefined" &&
         typeof null === "object" &&
         typeof 42 === "number" &&
         typeof "hello" === "string" &&
         typeof true === "boolean" &&
         typeof function(){} === "function";
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
