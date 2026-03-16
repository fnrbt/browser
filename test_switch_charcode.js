// Vue's template parser uses switch on charCodeAt extensively
var s = "<p>hello</p><p>world</p>";

function parseStep(src, pos) {
    if (pos >= src.length) return "EOF";
    switch (src.charCodeAt(pos)) {
        case 60: // '<'
            if (pos + 1 < src.length && src.charCodeAt(pos + 1) === 47) return "CLOSE_TAG";
            return "OPEN_TAG";
        case 62: // '>'
            return "TAG_END";
        case 123: // '{'
            if (pos + 1 < src.length && src.charCodeAt(pos + 1) === 123) return "INTERP_START";
            return "TEXT";
        default:
            return "TEXT";
    }
}

var pos = 0;
var results = [];
while (pos < s.length) {
    var type = parseStep(s, pos);
    results.push(pos + ":" + type + ":" + s[pos]);
    pos++;
}
console.log(results.join(", "));

// Test that a complex switch works
function classify(code) {
    switch (true) {
        case code >= 65 && code <= 90: return "UPPER";
        case code >= 97 && code <= 122: return "LOWER";
        case code >= 48 && code <= 57: return "DIGIT";
        case code === 60: return "LT";
        case code === 62: return "GT";
        case code === 47: return "SLASH";
        default: return "OTHER";
    }
}

console.log("classify 60:", classify(60)); // LT
console.log("classify 62:", classify(62)); // GT
console.log("classify 65:", classify(65)); // UPPER
console.log("PASS");
