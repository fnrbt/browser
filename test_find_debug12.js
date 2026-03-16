// Focus: is u = Object(t) returning a proper array?
var t = [1, 2, 3, 4];
var u = Object(t);
console.log("u === t:", u === t);
console.log("u[0]:", u[0]);
console.log("u.length:", u.length);

// What about in a function?
var test1 = function(t) {
    var u = Object(t);
    console.log("test1 u[0]:", u[0]);
    console.log("test1 u.length:", u.length);
    console.log("test1 u === t:", u === t);
    return u;
};
test1([10, 20, 30]);

// What if isArrLike check is added?
var test2 = function(t) {
    var u = Object(t);
    var isArrLike = true;
    var o;
    if (!isArrLike) {
        o = "something";
    }
    console.log("test2 u[0]:", u[0]);
    return u;
};
test2([10, 20, 30]);

// What if we call another function that takes t?
var inner = function(n, t2) {
    return 42;
};
var test3 = function(t) {
    var u = Object(t);
    var r = inner(t, function(){});
    console.log("test3 u[0]:", u[0]);
    console.log("test3 u.length:", u.length);
    return u;
};
test3([10, 20, 30]);

// What about with the real findIndex that mutates n?
var findIndex2 = function(n, t, r) {
    n = 42; // mutate n
    return 1;
};
var test4 = function(t) {
    var u = Object(t);
    console.log("test4 before inner: u[0]:", u[0], "u.length:", u.length);
    var r = findIndex2(t, function(){}, 0);
    console.log("test4 after inner: u[0]:", u[0], "u.length:", u.length);
    return u;
};
test4([10, 20, 30]);

// With IIFE wrapping
var test5 = function(innerFn) {
    return function(t) {
        var u = Object(t);
        console.log("test5 u[0]:", u[0], "u.length:", u.length);
        var r = innerFn(t, function(){}, 0);
        console.log("test5 after: u[0]:", u[0], "u.length:", u.length);
        return u;
    };
}(function(n, t, r) {
    n = 42;
    return 1;
});
test5([10, 20, 30]);
