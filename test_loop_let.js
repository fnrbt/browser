// Test let inside loop (same per-iteration semantics as const)
function test1() {
    var results = [];
    for (var i = 0; i < 3; i++) {
        let val = i * 10;
        results.push(function() { return val; });
    }
    return results[0]() + "," + results[1]() + "," + results[2]();
}
console.log("test1:", test1(), "(expected 0,10,20)");

// Closure mutates the let variable per-iteration
function test2() {
    var results = [];
    for (var i = 0; i < 3; i++) {
        let count = 0;
        results.push(function() { count++; return count; });
    }
    // Each closure has its own `count`
    results[0](); results[0](); results[0]();
    results[1]();
    return results[0]() + "," + results[1]() + "," + results[2]();
}
console.log("test2:", test2(), "(expected 4,2,1)");

// for-let init creates per-iteration binding
function test3() {
    var results = [];
    for (let i = 0; i < 3; i++) {
        results.push(function() { return i; });
    }
    return results[0]() + "," + results[1]() + "," + results[2]();
}
console.log("test3:", test3(), "(expected 0,1,2)");

// Nested: for-let init + const body
function test4() {
    var results = [];
    for (let i = 0; i < 3; i++) {
        const doubled = i * 2;
        results.push(function() { return i + ":" + doubled; });
    }
    return results[0]() + "," + results[1]() + "," + results[2]();
}
console.log("test4:", test4(), "(expected 0:0,1:2,2:4)");
