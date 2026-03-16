// Test String.split with regex - Vue uses this extensively
var s1 = "a,b,c";
console.log("comma split:", JSON.stringify(s1.split(",")));

// Split with capture group (the recent fix)
var s2 = "a1b2c";
console.log("capture split:", JSON.stringify(s2.split(/([0-9])/)));
// Expected: ["a", "1", "b", "2", "c"]

// Vue uses split with specific patterns
var s3 = "display:flex;color:red";
console.log("semicolon:", JSON.stringify(s3.split(";")));

// Split with limit
var s4 = "a.b.c.d";
console.log("dot split 2:", JSON.stringify(s4.split(".", 2)));

// Split empty string
console.log("empty split:", JSON.stringify("".split(",")));

// Split with regex no capture
var s5 = "hello  world   test";
console.log("space split:", JSON.stringify(s5.split(/\s+/)));

// Split with regex capture group (like in template parsing)
var s6 = "{{a}} text {{b}}";
var parts = s6.split(/({{.*?}})/);
console.log("template split:", JSON.stringify(parts));
// Expected: ["", "{{a}}", " text ", "{{b}}", ""]

// Test that split doesn't corrupt other operations
var arr = [1, 2, 3];
arr.push(4);
console.log("array after split:", JSON.stringify(arr));

console.log("PASS");
