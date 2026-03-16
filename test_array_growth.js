// Test array growth — arrays start at a small capacity and grow
// If the growth/copy is buggy, elements could be lost

var arr = [];
for (var i = 0; i < 100; i++) {
    arr.push({ type: i, value: "v" + i });
    // Check all previous elements are still valid
    for (var j = 0; j <= i; j++) {
        if (arr[j] === undefined) {
            console.log("BUG: arr[" + j + "] is undefined after push #" + i);
        } else if (arr[j].type !== j) {
            console.log("BUG: arr[" + j + "].type = " + arr[j].type + " expected " + j + " after push #" + i);
        }
    }
}
console.log("100 pushes OK");

// Test with objects that have children property
var parent = { children: [] };
for (var i = 0; i < 50; i++) {
    parent.children.push({ type: i, tag: "t" + i });
}
var allOk = true;
for (var i = 0; i < 50; i++) {
    if (parent.children[i] === undefined) {
        console.log("BUG: parent.children[" + i + "] is undefined");
        allOk = false;
    } else if (parent.children[i].type !== i) {
        console.log("BUG: parent.children[" + i + "].type = " + parent.children[i].type);
        allOk = false;
    }
}
if (allOk) console.log("50 children OK");

// Test with interleaved push on different arrays
var a1 = [];
var a2 = [];
for (var i = 0; i < 30; i++) {
    a1.push({ id: "a" + i });
    a2.push({ id: "b" + i });
    a1.push({ id: "a" + (i + 100) });
}
console.log("a1 length:", a1.length, "a2 length:", a2.length);
var ok = true;
for (var i = 0; i < a1.length; i++) {
    if (a1[i] === undefined) { console.log("BUG: a1[" + i + "] undef"); ok = false; }
}
for (var i = 0; i < a2.length; i++) {
    if (a2[i] === undefined) { console.log("BUG: a2[" + i + "] undef"); ok = false; }
}
if (ok) console.log("interleaved OK");

console.log("PASS");
