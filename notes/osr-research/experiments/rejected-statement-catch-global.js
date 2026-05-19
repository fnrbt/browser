var rejectP;
var p = new Promise(function(resolve, reject) { rejectP = reject; });

async function f() {
  try {
    await p;
    return 1;
  } catch (e) {
    return e + 1;
  }
}

f().then(
  function(v) { globalThis.__osr_rejected_stmt_catch = v; console.log("resolved:" + v); },
  function(e) { globalThis.__osr_rejected_stmt_catch = 1000 + e; console.log("rejected:" + e); }
);
rejectP(7);
console.log("global:" + globalThis.__osr_rejected_stmt_catch);
