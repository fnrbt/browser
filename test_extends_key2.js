// Minimal reproduction
var obj = { extends: "hello" };
console.log("1: " + obj.extends);

// Does destructuring with 'extends' key parse at all?
var {extends: e} = obj;
console.log("2: " + e);

// Try without the reserved word
var obj2 = { ext: "world" };
var {ext: f} = obj2;
console.log("3: " + f);
