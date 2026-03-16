// Simulate Vue's tokenizer with callbacks
var ancestors = [];
var root = { type: 0, tag: "root", children: [] };
var currentNode = null;

function pushToParent(node) {
    var parent = ancestors[0] || root;
    parent.children.push(node);
}

var tokenizer = new class {
    constructor(stack, cbs) {
        this.stack = stack;
        this.cbs = cbs;
        this.state = 1;
        this.index = 0;
    }
    parse(src) {
        for (this.index = 0; this.index < src.length; this.index++) {
            var ch = src.charCodeAt(this.index);
            if (this.state === 1) {
                // Text mode
                if (ch === 60) { // '<'
                    this.state = 2;
                }
            } else if (this.state === 2) {
                // After <
                if (ch === 47) { // '/'
                    this.state = 3; // close tag
                } else {
                    // Open tag - find tag name
                    var start = this.index;
                    while (this.index < src.length && src.charCodeAt(this.index) !== 62) this.index++;
                    var tagName = src.slice(start, this.index);
                    this.cbs.onopentag(tagName);
                    this.state = 1;
                }
            } else if (this.state === 3) {
                // Close tag
                var start = this.index;
                while (this.index < src.length && src.charCodeAt(this.index) !== 62) this.index++;
                var tagName = src.slice(start, this.index);
                this.cbs.onclosetag(tagName);
                this.state = 1;
            }
        }
    }
}(ancestors, {
    onopentag: function(tag) {
        currentNode = { type: 1, tag: tag, children: [] };
        pushToParent(currentNode);
        ancestors.unshift(currentNode);
    },
    onclosetag: function(tag) {
        ancestors.shift();
    }
});

tokenizer.parse("<p></p><p></p>");

console.log("root children:", root.children.length);
for (var i = 0; i < root.children.length; i++) {
    var c = root.children[i];
    console.log("child[" + i + "]:", c === undefined ? "UNDEF" : c.tag);
}
console.log("PASS");
