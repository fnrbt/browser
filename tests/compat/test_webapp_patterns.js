// Test patterns that appear in real web applications and frameworks.
// Each test prints PASS/FAIL and a description. Final line is summary.

var passed = 0;
var failed = 0;
var failures = [];

function assert(name, actual, expected) {
  if (actual === expected) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    failures.push(name + ": expected " + expected + ", got " + actual);
  }
}

// ============================================================================
// 1. CLOSURE PATTERNS — shared mutable state, callbacks, module pattern
// ============================================================================

// 1a. Module pattern: IIFE returning object of closures sharing private state
var counter = (function() {
  var count = 0;
  return {
    inc: function() { count = count + 1; },
    dec: function() { count = count - 1; },
    get: function() { return count; }
  };
})();
counter.inc();
counter.inc();
counter.inc();
counter.dec();
assert("module pattern get", counter.get(), 2);

// 1b. Closure in forEach callback mutating outer variable
var sum = 0;
[10, 20, 30].forEach(function(x) { sum = sum + x; });
assert("forEach closure mutate", sum, 60);

// 1c. Closure in map capturing index
var items = ["a", "b", "c"];
var indexed = items.map(function(item, i) { return i + ":" + item; });
assert("map closure index", indexed.join(","), "0:a,1:b,2:c");

// 1d. Closure in filter with external threshold
var threshold = 5;
var big = [1, 3, 5, 7, 9].filter(function(x) { return x > threshold; });
assert("filter closure capture", big.join(","), "7,9");

// 1e. Closure in reduce accumulating
var words = ["hello", "world"];
var sentence = words.reduce(function(acc, w) { return acc + " " + w; });
assert("reduce closure", sentence, "hello world");

// 1f. Multiple closures sharing same mutable variable (the bug we just fixed)
function makeGetSet() {
  var val = 0;
  var setter = function(v) { val = v; };
  var getter = function() { return val; };
  return { set: setter, get: getter };
}
var gs = makeGetSet();
gs.set(42);
assert("shared mutable closure", gs.get(), 42);

// 1g. Closure over loop variable (classic JS gotcha with var)
var funcs = [];
for (var i = 0; i < 5; i++) {
  (function(j) {
    funcs.push(function() { return j; });
  })(i);
}
assert("closure over loop var IIFE", funcs[0]() + "," + funcs[2]() + "," + funcs[4](), "0,2,4");

// 1h. Nested closures — closure returning closure
function adder(x) {
  return function(y) {
    return x + y;
  };
}
var add5 = adder(5);
var add10 = adder(10);
assert("nested closure adder", add5(3) + "," + add10(3), "8,13");

// 1i. Event emitter pattern (closures stored in array, called later)
function EventEmitter() {
  this.handlers = [];
}
EventEmitter.prototype.on = function(fn) { this.handlers.push(fn); };
EventEmitter.prototype.emit = function(data) {
  for (var i = 0; i < this.handlers.length; i++) {
    this.handlers[i](data);
  }
};
var em = new EventEmitter();
var log = [];
em.on(function(d) { log.push("a:" + d); });
em.on(function(d) { log.push("b:" + d); });
em.emit("hi");
assert("event emitter", log.join(","), "a:hi,b:hi");

// 1j. once() pattern — common in Node.js and libraries
function once(fn) {
  var called = false;
  var result;
  return function() {
    if (!called) {
      called = true;
      result = fn.apply(this, arguments);
    }
    return result;
  };
}
var initCount = 0;
var init = once(function() { initCount = initCount + 1; return "done"; });
assert("once first call", init(), "done");
assert("once second call", init(), "done");
assert("once call count", initCount, 1);

// ============================================================================
// 2. PROTOTYPE CHAIN & this BINDING
// ============================================================================

// 2a. Constructor with methods on prototype
function Animal(name) {
  this.name = name;
}
Animal.prototype.speak = function() {
  return this.name + " speaks";
};
var dog = new Animal("Rex");
assert("proto method", dog.speak(), "Rex speaks");

