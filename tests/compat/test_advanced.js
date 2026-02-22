// Advanced JS compatibility tests - real-world patterns
var passed = 0;
var failed = 0;

function check(cond, msg) {
  if (cond) { passed = passed + 1; }
  else { failed = failed + 1; console.log("FAIL: " + msg); }
}

// === Immediately Invoked Function Expression (IIFE) ===
var iife = (function() {
  var private = 42;
  return { get: function() { return private; } };
})();
check(iife.get() === 42, "IIFE private state");

// === Module pattern ===
var mod = (function() {
  var items = [];
  return {
    add: function(x) { items.push(x); },
    count: function() { return items.length; },
    get: function(i) { return items[i]; }
  };
})();
mod.add("a"); mod.add("b"); mod.add("c");
check(mod.count() === 3, "module count");
check(mod.get(1) === "b", "module get");

// === Currying ===
function curry(fn) {
  return function(a) {
    return function(b) {
      return fn(a, b);
    };
  };
}
var add = curry(function(a, b) { return a + b; });
var mul = curry(function(a, b) { return a * b; });
check(add(3)(4) === 7, "curry add");
check(mul(3)(4) === 12, "curry mul");

// === Memoization ===
function memoize(fn) {
  var cache = {};
  return function(n) {
    if (cache[n] !== undefined) return cache[n];
    cache[n] = fn(n);
    return cache[n];
  };
}
var callCount = 0;
var memoFib = memoize(function(n) {
  callCount = callCount + 1;
  if (n <= 1) return n;
  return memoFib(n - 1) + memoFib(n - 2);
});
check(memoFib(10) === 55, "memoFib(10)");
var firstCount = callCount;
memoFib(10); // should use cache
check(callCount === firstCount, "memoize cache hit");

// === Array.sort ===
var nums = [5, 3, 8, 1, 9, 2, 7, 4, 6];
var sorted = nums.slice().sort(function(a, b) { return a - b; });
check(sorted[0] === 1, "sort[0]");
check(sorted[8] === 9, "sort[8]");
check(sorted.length === 9, "sort length");

// === Array.reverse ===
var rev = [1, 2, 3, 4, 5].reverse();
check(rev[0] === 5, "reverse[0]");
check(rev[4] === 1, "reverse[4]");

// === Array.join ===
check([1, 2, 3].join("-") === "1-2-3", "join");
check([1, 2, 3].join("") === "123", "join empty");
check([1, 2, 3].join() === "1,2,3", "join default");

// === Array.splice ===
var spl = [1, 2, 3, 4, 5];
var removed = spl.splice(1, 2);
check(spl.length === 3, "splice remaining length");
check(spl[0] === 1, "splice[0]");
check(spl[1] === 4, "splice[1]");
check(removed.length === 2, "splice removed length");
check(removed[0] === 2, "splice removed[0]");

// === Array.flat ===
var nested = [[1, 2], [3, 4], [5]];
var flat = nested.reduce(function(a, x) { return a.concat(x); }, []);
check(flat.length === 5, "manual flat length");
check(flat[2] === 3, "manual flat[2]");

// === String.split ===
var parts = "a,b,c,d".split(",");
check(parts.length === 4, "split length");
check(parts[0] === "a", "split[0]");
check(parts[3] === "d", "split[3]");

// === String.replace ===
check("hello world".replace("world", "JS") === "hello JS", "replace");

// === String.startsWith/endsWith ===
check("hello".startsWith("hel"), "startsWith true");
check(!"hello".startsWith("llo"), "startsWith false");
check("hello".endsWith("llo"), "endsWith true");
check(!"hello".endsWith("hel"), "endsWith false");

// === String.repeat ===
check("ab".repeat(3) === "ababab", "repeat");
check("x".repeat(0) === "", "repeat 0");

// === String.padStart/padEnd ===
check("5".padStart(3, "0") === "005", "padStart");
check("5".padEnd(3, "0") === "500", "padEnd");

// === Number methods ===
check(Number.isFinite(42), "isFinite 42");
check(!Number.isFinite(1/0), "isFinite Infinity");
check(Number.isNaN(NaN), "isNaN NaN");
check(!Number.isNaN(42), "isNaN 42");
check(Number.isInteger(42), "isInteger 42");
check(!Number.isInteger(42.5), "isInteger 42.5");
check(Number.parseInt("42") === 42, "parseInt");
check(Number.parseFloat("3.14") === 3.14, "parseFloat");

