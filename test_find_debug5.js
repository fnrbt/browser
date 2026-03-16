// The lodash M function (isArrayLike):
// function M(n){var t;return(t=null!=n)&&(t=n.length,t=typeof t=="number"&&-1<t&&0==t%1&&9007199254740991>=t),t&&!U(n)}
// U = isFunction

// Let's test M-like logic on an array
var arr = [1, 2, 3, 4];
var t;
t = (null != arr);
console.log("null check:", t);
if (t) {
    t = arr.length;
    console.log("length:", t);
    t = typeof t == "number" && -1 < t && 0 == t % 1 && 9007199254740991 >= t;
    console.log("length check:", t);
}
console.log("isFunction:", _.isFunction(arr));
console.log("M result:", t && !_.isFunction(arr));

// The g function (iteratee) - creates the iteratee function
// In lodash: g = baseIteratee
// For a function input, g should just return it
// Let's see: g = o.iteratee = xn
// xn = X (identity) earlier... wait
// Let me check: xn=X means iteratee is identity?
// No, xn is set to baseIteratee

// Let me trace what _.iteratee does with a function
var pred = function(n) { return n > 2; };
var it = _.iteratee(pred);
console.log("iteratee === pred:", it === pred);
console.log("it(1):", it(1));
console.log("it(3):", it(3));

// What about the Dn function (keys)?
// Dn=function(n){return M(n)?I(n):_n(n)}
// I = arrayLikeKeys (generates 0,1,2,...), _n = baseKeys
var keys = _.keys(arr);
console.log("keys:", keys.join(","));

// OK let me try to exactly replicate An step by step
// First: g(r) where r is our predicate
var gResult = _.iteratee(function(n) { return n > 2; });
console.log("g(r) type:", typeof gResult);
console.log("g(r)(1):", gResult(1));
console.log("g(r)(3):", gResult(3));

// The problem might be in how the comma operator interacts
// In lodash: (t=n.length,t=typeof t=="number"&&...)
// This is a sequence of assignments separated by commas inside ()
// Is this being parsed correctly?
var commaTest = (function() {
    var t;
    return (t = 5, t = t > 3);
})();
console.log("comma assign test:", commaTest);

// Another thing: the `n:{}` labeled block in lodash find
// for(t=g(t),e=n.length,r+=-1;++r<e;)if(t(n[r],r,n)){n=r;break n}n=-1
// The `n` label shadows the `n` parameter!
// When we do `break n`, n is the label. When we do `n=r`, n is the variable.
// Let's test this pattern:
var shadowTest = function(n) {
    n: {
        for (var i = 0; i < 3; i++) {
            if (i === 1) {
                n = i;
                break n;
            }
        }
        n = -1;
    }
    return n;
};
console.log("shadow test:", shadowTest([10,20,30]));
