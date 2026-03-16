// Test lastIndexOf and Array.from
var s = "<p>hello</p><p>world</p>";
console.log("lastIndexOf '<':", s.lastIndexOf('<'));
console.log("lastIndexOf '</':", s.lastIndexOf('</'));

// Test Array.from with objects
var arrayLike = { 0: "a", 1: "b", 2: "c", length: 3 };
var arr = Array.from(arrayLike);
console.log("Array.from:", JSON.stringify(arr));

// Test Object.assign
var target = { a: 1 };
Object.assign(target, { b: 2, c: 3 });
console.log("Object.assign:", JSON.stringify(target));

// Test destructuring with const
var obj = { x: 1, y: 2, z: 3 };
var { x, y } = obj;
console.log("destructured:", x, y);

// Test Map operations (Vue uses Maps)
var map = new Map();
map.set("key1", { type: 1 });
map.set("key2", { type: 2 });
console.log("map size:", map.size);
console.log("map get key1:", map.get("key1").type);
console.log("map has key2:", map.has("key2"));

// Test Set
var set = new Set();
set.add("a");
set.add("b");
set.add("a"); // duplicate
console.log("set size:", set.size);

// Test WeakMap
var wm = new WeakMap();
var objA = {};
wm.set(objA, 42);
console.log("weakmap get:", wm.get(objA));

console.log("PASS");