// 2b. Inheritance via Object.create
function Dog(name, breed) {
  Animal.call(this, name);
  this.breed = breed;
}
Dog.prototype = Object.create(Animal.prototype);
Dog.prototype.constructor = Dog;
Dog.prototype.info = function() {
  return this.name + " (" + this.breed + ")";
};
var rex = new Dog("Rex", "Lab");
assert("proto inherit", rex.info(), "Rex (Lab)");
assert("proto inherit speak", rex.speak(), "Rex speaks");
assert("instanceof base", rex instanceof Animal, true);
assert("instanceof derived", rex instanceof Dog, true);

// 2c. Method calling another method via this
function Calculator() {
  this.value = 0;
}
Calculator.prototype.add = function(n) { this.value = this.value + n; return this; };
Calculator.prototype.mul = function(n) { this.value = this.value * n; return this; };
Calculator.prototype.result = function() { return this.value; };
var calc = new Calculator();
assert("method chain this", calc.add(5).mul(3).add(1).result(), 16);

// 2d. this in nested function (classic bug — inner function loses this)
function Outer() {
  this.x = 10;
}
Outer.prototype.run = function() {
  var self = this;
  function inner() {
    return self.x;
  }
  return inner();
};
var out = new Outer();
assert("self pattern", out.run(), 10);

// 2e. Method extraction — this becomes undefined/global
function Obj() { this.v = 99; }
Obj.prototype.getV = function() { return this.v; };
var o = new Obj();
var direct = o.getV();
assert("direct method call", direct, 99);

// 2f. bind preserves this
function Timer(name) { this.name = name; }
Timer.prototype.getName = function() { return this.name; };
var t = new Timer("t1");
var bound = t.getName.bind(t);
assert("bind this", bound(), "t1");

// 2g. call/apply with explicit this
function greet(greeting) {
  return greeting + " " + this.name;
}
var person = { name: "Alice" };
assert("call this", greet.call(person, "Hello"), "Hello Alice");
assert("apply this", greet.apply(person, ["Hi"]), "Hi Alice");

// 2h. hasOwnProperty vs prototype properties
function Base() {}
Base.prototype.shared = true;
function Child() { this.own = true; }
Child.prototype = Object.create(Base.prototype);
var ch = new Child();
assert("hasOwn own", ch.hasOwnProperty("own"), true);
assert("hasOwn proto", ch.hasOwnProperty("shared"), false);
assert("in own", "own" in ch, true);
assert("in proto", "shared" in ch, true);

// ============================================================================
// 3. STRING & ARRAY INTEROP — DOM manipulation patterns
// ============================================================================

// 3a. split + map + join (URL parsing, CSS class manipulation)
var url = "a=1&b=2&c=3";
var params = {};
url.split("&").forEach(function(pair) {
  var kv = pair.split("=");
  params[kv[0]] = kv[1];
});
assert("url parse a", params.a, "1");
assert("url parse c", params.c, "3");

// 3b. CSS class list pattern
var classes = "btn btn-primary active";
var classArr = classes.split(" ");
var hasActive = classArr.indexOf("active") >= 0;
assert("class list check", hasActive, true);
var filtered = classArr.filter(function(c) { return c !== "active"; });
assert("class list remove", filtered.join(" "), "btn btn-primary");

// 3c. Template building (innerHTML patterns)
function tag(name, content) {
  return "<" + name + ">" + content + "</" + name + ">";
}
assert("tag builder", tag("b", tag("i", "hello")), "<b><i>hello</i></b>");

// 3d. JSON round-trip with manipulation
var data = JSON.parse('{"name":"Alice","age":30,"scores":[90,85,92]}');
data.age = data.age + 1;
data.scores.push(88);
var json = JSON.stringify(data);
var reparsed = JSON.parse(json);
assert("json roundtrip name", reparsed.name, "Alice");
assert("json roundtrip age", reparsed.age, 31);
assert("json roundtrip scores", reparsed.scores.length, 4);

