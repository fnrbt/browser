// Manual destructuring to check
var obj = { extends: "hello", foo: "world" };
var __tmp = obj;
var e = __tmp.extends;
var f = __tmp.foo;
console.log("manual e=" + e + " f=" + f);

// Check: does the temp variable have the right value?
console.log("__tmp === obj: " + (__tmp === obj));
console.log("__tmp.extends: " + __tmp.extends);
console.log("__tmp.foo: " + __tmp.foo);

// Now try the destructuring
var {extends: e2, foo: f2} = obj;
console.log("destruct e2=" + e2 + " f2=" + f2);

// What if the order matters? Maybe stmts are emitted before tmpDecl?
