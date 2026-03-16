// Closer to Vue: closure variables shared between Ta and wa
var result = (function() {
  var v = function(x) { return typeof x === "string"; };
  var p = function(x) { return Array.isArray(x); };

  // Many helper functions (like Vue's utility closures)
  var ml = Symbol("ml");
  var wl = Symbol("wl");
  var counter = 0;

  function ka(e, t) {
    return { nodeTransforms: t.nodeTransforms, currentNode: e, parent: null, childIndex: 0, helper: function(){}, ssr: false, onNodeRemoved: function(){} };
  }

  function ma(e, n) { /* hoistStatic - noop for this test */ }

  function Ta(e, t) {
    console.log("Ta");
    var n = ka(e, t);
    wa(e, n);
    console.log("Ta done");
  }

  function wa(e, t) {
    console.log("wa type=" + e.type);
    t.currentNode = e;
    var transforms = t.nodeTransforms;
    var exitFns = [];

    for (var r = 0; r < transforms.length; r++) {
      var o = transforms[r](e, t);
      if (o) {
        if (p(o)) exitFns.push.apply(exitFns, o);
        else exitFns.push(o);
      }
      if (!t.currentNode) return;
      e = t.currentNode;
    }

    switch (e.type) {
      case 0: case 1:
        !function(e, t) {
          var n = 0;
          var s = function() { n--; };
          for (; n < e.children.length; n++) {
            var o = e.children[n];
            if (!v(o)) {
              t.parent = e;
              t.childIndex = n;
              t.onNodeRemoved = s;
              wa(o, t);  // THIS is the critical call
            }
          }
        }(e, t);
        break;
    }

    t.currentNode = e;
    var x = exitFns.length;
    for (; x--;) exitFns[x]();
  }

  // Test transforms - 10 functions
  var transforms = [];
  for (var i = 0; i < 10; i++) {
    transforms.push(function(node, ctx) {
      if (node.type === 0) return function() {};
      return undefined;
    });
  }

  var root = { type: 0, children: [{ type: 2 }] };
  Ta(root, { nodeTransforms: transforms });
  return "ok";
})();

console.log("result=" + result);
console.log("DONE");
