// Simplified: does let inside IIFE shadow const from outer scope?

function outer(t) {
  const{arr:n}=t,s=[];

  console.log("outer: typeof n=" + typeof n + " n.length=" + n.length);

  // IIFE with let n shadowing const n
  !function() {
    let n = 0;
    console.log("iife: n=" + n + " typeof n=" + typeof n);
    n++;
    console.log("iife after++: n=" + n);
  }();

  console.log("after iife: typeof n=" + typeof n + " n.length=" + n.length);
  if (typeof n !== "object") {
    console.log("BUG: n is not an array anymore! It's " + typeof n + " = " + n);
  }
}

outer({ arr: [1, 2, 3] });
console.log("DONE");
