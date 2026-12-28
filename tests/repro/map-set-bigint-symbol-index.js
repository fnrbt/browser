// SUSPEND_PROBE=<this file> App --suspend-conformance-test
// Expect "ok" then elapsed milliseconds for two sizes (no timing assertion).
function check(ok, where) { if (!ok) throw new Error(where); }
var sym = Symbol('x'), obj = {}, registered = Symbol.for('x');
var wide = 9007199254740993n;
var keys = [sym, 1n, obj, 1, '1', Symbol.iterator, '@@1', registered,
            Symbol('x'), 0n, -wide, wide, wide - 1n, 'o1', NaN, -0];
var m = new Map(), s = new Set();
for (var i = 0; i < keys.length; i++) { m.set(keys[i], i); s.add(keys[i]); }
m.set(BigInt('9007199254740993'), 99);
s.add(BigInt('9007199254740993'));
check(m.size === 16 && s.size === 16 && !s.has(Symbol('x')), 'identity');
check(m.get(0) === 15 && m.get(NaN) === 14 && m.get(Symbol.for('x')) === 7, 'mixed');
for (var i = 0; i < keys.length; i++) {
    check(m.get(keys[i]) === (i === 11 ? 99 : i) && s.has(keys[i]), 'lookup ' + i);
}
var it = m.keys(); it.next();
for (var i = 0; i < 8; i++) {
    check(m.delete(keys[i]) && s.delete(keys[i]), 'delete');
    check(!m.has(keys[i]) && !s.has(keys[i]), 'stale');
}
check(it.next().value === keys[8] && m.get(wide) === 99 && s.has(-wide), 'compact');
m.set(sym, 42); s.add(sym); m.set(1n, 43); s.add(1n);
check(m.get(sym) === 42 && m.get(1n) === 43 && s.has(sym) && s.has(1n), 'reinsert');
m.clear(); s.clear();
for (var i = 0; i < 10; i++) { m.set(BigInt(i), i); s.add(BigInt(i)); }
check(!m.has(sym) && !s.has(wide) && m.get(1n) === 1 && s.size === 10, 'clear');
log('ok');
function measure(n) {
    var syms = [], nums = [];
    for (var i = 0; i < n; i++) { syms.push(Symbol('k')); nums.push(BigInt(i)); }
    var map = new Map(), set = new Set(), start = Date.now();
    for (var i = 0; i < n; i++) {
        map.set(syms[i], i); map.set(nums[i], i); set.add(syms[i]); set.add(nums[i]);
    }
    for (var i = 0; i < n; i++) {
        check(map.get(syms[i]) === i && map.get(nums[i]) === i && set.has(syms[i]) && set.has(nums[i]), 'scale');
    }
    return Date.now() - start;
}
measure(16);
log(measure(128)); log(measure(256));
