// Test string operations Vue's parser uses
var template = "<p>hello</p><p>world</p>";

// indexOf
console.log("indexOf '<':", template.indexOf('<'));
console.log("indexOf '<' from 3:", template.indexOf('<', 3));
console.log("indexOf '<' from 12:", template.indexOf('<', 12));
console.log("indexOf '</' from 3:", template.indexOf('</', 3));

// slice
console.log("slice 0,3:", template.slice(0, 3));
console.log("slice 3,8:", template.slice(3, 8));
console.log("slice 12:", template.slice(12));

// startsWith
console.log("startsWith '<p':", template.startsWith('<p'));
console.log("slice(12).startsWith '<p':", template.slice(12).startsWith('<p'));

// charCodeAt
console.log("charCodeAt(0):", template.charCodeAt(0));
console.log("charCodeAt(1):", template.charCodeAt(1));

// Test advancing through template like Vue does
var s = template;
var i = 0;
while (i < s.length) {
    var next = s.indexOf('<', i);
    if (next === -1) break;
    if (next > i) {
        console.log("text from", i, "to", next, ":", s.slice(i, next));
    }
    var close = s.indexOf('>', next);
    console.log("tag from", next, "to", close+1, ":", s.slice(next, close + 1));
    i = close + 1;
}
console.log("remaining text:", s.slice(i));
console.log("PASS");
