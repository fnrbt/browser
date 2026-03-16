// Test patterns Vue uses
// 1. Function with multiple params
var f1 = new Function("a", "return a + 1;");
console.log("f1(5):", f1(5));

// 2. Function with 'with' statement (Vue template compiler)
try {
    var f2 = new Function("_ctx", "with(_ctx) { return 'hello ' + name; }");
    console.log("f2 typeof:", typeof f2);
    console.log("f2({name:'World'}):", f2({name: 'World'}));
} catch(e) {
    console.log("f2 error:", e.message);
}

// 3. Function returning function (Vue render function pattern)
try {
    var f3 = new Function("Vue", "return function render(_ctx) { return 'rendered'; }");
    console.log("f3 typeof:", typeof f3);
    var render = f3({});
    console.log("render typeof:", typeof render);
    console.log("render():", render());
} catch(e) {
    console.log("f3 error:", e.message);
}

// 4. Regex and string operations (Vue parser)
try {
    var re = /\{\{(.+?)\}\}/g;
    var str = "Hello {{ name }}!";
    var match = re.exec(str);
    console.log("regex match:", match ? match[1] : "no match");
} catch(e) {
    console.log("regex error:", e.message);
}

// 5. Test querySelectorAll (common error source)
console.log("typeof document:", typeof document);
