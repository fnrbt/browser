// Test array operations that Vue's compiler uses
var arr = [1, 2, 3, 4, 5];

// splice - remove middle element
var removed = arr.splice(2, 1);
console.log("splice result:", removed[0], "arr:", arr.length, arr[0], arr[1], arr[2], arr[3]);
// Expected: splice result: 3 arr: 4 1 2 4 5

// slice
var sliced = arr.slice(1, 3);
console.log("slice result:", sliced.length, sliced[0], sliced[1]);
// Expected: slice result: 2 2 4

// push returns length
var len = arr.push(6);
console.log("push returns:", len, "arr.length:", arr.length);

// Array with objects (like AST nodes)
var nodes = [];
nodes.push({ type: 1, tag: "p" });
nodes.push({ type: 2, content: "hello" });
nodes.push({ type: 1, tag: "span" });

for (var i = 0; i < nodes.length; i++) {
    console.log("node", i, "type:", nodes[i].type);
    if (nodes[i].type === undefined) {
        console.log("BUG: node", i, "has undefined type!");
    }
}

// Test pop
var last = nodes.pop();
console.log("popped type:", last.type, "remaining:", nodes.length);

// Test concat and access
var more = nodes.concat([{ type: 5, expr: "a" }]);
for (var i = 0; i < more.length; i++) {
    console.log("more", i, "type:", more[i].type);
}

console.log("PASS");
