// Test: new Constructor() where Constructor is a sibling function in same scope
function factory() {
    function Foo(x) {
        this.x = x;
    }
    Foo.prototype.getX = function() { return this.x; };

    function make(val) {
        return new Foo(val);
    }

    return make;
}

var m = factory();
var obj = m(42);
console.log(obj.x);        // 42
console.log(obj.getX());   // 42
console.log("PASS");
