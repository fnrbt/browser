// Between E and F, u gets corrupted. The only code is: if (!isArrLike) { ... }
// Let's test with and without the if block

// Test 1: no if block
var test1 = function(innerFn) {
    return function(t, r, e) {
        var u = Object(t);
        var isArrLike = true;
        var o;
        // No if block
        console.log("test1 u[0]:", u[0]);
        r = innerFn(t, r, e);
        return -1 < r ? u[r] : undefined;
    };
}(function(n, t, r) { return 2; });
console.log("test1:", test1([1,2,3,4], function(n){ return n > 2; }));

// Test 2: with if block (never entered)
var test2 = function(innerFn) {
    return function(t, r, e) {
        var u = Object(t);
        var isArrLike = true;
        var o;
        if (!isArrLike) {
            o = 1;
            t = 2;
            r = 3;
        }
        console.log("test2 u[0]:", u[0]);
        r = innerFn(t, r, e);
        return -1 < r ? u[r] : undefined;
    };
}(function(n, t, r) { return 2; });
console.log("test2:", test2([1,2,3,4], function(n){ return n > 2; }));

// Test 3: with if block + closure in it
var test3 = function(innerFn) {
    return function(t, r, e) {
        var u = Object(t);
        var isArrLike = true;
        var o;
        if (!isArrLike) {
            o = _.iteratee(r);
            t = _.keys(t);
            r = function(n) { return o(u[n], n, u); };  // closure captures u, o
        }
        console.log("test3 u[0]:", u[0]);
        r = innerFn(t, r, e);
        return -1 < r ? u[r] : undefined;
    };
}(function(n, t, r) { return 2; });
console.log("test3:", test3([1,2,3,4], function(n){ return n > 2; }));
