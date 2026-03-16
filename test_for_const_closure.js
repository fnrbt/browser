// Test for-loop with const inside body
let results = [];

for (var i = 0; i < 3; i++) {
  const val = i * 10;
  results.push(function() { return val; });
}

// Expected: [0, 10, 20]
// Bug would give: [20, 20, 20]
console.log("Closure values:", results.map(f => f()));
console.log("Expected: [0, 10, 20]");
