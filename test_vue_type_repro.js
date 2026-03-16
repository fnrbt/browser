// Simulate Vue's AST child iteration pattern
// Vue creates AST nodes with .type and iterates children

var children = [
    { type: 1, tag: "p", children: [{ type: 5, content: { type: 4, content: "a" } }] },
    { type: 1, tag: "p", children: [{ type: 5, content: { type: 4, content: "b" } }] }
];

// This is what Vue's compiler does - iterate children and check .type
for (var i = 0; i < children.length; i++) {
    var child = children[i];
    console.log("child.type =", child.type, "tag =", child.tag);
    for (var j = 0; j < child.children.length; j++) {
        var inner = child.children[j];
        console.log("  inner.type =", inner.type, "content.type =", inner.content.type);
    }
}
console.log("PASS");
