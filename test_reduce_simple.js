// Test basic reduce
var arr = [1, 2, 3];
var sum = 0;
for (var i = 0; i < arr.length; i++) {
    sum = sum + arr[i];
}
console.log("for loop sum:", sum);

// Test with forEach callback
var sum2 = 0;
arr.forEach(function(v) { sum2 = sum2 + v; });
console.log("forEach sum:", sum2);

// Test _.reduce pattern
function reduce(arr, fn, init) {
    var acc = init;
    for (var i = 0; i < arr.length; i++) {
        acc = fn(acc, arr[i], i, arr);
    }
    return acc;
}
var sum3 = reduce([1,2,3], function(s, n) { return s + n; }, 0);
console.log("custom reduce:", sum3);
console.log("OK");
