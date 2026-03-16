// The exact Vue pattern: IIFE with params (e,t) that shadow outer (e,t)
// and inner let n, const s that shadow outer const n, s

function process(e, t) {
  const{arr:n}=t,s=[];

  console.log("process: e.type=" + e.type + " n.length=" + n.length);

  // Push some stuff to s
  s.push("a");
  s.push("b");

  if (e.type === 0) {
    // IIFE with same param names (e,t) AND inner let n, const s
    !function(e, t) {
      let n = 0;
      const s = function() { n--; };
      for (; n < e.children.length; n++) {
        console.log("  child " + n + " type=" + e.children[n].type);
      }
    }(e, t);
  }

  // After IIFE - are n and s still correct?
  console.log("after: n.length=" + n.length + " s.length=" + s.length);
  console.log("after: n[0]=" + n[0] + " s[0]=" + s[0]);
  if (typeof n === "number") {
    console.log("BUG: n became a number! n=" + n);
  }
  if (typeof s === "function") {
    console.log("BUG: s became a function!");
  }
}

process(
  { type: 0, children: [{ type: 2 }, { type: 2 }] },
  { arr: [10, 20, 30] }
);
console.log("DONE");
