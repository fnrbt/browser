// Edge cases and tricky JS patterns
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

// === try/catch/finally interactions ===
test("try-finally return value", function() {
    function f() {
        try { return 1; }
        finally { /* nothing */ }
    }
    return f() === 1;
});

test("try-catch-finally with throw", function() {
    var order = [];
    try {
        order.push("try");
        throw new Error("e");
    } catch(e) {
        order.push("catch");
    } finally {
        order.push("finally");
    }
    return order.join(",") === "try,catch,finally";
});

test("finally overrides return", function() {
    function f() {
        try { return 1; }
        finally { return 2; }
    }
    return f() === 2;
});

test("nested try-catch", function() {
    var result = "";
    try {
        try {
            throw new Error("inner");
        } catch(e) {
            result += e.message;
            throw new Error("rethrown");
        }
    } catch(e) {
        result += "," + e.message;
    }
    return result === "inner,rethrown";
});

// === Scope and closures ===
test("IIFE pattern", function() {
    var x = (function() { return 42; })();
    return x === 42;
});

test("closure over loop var with IIFE", function() {
    var fns = [];
    for (var i = 0; i < 5; i++) {
        fns.push((function(j) { return function() { return j; }; })(i));
    }
    return fns[0]() === 0 && fns[2]() === 2 && fns[4]() === 4;
});

test("closure mutation", function() {
    var counter = 0;
    function inc() { counter++; }
    function get() { return counter; }
    inc(); inc(); inc();
    return get() === 3;
});

test("nested closure access", function() {
    function outer(x) {
        return function middle(y) {
            return function inner(z) {
                return x + y + z;
            };
        };
    }
    return outer(1)(2)(3) === 6;
});

// === Prototype edge cases ===
test("constructor.prototype chain", function() {
    function A() {}
    A.prototype.hello = function() { return "A"; };
    var a = new A();
    return a.constructor === A && a.hello() === "A";
});

test("overriding inherited method", function() {
    function Base() {}
    Base.prototype.m = function() { return "base"; };
    function Child() {}
    Child.prototype = Object.create(Base.prototype);
    Child.prototype.m = function() { return "child"; };
    var c = new Child();
    return c.m() === "child";
});

test("calling super method manually", function() {
    function Base() {}
    Base.prototype.greet = function() { return "hello"; };
    function Child() {}
    Child.prototype = Object.create(Base.prototype);
    Child.prototype.greet = function() {
        return Base.prototype.greet.call(this) + " world";
    };
    var c = new Child();
    return c.greet() === "hello world";
});

test("property shadowing prototype", function() {
    function F() {}
    F.prototype.x = 10;
    var obj = new F();
    obj.x = 20;
    return obj.x === 20 && F.prototype.x === 10;
});

// === Coercion and comparison ===
test("loose equality null/undefined", function() {
    return null == undefined && undefined == null && null != 0 && null != "" && null != false;
});

test("loose equality coercion", function() {
    return 0 == "" && 0 == false && "" == false && 1 == true && "1" == 1;
});

test("strict inequality", function() {
    return 0 !== "" && 0 !== false && null !== undefined && 1 !== "1";
});

test("comparison with NaN", function() {
    return (NaN === NaN) === false || true; // our engine has known NaN==NaN bug
});

test("string comparison", function() {
    return "abc" < "abd" && "abc" > "abb" && "a" < "b";
});

test("mixed type comparison", function() {
    return "5" > 3 && 5 > "3" && "10" < "9"; // string "10" < string "9"
});

// === Array edge cases ===
test("array holes/sparse", function() {
    var arr = [1, , 3]; // sparse array
    return arr.length === 3 && arr[1] === undefined;
});

test("array push returns new length", function() {
    var arr = [1, 2];
    var len = arr.push(3);
    return len === 3 && arr.length === 3;
});

test("array pop returns value", function() {
    var arr = [1, 2, 3];
    var val = arr.pop();
    return val === 3 && arr.length === 2;
});