// 3e. String search and manipulation
var text = "The quick brown fox jumps over the lazy dog";
assert("indexOf found", text.indexOf("fox") >= 0, true);
assert("indexOf missing", text.indexOf("cat"), -1);
assert("substring", text.substring(4, 9), "quick");
assert("slice negative", text.slice(-3), "dog");

// 3f. Array-like iteration (arguments pattern)
function sumArgs() {
  var s = 0;
  for (var i = 0; i < arguments.length; i++) {
    s = s + arguments[i];
  }
  return s;
}
assert("arguments sum", sumArgs(1, 2, 3, 4, 5), 15);

// 3g. Array methods chain
var nums = [5, 3, 8, 1, 9, 2, 7];
var topThree = nums.filter(function(n) { return n > 4; }).sort(function(a, b) { return b - a; }).slice(0, 3);
assert("chain filter sort slice", topThree.join(","), "9,8,7");

// ============================================================================
// 4. DYNAMIC PROPERTY ACCESS — framework patterns
// ============================================================================

// 4a. Dynamic property read/write
var config = {};
var keys = ["host", "port", "debug"];
var vals = ["localhost", "8080", "true"];
for (var i = 0; i < keys.length; i++) {
  config[keys[i]] = vals[i];
}
assert("dynamic props", config.host + ":" + config.port, "localhost:8080");

// 4b. Object.keys iteration pattern
var obj2 = { x: 1, y: 2, z: 3 };
var keySum = 0;
Object.keys(obj2).forEach(function(k) { keySum = keySum + obj2[k]; });
assert("Object.keys forEach", keySum, 6);

// 4c. Object.assign (shallow clone/merge)
var defaults = { color: "red", size: 10 };
var overrides = { size: 20, weight: 5 };
var merged = Object.assign({}, defaults);
merged = Object.assign(merged, overrides);
assert("assign merge color", merged.color, "red");
assert("assign merge size", merged.size, 20);
assert("assign merge weight", merged.weight, 5);

// 4d. Property existence check patterns
var maybe = { a: 1, c: null };
maybe.b = undefined; // set explicitly so it exists
assert("prop undefined", maybe.b === undefined, true);
assert("prop null", maybe.c === null, true);
assert("prop missing", maybe.d === undefined, true);
assert("in undef", "b" in maybe, true);
assert("in missing", "d" in maybe, false);

// 4e. Computed property access for dispatch table
var ops = {
  add: function(a, b) { return a + b; },
  sub: function(a, b) { return a - b; },
  mul: function(a, b) { return a * b; }
};
function calc2(op, a, b) { return ops[op](a, b); }
assert("dispatch table", calc2("add", 3, 4) + "," + calc2("mul", 3, 4), "7,12");

// 4f. for-in with hasOwnProperty guard (jQuery/underscore pattern)
function Base2() {}
Base2.prototype.inherited = true;
var obj3 = new Base2();
obj3.own1 = 1;
obj3.own2 = 2;
var ownKeys = [];
for (var k in obj3) {
  if (obj3.hasOwnProperty(k)) {
    ownKeys.push(k);
  }
}
ownKeys.sort();
assert("for-in hasOwn guard", ownKeys.join(","), "own1,own2");

// ============================================================================
// 5. ERROR HANDLING — production app patterns
// ============================================================================

// 5a. try/catch basic
var err1;
try {
  var x = null;
  x.toString();
} catch (e) {
  err1 = e instanceof TypeError;
}
assert("null TypeError", err1, true);

// 5b. try/catch with specific error types
var parseOk = false;
try {
  var parsed = JSON.parse('{"a":1}');
  parseOk = parsed.a === 1;
} catch(e) { parseOk = false; }
assert("json parse valid", parseOk, true);

// Note: JSON.parse error handling for invalid input tested separately
// (depends on JSON.parse throwing on bad input which may not be implemented)

// 5c. Error propagation through call stack
function inner2() { throw new Error("boom"); }
function middle() { return inner2(); }
function outer2() {
  try {
    return middle();
  } catch (e) {
    return e.message;
  }
}
assert("error propagation", outer2(), "boom");

