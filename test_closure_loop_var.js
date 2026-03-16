// Test: mutable variable shared between for loop and captured closure
// This matches Vue's exact pattern: let l=0, s=()=>{l--}; for(;l<...;l++){...}

function testClosureLoopVar() {
    var items = ["a", "b", "c", "d", "e"];
    var result = [];

    var l = 0;
    var decrement = function() { l--; };

    for (; l < items.length; l++) {
        if (items[l] === "c") {
            // Simulate removing an item: splice + decrement
            items.splice(l, 1);
            decrement();  // should decrement l so next iteration re-processes position
        } else {
            result.push(items[l]);
        }
    }

    console.log("result:", JSON.stringify(result));
    console.log("expected:", JSON.stringify(["a", "b", "d", "e"]));
    return JSON.stringify(result) === JSON.stringify(["a", "b", "d", "e"]);
}

function testClosureLoopVar2() {
    // Even simpler: closure modifies loop variable
    var l = 0;
    var bump = function() { l = l + 10; };

    for (; l < 5; l++) {
        if (l === 2) {
            bump();  // should set l to 12, breaking the loop
        }
    }

    console.log("l after bump:", l);
    return l > 5;  // l should be > 5 because bump set it to 12
}

function testClosureLoopVar3() {
    // Arrow function variant (like Vue uses)
    var children = [1, 2, 3, 4, 5];
    var l = 0;
    var s = function() { l--; };

    var processed = [];
    for (; l < children.length; l++) {
        var e = children[l];
        if (e === 3) {
            children.splice(l, 1);
            s();  // decrement l
        } else {
            processed.push(e);
        }
    }

    console.log("processed:", JSON.stringify(processed));
    console.log("children after:", JSON.stringify(children));
    return JSON.stringify(processed) === JSON.stringify([1, 2, 4, 5]);
}

var t1 = testClosureLoopVar();
console.log("test1:", t1 ? "PASS" : "FAIL");

var t2 = testClosureLoopVar2();
console.log("test2:", t2 ? "PASS" : "FAIL");

var t3 = testClosureLoopVar3();
console.log("test3:", t3 ? "PASS" : "FAIL");

if (t1 && t2 && t3) {
    console.log("ALL PASS");
} else {
    console.log("SOME FAIL");
}
