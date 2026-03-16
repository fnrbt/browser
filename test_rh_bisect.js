function M(e) { return null !== e && "object" == typeof e; }
function rp(e, t, n) { return e; }

// Version A: simple truthy branch (WORKS in test4/test5 above)
function rhA() {
  let t, n = { x: 1 };
  var a = undefined, l = { length: 0 }, r = undefined, i = undefined;
  return a ? t = a : l.length || r || i ? t = {} : t = n, M(n) && n, t;
}
console.log("A: " + typeof rhA() + " x=" + rhA().x);

// Version B: grouped comma in truthy branch
function rhB() {
  let t, n = { x: 2 };
  var a = undefined, l = { length: 0 }, r = undefined, i = undefined;
  return a ? t = a : l.length || r || i ? (t = {}, rp(t, n, {})) : t = n, M(n) && n, t;
}
console.log("B: " + typeof rhB() + " x=" + rhB().x);

// Version C: with forEach in truthy branch
function rhC() {
  let t, n = { x: 3 };
  var a = undefined, l = [], r = undefined, i = undefined, o = {};
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) { rp(t, e, o, true); }), rp(t, n, o)) : t = n, M(n) && n, t;
}
console.log("C: " + typeof rhC() + " x=" + rhC().x);

// Version D: with s.set(n, t) in the middle
function rhD() {
  let t, n = { x: 4 };
  var a = undefined, l = [], r = undefined, i = undefined, o = {};
  var s = new WeakMap();
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) { rp(t, e, o, true); }), rp(t, n, o)) : t = n, M(n) && s.set(n, t), t;
}
console.log("D: " + typeof rhD() + " x=" + rhD().x);

// Version E: with parameter instead of locals
function rhE(e) {
  let t, n = e.type;
  var r = n.mixins, i = n.extends;
  var l = e.appContext.mixins, s = e.appContext.optionsCache;
  var o = e.appContext.config.optionMergeStrategies;
  var a = s.get(n);
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(function(e) { rp(t, e, o, true); }), rp(t, n, o)) : t = n, M(n) && s.set(n, t), t;
}
var type = { render: function(){} };
var ctx = { mixins: [], optionsCache: new WeakMap(), config: { optionMergeStrategies: {} } };
var resultE = rhE({ type: type, appContext: ctx });
console.log("E: " + typeof resultE + " ===type:" + (resultE === type));

// Version F: like E but with closures capturing t and n
function rhF(e) {
  let t, n = e.type;
  var r = n.mixins, i = n.extends;
  var l = e.appContext.mixins, s = e.appContext.optionsCache;
  var o = e.appContext.config.optionMergeStrategies;
  var a = s.get(n);
  // Note: the forEach closure captures t
  var fn = function(x) { rp(t, x, o, true); };
  return a ? t = a : l.length || r || i ? (t = {}, l.length && l.forEach(fn), rp(t, n, o)) : t = n, M(n) && s.set(n, t), t;
}
var resultF = rhF({ type: type, appContext: ctx });
console.log("F: " + typeof resultF + " ===type:" + (resultF === type));
