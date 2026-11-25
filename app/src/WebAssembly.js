(function (realm, memoryOwnerSlot) {
    'use strict';
    var modules = new WeakMap(), instances = new WeakMap(), memories = new WeakMap(), tables = new WeakMap();
    var functionTypes = new WeakMap();
    var apply = Reflect.apply, has = WeakMap.prototype.has, get = WeakMap.prototype.get, set = WeakMap.prototype.set;
    var create = Object.create, define = Object.defineProperty, preventExtensions = Object.preventExtensions;
    var fromCharCode = String.fromCharCode, ErrorObject = Error, setPrototype = Object.setPrototypeOf;
    var NativePromise = Promise;
    var asUint = BigInt.asUintN;
    var NativeArrayBuffer = ArrayBuffer, bufferPrototype = ArrayBuffer.prototype;
    var NativeDataView = DataView;
    var writeFloat64 = NativeDataView.prototype.setFloat64;
    // Shared only between fully coerced numbers: no user code runs between
    // writing the bits and reading the four lanes, even on a nested import.
    var floatScratch;
    function floatView() {
        if (floatScratch === undefined) floatScratch = new NativeDataView(new NativeArrayBuffer(8));
        return floatScratch;
    }
    var TypeErrorObject = TypeError, RangeErrorObject = RangeError;
    // Asynchronous compilation resolves on a task of this page: a timer task
    // polls the compile thread, waiting a few milliseconds each time, so other
    // tasks run in between.
    // The timer global is looked up when used: the browser installs its
    // timers after this facade in some documents.
    var schedule = function (task) {
        if (typeof setTimeout === 'function') setTimeout(task, 0);
        else NativePromise.resolve().then(task);
    };
    var PromiseResolve = function (value) { return NativePromise.resolve(value); };
    var then = NativePromise.prototype.then;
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

    function lastError() {
        var size = command(18, -1, 0), text = '';
        for (var i = 0; i < size; i++) text += fromCharCode(command(18, i, 0));
        return text;
    }
    // Synchronous, as the spec says. Chrome refuses more than 4 KB on its main
    // thread; Firefox and Safari do not, and neither does this engine.
    function Module(source) {
        if (!(this instanceof Module)) throw new TypeError('WebAssembly.Module requires new');
        var handle = sourceCommand(1, source);
        if (handle < 0) throw new RangeErrorObject(lastError());
        if (handle === 0) throw new CompileError(lastError());
        apply(set, modules, [this, handle]);
    }
    function moduleHandle(module) {
        if (!apply(has, modules, [module])) throw new TypeError('Expected a WebAssembly.Module');
        return apply(get, modules, [module]);
    }
    function fieldString(op, id, first, size) {
        var name = '', chunk = '';
        for (var j = 0; j < size; j++) {
            chunk += fromCharCode(command(op, id, first+j));
            if ((j & 127) === 127) { name += chunk; chunk = ''; }
        }
        return name + chunk;
    }
    // Fields of entry i are read after selecting it (command 19).
    function exportEntries(handle, add) {
        var count = command(3, handle, 0);
        for (var i = 0; i < count; i++) {
            command(19, i, 0);
            var size = command(4, handle, 1);
            var name = fieldString(4, handle, 2, size);
            command(19, i, 0);
            add(name, command(4, handle, 0));
        }
    }
    Module.exports = function (module) {
        var result = [];
        exportEntries(moduleHandle(module), function (name, index) {
            result[result.length] = {name: name, kind: index === -2 ? 'table' : index === -1 ? 'memory' : 'function'};
        });
        return result;
    };
    function importEntries(id, count, add) {
        for (var i = 0; i < count; i++) {
            command(19, i, 0);
            var m = command(14,id,0), n = command(14,id,1);
            var group = fieldString(14,id,3,m), name = fieldString(14,id,3+m,n), signature = command(14,id,2);
            add(i, group, name, signature);
        }
    }
    Module.imports = function (module) {
        var id = moduleHandle(module), result = [];
        importEntries(id, command(13,id,0), function (i, group, name) {
            result[i] = {module:group, name:name, kind:'function'};
        });
        return result;
    };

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
        try {
            var current = state[2], old = state[current], next = makeBuffer(pages * 65536, state);
            if (state[state[2]] !== old) throw new RangeErrorObject('WebAssembly memory changed during growth');
            var pending = 7 - current;
            state[pending] = next;
            var previousPages = command(9, old, next);
            if (previousPages < 0) {
                state[pending] = null;
                throw new RangeErrorObject('Could not grow WebAssembly memory');
            }
        } finally {
            command(15, 0, 0);
        }
        return previousPages;
    }, writable: true, configurable: true, enumerable: true});

    // Fixed funcref tables come only from instances. No JS mutation API is installed.
    function Table() { throw new TypeErrorObject('Standalone WebAssembly.Table is not supported'); }
    var tablePrototype = Table.prototype;
    function tableState(table) {
        var state = apply(get, tables, [table]);
        if (state === undefined) throw new TypeErrorObject('Expected a WebAssembly.Table');
        return state;
    }
    define(tablePrototype, 'length', {get: function () {
        var length = command(10, tableState(this)[0], 0);
        if (length < 0) throw new RuntimeError('Could not read WebAssembly table length');
        return length;
    }, configurable: true, enumerable: true});
    define(tablePrototype, 'get', {value: function get(index) {
        var state = tableState(this), offset = +index;
        if (!(offset >= 0 && offset <= 4294967295)) throw new TypeErrorObject('Invalid WebAssembly table index');
        var target = offset > 268435455 ? -7 : command(11, state[0], offset | 0);
        if (target === -7) throw new RangeErrorObject('WebAssembly table index out of bounds');
        if (target < 0) throw new RuntimeError('Could not read WebAssembly table');
        return target === 0 ? null : state[1](target - 1);
    }, writable: true, configurable: true, enumerable: true});

    // Native writes only Smis to this fixed dense packet; references stay traced.
    // Copy the arguments before calling user code: a nested dispatch reuses the packet.
    function linkImports(id, imports, count, exposed) {
        var functions = create(null), resultKinds = create(null), needsFloat = false;
        importEntries(id, count, function (i, group, name, signature) {
            var namespace = imports[group];
            if (namespace === null || (typeof namespace !== 'object' && typeof namespace !== 'function'))
                throw new TypeErrorObject('Expected a WebAssembly import namespace');
            var fn = namespace[name];
            if (typeof fn !== 'function') throw new LinkError('Expected a callable WebAssembly import');
            var known = apply(get, functionTypes, [fn]);
            if (known !== undefined) {
                if (known !== signature) throw new LinkError('Incompatible WebAssembly function import');
                exposed[i] = fn;
            }
            functions[i] = fn;
            resultKinds[i] = signature & 3;
            if ((signature & 3) === 2) needsFloat = true;
        });
        var scratch = needsFloat ? floatView() : undefined;
        // Holder, dispatch, exception, import index, argc; four little-endian
        // 16-bit result lanes; then two lanes per i32 argument (at most 16).
        var packet = [undefined,undefined,undefined,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0];
        packet[1] = function () {
            try {
                var target = packet[3], argc = packet[4], args = [0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0];
                args.length = argc;
                for (var i = 0; i < argc; i++) args[i] = packet[9+2*i] | (packet[10+2*i] << 16);
                var result = apply(functions[target], undefined, args);
                var kind = resultKinds[target];
                if (kind === 2) {
                    // Coercion may dispatch again. Only touch the private view
                    // after it finishes. Use the original writer, not a page override.
                    var number = +result;
                    apply(writeFloat64, scratch, [0, number, true]);
                    for (var j = 0; j < 4; j++)
                        packet[5+j] = $js_dataview_get_uint16(scratch, 2*j, true);
                } else {
                    var value = kind === 1 ? (+result % 4294967296) | 0 : 0;
                    packet[5] = value & 65535;
                    packet[6] = value >>> 16;
                    packet[7] = 0;
                    packet[8] = 0;
                }
            } catch (error) {
                packet[2] = error;
                packet[5] = -1;
            }
        };
        return packet;
    }

    function makeExport(handle, index, signature, state, packet) {
        var arity = (signature >>> 2) & 31, f64Mask = (signature >>> 7) & 65535;
        var i64Mask = signature & (1 << 23) ? command(12, handle, ~index) : 0;
        var scratch = f64Mask ? floatView() : undefined;
        return function () {
            var encoded = fromCharCode(handle, index & 65535, index >>> 16);
            for (var i = 0; i < arity; i++) {
                if ((i64Mask & (1 << i)) !== 0) {
                    var bits = asUint(64, arguments[i]);
                    encoded += fromCharCode($js_bigint_lane(bits, 0), $js_bigint_lane(bits, 1),
                                            $js_bigint_lane(bits, 2), $js_bigint_lane(bits, 3));
                    continue;
                }
                var number = +arguments[i];
                if ((f64Mask & (1 << i)) !== 0) {
                    apply(writeFloat64, scratch, [0, number, true]);
                    encoded += fromCharCode($js_dataview_get_uint16(scratch, 0, true),
                                            $js_dataview_get_uint16(scratch, 2, true),
                                            $js_dataview_get_uint16(scratch, 4, true),
                                            $js_dataview_get_uint16(scratch, 6, true));
                } else {
                    var value = (number % 4294967296) | 0;
                    encoded += fromCharCode(value & 65535, value >>> 16);
                }
            }
            var low = command(5, packet !== undefined ? packet : state === undefined ? undefined : state[state[2]], encoded);
            if (low === -12) {
                var thrown = packet[2];
                packet[2] = undefined;
                throw thrown;
            }
            if (low === -2) throw new RuntimeError('Out of bounds WebAssembly memory access');
            if (low === -3) throw new RuntimeError('WebAssembly execution budget exhausted');
            if (low === -4) throw new RuntimeError('WebAssembly unreachable instruction');
            if (low === -5) throw new RuntimeError('WebAssembly integer division by zero');
            if (low === -6) throw new RuntimeError('WebAssembly integer overflow');
            if (low === -7) throw new RuntimeError('WebAssembly table index out of bounds');
            if (low === -8) throw new RuntimeError('WebAssembly indirect call to null');
            if (low === -9) throw new RuntimeError('WebAssembly indirect call signature mismatch');
            if (low === -10) throw new RuntimeError('WebAssembly invalid conversion to integer');
            // Engines report a Wasm stack overflow as a RangeError.
            if (low === -11) throw new RangeErrorObject('Maximum call stack size exceeded');
            if (low < 0) throw new RuntimeError('WebAssembly export failed');
            if ((signature & 3) === 1) return (command(6, 1, 0) << 16) | low;
            if ((signature & 3) === 3)
                return $js_bigint_i64_from_lanes(low, command(6, 1, 0), command(6, 2, 0), command(6, 3, 0));
        };
    }
    function Instance(module, imports) {
        if (!(this instanceof Instance)) throw new TypeError('WebAssembly.Instance requires new');
        var id = moduleHandle(module);
        if (imports !== undefined && (imports === null || (typeof imports !== 'object' && typeof imports !== 'function')))
            throw new TypeError('Expected an imports object');
        var count = command(13,id,0), packet, functions = create(null);
        if (count > 0) {
            if (imports === undefined) throw new TypeErrorObject('Expected a WebAssembly imports object');
            packet = linkImports(id, imports, count, functions);
        }
        var size = command(7, id, 0), buffer, memory, state;
        if (size < -1) throw new RangeErrorObject('WebAssembly.Instance(): Out of memory: Cannot allocate Wasm memory for new instance');
        try {
            if (size >= 0) {
                state = [realm, 0, 3, null, null];
                buffer = makeBuffer(size, state);
                state[3] = buffer;
                if (packet !== undefined) packet[0] = state;
            }
            var handle = command(2, id, buffer);
        } finally {
            command(15, 0, 0);
        }
        if (handle === -2) throw new RuntimeError('WebAssembly data segment outside linear memory');
        if (handle === -7) throw new RuntimeError('WebAssembly element segment outside table');
        if (handle === -3) throw new RangeErrorObject('WebAssembly.Instance(): Out of memory: Cannot allocate Wasm memory for new instance');
        if (handle <= 0) throw new LinkError('Could not create native WebAssembly instance');
        if (size >= 0) {
            state[1] = handle;
            memory = create(memoryPrototype);
            apply(set, memories, [memory, state]);
        }
        var exports = create(null), entry = create(null), table;
        // Named exports and table slots resolve through the same per-instance cache.
        function resolveFunction(index) {
            var fn = functions[index];
            if (fn === undefined) {
                var signature = command(12, handle, index);
                if (signature < 0) throw new RuntimeError('Could not read WebAssembly function signature');
                fn = makeExport(handle, index, signature, state, packet);
                apply(set, functionTypes, [fn, signature]);
                functions[index] = fn;
            }
            return fn;
        }
        entry.enumerable = true;
        exportEntries(id, function (name, index) {
            if (index === -1) entry.value = memory;
            else if (index === -2) {
                if (table === undefined) {
                    table = create(tablePrototype);
                    apply(set, tables, [table, [handle, resolveFunction]]);
                }
                entry.value = table;
            } else entry.value = resolveFunction(index);
            define(exports, name, entry);
        });
        preventExtensions(exports);
        apply(set, instances, [this, exports]);
    }
    define(Instance.prototype, 'exports', {get: function () {
        if (!apply(has, instances, [this])) throw new TypeError('Expected a WebAssembly.Instance');
        return apply(get, instances, [this]);
    }, configurable: true});

    // The bytes are copied now; validation and compilation run on the compile
    // thread, and the promise settles in a later task of this page.
    function compile(source) {
        return new NativePromise(function (resolve, reject) {
            var ticket;
            try { ticket = sourceCommand(16, source); } catch (error) { reject(error); return; }
            if (ticket < 0) { reject(new RangeErrorObject(lastError())); return; }
            function poll() {
                var handle;
                try { handle = command(17, ticket, 4); } catch (error) { reject(error); return; }
                if (handle === 0) { schedule(poll, 0); return; }
                if (handle > 0) {
                    var module = create(Module.prototype);
                    apply(set, modules, [module, handle]);
                    resolve(module);
                } else if (handle === -3) reject(new CompileError(lastError()));
                else reject(new RangeErrorObject(lastError()));
            }
            schedule(poll, 0);
        });
    }
    function checkImports(imports) {
        if (imports !== undefined && (imports === null || (typeof imports !== 'object' && typeof imports !== 'function')))
            throw new TypeErrorObject('Expected an imports object');
    }
    function instantiate(source, imports) {
        if (apply(has, modules, [source])) {
            return new NativePromise(function (resolve, reject) {
                try { checkImports(imports); } catch (error) { reject(error); return; }
                // Instantiation runs in a task of its own, after this one.
                schedule(function () {
                    try { resolve(new Instance(source, imports)); } catch (error) { reject(error); }
                }, 0);
            });
        }
        try { checkImports(imports); } catch (error) { return NativePromise.reject(error); }
        return apply(then, compile(source), [function (module) {
            return {module: module, instance: new Instance(module, imports)};
        }]);
    }
    // compileStreaming and instantiateStreaming take a Response or a promise
    // of one: it must be ok and served as application/wasm. The body is read
    // whole, then compiled as compile does.
    function responseBytes(source) {
        return apply(then, PromiseResolve(source), [function (response) {
            // The runtime's Response objects need not share one constructor
            // with the global: accept what has a Response's surface.
            if (response === null || typeof response !== 'object' || typeof response.arrayBuffer !== 'function' ||
                response.headers === null || typeof response.headers !== 'object' || typeof response.headers.get !== 'function')
                throw new TypeErrorObject('WebAssembly: Argument 0 must be a Response or a Promise<Response>');
            var type = response.headers.get('Content-Type');
            var essence = type === null ? '' : ('' + type).split(';')[0].trim().toLowerCase();
            if (essence !== 'application/wasm')
                throw new TypeErrorObject("WebAssembly: Response has unsupported MIME type '" + type + "' expected 'application/wasm'");
            if (!response.ok) throw new TypeErrorObject('WebAssembly: HTTP status of ' + response.status + ' is not ok');
            return response.arrayBuffer();
        }]);
    }
    function compileStreaming(source) {
        return apply(then, responseBytes(source), [compile]);
    }
    function instantiateStreaming(source, imports) {
        try { checkImports(imports); } catch (error) { return NativePromise.reject(error); }
        return apply(then, compileStreaming(source), [function (module) {
            return {module: module, instance: new Instance(module, imports)};
        }]);
    }
    function validate(source) {
        return sourceCommand(0, source) === 1;
    }
    globalThis.WebAssembly = {Module: Module, Instance: Instance, Memory: Memory, Table: Table, compile: compile, instantiate: instantiate,
        compileStreaming: compileStreaming, instantiateStreaming: instantiateStreaming, validate: validate, CompileError: CompileError, LinkError: LinkError, RuntimeError: RuntimeError};
})
