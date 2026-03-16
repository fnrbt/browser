// Test the ternary assignment + capture pattern
var result = (function(r) {
    typeof Date == "function"
        ? (q = Date, r.now = function() { return q.now(); })
        : (r.now = function() { return 0; });
    var q;
    console.log("q type: " + typeof q);
    console.log("r.now type: " + typeof r.now);
    console.log("r.now(): " + r.now());
    return r;
})({});
console.log("result.now(): " + result.now());
console.log("PASS");
