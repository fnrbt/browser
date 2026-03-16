// Isolated loop-scoped const test
function test() {
    var results = [];
    for (var i = 0; i < 3; i++) {
        const val = i * 10;
        results.push(function() { return val; });
    }
    console.log("r0:", results[0]());
    console.log("r1:", results[1]());
    console.log("r2:", results[2]());
}
test();
