// Reproduce: wa inside IIFE resolves to wrong function
// Key: large scope with many functions, IIFE inside wa calls wa

var result = (function(exports) {
  "use strict";

  // Many functions before Ta/wa (like Vue's utilities)
  function a1() { return 1; }
  function a2() { return 2; }
  function a3() { return 3; }
  function a4() { return 4; }
  function a5() { return 5; }
  function a6() { return 6; }
  function a7() { return 7; }
  function a8() { return 8; }
  function a9() { return 9; }
  function a10() { return 10; }
  function a11() { return 11; }
  function a12() { return 12; }
  function a13() { return 13; }
  function a14() { return 14; }
  function a15() { return 15; }
  function a16() { return 16; }
  function a17() { return 17; }
  function a18() { return 18; }
  function a19() { return 19; }
  function a20() { return 20; }
  function a21() { return 21; }
  function a22() { return 22; }
  function a23() { return 23; }
  function a24() { return 24; }
  function a25() { return 25; }
  function a26() { return 26; }
  function a27() { return 27; }
  function a28() { return 28; }
  function a29() { return 29; }
  function a30() { return 30; }

  var v = function(x) { return typeof x === "string"; };

  function ka(e, t) { return { transforms: t.transforms, cur: e }; }

  function Ta(e, t) {
    console.log("Ta");
    var n = ka(e, t);
    wa(e, n);
  }

  function wa(e, t) {
    console.log("wa type=" + e.type);
    if (e.type === 0 && e.children) {
      !function(e, t) {
        var n = 0;
        for (; n < e.children.length; n++) {
          var o = e.children[n];
          if (!v(o)) {
            console.log("iife wa.name=" + wa.name);
            wa(o, t);
          }
        }
      }(e, t);
    }
  }

  // Many functions after wa (like Vue has gu later)
  function b1() { return 101; }
  function b2() { return 102; }
  function b3() { return 103; }
  function b4() { return 104; }
  function b5() { return 105; }
  function b6() { return 106; }
  function b7() { return 107; }
  function b8() { return 108; }
  function b9() { return 109; }
  function b10() { return 110; }
  function b11() { return 111; }
  function b12() { return 112; }
  function b13() { return 113; }
  function b14() { return 114; }
  function b15() { return 115; }
  function b16() { return 116; }
  function b17() { return 117; }
  function b18() { return 118; }
  function b19() { return 119; }
  function b20() { return 120; }

  function gu(e, t) {
    console.log("gu (should NOT be called)");
    Ta(e, t);
  }

  // More after gu
  function c1() { return 201; }
  function c2() { return 202; }
  function c3() { return 203; }
  function c4() { return 204; }
  function c5() { return 205; }

  var root = { type: 0, children: [{ type: 2 }] };
  Ta(root, { transforms: [] });
  return exports;
})({});

console.log("DONE");
