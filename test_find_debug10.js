// The bug: u[o ? t[r] : r] returns undefined when o is undefined and r is 2
// This should be u[2] which should be 3 for u=[1,2,3,4]

var u = [1, 2, 3, 4];
var o;
var r = 2;
var t = ["0", "1", "2", "3"];

console.log("o:", o);
console.log("o is undefined:", o === undefined);
console.log("Boolean(o):", Boolean(o));

// Direct test
console.log("o ? 'yes' : 'no':", o ? "yes" : "no");
console.log("u[r]:", u[r]);
console.log("u[2]:", u[2]);

// The exact expression
var result1 = o ? t[r] : r;
console.log("o ? t[r] : r:", result1);
console.log("u[result1]:", u[result1]);

var result2 = u[o ? t[r] : r];
console.log("u[o ? t[r] : r]:", result2);

// What if o is declared but never assigned?
console.log("=== var o test ===");
(function() {
    var o;
    var u = [10, 20, 30];
    var r = 1;
    console.log("o:", o);
    console.log("u[r]:", u[r]);
    console.log("o?1:r:", o ? 1 : r);
    console.log("u[o?1:r]:", u[o ? 1 : r]);
})();

// What about with -1 < r check first?
console.log("=== combined test ===");
(function() {
    var u = [1, 2, 3, 4];
    var o;
    var r = 2;
    if (-1 < r) {
        console.log("in branch, o:", o, "r:", r);
        console.log("u[o ? 'x' : r]:", u[o ? "x" : r]);
    }
})();
