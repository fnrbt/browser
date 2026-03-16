// Exact reproduction of Vue's rh function

function M(e) { return null !== e && "object" == typeof e; }

// rp = mergeOptions (simplified - just return)
function rp(e, t, n) { return e; }

// Exact rh function from Vue prod
function rh(e) {
  let t, n = e.type, _d1 = n, r = _d1.mixins, i = _d1.extends;
  var _d2 = e.appContext;
  var l = _d2.mixins, s = _d2.optionsCache;
  var _d3 = _d2.config;
  var o = _d3.optionMergeStrategies;
  var a = s.get(n);
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) { rp(t, e, o, true); }), rp(t, n, o)) : t = n, M(n) && s.set(n, t), t;
}

var type = { render: function(){} };
var ctx = { mixins: [], optionsCache: new WeakMap(), config: { optionMergeStrategies: {} } };
var result = rh({ type: type, appContext: ctx });
console.log("test1 result=" + typeof result + " ===type:" + (result === type));

// Now test with ACTUAL let destructuring (as in the real Vue code)
function rh2(e) {
  let t, n = e.type, {mixins: r, extends: i} = n, {mixins: l, optionsCache: s, config: {optionMergeStrategies: o}} = e.appContext, a = s.get(n);
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) { rp(t, e, o, true); }), rp(t, n, o)) : t = n, M(n) && s.set(n, t), t;
}

var result2 = rh2({ type: type, appContext: ctx });
console.log("test2 result=" + typeof result2 + " ===type:" + (result2 === type));

// Even simpler: just the return pattern
function test3() {
  let t, n = { x: 42 };
  return t = n, t;
}
console.log("test3: " + typeof test3() + " x=" + test3().x);

// Ternary + comma return
function test4(flag) {
  let t, n = { x: 42 };
  var a = undefined, l = 0, r = undefined, i = undefined;
  return a ? t = a : l || r || i ? t = {} : t = n, t;
}
console.log("test4: " + typeof test4() + " x=" + test4().x);

// Test with M(n) in the middle
function test5() {
  let t, n = { x: 42 };
  var a = undefined, l = 0, r = undefined, i = undefined;
  return a ? t = a : l || r || i ? t = {} : t = n, M(n) && console.log("  test5 M(n)=true, t=" + typeof t), t;
}
console.log("test5: " + typeof test5() + " x=" + test5().x);
