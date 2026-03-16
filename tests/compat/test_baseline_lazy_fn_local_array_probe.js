console.log("pre-fn-local-array-probe");
console.log("compiled-0=" + __compiledCount());
(function () {
  function b() { return "B"; }
  console.log("compiled-1=" + __compiledCount());
  var refs = [b];
  console.log("compiled-2=" + __compiledCount());
  console.log("refs-is-array=" + Array.isArray(refs));
  console.log("refs-len=" + refs.length);
  var picked = refs[0];
  console.log("typeof-picked=" + typeof picked);
  console.log("picked-val=" + picked);
  console.log("picked-is-undef=" + (picked === undefined));
  console.log("picked-is-null=" + (picked === null));
  console.log("picked-name=" + picked.name);
  console.log("b-name=" + b.name);
  console.log("picked-ft=" + __funcFt(picked));
  console.log("b-ft=" + __funcFt(b));
  console.log("eq-picked=" + (picked === b));
  console.log("compiled-3=" + __compiledCount());
  console.log("call-picked=" + picked());
  console.log("compiled-4=" + __compiledCount());
  console.log("call-b=" + b());
  console.log("compiled-5=" + __compiledCount());
})();
console.log("post-fn-local-array-probe");
