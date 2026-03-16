// Debug _.find step by step
// _.find uses Array.prototype.findIndex internally
// Let's check if findIndex works

var arr = [1, 2, 3, 4];

// Does Array.prototype.findIndex exist?
console.log("findIndex type:", typeof arr.findIndex);

// Manual findIndex equivalent
var idx = -1;
for (var i = 0; i < arr.length; i++) {
    if (arr[i] > 2) { idx = i; break; }
}
console.log("manual findIndex:", idx);

// Test lodash internals step by step
// M = isArrayLike
console.log("isArray:", _.isArray(arr));

// Dn = keys
console.log("keys:", _.keys(arr).join(","));

// The internal find calls g(r) to create iteratee
// Let's see what g does with a function
var iteratee = _.iteratee(function(n) { return n > 2; });
console.log("iteratee type:", typeof iteratee);
if (typeof iteratee === "function") {
    console.log("iteratee(1):", iteratee(1));
    console.log("iteratee(3):", iteratee(3));
}

// Check if Object(arr) works
var wrapped = Object(arr);
console.log("Object(arr) === arr:", wrapped === arr);
console.log("Object(arr).length:", wrapped.length);

// lodash find does a for loop: for(t=g(t), e=n.length, r+=-1; ++r<e;) if(t(n[r],r,n)){...}
// Let's simulate that
var t = _.iteratee(function(n) { return n > 2; });
var e = arr.length;
var r = 0;
r += -1;
var foundIdx = -1;
while (++r < e) {
    if (t(arr[r], r, arr)) {
        foundIdx = r;
        break;
    }
}
console.log("simulated findIdx:", foundIdx);
console.log("simulated result:", foundIdx >= 0 ? arr[foundIdx] : undefined);
