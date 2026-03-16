// Test var hoisting with assignment before declaration
q1 = 42;
var q1;
console.log("q1: " + q1);  // Should be 42

// In a function
function test() {
    q2 = "hello";
    var q2;
    console.log("q2: " + q2);  // Should be "hello"
}
test();

// With typeof condition
function test2() {
    typeof Date == "function" ? (q3 = Date) : (q3 = null);
    var q3;
    console.log("q3 type: " + typeof q3);  // Should be "function"
}
test2();

// Multiple vars in one declaration
function test3() {
    q4 = 1;
    q5 = 2;
    var q4, q5;
    console.log("q4: " + q4 + " q5: " + q5);  // Should be 1 2
}
test3();

console.log("PASS");
