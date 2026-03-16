console.log("pre-array-index");
(function () {
  function inner() {
    var arr = [1, 2, 3];
    return arr[0];
  }
  console.log("array-index=" + inner());
})();
console.log("post-array-index");
