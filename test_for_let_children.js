// Test for-let pattern with children array access
var node = { type: 0, children: [] };
for (var j = 0; j < 5; j++) {
    node.children.push({ type: j + 1, value: "v" + j });
}

// Pattern 1: for(let i) with function call inside
function processChild(child, ctx) {
    if (child === undefined) {
        console.log("BUG: processChild got undefined");
        return -1;
    }
    return child.type;
}

var results = [];
for (let i = 0; i < node.children.length; i++) {
    let result = processChild(node.children[i], {});
    results.push(result);
}
console.log("results:", JSON.stringify(results));

// Pattern 2: nested for-let with children of children
var root = { type: 0, children: [] };
for (var j = 0; j < 3; j++) {
    var child = { type: 1, children: [] };
    for (var k = 0; k < 2; k++) {
        child.children.push({ type: 5, content: "c" + j + k });
    }
    root.children.push(child);
}

for (let i = 0; i < root.children.length; i++) {
    let child = root.children[i];
    console.log("child", i, "type:", child.type, "children:", child.children.length);
    for (let j = 0; j < child.children.length; j++) {
        let grandchild = child.children[j];
        if (grandchild === undefined) {
            console.log("BUG: grandchild undefined at", i, j);
        }
    }
}

console.log("PASS");
