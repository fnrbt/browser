console.log("pre-fn-identity");
var tbl = (function () {
  function a() { return "A"; }
  function b() { return "B"; }
  function c() { return "C"; }
  return { a: a, b: b, c: c };
})();
console.log("eq-direct=" + (tbl.b === tbl.b));
console.log("call-direct=" + tbl.b());
console.log("post-fn-identity");
