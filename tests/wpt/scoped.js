// Explicit opt-in for debugging when full testharness.js can't run. Only the
// window APIs used by cases.txt: no workers, cleanup, setup, or WPT timeouts.
// Pending callbacks at dump time stay NOTRUN. No browser API is polyfilled.
(function (g) {
    const report = g.__wpt = {tests: [], error: null};
    let queue;
    function show(value) {
        return typeof value === 'string' ? JSON.stringify(value) : String(value);
    }
    function equal(actual, expected, description) {
        if (!Object.is(actual, expected)) {
            throw new Error((description || 'assert_equals') + ': expected ' + show(expected) + ', got ' + show(actual));
        }
    }
    g.assert_equals = equal;
    g.assert_true = function (v, d) { equal(v, true, d); };
    g.assert_false = function (v, d) { equal(v, false, d); };
    g.assert_not_equals = function (a, b, d) {
        if (Object.is(a, b)) throw new Error((d || 'assert_not_equals') + ': both ' + show(a));
    };
    g.assert_array_equals = function (actual, expected, d) {
        const desc = d || 'assert_array_equals';
        equal(typeof actual, 'object', desc);
        equal(actual.length, expected.length, desc + ' length');
        for (let i = 0; i < expected.length; ++i) {
            equal(actual.hasOwnProperty(i), expected.hasOwnProperty(i), desc + ' presence at ' + i);
            equal(actual[i], expected[i], desc + ' at ' + i);
        }
    };
    function exception(error, type, d) {
        if (!error || typeof error !== 'object' || error.constructor !== type || error.name !== type.name) {
            throw new Error((d || 'exception') + ': expected ' + type.name + ', got ' + show(error));
        }
    }
    g.assert_throws_js = function (type, fn, d) {
        try { fn(); } catch (error) { exception(error, type, d); return; }
        throw new Error((d || 'assert_throws_js') + ': expected ' + type.name + ', nothing thrown');
    };
    g.promise_rejects_js = function (t, type, promise, d) {
        return promise.then(function () {
            throw new Error((d || 'promise_rejects_js') + ': expected ' + type.name + ', promise fulfilled');
        }, function (error) { exception(error, type, d); });
    };

    function register(name) {
        const row = {name: name || document.title, status: 'NOTRUN', message: 'Not started before capture'};
        report.tests.push(row);
        function finish(status, message) {
            if (row.status !== 'NOTRUN') return;
            row.status = status;
            row.message = message;
        }
        function pass() { finish('PASS', ''); }
        function fail(error) { finish('FAIL', String(error)); }
        function step(fn, done) {
            return function () {
                if (row.status !== 'NOTRUN') return;
                try {
                    fn.apply(t, arguments);
                    if (done) pass();
                } catch (error) { fail(error); }
            };
        }
        const t = {
            step_func: function (fn) { return step(fn, false); },
            step_func_done: function (fn) { return step(fn, true); },
            run: function (fn, mode) {
                row.message = 'Pending at capture';
                try {
                    const value = fn.call(t, t);
                    if (mode === 'promise') return value.then(pass, fail);
                    if (mode === 'sync') pass();
                } catch (error) { fail(error); }
            }
        };
        return t;
    }
    g.test = function (fn, name) { register(name).run(fn, 'sync'); };
    g.async_test = function (fn, name) { register(name).run(fn, 'async'); };
    g.promise_test = function (fn, name) {
        const t = register(name);
        queue = (queue || Promise.resolve()).then(function () { return t.run(fn, 'promise'); });
    };
})(window);
