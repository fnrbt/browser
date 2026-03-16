console.log("pre-fn-array-call");
var tbl = (function () {
  function a() { return "A"; }
  function b() { return "B"; }
  function c() { return "C"; }
  return { a: a, b: b, c: c };
})();
var refs = [tbl.a, tbl.b, tbl.c];
console.log("typeof-ref1=" + typeof refs[1]);
console.log("eq-ref1=" + (refs[1] === tbl.b));
console.log("call-ref1=" + refs[1]());
console.log("post-fn-array-call");
