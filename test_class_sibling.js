// Test: class in LetRec group with many sibling functions
// Simulates Vue IIFE with class + many functions in same scope

var result = (function() {
  // These all become part of the same hoisted LetRec group
  class Effect {
    constructor(fn) { this.fn = fn; this.flags = 5; }
    run() { return this.fn(); }
    runIfDirty() { if (this.flags & 4) return this.run(); }
  }

  // Many sibling functions that capture each other
  function makeEffect(fn) { return new Effect(fn); }
  function runEffect(e) { return e.run(); }
  function createApp(opts) {
    var e = makeEffect(opts.data);
    console.log("inside createApp: e.run = " + typeof e.run);
    return { effect: e, mount: function() { return K(e); } };
  }
  function K(inst) {
    // This is like Vue's setupRenderEffect
    var a = new Effect(function() { return 42; });
    console.log("inside K: a = " + typeof a);
    console.log("inside K: a.run = " + typeof a.run);
    console.log("inside K: Effect.prototype.run = " + typeof Effect.prototype.run);
    if (typeof a.run === 'function') {
      var c = a.run.bind(a);
      console.log("inside K: c() = " + c());
      return "OK";
    } else {
      console.log("FAIL: a.run is undefined!");
      return "FAIL";
    }
  }
  // More siblings to make the group larger
  function helper1() { return makeEffect; }
  function helper2() { return K; }
  function helper3(x) { return new Effect(function() { return x; }); }

  return { createApp: createApp, Effect: Effect };
})();

console.log("Effect.prototype.run = " + typeof result.Effect.prototype.run);
var app = result.createApp({ data: function() { return { x: 1 }; } });
console.log("mount result: " + app.mount());
