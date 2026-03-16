// Test shared mutable variables in closures - matches Vue's pattern exactly
// Vue has a large IIFE with many functions sharing variables like oR, oS, oC

var result = (function() {
    var stack = [];     // like oR (ancestors)
    var root = { type: 0, children: [] };  // like oS
    var current;        // like oC

    // Many filler functions to increase closure environment complexity
    function f1() { return stack.length; }
    function f2() { return root.children.length; }
    function f3() { return current; }
    function f4(x) { current = x; }
    function f5() { return stack[0]; }
    function f6() { stack.length = 0; }
    function f7() { return root.type; }
    function f8(x) { root.children.push(x); }
    function f9() { return stack.slice(); }
    function f10() { return root.children.slice(); }
    function f11(x) { stack.push(x); return stack; }
    function f12() { return stack.pop(); }
    function f13(x) { stack.unshift(x); }
    function f14() { return stack.shift(); }
    function f15() { return typeof current; }
    function f16() { root.children = []; }
    function f17(i) { return root.children[i]; }
    function f18() { return JSON.stringify(root); }
    function f19(n) { current = { type: 1, tag: n, children: [] }; }
    function f20(c) { current = { type: 5, content: c }; }

    // The actual parser functions (matching Vue's pattern)
    function pushToParent(node) {
        // oq: push to current parent's children
        (stack[0] || root).children.push(node);
    }

    function openTag(tag) {
        // o$: create node, push to parent, add to ancestors
        current = { type: 1, tag: tag, children: [] };
        pushToParent(current);
        stack.unshift(current);
    }

    function addInterpolation(expr) {
        current = { type: 5, content: expr };
        pushToParent(current);
    }

    function closeTag() {
        // oD: remove from ancestors
        stack.shift();
    }

    // Force all filler functions to be used (prevents dead code elimination)
    f1(); f2(); f3(); f4(null); f5(); f7(); f9(); f10(); f15();

    // Parse: <p>{{ a }}</p><p>{{ b }}</p>
    openTag("p");
    addInterpolation("a");
    closeTag();

    openTag("p");
    addInterpolation("b");
    closeTag();

    return root;
})();

console.log("children:", result.children.length);
for (var i = 0; i < result.children.length; i++) {
    var child = result.children[i];
    if (child === undefined) {
        console.log("  [" + i + "]: UNDEFINED!");
    } else {
        console.log("  [" + i + "]: type=" + child.type + " tag=" + (child.tag || "(text:" + child.content + ")"));
        if (child.children) {
            for (var j = 0; j < child.children.length; j++) {
                var gc = child.children[j];
                console.log("    [" + j + "]: type=" + (gc ? gc.type : "UNDEF") + " content=" + (gc ? gc.content : "UNDEF"));
            }
        }
    }
}

if (result.children.length === 2 && result.children[0] && result.children[1] &&
    result.children[0].tag === "p" && result.children[1].tag === "p" &&
    result.children[0].children.length === 1 && result.children[1].children.length === 1) {
    console.log("PASS");
} else {
    console.log("FAIL");
}
