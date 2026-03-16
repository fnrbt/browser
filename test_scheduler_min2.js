// Even more minimal - just the var capture pattern
var result = (function() {
    var q;
    q = Date;
    var fn = function() { return q.now(); };
    console.log("q type: " + typeof q);
    console.log("q.now type: " + typeof q.now);
    console.log("fn(): " + fn());
    return fn;
})();
console.log("result(): " + result());
console.log("PASS");
