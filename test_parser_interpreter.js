// Recursive descent parser and tree-walking interpreter for arithmetic
var passed = 0;
var failed = 0;
function test(name, fn) {
  try {
    var result = fn();
    if (result === true) { passed++; }
    else { console.log("FAIL: " + name + " => " + result); failed++; }
  } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
}

// === Tokenizer ===
function tokenize(input) {
  var tokens = [];
  var i = 0;
  while (i < input.length) {
    var ch = input[i];
    if (ch === " " || ch === "\t") { i++; continue; }
    if (ch >= "0" && ch <= "9") {
      var num = "";
      while (i < input.length && ((input[i] >= "0" && input[i] <= "9") || input[i] === ".")) {
        num += input[i]; i++;
      }
      tokens.push({ type: "NUM", value: parseFloat(num) });
      continue;
    }
    if ((ch >= "a" && ch <= "z") || (ch >= "A" && ch <= "Z") || ch === "_") {
      var id = "";
      while (i < input.length && ((input[i] >= "a" && input[i] <= "z") || (input[i] >= "A" && input[i] <= "Z") || (input[i] >= "0" && input[i] <= "9") || input[i] === "_")) {
        id += input[i]; i++;
      }
      if (id === "let" || id === "if" || id === "else" || id === "fn" || id === "return") {
        tokens.push({ type: "KW", value: id });
      } else {
        tokens.push({ type: "ID", value: id });
      }
      continue;
    }
    if (ch === "+" || ch === "-" || ch === "*" || ch === "/" || ch === "%" ||
        ch === "(" || ch === ")" || ch === "{" || ch === "}" || ch === "," ||
        ch === ";" || ch === "=") {
      if (ch === "=" && i + 1 < input.length && input[i + 1] === "=") {
        tokens.push({ type: "OP", value: "==" }); i += 2;
      } else {
        tokens.push({ type: "OP", value: ch }); i++;
      }
      continue;
    }
    if (ch === "<" || ch === ">") {
      if (i + 1 < input.length && input[i + 1] === "=") {
        tokens.push({ type: "OP", value: ch + "=" }); i += 2;
      } else {
        tokens.push({ type: "OP", value: ch }); i++;
      }
      continue;
    }
    i++; // skip unknown
  }
  tokens.push({ type: "EOF", value: null });
  return tokens;
}

// === Parser → AST ===
function Parser(tokens) {
  this.tokens = tokens;
  this.pos = 0;
}
Parser.prototype.peek = function() { return this.tokens[this.pos]; };
Parser.prototype.eat = function(expected) {
  var t = this.tokens[this.pos];
  if (expected && (t.type !== expected.split(":")[0] || (expected.indexOf(":") >= 0 && t.value !== expected.split(":")[1]))) {
    throw new Error("Expected " + expected + " but got " + t.type + ":" + t.value);
  }
  this.pos++;
  return t;
};
Parser.prototype.match = function(type, value) {
  var t = this.peek();
  return t.type === type && (value === undefined || t.value === value);
};

Parser.prototype.parseProgram = function() {
  var stmts = [];
  while (!this.match("EOF")) stmts.push(this.parseStatement());
  return { type: "Program", body: stmts };
};

Parser.prototype.parseStatement = function() {
  if (this.match("KW", "let")) return this.parseLetStmt();
  if (this.match("KW", "if")) return this.parseIfStmt();
  if (this.match("KW", "fn")) return this.parseFnDecl();
  if (this.match("KW", "return")) return this.parseReturnStmt();
  var expr = this.parseExpr();
  if (this.match("OP", ";")) this.eat();
  return { type: "ExprStmt", expr: expr };
};

Parser.prototype.parseLetStmt = function() {
  this.eat("KW:let");
  var name = this.eat("ID").value;
  this.eat("OP:=");
  var init = this.parseExpr();
  if (this.match("OP", ";")) this.eat();
  return { type: "Let", name: name, init: init };
};

Parser.prototype.parseIfStmt = function() {
  this.eat("KW:if");
  this.eat("OP:(");
  var cond = this.parseExpr();
  this.eat("OP:)");
  var then = this.parseBlock();
  var els = null;
  if (this.match("KW", "else")) { this.eat(); els = this.parseBlock(); }
  return { type: "If", cond: cond, then: then, else: els };
};

