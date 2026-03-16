// Common JS patterns used in real-world code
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

// === Module pattern ===
test("revealing module pattern", function() {
    var mod = (function() {
        var _count = 0;
        function increment() { _count++; }
        function getCount() { return _count; }
        return { increment: increment, getCount: getCount };
    })();
    mod.increment();
    mod.increment();
    return mod.getCount() === 2;
});

test("namespace pattern", function() {
    var App = {};
    App.utils = {};
    App.utils.add = function(a, b) { return a + b; };
    App.utils.mul = function(a, b) { return a * b; };
    return App.utils.add(2, 3) === 5 && App.utils.mul(2, 3) === 6;
});

// === Mixin pattern ===
test("object mixin", function() {
    var mixin = {
        serialize: function() {
            return JSON.stringify(this);
        }
    };
    var obj = { name: "test", value: 42 };
    Object.assign(obj, mixin);
    var s = obj.serialize();
    var parsed = JSON.parse(s);
    return parsed.name === "test" && parsed.value === 42;
});

// === Observer pattern ===
test("simple event emitter", function() {
    function EventEmitter() {
        this._handlers = {};
    }
    EventEmitter.prototype.on = function(event, handler) {
        if (!this._handlers[event]) this._handlers[event] = [];
        this._handlers[event].push(handler);
    };
    EventEmitter.prototype.emit = function(event, data) {
        var handlers = this._handlers[event];
        if (handlers) {
            for (var i = 0; i < handlers.length; i++) {
                handlers[i](data);
            }
        }
    };

    var emitter = new EventEmitter();
    var received = [];
    emitter.on("data", function(d) { received.push(d); });
    emitter.on("data", function(d) { received.push(d * 2); });
    emitter.emit("data", 5);
    return received.length === 2 && received[0] === 5 && received[1] === 10;
});

// === Iterator protocol (manual) ===
test("manual iterator", function() {
    function range(start, end) {
        var current = start;
        return {
            next: function() {
                if (current < end) {
                    return { value: current++, done: false };
                }
                return { value: undefined, done: true };
            }
        };
    }
    var iter = range(0, 3);
    var a = iter.next();
    var b = iter.next();
    var c = iter.next();
    var d = iter.next();
    return a.value === 0 && b.value === 1 && c.value === 2 && d.done === true;
});

// === Functional patterns ===
test("compose functions", function() {
    function compose(f, g) {
        return function(x) { return f(g(x)); };
    }
    function double(x) { return x * 2; }
    function addOne(x) { return x + 1; }
    var doubleThenAdd = compose(addOne, double);
    return doubleThenAdd(5) === 11;
});

test("partial application", function() {
    function partial(fn) {
        var outerArgs = [];
        for (var i = 1; i < arguments.length; i++) outerArgs.push(arguments[i]);
        return function() {
            var innerArgs = [];
            for (var j = 0; j < arguments.length; j++) innerArgs.push(arguments[j]);
            return fn.apply(null, outerArgs.concat(innerArgs));
        };
    }
    function add3(a, b, c) { return a + b + c; }
    var add10 = partial(add3, 10);
    return add10(20, 30) === 60;
});

test("memoize", function() {
    var calls = 0;
    function memoize(fn) {
        var cache = {};
        return function(arg) {
            if (cache.hasOwnProperty(arg)) return cache[arg];
            var result = fn(arg);
            cache[arg] = result;
            return result;
        };
    }
    var expensiveDouble = memoize(function(x) { calls++; return x * 2; });
    expensiveDouble(5);
    expensiveDouble(5);
    expensiveDouble(10);
    return calls === 2 && expensiveDouble(5) === 10 && expensiveDouble(10) === 20;
});

// === Array manipulation patterns ===
test("reduce to object", function() {
    var items = [
        { id: "a", value: 1 },
        { id: "b", value: 2 },
        { id: "c", value: 3 }
    ];
    var map = items.reduce(function(acc, item) {
        acc[item.id] = item.value;
        return acc;
    }, {});
    return map.a === 1 && map.b === 2 && map.c === 3;
});

test("group by", function() {
    var items = [
        { type: "fruit", name: "apple" },
        { type: "veg", name: "carrot" },
        { type: "fruit", name: "banana" },
        { type: "veg", name: "pea" }
    ];
    var groups = {};
    items.forEach(function(item) {
        if (!groups[item.type]) groups[item.type] = [];
        groups[item.type].push(item.name);
    });
    return groups.fruit.length === 2 && groups.veg.length === 2 &&
           groups.fruit[0] === "apple" && groups.veg[1] === "pea";
});

test("flatten array manually", function() {
    var nested = [[1, 2], [3, 4], [5, 6]];
    var flat = nested.reduce(function(acc, arr) { return acc.concat(arr); }, []);
    return flat.length === 6 && flat[0] === 1 && flat[5] === 6;
});

test("unique values", function() {
    var arr = [1, 2, 3, 2, 1, 4, 3];
    var unique = arr.filter(function(v, i) { return arr.indexOf(v) === i; });
    return unique.length === 4 && unique[0] === 1 && unique[3] === 4;
});

