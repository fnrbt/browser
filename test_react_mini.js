// Minimal React-like scheduler test
// React uses MessageChannel for async scheduling
// Test if our setTimeout + microtask handling works for this pattern

var queue = [];
var scheduled = false;

function scheduleWork() {
    if (!scheduled) {
        scheduled = true;
        setTimeout(function() {
            scheduled = false;
            var work = queue.slice();
            queue.length = 0;
            for (var i = 0; i < work.length; i++) {
                work[i]();
            }
        }, 0);
    }
}

function enqueue(fn) {
    queue.push(fn);
    scheduleWork();
}

// Test: enqueue some work that mutates shared state via closures
var result = [];

function doUpdate(value) {
    var captured = value;
    enqueue(function() {
        result.push(captured);
        console.log("processed:", captured, "result:", result.join(","));
    });
}

doUpdate("a");
doUpdate("b");
doUpdate("c");

// In --run mode, setTimeout won't fire (no event loop)
// Let's test synchronous closure patterns instead
console.log("--- synchronous closure test ---");

var state = { value: 0 };
var listeners = [];

function subscribe(fn) {
    listeners.push(fn);
}

function setState(newVal) {
    state.value = newVal;
    for (var i = 0; i < listeners.length; i++) {
        listeners[i](state.value);
    }
}

var log = [];
subscribe(function(v) { log.push("A:" + v); });
subscribe(function(v) { log.push("B:" + v); });

setState(1);
setState(2);
setState(3);

console.log("log:", log.join(", "));
console.log("expected: A:1, B:1, A:2, B:2, A:3, B:3");

// Test closure variable boxing pattern
console.log("--- closure boxing test ---");
function makeCounter() {
    var count = 0;
    return {
        inc: function() { count = count + 1; },
        get: function() { return count; }
    };
}

var c = makeCounter();
c.inc();
c.inc();
c.inc();
console.log("counter:", c.get(), "(expected 3)");

// Test: object property closures (React fiber pattern)
console.log("--- fiber-like pattern ---");
function createFiber(tag) {
    var fiber = {
        tag: tag,
        memoizedState: null,
        updateQueue: null
    };

    fiber.updateQueue = [];

    function enqueueUpdate(update) {
        fiber.updateQueue.push(update);
    }

    function processUpdates() {
        var q = fiber.updateQueue;
        fiber.updateQueue = [];
        for (var i = 0; i < q.length; i++) {
            fiber.memoizedState = q[i](fiber.memoizedState);
        }
    }

    return {
        fiber: fiber,
        enqueue: enqueueUpdate,
        process: processUpdates
    };
}

var f = createFiber("host");
f.enqueue(function(prev) { return (prev || 0) + 1; });
f.enqueue(function(prev) { return prev * 2; });
f.process();
console.log("fiber state:", f.fiber.memoizedState, "(expected 2)");

f.enqueue(function(prev) { return prev + 10; });
f.process();
console.log("fiber state:", f.fiber.memoizedState, "(expected 12)");