Parser.prototype.parseFnDecl = function() {
  this.eat("KW:fn");
  var name = this.eat("ID").value;
  this.eat("OP:(");
  var params = [];
  while (!this.match("OP", ")")) {
    if (params.length > 0) this.eat("OP:,");
    params.push(this.eat("ID").value);
  }
  this.eat("OP:)");
  var body = this.parseBlock();
  return { type: "FnDecl", name: name, params: params, body: body };
};

Parser.prototype.parseReturnStmt = function() {
  this.eat("KW:return");
  var expr = this.parseExpr();
  if (this.match("OP", ";")) this.eat();
  return { type: "Return", expr: expr };
};

Parser.prototype.parseBlock = function() {
  this.eat("OP:{");
  var stmts = [];
  while (!this.match("OP", "}")) stmts.push(this.parseStatement());
  this.eat("OP:}");
  return { type: "Block", body: stmts };
};

Parser.prototype.parseExpr = function() { return this.parseComparison(); };

Parser.prototype.parseComparison = function() {
  var left = this.parseAddSub();
  while (this.match("OP", "<") || this.match("OP", ">") || this.match("OP", "<=") || this.match("OP", ">=") || this.match("OP", "==")) {
    var op = this.eat().value;
    var right = this.parseAddSub();
    left = { type: "BinOp", op: op, left: left, right: right };
  }
  return left;
};

Parser.prototype.parseAddSub = function() {
  var left = this.parseMulDiv();
  while (this.match("OP", "+") || this.match("OP", "-")) {
    var op = this.eat().value;
    var right = this.parseMulDiv();
    left = { type: "BinOp", op: op, left: left, right: right };
  }
  return left;
};

Parser.prototype.parseMulDiv = function() {
  var left = this.parseAtom();
  while (this.match("OP", "*") || this.match("OP", "/") || this.match("OP", "%")) {
    var op = this.eat().value;
    var right = this.parseAtom();
    left = { type: "BinOp", op: op, left: left, right: right };
  }
  return left;
};

Parser.prototype.parseAtom = function() {
  if (this.match("NUM")) return { type: "Num", value: this.eat().value };
  if (this.match("OP", "(")) {
    this.eat();
    var expr = this.parseExpr();
    this.eat("OP:)");
    return expr;
  }
  if (this.match("OP", "-")) {
    this.eat();
    return { type: "UnaryOp", op: "-", expr: this.parseAtom() };
  }
  if (this.match("ID")) {
    var name = this.eat().value;
    var expr = { type: "Var", name: name };
    // Check for function call(s) — handle chaining like a(1)(2)(3)
    while (this.match("OP", "(")) {
      this.eat();
      var args = [];
      while (!this.match("OP", ")")) {
        if (args.length > 0) this.eat("OP:,");
        args.push(this.parseExpr());
      }
      this.eat("OP:)");
      expr = { type: "Call", callee: expr, args: args };
    }
    if (expr.type === "Var") {
      // Check for assignment
      if (this.match("OP", "=")) {
        this.eat();
        var value = this.parseExpr();
        return { type: "Assign", name: name, value: value };
      }
    }
    return expr;
  }
  throw new Error("Unexpected token: " + this.peek().type + ":" + this.peek().value);
};

// === Interpreter ===
function Env(parent) {
  this.vars = {};
  this.parent = parent || null;
}
Env.prototype.get = function(name) {
  if (this.vars.hasOwnProperty(name)) return this.vars[name];
  if (this.parent) return this.parent.get(name);
  throw new Error("Undefined variable: " + name);
};
Env.prototype.set = function(name, value) {
  if (this.vars.hasOwnProperty(name)) { this.vars[name] = value; return; }
  if (this.parent) { this.parent.set(name, value); return; }
  throw new Error("Undefined variable: " + name);
};
Env.prototype.define = function(name, value) { this.vars[name] = value; };

function RETURN_SIGNAL(value) { this.value = value; }

