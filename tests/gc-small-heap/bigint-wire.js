log((function () {
    function check(ok, where) { if (!ok) throw new Error(where); }
    function rejects(fn, kind) { try { fn(); } catch (e) { return e instanceof kind; } return false; }
    function wire(v) {
        return BigInt.asIntN(64, BigInt.asUintN(64, v));
    }
    var min = -9223372036854775808n, max = 9223372036854775807n;
    var pattern = 0x100000000000000000123456789abcdefn;
    var keep = [min, max, pattern];
    for (var i = 0; i < 6000; i++) {
        // Force evacuations while retaining the extremal values, some with
        // limb bit patterns that look like aligned references.
        var copy = wire(i & 1 ? min : max);
        check(copy === (i & 1 ? min : max), 'moving round trip');
    }
    check(typeof wire('-9223372036854775808') === 'bigint', 'typeof');
    check(String(keep[0]) === '-9223372036854775808' && String(wire(max)) === '9223372036854775807', 'format');
    check(wire(true) === 1n && wire('  0XFFFFFFFFFFFFFFFF\u00a0') === -1n, 'coercion');
    check(wire('18446744073709551616') === 0n && wire(keep[2]) === 0x0123456789abcdefn, 'low bits');
    var calls = 0;
    check(wire({valueOf: function () { calls++; return '9007199254740993'; }}) === 9007199254740993n && calls === 1, 'ToPrimitive');
    var exotic = {};
    exotic[Symbol.toPrimitive] = function (hint) { return hint === 'number' ? max : null; };
    check(wire(exotic) === max, 'numeric hint');
    exotic[Symbol.toPrimitive] = 7;
    check(rejects(function () { wire(exotic); }, TypeError), 'noncallable conversion');
    check(rejects(function () { wire(4); }, TypeError) && rejects(function () { wire('1e3'); }, SyntaxError), 'rejections');
    check(rejects(function () { return +1n; }, TypeError) && rejects(function () { return BigInt(0.5); }, RangeError), 'numeric separation');
    check((max + 1n) === -min && (pattern >> 64n) === 0x10000000000000000n, 'arithmetic');
    check((max * min) / max === min && (min - 1n) % 2n === -1n && (2n ** 63n) === -min, 'integer operators');
    check((min & 0xffffn) === 0n && ((1n << 63n) | 1n).toString(16) === '8000000000000001', 'limbs');
    check(Number(BigInt('9007199254740995')) === 9007199254740996 && 9007199254740993n > 9007199254740992, 'rounding');
    return 'bigint-wire-ok';
})());
