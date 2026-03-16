// Trace into lodash find
// In lodash: An = function(n){return function(t,r,e){
//   var u=Object(t);
//   if(!M(t)){var o=g(r);t=Dn(t),r=function(n){return o(u[n],n,u)}}
//   return r=n(t,r,e),-1<r?u[o?t[r]:r]:Z
// }}(function(n,t,r){...findIndex...})

// M = isArrayLike function. Let's check what it returns.
// In lodash core, M is bound earlier. Let's see if arrays pass M test.

// Let's add some logging by wrapping _.find
var origFind = _.find;
console.log("typeof origFind:", typeof origFind);

// Test: does lodash consider [1,2,3,4] as array-like?
// isArrayLike checks: not function, length is a valid length
console.log("isArray([1,2,3,4]):", _.isArray([1,2,3,4]));

// Check what g() (iteratee) does
console.log("iteratee fn:", typeof _.iteratee(function(n){ return n > 2; }));

// Let's try _.find with a very simple case
console.log("find_simple:", _.find([10, 20, 30], function(n) { return n === 20; }));

// Try _.find with string matching
console.log("find_str:", _.find(["a", "b", "c"], function(s) { return s === "b"; }));

// Try the inner findIndex part manually using lodash internal
// The findIndex part: for(t=g(t),e=n.length,r+=-1;++r<e;)if(t(n[r],r,n)){n=r;break n}n=-1
// This uses `break n` which is a labeled break. Let me test that pattern.
var testLabeledBreak = function() {
    var arr = [1, 2, 3, 4];
    var pred = function(n) { return n > 2; };
    var e = arr.length;
    var r = 0;
    r += -1;
    n: {
        for (; ++r < e;) {
            if (pred(arr[r], r, arr)) {
                arr = r; // lodash reassigns n to the index
                break n;
            }
        }
        arr = -1;
    }
    return arr;
};
console.log("labeled break result:", testLabeledBreak());

// Check if labeled break to block works
var labelTest = function() {
    var result = -1;
    outer: {
        result = 42;
        break outer;
        result = 99;
    }
    return result;
};
console.log("label test:", labelTest());
