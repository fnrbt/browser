// Tier 4: Complex application patterns - DB, parser, schema validator, diff, test framework, mixins
// Run: dotnet run --project js -- --run tests/compat/test_complex_app.js

var passed = 0;
var failed = 0;

function assert(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

function assertEquals(actual, expected, msg) {
  if (actual === expected) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (expected " + expected + ", got " + actual + ")");
  }
}

function assertArrayEquals(actual, expected, msg) {
  if (actual.length !== expected.length) {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (length " + actual.length + " != " + expected.length + ")");
    return;
  }
  for (var i = 0; i < actual.length; i++) {
    if (actual[i] !== expected[i]) {
      failed = failed + 1;
      console.log("FAIL: " + msg + " (index " + i + ": " + actual[i] + " != " + expected[i] + ")");
      return;
    }
  }
  passed = passed + 1;
}

function deepEqual(a, b) {
  if (a === b) return true;
  if (a === null || b === null) return false;
  if (typeof a !== typeof b) return false;
  if (typeof a !== "object") return false;
  if (Array.isArray(a) !== Array.isArray(b)) return false;
  if (Array.isArray(a)) {
    if (a.length !== b.length) return false;
    for (var i = 0; i < a.length; i++) {
      if (!deepEqual(a[i], b[i])) return false;
    }
    return true;
  }
  var keysA = Object.keys(a);
  var keysB = Object.keys(b);
  if (keysA.length !== keysB.length) return false;
  for (var j = 0; j < keysA.length; j++) {
    if (!deepEqual(a[keysA[j]], b[keysA[j]])) return false;
  }
  return true;
}

