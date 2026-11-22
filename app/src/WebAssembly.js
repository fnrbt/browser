(function (realm) {
    'use strict';
    var modules = new WeakMap(), instances = new WeakMap();
    var apply = Reflect.apply, has = WeakMap.prototype.has, get = WeakMap.prototype.get, set = WeakMap.prototype.set;
    var create = Object.create, define = Object.defineProperty, preventExtensions = Object.preventExtensions;
    var ByteArray = Uint8Array, isView = ArrayBuffer.isView, slice = ArrayBuffer.prototype.slice;
    var fromCharCode = String.fromCharCode, ErrorObject = Error, setPrototype = Object.setPrototypeOf;
    var NativePromise = Promise;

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

    function sourceString(source) {
        var input = source, offset = 0, length;
        if (source === null || source === undefined) throw new TypeError('Expected a BufferSource');
        if (isView(source)) {
            input = source.buffer;
            offset = source.byteOffset;
        }
        length = source.byteLength;
        if (typeof length !== 'number' || length < 0 || length % 1 !== 0 ||
            typeof offset !== 'number' || offset < 0 || offset % 1 !== 0 || offset > 9007199254740991 - length)
            throw new TypeError('Invalid BufferSource range');
        if (length > 65536) {
            if (apply(slice, input, [0, 0]) === undefined) throw new TypeError('Expected a BufferSource');
            return null;
        }
        var snapshot = apply(slice, input, [offset, offset + length]);
        if (snapshot === undefined || snapshot.byteLength !== length) throw new TypeError('Expected a BufferSource');
        var bytes = new ByteArray(snapshot);
        var result = '', chunk = '';
        for (var i = 0; i < length; i++) {
            chunk += fromCharCode(bytes[i]);
            if ((i & 127) === 127) { result += chunk; chunk = ''; }
        }
        return result + chunk;
    }

    function Module(source) {
        if (!(this instanceof Module)) throw new TypeError('WebAssembly.Module requires new');
        var bytes = sourceString(source);
        var handle = bytes === null ? 0 : command(1, bytes, 0);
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
        exportEntries(moduleHandle(module), function (name) { result[result.length] = {name: name, kind: 'function'}; });
        return result;
    };
    Module.imports = function (module) { moduleHandle(module); return []; };

    function makeExport(handle, index, arity, returnsI32) {
        return function () {
            var encoded = fromCharCode(index);
            for (var i = 0; i < arity; i++) {
                var value = (+arguments[i] % 4294967296) | 0;
                encoded += fromCharCode(value & 65535, value >>> 16);
            }
            var low = command(5, handle, encoded);
            if (low === -2) throw new RuntimeError('Out of bounds WebAssembly memory access');
            if (low === -3) throw new RuntimeError('WebAssembly execution budget exhausted');
            if (low === -4) throw new RuntimeError('WebAssembly unreachable instruction');
            if (low === -5) throw new RuntimeError('WebAssembly integer division by zero');
            if (low === -6) throw new RuntimeError('WebAssembly integer overflow');
            if (low === -7) throw new RuntimeError('WebAssembly table index out of bounds');
            if (low === -8) throw new RuntimeError('WebAssembly indirect call to null');
            if (low === -9) throw new RuntimeError('WebAssembly indirect call signature mismatch');
            if (low < 0) throw new RuntimeError('WebAssembly export failed');
            if (returnsI32) return (command(6, 0, 0) << 16) | low;
        };
    }
    function Instance(module, imports) {
        if (!(this instanceof Instance)) throw new TypeError('WebAssembly.Instance requires new');
        var id = moduleHandle(module);
        if (imports !== undefined && (imports === null || (typeof imports !== 'object' && typeof imports !== 'function')))
            throw new TypeError('Expected an imports object');
        var handle = command(2, id, 0);
        if (handle === -2) throw new RuntimeError('WebAssembly data segment outside linear memory');
        if (handle === -7) throw new RuntimeError('WebAssembly element segment outside table');
        if (handle <= 0) throw new LinkError('Could not create native WebAssembly instance');
        var exports = create(null), functions = create(null), entry = create(null);
        entry.enumerable = true;
        exportEntries(id, function (name, index, arity, returnsI32) {
            if (functions[index] === undefined) functions[index] = makeExport(handle, index, arity, returnsI32);
            entry.value = functions[index];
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
        var bytes = sourceString(source);
        return bytes !== null && command(0, bytes, 0) === 1;
    }
    globalThis.WebAssembly = {Module: Module, Instance: Instance, compile: compile, instantiate: instantiate,
        validate: validate, CompileError: CompileError, LinkError: LinkError, RuntimeError: RuntimeError};
})
