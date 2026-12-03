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
