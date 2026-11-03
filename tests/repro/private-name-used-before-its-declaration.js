// FIXED 2026-11-02. A private name is in scope in the whole class body, also before its
// declaration, and private methods exist before any field initializer runs.
// MDN's client script (ViewedObserver: #i=this.#c.bind(this) ahead of the method #c()) failed to
// parse with "Private field #c used outside of class body": the parser created private names as
// it reached their declarations, and installed private methods in order with the fields
// (js/Lang/Parser.fs: the class body declares its private names first; methods go first).
// Not covered here, separate gaps: static private methods (static #m() {}) and private accessors
// (get #x() {}) are not supported.
// Run: SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Node: "1,6,4,inner"   (conformance case real-site-regressions/private-name-used-before-its-declaration)
class A {
  #i = this.#c.bind(this);
  #n = () => this.#late + 1;
  #late = 5
  #c() { return 1 }
  get v() { return this.#i() }
  get w() { return this.#n() }
  four() { class B { #q = 4; get q() { return this.#q } } return new B().q }
  inner() { const self = this; class C { get x() { return self.#c() === 1 ? 'inner' : 'no' } } return new C().x }
}
var a = new A();
log(a.v);
log(a.w);
log(a.four());
log(a.inner());
