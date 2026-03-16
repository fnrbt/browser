// Reproduce An pattern from lodash
// An = function(n){ return function(t,r,e){ ... use n ... } }(searchFn)

// Simplified: the outer function captures `n` (the search function)
var An = function(n) {
    return function(t, r, e) {
        console.log("inner called, typeof n:", typeof n);
        var result = n(t, r, e);
        console.log("search result:", result);
        return result >= 0 ? t[result] : undefined;
    };
}(function(arr, pred, offset) {
    // Simple linear search
    for (var i = 0; i < arr.length; i++) {
        if (pred(arr[i], i, arr)) return i;
    }
    return -1;
});

console.log("An type:", typeof An);
var r = An([1,2,3,4], function(n){ return n > 2; }, 0);
console.log("An result:", r);

// Now test with the ACTUAL lodash pattern (more faithfully)
var An2 = function(n) {
    return function(t, r, e) {
        var u = Object(t);
        // M(t) - isArrayLike - true for arrays
        var isArrLike = typeof t === "object" && t !== null && typeof t.length === "number";
        if (!isArrLike) {
            // Would transform for objects
        }
        // Call the inner search function
        r = n(t, r, e);
        return -1 < r ? u[r] : undefined;
    };
}(function(n, t, r) {
    var e = n == null ? 0 : n.length;
    if (!e) return -1;
    r = r == null ? 0 : r;
    if (r < 0) r = Math.max(e + r, 0);
    r += -1;
    while (++r < e) {
        if (t(n[r], r, n)) {
            return r;
        }
    }
    return -1;
});

console.log("An2 type:", typeof An2);
var r2 = An2([1,2,3,4], function(n){ return n > 2; }, 0);
console.log("An2 result:", r2);
