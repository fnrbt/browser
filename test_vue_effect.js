// Reproduce Vue's ReactiveEffect class exactly
var l = undefined; // effectScope
var s = undefined; // activeEffect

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
    var e = s;
    s = this;
    try { return this.fn(); }
    finally { s = e; this.flags &= -3; }
  }
  stop() { this.flags &= -2; }
  trigger() { this.scheduler ? this.scheduler() : this.runIfDirty(); }
  runIfDirty() { this.run(); }
  get dirty() { return true; }
}

var a = new ey(function() { return 42; });
console.log("a = " + typeof a);
console.log("a.fn = " + typeof a.fn);
console.log("a.flags = " + a.flags);
console.log("a.run = " + typeof a.run);
console.log("a.runIfDirty = " + typeof a.runIfDirty);

if (typeof a.run === 'function') {
  console.log("a.run() = " + a.run());
  var bound = a.run.bind(a);
  console.log("bound() = " + bound());
} else {
  console.log("FAIL: a.run is not a function!");
}
