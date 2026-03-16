// The failing An3 — add logging at each step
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

var An3 = function(innerFn) {
    return function(t, r, e) {
        console.log("A: t[0]=" + t[0] + " t.length=" + t.length);
        var u = Object(t);
        console.log("B: u[0]=" + u[0] + " u.length=" + u.length);
        console.log("C: u===t:", u === t);
        var isArrLike = true;
        console.log("D: u[0]=" + u[0] + " u.length=" + u.length);
        var o;
        console.log("E: u[0]=" + u[0] + " u.length=" + u.length);
        if (!isArrLike) {
            o = _.iteratee(r);
            t = _.keys(t);
            r = function(n) { return o(u[n], n, u); };
        }
        console.log("F: u[0]=" + u[0] + " u.length=" + u.length);
        r = innerFn(t, r, e);
        console.log("G: u[0]=" + u[0] + " u.length=" + u.length);
        console.log("H: r=" + r);
        return -1 < r ? u[o ? t[r] : r] : undefined;
    };
}(findIndex2);

console.log("result:", An3([1,2,3,4], function(n){ return n > 2; }));
