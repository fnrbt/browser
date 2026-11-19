// The length of an array in the large layout (65535 elements or more) is a 32-bit field. Read
// with a bare 32-bit load it was a possible reference for the root analysis of the runtime
// builtins, and so was every length merged with it, whatever the layout: a join of 11,000 strings
// (a multiple of 8) held the length across the allocation of its result, larger than the nursery,
// and the collection "updated" it as a heap offset when an object had been copied from there - the
// join then read past its parts (a RangeError for an impossible allocation, or a segmentation
// fault). Different amounts of garbage before each join put different objects at that offset.
var parts = []; for (var i = 0; i < 11000; i++) parts.push('abcdefghij' + i);
var bad = 0, junk = [];
for (var k = 0; k < 24; k++) {
  for (var m = 0; m < k * 40; m++) junk.push({ m: m });
  if (k % 3 == 0) junk = [];
  var j = parts.join(',');
  if (j.length !== 164889 || j.slice(-6) !== 'j10999') bad++;
}
log(bad + ':' + parts.length)
