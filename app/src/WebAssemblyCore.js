(function () {
    "use strict";
    var makeObject = Object.create;
    var setPrototype = Object.setPrototypeOf;
    var freeze = Object.freeze;
    var NativeArray = Array;
    var multiply32 = Math.imul;
    var leadingZeros32 = Math.clz32;
    var fromCharCode = String.fromCharCode;
    function vector(length) {
        return setPrototype(new NativeArray(length || 0), null);
    }

    var MAX_BYTES = 1048576;
    var MAX_TYPES = 256;
    var MAX_FUNCTIONS = 256;
    var MAX_PARAMS = 64;
    var MAX_LOCALS = 1024;
    var MAX_STACK = 1024;
    var MAX_INSTRUCTIONS = 65536;
    var MAX_NAME_BYTES = 256;
    var MAX_CALL_DEPTH = 32;
    var MAX_FUEL = 100000;
    var MAX_EXPORT_NAME_BYTES = 16384;

    function invalid(message) { throw new Error("invalid WebAssembly module: " + message); }

    function reader(bytes, start, end) {
        return { bytes: bytes, pos: start, end: end };
    }

    function byte(r) {
        if (r.pos >= r.end) invalid("unexpected end of input");
        return r.bytes[r.pos++];
    }

    function unsigned(r) {
        var value = 0;
        var factor = 1;
        for (var i = 0; i < 5; i++) {
            var part = byte(r);
            if (i === 4 && (part & 0x70) !== 0) invalid("u32 LEB overflow");
            value += (part & 127) * factor;
            if ((part & 128) === 0) return value;
            factor *= 128;
        }
        invalid("u32 LEB too long");
    }

    function signed(r) {
        var value = 0;
        var factor = 1;
        for (var i = 0; i < 5; i++) {
            var part = byte(r);
            if (i === 4 && (part & 128 || (part & 0x78) !== 0 && (part & 0x78) !== 0x78))
                invalid("i32 LEB overflow");
            value += (part & 127) * factor;
            if ((part & 128) === 0) {
                if (part & 64) value -= factor * 128;
                return value | 0;
            }
            factor *= 128;
        }
        invalid("i32 LEB too long");
    }

    function count(r, maximum, label) {
        var n = unsigned(r);
        if (n > maximum) invalid(label + " limit exceeded");
        return n;
    }

    function name(r) {
        var length = count(r, MAX_NAME_BYTES, "name length");
        if (length > r.end - r.pos) invalid("truncated name");
        var end = r.pos + length;
        var result = "";
        while (r.pos < end) {
            var first = byte(r);
            var code;
            if (first < 128) code = first;
            else {
                var needed = first >= 194 && first <= 223 ? 1 : first >= 224 && first <= 239 ? 2 : first >= 240 && first <= 244 ? 3 : -1;
                if (needed < 0 || needed > end - r.pos) invalid("invalid UTF-8 name");
                code = first & (needed === 1 ? 31 : needed === 2 ? 15 : 7);
                for (var i = 0; i < needed; i++) {
                    var next = byte(r);
                    if ((next & 192) !== 128) invalid("invalid UTF-8 name");
                    code = code * 64 + (next & 63);
                }
                if (code < (needed === 1 ? 128 : needed === 2 ? 2048 : 65536) ||
                    code >= 55296 && code <= 57343 || code > 1114111) invalid("invalid UTF-8 name");
            }
            if (code <= 65535) result += fromCharCode(code);
            else {
                code -= 65536;
                result += fromCharCode(55296 + (code >> 10), 56320 + (code & 1023));
            }
        }
        return result;
    }

    function valueType(r) {
        if (byte(r) !== 127) invalid("only i32 value type is supported");
    }

    function sectionEnd(r) {
        if (r.pos !== r.end) invalid("trailing bytes in section or function");
    }

    function decodeBody(r, type, types, functionTypes, budget) {
        var localGroups = count(r, MAX_LOCALS, "local declarations");
        var locals = type.params;
        for (var group = 0; group < localGroups; group++) {
            var n = unsigned(r);
            valueType(r);
            if (n > MAX_LOCALS - locals) invalid("locals limit exceeded");
            locals += n;
        }
        var stack = 0;
        var peak = 0;
        var code = vector();
        var calls = vector();
        while (true) {
            if (r.pos >= r.end) invalid("missing function end");
            if (++budget.count > MAX_INSTRUCTIONS) invalid("instruction limit exceeded");
            var op = byte(r);
            if (op === 11) break;
            var argument = 0;
            if (op === 32 || op === 33 || op === 34) {
                argument = unsigned(r);
                if (argument >= locals) invalid("local index out of range");
                if (op !== 32 && stack < 1) invalid("operand stack underflow");
                if (op === 32) stack++;
                if (op === 33) stack--;
            } else if (op === 65) {
                argument = signed(r);
                stack++;
            } else if (op === 16) {
                argument = unsigned(r);
                if (argument >= functionTypes.length) invalid("function index out of range");
                var target = types[functionTypes[argument]];
                if (stack < target.params) invalid("call operand stack underflow");
                stack += target.result - target.params;
                calls[calls.length] = argument;
            } else if (op === 1) {
                // nop
            } else if (op === 26 || op === 69 || op >= 103 && op <= 105) {
                if (stack < 1) invalid("operand stack underflow");
                if (op === 26) stack--;
            } else if (op >= 70 && op <= 79 || op >= 106 && op <= 120) {
                if (stack < 2) invalid("operand stack underflow");
                stack--;
            } else {
                invalid("unsupported opcode 0x" + op.toString(16));
            }
            if (stack > MAX_STACK) invalid("operand stack limit exceeded");
            if (stack > peak) peak = stack;
            code[code.length] = op;
            code[code.length] = argument;
        }
        if (stack !== type.result) invalid("function result stack does not match its type");
        sectionEnd(r);
        return { locals: locals, stack: peak, code: code, calls: calls };
    }

    function compile(bytes) {
        if (!bytes || typeof bytes.length !== "number" || bytes.length < 8 || bytes.length > MAX_BYTES || bytes.length !== (bytes.length >>> 0))
            invalid("byte length is invalid or exceeds 1 MiB");
        var r = reader(bytes, 0, bytes.length);
        if (byte(r) !== 0 || byte(r) !== 97 || byte(r) !== 115 || byte(r) !== 109 ||
            byte(r) !== 1 || byte(r) !== 0 || byte(r) !== 0 || byte(r) !== 0)
            invalid("bad magic or version");
        var types = vector();
        var functionTypes = vector();
        var bodies = vector();
        var exports = vector();
        var exportNames = makeObject(null);
        var lastSection = 0;
        var budget = { count: 0, exportNameBytes: 0 };
        while (r.pos < r.end) {
            var id = byte(r);
            var length = unsigned(r);
            if (length > r.end - r.pos) invalid("section extends past input");
            var part = reader(bytes, r.pos, r.pos + length);
            r.pos += length;
            if (id === 0) {
                name(part);
                continue;
            }
            if (id <= lastSection) invalid("duplicate or out-of-order section");
            lastSection = id;
            if (id === 1) {
                var nTypes = count(part, MAX_TYPES, "type count");
                for (var t = 0; t < nTypes; t++) {
                    if (byte(part) !== 96) invalid("unsupported function type");
                    var params = count(part, MAX_PARAMS, "parameter count");
                    for (var p = 0; p < params; p++) valueType(part);
                    var results = count(part, 1, "result count");
                    for (var v = 0; v < results; v++) valueType(part);
                    types[types.length] = { params: params, result: results };
                }
            } else if (id === 3) {
                var nFunctions = count(part, MAX_FUNCTIONS, "function count");
                for (var f = 0; f < nFunctions; f++) {
                    var typeIndex = unsigned(part);
                    if (typeIndex >= types.length) invalid("function type index out of range");
                    functionTypes[functionTypes.length] = typeIndex;
                }
            } else if (id === 7) {
                var nExports = count(part, MAX_FUNCTIONS, "export count");
                for (var e = 0; e < nExports; e++) {
                    var exportName = name(part);
                    budget.exportNameBytes += exportName.length * 2;
                    if (budget.exportNameBytes > MAX_EXPORT_NAME_BYTES) invalid("export names limit exceeded");
                    if (exportNames[exportName] === true) invalid("duplicate export name");
                    exportNames[exportName] = true;
                    if (byte(part) !== 0) invalid("only function exports are supported");
                    var index = unsigned(part);
                    if (index >= functionTypes.length) invalid("export function index out of range");
                    exports[exports.length] = { name: exportName, kind: "function", index: index };
                }
            } else if (id === 10) {
                var nBodies = count(part, MAX_FUNCTIONS, "code count");
                if (nBodies !== functionTypes.length) invalid("function and code counts differ");
                for (var b = 0; b < nBodies; b++) {
                    var bodySize = unsigned(part);
                    if (bodySize > part.end - part.pos) invalid("function body extends past code section");
                    var body = reader(bytes, part.pos, part.pos + bodySize);
                    part.pos += bodySize;
                    bodies[bodies.length] = decodeBody(body, types[functionTypes[b]], types, functionTypes, budget);
                }
            } else {
                invalid("unsupported section " + id);
            }
            sectionEnd(part);
        }
        if (bodies.length !== functionTypes.length) invalid("missing code section");
        // Validate every function, including ones that are not exported.
        var marks = vector();
        var longest = vector();
        function visit(index) {
            if (marks[index] === 1) invalid("recursive direct call");
            if (marks[index] === 2) return longest[index];
            marks[index] = 1;
            var calls = bodies[index].calls;
            var depth = 1;
            for (var i = 0; i < calls.length; i++) {
                var childDepth = 1 + visit(calls[i]);
                if (childDepth > MAX_CALL_DEPTH) invalid("call depth limit exceeded");
                if (childDepth > depth) depth = childDepth;
            }
            marks[index] = 2;
            longest[index] = depth;
            return depth;
        }
        for (var fn = 0; fn < bodies.length; fn++) visit(fn);
        return { types: types, functionTypes: functionTypes, bodies: bodies, exports: exports, imports: vector(), instructions: budget.count };
    }

    function instantiate(module, trap) {
        var exports = makeObject(null);
        function execute(index, args, state, depth) {
            if (depth > MAX_CALL_DEPTH) return trap("call depth exhausted");
            var body = module.bodies[index];
            var type = module.types[module.functionTypes[index]];
            if (state.fuel < body.locals + body.stack) return trap("execution fuel exhausted");
            state.fuel -= body.locals + body.stack;
            var locals = vector(body.locals);
            var stack = vector(body.stack);
            var i, sp = 0;
            for (i = 0; i < type.params; i++) locals[i] = i < args.length ? args[i] | 0 : 0;
            for (; i < body.locals; i++) locals[i] = 0;
            var code = body.code;
            for (var pc = 0; pc < code.length; pc += 2) {
                if (--state.fuel < 0) return trap("execution fuel exhausted");
                var op = code[pc], arg = code[pc + 1], a, b;
                if (op === 32) stack[sp++] = locals[arg];
                else if (op === 33) locals[arg] = stack[--sp];
                else if (op === 34) locals[arg] = stack[sp - 1];
                else if (op === 65) stack[sp++] = arg;
                else if (op === 1) { /* nop */ }
                else if (op === 26) sp--;
                else if (op === 69) stack[sp - 1] = stack[sp - 1] === 0 ? 1 : 0;
                else if (op === 103) stack[sp - 1] = leadingZeros32(stack[sp - 1]);
                else if (op === 104) {
                    a = stack[sp - 1];
                    b = 32;
                    if (a !== 0) {
                        b = 0;
                        while ((a & 1) === 0) { b++; a >>>= 1; }
                    }
                    stack[sp - 1] = b;
                } else if (op === 105) {
                    a = stack[sp - 1];
                    a = a - ((a >>> 1) & 1431655765);
                    a = (a & 858993459) + ((a >>> 2) & 858993459);
                    stack[sp - 1] = multiply32((a + (a >>> 4)) & 252645135, 16843009) >>> 24;
                } else if (op === 16) {
                    var calleeType = module.types[module.functionTypes[arg]];
                    if (state.fuel < calleeType.params) return trap("execution fuel exhausted");
                    state.fuel -= calleeType.params;
                    var callArgs = vector(calleeType.params);
                    for (i = calleeType.params - 1; i >= 0; i--) callArgs[i] = stack[--sp];
                    var returned = execute(arg, callArgs, state, depth + 1);
                    if (calleeType.result) stack[sp++] = returned;
                } else {
                    b = stack[--sp]; a = stack[sp - 1];
                    if (op === 70) a = a === b ? 1 : 0;
                    else if (op === 71) a = a !== b ? 1 : 0;
                    else if (op === 72) a = a < b ? 1 : 0;
                    else if (op === 73) a = (a >>> 0) < (b >>> 0) ? 1 : 0;
                    else if (op === 74) a = a > b ? 1 : 0;
                    else if (op === 75) a = (a >>> 0) > (b >>> 0) ? 1 : 0;
                    else if (op === 76) a = a <= b ? 1 : 0;
                    else if (op === 77) a = (a >>> 0) <= (b >>> 0) ? 1 : 0;
                    else if (op === 78) a = a >= b ? 1 : 0;
                    else if (op === 79) a = (a >>> 0) >= (b >>> 0) ? 1 : 0;
                    else if (op === 106) a = (a + b) | 0;
                    else if (op === 107) a = (a - b) | 0;
                    else if (op === 108) a = multiply32(a, b);
                    else if (op === 109 || op === 110 || op === 111 || op === 112) {
                        if (b === 0) return trap("integer divide by zero");
                        if (op === 109 && a === -2147483648 && b === -1) return trap("integer overflow");
                        if (op === 109) a = (a / b) | 0;
                        else if (op === 110) a = ((a >>> 0) / (b >>> 0)) >>> 0;
                        else if (op === 111) a = a % b;
                        else a = ((a >>> 0) % (b >>> 0)) | 0;
                    } else if (op === 113) a &= b;
                    else if (op === 114) a |= b;
                    else if (op === 115) a ^= b;
                    else if (op === 116) a <<= b;
                    else if (op === 117) a >>= b;
                    else if (op === 118) a >>>= b;
                    else if (op === 119) a = a << (b & 31) | a >>> (32 - (b & 31));
                    else if (op === 120) a = a >>> (b & 31) | a << (32 - (b & 31));
                    stack[sp - 1] = a | 0;
                }
            }
            return type.result ? stack[0] : undefined;
        }
        var wrappers = vector(module.bodies.length);
        for (var e = 0; e < module.exports.length; e++) {
            var entry = module.exports[e];
            if (!wrappers[entry.index]) {
                (function (index) {
                    wrappers[index] = function () {
                        return execute(index, arguments, { fuel: MAX_FUEL }, 1);
                    };
                })(entry.index);
            }
            exports[entry.name] = wrappers[entry.index];
        }
        return exports;
    }

    return freeze({ compile: compile, instantiate: instantiate });
})()