// 5d. Custom error-like objects
function AppError(code, msg) {
  this.code = code;
  this.message = msg;
}
AppError.prototype = Object.create(Error.prototype);
try {
  throw new AppError(404, "Not found");
} catch (e) {
  assert("custom error code", e.code, 404);
  assert("custom error msg", e.message, "Not found");
}

// ============================================================================
// 6. REAL FRAMEWORK PATTERNS
// ============================================================================

// 6a. Observable/reactive pattern (simplified)
function Observable(val) {
  this._val = val;
  this._subs = [];
}
Observable.prototype.get = function() { return this._val; };
Observable.prototype.set = function(v) {
  this._val = v;
  for (var i = 0; i < this._subs.length; i++) {
    this._subs[i](v);
  }
};
Observable.prototype.subscribe = function(fn) { this._subs.push(fn); };
var obs = new Observable(0);
var updates = [];
obs.subscribe(function(v) { updates.push(v); });
obs.set(1);
obs.set(2);
obs.set(3);
assert("observable updates", updates.join(","), "1,2,3");
assert("observable current", obs.get(), 3);

// 6b. Simple state machine
function StateMachine(initial) {
  this.state = initial;
  this.transitions = {};
}
StateMachine.prototype.addTransition = function(from, event, to) {
  if (!this.transitions[from]) this.transitions[from] = {};
  this.transitions[from][event] = to;
};
StateMachine.prototype.send = function(event) {
  var next = this.transitions[this.state];
  if (next && next[event]) {
    this.state = next[event];
  }
};
var sm = new StateMachine("idle");
sm.addTransition("idle", "start", "running");
sm.addTransition("running", "pause", "paused");
sm.addTransition("paused", "resume", "running");
sm.addTransition("running", "stop", "idle");
sm.send("start");
assert("sm start", sm.state, "running");
sm.send("pause");
assert("sm pause", sm.state, "paused");
sm.send("resume");
sm.send("stop");
assert("sm stop", sm.state, "idle");

// 6c. Simple virtual DOM diff pattern
function createElement(tag, props, children) {
  return { tag: tag, props: props || {}, children: children || [] };
}
function renderToString(vdom) {
  var s = "<" + vdom.tag;
  var propKeys = Object.keys(vdom.props);
  for (var i = 0; i < propKeys.length; i++) {
    s = s + " " + propKeys[i] + '="' + vdom.props[propKeys[i]] + '"';
  }
  s = s + ">";
  for (var j = 0; j < vdom.children.length; j++) {
    var ch = vdom.children[j];
    if (typeof ch === "string") {
      s = s + ch;
    } else {
      s = s + renderToString(ch);
    }
  }
  s = s + "</" + vdom.tag + ">";
  return s;
}
var vdom = createElement("div", { id: "app" }, [
  createElement("h1", {}, ["Hello"]),
  createElement("p", { cls: "text" }, ["World"])
]);
assert("vdom render", renderToString(vdom), '<div id="app"><h1>Hello</h1><p cls="text">World</p></div>');

// 6d. Memoization pattern (caching expensive computations)
function memoize(fn) {
  var cache = {};
  return function(arg) {
    var key = String(arg);
    if (cache.hasOwnProperty(key)) {
      return cache[key];
    }
    var result = fn(arg);
    cache[key] = result;
    return result;
  };
}
var callCount = 0;
var fib = memoize(function(n) {
  callCount = callCount + 1;
  if (n <= 1) return n;
  return fib(n - 1) + fib(n - 2);
});
assert("memoize fib(10)", fib(10), 55);
var firstCallCount = callCount;
fib(10); // should hit cache
assert("memoize cached", callCount, firstCallCount);

// 6e. Promise-like deferred pattern (synchronous mock)
function Deferred() {
  this._resolved = false;
  this._value = undefined;
  this._callbacks = [];
}
Deferred.prototype.resolve = function(val) {
  this._resolved = true;
  this._value = val;
  for (var i = 0; i < this._callbacks.length; i++) {
    this._callbacks[i](val);
  }
};
Deferred.prototype.then = function(fn) {
  var next = new Deferred();
  var callback = function(val) {
    next.resolve(fn(val));
  };
  if (this._resolved) {
    callback(this._value);
  } else {
    this._callbacks.push(callback);
  }
  return next;
};
var d = new Deferred();
var results = [];
d.then(function(v) { results.push(v * 2); return v * 2; })
 .then(function(v) { results.push(v + 1); return v + 1; });
