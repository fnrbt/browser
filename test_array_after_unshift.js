// Test array element access after unshift/shift operations
// Vue's parser does children.push() while also using unshift/shift on a different array

var parent = { children: [] };
var stack = [];

// Simulate parsing two elements
// First element
var elem1 = { type: 1, tag: "p" };
parent.children.push(elem1);
stack.unshift(elem1);
// ... parse content ...
stack.shift();

// Check parent.children after first element
console.log("after elem1: children.length =", parent.children.length);
console.log("children[0] =", parent.children[0] === undefined ? "UNDEF" : parent.children[0].tag);

// Second element
var elem2 = { type: 1, tag: "span" };
parent.children.push(elem2);
stack.unshift(elem2);
stack.shift();

// Check parent.children after both
console.log("after elem2: children.length =", parent.children.length);
console.log("children[0] =", parent.children[0] === undefined ? "UNDEF" : parent.children[0].tag);
console.log("children[1] =", parent.children[1] === undefined ? "UNDEF" : parent.children[1].tag);

// Now do what oX does - iterate and access .type
for (var i = 0; i < parent.children.length; i++) {
    var child = parent.children[i];
    if (child === undefined) {
        console.log("BUG at index", i);
    } else {
        console.log("child[" + i + "].type =", child.type);
    }
}

// Test with many more elements
var bigParent = { children: [] };
var bigStack = [];
for (var n = 0; n < 20; n++) {
    var elem = { type: n, tag: "e" + n };
    bigParent.children.push(elem);
    bigStack.unshift(elem);
    bigStack.shift();
}
console.log("big parent children:", bigParent.children.length);
var allOk = true;
for (var i = 0; i < bigParent.children.length; i++) {
    if (bigParent.children[i] === undefined) {
        console.log("BIG BUG at index", i);
        allOk = false;
    }
}
if (allOk) console.log("all big children OK");

console.log("PASS");
