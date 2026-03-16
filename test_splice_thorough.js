// Thorough splice test - Vue uses splice to remove children
var arr = [
    { type: 1, tag: "p1" },
    { type: 2, content: "\n" },
    { type: 1, tag: "p2" },
    { type: 2, content: "\n" },
    { type: 1, tag: "p3" }
];

// Remove whitespace text nodes (type 2) like Vue does
// Vue iterates children and removes certain nodes during transform
for (var i = arr.length - 1; i >= 0; i--) {
    if (arr[i].type === 2) {
        arr.splice(i, 1);
    }
}
console.log("after remove whitespace:", arr.length);
for (var i = 0; i < arr.length; i++) {
    console.log("  [" + i + "]:", arr[i] === undefined ? "UNDEF" : arr[i].tag);
}

// Test splice from front
var arr2 = [1, 2, 3, 4, 5];
arr2.splice(0, 1);
console.log("splice front:", JSON.stringify(arr2)); // [2,3,4,5]

// Test splice from middle
var arr3 = [1, 2, 3, 4, 5];
arr3.splice(2, 1);
console.log("splice middle:", JSON.stringify(arr3)); // [1,2,4,5]

// Test splice multiple
var arr4 = [1, 2, 3, 4, 5];
arr4.splice(1, 3);
console.log("splice multi:", JSON.stringify(arr4)); // [1,5]

// Test Vue's exact pattern: iterate forward and splice
var children = [
    { type: 1, tag: "a" },
    { type: 2, content: " " },
    { type: 1, tag: "b" },
    { type: 2, content: " " },
    { type: 1, tag: "c" }
];

// Forward iteration with splice (like Vue's removeNode)
var i = 0;
while (i < children.length) {
    if (children[i].type === 2) {
        children.splice(i, 1);
        // Don't increment i since next element shifted down
    } else {
        i++;
    }
}
console.log("forward splice result:", children.length);
for (var j = 0; j < children.length; j++) {
    console.log("  [" + j + "]:", children[j] === undefined ? "UNDEF" : children[j].tag);
}

// Check no undefined holes
var hasUndef = false;
for (var j = 0; j < children.length; j++) {
    if (children[j] === undefined) hasUndef = true;
}
console.log("has undefined:", hasUndef);

console.log("PASS");
