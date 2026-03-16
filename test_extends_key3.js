// Debug: check what destructuring actually produces
var obj = { extends: "hello", foo: "world" };

// This works (property access)
console.log("direct: " + obj.extends);
console.log("bracket: " + obj["extends"]);

// This does NOT work
var {extends: e, foo: f} = obj;
console.log("destruct extends: " + e);
console.log("destruct foo: " + f);

// Try: maybe the parser treats extends differently
// What if it parses {extends: e} as {extends: e} shorthand (creating var 'extends')?
// That would be wrong since 'extends' is a keyword

// Test: does shorthand destructuring work for keywords?
// var {extends} = obj;  // This should be a syntax error

// Test: what if it doesn't even see the colon?
var {delete: d} = { delete: 42 };
console.log("destruct delete: " + d);

var {class: c} = { class: 99 };
console.log("destruct class: " + c);
