// Every builtin below allocates its result (150,000 code units, 300 KB) in old space: AllocBytes
// collects, then calls gc_old_alloc. The values the builtin keeps across that call must come back
// right - a root held in a register was the block size gc_old_alloc had loaded into it.
// repeat, toUpperCase / toLowerCase, padStart, a global replace and JSON.stringify build their
// result in one allocation (they appended piece by piece: quadratic, and in this heap a
// collection per piece once the text outgrew the nursery - minutes, or worse).
var h = 0; function mix(s) { h = (h * 31 + s.length) % 1000003; for (var k = 0; k < s.length; k += 9973) h = (h * 31 + s.charCodeAt(k)) % 1000003; return s.length; }
var unit = 'abcdefghij'; var r = [];
for (var round = 0; round < 2; round++) {
  var parts = []; for (var i = 0; i < 15000; i++) parts.push(unit);
  r.push(mix(parts.join('')));
  r.push(mix(parts.join('-').slice(0, 150000)));
  var big = parts.join('');
  r.push(mix(big.slice(1) + 'k'));
  r.push(mix(big.padEnd(160000, 'z')));
  r.push(mix(big.split('j').join('J')));
  r.push(mix(big + unit));
  r.push(mix(String(parts)));
  r.push(mix(unit.repeat(15000)));
  r.push(mix(big.toUpperCase()));
  r.push(mix(big.toLowerCase()));
  r.push(mix(big.padStart(160000, 'xy')));
  r.push(mix(big.replace(/c/g, 'C')));
  r.push(mix(JSON.stringify(parts)));
  big = null; parts = null;
}
var t = ''; for (var j = 0; j < 2000; j++) { t = 'k' + j }
log(r.slice(0, 13).join(',') + ':' + h + ':' + t)
