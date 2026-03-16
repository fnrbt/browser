// Test async/await
async function asyncAdd(a, b) {
    return a + b;
}

// Test 1: async function returns a promise with resolved value
asyncAdd(3, 4).then(function(v) {
    console.log("asyncAdd result: " + v);  // 7
});

// Test 2: await on resolved promise
async function testAwait() {
    var v = await Promise.resolve(42);
    return v;
}
testAwait().then(function(v) {
    console.log("testAwait result: " + v);  // 42
});

// Test 3: await on plain value
async function testAwaitPlain() {
    var v = await 99;
    return v;
}
testAwaitPlain().then(function(v) {
    console.log("testAwaitPlain result: " + v);  // 99
});

// Test 4: chained awaits
async function testChain() {
    var a = await Promise.resolve(10);
    var b = await Promise.resolve(20);
    return a + b;
}
testChain().then(function(v) {
    console.log("testChain result: " + v);  // 30
});

// Test 5: await in expression
async function testExpr() {
    var result = (await Promise.resolve(5)) + (await Promise.resolve(3));
    return result;
}
testExpr().then(function(v) {
    console.log("testExpr result: " + v);  // 8
});

// Test 6: async function without await
async function noAwait() {
    return 55;
}
noAwait().then(function(v) {
    console.log("noAwait result: " + v);  // 55
});

console.log("done");
