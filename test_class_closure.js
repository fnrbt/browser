// Test: class captured by closures
// Simulates Vue's IIFE pattern

var result = (function() {
  class Foo {
    constructor(x) { this.x = x; }
    run() { return this.x * 2; }
    bar() { return this.x + 1; }
  }

  // Foo is captured by these closures
  function makeFoo(x) { return new Foo(x); }
  function checkProto() { return typeof Foo.prototype.run; }

  console.log("inside IIFE: Foo.prototype.run = " + typeof Foo.prototype.run);
  console.log("inside IIFE: makeFoo(5).run() = " + makeFoo(5).run());

  return {
    make: makeFoo,
    check: checkProto,
    Foo: Foo
  };
})();

console.log("outside IIFE: result.check() = " + result.check());
console.log("outside IIFE: result.Foo.prototype.run = " + typeof result.Foo.prototype.run);
var obj = result.make(10);
console.log("outside IIFE: obj.run = " + typeof obj.run);
console.log("outside IIFE: obj.run() = " + obj.run());
