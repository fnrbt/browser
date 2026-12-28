// Reconcile keyed rows during an animated theme change. Keep the objects and
// call targets stable across frames; only dirty rows need a style update.
function blendRGB(from, to, t) {
    var u = 256 - t;
    var r = ((from >> 16) * u + (to >> 16) * t) >> 8;
    var g = (((from >> 8) & 255) * u + ((to >> 8) & 255) * t) >> 8;
    var b = ((from & 255) * u + (to & 255) * t) >> 8;
    return (r << 16) | (g << 8) | b;
}

function updateRow(row, frame) {
    var phase = (frame + row.key) & 255;
    var color = blendRGB(row.start, row.end, phase);
    if (row.color !== color) {
        row.color = color;
        row.revision++;
    }
    return row.color ^ row.revision;
}

var rows = [];
for (var key = 0; key < 512; key++) {
    var start = (key * 29401) & 0xffffff;
    rows.push({key: key, start: start, end: key % 3 ? 0xf0f0f0 : start, color: -1, revision: 0});
}

function runBatch(frames, batch) {
    var checksum = 0;
    for (var frame = 0; frame < frames; frame++) {
        for (var i = 0; i < rows.length; i++) {
            checksum = (checksum + updateRow(rows[i], batch * frames + frame)) & 0xffffff;
        }
    }
    return checksum;
}
