// Advanced JS patterns test
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// === Proxy + Reflect ===
test("Proxy get trap", function() {
  var target = { a: 1, b: 2 };
  var handler = {
    get: function(obj, prop) {
      return prop in obj ? obj[prop] : "default";
    }
  };
  var p = new Proxy(target, handler);
  return p.a === 1 && p.b === 2 && p.c === "default";
});

test("Proxy set trap", function() {
  var log = [];
  var target = {};
  var handler = {
    set: function(obj, prop, value) {
      log.push(prop + "=" + value);
      obj[prop] = value;
      return true;
    }
  };
  var p = new Proxy(target, handler);
  p.x = 10;
  p.y = 20;
  return log.join(",") === "x=10,y=20" && target.x === 10;
});

test("Proxy has trap", function() {
  var target = { a: 1 };
  var handler = {
    has: function(obj, prop) {
      if (prop === "secret") return false;
      return prop in obj;
    }
  };
  var p = new Proxy(target, handler);
  return ("a" in p) === true && ("secret" in p) === false;
});

// === Symbol ===
test("Symbol uniqueness", function() {
  var s1 = Symbol("foo");
  var s2 = Symbol("foo");
  return s1 !== s2 && typeof s1 === "symbol";
});

test("Symbol.for shared", function() {
  var s1 = Symbol.for("app.id");
  var s2 = Symbol.for("app.id");
  return s1 === s2;
});

test("Symbol as property key", function() {
  var key = Symbol("myKey");
  var obj = {};
  obj[key] = "value";
  return obj[key] === "value";
});

// === Destructuring-like patterns (manual) ===
test("swap via array", function() {
  var a = 1, b = 2;
  var tmp = [b, a];
  a = tmp[0]; b = tmp[1];
  return a === 2 && b === 1;
});

// === Generator-like (manual state machine) ===
test("state machine iterator", function() {
  function makeRange(start, end) {
    var current = start;
    return {
      next: function() {
        if (current <= end) {
          return { value: current++, done: false };
        }
        return { value: undefined, done: true };
      }
    };
  }
  var iter = makeRange(1, 5);
  var result = [];
  var step;
  while (!(step = iter.next()).done) {
    result.push(step.value);
  }
  return result.join(",") === "1,2,3,4,5";
});

// === Memoize ===
test("memoize", function() {
  var callCount = 0;
  function memoize(fn) {
    var cache = {};
    return function(arg) {
      if (cache.hasOwnProperty(arg)) return cache[arg];
      var result = fn(arg);
      cache[arg] = result;
      return result;
    };
  }
  var fib = memoize(function(n) {
    callCount++;
    if (n <= 1) return n;
    return fib(n - 1) + fib(n - 2);
  });
  var r = fib(10);
  return r === 55 && callCount === 11; // each n computed exactly once
});

// === Observable pattern ===
test("observable", function() {
  function Observable(subscribeFn) {
    this._subscribe = subscribeFn;
  }
  Observable.prototype.subscribe = function(observer) {
    return this._subscribe(observer);
  };
  Observable.prototype.map = function(fn) {
    var source = this;
    return new Observable(function(observer) {
      return source.subscribe({
        next: function(value) { observer.next(fn(value)); },
        complete: function() { observer.complete(); }
      });
    });
  };
  Observable.prototype.filter = function(predicate) {
    var source = this;
    return new Observable(function(observer) {
      return source.subscribe({
        next: function(value) { if (predicate(value)) observer.next(value); },
        complete: function() { observer.complete(); }
      });
    });
  };

  var results = [];
  var source = new Observable(function(observer) {
    for (var i = 1; i <= 10; i++) observer.next(i);
    observer.complete();
  });

  source
    .filter(function(x) { return x % 2 === 0; })
    .map(function(x) { return x * x; })
    .subscribe({
      next: function(v) { results.push(v); },
      complete: function() {}
    });

  return results.join(",") === "4,16,36,64,100";
});

// === Linked list ===
test("linked list", function() {
  function Node(value, next) {
    this.value = value;
    this.next = next || null;
  }

  function LinkedList() { this.head = null; this.length = 0; }
  LinkedList.prototype.prepend = function(value) {
    this.head = new Node(value, this.head);
    this.length++;
    return this;
  };
  LinkedList.prototype.toArray = function() {
    var result = [];
    var current = this.head;
    while (current) { result.push(current.value); current = current.next; }
    return result;
  };
  LinkedList.prototype.reverse = function() {
    var prev = null, current = this.head;
    while (current) {
      var next = current.next;
      current.next = prev;
      prev = current;
      current = next;
    }
    this.head = prev;
    return this;
  };

  var list = new LinkedList();
  list.prepend(3).prepend(2).prepend(1);
  var before = list.toArray().join(",");
  list.reverse();
  var after = list.toArray().join(",");
  return before === "1,2,3" && after === "3,2,1" && list.length === 3;
});

