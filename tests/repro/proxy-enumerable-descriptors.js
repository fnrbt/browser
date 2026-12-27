// SUSPEND_PROBE=tests/repro/proxy-enumerable-descriptors.js App --suspend-conformance-test
// The dynamic properties of Web Storage and other legacy platform objects have
// descriptors provided by the proxy, not by the ordinary object behind it.
(function () {
    const base = { hidden: 'inherited', missing: 'inherited' };
    const target = Object.create(base);
    target.real = 'real';
    const handler = {
        ownKeys() { return ['missing', 'virtual', 'hidden', 'real']; },
        has() { throw new Error('for-in called a has trap'); },
        getOwnPropertyDescriptor(object, key) {
            if (object !== target || this !== handler) throw new Error('descriptor trap receiver');
            if (key === 'missing') return undefined;
            return { configurable: true, enumerable: key !== 'hidden', value: key };
        }
    };
    const view = new Proxy(target, handler);
    const seen = [];
    for (const key in view) seen.push(key);
    if (Object.keys(view).join() !== 'virtual,real' || seen.join() !== 'virtual,real,missing')
        throw new Error('wrong proxy enumeration: ' + Object.keys(view) + ' / ' + seen);
    const filtered = new Proxy({a: 1, b: 2}, {
        getOwnPropertyDescriptor(object, key) { return {configurable: true, enumerable: key === 'b'}; }
    });
    if (Object.keys(filtered).join() !== 'b') throw new Error('default ownKeys ignored descriptors');
    log('PASS');
})();
