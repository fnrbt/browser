// Test: is 'from' a problem keyword?
class QB {
  constructor() { this._parts = []; }
  select(x) { this._parts.push("SELECT " + x); return this; }
  from(x) { this._parts.push("FROM " + x); return this; }
  fromTable(x) { this._parts.push("FROM " + x); return this; }
}

var q = new QB();

// Test select (works)
var r1 = q.select("*");
console.log("select result: " + typeof r1);

// Test from (fails?)
var r2 = q.from("users");
console.log("from result: " + typeof r2);

// Test fromTable (alternative name)
var q2 = new QB();
var r3 = q2.fromTable("users");
console.log("fromTable result: " + typeof r3);

// Test: call from as property access
console.log("q.from: " + typeof q.from);
console.log("q.select: " + typeof q.select);
console.log("q.fromTable: " + typeof q.fromTable);
