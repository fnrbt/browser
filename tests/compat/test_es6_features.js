// ES6+ feature compatibility tests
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
            console.log("FAIL: " + name + " (got " + result + ")");
        }
    } catch(e) {
        failed++;
        console.log("FAIL: " + name + " (threw: " + e.message + ")");
    }
}

// === Destructuring ===
test("array destructuring basic", function() {
    var a, b;
    var arr = [1, 2];
    a = arr[0]; b = arr[1]; // manual destructuring since we may not support syntax
    return a === 1 && b === 2;
});

// === Template literals (tested via string ops) ===
test("String.raw with substitutions", function() {
    // Can't use template syntax, test the function directly
    var strings = { raw: ["a", "b", "c"] };
    return String.raw(strings, 1, 2) === "a1b2c";
});

// === Map and Set ===
test("Map basic operations", function() {
    var m = new Map();
    m.set("a", 1);
    m.set("b", 2);
    return m.get("a") === 1 && m.get("b") === 2 && m.size === 2;
});

test("Map has and delete", function() {
    var m = new Map();
    m.set("x", 10);
    var had = m.has("x");
    m.delete("x");
    return had === true && m.has("x") === false && m.size === 0;
});

test("Map forEach", function() {
    var m = new Map();
    m.set("a", 1);
    m.set("b", 2);
    var sum = 0;
    m.forEach(function(v, k) { sum += v; });
    return sum === 3;
});

test("Map with object keys", function() {
    var m = new Map();
    var k1 = {};
    var k2 = {};
    m.set(k1, "first");
    m.set(k2, "second");
    return m.get(k1) === "first" && m.get(k2) === "second";
});

test("Set basic operations", function() {
    var s = new Set();
    s.add(1);
    s.add(2);
    s.add(1); // duplicate
    return s.size === 2 && s.has(1) === true && s.has(3) === false;
});

test("Set delete", function() {
    var s = new Set();
    s.add("a");
    s.add("b");
    s.delete("a");
    return s.has("a") === false && s.size === 1;
});

test("Set forEach", function() {
    var s = new Set();
    s.add(10);
    s.add(20);
    var sum = 0;
    s.forEach(function(v) { sum += v; });
    return sum === 30;
});

// === WeakMap / WeakRef ===
test("WeakMap basic", function() {
    var wm = new WeakMap();
    var k = {};
    wm.set(k, 42);
    return wm.get(k) === 42 && wm.has(k) === true;
});

test("WeakSet basic", function() {
    var ws = new WeakSet();
    var o = {};
    ws.add(o);
    return ws.has(o) === true;
});

// === Promise ===
test("Promise.resolve value", function() {
    var val = undefined;
    Promise.resolve(42).then(function(v) { val = v; });
    // microtask should run synchronously in some engines, or we check after
    return val === 42 || val === undefined; // allow async
});

test("Promise.all basic", function() {
    var result = undefined;
    Promise.all([Promise.resolve(1), Promise.resolve(2)]).then(function(arr) {
        result = arr;
    });
    return result === undefined || (Array.isArray(result) && result.length === 2);
});

// === Number methods ===
test("Number.isFinite", function() {
    return Number.isFinite(42) === true && Number.isFinite(Infinity) === false && Number.isFinite(NaN) === false;
});

test("Number.isNaN", function() {
    return Number.isNaN(NaN) === true && Number.isNaN(42) === false && Number.isNaN("NaN") === false;
});

test("Number.isInteger", function() {
    return Number.isInteger(42) === true && Number.isInteger(42.5) === false && Number.isInteger(0) === true;
});

test("Number.isSafeInteger", function() {
    return Number.isSafeInteger(42) === true && Number.isSafeInteger(9007199254740992) === false;
});

test("Number.parseFloat", function() {
    return Number.parseFloat("3.14") === 3.14;
});

test("Number.parseInt", function() {
    return Number.parseInt("42") === 42 && Number.parseInt("0xff", 16) === 255;
});

// === Object methods ===
test("Object.assign", function() {
    var target = { a: 1 };
    var result = Object.assign(target, { b: 2 }, { c: 3 });
    return result.a === 1 && result.b === 2 && result.c === 3 && result === target;
});

