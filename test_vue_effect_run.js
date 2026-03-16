// Extract the exact Vue ReactiveEffect class and test it standalone
var l = undefined;

class ey {
  constructor(e) {
    this.fn = e;
    this.deps = void 0;
    this.depsTail = void 0;
    this.flags = 5;
    this.next = void 0;
    this.cleanup = void 0;
    this.scheduler = void 0;
    l && l.active && l.effects.push(this);
  }
  pause() { this.flags |= 64; }
  resume() { 64 & this.flags && (this.flags &= -65); }
  notify() { }
  run() {
    if (!(1 & this.flags)) return this.fn();
    this.flags |= 2;
    try { return this.fn(); }
    finally { this.flags &= -3; }
  }
  stop() { this.flags &= -2; }
  trigger() { this.scheduler ? this.scheduler() : this.runIfDirty(); }
  runIfDirty() { this.run(); }
  get dirty() { return true; }
}

// Create lots of shapes to stress the shape table (simulating Vue's many objects)
var shapes = [];
for (var i = 0; i < 500; i++) {
  var obj = {};
  obj["prop" + i] = i;
  obj["method" + i] = function() {};
  shapes.push(obj);
}

console.log("shapes created: " + shapes.length);

var a = new ey(function() { return 42; });
console.log("a.run = " + typeof a.run);
console.log("a.runIfDirty = " + typeof a.runIfDirty);
console.log("ey.prototype.run = " + typeof ey.prototype.run);
console.log("a.__proto__ === ey.prototype: " + (a.__proto__ === ey.prototype));

if (typeof a.run === 'function') {
  console.log("a.run() = " + a.run());
  console.log("PASS");
} else {
  console.log("FAIL: a.run is undefined despite prototype being correct");
}
