console.log("pre-array-steps");
(function () {
  function inner() {
    var arr = [1, 2, 3];
    return arr[0];
  }
  var x = inner();
  console.log("after-inner");
  console.log(x);
  console.log("post-array-steps");
})();
