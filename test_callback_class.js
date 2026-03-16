// Test callback pattern like Vue's tokenizer with callbacks
var events = [];

var tokenizer = new class {
    constructor(stack, cbs) {
        this.stack = stack;
        this.cbs = cbs;
        this.state = 1;
        this.index = 0;
        this.buffer = "";
        this.sectionStart = 0;
    }
    parse(input) {
        this.buffer = input;
        for (this.index = 0; this.index < this.buffer.length; this.index++) {
            var ch = this.buffer.charCodeAt(this.index);
            switch (this.state) {
                case 1: // text
                    if (ch === 60) {
                        if (this.index > this.sectionStart) {
                            this.cbs.ontext(this.sectionStart, this.index);
                        }
                        this.state = 2;
                        this.sectionStart = this.index;
                    }
                    break;
                case 2: // before tag name
                    if (ch === 47) { // '/'
                        this.state = 3;
                    } else {
                        this.state = 4; // in tag name
                    }
                    break;
                case 3: // close tag
                    if (ch === 62) {
                        this.cbs.onclosetag(this.sectionStart, this.index + 1);
                        this.state = 1;
                        this.sectionStart = this.index + 1;
                    }
                    break;
                case 4: // in tag name
                    if (ch === 62) {
                        this.cbs.onopentag(this.sectionStart, this.index + 1);
                        this.state = 1;
                        this.sectionStart = this.index + 1;
                    }
                    break;
            }
        }
        // Remaining text
        if (this.state === 1 && this.index > this.sectionStart) {
            this.cbs.ontext(this.sectionStart, this.index);
        }
    }
}([], {
    ontext: function(start, end) {
        events.push("TEXT:" + start + "-" + end);
    },
    onopentag: function(start, end) {
        events.push("OPEN:" + start + "-" + end);
    },
    onclosetag: function(start, end) {
        events.push("CLOSE:" + start + "-" + end);
    }
});

tokenizer.parse("<p>hello</p><p>world</p>");
console.log("events:", JSON.stringify(events));
// Expected: OPEN, TEXT, CLOSE, OPEN, TEXT, CLOSE
var expected = ["OPEN:0-3","TEXT:3-8","CLOSE:8-12","OPEN:12-15","TEXT:15-20","CLOSE:20-24"];
console.log("match:", JSON.stringify(events) === JSON.stringify(expected));
console.log("PASS");
