// Test class method 'this' binding - Vue's tokenizer uses this extensively
var Tokenizer = class {
    constructor() {
        this.state = 1;
        this.index = 0;
        this.buffer = "";
        this.results = [];
    }
    parse(input) {
        this.buffer = input;
        this.index = 0;
        while (this.index < this.buffer.length) {
            var ch = this.buffer.charCodeAt(this.index);
            switch (this.state) {
                case 1: this.stateText(ch); break;
                case 2: this.stateTag(ch); break;
                case 3: this.stateCloseTag(ch); break;
            }
            this.index++;
        }
    }
    stateText(ch) {
        if (ch === 60) { // '<'
            this.state = 2;
        }
    }
    stateTag(ch) {
        if (ch === 47) { // '/'
            this.state = 3;
        } else if (ch === 62) { // '>'
            this.results.push("OPEN");
            this.state = 1;
        }
    }
    stateCloseTag(ch) {
        if (ch === 62) { // '>'
            this.results.push("CLOSE");
            this.state = 1;
        }
    }
};

var tok = new Tokenizer();
tok.parse("<p></p><p></p>");
console.log("results:", JSON.stringify(tok.results));
console.log("expected:", JSON.stringify(["OPEN", "CLOSE", "OPEN", "CLOSE"]));
console.log("match:", JSON.stringify(tok.results) === JSON.stringify(["OPEN", "CLOSE", "OPEN", "CLOSE"]));

console.log("PASS");
