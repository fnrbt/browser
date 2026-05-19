var result = "unset";

async function f(p) {
  try {
    await p;
    return 1;
  } catch (e) {
    return e + 1;
  }
}

var rejectP;
var pending = new Promise(function(resolve, reject) { rejectP = reject; });
f(pending).then(
  function(v) { result = "resolved:" + v; console.log(result); },
  function(e) { result = "rejected:" + e; console.log(result); }
);
rejectP(7);
