// Most basic closure-before-assign pattern
function test1() {
    var x;
    var fn = function() { return x; };
    x = 42;
    return fn();
}
console.log("test1:", test1(), "(expected 42)");

// Closure in loop (this pattern is very common)
function test2() {
    var x = 0;
    var fn = function() { return x; };
    x = 42;
    return fn();
}
console.log("test2:", test2(), "(expected 42)");

// No closure - just verify assignment works
function test3() {
    var x;
    x = 42;
    return x;
}
console.log("test3:", test3(), "(expected 42)");

// Counter pattern - must work for any real code
function test4() {
    var count = 0;
    var inc = function() { count = count + 1; };
    var get = function() { return count; };
    inc();
    inc();
    inc();
    return get();
}
console.log("test4:", test4(), "(expected 3)");
