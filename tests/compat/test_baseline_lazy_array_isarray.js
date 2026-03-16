console.log("pre-isarray");
(function () {
  function inner() {
    var arr = [1, 2, 3];
    return Array.isArray(arr);
  }
  console.log("isarray=" + inner());
})();
console.log("post-isarray");
