// Minimal repro: does destructuring + comma array literal alias?
// Pattern from Vue: const{nodeTransforms:n}=t,s=[]

var t = { nodeTransforms: [1, 2, 3] };

function test1() {
  const{nodeTransforms:n}=t,s=[];
  s.push(10);
  s.push(20);
  s.push(30);
  console.log("n.length=" + n.length + " s.length=" + s.length);
  console.log("n=" + n.join(",") + " s=" + s.join(","));
  if (n.length !== 3) console.log("BUG: n was corrupted by s.push!");
  if (s.length !== 3) console.log("BUG: s has wrong length!");
}

test1();

// Test 2: same pattern but with more complex objects
function test2() {
  var ctx = { nodeTransforms: ["a", "b", "c", "d", "e"] };
  const{nodeTransforms:n}=ctx,s=[];
  for (var i = 0; i < n.length; i++) {
    s.push("exit_" + n[i]);
  }
  console.log("test2 n.length=" + n.length + " s.length=" + s.length);
  if (n.length !== 5) console.log("BUG test2: n corrupted! expected 5 got " + n.length);
}

test2();

// Test 3: nested function calls that push
function test3() {
  var ctx = { nodeTransforms: [function(){return "x"}, function(){return null}, function(){return "y"}] };
  const{nodeTransforms:n}=ctx,s=[];
  for (var i = 0; i < n.length; i++) {
    var result = n[i]();
    if (result) {
      s.push(result);
    }
  }
  console.log("test3 n.length=" + n.length + " s.length=" + s.length);
  if (n.length !== 3) console.log("BUG test3: n corrupted!");
}

test3();

// Test 4: the EXACT Vue pattern - transforms return functions, push to exitFns
function test4() {
  var transforms = [];
  for (var i = 0; i < 10; i++) {
    transforms.push(function(node) {
      if (node.type === 0) return function() { /* exit */ };
      return undefined;
    });
  }
  var ctx = { nodeTransforms: transforms };

  const{nodeTransforms:n}=ctx,s=[];
  var node = { type: 0 };

  for (let r = 0; r < n.length; r++) {
    const o = n[r](node);
    if (o) {
      if (Array.isArray(o)) {
        s.push.apply(s, o);
      } else {
        s.push(o);
      }
    }
  }
  console.log("test4 n.length=" + n.length + " s.length=" + s.length);
  if (n.length !== 10) console.log("BUG test4: n corrupted! expected 10 got " + n.length);
  if (s.length !== 10) console.log("BUG test4: s wrong! expected 10 got " + s.length);
}

test4();

console.log("DONE");
