// Complex JS patterns test — module pattern, mixins, decorator-like, event emitters
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// 1. Module pattern with private state
test("module pattern", function() {
  var Counter = (function() {
    var count = 0;
    return {
      increment: function() { count++; },
      decrement: function() { count--; },
      getCount: function() { return count; }
    };
  })();
  Counter.increment();
  Counter.increment();
  Counter.increment();
  Counter.decrement();
  return Counter.getCount() === 2;
});

// 2. Class with mixins via Object.assign
test("mixin pattern", function() {
  var Serializable = {
    serialize: function() { return JSON.stringify(this); },
    toJSON: function() {
      var result = {};
      var keys = Object.keys(this);
      for (var i = 0; i < keys.length; i++) {
        if (typeof this[keys[i]] !== "function") result[keys[i]] = this[keys[i]];
      }
      return result;
    }
  };
  class Model {
    constructor(data) { Object.assign(this, data); }
  }
  Object.assign(Model.prototype, Serializable);
  var m = new Model({ name: "Alice", age: 30 });
  var json = m.serialize();
  return json.indexOf("Alice") !== -1 && json.indexOf("30") !== -1;
});

// 3. Event emitter
test("event emitter", function() {
  class EventEmitter {
    constructor() { this._events = {}; }
    on(event, fn) {
      if (!this._events[event]) this._events[event] = [];
      this._events[event].push(fn);
      return this;
    }
    emit(event) {
      var handlers = this._events[event];
      if (handlers) {
        for (var i = 0; i < handlers.length; i++) {
          handlers[i].apply(this, Array.prototype.slice.call(arguments, 1));
        }
      }
      return this;
    }
  }
  var log = [];
  var emitter = new EventEmitter();
  emitter.on("data", function(v) { log.push("data:" + v); });
  emitter.on("data", function(v) { log.push("data2:" + v); });
  emitter.on("end", function() { log.push("end"); });
  emitter.emit("data", 42);
  emitter.emit("end");
  return log.join(",") === "data:42,data2:42,end";
});

// 4. Builder pattern
test("builder pattern", function() {
  class QueryBuilder {
    constructor() { this._parts = []; this._where = []; this._limit = null; }
    select(fields) { this._parts.push("SELECT " + fields); return this; }
    from(table) { this._parts.push("FROM " + table); return this; }
    where(cond) { this._where.push(cond); return this; }
    limit(n) { this._limit = n; return this; }
    build() {
      var sql = this._parts.join(" ");
      if (this._where.length > 0) sql += " WHERE " + this._where.join(" AND ");
      if (this._limit !== null) sql += " LIMIT " + this._limit;
      return sql;
    }
  }
  var q = new QueryBuilder()
    .select("name, age")
    .from("users")
    .where("age > 18")
    .where("active = 1")
    .limit(10)
    .build();
  return q === "SELECT name, age FROM users WHERE age > 18 AND active = 1 LIMIT 10";
});

// 5. Iterator protocol
test("custom iterator", function() {
  function Range(start, end) {
    this.start = start;
    this.end = end;
  }
  Range.prototype[Symbol.iterator] = function() {
    var current = this.start;
    var end = this.end;
    return {
      next: function() {
        if (current <= end) {
          return { value: current++, done: false };
        }
        return { value: undefined, done: true };
      }
    };
  };
  var r = new Range(1, 5);
  var nums = Array.from(r);
  return nums.join(",") === "1,2,3,4,5";
});

// 6. Recursive data structures
test("linked list", function() {
  function Node(val, next) { this.val = val; this.next = next; }
  function toArray(head) {
    var result = [];
    var cur = head;
    while (cur !== null) { result.push(cur.val); cur = cur.next; }
    return result;
  }
  function fromArray(arr) {
    var head = null;
    for (var i = arr.length - 1; i >= 0; i--) head = new Node(arr[i], head);
    return head;
  }
  function reverse(head) {
    var prev = null;
    var cur = head;
    while (cur !== null) {
      var next = cur.next;
      cur.next = prev;
      prev = cur;
      cur = next;
    }
    return prev;
  }
  var list = fromArray([1, 2, 3, 4, 5]);
  var rev = reverse(list);
  return toArray(rev).join(",") === "5,4,3,2,1";
});

// 7. Currying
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
  var add3 = curry(function(a, b, c) { return a + b + c; });
  return add3(1)(2)(3) === 6 && add3(1, 2)(3) === 6 && add3(1)(2, 3) === 6;
});

// 8. Compose
test("compose", function() {
  function compose() {
    var fns = Array.prototype.slice.call(arguments);
    return function(x) {
      return fns.reduceRight(function(acc, fn) { return fn(acc); }, x);
    };
  }
  var double = function(x) { return x * 2; };
  var add10 = function(x) { return x + 10; };
  var square = function(x) { return x * x; };
  var transform = compose(square, add10, double);
  return transform(3) === 256; // square(add10(double(3))) = square(add10(6)) = square(16) = 256
});

// 9. Promise-like (thenable)
test("thenable protocol", function() {
  function MyPromise(value) {
    this.value = value;
    this.then = function(fn) {
      return new MyPromise(fn(this.value));
    };
  }
  var result = new MyPromise(5)
    .then(function(v) { return v * 2; })
    .then(function(v) { return v + 1; });
  return result.value === 11;
});

// 10. Prototype chain with Object.create
test("prototype chain", function() {
  var animal = { type: "animal", speak: function() { return this.name + " is a " + this.type; } };
  var dog = Object.create(animal);
  dog.type = "dog";
  dog.name = "Rex";
  dog.bark = function() { return "Woof!"; };
  var puppy = Object.create(dog);
  puppy.name = "Max";
  puppy.type = "puppy";
  return puppy.speak() === "Max is a puppy" && puppy.bark() === "Woof!";
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
