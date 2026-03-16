console.log("pre-no-index");
(function () {
  function inner() {
    var arr = [1, 2, 3];
    return 7;
  }
  console.log("no-index=" + inner());
})();
console.log("post-no-index");
