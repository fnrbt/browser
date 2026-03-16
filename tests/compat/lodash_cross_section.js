(function () {
  function repr(v) {
    if (v === undefined) return "undefined";
    if (v === null) return "null";
    var t = typeof v;
    if (t === "string") return JSON.stringify(v);
    if (t === "number" || t === "boolean") return String(v);
    if (Array.isArray(v)) {
      var out = [];
      for (var i = 0; i < v.length; i++) out.push(repr(v[i]));
      return "[" + out.join(",") + "]";
    }
    if (t === "object") {
      var keys = Object.keys(v).sort();
      var parts = [];
      for (var k = 0; k < keys.length; k++) parts.push(keys[k] + ":" + repr(v[keys[k]]));
      return "{" + parts.join(",") + "}";
    }
    return String(v);
  }

  function emit(name, value) {
    console.log("CASE " + name + " = " + repr(value));
  }

  function runCase(name, thunk) {
    try {
      emit(name, thunk());
    } catch (e) {
      emit(name, "__error:" + (e && e.message ? e.message : String(e)));
    }
  }

  var _l = (typeof _ !== "undefined") ? _ : ((typeof module !== "undefined" && module && module.exports) ? module.exports : undefined);
  if (typeof _l !== "function" && typeof _l !== "object") {
    emit("__bootstrap", "missing_lodash");
    return;
  }

  runCase("map", function () { return _l.map([1, 2, 3], function (n) { return n * 2; }); });
  runCase("filter", function () { return _l.filter([1, 2, 3, 4, 5], function (n) { return n > 2; }); });
  runCase("reduce", function () { return _l.reduce([1, 2, 3, 4], function (s, n) { return s + n; }, 0); });
  runCase("find", function () { return _l.find([1, 3, 4, 7], function (n) { return n % 2 === 0; }); });
  runCase("every", function () { return _l.every([2, 4, 6], function (n) { return n % 2 === 0; }); });
  runCase("some", function () { return _l.some([1, 3, 4], function (n) { return n % 2 === 0; }); });

  runCase("assignIn", function () { return _l.assignIn({ a: 1, b: 2 }, { b: 9, c: 3 }); });
  runCase("defaults", function () { return _l.defaults({ a: 1 }, { a: 8, b: 2 }); });
  runCase("pick", function () { return _l.pick({ a: 1, b: 2, c: 3 }, ["a", "c"]); });
  runCase("keys", function () { return _l.keys({ z: 1, a: 2 }); });
  runCase("values", function () { return _l.values({ z: 1, a: 2 }); });
  runCase("has", function () { return [_l.has({ a: 1 }, "a"), _l.has({ a: 1 }, "b")]; });

  runCase("flatten", function () { return _l.flatten([1, [2, 3], [4]]); });
  runCase("flattenDeep", function () { return _l.flattenDeep([1, [2, [3, [4]]]]); });
  runCase("compact", function () { return _l.compact([0, 1, false, 2, "", 3]); });
  runCase("concat", function () { return _l.concat([1, 2], [3], 4); });
  runCase("slice", function () { return _l.slice([1, 2, 3, 4, 5], 1, 4); });

  runCase("isEqual", function () { return _l.isEqual({ a: [1, 2], b: { c: 3 } }, { b: { c: 3 }, a: [1, 2] }); });
  runCase("isArray", function () { return _l.isArray([1]); });
  runCase("isEmpty", function () { return [_l.isEmpty([]), _l.isEmpty({}), _l.isEmpty({ a: 1 })]; });
  runCase("isNumber", function () { return [_l.isNumber(3), _l.isNumber("3")]; });

  runCase("escape", function () { return _l.escape("<div>&\"</div>"); });
  runCase("sortBy", function () { return _l.sortBy([{ n: 3 }, { n: 1 }, { n: 2 }], function (o) { return o.n; }); });
  runCase("chain", function () { return _l.chain([1, 2, 3, 4]).map(function (n) { return n * 3; }).filter(function (n) { return n > 6; }).value(); });
  runCase("once", function () {
    var calls = 0;
    var fn = _l.once(function (x) { calls++; return x * 2; });
    return [fn(4), fn(5), calls];
  });
  runCase("before", function () {
    var calls = 0;
    var fn = _l.before(3, function (x) { calls++; return x + 1; });
    return [fn(1), fn(2), fn(3), calls];
  });
})();
