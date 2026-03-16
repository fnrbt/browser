// Test destructuring patterns used in Vue's resolveMergedOptions

// Test 1: basic object destructuring with renaming
var obj1 = { mixins: [1,2], extends: "base" };
var {mixins: r, extends: i} = obj1;
console.log("test1 r=" + JSON.stringify(r) + " i=" + i);

// Test 2: nested object destructuring
var obj2 = { mixins: [], optionsCache: "cache", config: { optionMergeStrategies: "strat" } };
var {mixins: l, optionsCache: s, config: {optionMergeStrategies: o}} = obj2;
console.log("test2 l=" + JSON.stringify(l) + " s=" + s + " o=" + o);

// Test 3: let with multiple destructuring
function testRh(e) {
  let t, n = e.type, dummy = 0;
  console.log("test3 n=" + typeof n + " n.render=" + typeof n.render);
  var result = n;
  console.log("test3 result=" + typeof result);
  return result;
}
var r3 = testRh({ type: { render: function(){} } });
console.log("test3 rh=" + typeof r3 + " render=" + typeof r3.render);

// Test 4: Full rh pattern with destructuring
function testRhFull(e) {
  let t, n = e.type, o1 = { mixins: n.mixins, extends: n.extends };
  var r = o1.mixins, ii = o1.extends;
  var appCtx = e.appContext;
  var l = appCtx.mixins, s = appCtx.optionsCache;
  var a = s.get(n);
  console.log("test4 a=" + a + " l.length=" + l.length + " r=" + r + " ii=" + ii);
  if (a) {
    t = a;
  } else if (l.length || r || ii) {
    t = {};
  } else {
    t = n;
  }
  console.log("test4 t=" + typeof t);
  return t;
}

var type4 = { render: function(){} };
var ctx4 = { mixins: [], optionsCache: new WeakMap() };
var r4 = testRhFull({ type: type4, appContext: ctx4 });
console.log("test4 result=" + typeof r4 + " ===type: " + (r4 === type4));

// Test 5: Destructuring in let declarations
function testDestructLet() {
  var e = { type: { mixins: null, extends: null }, appContext: { mixins: [], optionsCache: new WeakMap(), config: { optionMergeStrategies: {} } } };
  let t, n = e.type;
  var obj_n = { mixins: n.mixins, extends: n.extends };
  var r = obj_n.mixins, i = obj_n.extends;
  var obj_ac = e.appContext;
  var l = obj_ac.mixins, s = obj_ac.optionsCache, cfg = obj_ac.config;
  var o = cfg.optionMergeStrategies;
  var a = s.get(n);
  console.log("test5 n=" + typeof n + " r=" + r + " i=" + i + " l.length=" + l.length + " o=" + typeof o + " a=" + a);

  // Comma-operator return
  return a ? t = a : l.length || r || i ? (t = {}) : t = n, (null !== n && "object" == typeof n) && s.set(n, t), t;
}
var r5 = testDestructLet();
console.log("test5 result=" + typeof r5 + " render=" + typeof r5.render);

// Test 6: actual destructuring in let
function testDestructLet2() {
  var e = { type: { mixins: null, extends: null, render: function(){} }, appContext: { mixins: [], optionsCache: new WeakMap(), config: { optionMergeStrategies: {} } } };
  let t, n = e.type, _d1 = n;
  var r = _d1.mixins, i = _d1.extends;
  let _d2 = e.appContext;
  var l = _d2.mixins, s = _d2.optionsCache;
  var _d3 = _d2.config;
  var o = _d3.optionMergeStrategies;
  var a = s.get(n);
  return a ? t = a : l.length || r || i ? (t = {}) : t = n, (null !== n && "object" == typeof n) && s.set(n, t), t;
}
var r6 = testDestructLet2();
console.log("test6 result=" + typeof r6 + " render=" + typeof r6.render);
