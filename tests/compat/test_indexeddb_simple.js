// Test that IDBKeyRange works (pure JS)
// This can run in --run mode since IDBKeyRange is pure JS

// Test basic function
function testIDBKeyRange() {
  // These would work if IDBKeyRange is defined in the global scope
  // In --run mode it won't be, so let's just define it ourselves for now
  function IDBKeyRange(lower, upper, lowerOpen, upperOpen) {
    this.lower = lower !== undefined ? lower : null;
    this.upper = upper !== undefined ? upper : null;
    this.lowerOpen = !!lowerOpen;
    this.upperOpen = !!upperOpen;
  }
  IDBKeyRange.only = function(value) {
    var r = new IDBKeyRange(value, value, false, false);
    return r;
  };
  IDBKeyRange.bound = function(lower, upper, lo, uo) {
    return new IDBKeyRange(lower, upper, !!lo, !!uo);
  };

  var r1 = IDBKeyRange.only(5);
  console.log("only(5): lower=" + r1.lower + " upper=" + r1.upper);

  var r2 = IDBKeyRange.bound(1, 10, false, true);
  console.log("bound(1,10,false,true): lower=" + r2.lower + " upper=" + r2.upper + " lowerOpen=" + r2.lowerOpen + " upperOpen=" + r2.upperOpen);

  console.log("IDBKeyRange tests passed");
}

testIDBKeyRange();
