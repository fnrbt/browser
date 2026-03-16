// Simulate Vue's parser pattern: push children + unshift/shift ancestors
// Make it LARGE by wrapping in many closure layers (simulating Vue's 163KB codebase)

// Create lots of filler functions to increase code size
var fillers = [];
for (var fi = 0; fi < 200; fi++) {
    fillers.push(function(x) {
        var a = x + 1;
        var b = a * 2;
        var c = b - 3;
        var d = c / 4;
        return d + a + b + c;
    });
}

// The actual parser simulation
var oR = []; // ancestors stack
var oS = { type: 0, children: [] }; // root node
var oC; // current node

function oq(e) {
    // Push to current parent's children
    (oR[0] || oS).children.push(e);
}

function openTag(tag) {
    oC = { type: 1, tag: tag, children: [] };
    oq(oC);
    oR.unshift(oC);
}

function addText(content) {
    oC = { type: 5, content: content };
    oq(oC);
}

function closeTag() {
    oR.shift();
}

// Parse: <p>{{ a }}</p><p>{{ b }}</p>
openTag("p");
addText("a");
closeTag();

openTag("p");
addText("b");
closeTag();

// Check results
console.log("root.children.length:", oS.children.length);
for (var i = 0; i < oS.children.length; i++) {
    var child = oS.children[i];
    if (child === undefined) {
        console.log("  [" + i + "]: UNDEFINED!");
    } else {
        console.log("  [" + i + "]: type=" + child.type + " tag=" + (child.tag || "n/a"));
    }
}

if (oS.children.length === 2 && oS.children[0] !== undefined && oS.children[1] !== undefined) {
    console.log("PASS");
} else {
    console.log("FAIL");
}
