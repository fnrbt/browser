// Minimal reproduction: closure in dead branch corrupts captured variable

// Without closure
var test1 = function(t) {
    var u = t;
    if (false) {
        var x = 1;
    }
    return u;
};
console.log("test1:", test1(42));

// With closure that captures u (dead branch)
var test2 = function(t) {
    var u = t;
    if (false) {
        var fn = function() { return u; };
    }
    return u;
};
console.log("test2:", test2(42));

// With closure that captures u and another var
var test3 = function(t) {
    var u = t;
    var o;
    if (false) {
        var fn = function() { return o + u; };
    }
    return u;
};
console.log("test3:", test3(42));

// The issue might be with how boxing is done
// Let's check if a captured var works in a live branch
var test4 = function(t) {
    var u = t;
    var fn = function() { return u; };
    return fn();
};
console.log("test4:", test4(42));

// And: captured var with dead branch closure + live branch use
var test5 = function(t) {
    var u = t;
    if (false) {
        var fn = function() { return u; };
    }
    var fn2 = function() { return u; };
    return fn2();
};
console.log("test5:", test5(42));
