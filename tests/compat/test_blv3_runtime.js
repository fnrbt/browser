// Focused runtime semantics probe for baseline v3 follow-up work.
// Run with: dotnet run --project js -- tests/compat/test_blv3_runtime.js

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

// ctor/prototype links
function Animal(name) {
  this.name = name;
}
Animal.prototype.speak = function() { return this.name + ":hi"; };

function Dog(name) {
  Animal.call(this, name);
}
Dog.prototype = Object.create(Animal.prototype);
Dog.prototype.constructor = Dog;
Dog.prototype.bark = function() { return this.name + ":woof"; };

var d = new Dog("rex");
assertEquals(typeof Animal, "function", "Animal is function");
assert(Animal.prototype.constructor === Animal, "Animal ctor/proto link");
assert(Dog.prototype.constructor === Dog, "Dog ctor/proto link");
assert(Object.getPrototypeOf(Dog.prototype) === Animal.prototype, "Dog prototype parent");
assert(d.constructor === Dog, "instance constructor");
assertEquals(d.speak(), "rex:hi", "inherited method");
assertEquals(d.bark(), "rex:woof", "own method");

// Promise basics
assertEquals(typeof Promise, "function", "Promise exists");
assertEquals(typeof Promise.resolve, "function", "Promise.resolve exists");
assertEquals(typeof Promise.reject, "function", "Promise.reject exists");
assertEquals(typeof Promise.prototype.then, "function", "Promise.then exists");
assertEquals(typeof Promise.prototype.catch, "function", "Promise.catch exists");
assertEquals(typeof Promise.prototype.finally, "function", "Promise.finally exists");

var promiseSteps = [];
Promise.resolve(3)
  .then(function(v) {
    promiseSteps.push("then1");
    assertEquals(v, 3, "Promise.resolve value");
    return v + 4;
  })
  .then(function(v) {
    promiseSteps.push("then2");
    assertEquals(v, 7, "Promise chain value");
    return Promise.reject("bad");
  })
  .catch(function(e) {
    promiseSteps.push("catch");
    assertEquals(e, "bad", "Promise catch value");
    return 11;
  })
  .finally(function() {
    promiseSteps.push("finally");
  })
  .then(function(v) {
    promiseSteps.push("done");
    assertEquals(v, 11, "Promise post-catch value");
  });

// Error basics
var e = new Error("boom");
assertEquals(typeof Error, "function", "Error exists");
assertEquals(e.name, "Error", "Error.name");
assertEquals(e.message, "boom", "Error.message");
assertEquals(e.toString(), "Error: boom", "Error.toString");
assert(Error.prototype.constructor === Error, "Error ctor/proto link");

var te = new TypeError("nope");
assertEquals(te.name, "TypeError", "TypeError.name");
assertEquals(te.message, "nope", "TypeError.message");
assertEquals(te.toString(), "TypeError: nope", "TypeError.toString");
assert(TypeError.prototype.constructor === TypeError, "TypeError ctor/proto link");
assert(Object.getPrototypeOf(TypeError.prototype) === Error.prototype, "TypeError prototype parent");

// Object statics
var target = {};
Object.defineProperties(target, {
  a: { value: 1, enumerable: true, configurable: true, writable: true },
  b: { value: 2, enumerable: true, configurable: true, writable: true }
});

var keys = Object.keys(target);
var values = Object.values(target);
var entries = Object.entries(target);
assertEquals(keys.length, 2, "Object.keys length");
assertEquals(keys[0], "a", "Object.keys[0]");
assertEquals(keys[1], "b", "Object.keys[1]");
assertEquals(values.length, 2, "Object.values length");
assertEquals(values[0], 1, "Object.values[0]");
assertEquals(values[1], 2, "Object.values[1]");
assertEquals(entries.length, 2, "Object.entries length");
assertEquals(entries[0][0], "a", "Object.entries[0][0]");
assertEquals(entries[0][1], 1, "Object.entries[0][1]");

var frozen = Object.freeze({ x: 1 });
assert(Object.isFrozen(frozen) === true, "Object.isFrozen");
var sealed = Object.seal({ y: 2 });
assert(Object.isSealed(sealed) === true, "Object.isSealed");
var locked = Object.preventExtensions({ z: 3 });
assert(Object.isExtensible(locked) === false, "Object.isExtensible");
var assigned = Object.assign({ q: 1 }, { w: 2 }, { e2: 3 });
assertEquals(assigned.q, 1, "Object.assign q");
assertEquals(assigned.w, 2, "Object.assign w");
assertEquals(assigned.e2, 3, "Object.assign e2");

// Promise callbacks may flush asynchronously in the current runtime.
// Give them a chance before final report.
queueMicrotask(function() {
  assertEquals(promiseSteps.join(","), "then1,then2,catch,finally,done", "Promise step order");
  console.log("Passed: " + passed);
  console.log("Failed: " + failed);
  if (failed > 0) throw new Error("blv3 runtime probe failed");
});
