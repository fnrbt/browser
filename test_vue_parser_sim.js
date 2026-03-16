// Simulate Vue's template parser flow for "<p>a</p><p>b</p>"
// Using the exact unshift/shift/push pattern Vue uses

var oR = []; // ancestors stack (unshift at front)
var oS = { type: 0, tag: "root", children: [] }; // root node

function oq(node) {
    // Push child to current parent (front of ancestors, or root)
    var parent = oR[0] || oS;
    parent.children.push(node);
}

function openTag(tag) {
    var node = { type: 1, tag: tag, children: [] };
    oq(node); // push to parent's children
    oR.unshift(node); // push to ancestors
    return node;
}

function closeTag() {
    var node = oR.shift(); // pop from ancestors
    return node;
}

function addText(text) {
    var parent = oR[0] || oS;
    parent.children.push({ type: 2, content: text });
}

// Parse "<p>a</p><p>b</p>"
console.log("=== Parsing <p>a</p><p>b</p> ===");
openTag("p");
console.log("after open p1: ancestors:", oR.length, "root children:", oS.children.length);
addText("a");
console.log("after text a: p1.children:", oR[0].children.length);
closeTag();
console.log("after close p1: ancestors:", oR.length, "root children:", oS.children.length);

openTag("p");
console.log("after open p2: ancestors:", oR.length, "root children:", oS.children.length);
addText("b");
console.log("after text b: p2.children:", oR[0].children.length);
closeTag();
console.log("after close p2: ancestors:", oR.length, "root children:", oS.children.length);

// Verify root has 2 children
console.log("\n=== Results ===");
console.log("root children:", oS.children.length);
for (var i = 0; i < oS.children.length; i++) {
    var child = oS.children[i];
    if (child === undefined) {
        console.log("BUG: child[" + i + "] is undefined!");
    } else {
        console.log("child[" + i + "]:", child.tag, "type:", child.type, "textChildren:", child.children.length);
        for (var j = 0; j < child.children.length; j++) {
            if (child.children[j] === undefined) {
                console.log("  BUG: grandchild[" + j + "] is undefined!");
            } else {
                console.log("  text:", child.children[j].content);
            }
        }
    }
}

// Now simulate the oX traversal that accesses .type
console.log("\n=== oX traversal ===");
function traverseType(node) {
    console.log("node.type:", node.type, "tag:", node.tag || "text");
    if (node.children) {
        for (var i = 0; i < node.children.length; i++) {
            if (node.children[i] === undefined) {
                console.log("BUG: undefined child at index", i);
            } else {
                traverseType(node.children[i]);
            }
        }
    }
}
traverseType(oS);

console.log("PASS");
