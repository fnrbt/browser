// Test basic for-of with arrays and sets
var sum = 0;
for (var x of [1, 2, 3]) sum += x;
console.log("array sum: " + sum);

var items = [];
for (var item of new Set([10, 20, 30])) items.push(item);
console.log("set items: " + items.join(","));

// Test for-of with string
var chars = [];
for (var c of "abc") chars.push(c);
console.log("string chars: " + chars.join(","));

console.log("PASS");
