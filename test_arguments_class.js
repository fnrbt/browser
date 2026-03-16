// Test arguments object in class methods
class Foo {
  bar() {
    console.log("bar arguments.length: " + arguments.length);
    for (var i = 0; i < arguments.length; i++) {
      console.log("  arg[" + i + "] = " + arguments[i]);
    }
    var sliced = Array.prototype.slice.call(arguments, 1);
    console.log("  sliced: " + sliced.join(","));
    return sliced;
  }
}

var f = new Foo();
var result = f.bar("a", "b", "c");
console.log("result: " + result.join(","));

// Also test in plain function
function plain() {
  console.log("plain arguments.length: " + arguments.length);
  var sliced = Array.prototype.slice.call(arguments, 1);
  console.log("  sliced: " + sliced.join(","));
}
plain("a", "b", "c");
