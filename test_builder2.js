class QB {
  constructor() { this.items = []; }
  add(x) { this.items.push(x); return this; }
  dump() { return this.items.join(","); }
}

var q = new QB();
var r1 = q.add("a");
console.log("r1 === q: " + (r1 === q));
console.log("r1.items: " + r1.items.join(","));

var r2 = r1.add("b");
console.log("r2 === q: " + (r2 === q));
console.log("r2.items: " + r2.items.join(","));

// Full chain
var q2 = new QB();
try {
  var result = q2.add("x").add("y").add("z").dump();
  console.log("chain result: " + result);
} catch(e) {
  console.log("chain error: " + e.message);
  // Try step by step
  var s1 = q2.add("x");
  console.log("s1=" + typeof s1 + " items=" + s1.items.join(","));
  var s2 = s1.add("y");
  console.log("s2=" + typeof s2 + " items=" + s2.items.join(","));
}