function assertDeepEquals(actual, expected, msg) {
  if (deepEqual(actual, expected)) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

// ============================================================
// 1. In-Memory Database
// ============================================================

function createDB() {
  var tables = {};

  return {
    createTable: function(name, columns) {
      tables[name] = {
        columns: columns,
        rows: [],
        nextId: 1,
        indexes: {}
      };
    },

    insert: function(table, record) {
      var t = tables[table];
      if (!t) throw "Table not found: " + table;
      var row = { _id: t.nextId };
      for (var i = 0; i < t.columns.length; i++) {
        var col = t.columns[i];
        row[col] = record[col] !== undefined ? record[col] : null;
      }
      t.nextId = t.nextId + 1;
      t.rows.push(row);
      // Update indexes
      var idxNames = Object.keys(t.indexes);
      for (var j = 0; j < idxNames.length; j++) {
        var idxCol = idxNames[j];
        var val = row[idxCol];
        if (val !== null && val !== undefined) {
          var key = "" + val;
          if (!t.indexes[idxCol][key]) t.indexes[idxCol][key] = [];
          t.indexes[idxCol][key].push(row);
        }
      }
      return row._id;
    },

    createIndex: function(table, column) {
      var t = tables[table];
      if (!t) throw "Table not found: " + table;
      var idx = {};
      for (var i = 0; i < t.rows.length; i++) {
        var val = t.rows[i][column];
        if (val !== null && val !== undefined) {
          var key = "" + val;
          if (!idx[key]) idx[key] = [];
          idx[key].push(t.rows[i]);
        }
      }
      t.indexes[column] = idx;
    },

    find: function(table, query) {
      var t = tables[table];
      if (!t) throw "Table not found: " + table;
      var queryKeys = Object.keys(query);
      return t.rows.filter(function(row) {
        for (var i = 0; i < queryKeys.length; i++) {
          var k = queryKeys[i];
          if (row[k] !== query[k]) return false;
        }
        return true;
      });
    },

    findById: function(table, id) {
      var t = tables[table];
      if (!t) throw "Table not found: " + table;
      for (var i = 0; i < t.rows.length; i++) {
        if (t.rows[i]._id === id) return t.rows[i];
      }
      return null;
    },

    update: function(table, id, changes) {
      var t = tables[table];
      if (!t) throw "Table not found: " + table;
      for (var i = 0; i < t.rows.length; i++) {
        if (t.rows[i]._id === id) {
          var changeKeys = Object.keys(changes);
          for (var j = 0; j < changeKeys.length; j++) {
            t.rows[i][changeKeys[j]] = changes[changeKeys[j]];
          }
          return true;
        }
      }
      return false;
    },

    remove: function(table, id) {
      var t = tables[table];
      if (!t) throw "Table not found: " + table;
      for (var i = 0; i < t.rows.length; i++) {
        if (t.rows[i]._id === id) {
          t.rows.splice(i, 1);
          return true;
        }
      }
      return false;
    },

    count: function(table) {
      var t = tables[table];
      return t ? t.rows.length : 0;
    },

    all: function(table) {
      var t = tables[table];
      return t ? t.rows.slice() : [];
    },

    orderBy: function(rows, column, dir) {
      var sorted = rows.slice();
      sorted.sort(function(a, b) {
        if (a[column] < b[column]) return dir === "DESC" ? 1 : -1;
        if (a[column] > b[column]) return dir === "DESC" ? -1 : 1;
        return 0;
      });
      return sorted;
    }
  };
}

var db = createDB();
db.createTable("users", ["name", "email", "age"]);

var id1 = db.insert("users", { name: "Alice", email: "alice@test.com", age: 30 });
var id2 = db.insert("users", { name: "Bob", email: "bob@test.com", age: 25 });
var id3 = db.insert("users", { name: "Charlie", email: "charlie@test.com", age: 35 });
var id4 = db.insert("users", { name: "Dave", email: "dave@test.com", age: 25 });

assertEquals(id1, 1, "db insert id 1");
assertEquals(id4, 4, "db insert id 4");
assertEquals(db.count("users"), 4, "db count");

// Find by query
var age25 = db.find("users", { age: 25 });
assertEquals(age25.length, 2, "db find age 25");
assertEquals(age25[0].name, "Bob", "db find first");
assertEquals(age25[1].name, "Dave", "db find second");

// Find by id
var user = db.findById("users", 2);
assertEquals(user.name, "Bob", "db findById");

// Update
db.update("users", 2, { age: 26 });
var updated = db.findById("users", 2);
assertEquals(updated.age, 26, "db update age");

// Remove
db.remove("users", 4);
assertEquals(db.count("users"), 3, "db count after remove");

// Order by
var sorted = db.orderBy(db.all("users"), "age", "ASC");
assertEquals(sorted[0].name, "Bob", "db orderBy ASC first");
assertEquals(sorted[2].name, "Charlie", "db orderBy ASC last");

var sortedDesc = db.orderBy(db.all("users"), "name", "DESC");
assertEquals(sortedDesc[0].name, "Charlie", "db orderBy DESC name first");

// Index-based lookup
db.createIndex("users", "name");
var alices = db.find("users", { name: "Alice" });
assertEquals(alices.length, 1, "db indexed find");
assertEquals(alices[0].email, "alice@test.com", "db indexed find email");

// ============================================================
// 2. Expression Parser (recursive descent)
// ============================================================

function createParser(input) {
  var pos = 0;

  var skipWhitespace = function() {
    while (pos < input.length && input[pos] === " ") {
      pos = pos + 1;
    }
  };

  var peek = function() {
    skipWhitespace();
    if (pos >= input.length) return null;
    return input[pos];
  };

  var advance = function() {
    var ch = input[pos];
    pos = pos + 1;
    return ch;
  };

  var parseNumber = function() {
    skipWhitespace();
    var start = pos;
    var hasDecimal = false;
    if (pos < input.length && input[pos] === "-") pos = pos + 1;
    while (pos < input.length && input[pos] >= "0" && input[pos] <= "9") {
      pos = pos + 1;
    }
    if (pos < input.length && input[pos] === ".") {
      hasDecimal = true;
      pos = pos + 1;
      while (pos < input.length && input[pos] >= "0" && input[pos] <= "9") {
        pos = pos + 1;
      }
    }
    var numStr = input.slice(start, pos);
    return { type: "number", value: Number(numStr) };
  };

  var parseExpression;
  var parsePrimary = function() {
    skipWhitespace();
    if (peek() === "(") {
      advance(); // consume (
      var expr = parseExpression();
      skipWhitespace();
      advance(); // consume )
      return expr;
    }
    return parseNumber();
  };

  var parseMulDiv = function() {
    var left = parsePrimary();
    while (true) {
      skipWhitespace();
      var op = peek();
      if (op !== "*" && op !== "/" && op !== "%") break;
      advance();
      var right = parsePrimary();
      left = { type: "binop", op: op, left: left, right: right };
    }
    return left;
  };

  parseExpression = function() {
    var left = parseMulDiv();
    while (true) {
      skipWhitespace();
      var op = peek();
      if (op !== "+" && op !== "-") break;
      advance();
      var right = parseMulDiv();
      left = { type: "binop", op: op, left: left, right: right };
    }
    return left;
  };

  return {
    parse: function() {
      return parseExpression();
    }
  };
}

function evaluate(node) {
  if (node.type === "number") return node.value;
  if (node.type === "binop") {
    var l = evaluate(node.left);
    var r = evaluate(node.right);
    if (node.op === "+") return l + r;
    if (node.op === "-") return l - r;
    if (node.op === "*") return l * r;
    if (node.op === "/") return l / r;
    if (node.op === "%") return l % r;
  }
  throw "Unknown node type: " + node.type;
}

function calc(expr) {
  var parser = createParser(expr);
  var ast = parser.parse();
  return evaluate(ast);
}

assertEquals(calc("1 + 2"), 3, "parser 1+2");
assertEquals(calc("2 * 3 + 4"), 10, "parser 2*3+4 (precedence)");
assertEquals(calc("2 + 3 * 4"), 14, "parser 2+3*4 (precedence)");
assertEquals(calc("(2 + 3) * 4"), 20, "parser (2+3)*4");
assertEquals(calc("10 / 2"), 5, "parser 10/2");
assertEquals(calc("10 - 3 - 2"), 5, "parser 10-3-2");
assertEquals(calc("2 * (3 + 4) - 1"), 13, "parser 2*(3+4)-1");
assertEquals(calc("100 % 7"), 2, "parser 100%7");

// ============================================================
// 3. JSON Schema Validator
// ============================================================

function validateSchema(schema, data) {
  var errors = [];

  var validate = function(sch, val, path) {
    if (sch.type === "string") {
      if (typeof val !== "string") {
        errors.push(path + ": expected string, got " + typeof val);
        return;
      }
      if (sch.minLength !== undefined && val.length < sch.minLength) {
        errors.push(path + ": string too short (min " + sch.minLength + ")");
      }
      if (sch.maxLength !== undefined && val.length > sch.maxLength) {
        errors.push(path + ": string too long (max " + sch.maxLength + ")");
      }
      if (sch.pattern !== undefined) {
        // Simple pattern matching: just check startsWith/endsWith/contains
        // (no full regex support)
      }
    } else if (sch.type === "number") {
      if (typeof val !== "number") {
        errors.push(path + ": expected number, got " + typeof val);
        return;
      }
      if (sch.minimum !== undefined && val < sch.minimum) {
        errors.push(path + ": too small (min " + sch.minimum + ")");
      }
      if (sch.maximum !== undefined && val > sch.maximum) {
        errors.push(path + ": too large (max " + sch.maximum + ")");
      }
    } else if (sch.type === "boolean") {
      if (typeof val !== "boolean") {
        errors.push(path + ": expected boolean, got " + typeof val);
      }
    } else if (sch.type === "array") {
      if (!Array.isArray(val)) {
        errors.push(path + ": expected array");
        return;
      }
      if (sch.minItems !== undefined && val.length < sch.minItems) {
        errors.push(path + ": too few items (min " + sch.minItems + ")");
      }
      if (sch.maxItems !== undefined && val.length > sch.maxItems) {
        errors.push(path + ": too many items (max " + sch.maxItems + ")");
      }
      if (sch.items) {
        for (var i = 0; i < val.length; i++) {
          validate(sch.items, val[i], path + "[" + i + "]");
        }
      }
    } else if (sch.type === "object") {
      if (typeof val !== "object" || val === null || Array.isArray(val)) {
        errors.push(path + ": expected object");
        return;
      }
      if (sch.required) {
        for (var r = 0; r < sch.required.length; r++) {
          if (val[sch.required[r]] === undefined) {
            errors.push(path + "." + sch.required[r] + ": required field missing");
          }
        }
      }
      if (sch.properties) {
        var propNames = Object.keys(sch.properties);
        for (var p = 0; p < propNames.length; p++) {
          var pName = propNames[p];
          if (val[pName] !== undefined) {
            validate(sch.properties[pName], val[pName], path + "." + pName);
          }
        }
      }
    }
  };

  validate(schema, data, "$");
  return { valid: errors.length === 0, errors: errors };
}

// Test schema validator
var userSchema = {
  type: "object",
  required: ["name", "email", "age"],
  properties: {
    name: { type: "string", minLength: 1, maxLength: 50 },
    email: { type: "string", minLength: 5 },
    age: { type: "number", minimum: 0, maximum: 150 },
    active: { type: "boolean" },
    tags: { type: "array", items: { type: "string" }, maxItems: 5 }
  }
};

var valid1 = validateSchema(userSchema, {
  name: "Alice",
  email: "alice@test.com",
  age: 30,
  active: true,
  tags: ["admin", "user"]
});
assert(valid1.valid, "schema valid user");
assertEquals(valid1.errors.length, 0, "schema no errors");

var invalid1 = validateSchema(userSchema, {
  name: "",
  email: "alice@test.com",
  age: 30
});
assert(!invalid1.valid, "schema invalid empty name");
assertEquals(invalid1.errors.length, 1, "schema 1 error for short name");

var invalid2 = validateSchema(userSchema, {
  name: "Bob",
  age: 25
});
assert(!invalid2.valid, "schema missing email");

var invalid3 = validateSchema(userSchema, {
  name: "Charlie",
  email: "c@t.com",
  age: -5
});
assert(!invalid3.valid, "schema age too small");

var invalid4 = validateSchema(userSchema, {
  name: "Dave",
  email: "d@t.com",
  age: 30,
  tags: [1, 2, 3]
});
assert(!invalid4.valid, "schema tags wrong type");
assertEquals(invalid4.errors.length, 3, "schema 3 errors for non-string tags");

// Nested schema
var postSchema = {
  type: "object",
  required: ["title", "author"],
  properties: {
    title: { type: "string", minLength: 1 },
    author: {
      type: "object",
      required: ["name"],
      properties: {
        name: { type: "string" },
        age: { type: "number" }
      }
    },
    comments: {
      type: "array",
      items: {
        type: "object",
        required: ["text"],
        properties: {
          text: { type: "string" },
          likes: { type: "number", minimum: 0 }
        }
      }
    }
  }
};

var validPost = validateSchema(postSchema, {
  title: "Hello World",
  author: { name: "Alice", age: 30 },
  comments: [
    { text: "Great post!", likes: 5 },
    { text: "Thanks", likes: 0 }
  ]
});
assert(validPost.valid, "nested schema valid");

var invalidPost = validateSchema(postSchema, {
  title: "Test",
  author: { age: "not a number" },
  comments: [{ likes: -1 }]
});
assert(!invalidPost.valid, "nested schema invalid");
// Missing author.name, author.age wrong type, comment missing text, comment likes < 0
assert(invalidPost.errors.length >= 3, "nested schema multiple errors");

// ============================================================
// 4. Diff Algorithm (simple LCS-based)
// ============================================================

function lcs(a, b) {
  var m = a.length;
  var n = b.length;
  var dp = [];
  for (var i = 0; i <= m; i++) {
    dp.push([]);
    for (var j = 0; j <= n; j++) {
      dp[i].push(0);
    }
  }
  for (var i2 = 1; i2 <= m; i2++) {
    for (var j2 = 1; j2 <= n; j2++) {
      if (a[i2 - 1] === b[j2 - 1]) {
        dp[i2][j2] = dp[i2 - 1][j2 - 1] + 1;
      } else {
        dp[i2][j2] = dp[i2 - 1][j2] > dp[i2][j2 - 1] ? dp[i2 - 1][j2] : dp[i2][j2 - 1];
      }
    }
  }
  // Backtrack to get the LCS
  var result = [];
  var ci = m;
  var cj = n;
  while (ci > 0 && cj > 0) {
    if (a[ci - 1] === b[cj - 1]) {
      result.push(a[ci - 1]);
      ci = ci - 1;
      cj = cj - 1;
    } else if (dp[ci - 1][cj] > dp[ci][cj - 1]) {
      ci = ci - 1;
    } else {
      cj = cj - 1;
    }
  }
  result.reverse();
  return result;
}

function diff(oldArr, newArr) {
  var common = lcs(oldArr, newArr);
  var changes = [];
  var oi = 0;
  var ni = 0;
  var ci = 0;

  while (oi < oldArr.length || ni < newArr.length) {
    if (ci < common.length && oi < oldArr.length && oldArr[oi] === common[ci] && ni < newArr.length && newArr[ni] === common[ci]) {
      changes.push({ type: "equal", value: common[ci] });
      oi = oi + 1;
      ni = ni + 1;
      ci = ci + 1;
    } else if (oi < oldArr.length && (ci >= common.length || oldArr[oi] !== common[ci])) {
      changes.push({ type: "remove", value: oldArr[oi] });
      oi = oi + 1;
    } else if (ni < newArr.length && (ci >= common.length || newArr[ni] !== common[ci])) {
      changes.push({ type: "add", value: newArr[ni] });
      ni = ni + 1;
    }
  }
  return changes;
}

// Test LCS
assertArrayEquals(lcs([1, 2, 3, 4, 5], [2, 4, 5]), [2, 4, 5], "lcs basic");
assertArrayEquals(lcs([1, 2, 3], [4, 5, 6]), [], "lcs no common");
assertArrayEquals(lcs([1, 2, 3], [1, 2, 3]), [1, 2, 3], "lcs identical");

// Test diff
var d1 = diff(["a", "b", "c"], ["a", "c", "d"]);
assertEquals(d1[0].type, "equal", "diff equal a");
assertEquals(d1[0].value, "a", "diff value a");
assertEquals(d1[1].type, "remove", "diff remove b");
assertEquals(d1[2].type, "equal", "diff equal c");
assertEquals(d1[3].type, "add", "diff add d");

var d2 = diff(["x", "y", "z"], ["x", "y", "z"]);
assertEquals(d2.length, 3, "diff identical length");
assert(d2.every(function(c) { return c.type === "equal"; }), "diff all equal");

var d3 = diff([], ["a", "b"]);
assertEquals(d3.length, 2, "diff from empty");
assertEquals(d3[0].type, "add", "diff add to empty");

// ============================================================
// 5. Mini Test Framework (self-hosted: describe/it/expect)
// ============================================================

function createTestRunner() {
  var suites = [];
  var currentSuite = null;

  var describe = function(name, fn) {
    var suite = { name: name, tests: [], passed: 0, failed: 0, errors: [] };
    currentSuite = suite;
    fn();
    suites.push(suite);
    currentSuite = null;
  };

  var it = function(name, fn) {
    if (!currentSuite) throw "it() must be inside describe()";
    try {
      fn();
      currentSuite.tests.push({ name: name, passed: true });
      currentSuite.passed = currentSuite.passed + 1;
    } catch (e) {
      currentSuite.tests.push({ name: name, passed: false, error: e });
      currentSuite.failed = currentSuite.failed + 1;
      currentSuite.errors.push(name + ": " + e);
    }
  };

  var expect = function(actual) {
    return {
      toBe: function(expected) {
        if (actual !== expected) throw "Expected " + expected + " but got " + actual;
      },
      toEqual: function(expected) {
        if (!deepEqual(actual, expected)) throw "Deep equality failed";
      },
      toBeTruthy: function() {
        if (!actual) throw "Expected truthy but got " + actual;
      },
      toBeFalsy: function() {
        if (actual) throw "Expected falsy but got " + actual;
      },
      toBeGreaterThan: function(n) {
        if (!(actual > n)) throw "Expected " + actual + " > " + n;
      },
      toBeLessThan: function(n) {
        if (!(actual < n)) throw "Expected " + actual + " < " + n;
      },
      toContain: function(item) {
        if (Array.isArray(actual)) {
          if (actual.indexOf(item) === -1) throw "Array does not contain " + item;
        } else if (typeof actual === "string") {
          if (actual.indexOf(item) === -1) throw "String does not contain " + item;
        } else {
          throw "toContain requires array or string";
        }
      },
      toHaveLength: function(len) {
        if (actual.length !== len) throw "Expected length " + len + " but got " + actual.length;
      },
      toThrow: function() {
        if (typeof actual !== "function") throw "toThrow requires a function";
        var threw = false;
        try { actual(); } catch (e) { threw = true; }
        if (!threw) throw "Expected function to throw";
      }
    };
  };

  var getResults = function() {
    var totalPassed = 0;
    var totalFailed = 0;
    for (var i = 0; i < suites.length; i++) {
      totalPassed = totalPassed + suites[i].passed;
      totalFailed = totalFailed + suites[i].failed;
    }
    return { suites: suites, totalPassed: totalPassed, totalFailed: totalFailed };
  };

  return { describe: describe, it: it, expect: expect, getResults: getResults };
}

var t = createTestRunner();

t.describe("Math operations", function() {
  t.it("should add numbers", function() {
    t.expect(1 + 1).toBe(2);
    t.expect(0 + 0).toBe(0);
    t.expect(-1 + 1).toBe(0);
  });

  t.it("should multiply numbers", function() {
    t.expect(2 * 3).toBe(6);
    t.expect(0 * 100).toBe(0);
  });

  t.it("should handle comparisons", function() {
    t.expect(5).toBeGreaterThan(3);
    t.expect(1).toBeLessThan(10);
  });
});

t.describe("Array operations", function() {
  t.it("should check length", function() {
    t.expect([1, 2, 3]).toHaveLength(3);
    t.expect([]).toHaveLength(0);
  });

  t.it("should check contains", function() {
    t.expect([1, 2, 3]).toContain(2);
    t.expect("hello world").toContain("world");
  });

  t.it("should check deep equality", function() {
    t.expect([1, 2, 3]).toEqual([1, 2, 3]);
    t.expect({ a: 1 }).toEqual({ a: 1 });
  });
});

t.describe("Boolean checks", function() {
  t.it("should check truthy", function() {
    t.expect(true).toBeTruthy();
    t.expect(1).toBeTruthy();
    t.expect("yes").toBeTruthy();
  });

  t.it("should check falsy", function() {
    t.expect(false).toBeFalsy();
    t.expect(0).toBeFalsy();
    t.expect("").toBeFalsy();
    t.expect(null).toBeFalsy();
  });

  t.it("should detect throws", function() {
    t.expect(function() { throw "error"; }).toThrow();
  });
});

// Intentional failure test
t.describe("Failures", function() {
  t.it("this should fail", function() {
    t.expect(1).toBe(2); // deliberate fail
  });
});

var results = t.getResults();
assertEquals(results.totalPassed, 9, "mini test framework passed count");
assertEquals(results.totalFailed, 1, "mini test framework failed count");
assertEquals(results.suites.length, 4, "mini test framework suite count");
assertEquals(results.suites[0].name, "Math operations", "suite 0 name");
assertEquals(results.suites[0].passed, 3, "suite 0 passed");
assertEquals(results.suites[3].name, "Failures", "suite 3 name");
assertEquals(results.suites[3].failed, 1, "suite 3 failed");

// ============================================================
// 6. Class Hierarchies with Mixins
// ============================================================

// Base "class"
function Shape(type) {
  this.type = type;
}
Shape.prototype.getType = function() { return this.type; };

// Mixin helper
function mixin(target, source) {
  var keys = Object.keys(source);
  for (var i = 0; i < keys.length; i++) {
    target.prototype[keys[i]] = source[keys[i]];
  }
}

// Serializable mixin
var Serializable = {
  serialize: function() {
    var obj = {};
    var keys = Object.keys(this);
    for (var i = 0; i < keys.length; i++) {
      obj[keys[i]] = this[keys[i]];
    }
    return obj;
  }
};

// Comparable mixin
var Comparable = {
  compareTo: function(other) {
    var a = this.area();
    var b = other.area();
    if (a < b) return -1;
    if (a > b) return 1;
    return 0;
  }
};

// Circle
function Circle(radius) {
  Shape.call(this, "circle");
  this.radius = radius;
}
Circle.prototype = Object.create(Shape.prototype);
Circle.prototype.constructor = Circle;
Circle.prototype.area = function() {
  return Math.PI * this.radius * this.radius;
};
Circle.prototype.perimeter = function() {
  return 2 * Math.PI * this.radius;
};
mixin(Circle, Serializable);
mixin(Circle, Comparable);

// Rectangle
function Rectangle(width, height) {
  Shape.call(this, "rectangle");
  this.width = width;
  this.height = height;
}
Rectangle.prototype = Object.create(Shape.prototype);
Rectangle.prototype.constructor = Rectangle;
Rectangle.prototype.area = function() {
  return this.width * this.height;
};
Rectangle.prototype.perimeter = function() {
  return 2 * (this.width + this.height);
};
mixin(Rectangle, Serializable);
mixin(Rectangle, Comparable);

// Triangle
function Triangle(base, height) {
  Shape.call(this, "triangle");
  this.base = base;
  this.height = height;
}
Triangle.prototype = Object.create(Shape.prototype);
Triangle.prototype.constructor = Triangle;
Triangle.prototype.area = function() {
  return 0.5 * this.base * this.height;
};
mixin(Triangle, Serializable);
mixin(Triangle, Comparable);

var circle = new Circle(5);
var rect = new Rectangle(4, 6);
var tri = new Triangle(10, 8);

// Type checks
assertEquals(circle.getType(), "circle", "circle type");
assertEquals(rect.getType(), "rectangle", "rect type");
assertEquals(tri.getType(), "triangle", "tri type");

// Area
var circleArea = circle.area();
assert(circleArea > 78 && circleArea < 79, "circle area ~78.54");
assertEquals(rect.area(), 24, "rect area");
assertEquals(tri.area(), 40, "tri area");

// Perimeter
assertEquals(rect.perimeter(), 20, "rect perimeter");

// Serializable mixin
var serialized = circle.serialize();
assertEquals(serialized.type, "circle", "serialized type");
assertEquals(serialized.radius, 5, "serialized radius");

var serializedRect = rect.serialize();
assertEquals(serializedRect.width, 4, "serialized rect width");

// Comparable mixin
assertEquals(tri.compareTo(rect), 1, "tri > rect by area");
assertEquals(rect.compareTo(tri), -1, "rect < tri by area");

// instanceof
assert(circle instanceof Circle, "circle instanceof Circle");
assert(circle instanceof Shape, "circle instanceof Shape");
assert(rect instanceof Rectangle, "rect instanceof Rectangle");
assert(rect instanceof Shape, "rect instanceof Shape");

// Sort shapes by area
var shapes = [tri, circle, rect];
shapes.sort(function(a, b) { return a.compareTo(b); });
assertEquals(shapes[0].getType(), "rectangle", "sorted smallest");
assertEquals(shapes[1].getType(), "triangle", "sorted middle");
assertEquals(shapes[2].getType(), "circle", "sorted largest");

// ============================================================
// 7. Graph with BFS/DFS
// ============================================================

function createGraph() {
  var adjacency = {};

  return {
    addNode: function(id) {
      if (!adjacency[id]) adjacency[id] = [];
    },
    addEdge: function(from, to) {
      if (!adjacency[from]) adjacency[from] = [];
      if (!adjacency[to]) adjacency[to] = [];
      adjacency[from].push(to);
      adjacency[to].push(from);
    },
    bfs: function(start) {
      var visited = {};
      var order = [];
      var queue = [start];
      visited[start] = true;
      while (queue.length > 0) {
        var node = queue.shift();
        order.push(node);
        var neighbors = adjacency[node] || [];
        for (var i = 0; i < neighbors.length; i++) {
          if (!visited[neighbors[i]]) {
            visited[neighbors[i]] = true;
            queue.push(neighbors[i]);
          }
        }
      }
      return order;
    },
    dfs: function(start) {
      var visited = {};
      var order = [];
      function visit(node) {
        if (visited[node]) return;
        visited[node] = true;
        order.push(node);
        var neighbors = adjacency[node] || [];
        for (var i = 0; i < neighbors.length; i++) {
          visit(neighbors[i]);
        }
      }
      visit(start);
      return order;
    },
    shortestPath: function(start, end) {
      var visited = {};
      var prev = {};
      var queue = [start];
      visited[start] = true;
      prev[start] = null;
      while (queue.length > 0) {
        var node = queue.shift();
        if (node === end) {
          // Reconstruct path
          var path = [];
          var curr = end;
          while (curr !== null) {
            path.push(curr);
            curr = prev[curr];
          }
          path.reverse();
          return path;
        }
        var neighbors = adjacency[node] || [];
        for (var i = 0; i < neighbors.length; i++) {
          if (!visited[neighbors[i]]) {
            visited[neighbors[i]] = true;
            prev[neighbors[i]] = node;
            queue.push(neighbors[i]);
          }
        }
      }
      return null;
    },
    hasPath: function(start, end) {
      return this.shortestPath(start, end) !== null;
    }
  };
}

var graph = createGraph();
graph.addEdge("A", "B");
graph.addEdge("A", "C");
graph.addEdge("B", "D");
graph.addEdge("C", "D");
graph.addEdge("D", "E");

var bfsOrder = graph.bfs("A");
assertEquals(bfsOrder[0], "A", "bfs start");
assertEquals(bfsOrder.length, 5, "bfs visits all");

var dfsOrder = graph.dfs("A");
assertEquals(dfsOrder[0], "A", "dfs start");
assertEquals(dfsOrder.length, 5, "dfs visits all");

var path = graph.shortestPath("A", "E");
assert(path !== null, "shortest path exists");
assertEquals(path[0], "A", "path starts at A");
assertEquals(path[path.length - 1], "E", "path ends at E");
assert(path.length <= 4, "path length reasonable");

assert(graph.hasPath("A", "E"), "A connected to E");

// Disconnected node
graph.addNode("Z");
assert(!graph.hasPath("A", "Z"), "A not connected to Z");

// ============================================================
// 8. Priority Queue (min-heap)
// ============================================================

function PriorityQueue() {
  var heap = [];

  function parentIdx(i) { return Math.floor((i - 1) / 2); }
  function leftChild(i) { return 2 * i + 1; }
  function rightChild(i) { return 2 * i + 2; }

  function swap(i, j) {
    var tmp = heap[i];
    heap[i] = heap[j];
    heap[j] = tmp;
  }

  function siftUp(i) {
    while (i > 0 && heap[parentIdx(i)].priority > heap[i].priority) {
      swap(i, parentIdx(i));
      i = parentIdx(i);
    }
  }

  function siftDown(i) {
    var smallest = i;
    var l = leftChild(i);
    var r = rightChild(i);
    if (l < heap.length && heap[l].priority < heap[smallest].priority) smallest = l;
    if (r < heap.length && heap[r].priority < heap[smallest].priority) smallest = r;
    if (smallest !== i) {
      swap(i, smallest);
      siftDown(smallest);
    }
  }

  return {
    enqueue: function(value, priority) {
      heap.push({ value: value, priority: priority });
      siftUp(heap.length - 1);
    },
    dequeue: function() {
      if (heap.length === 0) return undefined;
      var min = heap[0];
      heap[0] = heap[heap.length - 1];
      heap.pop();
      if (heap.length > 0) siftDown(0);
      return min.value;
    },
    peek: function() {
      return heap.length > 0 ? heap[0].value : undefined;
    },
    size: function() {
      return heap.length;
    }
  };
}

var pq = PriorityQueue();
pq.enqueue("low", 10);
pq.enqueue("critical", 1);
pq.enqueue("medium", 5);
pq.enqueue("high", 3);

assertEquals(pq.size(), 4, "pq size");
assertEquals(pq.peek(), "critical", "pq peek");
assertEquals(pq.dequeue(), "critical", "pq dequeue 1");
assertEquals(pq.dequeue(), "high", "pq dequeue 2");
assertEquals(pq.dequeue(), "medium", "pq dequeue 3");
assertEquals(pq.dequeue(), "low", "pq dequeue 4");
assertEquals(pq.size(), 0, "pq empty");

// ============================================================
// 9. Interpreter for a Simple Stack Language
// ============================================================

function createStackVM() {
  var stack = [];
  var variables = {};

  var execute = function(program) {
    var tokens = program.split(" ");
    for (var i = 0; i < tokens.length; i++) {
      var tok = tokens[i];
      if (tok === "") continue;

      // Numbers
      if (tok[0] >= "0" && tok[0] <= "9") {
        stack.push(Number(tok));
        continue;
      }

      // Operators
      if (tok === "+") {
        var b = stack.pop();
        var a = stack.pop();
        stack.push(a + b);
      } else if (tok === "-") {
        var b2 = stack.pop();
        var a2 = stack.pop();
        stack.push(a2 - b2);
      } else if (tok === "*") {
        var b3 = stack.pop();
        var a3 = stack.pop();
        stack.push(a3 * b3);
      } else if (tok === "/") {
        var b4 = stack.pop();
        var a4 = stack.pop();
        stack.push(a4 / b4);
      } else if (tok === "DUP") {
        stack.push(stack[stack.length - 1]);
      } else if (tok === "SWAP") {
        var x = stack.pop();
        var y = stack.pop();
        stack.push(x);
        stack.push(y);
      } else if (tok === "DROP") {
        stack.pop();
      } else if (tok === "OVER") {
        stack.push(stack[stack.length - 2]);
      } else if (tok === "ROT") {
        var c = stack.pop();
        var b5 = stack.pop();
        var a5 = stack.pop();
        stack.push(b5);
        stack.push(c);
        stack.push(a5);
      } else if (tok[0] === "!" && tok.length > 1) {
        // Store: !varname
        variables[tok.slice(1)] = stack.pop();
      } else if (tok[0] === "@" && tok.length > 1) {
        // Load: @varname
        stack.push(variables[tok.slice(1)]);
      }
    }
    return stack;
  };

  return { execute: execute, stack: stack };
}

var vm = createStackVM();
var st = vm.execute("3 4 +");
assertEquals(st[st.length - 1], 7, "stack vm 3+4");

vm = createStackVM();
st = vm.execute("10 3 - 2 *");
assertEquals(st[st.length - 1], 14, "stack vm (10-3)*2");

vm = createStackVM();
st = vm.execute("5 DUP *");
assertEquals(st[st.length - 1], 25, "stack vm 5 DUP * = 25");

vm = createStackVM();
st = vm.execute("1 2 SWAP");
assertEquals(st[0], 2, "stack vm swap [0]");
assertEquals(st[1], 1, "stack vm swap [1]");

vm = createStackVM();
st = vm.execute("42 !x 10 @x +");
assertEquals(st[st.length - 1], 52, "stack vm variables");

// ============================================================
// 10. Topological Sort
// ============================================================

function topoSort(deps) {
  var nodes = Object.keys(deps);
  var visited = {};
  var result = [];

  function visit(node) {
    if (visited[node] === "done") return;
    if (visited[node] === "visiting") throw "Cycle detected at " + node;
    visited[node] = "visiting";
    var d = deps[node] || [];
    for (var i = 0; i < d.length; i++) {
      visit(d[i]);
    }
    visited[node] = "done";
    result.push(node);
  }

  for (var i = 0; i < nodes.length; i++) {
    visit(nodes[i]);
  }

  return result;
}

var order = topoSort({
  "app": ["lib", "utils"],
  "lib": ["core"],
  "utils": ["core"],
  "core": []
});

// core should come before lib and utils, which come before app
assert(order.indexOf("core") < order.indexOf("lib"), "topo: core before lib");
assert(order.indexOf("core") < order.indexOf("utils"), "topo: core before utils");
assert(order.indexOf("lib") < order.indexOf("app"), "topo: lib before app");
assert(order.indexOf("utils") < order.indexOf("app"), "topo: utils before app");

// Cycle detection
var hasCycle = false;
try {
  topoSort({ "a": ["b"], "b": ["c"], "c": ["a"] });
} catch (e) {
  hasCycle = true;
}
assert(hasCycle, "topo sort cycle detection");

// ============================================================
// 11. Interpreter for a simple expression language
// ============================================================

function createInterpreter() {
  var env = {};

  function evalExpr(expr) {
    expr = expr.trim();
    // Simple binary expression: a op b (check first since variables can start expressions)
    var parts = expr.split(" ");
    if (parts.length === 3) {
      var left = evalExpr(parts[0]);
      var op = parts[1];
      var right = evalExpr(parts[2]);
      if (op === "+") return left + right;
      if (op === "-") return left - right;
      if (op === "*") return left * right;
      if (op === "/") return left / right;
    }
    // Try number
    if (expr[0] >= "0" && expr[0] <= "9") {
      return Number(expr);
    }
    // Try variable
    if (expr[0] >= "a" && expr[0] <= "z") {
      if (env[expr] !== undefined) return env[expr];
      return 0;
    }
    return 0;
  }

  function interpret(program) {
    var lines = program.split(";");
    var lastResult = null;

    for (var li = 0; li < lines.length; li++) {
      var line = lines[li].trim();
      if (line === "") continue;

      // Assignment: let x = expr
      if (line.slice(0, 4) === "let ") {
        var eqIdx = line.indexOf("=");
        var varName = line.slice(4, eqIdx).trim();
        var exprStr = line.slice(eqIdx + 1).trim();
        lastResult = evalExpr(exprStr);
        env[varName] = lastResult;
      } else {
        lastResult = evalExpr(line);
      }
    }
    return lastResult;
  }

  return { interpret: interpret, getVar: function(name) { return env[name]; } };
}

var interp = createInterpreter();
var res = interp.interpret("let x = 10; let y = 20; x + y");
assertEquals(res, 30, "interpreter x+y");
assertEquals(interp.getVar("x"), 10, "interpreter var x");
assertEquals(interp.getVar("y"), 20, "interpreter var y");

var interp2 = createInterpreter();
var res2 = interp2.interpret("let a = 5; let b = 3; a * b");
assertEquals(res2, 15, "interpreter a*b");

// ============================================================
// 12. Conway's Game of Life (one generation)
// ============================================================

function gameOfLife(grid) {
  var rows = grid.length;
  var cols = grid[0].length;

  function countNeighbors(r, c) {
    var count = 0;
    for (var dr = -1; dr <= 1; dr++) {
      for (var dc = -1; dc <= 1; dc++) {
        if (dr === 0 && dc === 0) continue;
        var nr = r + dr;
        var nc = c + dc;
        if (nr >= 0 && nr < rows && nc >= 0 && nc < cols && grid[nr][nc] === 1) {
          count = count + 1;
        }
      }
    }
    return count;
  }

  var next = [];
  for (var r = 0; r < rows; r++) {
    next.push([]);
    for (var c = 0; c < cols; c++) {
      var neighbors = countNeighbors(r, c);
      if (grid[r][c] === 1) {
        // Alive: survives with 2 or 3 neighbors
        next[r].push((neighbors === 2 || neighbors === 3) ? 1 : 0);
      } else {
        // Dead: born with exactly 3 neighbors
        next[r].push(neighbors === 3 ? 1 : 0);
      }
    }
  }
  return next;
}

// Blinker oscillator
var blinker = [
  [0, 0, 0, 0, 0],
  [0, 0, 1, 0, 0],
  [0, 0, 1, 0, 0],
  [0, 0, 1, 0, 0],
  [0, 0, 0, 0, 0]
];

var blinker2 = gameOfLife(blinker);
assertEquals(blinker2[2][1], 1, "blinker gen2 [2][1]");
assertEquals(blinker2[2][2], 1, "blinker gen2 [2][2]");
assertEquals(blinker2[2][3], 1, "blinker gen2 [2][3]");
assertEquals(blinker2[1][2], 0, "blinker gen2 [1][2] dead");
assertEquals(blinker2[3][2], 0, "blinker gen2 [3][2] dead");

// Two generations should return to original
var blinker3 = gameOfLife(blinker2);
assertEquals(blinker3[1][2], 1, "blinker gen3 back to original");
assertEquals(blinker3[2][2], 1, "blinker gen3 center");
assertEquals(blinker3[3][2], 1, "blinker gen3 bottom");

// Block (still life)
var block = [
  [0, 0, 0, 0],
  [0, 1, 1, 0],
  [0, 1, 1, 0],
  [0, 0, 0, 0]
];
var block2 = gameOfLife(block);
assertEquals(block2[1][1], 1, "block stable [1][1]");
assertEquals(block2[1][2], 1, "block stable [1][2]");
assertEquals(block2[2][1], 1, "block stable [2][1]");
assertEquals(block2[2][2], 1, "block stable [2][2]");

// ============================================================
// 13. String Pattern Matcher (glob-like: * and ?)
// ============================================================

function globMatch(pattern, str) {
  var pi = 0;
  var si = 0;
  var starPi = -1;
  var starSi = -1;

  while (si < str.length) {
    if (pi < pattern.length && (pattern[pi] === str[si] || pattern[pi] === "?")) {
      pi = pi + 1;
      si = si + 1;
    } else if (pi < pattern.length && pattern[pi] === "*") {
      starPi = pi;
      starSi = si;
      pi = pi + 1;
    } else if (starPi >= 0) {
      pi = starPi + 1;
      starSi = starSi + 1;
      si = starSi;
    } else {
      return false;
    }
  }

  while (pi < pattern.length && pattern[pi] === "*") {
    pi = pi + 1;
  }

  return pi === pattern.length;
}

assert(globMatch("*.js", "test.js"), "glob *.js matches test.js");
assert(globMatch("*.js", "app.min.js"), "glob *.js matches app.min.js");
assert(!globMatch("*.js", "test.ts"), "glob *.js no match test.ts");
assert(globMatch("test_?", "test_a"), "glob test_? matches test_a");
assert(!globMatch("test_?", "test_ab"), "glob test_? no match test_ab");
assert(globMatch("*", "anything"), "glob * matches anything");
assert(globMatch("src/*.js", "src/app.js"), "glob src/*.js");
assert(!globMatch("src/*.js", "lib/app.js"), "glob src/*.js no match lib");
assert(globMatch("**", "a/b/c"), "glob ** matches path");
assert(globMatch("a*b", "aXYZb"), "glob a*b matches aXYZb");
assert(globMatch("a?b", "aXb"), "glob a?b matches aXb");

// ============================================================
// 14. Encoding/Decoding (Base64-like simple encoding)
// ============================================================

var BASE64_CHARS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

function simpleEncode(str) {
  var result = "";
  for (var i = 0; i < str.length; i++) {
    var code = str.charCodeAt(i);
    var high = Math.floor(code / 64);
    var low = code % 64;
    result = result + BASE64_CHARS[high] + BASE64_CHARS[low];
  }
  return result;
}

function simpleDecode(encoded) {
  var result = "";
  for (var i = 0; i < encoded.length; i = i + 2) {
    var high = BASE64_CHARS.indexOf(encoded[i]);
    var low = BASE64_CHARS.indexOf(encoded[i + 1]);
    result = result + String.fromCharCode(high * 64 + low);
  }
  return result;
}

assertEquals(simpleDecode(simpleEncode("Hello")), "Hello", "encode/decode Hello");
assertEquals(simpleDecode(simpleEncode("Test 123!")), "Test 123!", "encode/decode Test 123!");
assertEquals(simpleDecode(simpleEncode("")), "", "encode/decode empty");

// ============================================================
// 15. Iterator protocol (manual)
// ============================================================

function rangeIterator(start, end, step) {
  if (step === undefined) step = 1;
  var current = start;
  return {
    next: function() {
      if (current >= end) return { done: true, value: undefined };
      var val = current;
      current = current + step;
      return { done: false, value: val };
    }
  };
}

function mapIterator(iter, fn) {
  return {
    next: function() {
      var result = iter.next();
      if (result.done) return result;
      return { done: false, value: fn(result.value) };
    }
  };
}

function filterIterator(iter, pred) {
  return {
    next: function() {
      while (true) {
        var result = iter.next();
        if (result.done) return result;
        if (pred(result.value)) return result;
      }
    }
  };
}

function collectIterator(iter) {
  var result = [];
  while (true) {
    var item = iter.next();
    if (item.done) break;
    result.push(item.value);
  }
  return result;
}

var nums = rangeIterator(0, 10);
var evens = filterIterator(nums, function(x) { return x % 2 === 0; });
var doubled = mapIterator(evens, function(x) { return x * 2; });
var collected = collectIterator(doubled);
assertArrayEquals(collected, [0, 4, 8, 12, 16], "iterator chain");

var simple = collectIterator(rangeIterator(1, 6));
assertArrayEquals(simple, [1, 2, 3, 4, 5], "range iterator");

var stepped = collectIterator(rangeIterator(0, 20, 5));
assertArrayEquals(stepped, [0, 5, 10, 15], "range step iterator");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
