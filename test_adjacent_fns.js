// Reproduce: two adjacent functions, IIFE inside one calls the wrong one
// Mimics the Vue Ta/wa pattern

function Ta(e, t) {
  console.log("Ta called with " + e);
  wa(e, t);
}

function wa(e, t) {
  console.log("wa called with " + e);
  if (e > 0) {
    // IIFE that calls wa recursively
    !function(e, t) {
      wa(e - 1, t);
    }(e, t);
  }
}

Ta(3, {});
console.log("DONE");