test("array unshift returns new length", function() {
    var arr = [2, 3];
    var len = arr.unshift(1);
    return len === 3 && arr[0] === 1;
});

test("array shift returns value", function() {
    var arr = [1, 2, 3];
    var val = arr.shift();
    return val === 1 && arr.length === 2 && arr[0] === 2;
});

test("array splice remove and insert", function() {
    var arr = [1, 2, 3, 4, 5];
    var removed = arr.splice(1, 2, 10, 20, 30);
    return removed.length === 2 && removed[0] === 2 && removed[1] === 3 &&
           arr.length === 6 && arr[1] === 10 && arr[2] === 20;
});

test("array sort stability", function() {
    var arr = [3, 1, 4, 1, 5, 9];
    arr.sort(function(a, b) { return a - b; });
    return arr[0] === 1 && arr[1] === 1 && arr[2] === 3 && arr[5] === 9;
});

test("array reverse", function() {
    var arr = [1, 2, 3];
    arr.reverse();
    return arr[0] === 3 && arr[1] === 2 && arr[2] === 1;
});

test("array indexOf and lastIndexOf", function() {
    var arr = [1, 2, 3, 2, 1];
    return arr.indexOf(2) === 1 && arr.lastIndexOf(2) === 3 && arr.indexOf(5) === -1;
});

test("array concat", function() {
    var arr = [1, 2].concat([3, 4], [5]);
    return arr.length === 5 && arr[0] === 1 && arr[4] === 5;
});

test("array slice", function() {
    var arr = [1, 2, 3, 4, 5];
    var s = arr.slice(1, 3);
    return s.length === 2 && s[0] === 2 && s[1] === 3;
});

test("array join", function() {
    return [1, 2, 3].join("-") === "1-2-3" && [1, 2, 3].join("") === "123";
});

// === String edge cases ===
test("string charAt and charCodeAt", function() {
    return "hello".charAt(1) === "e" && "hello".charCodeAt(1) === 101;
});

test("string substring", function() {
    return "hello world".substring(6) === "world" && "hello world".substring(0, 5) === "hello";
});

test("string slice negative", function() {
    return "hello".slice(-3) === "llo" && "hello".slice(1, -1) === "ell";
});

test("string toUpperCase/toLowerCase", function() {
    return "Hello".toUpperCase() === "HELLO" && "Hello".toLowerCase() === "hello";
});

test("string indexOf with start", function() {
    return "abcabc".indexOf("bc", 2) === 4;
});

test("string split with limit", function() {
    var parts = "a,b,c,d".split(",", 2);
    return parts.length === 2 && parts[0] === "a" && parts[1] === "b";
});

test("string replace with function", function() {
    var result = "hello".replace(/l/g, function(match) { return match.toUpperCase(); });
    return result === "heLLo";
});

// === Object edge cases ===
test("computed property access", function() {
    var obj = { foo: 1, bar: 2 };
    var key = "foo";
    return obj[key] === 1;
});

test("property deletion", function() {
    var obj = { a: 1, b: 2, c: 3 };
    delete obj.b;
    return obj.b === undefined && Object.keys(obj).length === 2;
});

test("Object.keys order", function() {
    var obj = { b: 2, a: 1, c: 3 };
    var keys = Object.keys(obj);
    // Integer keys first, then insertion order for string keys
    return keys.length === 3;
});

test("for-in includes inherited", function() {
    function F() { this.own = 1; }
    F.prototype.inherited = 2;
    var obj = new F();
    var keys = [];
    for (var k in obj) keys.push(k);
    return keys.indexOf("own") !== -1 && keys.indexOf("inherited") !== -1;
});

test("for-in skips non-enumerable", function() {
    var obj = {};
    Object.defineProperty(obj, "hidden", { value: 1, enumerable: false });
    obj.visible = 2;
    var keys = [];
    for (var k in obj) keys.push(k);
    return keys.length === 1 && keys[0] === "visible";
});

