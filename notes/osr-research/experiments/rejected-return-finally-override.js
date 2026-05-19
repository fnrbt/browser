var result = "unset";

async function f(p) {
  try {
    return await p;
  } finally {
    return 99;
  }
}

var rejectP;
var pending = new Promise(function(resolve, reject) { rejectP = reject; });
f(pending).then(
  function(v) { result = "resolved:" + v; },
  function(e) { result = "rejected:" + e; }
);
rejectP(7);
