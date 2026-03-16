// Event emitter + Promise patterns
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// EventEmitter implementation
function EventEmitter() {
  this._events = {};
}
EventEmitter.prototype.on = function(event, listener) {
  if (!this._events[event]) this._events[event] = [];
  this._events[event].push(listener);
  return this;
};
EventEmitter.prototype.off = function(event, listener) {
  if (!this._events[event]) return this;
  this._events[event] = this._events[event].filter(function(fn) { return fn !== listener; });
  return this;
};
EventEmitter.prototype.once = function(event, listener) {
  var self = this;
  function wrapper() {
    self.off(event, wrapper);
    listener.apply(this, arguments);
  }
  return this.on(event, wrapper);
};
EventEmitter.prototype.emit = function(event) {
  if (!this._events[event]) return false;
  var args = Array.prototype.slice.call(arguments, 1);
  var listeners = this._events[event].slice();
  for (var i = 0; i < listeners.length; i++) {
    listeners[i].apply(this, args);
  }
  return true;
};
EventEmitter.prototype.listenerCount = function(event) {
  return this._events[event] ? this._events[event].length : 0;
};

// Tests
test("basic emit", function() {
  var ee = new EventEmitter();
  var received = [];
  ee.on("data", function(x) { received.push(x); });
  ee.emit("data", "hello");
  ee.emit("data", "world");
  return received.join(",") === "hello,world";
});

test("multiple listeners", function() {
  var ee = new EventEmitter();
  var log = [];
  ee.on("tick", function() { log.push("a"); });
  ee.on("tick", function() { log.push("b"); });
  ee.on("tick", function() { log.push("c"); });
  ee.emit("tick");
  return log.join("") === "abc";
});

test("off removes listener", function() {
  var ee = new EventEmitter();
  var count = 0;
  var fn = function() { count++; };
  ee.on("x", fn);
  ee.emit("x");
  ee.off("x", fn);
  ee.emit("x");
  return count === 1;
});

test("once fires once", function() {
  var ee = new EventEmitter();
  var count = 0;
  ee.once("boom", function() { count++; });
  ee.emit("boom");
  ee.emit("boom");
  ee.emit("boom");
  return count === 1;
});

test("chaining", function() {
  var ee = new EventEmitter();
  var log = [];
  ee.on("a", function() { log.push(1); })
    .on("b", function() { log.push(2); })
    .on("a", function() { log.push(3); });
  ee.emit("a");
  ee.emit("b");
  return log.join(",") === "1,3,2";
});

test("emit returns false for no listeners", function() {
  var ee = new EventEmitter();
  return ee.emit("nope") === false;
});

test("listenerCount", function() {
  var ee = new EventEmitter();
  ee.on("x", function() {});
  ee.on("x", function() {});
  ee.on("y", function() {});
  return ee.listenerCount("x") === 2 && ee.listenerCount("y") === 1 && ee.listenerCount("z") === 0;
});

// Promise patterns
test("Promise.resolve", function() {
  var result = null;
  Promise.resolve(42).then(function(v) { result = v; });
  return result === 42;
});

test("Promise chaining", function() {
  var result = null;
  Promise.resolve(1)
    .then(function(v) { return v + 1; })
    .then(function(v) { return v * 3; })
    .then(function(v) { result = v; });
  return result === 6;
});

test("Promise.reject + catch", function() {
  var caught = null;
  Promise.reject("oops").catch(function(e) { caught = e; });
  return caught === "oops";
});

test("Promise.all", function() {
  var result = null;
  Promise.all([
    Promise.resolve(1),
    Promise.resolve(2),
    Promise.resolve(3)
  ]).then(function(arr) { result = arr.join(","); });
  return result === "1,2,3";
});

test("Promise.all with mixed values", function() {
  var result = null;
  Promise.all([10, Promise.resolve(20), 30]).then(function(arr) { result = arr; });
  return result !== null && result[0] === 10 && result[1] === 20 && result[2] === 30;
});

// Inheritance pattern
test("prototypal inheritance", function() {
  function Animal(name) { this.name = name; }
  Animal.prototype.speak = function() { return this.name + " makes a noise"; };

  function Dog(name) { Animal.call(this, name); }
  Dog.prototype = Object.create(Animal.prototype);
  Dog.prototype.constructor = Dog;
  Dog.prototype.speak = function() { return this.name + " barks"; };

  var d = new Dog("Rex");
  return d.speak() === "Rex barks" && d instanceof Dog && d instanceof Animal && d.name === "Rex";
});