function interpret(node, env) {
  switch (node.type) {
    case "Program":
      var last = undefined;
      for (var i = 0; i < node.body.length; i++) {
        last = interpret(node.body[i], env);
        if (last instanceof RETURN_SIGNAL) return last;
      }
      return last;

    case "Block":
      var blockEnv = new Env(env);
      var last = undefined;
      for (var i = 0; i < node.body.length; i++) {
        last = interpret(node.body[i], blockEnv);
        if (last instanceof RETURN_SIGNAL) return last;
      }
      return last;

    case "Let":
      var val = interpret(node.init, env);
      env.define(node.name, val);
      return val;

    case "If":
      var cond = interpret(node.cond, env);
      if (cond) return interpret(node.then, env);
      else if (node.else) return interpret(node.else, env);
      return undefined;

    case "FnDecl":
      var closure = { params: node.params, body: node.body, env: env };
      env.define(node.name, closure);
      return closure;

    case "Return":
      return new RETURN_SIGNAL(interpret(node.expr, env));

    case "ExprStmt":
      return interpret(node.expr, env);

    case "Assign":
      var val = interpret(node.value, env);
      env.set(node.name, val);
      return val;

    case "BinOp":
      var l = interpret(node.left, env);
      var r = interpret(node.right, env);
      switch (node.op) {
        case "+": return l + r;
        case "-": return l - r;
        case "*": return l * r;
        case "/": return l / r;
        case "%": return l % r;
        case "<": return l < r;
        case ">": return l > r;
        case "<=": return l <= r;
        case ">=": return l >= r;
        case "==": return l === r;
      }
      break;

    case "UnaryOp":
      if (node.op === "-") return -interpret(node.expr, env);
      break;

    case "Num": return node.value;

    case "Var": return env.get(node.name);

    case "Call":
      var fn = interpret(node.callee, env);
      var args = [];
      for (var i = 0; i < node.args.length; i++) args.push(interpret(node.args[i], env));
      var callEnv = new Env(fn.env);
      for (var i = 0; i < fn.params.length; i++) callEnv.define(fn.params[i], args[i]);
      var result = interpret(fn.body, callEnv);
      if (result instanceof RETURN_SIGNAL) return result.value;
      return result;
  }
}

function run(code) {
  var tokens = tokenize(code);
  var parser = new Parser(tokens);
  var ast = parser.parseProgram();
  var env = new Env();
  return interpret(ast, env);
}

// === Tests ===
test("arithmetic", function() { return run("2 + 3 * 4") === 14; });
test("parens", function() { return run("(2 + 3) * 4") === 20; });
test("unary minus", function() { return run("-5 + 10") === 5; });
test("variables", function() { return run("let x = 10; let y = 20; x + y") === 30; });
test("assignment", function() { return run("let x = 5; x = x + 1; x") === 6; });
test("comparison", function() { return run("3 < 5") === true; });

test("function", function() {
  return run("fn add(a, b) { return a + b; } add(3, 4)") === 7;
});

test("recursion (factorial)", function() {
  return run("fn fact(n) { if (n <= 1) { return 1; } else { return n * fact(n - 1); } } fact(10)") === 3628800;
});

test("fibonacci", function() {
  return run("fn fib(n) { if (n <= 1) { return n; } else { return fib(n - 1) + fib(n - 2); } } fib(8)") === 21;
});

test("closure", function() {
  return run("fn makeAdder(x) { fn adder(y) { return x + y; } return adder; } let add5 = makeAdder(5); add5(3)") === 8;
});

test("nested closure", function() {
  return run("fn a(x) { fn b(y) { fn c(z) { return x + y + z; } return c; } return b; } a(1)(2)(3)") === 6;
});

test("if/else", function() {
  return run("fn abs(x) { if (x < 0) { return -x; } else { return x; } } abs(-42)") === 42;
});

test("iterative with mutation", function() {
  return run("let sum = 0; let i = 1; fn loop() { if (i <= 10) { sum = sum + i; i = i + 1; loop(); } } loop(); sum") === 55;
});

test("GCD", function() {
  return run("fn gcd(a, b) { if (b == 0) { return a; } else { return gcd(b, a % b); } } gcd(48, 18)") === 6;
});

test("power", function() {
  return run("fn pow(base, exp) { if (exp == 0) { return 1; } else { return base * pow(base, exp - 1); } } pow(2, 10)") === 1024;
});

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
if (failed > 0) console.log(failed + " FAILED");
else console.log("ALL PASSED");
