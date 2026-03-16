// Test class method access via prototype chain

class Foo {
  constructor(x) {
    this.x = x;
  }
  run() {
    return this.x * 2;
  }
  get value() {
    return this.x;
  }
}

var f = new Foo(21);
console.log("f.x = " + f.x);
console.log("f.run = " + typeof f.run);
console.log("f.run() = " + f.run());
console.log("f.value = " + f.value);

// Test with more methods like Vue's ReactiveEffect
class Effect {
  constructor(fn) {
    this.fn = fn;
    this.flags = 5;
  }
  run() {
    return this.fn();
  }
  runIfDirty() {
    if (this.flags & 4) return this.run();
  }
  pause() {
    this.flags |= 64;
  }
}

var e = new Effect(function() { return 42; });
console.log("e.fn = " + typeof e.fn);
console.log("e.run = " + typeof e.run);
console.log("e.runIfDirty = " + typeof e.runIfDirty);
console.log("e.run() = " + e.run());

// Test bind
var bound = e.run.bind(e);
console.log("bound = " + typeof bound);
console.log("bound() = " + bound());
