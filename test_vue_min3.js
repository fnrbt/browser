console.log("start");
var targetMap = new WeakMap();
console.log("weakmap=ok");
var obj = {x: 1};
targetMap.set(obj, "hello");
console.log("set=ok");
var v = targetMap.get(obj);
console.log("get=" + v);

var m = new Map();
m.set("a", 1);
console.log("map.get=" + m.get("a"));

var s = new Set();
s.add(42);
console.log("set.has=" + s.has(42));

// Test forEach on Set
s.forEach(function(v) { console.log("set.forEach v=" + v); });

// Test forEach on Map
m.forEach(function(v, k) { console.log("map.forEach k=" + k + " v=" + v); });

console.log("DONE");
