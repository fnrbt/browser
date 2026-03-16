// Test: 'extends' as property name
var obj = { extends: "hello", mixins: [1] };
console.log("obj.extends=" + obj.extends);
console.log("obj.mixins=" + JSON.stringify(obj.mixins));

// Test: destructuring with 'extends' as key
var {extends: e, mixins: m} = obj;
console.log("destructured e=" + e + " m=" + JSON.stringify(m));

// Test: other reserved words as property names
var obj2 = { class: "foo", return: "bar", if: "baz" };
console.log("obj2.class=" + obj2.class);
console.log("obj2.return=" + obj2.return);
console.log("obj2.if=" + obj2.if);
