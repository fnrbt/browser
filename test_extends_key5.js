// Exactly what destructuring should desugar to:
var obj = { extends: "hello", foo: "world" };

// For: var {extends: e, foo: f} = obj;
// Should desugar to:
var __destruct_1 = obj;
var e = __destruct_1.extends;
var f = __destruct_1.foo;
console.log("desugared e=" + e + " f=" + f);

// Now test: is the issue with the property name "extends" on a temp var?
var __d = { extends: 42 };
console.log("__d.extends=" + __d.extends);

// What about accessing "extends" via bracket?
console.log("bracket=" + __destruct_1["extends"]);

// Could it be that e is shadowed or something?
console.log("typeof e=" + typeof e);
