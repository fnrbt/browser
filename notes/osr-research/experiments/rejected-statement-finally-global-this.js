var result = "unset";

var rejectP;
var p = new Promise(function(resolve, reject) { rejectP = reject; });

async function f() {
  try {
    await p;
  } finally {
    globalThis.flag = 1;
  }
}

f().then(
  function(v) { result = "resolved:" + v + ":" + globalThis.flag; console.log(result); },
  function(e) { result = "rejected:" + e + ":" + globalThis.flag; console.log(result); }
);
rejectP(7);