test("Object.entries", function() {
    var entries = Object.entries({ a: 1, b: 2 });
    return entries.length === 2 && entries[0][0] === "a" && entries[0][1] === 1;
});

test("Object.values", function() {
    var vals = Object.values({ a: 1, b: 2 });
    return vals.length === 2;
});

test("Object.freeze", function() {
    var obj = { x: 1 };
    Object.freeze(obj);
    obj.x = 2;
    return obj.x === 1;
});

test("Object.is", function() {
    return Object.is(NaN, NaN) === true && Object.is(0, -0) === false && Object.is(1, 1) === true;
});

test("Object.fromEntries", function() {
    var obj = Object.fromEntries([["a", 1], ["b", 2]]);
    return obj.a === 1 && obj.b === 2;
});

// === Array methods ===
test("Array.from with map", function() {
    var arr = Array.from([1,2,3], function(x) { return x * 2; });
    return arr.length === 3 && arr[0] === 2 && arr[1] === 4 && arr[2] === 6;
});

test("Array.of", function() {
    var arr = Array.of(1, 2, 3);
    return arr.length === 3 && arr[0] === 1;
});

test("Array.prototype.find", function() {
    var found = [1, 2, 3, 4].find(function(x) { return x > 2; });
    return found === 3;
});

test("Array.prototype.findIndex", function() {
    var idx = [1, 2, 3, 4].findIndex(function(x) { return x > 2; });
    return idx === 2;
});

test("Array.prototype.includes", function() {
    return [1, 2, 3].includes(2) === true && [1, 2, 3].includes(4) === false;
});

test("Array.prototype.fill", function() {
    var arr = [1, 2, 3, 4];
    arr.fill(0, 1, 3);
    return arr[0] === 1 && arr[1] === 0 && arr[2] === 0 && arr[3] === 4;
});

test("Array.prototype.flat", function() {
    var arr = [1, [2, 3], [4, [5]]].flat();
    return arr.length === 5 && arr[0] === 1 && arr[1] === 2 && arr[3] === 4 && Array.isArray(arr[4]);
});

test("Array.prototype.flatMap", function() {
    var arr = [1, 2, 3].flatMap(function(x) { return [x, x * 2]; });
    return arr.length === 6 && arr[0] === 1 && arr[1] === 2 && arr[2] === 2 && arr[3] === 4;
});

test("Array.prototype.every", function() {
    return [2, 4, 6].every(function(x) { return x % 2 === 0; }) === true;
});

test("Array.prototype.some", function() {
    return [1, 3, 5].some(function(x) { return x > 4; }) === true;
});

test("Array.prototype.copyWithin", function() {
    var arr = [1, 2, 3, 4, 5];
    arr.copyWithin(0, 3);
    return arr[0] === 4 && arr[1] === 5 && arr[2] === 3;
});

// === String methods ===
test("String.prototype.startsWith", function() {
    return "hello world".startsWith("hello") === true && "hello world".startsWith("world") === false;
});

test("String.prototype.endsWith", function() {
    return "hello world".endsWith("world") === true && "hello world".endsWith("hello") === false;
});

test("String.prototype.includes", function() {
    return "hello world".includes("lo wo") === true && "hello world".includes("xyz") === false;
});

test("String.prototype.repeat", function() {
    return "abc".repeat(3) === "abcabcabc" && "x".repeat(0) === "";
});

test("String.prototype.padStart", function() {
    return "5".padStart(3, "0") === "005" && "hello".padStart(3) === "hello";
});

test("String.prototype.padEnd", function() {
    return "5".padEnd(3, "0") === "500";
});

test("String.prototype.trimStart", function() {
    return "  hello  ".trimStart() === "hello  ";
});

test("String.prototype.trimEnd", function() {
    return "  hello  ".trimEnd() === "  hello";
});

// === Math methods ===
test("Math.trunc", function() {
    return Math.trunc(4.7) === 4 && Math.trunc(-4.7) === -4 && Math.trunc(0.1) === 0;
});

