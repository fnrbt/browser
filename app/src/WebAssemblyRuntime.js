function (core) {
    'use strict';

    var modules = new WeakMap();
    var instances = new WeakMap();
    var bufferSlice = ArrayBuffer.prototype.slice;
    var isView = ArrayBuffer.isView;
    var apply = Reflect.apply;
    var ByteArray = Uint8Array;
    var maxBytes = 1048576;
    // The current page WeakMap retains its entries. Cap the total retained work
    // as well as the cost of an individual module or exported call.
    var modulesRemaining = 128;
    var instancesRemaining = 256;
    var instructionsRemaining = 262144;
    var exportsRemaining = 4096;
    var bufferLengthDescriptor = Object.getOwnPropertyDescriptor(ArrayBuffer.prototype, 'byteLength');
    var bufferLengthGetter = bufferLengthDescriptor && bufferLengthDescriptor.get;
    var weakHas = WeakMap.prototype.has;
    var weakGet = WeakMap.prototype.get;
    var weakSet = WeakMap.prototype.set;
    var create = Object.create;
    var define = Object.defineProperty;
    var preventExtensions = Object.preventExtensions;
    var setPrototype = Object.setPrototypeOf;
    var ErrorObject = Error;
    var string = String;

    function makeErrorType(name) {
        function WasmError(message) {
            var error = new ErrorObject(message === undefined ? '' : string(message));
            setPrototype(error, WasmError.prototype);
            return error;
        }
        WasmError.prototype = Object.create(Error.prototype);
        Object.defineProperty(WasmError.prototype, 'constructor', { value: WasmError, writable: true, configurable: true });
        Object.defineProperty(WasmError.prototype, 'name', { value: name, writable: true, configurable: true });
        return WasmError;
    }

    var CompileError = makeErrorType('CompileError');
    var LinkError = makeErrorType('LinkError');
    var RuntimeError = makeErrorType('RuntimeError');

    function snapshot(source) {
        var buffer = source;
        var offset = 0;
        var length;
        try {
            if (isView(source)) {
                buffer = source.buffer;
                offset = source.byteOffset;
                length = source.byteLength;
            } else {
                length = bufferLengthGetter ? apply(bufferLengthGetter, source, []) : source.byteLength;
            }
            if (typeof offset !== 'number' || offset < 0 || offset % 1 !== 0 ||
                typeof length !== 'number' || length < 0 || length > maxBytes ||
                length % 1 !== 0 || offset > 9007199254740991 - length) {
                throw new TypeError('Invalid WebAssembly source range');
            }
            // Slice checks the backing store and creates the bounded snapshot.
            var copy = apply(bufferSlice, buffer, [offset, offset + length]);
            if (copy === undefined || copy.byteLength !== length) {
                throw new TypeError('Invalid WebAssembly source');
            }
            return new ByteArray(copy);
        } catch (error) {
            throw new TypeError('WebAssembly source must be a bounded ArrayBuffer or view');
        }
    }

    function decode(source) {
        var bytes = snapshot(source);
        try {
            return core.compile(bytes);
        } catch (error) {
            throw new CompileError(error && error.message !== undefined ? error.message : String(error));
        }
    }

    function Module(source) {
        if (!(this instanceof Module)) throw new TypeError('WebAssembly.Module requires new');
        if (modulesRemaining <= 0) throw new CompileError('WebAssembly module limit exceeded');
        var compiled = decode(source);
        // Web-facing view properties can run getters during decode.
        if (modulesRemaining <= 0) throw new CompileError('WebAssembly module limit exceeded');
        if (compiled.instructions > instructionsRemaining) throw new CompileError('WebAssembly instruction limit exceeded');
        apply(weakSet, modules, [this, compiled]);
        modulesRemaining--;
        instructionsRemaining -= compiled.instructions;
    }

    function moduleData(module) {
        if (!apply(weakHas, modules, [module])) throw new TypeError('Expected a WebAssembly.Module');
        return apply(weakGet, modules, [module]);
    }

    function descriptors(module, key) {
        var list = moduleData(module)[key];
        var result = [];
        for (var i = 0; i < list.length; i++) {
            var item = list[i];
            if (key === 'imports') result.push({ module: item.module, name: item.name, kind: item.kind });
            else result.push({ name: item.name, kind: item.kind });
        }
        return result;
    }

    Module.exports = function (module) { return descriptors(module, 'exports'); };
    Module.imports = function (module) { return descriptors(module, 'imports'); };

    function Instance(module, imports) {
        if (!(this instanceof Instance)) throw new TypeError('WebAssembly.Instance requires new');
        var compiled = moduleData(module);
        if (imports !== undefined && (imports === null || (typeof imports !== 'object' && typeof imports !== 'function'))) {
            throw new TypeError('WebAssembly imports must be an object');
        }
        if (instancesRemaining <= 0 || compiled.exports.length > exportsRemaining)
            throw new LinkError('WebAssembly instance limit exceeded');
        var values = core.instantiate(compiled, function (message) { throw new RuntimeError(message); });
        var exports = create(null);
        var names = compiled.exports;
        var descriptor = create(null);
        descriptor.enumerable = true;
        for (var i = 0; i < names.length; i++) {
            var name = names[i].name;
            descriptor.value = values[name];
            define(exports, name, descriptor);
        }
        preventExtensions(exports);
        if (instancesRemaining <= 0 || names.length > exportsRemaining)
            throw new LinkError('WebAssembly instance limit exceeded');
        apply(weakSet, instances, [this, exports]);
        instancesRemaining--;
        exportsRemaining -= names.length;
    }

    Object.defineProperty(Instance.prototype, 'exports', {
        get: function () {
            if (!apply(weakHas, instances, [this])) throw new TypeError('Expected a WebAssembly.Instance');
            return apply(weakGet, instances, [this]);
        },
        configurable: true
    });

    function compile(source) {
        return new Promise(function (resolve, reject) {
            try { resolve(new Module(source)); } catch (error) { reject(error); }
        });
    }

    function instantiate(source, imports) {
        return new Promise(function (resolve, reject) {
            try {
                if (apply(weakHas, modules, [source])) {
                    resolve(new Instance(source, imports));
                } else {
                    var module = new Module(source);
                    resolve({ module: module, instance: new Instance(module, imports) });
                }
            } catch (error) { reject(error); }
        });
    }

    function validate(source) {
        var bytes = snapshot(source);
        try { core.compile(bytes); return true; } catch (error) { return false; }
    }

    globalThis.WebAssembly = {
        Module: Module,
        Instance: Instance,
        compile: compile,
        instantiate: instantiate,
        validate: validate,
        CompileError: CompileError,
        LinkError: LinkError,
        RuntimeError: RuntimeError
    };
}
