// Loaded in the normal /resources/testharnessreport.js slot. No output DOM:
// adding a div to the document would itself affect several parser/DOM tests.
(function () {
    if (window.__wpt) {
        // The scoped driver records its own results, but not top-level exceptions.
        window.addEventListener('error', function (event) {
            window.__wpt.error = event.message || 'Unhandled page error';
        });
        return;
    }
    const report = window.__wpt = {tests: [], error: 'testharness.js did not initialize'};
    setup({output: false, message_events: []});
    const statuses = ['PASS', 'FAIL', 'TIMEOUT', 'NOTRUN', 'PRECONDITION_FAILED'];
    function result(t) {
        report.tests[t.index] = {name: t.name, status: statuses[t.status], message: t.message};
    }
    add_test_state_callback(function (t) {
        report.tests[t.index] = {name: t.name, status: 'NOTRUN', message: 'No result before capture'};
    });
    add_result_callback(result);
    add_completion_callback(function (tests, status) {
        tests.forEach(result);
        report.error = status.status === 0 ? null :
            'testharness status ' + status.status + ': ' + (status.message || 'no details');
    });
    report.error = 'No completion callback before capture';
})();
