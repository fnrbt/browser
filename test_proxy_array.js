// Test: Proxy wrapping array - do values come back as numbers?
var arr = [1, 2, 3];
var p = new Proxy(arr, {
  get: function(target, key) {
    var val = target[key];
    return val;
  }
});

console.log("p[0] = " + p[0] + " typeof=" + typeof p[0]);
console.log("p[1] = " + p[1] + " typeof=" + typeof p[1]);
console.log("p.length = " + p.length + " typeof=" + typeof p.length);

var sum = 0;
for (var i = 0; i < p.length; i++) {
  sum = sum + p[i];
}
console.log("sum = " + sum + " typeof=" + typeof sum);

// Test reduce directly
var result = p.reduce(function(s, n) { return s + n; }, 0);
console.log("reduce = " + result + " typeof=" + typeof result);

// Test plain array reduce
var result2 = arr.reduce(function(s, n) { return s + n; }, 0);
console.log("plain reduce = " + result2 + " typeof=" + typeof result2);
