var Ay = { foo: { bar: 1 } };
var Py = Object.defineProperty;
function NX0(Z, k) {
  var N = Ay;
  Z = Z.split(".");
  for (var a = 0; a < Z.length - 1; a++) {
    var T = Z[a];
    if (!(T in N)) return;
    N = N[T];
  }
  Z = Z[Z.length - 1];
  a = N[Z];
  k = k(a);
  if (k != a && k != null) {
    Py(N, Z, { configurable: true, writable: true, value: k });
  }
}
function bump(x) { return x + 1; }
NX0("foo.bar", bump);
console.log("bar=" + Ay.foo.bar);