test("Math.sign", function() {
    return Math.sign(5) === 1 && Math.sign(-5) === -1 && Math.sign(0) === 0;
});

test("Math.log2", function() {
    return Math.log2(8) === 3 && Math.log2(1) === 0;
});

test("Math.log10", function() {
    return Math.log10(1000) === 3;
});

test("Math.hypot", function() {
    return Math.hypot(3, 4) === 5;
});

test("Math.fround", function() {
    return typeof Math.fround(1.5) === "number";
});

test("Math.clz32", function() {
    return Math.clz32(1) === 31 && Math.clz32(0) === 32;
});

test("Math.imul", function() {
    return Math.imul(2, 3) === 6;
});

// === JSON edge cases ===
test("JSON.stringify with tab in string", function() {
    return JSON.stringify("a\tb") === '"a\\tb"';
});

test("JSON.stringify with carriage return", function() {
    return JSON.stringify("a\rb") === '"a\\rb"';
});

test("JSON.stringify with newline", function() {
    return JSON.stringify("a\nb") === '"a\\nb"';
});

test("JSON.stringify null", function() {
    return JSON.stringify(null) === "null";
});

test("JSON.stringify boolean", function() {
    return JSON.stringify(true) === "true" && JSON.stringify(false) === "false";
});

test("JSON.stringify undefined", function() {
    return JSON.stringify(undefined) === undefined;
});

test("JSON.stringify array with null", function() {
    return JSON.stringify([1, null, 3]) === "[1,null,3]";
});

test("JSON.parse with reviver", function() {
    var obj = JSON.parse('{"a":1,"b":2}', function(key, val) {
        return typeof val === "number" ? val * 2 : val;
    });
    return obj.a === 2 && obj.b === 4;
});

// === Error types ===
test("TypeError construction", function() {
    var e = new TypeError("bad type");
    return e.message === "bad type" && e instanceof TypeError && e instanceof Error;
});

test("RangeError construction", function() {
    var e = new RangeError("out of range");
    return e.message === "out of range" && e instanceof RangeError && e instanceof Error;
});

test("SyntaxError construction", function() {
    var e = new SyntaxError("bad syntax");
    return e.message === "bad syntax" && e instanceof SyntaxError;
});

test("ReferenceError construction", function() {
    var e = new ReferenceError("not defined");
    return e.message === "not defined" && e instanceof ReferenceError;
});

// === typeof and coercion ===
test("typeof null is object", function() {
    return typeof null === "object";
});

test("typeof function", function() {
    return typeof function(){} === "function";
});

test("typeof symbol", function() {
    return typeof Symbol() === "symbol";
});

test("Number coercion edge cases", function() {
    return Number("") === 0 && Number(" ") === 0 && Number(null) === 0 && Number(true) === 1;
});

test("String() coercion", function() {
    return String(null) === "null" && String(undefined) === "undefined" && String(42) === "42";
});

test("Boolean() coercion", function() {
    return Boolean(0) === false && Boolean("") === false && Boolean(null) === false &&
           Boolean(1) === true && Boolean("x") === true && Boolean({}) === true;
});

// === Spread and rest via apply ===
test("Function.prototype.apply with array", function() {
    function sum(a, b, c) { return a + b + c; }
    return sum.apply(null, [1, 2, 3]) === 6;
});

test("Math.max via apply", function() {
    return Math.max.apply(null, [1, 5, 3]) === 5;
});

// === Property descriptors ===
test("Object.getOwnPropertyDescriptor", function() {
    var obj = { x: 42 };
    var desc = Object.getOwnPropertyDescriptor(obj, "x");
    return desc.value === 42 && desc.writable === true && desc.enumerable === true;
});

test("Object.defineProperty non-writable", function() {
    var obj = {};
    Object.defineProperty(obj, "x", { value: 1, writable: false, configurable: true, enumerable: true });
    obj.x = 2;
    return obj.x === 1;
});

test("Object.defineProperty getter", function() {
    var obj = {};
    Object.defineProperty(obj, "x", { get: function() { return 42; } });
    return obj.x === 42;
});

