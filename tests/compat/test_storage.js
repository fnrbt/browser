// Test localStorage and sessionStorage
var passed = 0;
var failed = 0;

function assert(condition, msg) {
  if (condition) { passed++; console.log("PASS: " + msg); }
  else { failed++; console.log("FAIL: " + msg); }
}

// localStorage basic operations
if (typeof localStorage !== 'undefined') {
  localStorage.clear();

  // setItem / getItem
  localStorage.setItem("key1", "value1");
  assert(localStorage.getItem("key1") === "value1", "localStorage.getItem returns stored value");

  // Overwrite
  localStorage.setItem("key1", "updated");
  assert(localStorage.getItem("key1") === "updated", "localStorage.setItem overwrites existing");

  // Non-existent key
  assert(localStorage.getItem("nosuchkey") === null, "localStorage.getItem returns null for missing key");

  // removeItem
  localStorage.setItem("key2", "val2");
  localStorage.removeItem("key2");
  assert(localStorage.getItem("key2") === null, "localStorage.removeItem removes key");

  // length
  localStorage.clear();
  localStorage.setItem("a", "1");
  localStorage.setItem("b", "2");
  localStorage.setItem("c", "3");
  assert(localStorage.length === 3, "localStorage.length reports correct count");

  // key()
  var k0 = localStorage.key(0);
  assert(k0 !== null, "localStorage.key(0) returns a key");

  // clear
  localStorage.clear();
  assert(localStorage.length === 0, "localStorage.clear empties storage");
  assert(localStorage.getItem("a") === null, "localStorage.clear removes all items");
} else {
  console.log("localStorage not available, skipping");
}

// sessionStorage basic operations
if (typeof sessionStorage !== 'undefined') {
  sessionStorage.clear();

  sessionStorage.setItem("sk1", "sv1");
  assert(sessionStorage.getItem("sk1") === "sv1", "sessionStorage.getItem returns stored value");

  sessionStorage.removeItem("sk1");
  assert(sessionStorage.getItem("sk1") === null, "sessionStorage.removeItem removes key");

  sessionStorage.setItem("x", "1");
  sessionStorage.setItem("y", "2");
  assert(sessionStorage.length === 2, "sessionStorage.length reports correct count");

  sessionStorage.clear();
  assert(sessionStorage.length === 0, "sessionStorage.clear empties storage");
} else {
  console.log("sessionStorage not available, skipping");
}

console.log("--- Results: " + passed + " passed, " + failed + " failed ---");
