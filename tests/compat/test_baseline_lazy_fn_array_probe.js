console.log("pre-fn-array-probe");
console.log("compiled-0=" + __compiledCount());
var tbl = (function () {
  function a() { return "A"; }
  function b() { return "B"; }
  function c() { return "C"; }
  return { a: a, b: b, c: c };
})();
console.log("compiled-1=" + __compiledCount());
var refs = [tbl.a, tbl.b, tbl.c];
console.log("compiled-2=" + __compiledCount());
var picked = refs[1];
console.log("compiled-3=" + __compiledCount());
console.log("picked-name=" + picked.name);
console.log("tblb-name=" + tbl.b.name);
console.log("eq-picked=" + (picked === tbl.b));
console.log("compiled-4=" + __compiledCount());
console.log("call-picked=" + picked());
console.log("compiled-5=" + __compiledCount());
console.log("call-tblb=" + tbl.b());
console.log("compiled-6=" + __compiledCount());
console.log("post-fn-array-probe");
