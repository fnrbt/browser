// Test: let vs const closure capture
function testLet() {
    var fn = function() { return x; };
    let x = 42;
    return fn();
}
function testConst() {
    var fn = function() { return x; };
    const x = 42;
    return fn();
}
function testVar() {
    var fn = function() { return x; };
    var x = 42;
    return fn();
}
console.log("let:", testLet(), "(expected 42)");
console.log("const:", testConst(), "(expected 42)");
console.log("var:", testVar(), "(expected 42)");
