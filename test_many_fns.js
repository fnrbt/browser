// Simulate Vue's pattern with many functions in a large scope
// The key: a wrapping IIFE (module scope) with many function declarations

var result = (function() {
  // Many functions to fill the scope
  function f1() { return 1; }
  function f2() { return 2; }
  function f3() { return 3; }
  function f4() { return 4; }
  function f5() { return 5; }
  function f6() { return 6; }
  function f7() { return 7; }
  function f8() { return 8; }
  function f9() { return 9; }
  function f10() { return 10; }
  function f11() { return 11; }
  function f12() { return 12; }
  function f13() { return 13; }
  function f14() { return 14; }
  function f15() { return 15; }
  function f16() { return 16; }
  function f17() { return 17; }
  function f18() { return 18; }
  function f19() { return 19; }
  function f20() { return 20; }

  // The two key functions (mimicking Ta and wa)
  function Ta(e, t) {
    console.log("Ta " + e);
    wa(e, t);
  }

  function wa(e, t) {
    console.log("wa " + e);
    if (e > 0) {
      // IIFE that calls wa (should not call Ta)
      !function(e, t) {
        console.log("iife->wa " + (e-1));
        wa(e - 1, t);
      }(e, t);
    }
  }

  // More functions after wa
  function g1() { return 101; }
  function g2() { return 102; }
  function g3() { return 103; }
  function g4() { return 104; }
  function g5() { return 105; }

  Ta(3, {});
  return "ok";
})();

console.log("result=" + result);
console.log("DONE");
