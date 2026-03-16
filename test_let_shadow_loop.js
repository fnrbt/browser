// Test: let variable in for loop body shadowing outer function parameter
// Vue pattern: function o0(e, t) { ... for (...) { let e = ...; } ... use outer e ... }

function transform(node) {
    var result = "";

    // Process children (simulating Vue's pattern)
    switch (node.type) {
        case 1:
        case 0:
            var i = node;
            for (var l = 0; l < i.children.length; l++) {
                let e = i.children[l];  // let shadows outer 'node' (in Vue, shadows outer 'e')
                if (typeof e === "string") continue;
                transform(e);
            }
            break;
    }

    // After the loop, 'node' should still be the original node
    result = "type=" + node.type;
    return result;
}

// Test 1: Basic shadowing
function test1() {
    var e = "OUTER";
    for (var i = 0; i < 3; i++) {
        let e = "inner" + i;  // shadows outer e
    }
    console.log("test1 e after loop:", e);
    return e === "OUTER";
}

// Test 2: Match Vue's exact pattern more closely
function test2() {
    var e = { type: 0, children: [{ type: 1, tag: "p1" }, { type: 1, tag: "p2" }] };

    // Call transforms on children
    var i = e;
    for (var l = 0; l < i.children.length; l++) {
        let e = i.children[l];  // let shadows parameter 'e'
        // process child...
    }

    // After loop, e should still be the root node
    console.log("test2 e.type after loop:", e.type);
    console.log("test2 e.children.length:", e.children.length);
    return e.type === 0 && e.children.length === 2;
}

// Test 3: More complex - with closure capture too
function test3() {
    var e = { name: "root" };
    var captured = null;

    for (var i = 0; i < 3; i++) {
        let e = { name: "child" + i };
        captured = e;  // capture inner e
    }

    console.log("test3 outer e:", e.name);
    console.log("test3 captured:", captured.name);
    return e.name === "root" && captured.name === "child2";
}

var r1 = test1();
console.log("test1:", r1 ? "PASS" : "FAIL");

var r2 = test2();
console.log("test2:", r2 ? "PASS" : "FAIL");

var r3 = test3();
console.log("test3:", r3 ? "PASS" : "FAIL");

if (r1 && r2 && r3) console.log("ALL PASS");
else console.log("SOME FAIL");
