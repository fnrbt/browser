// Reproduce the EXACT Vue rh function with let + destructuring

function M(e) { return null !== e && "object" === typeof e; }

function rh(e) {
  let t, n = e.type, {mixins: r, extends: i} = n, {mixins: l, optionsCache: s, config: {optionMergeStrategies: o}} = e.appContext, a = s.get(n);

  console.log("rh: t=" + t + " n=" + typeof n + " r=" + r + " i=" + i);
  console.log("rh: l.length=" + l.length + " s=" + typeof s + " o=" + typeof o + " a=" + a);

  return a ? t = a : l.length || r || i ? (t = {}) : t = n,
    M(n) && s.set(n, t),
    t;
}

var type = { render: function(){} };
var ctx = { mixins: [], optionsCache: new WeakMap(), config: { optionMergeStrategies: {} } };
var result = rh({ type: type, appContext: ctx });
console.log("result=" + typeof result + " ===type:" + (result === type));

// Simpler test: let with multiple destructuring declarations
function test2() {
  let a, b = { x: 1, y: 2 }, {x: c, y: d} = b;
  console.log("test2: a=" + a + " b=" + typeof b + " c=" + c + " d=" + d);
}
test2();

// Test: let destructuring with extends keyword
function test3() {
  let a, b = { extends: "hi", foo: "bar" }, {extends: c, foo: d} = b;
  console.log("test3: c=" + c + " d=" + d);
}
test3();
