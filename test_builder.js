class QueryBuilder {
  constructor() { this._parts = []; this._where = []; this._limit = null; }
  select(fields) { console.log("select this=" + typeof this); this._parts.push("SELECT " + fields); return this; }
  from(table) { console.log("from this=" + typeof this); this._parts.push("FROM " + table); return this; }
  where(cond) { console.log("where this=" + typeof this); this._where.push(cond); return this; }
  limit(n) { console.log("limit this=" + typeof this + " n=" + n); this._limit = n; return this; }
  build() {
    console.log("build this=" + typeof this);
    var sql = this._parts.join(" ");
    if (this._where.length > 0) sql += " WHERE " + this._where.join(" AND ");
    if (this._limit !== null) sql += " LIMIT " + this._limit;
    return sql;
  }
}

try {
  var q = new QueryBuilder();
  console.log("created, _parts=" + typeof q._parts);
  q.select("name");
  console.log("after select, _parts.length=" + q._parts.length);
  q.from("users");
  console.log("after from, _parts=" + q._parts.join("; "));

  // Test chaining
  var q2 = new QueryBuilder();
  var r = q2.select("*");
  console.log("chain result: " + typeof r + " r===q2: " + (r === q2));
  var sql = q2.select("name, age").from("users").where("age > 18").limit(10).build();
  console.log("sql: " + sql);
} catch(e) {
  console.log("error: " + e.message);
}
