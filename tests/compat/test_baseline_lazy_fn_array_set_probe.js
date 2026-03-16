console.log("pre-fn-array-set-probe");
(function () {
  function b() { return "B"; }
  var refs = [];
  refs[0] = b;
  var picked = refs[0];
  console.log("refs-is-array=" + Array.isArray(refs));
  console.log("typeof-picked=" + typeof picked);
  console.log("picked-val=" + picked);
  console.log("picked-name=" + picked.name);
  console.log("b-name=" + b.name);
  console.log("eq-picked=" + (picked === b));
  console.log("call-picked=" + picked());
})();
console.log("post-fn-array-set-probe");
