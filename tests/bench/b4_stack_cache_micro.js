function nowMs() {
  return Date.now();
}

function bench(name, iterations, fn) {
  fn(100);
  var start = nowMs();
  var result = fn(iterations);
  var elapsed = nowMs() - start;
  console.log(name + ": " + elapsed + "ms result=" + result);
}

function localsAndArithmetic(n) {
  var a = 1, b = 2, c = 3, d = 4;
  for (var i = 0; i < n; i = i + 1) {
    a = (a + b) & 65535;
    b = (b + c) & 65535;
    c = (c + d) & 65535;
    d = (d + a) & 65535;
  }
  return a + b + c + d;
}

function branchyComparisons(n) {
  var acc = 0;
  for (var i = 0; i < n; i = i + 1) {
    if ((i & 1) === 0) acc = acc + 3;
    else acc = acc - 1;
    if (acc > 100000) acc = acc >> 1;
  }
  return acc;
}

function propertyReads(n) {
  var obj = { a: 1, b: 2, c: 3, d: 4 };
  var acc = 0;
  for (var i = 0; i < n; i = i + 1) {
    acc = acc + obj.a + obj.b + obj.c + obj.d;
    obj.a = (obj.a + 1) & 255;
  }
  return acc + obj.a;
}

function calls(n) {
  function add4(a, b, c, d) {
    return a + b + c + d;
  }
  var acc = 0;
  for (var i = 0; i < n; i = i + 1) {
    acc = acc + add4(i & 15, 2, 3, 4);
  }
  return acc;
}

bench("locals-arith", 200000, localsAndArithmetic);
bench("branchy-cmp", 200000, branchyComparisons);
bench("property-reads", 5000, propertyReads);
bench("calls", 100000, calls);
