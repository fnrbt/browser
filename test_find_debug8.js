// Isolating: does wrapping the predicate via _.iteratee break things?
var pred = function(n) { return n > 2; };
var wrapped = _.iteratee(pred);
console.log("pred === wrapped:", pred === wrapped);
console.log("pred(1):", pred(1));
console.log("pred(3):", pred(3));
console.log("wrapped(1):", wrapped(1));
console.log("wrapped(3):", wrapped(3));

// The IIFE pattern - calling the function returned by the IIFE immediately
var findIndex = function(n, t, r) {
    var e = null == n ? 0 : n.length;
    if (!e) return -1;
    r = null == r ? 0 : Number(r);
    if (0 > r) r = Math.max(e + r, 0);
    // Does t=_.iteratee(t) return the same function?
    console.log("before iteratee: typeof t =", typeof t);
    t = _.iteratee(t);
    console.log("after iteratee: typeof t =", typeof t);
    e = n.length;
    r += -1;
    var result = -1;
    while (++r < e) {
        var val = n[r];
        console.log("testing r=" + r + " val=" + val);
        var testResult = t(val, r, n);
        console.log("  t(" + val + ") =", testResult);
        if (testResult) {
            result = r;
            break;
        }
    }
    return result;
};

var idx = findIndex([1,2,3,4], function(n) { return n > 2; }, 0);
console.log("findIndex:", idx);
