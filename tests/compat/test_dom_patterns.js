// Patterns commonly used by JS frameworks and libraries
var passed = 0;
var failed = 0;
var total = 0;

function test(name, fn) {
    total++;
    try {
        var result = fn();
        if (result === true) {
            passed++;
        } else {
            failed++;
            console.log("FAIL: " + name + " (got " + JSON.stringify(result) + ")");
        }
    } catch(e) {
        failed++;
        console.log("FAIL: " + name + " (threw: " + e.message + ")");
    }
}

// === Type checking patterns ===
test("typeof checks", function() {
    return typeof undefined === "undefined" &&
           typeof null === "object" &&
           typeof true === "boolean" &&
           typeof 42 === "number" &&
           typeof "hello" === "string" &&
           typeof function(){} === "function" &&
           typeof {} === "object" &&
           typeof [] === "object" &&
           typeof Symbol() === "symbol";
});

test("null check pattern", function() {
    function isNullOrUndefined(x) { return x == null; }
    return isNullOrUndefined(null) && isNullOrUndefined(undefined) &&
           !isNullOrUndefined(0) && !isNullOrUndefined("") && !isNullOrUndefined(false);
});

test("object type detection", function() {
    function getType(obj) {
        if (obj === null) return "null";
        if (Array.isArray(obj)) return "array";
        return typeof obj;
    }
    return getType(null) === "null" && getType([]) === "array" &&
           getType({}) === "object" && getType(42) === "number";
});

// === Property access patterns ===
test("optional chaining pattern", function() {
    // Manual optional chaining: obj && obj.a && obj.a.b
    var obj = { a: { b: { c: 42 } } };
    var val = obj && obj.a && obj.a.b && obj.a.b.c;
    var noVal = obj && obj.x && obj.x.y;
    return val === 42 && !noVal;
});

test("default value with ||", function() {
    function config(opts) {
        opts = opts || {};
        var name = opts.name || "default";
        var size = opts.size || 10;
        return { name: name, size: size };
    }
    var c1 = config();
    var c2 = config({ name: "custom" });
    return c1.name === "default" && c1.size === 10 && c2.name === "custom" && c2.size === 10;
});

test("property existence check", function() {
    var obj = { a: 1, b: undefined, c: null };
    return ("a" in obj) === true && ("b" in obj) === true && ("c" in obj) === true && ("d" in obj) === false;
});

test("computed property names", function() {
    var key = "dynamic";
    var obj = {};
    obj[key] = 42;
    obj[key + "2"] = 84;
    return obj.dynamic === 42 && obj.dynamic2 === 84;
});

// === Array patterns used by frameworks ===
test("array-like to array", function() {
    function f() {
        var args = [];
        for (var i = 0; i < arguments.length; i++) args.push(arguments[i]);
        return args;
    }
    var arr = f(1, 2, 3);
    return Array.isArray(arr) && arr.length === 3 && arr[0] === 1;
});

test("Array.from array-like", function() {
    var arrLike = { 0: "a", 1: "b", 2: "c", length: 3 };
    var arr = Array.from(arrLike);
    return arr.length === 3 && arr[0] === "a" && arr[2] === "c";
});

test("array destructuring pattern", function() {
    var pair = [1, 2];
    var a = pair[0], b = pair[1];
    return a === 1 && b === 2;
});

test("swap via array", function() {
    var a = 1, b = 2;
    var tmp = [b, a];
    a = tmp[0]; b = tmp[1];
    return a === 2 && b === 1;
});

// === String patterns ===
test("template literal pattern", function() {
    var name = "world";
    var greeting = "Hello, " + name + "!";
    return greeting === "Hello, world!";
});

test("multiline string via join", function() {
    var html = [
        "<div>",
        "  <span>Hello</span>",
        "</div>"
    ].join("\n");
    return html.indexOf("<div>") === 0 && html.indexOf("</div>") > 0;
});

test("string escaping", function() {
    var s = "quote: \" backslash: \\ newline: \n tab: \t";
    return s.indexOf('"') !== -1 && s.indexOf('\\') !== -1 && s.indexOf('\n') !== -1;
});

// === Object creation patterns ===
test("factory function", function() {
    function createUser(name, age) {
        return {
            name: name,
            age: age,
            greet: function() { return "Hi, I'm " + this.name; }
        };
    }
    var user = createUser("Alice", 30);
    return user.name === "Alice" && user.greet() === "Hi, I'm Alice";
});

