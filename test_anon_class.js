// Test anonymous class instantiation (Vue uses this for Tokenizer)
var obj = new class {
    constructor(stack) {
        this.stack = stack;
        this.state = 1;
        this.buffer = "";
        this.index = 0;
    }
    getState() { return this.state; }
    advance() { this.index++; }
    getPos(i) {
        return { offset: i, line: 1, column: i + 1 };
    }
}([]);

console.log("state:", obj.state);
console.log("getState:", obj.getState());
obj.advance();
console.log("index after advance:", obj.index);
obj.stack.push("a");
console.log("stack:", obj.stack.length, obj.stack[0]);
var pos = obj.getPos(5);
console.log("pos:", pos.offset, pos.line, pos.column);

console.log("PASS");
