// Every builtin below allocates its result (150,000 code units, 300 KB) in old space: AllocBytes
// collects, then calls gc_old_alloc. The values the builtin keeps across that call must come back
// right - a root held in a register was the block size gc_old_alloc had loaded into it.
// (Not here, because they do not finish in the 4 MB heap: 'x'.repeat(150000) throws an
// uncatchable undefined after some 11,000 collections; big.replace(/c/g, ...) and
// JSON.stringify of 11,000 strings take more than 300 s.)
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
  big = null; parts = null;
}
var t = ''; for (var j = 0; j < 2000; j++) { t = 'k' + j }
log(r.slice(0, 7).join(',') + ':' + h + ':' + t)
