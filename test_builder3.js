class QB {
  constructor() { this._parts = []; this._where = []; this._limit = null; }
  select(fields) { this._parts.push("SELECT " + fields); return this; }
  from(table) { this._parts.push("FROM " + table); return this; }
  where(cond) { this._where.push(cond); return this; }
  limit(n) { this._limit = n; return this; }
  build() {
    var sql = this._parts.join(" ");
    if (this._where.length > 0) sql += " WHERE " + this._where.join(" AND ");
    if (this._limit !== null) sql += " LIMIT " + this._limit;
    return sql;
  }
}

var q = new QB();
try {
  var r1 = q.select("*");
  console.log("after select: " + typeof r1 + " r1===q:" + (r1 === q));
  var r2 = r1.from("users");
  console.log("after from: " + typeof r2);
  var r3 = r2.where("x > 1");
  console.log("after where: " + typeof r3);
  var r4 = r3.limit(10);
  console.log("after limit: " + typeof r4);
  var r5 = r4.build();
  console.log("build: " + r5);
} catch(e) {
  console.log("error at: " + e.message);
}

// Now try chained
var q2 = new QB();
try {
  var sql = q2.select("name, age").from("users").where("age > 18").limit(10).build();
  console.log("chained: " + sql);
} catch(e) {
  console.log("chain error: " + e.message);
}