d.resolve(5);
assert("deferred chain", results.join(","), "10,11");

// 6f. Middleware/pipeline pattern (Express-like)
function Pipeline() {
  this.middlewares = [];
}
Pipeline.prototype.use = function(fn) { this.middlewares.push(fn); };
Pipeline.prototype.run = function(ctx) {
  var idx = 0;
  var self = this;
  function next() {
    if (idx < self.middlewares.length) {
      var mw = self.middlewares[idx];
      idx = idx + 1;
      mw(ctx, next);
    }
  }
  next();
  return ctx;
};
var pipe = new Pipeline();
pipe.use(function(ctx, next) { ctx.log.push("a"); next(); });
pipe.use(function(ctx, next) { ctx.log.push("b"); next(); });
pipe.use(function(ctx, next) { ctx.log.push("c"); next(); });
var pctx = pipe.run({ log: [] });
assert("middleware pipeline", pctx.log.join(","), "a,b,c");

// 6g. Pub/sub with topics
function PubSub() {
  this.topics = {};
}
PubSub.prototype.subscribe = function(topic, fn) {
  if (!this.topics[topic]) this.topics[topic] = [];
  this.topics[topic].push(fn);
};
PubSub.prototype.publish = function(topic, data) {
  var subs = this.topics[topic];
  if (subs) {
    for (var i = 0; i < subs.length; i++) {
      subs[i](data);
    }
  }
};
var ps = new PubSub();
var psLog = [];
ps.subscribe("click", function(d) { psLog.push("h1:" + d); });
ps.subscribe("click", function(d) { psLog.push("h2:" + d); });
ps.subscribe("hover", function(d) { psLog.push("h3:" + d); });
ps.publish("click", "btn");
ps.publish("hover", "div");
assert("pubsub", psLog.join(","), "h1:btn,h2:btn,h3:div");

// ============================================================================
// 7. DATA STRUCTURE PATTERNS
// ============================================================================

// 7a. Linked list
function ListNode(val, next) {
  this.val = val;
  this.next = next || null;
}
function listToArray(head) {
  var arr = [];
  var cur = head;
  while (cur !== null) {
    arr.push(cur.val);
    cur = cur.next;
  }
  return arr;
}
var list = new ListNode(1, new ListNode(2, new ListNode(3)));
assert("linked list", listToArray(list).join(","), "1,2,3");

// 7b. Stack implemented with array
function Stack() { this.items = []; }
Stack.prototype.push = function(v) { this.items.push(v); };
Stack.prototype.pop = function() { return this.items.pop(); };
Stack.prototype.peek = function() { return this.items[this.items.length - 1]; };
Stack.prototype.size = function() { return this.items.length; };
var stk = new Stack();
stk.push(10); stk.push(20); stk.push(30);
assert("stack peek", stk.peek(), 30);
assert("stack pop", stk.pop(), 30);
assert("stack size", stk.size(), 2);

// 7c. Queue implemented with array
function Queue() { this.items = []; }
Queue.prototype.enqueue = function(v) { this.items.push(v); };
Queue.prototype.dequeue = function() { return this.items.shift(); };
Queue.prototype.size = function() { return this.items.length; };
var q = new Queue();
q.enqueue("a"); q.enqueue("b"); q.enqueue("c");
assert("queue dequeue", q.dequeue(), "a");
assert("queue dequeue 2", q.dequeue(), "b");
assert("queue size", q.size(), 1);