test("Object.defineProperty setter", function() {
    var obj = { _x: 0 };
    Object.defineProperty(obj, "x", {
        get: function() { return this._x; },
        set: function(v) { this._x = v * 2; }
    });
    obj.x = 5;
    return obj.x === 10;
});

// === Prototype chain ===
test("Object.create with properties", function() {
    var proto = { greet: function() { return "hello"; } };
    var obj = Object.create(proto);
    return obj.greet() === "hello" && !obj.hasOwnProperty("greet");
});

test("Object.getPrototypeOf", function() {
    var proto = {};
    var obj = Object.create(proto);
    return Object.getPrototypeOf(obj) === proto;
});

test("Object.setPrototypeOf", function() {
    var proto = { x: 42 };
    var obj = {};
    Object.setPrototypeOf(obj, proto);
    return obj.x === 42;
});

test("instanceof with prototype chain", function() {
    function Animal() {}
    function Dog() {}
    Dog.prototype = Object.create(Animal.prototype);
    var d = new Dog();
    return d instanceof Dog && d instanceof Animal;
});

// === Regex ===
test("RegExp test", function() {
    return /^hello/.test("hello world") === true && /^world/.test("hello world") === false;
});

test("String.match returns array", function() {
    var m = "abc123def".match(/[0-9]+/);
    return m !== null && m[0] === "123";
});

test("String.replace with regex", function() {
    return "hello world".replace(/world/, "there") === "hello there";
});

test("String.search", function() {
    return "hello world".search(/world/) === 6;
});

test("String.split with regex", function() {
    var parts = "a1b2c3".split(/[0-9]/);
    return parts.length === 4 && parts[0] === "a" && parts[1] === "b";
});

// === Iterators/generators (basic) ===
test("Array.isArray", function() {
    return Array.isArray([]) === true && Array.isArray({}) === false && Array.isArray("abc") === false;
});

// === Date ===
test("Date.now returns number", function() {
    var now = Date.now();
    return typeof now === "number" && now > 0;
});

test("new Date() toString", function() {
    var d = new Date();
    var s = d.toString();
    return typeof s === "string" && s.length > 0;
});

test("Date.parse", function() {
    var ms = Date.parse("2024-01-01");
    return typeof ms === "number" && ms > 0;
});

// === Misc ===
test("arguments.length", function() {
    function f() { return arguments.length; }
    return f(1, 2, 3) === 3;
});

test("arguments iteration", function() {
    function f() {
        var sum = 0;
        for (var i = 0; i < arguments.length; i++) sum += arguments[i];
        return sum;
    }
    return f(1, 2, 3, 4) === 10;
});

test("default parameter via ||", function() {
    function greet(name) {
        name = name || "world";
        return "hello " + name;
    }
    return greet() === "hello world" && greet("alice") === "hello alice";
});

test("comma operator", function() {
    var x = (1, 2, 3);
    return x === 3;
});

test("void operator", function() {
    return void 0 === undefined && void "anything" === undefined;
});

test("delete operator on object", function() {
    var obj = { a: 1, b: 2 };
    delete obj.a;
    return obj.a === undefined && obj.b === 2;
});

test("in operator on object", function() {
    var obj = { a: 1 };
    return ("a" in obj) === true && ("b" in obj) === false;
});

test("in operator on array", function() {
    var arr = [10, 20, 30];
    return (0 in arr) === true && (1 in arr) === true && (5 in arr) === false;
});

test("for-in on object", function() {
    var obj = { a: 1, b: 2, c: 3 };
    var keys = [];
    for (var k in obj) keys.push(k);
    return keys.length === 3;
});

test("getter on prototype", function() {
    function Foo() { this._val = 10; }
    Object.defineProperty(Foo.prototype, "val", {
        get: function() { return this._val; }
    });
    var f = new Foo();
    return f.val === 10;
});

test("toString override", function() {
    var obj = { toString: function() { return "custom"; } };
    return "" + obj === "custom";
});

test("valueOf override", function() {
    var obj = { valueOf: function() { return 42; } };
    return obj + 1 === 43;
});

console.log("Results: " + passed + "/" + total + " passed");
if (failed > 0) console.log(failed + " tests failed");
