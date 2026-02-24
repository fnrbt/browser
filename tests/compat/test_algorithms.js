// Tier 1: Algorithm tests - sorting, searching, data structures, string ops
// Run: dotnet run --project js -- --run tests/compat/test_algorithms.js

var passed = 0;
var failed = 0;

function assert(cond, msg) {
  if (cond) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg);
  }
}

function assertEquals(actual, expected, msg) {
  if (actual === expected) {
    passed = passed + 1;
  } else {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (expected " + expected + ", got " + actual + ")");
  }
}

function assertArrayEquals(actual, expected, msg) {
  if (actual.length !== expected.length) {
    failed = failed + 1;
    console.log("FAIL: " + msg + " (length " + actual.length + " != " + expected.length + ")");
    return;
  }
  for (var i = 0; i < actual.length; i++) {
    if (actual[i] !== expected[i]) {
      failed = failed + 1;
      console.log("FAIL: " + msg + " (index " + i + ": " + actual[i] + " != " + expected[i] + ")");
      return;
    }
  }
  passed = passed + 1;
}

// === Bubble Sort ===
function bubbleSort(arr) {
  var a = arr.slice();
  var n = a.length;
  for (var i = 0; i < n; i++) {
    for (var j = 0; j < n - 1 - i; j++) {
      if (a[j] > a[j + 1]) {
        var tmp = a[j];
        a[j] = a[j + 1];
        a[j + 1] = tmp;
      }
    }
  }
  return a;
}

assertArrayEquals(bubbleSort([5, 3, 8, 1, 2]), [1, 2, 3, 5, 8], "bubble sort basic");
assertArrayEquals(bubbleSort([1]), [1], "bubble sort single");
assertArrayEquals(bubbleSort([]), [], "bubble sort empty");
assertArrayEquals(bubbleSort([3, 3, 1, 1, 2]), [1, 1, 2, 3, 3], "bubble sort duplicates");

// === Merge Sort ===
function mergeSort(arr) {
  if (arr.length <= 1) return arr;
  var mid = Math.floor(arr.length / 2);
  var left = mergeSort(arr.slice(0, mid));
  var right = mergeSort(arr.slice(mid));
  return merge(left, right);
}

function merge(a, b) {
  var result = [];
  var i = 0;
  var j = 0;
  while (i < a.length && j < b.length) {
    if (a[i] <= b[j]) {
      result.push(a[i]);
      i = i + 1;
    } else {
      result.push(b[j]);
      j = j + 1;
    }
  }
  while (i < a.length) {
    result.push(a[i]);
    i = i + 1;
  }
  while (j < b.length) {
    result.push(b[j]);
    j = j + 1;
  }
  return result;
}

assertArrayEquals(mergeSort([9, 4, 7, 2, 5, 1, 8, 3, 6]), [1, 2, 3, 4, 5, 6, 7, 8, 9], "merge sort");
assertArrayEquals(mergeSort([1, 2, 3]), [1, 2, 3], "merge sort already sorted");

// === Quicksort ===
function quickSort(arr) {
  if (arr.length <= 1) return arr;
  var pivot = arr[0];
  var left = [];
  var right = [];
  for (var i = 1; i < arr.length; i++) {
    if (arr[i] < pivot) {
      left.push(arr[i]);
    } else {
      right.push(arr[i]);
    }
  }
  return quickSort(left).concat([pivot]).concat(quickSort(right));
}

assertArrayEquals(quickSort([5, 3, 8, 1, 2, 7, 4, 6]), [1, 2, 3, 4, 5, 6, 7, 8], "quicksort");
assertArrayEquals(quickSort([10, 10, 5, 5]), [5, 5, 10, 10], "quicksort duplicates");

// === Binary Search ===
function binarySearch(arr, target) {
  var lo = 0;
  var hi = arr.length - 1;
  while (lo <= hi) {
    var mid = Math.floor((lo + hi) / 2);
    if (arr[mid] === target) return mid;
    if (arr[mid] < target) {
      lo = mid + 1;
    } else {
      hi = mid - 1;
    }
  }
  return -1;
}

var sorted = [1, 3, 5, 7, 9, 11, 13, 15, 17, 19];
assertEquals(binarySearch(sorted, 7), 3, "binary search found");
assertEquals(binarySearch(sorted, 1), 0, "binary search first");
assertEquals(binarySearch(sorted, 19), 9, "binary search last");
assertEquals(binarySearch(sorted, 6), -1, "binary search not found");
assertEquals(binarySearch([], 1), -1, "binary search empty");

// === Linked List ===
function createNode(value, next) {
  return { value: value, next: next };
}

function listFromArray(arr) {
  var head = null;
  for (var i = arr.length - 1; i >= 0; i--) {
    head = createNode(arr[i], head);
  }
  return head;
}

function listToArray(head) {
  var result = [];
  var current = head;
  while (current !== null) {
    result.push(current.value);
    current = current.next;
  }
  return result;
}

