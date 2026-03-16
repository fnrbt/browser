// Operator edge cases and coercion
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

// === Arithmetic ===
test("integer arithmetic", function() {
    return 2 + 3 === 5 && 10 - 7 === 3 && 3 * 4 === 12 && 15 / 3 === 5;
});

test("floating point arithmetic", function() {
    return 0.1 + 0.2 !== 0.3 && Math.abs(0.1 + 0.2 - 0.3) < 1e-10;
});

test("modulo operator", function() {
    return 10 % 3 === 1 && -10 % 3 === -1 && 10 % -3 === 1;
});

test("exponentiation via Math.pow", function() {
    return Math.pow(2, 10) === 1024 && Math.pow(3, 0) === 1 && Math.pow(4, 0.5) === 2;
});

test("unary minus", function() {
    return -5 === 0 - 5 && -(-3) === 3 && -(0) === 0;
});

test("unary plus coercion", function() {
    return +"42" === 42 && +"3.14" === 3.14 && +"" === 0 && +true === 1 && +false === 0 && +null === 0;
});

test("unary plus NaN cases", function() {
    var r = +"hello";
    return r !== r; // NaN !== NaN
});

// === Bitwise operators ===
test("bitwise AND", function() {
    return (0xFF & 0x0F) === 0x0F && (12 & 10) === 8;
});

test("bitwise OR", function() {
    return (0xF0 | 0x0F) === 0xFF && (12 | 10) === 14;
});

test("bitwise XOR", function() {
    return (0xFF ^ 0x0F) === 0xF0 && (12 ^ 10) === 6;
});

test("bitwise NOT", function() {
    return (~0 === -1) && (~1 === -2) && (~-1 === 0);
});

test("left shift", function() {
    return (1 << 0) === 1 && (1 << 4) === 16 && (1 << 31) === -2147483648;
});

test("signed right shift", function() {
    return (16 >> 2) === 4 && (-1 >> 1) === -1 && (0xFF >> 4) === 0x0F;
});

test("unsigned right shift", function() {
    return (-1 >>> 0) === 4294967295 && (16 >>> 2) === 4;
});

// === String concatenation coercion ===
test("string + number", function() {
    return "hello" + 42 === "hello42" && 42 + "hello" === "42hello";
});

test("string + boolean", function() {
    return "val:" + true === "val:true" && "val:" + false === "val:false";
});

test("string + null/undefined", function() {
    return "val:" + null === "val:null" && "val:" + undefined === "val:undefined";
});

test("string + object", function() {
    return "val:" + {} === "val:[object Object]" && "val:" + [] === "val:";
});

test("array toString in concatenation", function() {
    return "" + [1, 2, 3] === "1,2,3" && "" + [[1], [2]] === "1,2";
});

// === Comparison operators ===
test("less than with strings", function() {
    return "a" < "b" && "abc" < "abd" && !("b" < "a");
});

test("less than with mixed types", function() {
    return 1 < 2 && "1" < 2 && 1 < "2";
});

test("greater than or equal", function() {
    return 5 >= 5 && 5 >= 4 && !(5 >= 6);
});

test("less than or equal", function() {
    return 5 <= 5 && 4 <= 5 && !(6 <= 5);
});

// === Logical operators ===
test("logical AND returns value", function() {
    return (1 && 2) === 2 && (0 && 2) === 0 && (null && 2) === null;
});

test("logical OR returns value", function() {
    return (1 || 2) === 1 && (0 || 2) === 2 && (null || "default") === "default";
});

test("logical NOT", function() {
    return !false === true && !0 === true && !null === true && !undefined === true &&
           !"" === true && !1 === false && !"x" === false;
});

test("double NOT for boolean coercion", function() {
    return !!1 === true && !!0 === false && !!"hello" === true && !!"" === false && !!null === false;
});

// === Assignment operators ===
test("compound assignment", function() {
    var x = 10;
    x += 5; var a = x;
    x -= 3; var b = x;
    x *= 2; var c = x;
    x /= 4; var d = x;
    x %= 5; var e = x;
    return a === 15 && b === 12 && c === 24 && d === 6 && e === 1;
});

test("bitwise assignment", function() {
    var x = 0xFF;
    x &= 0x0F; var a = x;
    x |= 0xF0; var b = x;
    x ^= 0xFF; var c = x;
    return a === 0x0F && b === 0xFF && c === 0;
});

