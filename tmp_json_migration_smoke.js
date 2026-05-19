try {
  console.log("s1=" + JSON.stringify({a:1,b:[true,null,"x"]}));
  console.log("n=" + JSON.parse('42'));
  console.log("str=" + JSON.parse('"x"'));
  console.log("empty-arr-len=" + JSON.parse('[]').length);
  var oneArr = JSON.parse('[1]');
  console.log("arr-type=" + typeof oneArr + "|arr-len=" + (oneArr ? oneArr.length : "missing"));
  if (oneArr) console.log("arr0=" + oneArr[0]);
  var emptyObj = JSON.parse('{}');
  console.log("empty-obj-type=" + typeof emptyObj);
  console.log("before-simple");
  var simple = JSON.parse('{"a":1}');
  console.log("after-simple type=" + typeof simple);
  console.log("simple-a=" + simple.a);
  console.log("simple-keys=" + Object.keys(simple).join(","));
  var nested = JSON.parse('{"a":{"b":42}}');
  console.log("nested-a=" + nested.a + "|nested-b=" + nested.a.b);
  var o = {a:1, b:"hello", c:true};
  var s = JSON.stringify(o);
  var p = JSON.parse(s);
  console.log("rt=" + (p.a + p.b + p.c));
  var arrObj = JSON.parse('{"name":"Alice","age":30,"scores":[90,85,92]}');
  console.log("arr=" + arrObj.scores[2]);
  var escObj = JSON.parse('{"s":"a\\nb","u":"\\u0041"}');
  console.log("esc=" + escObj.u);
} catch (e) {
  console.log("caught=" + e.name + ":" + e.message);
}
"done";
