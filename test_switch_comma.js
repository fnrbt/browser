// Test switch with comma expression (Vue uses this pattern)
var sideEffect = 0;
var state = 3;

switch (sideEffect++, state) {
    case 1: console.log("case 1"); break;
    case 2: console.log("case 2"); break;
    case 3: console.log("case 3"); break;
    default: console.log("default"); break;
}
console.log("sideEffect:", sideEffect); // should be 1

// More complex: condition && push, state
var newlines = [];
var e = 10;
var myState = 1;

switch (10 === e && 33 !== myState && newlines.push(99), myState) {
    case 1: console.log("state 1"); break;
    case 2: console.log("state 2"); break;
    default: console.log("other"); break;
}
console.log("newlines:", JSON.stringify(newlines)); // should be [99]

// Test with different state values
myState = 2;
switch (10 === e && 33 !== myState && newlines.push(100), myState) {
    case 1: console.log("state 1 again"); break;
    case 2: console.log("state 2 again"); break;
    default: console.log("other again"); break;
}
console.log("newlines after:", JSON.stringify(newlines)); // should be [99, 100]

console.log("PASS");
