// One long-running activation per batch. No hot calls are needed to reach
// the optimizer, and a backedge transfer must preserve both accumulators.
function runBatch(points, batch) {
    var x = batch + 1;
    var y = 7;
    var inside = 0;
    for (var i = 0; i < points; i++) {
        x = (x * 109 + 89) & 8191;
        y = (y * 173 + x + 37) & 8191;
        if (x * x + y * y < 67108864) inside++;
    }
    return inside;
}