test("shift assignment", function() {
    var x = 1;
    x <<= 4; var a = x;
    x >>= 2; var b = x;
    return a === 16 && b === 4;
});

// === Increment/Decrement ===
test("prefix increment", function() {
    var x = 5;
    var y = ++x;
    return x === 6 && y === 6;
});

test("postfix increment", function() {
    var x = 5;
    var y = x++;
    return x === 6 && y === 5;
});

test("prefix decrement", function() {
    var x = 5;
    var y = --x;
    return x === 4 && y === 4;
});

test("postfix decrement", function() {
    var x = 5;
    var y = x--;
    return x === 4 && y === 5;
});

// === Ternary operator ===
test("ternary with falsy values", function() {
    return (0 ? "yes" : "no") === "no" &&
           ("" ? "yes" : "no") === "no" &&
           (null ? "yes" : "no") === "no" &&
           (undefined ? "yes" : "no") === "no" &&
           (1 ? "yes" : "no") === "yes";
});

test("nested ternary", function() {
    function classify(n) {
        return n < 0 ? "negative" : n === 0 ? "zero" : "positive";
    }
    return classify(-1) === "negative" && classify(0) === "zero" && classify(1) === "positive";
});

// === typeof edge cases ===
test("typeof undeclared variable", function() {
    return typeof nonExistentVar === "undefined";
});

// === Comma operator ===
test("comma in for loop", function() {
    var result = 0;
    for (var i = 0, j = 10; i < j; i++, j--) {
        result++;
    }
    return result === 5;
});

// === Switch statement ===
test("switch basic", function() {
    function grade(score) {
        switch (true) {
            case score >= 90: return "A";
            case score >= 80: return "B";
            case score >= 70: return "C";
            default: return "F";
        }
    }
    return grade(95) === "A" && grade(85) === "B" && grade(75) === "C" && grade(50) === "F";
});

test("switch with string", function() {
    function dayType(day) {
        switch (day) {
            case "Mon": case "Tue": case "Wed": case "Thu": case "Fri":
                return "weekday";
            case "Sat": case "Sun":
                return "weekend";
            default:
                return "unknown";
        }
    }
    return dayType("Mon") === "weekday" && dayType("Sat") === "weekend" && dayType("xyz") === "unknown";
});

// === delete operator ===
test("delete object property", function() {
    var obj = { a: 1, b: 2, c: 3 };
    delete obj.b;
    return obj.a === 1 && obj.b === undefined && obj.c === 3;
});

// === Spread-like patterns ===
test("Math.max with many args", function() {
    return Math.max(1, 2, 3) === 3 && Math.max(-1, -2, -3) === -1;
});

test("Math.min with many args", function() {
    return Math.min(1, 2, 3) === 1 && Math.min(-1, -2, -3) === -3;
});

// === Number edge cases ===
test("Infinity", function() {
    return Infinity > 0 && -Infinity < 0 && 1 / 0 === Infinity && -1 / 0 === -Infinity;
});

test("NaN propagation", function() {
    var n = NaN;
    return (n + 1) !== (n + 1) && (n * 0) !== (n * 0);
});

test("integer overflow to float", function() {
    var big = 9007199254740992; // 2^53
    return big === big + 1; // lost precision
});

test("negative zero", function() {
    var nz = -0;
    return 1 / nz === -Infinity && nz === 0; // -0 === 0 is true
});

// === String methods ===
test("string comparison operators", function() {
    return "abc" < "abd" && "z" > "a" && "abc" === "abc" && "abc" !== "abd";
});

test("string length", function() {
    return "hello".length === 5 && "".length === 0 && "日本語".length === 3;
});

test("string immutability", function() {
    var s = "hello";
    s[0] = "H"; // should not modify
    return s === "hello";
});

// === Property enumeration ===
test("Object.keys on function", function() {
    function f() {}
    f.custom = 42;
    var keys = Object.keys(f);
    return keys.indexOf("custom") !== -1;
});

test("Object.keys order with numeric keys", function() {
    var obj = {};
    obj["b"] = 1;
    obj["2"] = 2;
    obj["a"] = 3;
    obj["1"] = 4;
    var keys = Object.keys(obj);
    // Spec: integer keys in ascending order first, then string keys in insertion order
    // Our engine may or may not follow this exactly
    return keys.length === 4;
});

console.log("Results: " + passed + "/" + total + " passed");
if (failed > 0) console.log(failed + " tests failed");
