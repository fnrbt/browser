// Exact lodash _.find with g, M, Dn from lodash
// But adding logging

// Use actual lodash g,M,Dn
// g = _.iteratee (confirmed: o.iteratee=g)
// M = isArrayLike
// Dn = _.keys

// Re-implement An EXACTLY as lodash, using lodash's own g
var myAn = function(n) {
    return function(t, r, e) {
        var u = Object(t);
        if (!_.isArray(t) && typeof t === "object") {
            // non-array object path
            var o = _.iteratee(r);
            t = _.keys(t);
            r = function(n) { return o(u[n], n, u); };
        }
        r = n(t, r, e);
        return -1 < r ? u[o ? t[r] : r] : undefined;
    };
}(function(n, t, r) {
    var e = null == n ? 0 : n.length;
    if (!e) return -1;
    r = null == r ? 0 : Number(r);
    if (0 > r) r = Math.max(e + r, 0);
    // This is the critical part - labeled break with t=g(t)
    // In lodash: t=g(t)  where g=baseIteratee
    t = _.iteratee(t);
    e = n.length;
    r += -1;
    n: {
        for (; ++r < e;) {
            if (t(n[r], r, n)) {
                n = r;
                break n;
            }
        }
        n = -1;
    }
    return n;
});

console.log("myAn type:", typeof myAn);
var r1 = myAn([1,2,3,4], function(n) { return n > 2; });
console.log("myAn result:", r1);

// Now test with actual _.find
console.log("_.find result:", _.find([1,2,3,4], function(n) { return n > 2; }));

// The difference must be in the M function or how the inner calls interact
// Let me also check: does lodash's internal mn (forEach) work?
var sum = 0;
_.forEach([1,2,3], function(n) { sum += n; });
console.log("forEach sum:", sum);

// Does _.map work?
console.log("map:", _.map([1,2,3], function(n) { return n * 2; }).join(","));

// These work (from earlier test). So the issue is specific to find.
// Let me check if the issue is with the IIFE and variable scoping