// 7d. Simple hash map with collision handling via chaining
function HashMap(size) {
  this.buckets = new Array(size);
  for (var i = 0; i < size; i++) this.buckets[i] = [];
  this.size = size;
}
HashMap.prototype._hash = function(key) {
  var h = 0;
  var s = String(key);
  for (var i = 0; i < s.length; i++) {
    h = (h * 31 + s.charCodeAt(i)) % this.size;
  }
  return h;
};
HashMap.prototype.set = function(key, val) {
  var idx = this._hash(key);
  var bucket = this.buckets[idx];
  for (var i = 0; i < bucket.length; i++) {
    if (bucket[i][0] === key) { bucket[i][1] = val; return; }
  }
  bucket.push([key, val]);
};
HashMap.prototype.get = function(key) {
  var idx = this._hash(key);
  var bucket = this.buckets[idx];
  for (var i = 0; i < bucket.length; i++) {
    if (bucket[i][0] === key) return bucket[i][1];
  }
  return undefined;
};
var hm = new HashMap(4);
hm.set("foo", 1); hm.set("bar", 2); hm.set("baz", 3);
hm.set("foo", 10); // overwrite
assert("hashmap get", hm.get("foo"), 10);
assert("hashmap get2", hm.get("bar"), 2);
assert("hashmap miss", hm.get("qux"), undefined);

// 7e. Tree traversal (depth-first)
function TreeNode(val, children) {
  this.val = val;
  this.children = children || [];
}
function dfs(node) {
  var result = [node.val];
  for (var i = 0; i < node.children.length; i++) {
    result = result.concat(dfs(node.children[i]));
  }
  return result;
}
var tree = new TreeNode(1, [
  new TreeNode(2, [new TreeNode(4), new TreeNode(5)]),
  new TreeNode(3, [new TreeNode(6)])
]);
assert("tree dfs", dfs(tree).join(","), "1,2,4,5,3,6");

// ============================================================================
// 8. ALGORITHM PATTERNS — common in app logic
// ============================================================================

// 8a. Binary search
function bsearch(arr, target) {
  var lo = 0, hi = arr.length - 1;
  while (lo <= hi) {
    var mid = Math.floor((lo + hi) / 2);
    if (arr[mid] === target) return mid;
    if (arr[mid] < target) lo = mid + 1;
    else hi = mid - 1;
  }
  return -1;
}
assert("bsearch found", bsearch([1,3,5,7,9,11,13], 7), 3);
assert("bsearch miss", bsearch([1,3,5,7,9,11,13], 6), -1);

// 8b. Flatten nested array (lodash _.flatten pattern)
function flatten(arr) {
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    if (Array.isArray(arr[i])) {
      var sub = flatten(arr[i]);
      for (var j = 0; j < sub.length; j++) {
        result.push(sub[j]);
      }
    } else {
      result.push(arr[i]);
    }
  }
  return result;
}
assert("flatten", flatten([1, [2, [3, 4], 5], 6]).join(","), "1,2,3,4,5,6");

// 8c. Unique values (lodash _.uniq pattern)
function uniq(arr) {
  var seen = {};
  var result = [];
  for (var i = 0; i < arr.length; i++) {
    var key = String(arr[i]);
    if (!seen.hasOwnProperty(key)) {
      seen[key] = true;
      result.push(arr[i]);
    }
  }
  return result;
}
assert("uniq", uniq([1,2,3,2,1,4,3,5]).join(","), "1,2,3,4,5");

// 8d. Group by (lodash _.groupBy pattern)
function groupBy(arr, fn) {
  var groups = {};
  for (var i = 0; i < arr.length; i++) {
    var key = fn(arr[i]);
    if (!groups[key]) groups[key] = [];
    groups[key].push(arr[i]);
  }
  return groups;
}
var grouped = groupBy([1,2,3,4,5,6], function(n) { return n % 2 === 0 ? "even" : "odd"; });
assert("groupBy even", grouped.even.join(","), "2,4,6");
assert("groupBy odd", grouped.odd.join(","), "1,3,5");