// === Binary search ===
test("binary search", function() {
  function binarySearch(arr, target) {
    var lo = 0, hi = arr.length - 1;
    while (lo <= hi) {
      var mid = (lo + hi) >> 1;
      if (arr[mid] === target) return mid;
      if (arr[mid] < target) lo = mid + 1;
      else hi = mid - 1;
    }
    return -1;
  }
  var arr = [2, 5, 8, 12, 16, 23, 38, 56, 72, 91];
  return binarySearch(arr, 23) === 5 &&
         binarySearch(arr, 2) === 0 &&
         binarySearch(arr, 91) === 9 &&
         binarySearch(arr, 10) === -1;
});

// === Deep clone ===
test("deep clone", function() {
  function deepClone(obj) {
    if (obj === null || typeof obj !== "object") return obj;
    if (Array.isArray(obj)) return obj.map(function(item) { return deepClone(item); });
    var clone = {};
    var keys = Object.keys(obj);
    for (var i = 0; i < keys.length; i++) {
      clone[keys[i]] = deepClone(obj[keys[i]]);
    }
    return clone;
  }
  var original = { a: 1, b: [2, 3], c: { d: 4, e: [5, 6] } };
  var cloned = deepClone(original);
  cloned.b.push(99);
  cloned.c.d = 100;
  return original.b.length === 2 && original.c.d === 4 &&
         cloned.b.length === 3 && cloned.c.d === 100;
});

// === Partial application ===
test("partial application", function() {
  function partial(fn) {
    var bound = Array.prototype.slice.call(arguments, 1);
    return function() {
      var args = bound.concat(Array.prototype.slice.call(arguments));
      return fn.apply(null, args);
    };
  }
  function add3(a, b, c) { return a + b + c; }
  var add10 = partial(add3, 10);
  var add10and20 = partial(add3, 10, 20);
  return add10(20, 30) === 60 && add10and20(30) === 60;
});

// === Pub/Sub with namespaces ===
test("pub/sub namespaces", function() {
  var channels = {};
  function subscribe(channel, fn) {
    if (!channels[channel]) channels[channel] = [];
    channels[channel].push(fn);
    return function() {
      channels[channel] = channels[channel].filter(function(f) { return f !== fn; });
    };
  }
  function publish(channel, data) {
    if (!channels[channel]) return;
    channels[channel].forEach(function(fn) { fn(data); });
  }

  var log = [];
  var unsub1 = subscribe("user:login", function(d) { log.push("A:" + d); });
  var unsub2 = subscribe("user:login", function(d) { log.push("B:" + d); });
  subscribe("user:logout", function(d) { log.push("C:" + d); });

  publish("user:login", "alice");
  unsub1();
  publish("user:login", "bob");
  publish("user:logout", "alice");

  return log.join(",") === "A:alice,B:alice,B:bob,C:alice";
});

// === String template engine ===
test("template engine", function() {
  function template(str, data) {
    return str.replace(/\{\{(\w+)\}\}/g, function(match, key) {
      return data.hasOwnProperty(key) ? data[key] : match;
    });
  }
  var result = template("Hello {{name}}, you have {{count}} messages", {
    name: "Alice",
    count: 5
  });
  return result === "Hello Alice, you have 5 messages";
});

// === Flatten nested arrays ===
test("flatten deep", function() {
  function flatten(arr) {
    var result = [];
    for (var i = 0; i < arr.length; i++) {
      if (Array.isArray(arr[i])) {
        var sub = flatten(arr[i]);
        for (var j = 0; j < sub.length; j++) result.push(sub[j]);
      } else {
        result.push(arr[i]);
      }
    }
    return result;
  }
  var nested = [1, [2, [3, [4]], 5], [6, 7], 8];
  return flatten(nested).join(",") === "1,2,3,4,5,6,7,8";
});

// === Pipeline/pipe ===
test("pipe", function() {
  function pipe() {
    var fns = Array.prototype.slice.call(arguments);
    return function(x) {
      return fns.reduce(function(acc, fn) { return fn(acc); }, x);
    };
  }
  var process = pipe(
    function(s) { return s.trim(); },
    function(s) { return s.toLowerCase(); },
    function(s) { return s.split(" "); },
    function(arr) { return arr.join("-"); }
  );
  return process("  Hello World  ") === "hello-world";
});

// === JSON round-trip ===
test("JSON round-trip", function() {
  var data = {
    name: "test",
    values: [1, 2, 3],
    nested: { flag: true, items: ["a", "b"] }
  };
  var json = JSON.stringify(data);
  var parsed = JSON.parse(json);
  return parsed.name === "test" &&
         parsed.values.length === 3 &&
         parsed.nested.flag === true &&
         parsed.nested.items[1] === "b";
});

// === Regex patterns ===
test("regex exec with groups", function() {
  var re = /(\d{4})-(\d{2})-(\d{2})/;
  var match = re.exec("Date: 2024-01-15 was important");
  return match !== null &&
         match[1] === "2024" &&
         match[2] === "01" &&
         match[3] === "15";
});

test("regex replace with function", function() {
  var result = "hello world foo bar".replace(/\b(\w)/g, function(m, c) {
    return c.toUpperCase();
  });
  return result === "Hello World Foo Bar";
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
