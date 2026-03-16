// Test: IIFE pattern used in Vue's finishComponentSetup

// Test 1: basic IIFE
var result1 = !function() { return false; }();
console.log("iife1: " + result1);  // !false = true

// Test 2: IIFE with args
var result2 = !function(x) { return x; }(42);
console.log("iife2: " + result2);  // !42 = false

// Test 3: IIFE with let scoping (Vue pattern)
function iP(e) {
  let r = e.type;
  {
    let t = "cleanup";
    try {
      !function(e) {
        let t = e.type;
        console.log("iife3 inner t=" + typeof t);
        console.log("iife3 t.render=" + typeof t.render);
        var bc = t.beforeCreate;
        console.log("iife3 bc=" + bc);
      }(e);
    } finally {
      console.log("iife3 finally t=" + t);  // should be "cleanup"
    }
  }
}
iP({ type: { render: function(){}, beforeCreate: "yes" } });

// Test 4: IIFE with destructuring inside
function test4(e) {
  {
    let t = "outer";
    try {
      !function(inner) {
        let t = inner.opts;
        console.log("test4 t=" + typeof t + " keys=" + Object.keys(t).join(","));
        let {data: i, methods: s} = t;
        console.log("test4 data=" + typeof i + " methods=" + typeof s);
      }({ opts: { data: function(){return {}}, methods: null } });
    } finally {
      console.log("test4 finally t=" + t);
    }
  }
}
test4({});

// Test 5: Comma operator in statements (Vue pattern)
function test5() {
  var ru = true;
  var t = { beforeCreate: "hook" };
  ru = false, t.beforeCreate && console.log("test5 bc=" + t.beforeCreate);
  console.log("test5 ru=" + ru);
}
test5();

// Test 6: Most exact reproduction of iP's applyOptions
function mockRh(e) {
  return e.type;  // Simple: just return the type
}

function test6(e) {
  let r = e.type;
  if (!e.render) {
    e.render = r.render || function(){};
  }
  {
    var cleanup = function() { console.log("test6 cleanup"); };
    try {
      !function(e) {
        let t = mockRh(e), n = "proxy", r = {};
        console.log("test6 t=" + typeof t);
        console.log("test6 t.beforeCreate=" + t.beforeCreate);

        // Destructuring from t
        let {data: i, computed: l, methods: s} = t;
        console.log("test6 data=" + typeof i);
      }(e);
    } finally {
      cleanup();
    }
  }
}
test6({ type: { render: function(){}, beforeCreate: null, data: function(){ return {}; }, computed: null, methods: null } });