function listReverse(head) {
  var prev = null;
  var current = head;
  while (current !== null) {
    var next = current.next;
    current.next = prev;
    prev = current;
    current = next;
  }
  return prev;
}

function listLength(head) {
  var count = 0;
  var current = head;
  while (current !== null) {
    count = count + 1;
    current = current.next;
  }
  return count;
}

var list = listFromArray([1, 2, 3, 4, 5]);
assertArrayEquals(listToArray(list), [1, 2, 3, 4, 5], "linked list from/to array");
assertEquals(listLength(list), 5, "linked list length");
var reversed = listReverse(list);
assertArrayEquals(listToArray(reversed), [5, 4, 3, 2, 1], "linked list reverse");

// === Stack ===
function createStack() {
  return { items: [] };
}

function stackPush(stack, value) {
  stack.items.push(value);
}

function stackPop(stack) {
  return stack.items.pop();
}

function stackPeek(stack) {
  return stack.items[stack.items.length - 1];
}

function stackSize(stack) {
  return stack.items.length;
}

var stack = createStack();
stackPush(stack, 10);
stackPush(stack, 20);
stackPush(stack, 30);
assertEquals(stackSize(stack), 3, "stack size");
assertEquals(stackPeek(stack), 30, "stack peek");
assertEquals(stackPop(stack), 30, "stack pop 1");
assertEquals(stackPop(stack), 20, "stack pop 2");
assertEquals(stackSize(stack), 1, "stack size after pops");

// === Queue ===
function createQueue() {
  return { items: [] };
}

function queueEnqueue(queue, value) {
  queue.items.push(value);
}

function queueDequeue(queue) {
  return queue.items.shift();
}

function queueSize(queue) {
  return queue.items.length;
}

var queue = createQueue();
queueEnqueue(queue, "a");
queueEnqueue(queue, "b");
queueEnqueue(queue, "c");
assertEquals(queueSize(queue), 3, "queue size");
assertEquals(queueDequeue(queue), "a", "queue dequeue 1");
assertEquals(queueDequeue(queue), "b", "queue dequeue 2");
assertEquals(queueSize(queue), 1, "queue size after dequeues");

// === Palindrome check ===
function isPalindrome(s) {
  var lower = s.toLowerCase();
  var left = 0;
  var right = lower.length - 1;
  while (left < right) {
    if (lower[left] !== lower[right]) return false;
    left = left + 1;
    right = right - 1;
  }
  return true;
}

assert(isPalindrome("racecar"), "palindrome racecar");
assert(isPalindrome("abba"), "palindrome abba");
assert(isPalindrome("a"), "palindrome single char");
assert(!isPalindrome("hello"), "not palindrome hello");
assert(isPalindrome("Racecar"), "palindrome case insensitive");

// === Anagram detection ===
function isAnagram(a, b) {
  if (a.length !== b.length) return false;
  var countA = {};
  var countB = {};
  for (var i = 0; i < a.length; i++) {
    var ca = a[i].toLowerCase();
    var cb = b[i].toLowerCase();
    countA[ca] = (countA[ca] || 0) + 1;
    countB[cb] = (countB[cb] || 0) + 1;
  }
  var keys = Object.keys(countA);
  for (var j = 0; j < keys.length; j++) {
    if (countA[keys[j]] !== countB[keys[j]]) return false;
  }
  return true;
}

assert(isAnagram("listen", "silent"), "anagram listen/silent");
assert(isAnagram("Triangle", "Integral"), "anagram Triangle/Integral");
assert(!isAnagram("hello", "world"), "not anagram hello/world");
assert(!isAnagram("ab", "abc"), "not anagram different length");

// === Caesar cipher ===
function caesarEncrypt(text, shift) {
  var result = "";
  for (var i = 0; i < text.length; i++) {
    var code = text.charCodeAt(i);
    if (code >= 65 && code <= 90) {
      result = result + String.fromCharCode(((code - 65 + shift) % 26) + 65);
    } else if (code >= 97 && code <= 122) {
      result = result + String.fromCharCode(((code - 97 + shift) % 26) + 97);
    } else {
      result = result + text[i];
    }
  }
  return result;
}

function caesarDecrypt(text, shift) {
  return caesarEncrypt(text, 26 - shift);
}

assertEquals(caesarEncrypt("abc", 3), "def", "caesar encrypt abc");
assertEquals(caesarEncrypt("xyz", 3), "abc", "caesar encrypt wrap");
assertEquals(caesarEncrypt("Hello World", 13), "Uryyb Jbeyq", "caesar ROT13");
assertEquals(caesarDecrypt("def", 3), "abc", "caesar decrypt");
assertEquals(caesarDecrypt(caesarEncrypt("Test Message!", 7), 7), "Test Message!", "caesar roundtrip");

// === Simple hash map ===
function createHashMap() {
  return { buckets: {}, size: 0 };
}

function hmSet(map, key, value) {
  if (map.buckets[key] === undefined) {
    map.size = map.size + 1;
  }
  map.buckets[key] = value;
}

function hmGet(map, key) {
  return map.buckets[key];
}