test("class inheritance", function() {
  class Shape {
    constructor(x, y) { this.x = x; this.y = y; }
    move(dx, dy) { this.x += dx; this.y += dy; return this; }
    describe() { return "Shape at (" + this.x + "," + this.y + ")"; }
  }
  class Circle extends Shape {
    constructor(x, y, r) { super(x, y); this.r = r; }
    area() { return Math.PI * this.r * this.r; }
    describe() { return "Circle r=" + this.r + " at (" + this.x + "," + this.y + ")"; }
  }

  var c = new Circle(0, 0, 5);
  c.move(3, 4);
  var a = c.area();
  return c.describe() === "Circle r=5 at (3,4)" &&
         a > 78 && a < 79 &&
         c instanceof Circle && c instanceof Shape;
});

// Iterator protocol
test("custom iterator", function() {
  function range(start, end) {
    return {
      [Symbol.iterator]: function() {
        var current = start;
        return {
          next: function() {
            if (current < end) return { value: current++, done: false };
            return { value: undefined, done: true };
          }
        };
      }
    };
  }
  var result = [];
  var iter = range(1, 5)[Symbol.iterator]();
  var step;
  while (!(step = iter.next()).done) {
    result.push(step.value);
  }
  return result.join(",") === "1,2,3,4";
});

// Map/Set
test("Map basics", function() {
  var m = new Map();
  m.set("a", 1);
  m.set("b", 2);
  m.set("a", 3); // overwrite
  return m.get("a") === 3 && m.get("b") === 2 && m.size === 2 && m.has("a") && !m.has("c");
});

test("Set basics", function() {
  var s = new Set();
  s.add(1);
  s.add(2);
  s.add(1); // duplicate
  s.add(3);
  return s.size === 3 && s.has(1) && s.has(2) && s.has(3) && !s.has(4);
});

// WeakMap (if available)
test("WeakMap basics", function() {
  if (typeof WeakMap === "undefined") return true; // skip
  var wm = new WeakMap();
  var key1 = {};
  var key2 = {};
  wm.set(key1, "hello");
  wm.set(key2, "world");
  return wm.get(key1) === "hello" && wm.get(key2) === "world" && wm.has(key1) && !wm.has({});
});

// Complex closure patterns
test("closure counter factory", function() {
  function makeCounter(initial) {
    var count = initial || 0;
    return {
      increment: function() { return ++count; },
      decrement: function() { return --count; },
      reset: function() { count = initial || 0; return count; },
      value: function() { return count; }
    };
  }
  var c1 = makeCounter(10);
  var c2 = makeCounter(0);
  c1.increment();
  c1.increment();
  c2.increment();
  c1.decrement();
  return c1.value() === 11 && c2.value() === 1;
});

test("IIFE module pattern", function() {
  var mod = (function() {
    var _private = 0;
    return {
      inc: function() { _private++; },
      get: function() { return _private; }
    };
  })();
  mod.inc();
  mod.inc();
  mod.inc();
  return mod.get() === 3;
});

// Error handling
test("try/catch/finally", function() {
  var log = [];
  try {
    log.push("try");
    throw new Error("test");
    log.push("unreachable");
  } catch(e) {
    log.push("catch:" + e.message);
  } finally {
    log.push("finally");
  }
  return log.join(",") === "try,catch:test,finally";
});

test("custom error", function() {
  function AppError(message, code) {
    this.message = message;
    this.code = code;
    this.name = "AppError";
  }
  AppError.prototype = Object.create(Error.prototype);
  AppError.prototype.constructor = AppError;

  try {
    throw new AppError("not found", 404);
  } catch(e) {
    return e.message === "not found" && e.code === 404 && e.name === "AppError" && e instanceof AppError;
  }
  return false;
});

// Functional patterns
test("compose functions", function() {
  function compose() {
    var fns = Array.prototype.slice.call(arguments);
    return function(x) {
      return fns.reduceRight(function(acc, fn) { return fn(acc); }, x);
    };
  }
  var double = function(x) { return x * 2; };
  var addOne = function(x) { return x + 1; };
  var square = function(x) { return x * x; };

  var transform = compose(square, addOne, double);
  // double(3) = 6, addOne(6) = 7, square(7) = 49
  return transform(3) === 49;
});

test("curry", function() {
  function curry(fn) {
    var arity = fn.length;
    return function curried() {
      var args = Array.prototype.slice.call(arguments);
      if (args.length >= arity) return fn.apply(null, args);
      return function() {
        return curried.apply(null, args.concat(Array.prototype.slice.call(arguments)));
      };
    };
  }
  var add = curry(function(a, b, c) { return a + b + c; });
  return add(1, 2, 3) === 6 && add(1)(2)(3) === 6 && add(1, 2)(3) === 6;
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
