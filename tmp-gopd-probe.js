var o = {};
Object.defineProperty(o, "x", {
  get: function () { return 1; },
  set: function (v) {},
  enumerable: true,
  configurable: true
});
var d = Object.getOwnPropertyDescriptor(o, "x");
[
  typeof d,
  typeof d.get,
  typeof d.set,
  String(d.enumerable),
  String(d.configurable),
  String(d.value),
  String(d.writable),
  String(o.x)
].join("|");
