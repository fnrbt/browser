// This was broken before. Let me re-test.
var result = (function(exports) {
  function Ta(e) {
    console.log("Ta");
    wa(e);
  }

  function wa(e) {
    console.log("wa type=" + e.type);
    if (e.type === 0) {
      !function(e) {
        for (var n = 0; n < e.children.length; n++) {
          console.log("wa.name=" + wa.name);
        }
      }(e);
    }
  }

  function gu() {
    Ta({type:0});
  }

  Ta({ type: 0, children: [{ type: 2 }] });
  return exports;
})({});

console.log("DONE");
