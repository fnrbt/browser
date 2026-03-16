// Test tier-up with guard trampoline and deopt
// 1. hotLoop triggers tier-up via back-edge counter
// 2. After tier-up, Smi guard wraps optimized code
// 3. Smi args → guard pass → optimized code
// 4. Non-Smi args → guard fail → deopt → baseline code

function hotLoop(n) {
    var sum = 0;
    for (var i = 0; i < n; i++) {
        sum = sum + i;
    }
    return sum;
}

// Trigger tier-up
var r1 = hotLoop(5000);
console.log("hotLoop(5000) = " + r1);

// Call with Smi after tier-up (should pass guard, use optimized)
var r2 = hotLoop(100);
console.log("hotLoop(100) = " + r2);

// Call with string (should fail guard, deopt to baseline)
var r3 = hotLoop("not a number");
console.log("hotLoop('not a number') = " + r3);

// Call with Smi again (after deopt, should use baseline)
var r4 = hotLoop(10);
console.log("hotLoop(10) = " + r4);

console.log("done");
