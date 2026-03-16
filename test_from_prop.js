// Test: is 'from' broken as a property name?
var obj = {};
obj.from = 42;
console.log("obj.from = " + obj.from);

// Test from as method
obj.from = function(x) { return "from:" + x; };
console.log("obj.from('test') = " + obj.from("test"));

// Test on prototype
function Foo() {}
Foo.prototype.from = function(x) { return "proto-from:" + x; };
var f = new Foo();
console.log("f.from('x') = " + f.from("x"));
console.log("typeof f.from = " + typeof f.from);
