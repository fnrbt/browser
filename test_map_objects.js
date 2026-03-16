// Test Map with object keys (Vue's constantCache uses object keys)
var cache = new Map();

var node1 = { type: 1, tag: "p" };
var node2 = { type: 1, tag: "span" };
var node3 = { type: 2, content: "text" };

// Set with object keys
cache.set(node1, 3);
cache.set(node2, 3);
cache.set(node3, 2);

console.log("size:", cache.size);
console.log("get node1:", cache.get(node1));
console.log("get node2:", cache.get(node2));
console.log("get node3:", cache.get(node3));

// Check with unknown key
var unknown = { type: 1 };
console.log("get unknown:", cache.get(unknown));
console.log("has unknown:", cache.has(unknown));

// Overwrite
cache.set(node1, 0);
console.log("after overwrite node1:", cache.get(node1));
console.log("node2 unchanged:", cache.get(node2));

// Test void 0 check
var result = cache.get(unknown);
console.log("void 0 !== result:", void 0 !== result, "result:", result);
// undefined should equal void 0
console.log("result === undefined:", result === undefined);

console.log("PASS");
