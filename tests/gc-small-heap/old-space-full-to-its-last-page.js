// A string grown to 150,000 code units one append at a time: from 128 K the appends go to old
// space, and a full collection follows every few of them. Some of them leave the evacuated old
// space full to its last partial page. Its release (madvise) rounded the used end up to a page
// and passed the end of the space: the first bytes of the other old space, where the global
// object had just been copied, became zero - every global gone, and the next global read threw
// an uncatchable `undefined` (at 144,430 code units in this heap).
var g = globalThis, K = 'Obj' + 'ect', ref = g[K], keys = ref.keys, n0 = keys(g).length, lost = -1;
var o = '';
for (var i = 0; i < 15000; i++) { o = o + 'abcdefghij'; if (lost < 0 && g[K] !== ref) lost = i; }
log(o.length + ':' + lost + ':' + (keys(g).length >= n0) + ':' + typeof Object + ':' + o.charCodeAt(149999))
