// Minimal closbox test: non-escaping function references escaping sibling
function make() {
    function Foo() { this.x = 1; }
    function bar() { return new Foo(); }
    Foo.prototype.hello = function() { return 42; };
    return bar();
}
var obj = make();
console.log("x=" + obj.x);
console.log("hello=" + obj.hello());
