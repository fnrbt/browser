// Test: do we need cross-references between functions to trigger closure convert?

var result = (function() {
  var shared = 42;  // shared variable to force closure

  function f1() { return shared + 1; }
  function f2() { return shared + 2; }
  function f3() { return shared + 3; }
  function f4() { return shared + 4; }
  function f5() { return shared + 5; }
  function f6() { return shared + 6; }
  function f7() { return shared + 7; }
  function f8() { return shared + 8; }
  function f9() { return shared + 9; }
  function f10() { return shared + 10; }

  function Ta() { console.log("Ta"); wa(); }

  function wa() {
    console.log("wa");
    !function() {
      console.log("iife: wa.name=" + wa.name);
    }();
  }

  function g1() { return shared + 101; }
  function g2() { return shared + 102; }
  function g3() { return shared + 103; }
  function g4() { return shared + 104; }
  function g5() { return shared + 105; }
  function g6() { return shared + 106; }
  function g7() { return shared + 107; }
  function g8() { return shared + 108; }
  function g9() { return shared + 109; }
  function g10() { return shared + 110; }

  function gu() { console.log("gu: " + shared); }

  Ta();
})();

console.log("DONE");
