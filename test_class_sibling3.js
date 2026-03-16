// Test: class prototype methods visible from sibling closure called later
var result = (function() {
  class Effect {
    constructor(fn) { this.fn = fn; this.flags = 5; }
    run() { return this.fn(); }
    runIfDirty() { return this.run(); }
  }

  // K is a sibling that creates new Effect instances
  function K(callback) {
    var e = new Effect(callback);
    return typeof e.run;
  }

  return { K: K, Effect: Effect };
})();

// Call K from outside the IIFE
console.log("Effect.prototype.run = " + typeof result.Effect.prototype.run);
console.log("K result = " + result.K(function() { return 42; }));
