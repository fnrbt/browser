console.log("pre-fn-array-varcall");
var tbl = (function () {
  function a() { return "A"; }
  function b() { return "B"; }
  function c() { return "C"; }
  return { a: a, b: b, c: c };
})();
var refs = [tbl.a, tbl.b, tbl.c];
var picked = refs[1];
console.log("typeof-picked=" + typeof picked);
console.log("eq-picked=" + (picked === tbl.b));
console.log("call-picked=" + picked());
console.log("post-fn-array-varcall");
