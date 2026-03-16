// Test: const captured by closure created BEFORE const declaration
function test1() {
    var fn = function() { return x; };
    const x = 42;
    return fn();
}
console.log("test1:", test1(), "(expected 42)");

// Test: const in same scope used by later function
function test2() {
    const a = 10;
    var fn = function() { return a + b; };
    const b = 20;
    return fn();
}
console.log("test2:", test2(), "(expected 30)");

// Test: multiple const captured
function test3() {
    var fns = [];
    const x = 1;
    fns.push(function() { return x + y + z; });
    const y = 2;
    fns.push(function() { return x + y + z; });
    const z = 3;
    return fns[0]() + "," + fns[1]();
}
console.log("test3:", test3(), "(expected 6,6)");

// Test: const in loop body
function test4() {
    var results = [];
    for (var i = 0; i < 3; i++) {
        const val = i * 10;
        results.push(function() { return val; });
    }
    return results[0]() + "," + results[1]() + "," + results[2]();
}
console.log("test4:", test4(), "(expected 0,10,20)");
