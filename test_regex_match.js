// Test regex patterns Vue's template parser uses
var template = "<p>hello</p><p>world</p>";

// Match opening tags
var openTag = /^<([a-z][^\t\r\n\f />]*)/i;
var m1 = template.match(openTag);
console.log("open tag match:", m1 ? m1[0] : "null", m1 ? m1[1] : "null");

// After advancing past first tag
var rest = template.slice(3); // "hello</p><p>world</p>"
console.log("rest:", rest);
var m2 = rest.match(openTag);
console.log("open tag in rest:", m2); // should be null (starts with text)

// Find closing tag
var closeTag = /^<\/([a-z][^\t\r\n\f />]*)/i;
var rest2 = "</p><p>world</p>";
var m3 = rest2.match(closeTag);
console.log("close tag:", m3 ? m3[0] : "null", m3 ? m3[1] : "null");

// After closing tag, find next open tag
var rest3 = "<p>world</p>";
var m4 = rest3.match(openTag);
console.log("next open:", m4 ? m4[0] : "null", m4 ? m4[1] : "null");

// Test if indexOf works correctly with regex
var text = "hello{{a}}world";
var openDelim = text.indexOf("{{");
console.log("{{ at:", openDelim);
var closeDelim = text.indexOf("}}", openDelim);
console.log("}} at:", closeDelim);
var content = text.slice(openDelim + 2, closeDelim);
console.log("content:", content);

console.log("PASS");