test("zip arrays", function() {
    var a = [1, 2, 3];
    var b = ["a", "b", "c"];
    var zipped = a.map(function(v, i) { return [v, b[i]]; });
    return zipped.length === 3 && zipped[0][0] === 1 && zipped[0][1] === "a" &&
           zipped[2][0] === 3 && zipped[2][1] === "c";
});

// === String manipulation patterns ===
test("template function", function() {
    function template(str, data) {
        var keys = Object.keys(data);
        for (var i = 0; i < keys.length; i++) {
            var pattern = "{{" + keys[i] + "}}";
            while (str.indexOf(pattern) !== -1) {
                str = str.replace(pattern, String(data[keys[i]]));
            }
        }
        return str;
    }
    var result = template("Hello {{name}}, you are {{age}} years old", { name: "Alice", age: 30 });
    return result === "Hello Alice, you are 30 years old";
});

test("camelCase to kebab-case", function() {
    function toKebab(str) {
        var result = "";
        for (var i = 0; i < str.length; i++) {
            var ch = str.charAt(i);
            if (ch >= "A" && ch <= "Z") {
                if (i > 0) result += "-";
                result += ch.toLowerCase();
            } else {
                result += ch;
            }
        }
        return result;
    }
    return toKebab("backgroundColor") === "background-color" &&
           toKebab("fontSize") === "font-size";
});

test("parse query string", function() {
    function parseQS(qs) {
        var result = {};
        if (qs.charAt(0) === "?") qs = qs.substring(1);
        var pairs = qs.split("&");
        for (var i = 0; i < pairs.length; i++) {
            var parts = pairs[i].split("=");
            if (parts.length === 2) {
                result[parts[0]] = parts[1];
            }
        }
        return result;
    }
    var parsed = parseQS("?name=alice&age=30&city=nyc");
    return parsed.name === "alice" && parsed.age === "30" && parsed.city === "nyc";
});

// === State machine ===
test("simple state machine", function() {
    function createMachine(config) {
        var state = config.initial;
        return {
            getState: function() { return state; },
            send: function(event) {
                var transitions = config.states[state];
                if (transitions && transitions[event]) {
                    state = transitions[event];
                }
            }
        };
    }
    var machine = createMachine({
        initial: "idle",
        states: {
            idle: { START: "running" },
            running: { PAUSE: "paused", STOP: "idle" },
            paused: { RESUME: "running", STOP: "idle" }
        }
    });
    machine.send("START");
    var s1 = machine.getState();
    machine.send("PAUSE");
    var s2 = machine.getState();
    machine.send("RESUME");
    var s3 = machine.getState();
    machine.send("STOP");
    var s4 = machine.getState();
    return s1 === "running" && s2 === "paused" && s3 === "running" && s4 === "idle";
});

// === Linked list ===
test("linked list operations", function() {
    function LinkedList() {
        this.head = null;
        this.size = 0;
    }
    LinkedList.prototype.push = function(val) {
        this.head = { value: val, next: this.head };
        this.size++;
    };
    LinkedList.prototype.toArray = function() {
        var arr = [];
        var node = this.head;
        while (node) {
            arr.push(node.value);
            node = node.next;
        }
        return arr;
    };
    var list = new LinkedList();
    list.push(3);
    list.push(2);
    list.push(1);
    var arr = list.toArray();
    return list.size === 3 && arr[0] === 1 && arr[1] === 2 && arr[2] === 3;
});

