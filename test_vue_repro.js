// Exact reproduction of Vue's wa (traverseNode) pattern

function p(x) { return Array.isArray(x); }
function v(x) { return typeof x === "string"; }

// 10 transforms
var transforms = [];
for (var i = 0; i < 10; i++) {
  transforms.push((function(idx) {
    return function(node, ctx) {
      if (node.type === 0 || node.type === 1) {
        return function() {};
      }
      return undefined;
    };
  })(i));
}

var context = {
  nodeTransforms: transforms,
  currentNode: null,
  parent: null,
  childIndex: 0,
  onNodeRemoved: null,
};

var depth = 0;

function wa(e, t) {
  depth++;
  if (depth > 5) { console.log("TOO DEEP"); return; }
  console.log("wa enter type=" + e.type + " depth=" + depth);

  t.currentNode = e;
  const{nodeTransforms:n}=t,s=[];

  console.log("  n.length=" + n.length + " s.length=" + s.length);

  for (let r = 0; r < n.length; r++) {
    const o = n[r](e, t);
    if (o && (p(o) ? s.push.apply(s, o) : s.push(o)), !t.currentNode) { depth--; return; }
    e = t.currentNode;
  }

  console.log("  after transforms: n.length=" + n.length + " s.length=" + s.length);

  switch (e.type) {
    case 10: case 11: case 1: case 0:
      console.log("  entering children IIFE");
      !function(e, t) {
        let n = 0;
        const s = function() { n--; };
        for (; n < e.children.length; n++) {
          const o = e.children[n];
          if (!v(o)) {
            t.parent = e;
            t.childIndex = n;
            t.onNodeRemoved = s;
            wa(o, t);
          }
        }
      }(e, t);
      break;
  }

  t.currentNode = e;
  var exitCount = s.length;
  console.log("  running " + exitCount + " exit fns");
  let o = s.length;
  for (; o--;) s[o]();

  depth--;
  console.log("wa exit type=" + e.type);
}

var root = {
  type: 0,
  children: [
    { type: 2, content: "hello" }
  ]
};

console.log("Before: transforms.length=" + context.nodeTransforms.length);
wa(root, context);
console.log("After: transforms.length=" + context.nodeTransforms.length);
console.log("DONE");
