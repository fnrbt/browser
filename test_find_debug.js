// Debug _.find
var arr = [1, 2, 3, 4];

// Test the callback first
var cb = function(n) { return n > 2; };
console.log("cb(1):", cb(1));
console.log("cb(3):", cb(3));

// Manual find
function myFind(arr, fn) {
    for (var i = 0; i < arr.length; i++) {
        if (fn(arr[i])) return arr[i];
    }
}
console.log("myFind:", myFind(arr, cb));

// Now lodash find
var result = _.find(arr, cb);
console.log("_.find:", result);
console.log("typeof _.find:", typeof _.find);

// Test with simpler predicate
var result2 = _.find([10, 20, 30], function(n) { return n === 20; });
console.log("_.find(===20):", result2);
