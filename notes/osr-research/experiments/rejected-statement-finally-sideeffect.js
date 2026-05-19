var result = "unset";
var flag = 0;

async function f(p) {
  try {
    await p;
  } finally {
    flag = 1;
  }
}

var rejectP;
var pending = new Promise(function(resolve, reject) { rejectP = reject; });
f(pending).then(
  function(v) { result = "resolved:" + v + ":" + flag; console.log(result); },
  function(e) { result = "rejected:" + e + ":" + flag; console.log(result); }
);
rejectP(7);