// === Math ===
check(Math.abs(-5) === 5, "Math.abs");
check(Math.max(1, 2, 3) === 3, "Math.max");
check(Math.min(1, 2, 3) === 1, "Math.min");
check(Math.floor(3.7) === 3, "Math.floor");
check(Math.ceil(3.2) === 4, "Math.ceil");
check(Math.round(3.5) === 4, "Math.round");
check(Math.pow(2, 10) === 1024, "Math.pow");
check(Math.sqrt(144) === 12, "Math.sqrt");

// === JSON ===
var jsonStr = JSON.stringify({a: 1, b: "hello", c: true});
check(typeof jsonStr === "string", "JSON.stringify type");
var parsed = JSON.parse(jsonStr);
check(parsed.a === 1, "JSON.parse a");
check(parsed.b === "hello", "JSON.parse b");
check(parsed.c === true, "JSON.parse c");

check(JSON.stringify([1, 2, 3]) === "[1,2,3]", "JSON.stringify array");
check(JSON.stringify(null) === "null", "JSON.stringify null");
check(JSON.stringify(42) === "42", "JSON.stringify number");
check(JSON.stringify("hello") === '"hello"', "JSON.stringify string");

// === Error objects ===
var err;
try { throw new Error("test message"); }
catch(e) { err = e; }
check(err.message === "test message", "Error message");

// === Switch statement ===
function gradeOf(score) {
  switch(true) {
    case score >= 90: return "A";
    case score >= 80: return "B";
    case score >= 70: return "C";
    default: return "F";
  }
}
check(gradeOf(95) === "A", "switch A");
check(gradeOf(85) === "B", "switch B");
check(gradeOf(75) === "C", "switch C");
check(gradeOf(65) === "F", "switch F");

// === for...in ===
var obj2 = {x: 1, y: 2, z: 3};
var keyList = [];
for (var k in obj2) {
  keyList.push(k);
}
check(keyList.length === 3, "for-in count");
check(keyList.indexOf("x") >= 0, "for-in has x");
check(keyList.indexOf("y") >= 0, "for-in has y");
check(keyList.indexOf("z") >= 0, "for-in has z");

// === Nested object access ===
var deep = { a: { b: { c: { d: 42 } } } };
check(deep.a.b.c.d === 42, "deep access");

// === Computed property access ===
var dyn = { foo: 1, bar: 2, baz: 3 };
var propName = "bar";
check(dyn[propName] === 2, "computed prop access");
check(dyn["foo"] === 1, "bracket string access");

// === Array.isArray ===
check(Array.isArray([1, 2, 3]), "isArray true");
check(!Array.isArray("hello"), "isArray string false");
check(!Array.isArray({length: 3}), "isArray obj false");

// === arguments-like patterns ===
function sum() {
  var args = Array.prototype.slice.call(arguments);
  return args.reduce(function(a, x) { return a + x; }, 0);
}
check(sum(1, 2, 3, 4, 5) === 15, "arguments sum");

// === Chained string operations ===
var result = "  Hello, World!  "
  .trim()
  .toLowerCase()
  .replace("world", "js")
  .split(", ");
check(result.length === 2, "chained string ops length");
check(result[0] === "hello", "chained string ops[0]");
check(result[1] === "js!", "chained string ops[1]");

// === Date basic ===
var now = Date.now();
check(typeof now === "number", "Date.now is number");
check(now > 0, "Date.now > 0");

// === Object.assign ===
var target = {a: 1, b: 2};
var source = {b: 3, c: 4};
var assigned = Object.assign(target, source);
check(assigned.a === 1, "assign a");
check(assigned.b === 3, "assign b override");
check(assigned.c === 4, "assign c");

// === Object.create ===
var proto = { greet: function() { return "hello from " + this.name; } };
var child = Object.create(proto);
child.name = "child";
check(child.greet() === "hello from child", "Object.create proto");

// === Array.from ===
var fromArr = Array.from("abc");
check(fromArr.length === 3, "Array.from length");
check(fromArr[0] === "a", "Array.from[0]");
check(fromArr[2] === "c", "Array.from[2]");

// === Template-like string building ===
function template(strings, name, age) {
  return strings[0] + name + strings[1] + age + strings[2];
}
var msg = template(["Hello, ", "! You are ", " years old."], "Alice", 30);
check(msg === "Hello, Alice! You are 30 years old.", "template strings");

// === Promise-like pattern (synchronous) ===
function FakePromise(executor) {
  var result = null;
  var callbacks = [];

  function resolve(val) {
    result = val;
    for (var i = 0; i < callbacks.length; i++) {
      callbacks[i](result);
    }
  }

  executor(resolve);

  this.then = function(cb) {
    if (result !== null) {
      cb(result);
    } else {
      callbacks.push(cb);
    }
    return this;
  };
}

