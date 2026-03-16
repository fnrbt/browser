// Minimizing An3 - something subtle is wrong
var findIndex2 = function(n, t, r) {
    var e = null == n ? 0 : n.length;
    if (!e) return -1;
    r = null == r ? 0 : Number(r);
    if (0 > r) r = Math.max(e + r, 0);
    t = _.iteratee(t);
    e = n.length;
    r += -1;
    n: {
        for (; ++r < e;) {
            if (t(n[r], r, n)) { n = r; break n; }
        }
        n = -1;
    }
    return n;
};

// An3 with extra logging
var An3 = function(innerFn) {
    return function(t, r, e) {
        var u = Object(t);
        var isArrLike = true; // Hardcode to true to simplify
        var o;
        if (!isArrLike) {
            o = _.iteratee(r);
            t = _.keys(t);
            r = function(n) { return o(u[n], n, u); };
        }
        console.log("before inner call: typeof r:", typeof r, "typeof t:", typeof t);
        r = innerFn(t, r, e);
        console.log("after inner call: r =", r, "typeof r:", typeof r);
        console.log("o:", o, "typeof o:", typeof o);
        console.log("-1 < r:", -1 < r);
        if (-1 < r) {
            console.log("u:", u[0], u[1], u[2], u[3]);
            console.log("u.length:", u.length);
            var idx = o ? t[r] : r;
            console.log("idx:", idx, "typeof idx:", typeof idx);
            console.log("u[idx]:", u[idx]);
            return u[idx];
        }
        return undefined;
    };
}(findIndex2);

console.log("An3:", An3([1,2,3,4], function(n){ return n > 2; }));
