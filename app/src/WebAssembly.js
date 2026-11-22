(function (realm, memoryOwnerSlot) {
    'use strict';
    var modules = new WeakMap(), instances = new WeakMap(), memories = new WeakMap();
    var apply = Reflect.apply, has = WeakMap.prototype.has, get = WeakMap.prototype.get, set = WeakMap.prototype.set;
    var create = Object.create, define = Object.defineProperty, preventExtensions = Object.preventExtensions;
    var fromCharCode = String.fromCharCode, ErrorObject = Error, setPrototype = Object.setPrototypeOf;
    var NativePromise = Promise;
    var NativeArrayBuffer = ArrayBuffer, bufferPrototype = ArrayBuffer.prototype;
    var TypeErrorObject = TypeError, RangeErrorObject = RangeError;
    var lengthEntry = create(null);
    lengthEntry.get = Object.getOwnPropertyDescriptor(bufferPrototype, 'byteLength').get;
    lengthEntry.configurable = false;
    lengthEntry.enumerable = false;

    function command(op, a, b) { return $browser_wasm_command(realm + op, a, b); }

    function errorType(name) {
        function WasmError(message) {
            var error = new ErrorObject(message);
            setPrototype(error, WasmError.prototype);
            return error;
        }
        WasmError.prototype = create(ErrorObject.prototype);
        define(WasmError.prototype, 'name', {value: name, configurable: true});
        define(WasmError.prototype, 'constructor', {value: WasmError, configurable: true});
        return WasmError;
    }
    var CompileError = errorType('CompileError');
    var LinkError = errorType('LinkError');
    var RuntimeError = errorType('RuntimeError');

    function sourceCommand(op, source) {
        var result = command(op, source, 0);
        if (result === -2) throw new TypeError('Expected a BufferSource');
        return result;
    }

    function Module(source) {
        if (!(this instanceof Module)) throw new TypeError('WebAssembly.Module requires new');
        var handle = sourceCommand(1, source);
        if (handle <= 0) throw new CompileError(handle < 0 ? 'WebAssembly module limit exceeded' : 'Invalid or unsupported WebAssembly module');
        apply(set, modules, [this, handle]);
    }
    function moduleHandle(module) {
        if (!apply(has, modules, [module])) throw new TypeError('Expected a WebAssembly.Module');
        return apply(get, modules, [module]);
    }
    function exportEntries(handle, add) {
        var count = command(3, handle, 0);
        for (var i = 0; i < count; i++) {
            var base = i * 65536;
            var size = command(4, handle, base + 3), name = '';
            for (var j = 0, chunk = ''; j < size; j++) {
                chunk += fromCharCode(command(4, handle, base + 4 + j));
                if ((j & 127) === 127) { name += chunk; chunk = ''; }
            }
            name += chunk;
            add(name, command(4, handle, base), command(4, handle, base + 1), command(4, handle, base + 2) === 1);
        }
    }
    Module.exports = function (module) {
        var result = [];
        exportEntries(moduleHandle(module), function (name, index) {
            result[result.length] = {name: name, kind: index < 0 ? 'memory' : 'function'};
        });
        return result;
    };
    Module.imports = function (module) { moduleHandle(module); return []; };

    // Each exported memory and all its functions share a private five-slot array:
    // realm, instance id, current slot (3 or 4), and two buffer slots. JS stages
    // a fresh buffer with a barriered store; native commit only switches a Smi.
    function Memory() { throw new TypeError('Standalone WebAssembly.Memory is not supported'); }
    var memoryPrototype = Memory.prototype;
    function memoryState(memory) {
        var state = apply(get, memories, [memory]);
        if (state === undefined) throw new TypeErrorObject('Expected a WebAssembly.Memory');
        return state;
    }
    function makeBuffer(byteLength, state) {
        var buffer = new NativeArrayBuffer(byteLength);
        setPrototype(buffer, bufferPrototype);
        define(buffer, 'byteLength', lengthEntry);
        $hidden_slot_set(buffer, memoryOwnerSlot, state);
        return buffer;
    }
    define(memoryPrototype, 'buffer', {get: function () {
        var state = memoryState(this);
        return state[state[2]];
    }, configurable: true, enumerable: true});
    define(memoryPrototype, 'grow', {value: function grow(delta) {
        var state = memoryState(this);
        // EnforceRange for Wasm page counts checks the number *before* truncation.
        // ToNumber can run user code, even another grow: read the buffer afterward.
        var count = +delta;
        if (!(count >= 0 && count <= 4294967295)) throw new TypeErrorObject('Invalid WebAssembly page count');
        // Only pass exact, positive-range Smis (or zero) through the native command.
        var pages = count > 268435455 ? -1 : command(8, state[1], count | 0);
        if (pages < 0) throw new RangeErrorObject('Maximum WebAssembly memory size exceeded');
        var current = state[2], old = state[current], next = makeBuffer(pages * 65536, state);
        if (state[state[2]] !== old) throw new RangeErrorObject('WebAssembly memory changed during growth');
        var pending = 7 - current;
        state[pending] = next;
        var previousPages = command(9, old, next);
        if (previousPages < 0) {
            state[pending] = null;
            throw new RangeErrorObject('Could not grow WebAssembly memory');
        }
        return previousPages;
    }, writable: true, configurable: true, enumerable: true});

    function makeExport(handle, index, arity, returnsI32, state) {
        return function () {
            var encoded = fromCharCode(handle, index);
            for (var i = 0; i < arity; i++) {
                var value = (+arguments[i] % 4294967296) | 0;
                encoded += fromCharCode(value & 65535, value >>> 16);
            }
            var low = command(5, state === undefined ? undefined : state[state[2]], encoded);
            if (low === -2) throw new RuntimeError('Out of bounds WebAssembly memory access');
            if (low === -3) throw new RuntimeError('WebAssembly execution budget exhausted');
            if (low === -4) throw new RuntimeError('WebAssembly unreachable instruction');
            if (low === -5) throw new RuntimeError('WebAssembly integer division by zero');
            if (low === -6) throw new RuntimeError('WebAssembly integer overflow');
            if (low === -7) throw new RuntimeError('WebAssembly table index out of bounds');
            if (low === -8) throw new RuntimeError('WebAssembly indirect call to null');
            if (low === -9) throw new RuntimeError('WebAssembly indirect call signature mismatch');
            if (low === -10) throw new RuntimeError('WebAssembly invalid conversion to integer');
            if (low === -11) throw new RuntimeError('WebAssembly call depth exceeded');
            if (low < 0) throw new RuntimeError('WebAssembly export failed');
            if (returnsI32) return (command(6, 0, 0) << 16) | low;
        };
    }
    function Instance(module, imports) {
        if (!(this instanceof Instance)) throw new TypeError('WebAssembly.Instance requires new');
        var id = moduleHandle(module);
        if (imports !== undefined && (imports === null || (typeof imports !== 'object' && typeof imports !== 'function')))
            throw new TypeError('Expected an imports object');
        var size = command(7, id, 0), buffer, memory, state;
        if (size < -1) throw new LinkError('Could not create native WebAssembly instance');
        if (size >= 0) {
            state = [realm, 0, 3, null, null];
            buffer = makeBuffer(size, state);
            state[3] = buffer;
        }
        var handle = command(2, id, buffer);
        if (handle === -2) throw new RuntimeError('WebAssembly data segment outside linear memory');
        if (handle === -7) throw new RuntimeError('WebAssembly element segment outside table');
        if (handle <= 0) throw new LinkError('Could not create native WebAssembly instance');
        if (size >= 0) {
            state[1] = handle;
            memory = create(memoryPrototype);
            apply(set, memories, [memory, state]);
        }
        var exports = create(null), functions = create(null), entry = create(null);
        entry.enumerable = true;
        exportEntries(id, function (name, index, arity, returnsI32) {
            if (index < 0) entry.value = memory;
            else {
                if (functions[index] === undefined) functions[index] = makeExport(handle, index, arity, returnsI32, state);
                entry.value = functions[index];
            }
            define(exports, name, entry);
        });
        preventExtensions(exports);
        apply(set, instances, [this, exports]);
    }
    define(Instance.prototype, 'exports', {get: function () {
        if (!apply(has, instances, [this])) throw new TypeError('Expected a WebAssembly.Instance');
        return apply(get, instances, [this]);
    }, configurable: true});

    function compile(source) {
        return new NativePromise(function (resolve, reject) {
            try { resolve(new Module(source)); } catch (error) { reject(error); }
        });
    }
    function instantiate(source, imports) {
        return new NativePromise(function (resolve, reject) {
            try {
                if (apply(has, modules, [source])) resolve(new Instance(source, imports));
                else {
                    var module = new Module(source);
                    resolve({module: module, instance: new Instance(module, imports)});
                }
            } catch (error) { reject(error); }
        });
    }
    function validate(source) {
        return sourceCommand(0, source) === 1;
    }
    globalThis.WebAssembly = {Module: Module, Instance: Instance, Memory: Memory, compile: compile, instantiate: instantiate,
        validate: validate, CompileError: CompileError, LinkError: LinkError, RuntimeError: RuntimeError};
})