var promiseResult = 0;
var p = new FakePromise(function(resolve) {
  resolve(42);
});
p.then(function(val) { promiseResult = val; });
check(promiseResult === 42, "FakePromise resolve");

// === Iterator-like pattern ===
function range(start, end) {
  var arr = [];
  for (var i = start; i < end; i++) {
    arr.push(i);
  }
  return arr;
}
var r = range(5, 10);
check(r.length === 5, "range length");
check(r[0] === 5, "range[0]");
check(r[4] === 9, "range[4]");

// === Event emitter pattern ===
function EventEmitter() {
  this.handlers = {};
}
EventEmitter.prototype = {
  on: function(event, handler) {
    if (!this.handlers[event]) this.handlers[event] = [];
    this.handlers[event].push(handler);
  },
  emit: function(event, data) {
    var h = this.handlers[event];
    if (h) {
      for (var i = 0; i < h.length; i++) {
        h[i](data);
      }
    }
  }
};

var emitter = new EventEmitter();
var emitLog = [];
emitter.on("data", function(d) { emitLog.push("a:" + d); });
emitter.on("data", function(d) { emitLog.push("b:" + d); });
emitter.emit("data", "hello");
check(emitLog.length === 2, "emitter handler count");
check(emitLog[0] === "a:hello", "emitter handler[0]");
check(emitLog[1] === "b:hello", "emitter handler[1]");

// === Linked list ===
function Node(val, next) { this.val = val; this.next = next; }
function listToArray(node) {
  var result = [];
  while (node !== null) {
    result.push(node.val);
    node = node.next;
  }
  return result;
}
var list = new Node(1, new Node(2, new Node(3, null)));
var listArr = listToArray(list);
check(listArr.length === 3, "linked list length");
check(listArr[0] === 1, "linked list[0]");
check(listArr[2] === 3, "linked list[2]");

// === Binary search ===
function binarySearch(arr, target) {
  var lo = 0, hi = arr.length - 1;
  while (lo <= hi) {
    var mid = Math.floor((lo + hi) / 2);
    if (arr[mid] === target) return mid;
    if (arr[mid] < target) lo = mid + 1;
    else hi = mid - 1;
  }
  return -1;
}
var searchArr = [2, 5, 8, 12, 16, 23, 38, 56, 72, 91];
check(binarySearch(searchArr, 23) === 5, "bsearch found");
check(binarySearch(searchArr, 50) === -1, "bsearch not found");

// === Quicksort ===
function quicksort(arr) {
  if (arr.length <= 1) return arr;
  var pivot = arr[0];
  var left = arr.slice(1).filter(function(x) { return x <= pivot; });
  var right = arr.slice(1).filter(function(x) { return x > pivot; });
  return quicksort(left).concat([pivot]).concat(quicksort(right));
}
var qs = quicksort([38, 27, 43, 3, 9, 82, 10]);
check(qs[0] === 3, "quicksort[0]");
check(qs[6] === 82, "quicksort[6]");
check(qs.length === 7, "quicksort length");

// === Map data structure simulation ===
function SimpleMap() {
  this.keys = [];
  this.values = [];
}
SimpleMap.prototype = {
  set: function(k, v) {
    var idx = this.keys.indexOf(k);
    if (idx >= 0) {
      this.values[idx] = v;
    } else {
      this.keys.push(k);
      this.values.push(v);
    }
  },
  get: function(k) {
    var idx = this.keys.indexOf(k);
    return idx >= 0 ? this.values[idx] : undefined;
  },
  has: function(k) {
    return this.keys.indexOf(k) >= 0;
  },
  size: function() { return this.keys.length; }
};

var m = new SimpleMap();
m.set("a", 1);
m.set("b", 2);
m.set("c", 3);
m.set("b", 99);
check(m.size() === 3, "SimpleMap size");
check(m.get("a") === 1, "SimpleMap get a");
check(m.get("b") === 99, "SimpleMap get b (overwritten)");
check(m.has("c"), "SimpleMap has c");
check(!m.has("d"), "SimpleMap !has d");

// === Recursive tree ===
function TreeNode(val, left, right) {
  this.val = val;
  this.left = left || null;
  this.right = right || null;
}
function treeSum(node) {
  if (node === null) return 0;
  return node.val + treeSum(node.left) + treeSum(node.right);
}
var tree = new TreeNode(1,
  new TreeNode(2, new TreeNode(4, null, null), new TreeNode(5, null, null)),
  new TreeNode(3, null, new TreeNode(6, null, null))
);
check(treeSum(tree) === 21, "tree sum");

function treeDepth(node) {
  if (node === null) return 0;
  return 1 + Math.max(treeDepth(node.left), treeDepth(node.right));
}
check(treeDepth(tree) === 3, "tree depth");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
