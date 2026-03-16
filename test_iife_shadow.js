// Test IIFE shadowing pattern from Vue's wa (traverseNode)
var depth = 0;

function process(e, t) {
  depth++;
  if (depth > 10) { console.log("TOO DEEP"); depth--; return; }

  t.cur = e;
  const{arr:n}=t,s=[];

  for (let r = 0; r < n.length; r++) {
    if (e.type === 0) s.push(r);
  }

  console.log("d=" + depth + " type=" + e.type + " n.len=" + n.length + " s.len=" + s.length);

  switch (e.type) {
    case 0:
      !function(e, t) {
        let n = 0;
        const s = function() { n--; };
        for (; n < e.children.length; n++) {
          const o = e.children[n];
          process(o, t);
        }
      }(e, t);
      break;
  }

  t.cur = e;
  console.log("exit d=" + depth + " type=" + e.type + " s.len=" + s.length + " n.len=" + n.length);
  depth--;
}

var obj = { arr: [10, 20, 30], cur: null };
var root = { type: 0, children: [{ type: 2 }, { type: 2 }] };

console.log("Before: arr.length=" + obj.arr.length);
process(root, obj);
console.log("After: arr.length=" + obj.arr.length);
console.log("DONE");
