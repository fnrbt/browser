// Test String.raw
console.log("test 1: " + String.raw`hello\nworld`);  // hello\nworld (literal backslash-n)
console.log("test 2: " + String.raw`\t\r\n`);  // \t\r\n
console.log("test 3: " + String.raw`a${1+2}b`);  // a3b
console.log("test 4: " + String.raw`\u0041`);  // \u0041 (not A)
console.log("done");