// === Binary search ===
test("binary search", function() {
    function bsearch(arr, target) {
        var lo = 0, hi = arr.length - 1;
        while (lo <= hi) {
            var mid = (lo + hi) >>> 1;
            if (arr[mid] === target) return mid;
            if (arr[mid] < target) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }
    var arr = [1, 3, 5, 7, 9, 11, 13, 15];
    return bsearch(arr, 7) === 3 && bsearch(arr, 1) === 0 && bsearch(arr, 15) === 7 && bsearch(arr, 6) === -1;
});

// === Deep clone ===
test("deep clone object", function() {
    function deepClone(obj) {
        if (obj === null || typeof obj !== "object") return obj;
        if (Array.isArray(obj)) {
            var arrCopy = [];
            for (var i = 0; i < obj.length; i++) arrCopy.push(deepClone(obj[i]));
            return arrCopy;
        }
        var copy = {};
        var keys = Object.keys(obj);
        for (var k = 0; k < keys.length; k++) {
            copy[keys[k]] = deepClone(obj[keys[k]]);
        }
        return copy;
    }
    var original = { a: 1, b: [2, 3], c: { d: 4 } };
    var clone = deepClone(original);
    clone.b.push(99);
    clone.c.d = 999;
    return original.b.length === 2 && original.c.d === 4 &&
           clone.b.length === 3 && clone.c.d === 999;
});

// === Promise-like (thenable) ===
test("thenable chain", function() {
    function Thenable(value) { this._value = value; }
    Thenable.prototype.then = function(fn) {
        return new Thenable(fn(this._value));
    };
    Thenable.prototype.value = function() { return this._value; };

    var result = new Thenable(5)
        .then(function(x) { return x * 2; })
        .then(function(x) { return x + 1; })
        .value();
    return result === 11;
});

// === Delegation / mixins ===
test("method delegation", function() {
    var Logger = {
        log: function(msg) {
            if (!this._logs) this._logs = [];
            this._logs.push(msg);
        },
        getLogs: function() { return this._logs || []; }
    };

    function App() {
        this._logs = [];
    }
    Object.assign(App.prototype, Logger);
    App.prototype.doWork = function() {
        this.log("working");
    };

    var app = new App();
    app.doWork();
    app.doWork();
    return app.getLogs().length === 2 && app.getLogs()[0] === "working";
});

// === Error handling patterns ===
test("try-catch with custom error", function() {
    function ValidationError(field, message) {
        this.field = field;
        this.message = message;
        this.name = "ValidationError";
    }
    ValidationError.prototype = Object.create(Error.prototype);

    function validate(obj) {
        if (!obj.name) throw new ValidationError("name", "Name is required");
        return true;
    }

    try {
        validate({});
        return false;
    } catch(e) {
        return e instanceof ValidationError && e.field === "name" && e.message === "Name is required";
    }
});

// === Recursive data structure ===
test("tree traversal", function() {
    var tree = {
        value: 1,
        children: [
            { value: 2, children: [{ value: 4, children: [] }, { value: 5, children: [] }] },
            { value: 3, children: [{ value: 6, children: [] }] }
        ]
    };

    function sumTree(node) {
        var sum = node.value;
        for (var i = 0; i < node.children.length; i++) {
            sum += sumTree(node.children[i]);
        }
        return sum;
    }

    return sumTree(tree) === 21;
});

// === Dynamic property access patterns ===
test("computed method call", function() {
    var obj = {
        add: function(a, b) { return a + b; },
        mul: function(a, b) { return a * b; }
    };
    var method = "add";
    return obj[method](3, 4) === 7;
});

test("property reflection", function() {
    var obj = { a: 1, b: "hello", c: true, d: null };
    var types = {};
    var keys = Object.keys(obj);
    for (var i = 0; i < keys.length; i++) {
        types[keys[i]] = typeof obj[keys[i]];
    }
    return types.a === "number" && types.b === "string" && types.c === "boolean" && types.d === "object";
});

// === Chaining pattern ===
test("fluent builder", function() {
    function QueryBuilder() {
        this._select = "*";
        this._where = [];
        this._table = "";
    }
    QueryBuilder.prototype.select = function(cols) { this._select = cols; return this; };
    QueryBuilder.prototype.from = function(table) { this._table = table; return this; };
    QueryBuilder.prototype.where = function(cond) { this._where.push(cond); return this; };
    QueryBuilder.prototype.build = function() {
        var sql = "SELECT " + this._select + " FROM " + this._table;
        if (this._where.length > 0) {
            sql += " WHERE " + this._where.join(" AND ");
        }
        return sql;
    };

    var query = new QueryBuilder()
        .select("name, age")
        .from("users")
        .where("age > 18")
        .where("active = 1")
        .build();

    return query === "SELECT name, age FROM users WHERE age > 18 AND active = 1";
});

// === Proxy (if available) ===
test("Proxy get trap", function() {
    var target = { a: 1, b: 2 };
    var handler = {
        get: function(obj, prop) {
            return prop in obj ? obj[prop] : -1;
        }
    };
    var p = new Proxy(target, handler);
    return p.a === 1 && p.b === 2 && p.c === -1;
});

test("Proxy set trap", function() {
    var target = {};
    var log = [];
    var handler = {
        set: function(obj, prop, value) {
            log.push(prop + "=" + value);
            obj[prop] = value;
            return true;
        }
    };
    var p = new Proxy(target, handler);
    p.x = 10;
    p.y = 20;
    return target.x === 10 && target.y === 20 && log.length === 2;
});

// === Symbol usage ===
test("Symbol as property key", function() {
    var key = Symbol("myKey");
    var obj = {};
    obj[key] = 42;
    return obj[key] === 42;
});

test("Symbol.for shared", function() {
    var s1 = Symbol.for("shared");
    var s2 = Symbol.for("shared");
    return s1 === s2;
});

// === Number formatting ===
test("toFixed", function() {
    return (3.14159).toFixed(2) === "3.14" && (0).toFixed(3) === "0.000";
});

test("toString with radix", function() {
    return (255).toString(16) === "ff" && (10).toString(2) === "1010";
});

// === Regex patterns ===
test("regex groups", function() {
    var m = "2024-01-15".match(/(\d{4})-(\d{2})-(\d{2})/);
    return m !== null && m[1] === "2024" && m[2] === "01" && m[3] === "15";
});

test("regex global replace", function() {
    var result = "aaa bbb ccc".replace(/\b\w/g, function(ch) { return ch.toUpperCase(); });
    return result === "Aaa Bbb Ccc";
});

test("regex split", function() {
    var parts = "one, two , three,four".split(/\s*,\s*/);
    return parts.length === 4 && parts[0] === "one" && parts[1] === "two" && parts[3] === "four";
});

console.log("Results: " + passed + "/" + total + " passed");
if (failed > 0) console.log(failed + " tests failed");
