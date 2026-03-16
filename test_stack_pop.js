// Test stack push/pop pattern like Vue's ancestors array
var stack = [];

// Push parent nodes
stack.push({ type: 0, tag: "root", children: [] });
stack.push({ type: 1, tag: "p1", children: [] });

// Pop top
var top = stack.pop();
console.log("popped:", top.tag, "stack.length:", stack.length);
console.log("stack[0].tag:", stack[0].tag);

// Add children to remaining parent
stack[stack.length - 1].children.push({ type: 5, content: "a" });
console.log("parent children:", stack[0].children.length);

// Push another child
stack.push({ type: 1, tag: "p2", children: [] });
var top2 = stack.pop();
console.log("popped2:", top2.tag);
stack[stack.length - 1].children.push({ type: 5, content: "b" });
console.log("parent children after:", stack[0].children.length);

// Check all children
for (var i = 0; i < stack[0].children.length; i++) {
    var c = stack[0].children[i];
    if (c === undefined) {
        console.log("BUG: child[" + i + "] is undefined!");
    } else {
        console.log("child[" + i + "].content:", c.content);
    }
}

console.log("PASS");
