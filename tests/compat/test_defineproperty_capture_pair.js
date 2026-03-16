var outer = 1;
var o = {};
Object.defineProperty(o, "x", {
  get: function() {
    return outer;
  },
  set: function(v) {
    outer = v;
  },
  configurable: true,
  enumerable: true
});
print("done");
