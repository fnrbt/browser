(function() {
  function C(a) {
    this.x = a;
  }
  var window = globalThis;
  window.CustomElementRegistry = C;
  Object.defineProperty(window.CustomElementRegistry.prototype, "define", {
    value: function() { return 1; },
    configurable: true
  });
  return typeof window.CustomElementRegistry + "," +
    typeof window.CustomElementRegistry.prototype + "," +
    typeof (new window.CustomElementRegistry(1)).define;
})()
