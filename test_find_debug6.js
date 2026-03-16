// The inner findIndex function in lodash:
// function(n,t,r){
//   var e=null==n?0:n.length;
//   if(!e)return-1;
//   r=null==r?0:Fn(r);    // Fn=Number
//   0>r&&(r=jn(e+r,0));   // jn=Math.max
//   n:{for(t=g(t),e=n.length,r+=-1;++r<e;)if(t(n[r],r,n)){n=r;break n}n=-1}
//   return n
// }
//
// The outer wrapper for arrays:
// function(t,r,e){
//   var u=Object(t);
//   if(!M(t)){...}  // skipped for arrays
//   return r=n(t,r,e), -1<r ? u[o?t[r]:r] : Z
//   // For arrays: o is undefined, so u[r]
// }

// Wait - o is only set in the !M(t) branch. For arrays M(t) is true,
// so !M(t) is false, o is never set, so it's undefined.
// Then: u[o?t[r]:r] = u[undefined?t[r]:r] = u[r]
// But u = Object(t) = t (for arrays). So u[r] = t[r]
// And r was reassigned to the result of n(t,r,e) = the index.
// So u[r] should be t[index]. That's correct.

// BUT WAIT: The inner function does n=r (reassigns n to the index)
// and returns n. So after the inner function:
// r = n(t, r, e) = index (like 2)
// Then: u[r] = u[2] = 3 (for [1,2,3,4] looking for >2)
// That should work!

// Let me test just the inner function pattern:
var findIndex = function(n, t, r) {
    var e = null == n ? 0 : n.length;
    if (!e) return -1;
    r = null == r ? 0 : Number(r);
    if (0 > r) r = Math.max(e + r, 0);
    n: {
        for (t = t, e = n.length, r += -1; ++r < e;) {
            if (t(n[r], r, n)) {
                n = r;
                break n;
            }
        }
        n = -1;
    }
    return n;
};

var idx = findIndex([1,2,3,4], function(n){ return n > 2; }, 0);
console.log("findIndex:", idx);

// Now test the wrapper
var An = function(searchFn) {
    return function(t, r, e) {
        var u = Object(t);
        // M(t) is true for arrays, so we skip the if body
        // o is undefined
        var o;  // explicitly undefined
        r = searchFn(t, r, e);
        console.log("searchFn returned:", r);
        console.log("-1 < r:", -1 < r);
        if (-1 < r) {
            console.log("o:", o, "o?:", o ? "truthy" : "falsy");
            console.log("u[r]:", u[r]);
            return u[o ? t[r] : r];
        }
        return undefined;
    };
}(findIndex);

var result = An([1,2,3,4], function(n){ return n > 2; });
console.log("An result:", result);
