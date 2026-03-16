// Test unshift/shift pattern that Vue uses for ancestors stack
var stack = [];

// Push root parent
stack.unshift({ tag: "root", children: [] });
console.log("after unshift root: length=" + stack.length + " [0]=" + stack[0].tag);

// Push p1
stack.unshift({ tag: "p1", children: [] });
console.log("after unshift p1: length=" + stack.length + " [0]=" + stack[0].tag + " [1]=" + stack[1].tag);

// Access current parent
console.log("current parent (stack[0]):", stack[0].tag);

// Add child to current parent
stack[0].children.push({ type: 2, content: "hello" });
console.log("p1 children:", stack[0].children.length);

// Shift (pop p1)
var popped = stack.shift();
console.log("shifted:", popped.tag, "remaining:", stack.length, "[0]=" + stack[0].tag);
console.log("popped children:", popped.children.length, popped.children[0].content);

// Push p2
stack.unshift({ tag: "p2", children: [] });
console.log("after unshift p2: length=" + stack.length + " [0]=" + stack[0].tag + " [1]=" + stack[1].tag);

// Add child
stack[0].children.push({ type: 2, content: "world" });

// Shift (pop p2)
var popped2 = stack.shift();
console.log("shifted2:", popped2.tag, "remaining:", stack.length);
console.log("popped2 children:", popped2.children.length, popped2.children[0].content);

// Add both popped nodes to root
stack[0].children.push(popped);
stack[0].children.push(popped2);
console.log("root children:", stack[0].children.length);
for (var i = 0; i < stack[0].children.length; i++) {
    console.log("  child[" + i + "]:", stack[0].children[i].tag);
}

console.log("PASS");