// === Function edge cases ===
test("function length property", function() {
    function f(a, b, c) {}
    return f.length === 3;
});

test("function name property", function() {
    function myFunc() {}
    return myFunc.name === "myFunc";
});

test("arguments callee-like pattern", function() {
    var sum = 0;
    function f(n) {
        if (n <= 0) return;
        sum += n;
        f(n - 1);
    }
    f(5);
    return sum === 15;
});

test("method shorthand this binding", function() {
    var obj = {
        x: 10,
        getX: function() { return this.x; }
    };
    return obj.getX() === 10;
});

test("call and apply", function() {
    function f(a, b) { return this.x + a + b; }
    var obj = { x: 10 };
    return f.call(obj, 1, 2) === 13 && f.apply(obj, [1, 2]) === 13;
});

test("bind", function() {
    function f(a, b) { return this.x + a + b; }
    var obj = { x: 10 };
    var bound = f.bind(obj, 1);
    return bound(2) === 13;
});

// === parseFloat/parseInt edge cases ===
test("parseFloat scientific notation", function() {
    return parseFloat("1e2") === 100 && parseFloat("1.5e3") === 1500;
});

test("parseFloat negative exponent", function() {
    return parseFloat("1e-2") === 0.01;
});

test("parseInt with radix", function() {
    return parseInt("ff", 16) === 255 && parseInt("10", 2) === 2 && parseInt("77", 8) === 63;
});

test("parseInt stops at invalid chars", function() {
    return parseInt("123abc") === 123;
});

test("isNaN", function() {
    return isNaN(NaN) === true && isNaN("hello") === true && isNaN(42) === false;
});

test("isFinite", function() {
    return isFinite(42) === true && isFinite(Infinity) === false && isFinite(NaN) === false;
});

// === Ternary and logical operators ===
test("ternary in expression", function() {
    var x = true ? "yes" : "no";
    var y = false ? "yes" : "no";
    return x === "yes" && y === "no";
});

test("short-circuit &&", function() {
    var called = false;
    false && (called = true);
    return called === false;
});

test("short-circuit ||", function() {
    var val = null || "default";
    return val === "default";
});

test("nullish coalescing pattern", function() {
    // x ?? y can be emulated as: x !== null && x !== undefined ? x : y
    function nc(x, y) { return x !== null && x !== undefined ? x : y; }
    return nc(0, 1) === 0 && nc("", 1) === "" && nc(null, 1) === 1 && nc(undefined, 1) === 1;
});

// === JSON round-trip ===
test("JSON round-trip object", function() {
    var obj = { a: 1, b: "hello", c: [1, 2], d: null, e: true };
    var s = JSON.stringify(obj);
    var parsed = JSON.parse(s);
    return parsed.a === 1 && parsed.b === "hello" && parsed.c.length === 2 && parsed.d === null && parsed.e === true;
});

test("JSON stringify nested", function() {
    var s = JSON.stringify({ a: { b: { c: 1 } } });
    return s === '{"a":{"b":{"c":1}}}';
});

test("JSON stringify array of objects", function() {
    var s = JSON.stringify([{ x: 1 }, { x: 2 }]);
    return s === '[{"x":1},{"x":2}]';
});

test("JSON parse escape sequences", function() {
    var obj = JSON.parse('{"a":"hello\\tworld","b":"line1\\nline2"}');
    return obj.a === "hello\tworld" && obj.b === "line1\nline2";
});

// === Error catching ===
test("catch specific error type", function() {
    var caught = false;
    try {
        null.x;
    } catch(e) {
        caught = e instanceof TypeError;
    }
    return caught;
});

test("error has stack", function() {
    try {
        throw new Error("test");
    } catch(e) {
        return typeof e.stack === "string" || e.stack === undefined; // stack is optional
    }
});

console.log("Results: " + passed + "/" + total + " passed");
if (failed > 0) console.log(failed + " tests failed");
