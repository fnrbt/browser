// Simplified test: class + sibling function referencing each other
var result = (function() {
  class Foo {
    constructor(x) { this.x = x; }
    bar() { return this.x * 2; }
  }

  function make(x) { return new Foo(x); }

  // helper references both Foo and make — forces closure conversion
  var helper = function() { return [Foo, make]; };

  return { Foo: Foo, make: make };
})();

console.log("Foo.prototype.bar = " + typeof result.Foo.prototype.bar);
var obj = result.make(21);
console.log("obj.bar = " + typeof obj.bar);
console.log("obj.bar() = " + obj.bar());
