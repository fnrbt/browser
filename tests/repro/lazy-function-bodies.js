// SUSPEND_PROBE case; compare the same script on Node and the VM with JS_LAZY_PREPARSE=0/1.
function makeReaders(scale) {
    let bias = 100;
    {
        let bias = 2;
        function read(obj) { return (obj.value + bias) * scale; }
        function set(value) { bias = value; }
        return [read, set];
    }
}
let first = makeReaders(3), second = makeReaders(5), visits = 0;
let obj = {get value() { visits += 1; return visits; }};
log(first[0](obj)); first[1](10); log(second[0](obj)); log(first[0](obj)); log(visits);
function short(left, right) { return left && right.value; }
log(short(0, null));
try { short(1, null); log('missing exception'); } catch (e) { log(e.name); }
function expressionName() { return function self() { return self; }; }
let f = expressionName(); log(f() === f);
function usesArgs(x) { return arguments[0]; }
log(usesArgs(17));
function withDefault(x=12) { return x + 1; }
log(withDefault());
function literalDot(x) { return x.arguments; }
log(literalDot({arguments: 9}));
function subtract(x) { return x - 2 - 3; }
log(subtract(10));

// A parent can return before either of its nested functions is compiled. Both
// grandchildren must resolve the live slot in the right invocation and block.
function outer(seed) {
    let shared = seed, offset = 100;
    {
        let offset = seed + 1;
        function bridge(scale) {
            return delta => {
                shared += scale * delta;
                return shared + offset;
            };
        }
        return bridge;
    }
}
let bridge = outer(2), byTwo = bridge(2), byFive = bridge(5), other = outer(10)(4);
log(byTwo(1)); log(byFive(2)); log(other(3)); log(byTwo(3));
function branch({a = 2}, ...tail) {
    let n = 0;
    for (let i = 0; i < tail.length; ++i) {
        if (tail[i]) n += a;
    }
    try { if (n) throw n; }
    catch (value) { return () => value + a; }
    return () => -1;
}
log(branch({}, true, false, true)());
function strictReceiver() {
    "use strict";
    return () => this;
}
log(strictReceiver()() === undefined);
function originalText() {
    return function inner /* 🐈 */ (x) { let y = x + 2; return y * y; };
}
let inner = originalText();
log(inner.toString() === "function inner /* 🐈 */ (x) { let y = x + 2; return y * y; }");
log(inner(3));

function nestedTemplate() {
    return `result=${(x => x + 1)(5) / 2}`;
}
log(nestedTemplate());
let curried = a => b => c => a + b * c;
log(curried(3)(4)(5));