function hmHas(map, key) {
  return map.buckets[key] !== undefined;
}

function hmDelete(map, key) {
  if (map.buckets[key] !== undefined) {
    delete map.buckets[key];
    map.size = map.size - 1;
    return true;
  }
  return false;
}

var hm = createHashMap();
hmSet(hm, "name", "Alice");
hmSet(hm, "age", 30);
hmSet(hm, "city", "NYC");
assertEquals(hm.size, 3, "hashmap size");
assertEquals(hmGet(hm, "name"), "Alice", "hashmap get name");
assertEquals(hmGet(hm, "age"), 30, "hashmap get age");
assert(hmHas(hm, "city"), "hashmap has city");
assert(!hmHas(hm, "country"), "hashmap not has country");
assert(hmDelete(hm, "city"), "hashmap delete city");
assertEquals(hm.size, 2, "hashmap size after delete");
assert(!hmHas(hm, "city"), "hashmap city gone");

// === GCD and LCM ===
function gcd(a, b) {
  while (b !== 0) {
    var t = b;
    b = a % b;
    a = t;
  }
  return a;
}

function lcm(a, b) {
  return (a / gcd(a, b)) * b;
}

assertEquals(gcd(12, 8), 4, "gcd(12,8)");
assertEquals(gcd(17, 13), 1, "gcd primes");
assertEquals(gcd(100, 75), 25, "gcd(100,75)");
assertEquals(lcm(4, 6), 12, "lcm(4,6)");
assertEquals(lcm(3, 7), 21, "lcm(3,7)");

// === Matrix operations ===
function matMul(a, b) {
  var rows = a.length;
  var cols = b[0].length;
  var n = b.length;
  var result = [];
  for (var i = 0; i < rows; i++) {
    result.push([]);
    for (var j = 0; j < cols; j++) {
      var sum = 0;
      for (var k = 0; k < n; k++) {
        sum = sum + a[i][k] * b[k][j];
      }
      result[i].push(sum);
    }
  }
  return result;
}

var ma = [[1, 2], [3, 4]];
var mb = [[5, 6], [7, 8]];
var mc = matMul(ma, mb);
assertEquals(mc[0][0], 19, "matrix mul [0][0]");
assertEquals(mc[0][1], 22, "matrix mul [0][1]");
assertEquals(mc[1][0], 43, "matrix mul [1][0]");
assertEquals(mc[1][1], 50, "matrix mul [1][1]");

// Identity matrix multiply
var ident = [[1, 0], [0, 1]];
var mr = matMul(ma, ident);
assertEquals(mr[0][0], 1, "identity mul [0][0]");
assertEquals(mr[1][1], 4, "identity mul [1][1]");

// === FizzBuzz via array ===
function fizzBuzz(n) {
  var result = [];
  for (var i = 1; i <= n; i++) {
    if (i % 15 === 0) {
      result.push("FizzBuzz");
    } else if (i % 3 === 0) {
      result.push("Fizz");
    } else if (i % 5 === 0) {
      result.push("Buzz");
    } else {
      result.push(i);
    }
  }
  return result;
}

var fb = fizzBuzz(15);
assertEquals(fb[0], 1, "fizzbuzz 1");
assertEquals(fb[2], "Fizz", "fizzbuzz 3");
assertEquals(fb[4], "Buzz", "fizzbuzz 5");
assertEquals(fb[14], "FizzBuzz", "fizzbuzz 15");
assertEquals(fb.length, 15, "fizzbuzz length");

// === Two sum (find indices of two numbers that add to target) ===
function twoSum(nums, target) {
  var map = {};
  for (var i = 0; i < nums.length; i++) {
    var complement = target - nums[i];
    if (map[complement] !== undefined) {
      return [map[complement], i];
    }
    map[nums[i]] = i;
  }
  return null;
}

var ts = twoSum([2, 7, 11, 15], 9);
assertEquals(ts[0], 0, "twoSum index 0");
assertEquals(ts[1], 1, "twoSum index 1");
var ts2 = twoSum([3, 2, 4], 6);
assertEquals(ts2[0], 1, "twoSum2 index 0");
assertEquals(ts2[1], 2, "twoSum2 index 1");
assertEquals(twoSum([1, 2, 3], 100), null, "twoSum not found");

// === Run-length encoding ===
function rleEncode(s) {
  if (s.length === 0) return "";
  var result = "";
  var count = 1;
  for (var i = 1; i < s.length; i++) {
    if (s[i] === s[i - 1]) {
      count = count + 1;
    } else {
      result = result + count + s[i - 1];
      count = 1;
    }
  }
  result = result + count + s[s.length - 1];
  return result;
}

assertEquals(rleEncode("aaabbc"), "3a2b1c", "RLE encode");
assertEquals(rleEncode("aaa"), "3a", "RLE single run");
assertEquals(rleEncode("abc"), "1a1b1c", "RLE no runs");
assertEquals(rleEncode(""), "", "RLE empty");

console.log("Results: " + passed + "/" + (passed + failed) + " passed");
