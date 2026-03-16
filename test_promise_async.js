// Test promises with async drain
var passed = 0;
var failed = 0;
var pending = 0;

function check(name, fn) {
  pending++;
  setTimeout(function() {
    try {
      var result = fn();
      if (result === true) { passed++; }
      else { console.log("FAIL: " + name + " => " + result); failed++; }
    } catch(e) { console.log("ERROR: " + name + " => " + e.message); failed++; }
    pending--;
    if (pending === 0) {
      console.log("Results: " + passed + "/" + (passed + failed) + " passed");
      if (failed > 0) console.log(failed + " FAILED");
      else console.log("ALL PASSED");
    }
  }, 0);
}

// Promise.resolve
var r1 = null;
Promise.resolve(42).then(function(v) { r1 = v; });
check("Promise.resolve", function() { return r1 === 42; });

// Promise chaining
var r2 = null;
Promise.resolve(1)
  .then(function(v) { return v + 1; })
  .then(function(v) { return v * 3; })
  .then(function(v) { r2 = v; });
check("Promise chaining", function() { return r2 === 6; });

// Promise.reject + catch
var r3 = null;
Promise.reject("oops").catch(function(e) { r3 = e; });
check("Promise.reject + catch", function() { return r3 === "oops"; });

// Promise.all
var r4 = null;
Promise.all([
  Promise.resolve(1),
  Promise.resolve(2),
  Promise.resolve(3)
]).then(function(arr) { r4 = arr.join(","); });
check("Promise.all", function() { return r4 === "1,2,3"; });

// Promise.all with mixed values
var r5 = null;
Promise.all([10, Promise.resolve(20), 30]).then(function(arr) { r5 = arr; });
check("Promise.all with mixed values", function() {
  return r5 !== null && r5[0] === 10 && r5[1] === 20 && r5[2] === 30;
});
