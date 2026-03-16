// Test array element storage pattern that Vue uses
var children = [];
for (var i = 0; i < 10; i++) {
    children.push({ type: i + 1, tag: "node" + i });
}
console.log("length:", children.length);
for (var i = 0; i < children.length; i++) {
    var child = children[i];
    if (child === undefined) {
        console.log("BUG: children[" + i + "] is undefined!");
    } else {
        console.log("children[" + i + "].type =", child.type);
    }
}

// Test with nested arrays
var parent = { type: 0, children: [] };
parent.children.push({ type: 1, content: "a" });
parent.children.push({ type: 2, content: "b" });
parent.children.push({ type: 3, content: "c" });
for (var i = 0; i < parent.children.length; i++) {
    var c = parent.children[i];
    if (c === undefined) {
        console.log("BUG: nested children[" + i + "] is undefined!");
    } else {
        console.log("parent.children[" + i + "].type =", c.type);
    }
}

// Test splice pattern (Vue uses this in AST manipulation)
var nodes = [{ type: 1 }, { type: 2 }, { type: 3 }, { type: 4 }, { type: 5 }];
nodes.splice(1, 2); // Remove indices 1,2
console.log("after splice, length:", nodes.length);
for (var i = 0; i < nodes.length; i++) {
    if (nodes[i] === undefined) {
        console.log("BUG: after splice, nodes[" + i + "] is undefined!");
    } else {
        console.log("nodes[" + i + "].type =", nodes[i].type);
    }
}

console.log("PASS");
