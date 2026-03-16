// Test prototype chain lookup
// This works in isolation but may fail in a larger program

function MyClass(x) {
  this.x = x;
}
MyClass.prototype.foo = function() { return this.x; };

var obj = new MyClass(42);
console.log("1: obj.foo = " + typeof obj.foo);  // should be function
console.log("1: obj.foo() = " + obj.foo());

// Test with class syntax
class MyClass2 {
  constructor(x) { this.x = x; }
  foo() { return this.x * 2; }
}

var obj2 = new MyClass2(21);
console.log("2: obj2.foo = " + typeof obj2.foo);  // should be function
console.log("2: obj2.__proto__ === MyClass2.prototype: " + (obj2.__proto__ === MyClass2.prototype));
console.log("2: MyClass2.prototype.foo = " + typeof MyClass2.prototype.foo);

// Now test: does the SHAPE of the instance match the prototype?
// Create many instances
for (var i = 0; i < 10; i++) {
  var inst = new MyClass2(i);
  if (typeof inst.foo !== 'function') {
    console.log("FAIL at i=" + i + ": inst.foo = " + typeof inst.foo);
  }
}
console.log("3: 10 instances OK");

// Test after GC pressure / many allocations
var arr = [];
for (var i = 0; i < 100; i++) {
  arr.push({a: i, b: i*2, c: "str" + i});
}
var obj3 = new MyClass2(99);
console.log("4: obj3.foo = " + typeof obj3.foo + " obj3.foo() = " + obj3.foo());
