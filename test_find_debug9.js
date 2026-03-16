// Test with the EXACT labeled block pattern from lodash
var findIndex2 = function(n, t, r) {
    var e = null == n ? 0 : n.length;
    if (!e) return -1;
    r = null == r ? 0 : Number(r);
    if (0 > r) r = Math.max(e + r, 0);
    t = _.iteratee(t);
    e = n.length;
    r += -1;
    // Exact lodash pattern:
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
};

console.log("findIndex2:", findIndex2([1,2,3,4], function(n){ return n > 2; }, 0));

// Now the wrapper
var An2 = function(innerFn) {
    return function(t, r, e) {
        var u = Object(t);
        // For arrays: skip the !M(t) branch
        r = innerFn(t, r, e);
        console.log("inner returned:", r, "typeof:", typeof r);
        console.log("-1 < r:", -1 < r);
        if (-1 < r) {
            console.log("u[r]:", u[r]);
            return u[r];
        }
        return undefined;
    };
}(findIndex2);

console.log("An2:", An2([1,2,3,4], function(n){ return n > 2; }));

// Test: what if the M check is not being skipped?
// Let's add the M check
var An3 = function(innerFn) {
    return function(t, r, e) {
        var u = Object(t);
        var isArrLike = (function(n) {
            var len;
            return (len = null != n) && (len = n.length, len = typeof len == "number" && -1 < len && 0 == len % 1 && 9007199254740991 >= len), len && typeof n !== "function";
        })(t);
        console.log("isArrLike:", isArrLike);
        var o;
        if (!isArrLike) {
            o = _.iteratee(r);
            t = _.keys(t);
            r = function(n) { return o(u[n], n, u); };
        }
        r = innerFn(t, r, e);
        console.log("inner returned:", r);
        return -1 < r ? u[o ? t[r] : r] : undefined;
    };
}(findIndex2);

console.log("An3:", An3([1,2,3,4], function(n){ return n > 2; }));
