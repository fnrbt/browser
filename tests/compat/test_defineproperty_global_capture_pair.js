var outer = 1;
Object.defineProperty(globalThis, "x", {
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
