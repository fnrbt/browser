// Test: comma operator with ternary in return (exact Vue rh pattern)

function M(e) { return null !== e && "object" === typeof e; }

function rh_test(e) {
  let t, n = e.type;
  var _d1 = n;
  var r = _d1.mixins, i = _d1.extends;
  var _d2 = e.appContext;
  var l = _d2.mixins, s = _d2.optionsCache;
  var _d3 = _d2.config;
  var o = _d3.optionMergeStrategies;
  var a = s.get(n);

  console.log("before return: a=" + a + " l.length=" + l.length + " r=" + r + " i=" + i);

  // This is the exact Vue pattern:
  return a ? t = a : l.length || r || i ? (t = {}, console.log("slow path")) : t = n,
    M(n) && s.set(n, t),
    t;
}

var type = { render: function(){} };
var ctx = { mixins: [], optionsCache: new WeakMap(), config: { optionMergeStrategies: {} } };
var result = rh_test({ type: type, appContext: ctx });
console.log("result=" + typeof result + " ===type:" + (result === type));
console.log("result.render=" + typeof result.render);

// Check what was cached
var cached = ctx.optionsCache.get(type);
console.log("cached=" + typeof cached + " ===type:" + (cached === type));
