(function() {
  var log = [];
  function note(x) { log.push(x); }

  var window = globalThis;
  if (!window.customElements) window.customElements = {};
  function C(a) {
    this.ha = new Map;
    this.H = a;
  }
  function Dc() {
    this.W = [];
    this.ya = [];
  }
  function Zf() { return 1; }
  function vf() {}
  function J(proto, _src, _prefix) {
    return typeof proto;
  }

  note("start:" + typeof window.CustomElementRegistry + "," + typeof Window + "," + typeof ShadowRoot);

  var y = window.customElements;
  function Yc() {
    var a = new Dc;
    window.CustomElementRegistry = C;
    a = new C(a);
    document.__CE_registry = a;
    Object.defineProperty(window, "customElements", { configurable: true, enumerable: true, value: a });
  }
  if (!(y && !y.forcePolyfill && typeof y.define == "function")) {
    Yc();
  }

  note("afterYc:" + typeof window.CustomElementRegistry + "," + typeof window.CustomElementRegistry.prototype);

  window.customElements.define = Zf;
  Object.defineProperty(window.CustomElementRegistry.prototype, "define", { value: Zf, configurable: true });
  note("afterDefine:" + typeof window.customElements.define);

  var b = { shadyUpgradeFragment: {} };
  b.shadyUpgradeFragment.__proto__ = ShadowRoot.prototype;
  note("afterShadow:" + typeof b.shadyUpgradeFragment.querySelectorAll);

  J(Window.prototype, {}, "__shady_");
  note("afterWindow:" + typeof Window.prototype);

  return log.join("|");
})()
