// Same pattern as test3 but with var instead of const
function test() {
    var fns = [];
    var x = 1;
    fns.push(function() { return x + y + z; });
    var y = 2;
    fns.push(function() { return x + y + z; });
    var z = 3;
    return fns[0]() + "," + fns[1]();
}
console.log("test:", test(), "(expected 6,6)");