// 8e. Deep clone (simplified — objects and arrays only)
function deepClone(obj) {
  if (obj === null || typeof obj !== "object") return obj;
  if (Array.isArray(obj)) {
    return obj.map(function(item) { return deepClone(item); });
  }
  var result = {};
  var keys = Object.keys(obj);
  for (var i = 0; i < keys.length; i++) {
    result[keys[i]] = deepClone(obj[keys[i]]);
  }
  return result;
}
var original = { a: 1, b: { c: 2, d: [3, 4] } };
var clone = deepClone(original);
clone.b.c = 99;
clone.b.d.push(5);
assert("deep clone isolation a", original.b.c, 2);
assert("deep clone isolation d", original.b.d.length, 2);
assert("deep clone value", clone.b.c, 99);

// 8f. Debounce-like accumulator pattern
function Batcher(fn) {
  this.queue = [];
  this.fn = fn;
}
Batcher.prototype.add = function(item) { this.queue.push(item); };
Batcher.prototype.flush = function() {
  var items = this.queue;
  this.queue = [];
  return this.fn(items);
};
var b = new Batcher(function(items) { return items.join("+"); });
b.add("x"); b.add("y"); b.add("z");
assert("batcher flush", b.flush(), "x+y+z");
assert("batcher empty after", b.flush(), "");

// ============================================================================
// 9. EDGE CASES THAT BITE IN PRODUCTION
// ============================================================================

// 9a. typeof checks
assert("typeof number", typeof 42, "number");
assert("typeof string", typeof "hi", "string");
assert("typeof bool", typeof true, "boolean");
assert("typeof undefined", typeof undefined, "undefined");
assert("typeof null", typeof null, "object");
assert("typeof func", typeof function(){}, "function");
assert("typeof obj", typeof {}, "object");
assert("typeof arr", typeof [], "object");

// 9b. Equality edge cases
assert("null == undefined", null == undefined, true);
assert("null === undefined", null === undefined, false);
assert("0 == false", 0 == false, true);
assert("empty str == false", "" == false, true);
assert("NaN !== NaN", NaN === NaN, false);

// 9c. String to number coercion in arithmetic
assert("str minus num", "10" - 3, 7);
assert("str times num", "4" * "5", 20);
assert("str plus num", "4" + 5, "45"); // string concat, not addition

// 9d. Falsy value checks (critical for && / || patterns)
assert("falsy 0", 0 ? "t" : "f", "f");
assert("falsy empty", "" ? "t" : "f", "f");
assert("falsy null", null ? "t" : "f", "f");
assert("falsy undef", undefined ? "t" : "f", "f");
assert("falsy NaN", NaN ? "t" : "f", "f");
assert("truthy 1", 1 ? "t" : "f", "t");
assert("truthy str", "x" ? "t" : "f", "t");
assert("truthy obj", {} ? "t" : "f", "t");
assert("truthy arr", [] ? "t" : "f", "t");

// 9e. Short-circuit evaluation (used everywhere for defaults)
var def1 = null || "default";
assert("or default null", def1, "default");
var def2 = 0 || "default";
assert("or default 0", def2, "default");
var def3 = "value" || "default";
assert("or default truthy", def3, "value");
var guard1 = null && null.toString();
assert("and guard null", guard1, null);
var guard2 = { x: 5 } && "ok";
assert("and guard truthy", guard2, "ok");

// 9f. Array edge cases
var sparse = [1, undefined, 3]; // dense array with undefined
assert("array length sparse", sparse.length, 3);
var empty = [];
assert("pop empty", empty.pop(), undefined);
assert("shift empty", empty.shift(), undefined);

// 9g. String edge cases
assert("empty string length", "".length, 0);
assert("charAt oob", "abc".charAt(5), "");
assert("indexOf empty", "abc".indexOf(""), 0);
assert("slice empty", "abc".slice(1, 1), "");

// 9h. Number edge cases
assert("parseInt leading 0", parseInt("010"), 10);
assert("parseInt float", parseInt("3.14"), 3);
assert("isNaN string", isNaN("hello"), true);
assert("isNaN number", isNaN(42), false);

// ============================================================================
// SUMMARY
// ============================================================================

if (failures.length > 0) {
  for (var fi = 0; fi < failures.length; fi++) {
    console.log("FAIL: " + failures[fi]);
  }
}
console.log("Results: " + passed + "/" + (passed + failed) + " passed");
