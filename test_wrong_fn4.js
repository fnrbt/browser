// Test A: call wa directly - should work
var r1 = (function(exports) {
  function Ta(e) { console.log("Ta"); wa(e); }
  function wa(e) {
    console.log("wa type=" + e.type);
    if (e.type === 0) {
      !function(e) {
        for (var n = 0; n < e.children.length; n++)
          console.log("A wa.name=" + wa.name);
      }(e);
    }
  }
  function gu() { Ta({type:0}); }
  wa({ type: 0, children: [{ type: 2 }] });
  return exports;
})({});

// Test B: call Ta (which calls wa) - should also work but might not
var r2 = (function(exports) {
  function Ta(e) { console.log("Ta"); wa(e); }
  function wa(e) {
    console.log("wa type=" + e.type);
    if (e.type === 0) {
      !function(e) {
        for (var n = 0; n < e.children.length; n++)
          console.log("B wa.name=" + wa.name);
      }(e);
    }
  }
  function gu() { Ta({type:0}); }
  Ta({ type: 0, children: [{ type: 2 }] });
  return exports;
})({});

console.log("DONE");