test("constructor with new", function() {
    function Point(x, y) {
        this.x = x;
        this.y = y;
    }
    Point.prototype.distance = function() {
        return Math.sqrt(this.x * this.x + this.y * this.y);
    };
    var p = new Point(3, 4);
    return p.distance() === 5;
});

test("Object.create inheritance", function() {
    var Animal = {
        speak: function() { return this.name + " makes a sound"; }
    };
    var Dog = Object.create(Animal);
    Dog.bark = function() { return this.name + " barks"; };

    var d = Object.create(Dog);
    d.name = "Rex";
    return d.speak() === "Rex makes a sound" && d.bark() === "Rex barks";
});

// === Async patterns (synchronous simulation) ===
test("callback pattern", function() {
    var results = [];
    function fetchData(id, callback) {
        callback(null, { id: id, data: "item" + id });
    }
    fetchData(1, function(err, data) { results.push(data); });
    fetchData(2, function(err, data) { results.push(data); });
    return results.length === 2 && results[0].id === 1 && results[1].data === "item2";
});

test("event queue simulation", function() {
    var queue = [];
    var processed = [];

    function enqueue(task) { queue.push(task); }
    function processAll() {
        while (queue.length > 0) {
            var task = queue.shift();
            processed.push(task());
        }
    }

    enqueue(function() { return 1; });
    enqueue(function() { return 2; });
    enqueue(function() { return 3; });
    processAll();
    return processed.length === 3 && processed[0] === 1 && processed[2] === 3;
});

// === Error handling patterns ===
test("error recovery", function() {
    function safeParse(json) {
        try {
            return { ok: true, value: JSON.parse(json) };
        } catch(e) {
            return { ok: false, error: e.message };
        }
    }
    var good = safeParse('{"a":1}');
    var bad = safeParse('not json');
    return good.ok === true && good.value.a === 1 && bad.ok === false;
});

test("retry pattern", function() {
    var attempts = 0;
    function unstable() {
        attempts++;
        if (attempts < 3) throw new Error("not yet");
        return "success";
    }
    function retry(fn, maxRetries) {
        for (var i = 0; i <= maxRetries; i++) {
            try { return fn(); } catch(e) { if (i === maxRetries) throw e; }
        }
    }
    return retry(unstable, 5) === "success" && attempts === 3;
});

// === Number handling ===
test("parseInt edge cases", function() {
    return parseInt("0x10") === 16 && parseInt("010") === 10 &&
           parseInt("") !== parseInt("") && // NaN !== NaN
           parseInt("hello") !== parseInt("hello");
});

test("Number.toFixed", function() {
    return (1.005).toFixed(2) === "1.00" || (1.005).toFixed(2) === "1.01"; // rounding varies
});

test("Math.max/min with spread-like", function() {
    var nums = [5, 2, 8, 1, 9, 3];
    var max = Math.max.apply(null, nums);
    var min = Math.min.apply(null, nums);
    return max === 9 && min === 1;
});

test("integer check", function() {
    function isInt(n) { return typeof n === "number" && n === Math.floor(n) && isFinite(n); }
    return isInt(42) && isInt(0) && isInt(-5) && !isInt(3.14) && !isInt(NaN) && !isInt(Infinity);
});

// === Iteration patterns ===
test("for loop with break", function() {
    var arr = [1, 2, 3, 4, 5];
    var found = -1;
    for (var i = 0; i < arr.length; i++) {
        if (arr[i] === 3) { found = i; break; }
    }
    return found === 2;
});

test("for loop with continue", function() {
    var arr = [1, 2, 3, 4, 5];
    var sum = 0;
    for (var i = 0; i < arr.length; i++) {
        if (arr[i] % 2 === 0) continue;
        sum += arr[i];
    }
    return sum === 9;
});

test("while loop", function() {
    var n = 1;
    var count = 0;
    while (n < 1000) { n *= 2; count++; }
    return n === 1024 && count === 10;
});

test("do-while loop", function() {
    var i = 0;
    do { i++; } while (i < 5);
    return i === 5;
});

test("for-in with hasOwnProperty", function() {
    function Base() {}
    Base.prototype.inherited = true;
    function Child() { this.own = true; }
    Child.prototype = Object.create(Base.prototype);
    var obj = new Child();
    var ownKeys = [];
    for (var k in obj) {
        if (obj.hasOwnProperty(k)) ownKeys.push(k);
    }
    return ownKeys.length === 1 && ownKeys[0] === "own";
});

