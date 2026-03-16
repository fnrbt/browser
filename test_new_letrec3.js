// Test: prototype access on closure function
function factory() {
    function Foo(x) { this.x = x; }
    console.log("Foo type: " + typeof Foo);
    console.log("Foo.prototype type: " + typeof Foo.prototype);
    Foo.prototype.getX = function() { return this.x; };

    function make(val) {
        console.log("make: Foo type=" + typeof Foo);
        console.log("make: Foo.prototype type=" + typeof Foo.prototype);
        return new Foo(val);
    }

    return make;
}

var m = factory();
var obj = m(42);
console.log(obj.x);
console.log(obj.getX());
console.log("PASS");
