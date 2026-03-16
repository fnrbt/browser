// Test: accessing element [0] of empty array
var arr = [];
console.log("empty arr[0]:", arr[0]);
console.log("empty arr[0] === undefined:", arr[0] === undefined);
console.log("empty arr[0] || 'fallback':", arr[0] || "fallback");

// After unshift and shift
arr.unshift("a");
arr.unshift("b");
console.log("after 2 unshifts:", arr[0], arr[1], arr.length);
arr.shift();
console.log("after 1 shift:", arr[0], arr.length);
arr.shift();
console.log("after 2 shifts:", arr[0], arr.length);
console.log("arr[0] === undefined:", arr[0] === undefined);
console.log("arr[0] || 'fallback':", arr[0] || "fallback");

// Test with objects
var objArr = [];
objArr.unshift({ tag: "a" });
objArr.unshift({ tag: "b" });
var s1 = objArr.shift();
console.log("shift1:", s1.tag, "remaining:", objArr.length, "[0]:", objArr[0].tag);
var s2 = objArr.shift();
console.log("shift2:", s2.tag, "remaining:", objArr.length, "[0]:", objArr[0]);
console.log("objArr[0] || null:", objArr[0] || null);

console.log("PASS");