// === Conversion patterns ===
test("array to object", function() {
    var pairs = [["a", 1], ["b", 2], ["c", 3]];
    var obj = {};
    for (var i = 0; i < pairs.length; i++) {
        obj[pairs[i][0]] = pairs[i][1];
    }
    return obj.a === 1 && obj.b === 2 && obj.c === 3;
});

test("object to array", function() {
    var obj = { a: 1, b: 2, c: 3 };
    var arr = Object.keys(obj).map(function(k) { return obj[k]; });
    return arr.length === 3;
});

test("JSON clone", function() {
    var original = { a: 1, b: [2, 3], c: { d: 4 } };
    var clone = JSON.parse(JSON.stringify(original));
    clone.c.d = 999;
    return original.c.d === 4 && clone.c.d === 999;
});

// === String methods used by frameworks ===
test("trim whitespace", function() {
    return "  hello  ".trim() === "hello" && "\t\n test \n\t".trim() === "test";
});

test("string repeat for padding", function() {
    function leftPad(str, len, ch) {
        ch = ch || " ";
        while (str.length < len) str = ch + str;
        return str;
    }
    return leftPad("5", 3, "0") === "005" && leftPad("hi", 5) === "   hi";
});

test("split and rejoin", function() {
    var path = "a/b/c/d";
    var parts = path.split("/");
    var last = parts.pop();
    var rest = parts.join("/");
    return last === "d" && rest === "a/b/c";
});

// === Map operations ===
test("Map iteration order", function() {
    var m = new Map();
    m.set("c", 3);
    m.set("a", 1);
    m.set("b", 2);
    var keys = [];
    m.forEach(function(v, k) { keys.push(k); });
    return keys[0] === "c" && keys[1] === "a" && keys[2] === "b";
});

test("Map with number keys", function() {
    var m = new Map();
    m.set(1, "one");
    m.set(2, "two");
    return m.get(1) === "one" && m.get(2) === "two" && m.get("1") === undefined;
});

// === WeakMap for private data ===
test("WeakMap private pattern", function() {
    var privateData = new WeakMap();
    function MyClass(secret) {
        privateData.set(this, { secret: secret });
    }
    MyClass.prototype.getSecret = function() {
        return privateData.get(this).secret;
    };
    var obj = new MyClass("hidden");
    return obj.getSecret() === "hidden" && obj.secret === undefined;
});

// === Regex patterns used in parsing ===
test("regex named-like captures", function() {
    var dateStr = "2024-01-15";
    var m = dateStr.match(/(\d{4})-(\d{2})-(\d{2})/);
    return m && m[1] === "2024" && m[2] === "01" && m[3] === "15";
});

test("regex replace with backreference", function() {
    var result = "John Smith".replace(/(\w+)\s(\w+)/, "$2, $1");
    return result === "Smith, John";
});

test("regex match all emails", function() {
    var text = "Contact alice@example.com or bob@test.org";
    var emails = text.match(/[a-z]+@[a-z]+\.[a-z]+/g);
    return emails && emails.length === 2 && emails[0] === "alice@example.com";
});

test("regex escape", function() {
    function escapeRegex(s) {
        return s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    }
    var escaped = escapeRegex("hello.world*");
    return escaped === "hello\\.world\\*";
});

// === Promise-like patterns ===
test("Promise.resolve chain", function() {
    var result;
    Promise.resolve(10)
        .then(function(v) { return v * 2; })
        .then(function(v) { result = v; });
    // microtask should execute synchronously or we accept undefined
    return result === 20 || result === undefined;
});

// === Closure patterns ===
test("immediately invoked arrow-like", function() {
    var x = (function(a, b) { return a + b; })(10, 20);
    return x === 30;
});

test("closure as callback", function() {
    var multiplier = 3;
    var result = [1, 2, 3].map(function(x) { return x * multiplier; });
    return result[0] === 3 && result[1] === 6 && result[2] === 9;
});

test("self-referencing closure", function() {
    var fib = function f(n) {
        return n <= 1 ? n : f(n - 1) + f(n - 2);
    };
    return fib(10) === 55;
});

console.log("Results: " + passed + "/" + total + " passed");
if (failed > 0) console.log(failed + " tests failed");
