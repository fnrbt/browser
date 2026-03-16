// Test class with 'from' method - simplest possible
class A {
  from(x) { return x; }
}
var a = new A();
console.log("typeof a.from = " + typeof a.from);
console.log("A.prototype.from = " + typeof A.prototype.from);
console.log("keys = " + Object.getOwnPropertyNames(A.prototype).join(","));
