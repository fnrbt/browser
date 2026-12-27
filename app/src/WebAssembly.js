(function (realm, memoryOwnerSlot) {
    'use strict';
    var modules = new WeakMap(), instances = new WeakMap(), memories = new WeakMap(), tables = new WeakMap();
    var sharedByteLengths = new WeakMap();
    var functionTypes = new WeakMap(), exportedFuncMeta = new WeakMap();
    var apply = Reflect.apply, has = WeakMap.prototype.has, get = WeakMap.prototype.get, set = WeakMap.prototype.set;
    var create = Object.create, define = Object.defineProperty, preventExtensions = Object.preventExtensions;
    var fromCharCode = String.fromCharCode, ErrorObject = Error, setPrototype = Object.setPrototypeOf;
    var NativePromise = Promise;
    var asUint = BigInt.asUintN;
    var NativeArrayBuffer = ArrayBuffer, bufferPrototype = ArrayBuffer.prototype;
    var NativeSharedArrayBuffer = typeof SharedArrayBuffer === 'function' ? SharedArrayBuffer : undefined;
    var sharedBufferPrototype = NativeSharedArrayBuffer ? NativeSharedArrayBuffer.prototype : undefined;
    var NativeDataView = DataView;
    var readFloat32 = NativeDataView.prototype.getFloat32;
    var readFloat64 = NativeDataView.prototype.getFloat64;
    var writeFloat32 = NativeDataView.prototype.setFloat32;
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
            var group = fieldString(14,id,3,m), name = fieldString(14,id,3+m,n), meta = command(14,id,2);
            if (meta === -1) {
                add(i, group, name, undefined, -1);
                continue;
            }
            var arity = meta >>> 3, resKind = meta & 7, pTypes = [], sigKey = resKind + ':';
            var pBase = 3 + m + n;
            for (var p = 0; p < arity; p++) {
                var pt = command(14, id, pBase + p);
                pTypes[p] = pt;
                sigKey += pt;
            }
            add(i, group, name, sigKey, resKind, pTypes);
        }
    }
    Module.imports = function (module) {
        var id = moduleHandle(module), result = [];
        importEntries(id, command(13,id,0), function (i, group, name, sigKey, resKind) {
            result[i] = {module:group, name:name, kind:resKind === -1 ? 'memory' : 'function'};
        });
        return result;
    };

    // All instances using one memory share a private five-slot array: realm,
    // memory id, current slot (3 or 4), and two buffer slots. JS stages a fresh
    // buffer with a barriered store; native commit only switches a Smi.
    function newMemoryState(size) {
        var state = [realm, 0, 3, null, null];
        state[3] = makeBuffer(size, state);
        return state;
    }
    function makeSharedBuffer(handleId, state) {
        if (!sharedBufferPrototype) throw new RangeErrorObject('SharedArrayBuffer is unavailable');
        var sab = create(sharedBufferPrototype);
        if (!$js_sab_attach(sab, handleId))
            throw new RangeErrorObject('Failed to attach SharedArrayBuffer');
        $hidden_slot_set(sab, memoryOwnerSlot, state);
        apply(set, sharedByteLengths, [state, sab.byteLength]);
        return sab;
    }
    function newSharedMemoryState(id) {
        var state = [realm, id, 3, null, null];
        var handleId = command(27, id, 4);
        state[3] = makeSharedBuffer(handleId, state);
        return state;
    }
    function pageCount(value) {
        var count = +value;
        if (!(count >= 0 && count <= 4294967295)) throw new TypeErrorObject('Invalid WebAssembly page count');
        return count >>> 0;
    }
    function Memory(descriptor) {
        if (!(this instanceof Memory) || apply(has, memories, [this]))
            throw new TypeErrorObject('WebAssembly.Memory requires new');
        if (descriptor === null || (typeof descriptor !== 'object' && typeof descriptor !== 'function'))
            throw new TypeErrorObject('Expected a WebAssembly.Memory descriptor');
        var address = descriptor.address;
        if (address !== undefined && '' + address !== 'i32')
            throw new TypeErrorObject('Only 32-bit WebAssembly memory is supported');
        var initial = pageCount(descriptor.initial);
        if (initial > 65536) throw new RangeErrorObject('Invalid initial WebAssembly memory size');
        var maximum = descriptor.maximum;
        if (maximum === undefined) maximum = -1;
        else {
            maximum = pageCount(maximum);
            if (maximum < initial || maximum > 65536)
                throw new RangeErrorObject('Invalid maximum WebAssembly memory size');
        }
        var shared = !!descriptor.shared;
        if (shared && maximum === -1) throw new TypeErrorObject('Shared WebAssembly memory requires a maximum');
        if (shared) {
            var sharedId = command(25, initial, maximum);
            if (sharedId <= 0) throw new RangeErrorObject('Cannot allocate WebAssembly memory');
            var sharedState = newSharedMemoryState(sharedId);
            apply(set, memories, [this, sharedState]);
            return;
        }
        if (command(22, initial, 0) !== 1) throw new RangeErrorObject('Cannot allocate WebAssembly memory');
        try {
            var state = newMemoryState(initial * 65536);
            var id = command(23, maximum, state[3]);
            if (id <= 0) throw new RangeErrorObject('Cannot allocate WebAssembly memory');
            state[1] = id;
            apply(set, memories, [this, state]);
        } finally {
            command(15, 0, 0);
        }
    }
    var memoryPrototype = Memory.prototype;
    if (typeof Symbol === 'function' && Symbol.toStringTag)
        define(memoryPrototype, Symbol.toStringTag, {value: 'WebAssembly.Memory', configurable: true});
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
        var buf = state[state[2]];
        if (apply(has, sharedByteLengths, [state])) {
            var curLen = buf.byteLength;
            if (curLen !== apply(get, sharedByteLengths, [state])) {
                var handleId = command(27, state[1], 4);
                buf = makeSharedBuffer(handleId, state);
                state[state[2]] = buf;
            }
        }
        return buf;
    }, configurable: true, enumerable: true});
    function growMemory(state, count, shouldThrow) {
        if (command(27, state[1], 1) === 1) {
            var prevShared = count > 268435455 ? -1 : command(26, state[1], count | 0);
            if (prevShared < 0) {
                if (shouldThrow) throw new RangeErrorObject('Maximum WebAssembly memory size exceeded');
                return -1;
            }
            return prevShared;
        }
        // Only pass exact, positive-range Smis (or zero) through the native command.
        var pages = count > 268435455 ? -1 : command(8, state[1], count | 0);
        if (pages < 0) {
            if (shouldThrow) throw new RangeErrorObject('Maximum WebAssembly memory size exceeded');
            return -1;
        }
        var previousPages = -1;
        try {
            var current = state[2], old = state[current], next = makeBuffer(pages * 65536, state);
            if (state[state[2]] !== old) {
                if (shouldThrow) throw new RangeErrorObject('WebAssembly memory changed during growth');
                return -1;
            }
            var pending = 7 - current;
            state[pending] = next;
            previousPages = command(9, old, next);
            if (previousPages < 0) {
                state[pending] = null;
                if (shouldThrow) throw new RangeErrorObject('Could not grow WebAssembly memory');
                return -1;
            }
        } catch (error) {
            if (shouldThrow) throw error;
            return -1;
        } finally {
            command(15, 0, 0);
        }
        return previousPages;
    }
    define(memoryPrototype, 'grow', {value: function grow(delta) {
        var state = memoryState(this);
        // ToNumber can run user code, even another grow: read the buffer afterward.
        return growMemory(state, pageCount(delta), true);
    }, writable: true, configurable: true, enumerable: true});

    // Funcref tables come from instances and support get/set/grow.
    function Table() { throw new TypeErrorObject('Standalone WebAssembly.Table is not supported'); }
    var tablePrototype = Table.prototype;
    function tableState(table) {
        var state = apply(get, tables, [table]);
        if (state === undefined) throw new TypeErrorObject('Expected a WebAssembly.Table');
        return state;
    }
    function tableIndex(value, message) {
        var offset = +value;
        if (!(offset >= 0 && offset <= 4294967295)) throw new TypeErrorObject(message);
        return offset >>> 0;
    }
    define(tablePrototype, 'length', {get: function () {
        var length = command(10, tableState(this)[0], 0);
        if (length < 0) throw new RuntimeError('Could not read WebAssembly table length');
        return length;
    }, configurable: true, enumerable: true});
    define(tablePrototype, 'get', {value: function get(index) {
        var tState = tableState(this), offset = tableIndex(index, 'Invalid WebAssembly table index');
        if (offset > 268435455) throw new RangeErrorObject('WebAssembly table index out of bounds');
        var ext = tState[2][offset];
        if (ext !== undefined) return ext;
        var target = command(11, tState[0], offset | 0);
        if (target === -7) throw new RangeErrorObject('WebAssembly table index out of bounds');
        if (target < 0) throw new RuntimeError('Could not read WebAssembly table');
        return target === 0 ? null : tState[1](target - 1);
    }, writable: true, configurable: true, enumerable: true});
    define(tablePrototype, 'set', {value: function set(index, value) {
        var tState = tableState(this), offset = tableIndex(index, 'Invalid WebAssembly table index');
        var meta;
        if (value !== null) {
            meta = apply(get, exportedFuncMeta, [value]);
            if (meta === undefined) throw new TypeErrorObject('WebAssembly.Table.set(): Argument 1 must be null or an exported WebAssembly function');
        }
        tState[3](offset, value, meta);
    }, writable: true, configurable: true, enumerable: true});
    define(tablePrototype, 'grow', {value: function grow(delta, value) {
        var tState = tableState(this), count = tableIndex(delta, 'Invalid WebAssembly table growth delta');
        var fill = value === undefined ? null : value, meta;
        if (fill !== null) {
            meta = apply(get, exportedFuncMeta, [fill]);
            if (meta === undefined) throw new TypeErrorObject('WebAssembly.Table.grow(): Argument 1 must be null or an exported WebAssembly function');
        }
        var prev = count > 268435455 ? -1 : command(29, tState[0], count | 0);
        if (prev < 0) throw new RangeErrorObject('Maximum WebAssembly table size exceeded');
        if (fill !== null) {
            for (var i = 0; i < count; i++) tState[3](prev + i, fill, meta);
        }
        return prev;
    }, writable: true, configurable: true, enumerable: true});

    // Native writes only Smis to this fixed dense packet; references stay traced.
    // Copy the arguments before calling user code: a nested dispatch reuses the packet.
    function createPacket(state, functions, resultKinds, paramTypes, extFunctions, extResultKinds, extParamTypes) {
        // Holder, dispatch, exception, import index, argc; four little-endian
        // 16-bit result lanes; then four lanes per argument (at most 32).
        var packet = [state,undefined,undefined,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
                      0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0];
        packet[1] = function () {
            try {
                var target = packet[3], argc = packet[4];
                if (target === -1) {
                    var prev = growMemory(packet[0], ((packet[9] | (packet[10] << 16)) >>> 0), false);
                    packet[5] = prev & 65535;
                    packet[6] = prev >>> 16;
                    packet[7] = 0;
                    packet[8] = 0;
                    return;
                }
                var targetFn, pTypes, kind;
                if (target <= -2) {
                    var extIdx = -2 - target;
                    targetFn = extFunctions[extIdx];
                    pTypes = extParamTypes[extIdx];
                    kind = extResultKinds[extIdx];
                } else {
                    targetFn = functions[target];
                    pTypes = paramTypes[target];
                    kind = resultKinds[target];
                }
                var scratch = (kind === 2 || kind === 4) ? floatView() : undefined;
                if (scratch === undefined) {
                    for (var s = 0; s < argc; s++) {
                        if (pTypes[s] >= 2) { scratch = floatView(); break; }
                    }
                }
                var args = [];
                for (var i = 0; i < argc; i++) {
                    var b = 9 + 4 * i, pt = pTypes[i];
                    if (pt === 1) {
                        args[i] = $js_bigint_i64_from_lanes(packet[b], packet[b + 1], packet[b + 2], packet[b + 3]);
                    } else if (pt === 2) {
                        $js_dataview_set_uint16(scratch, 0, packet[b], true);
                        $js_dataview_set_uint16(scratch, 2, packet[b + 1], true);
                        args[i] = apply(readFloat32, scratch, [0, true]);
                    } else if (pt === 3) {
                        $js_dataview_set_uint16(scratch, 0, packet[b], true);
                        $js_dataview_set_uint16(scratch, 2, packet[b + 1], true);
                        $js_dataview_set_uint16(scratch, 4, packet[b + 2], true);
                        $js_dataview_set_uint16(scratch, 6, packet[b + 3], true);
                        args[i] = apply(readFloat64, scratch, [0, true]);
                    } else {
                        args[i] = packet[b] | (packet[b + 1] << 16);
                    }
                }
                var result = apply(targetFn, undefined, args);
                if (kind === 2) {
                    // Coercion may dispatch again. Only touch the private view
                    // after it finishes. Use the original writer, not a page override.
                    var number = +result;
                    apply(writeFloat64, scratch, [0, number, true]);
                    for (var j = 0; j < 4; j++)
                        packet[5 + j] = $js_dataview_get_uint16(scratch, 2 * j, true);
                } else if (kind === 4) {
                    var number32 = +result;
                    apply(writeFloat32, scratch, [0, number32, true]);
                    packet[5] = $js_dataview_get_uint16(scratch, 0, true);
                    packet[6] = $js_dataview_get_uint16(scratch, 2, true);
                    packet[7] = 0;
                    packet[8] = 0;
                } else if (kind === 3) {
                    var bits = asUint(64, result);
                    for (var j = 0; j < 4; j++)
                        packet[5 + j] = $js_bigint_lane(bits, j);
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

    function linkImports(id, imports, count, exposed, usesHostGrow, extFunctions, extResultKinds, extParamTypes) {
        var functions = create(null), resultKinds = create(null), paramTypes = create(null);
        var functionIndex = 0, memory;
        importEntries(id, count, function (ordinal, group, name, sigKey, resKind, pTypes) {
            var namespace = imports[group];
            if (namespace === null || (typeof namespace !== 'object' && typeof namespace !== 'function'))
                throw new TypeErrorObject('Expected a WebAssembly import namespace');
            var fn = namespace[name];
            if (resKind === -1) {
                if (!apply(has, memories, [fn])) throw new LinkError('Expected a WebAssembly.Memory import');
                memory = fn;
                return;
            }
            // Function indices are dense even when a memory intervenes.
            var i = functionIndex++;
            if (typeof fn !== 'function') throw new LinkError('Expected a callable WebAssembly import');
            var known = apply(get, functionTypes, [fn]);
            if (known !== undefined) {
                if (known !== sigKey) throw new LinkError('Incompatible WebAssembly function import');
                exposed[i] = fn;
            }
            functions[i] = fn;
            resultKinds[i] = resKind;
            paramTypes[i] = pTypes;
        });
        if (!usesHostGrow && functionIndex === 0) return {memory: memory, packet: undefined};
        var packet = createPacket(undefined, functions, resultKinds, paramTypes, extFunctions, extResultKinds, extParamTypes);
        return {memory: memory, packet: packet};
    }

    function makeExport(handle, index, resKind, pTypes, state, instCtx) {
        var arity = pTypes.length, needsFloat = resKind === 2 || resKind === 4;
        for (var i = 0; i < arity; i++) {
            if (pTypes[i] >= 2) needsFloat = true;
        }
        var scratch = needsFloat ? floatView() : undefined;
        return function () {
            var encoded = fromCharCode(handle, index & 65535, index >>> 16);
            for (var i = 0; i < arity; i++) {
                var pt = pTypes[i];
                if (pt === 1) {
                    var bits = asUint(64, arguments[i]);
                    encoded += fromCharCode($js_bigint_lane(bits, 0), $js_bigint_lane(bits, 1),
                                            $js_bigint_lane(bits, 2), $js_bigint_lane(bits, 3));
                    continue;
                }
                var number = +arguments[i];
                if (pt === 2) {
                    apply(writeFloat32, scratch, [0, number, true]);
                    encoded += fromCharCode($js_dataview_get_uint16(scratch, 0, true),
                                            $js_dataview_get_uint16(scratch, 2, true));
                } else if (pt === 3) {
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
            var packet = instCtx.packet;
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
            if (low === -13) throw new RuntimeError('Unaligned atomic memory access');
            if (low === -14) throw new RuntimeError('Atomic wait on non-shared memory');
            if (low < 0) throw new RuntimeError('WebAssembly export failed');
            if (resKind === 1) return (command(6, 1, 0) << 16) | low;
            if (resKind === 2) {
                $js_dataview_set_uint16(scratch, 0, low, true);
                $js_dataview_set_uint16(scratch, 2, command(6, 1, 0), true);
                $js_dataview_set_uint16(scratch, 4, command(6, 2, 0), true);
                $js_dataview_set_uint16(scratch, 6, command(6, 3, 0), true);
                return apply(readFloat64, scratch, [0, true]);
            }
            if (resKind === 3)
                return $js_bigint_i64_from_lanes(low, command(6, 1, 0), command(6, 2, 0), command(6, 3, 0));
            if (resKind === 4) {
                $js_dataview_set_uint16(scratch, 0, low, true);
                $js_dataview_set_uint16(scratch, 2, command(6, 1, 0), true);
                return apply(readFloat32, scratch, [0, true]);
            }
        };
    }
    function Instance(module, imports) {
        if (!(this instanceof Instance)) throw new TypeError('WebAssembly.Instance requires new');
        var id = moduleHandle(module);
        if (imports !== undefined && (imports === null || (typeof imports !== 'object' && typeof imports !== 'function')))
            throw new TypeError('Expected an imports object');
        var count = command(13,id,0), usesHostGrow = command(21, id, 0) === 1, functions = create(null);
        var extFunctions = [], extResultKinds = [], extParamTypes = [];
        var instCtx = { packet: undefined }, memory, state;
        if (count > 0 && imports === undefined) throw new TypeErrorObject('Expected a WebAssembly imports object');
        if (count > 0 || usesHostGrow) {
            var linked = linkImports(id, imports, count, functions, usesHostGrow, extFunctions, extResultKinds, extParamTypes);
            instCtx.packet = linked.packet;
            memory = linked.memory;
            // Later import getters may have grown this memory. Only now borrow it.
            if (memory !== undefined) state = memoryState(memory);
        }
        var size = command(7, id, 0);
        if (size < -1) throw new RangeErrorObject('WebAssembly.Instance(): Out of memory: Cannot allocate Wasm memory for new instance');
        try {
            if (size >= 0) state = newMemoryState(size);
            if (instCtx.packet !== undefined) instCtx.packet[0] = state;
            var handle = command(2, id, state === undefined ? undefined : state[state[2]]);
        } finally {
            command(15, 0, 0);
        }
        if (handle === -2) throw new RuntimeError('WebAssembly data segment outside linear memory');
        if (handle === -7) throw new RuntimeError('WebAssembly element segment outside table');
        if (handle === -3) throw new RangeErrorObject('WebAssembly.Instance(): Out of memory: Cannot allocate Wasm memory for new instance');
        if (handle <= 0) throw new LinkError('Could not create native WebAssembly instance');
        if (size >= 0) {
            var memId = command(24, handle, 0);
            state[1] = memId;
            if (command(27, memId, 1) === 1)
                state[3] = makeSharedBuffer(command(27, memId, 4), state);
            memory = create(memoryPrototype);
            apply(set, memories, [memory, state]);
        }
        var exports = create(null), entry = create(null), table;
        var extSlots = create(null), extCache = new WeakMap();
        function setTableSlot(offset, value, meta) {
            if (offset > 268435455) throw new RangeErrorObject('WebAssembly table index out of bounds');
            if (value === null) {
                command(19, offset | 0, 0);
                var rc = command(30, handle, -1);
                if (rc === -7) throw new RangeErrorObject('WebAssembly table index out of bounds');
                if (rc < 0) throw new RuntimeError('Could not set WebAssembly table element');
                delete extSlots[offset];
                return;
            }
            if (meta.handle === handle) {
                command(19, offset | 0, 0);
                var rcLocal = command(30, handle, meta.index);
                if (rcLocal === -7) throw new RangeErrorObject('WebAssembly table index out of bounds');
                if (rcLocal < 0) throw new RuntimeError('Could not set WebAssembly table element');
                delete extSlots[offset];
                return;
            }
            var curLen = command(10, handle, 0);
            if (curLen < 0) throw new RuntimeError('Could not read WebAssembly table length');
            if (offset >= curLen) throw new RangeErrorObject('WebAssembly table index out of bounds');
            var descIdx = apply(get, extCache, [value]);
            if (descIdx === undefined) {
                if (meta.pTypes.length > 32) throw new TypeErrorObject('External WebAssembly table function has too many parameters');
                if (instCtx.packet === undefined) {
                    instCtx.packet = createPacket(state, create(null), create(null), create(null), extFunctions, extResultKinds, extParamTypes);
                }
                var cbIdx = extFunctions.length;
                extFunctions[cbIdx] = value;
                extResultKinds[cbIdx] = meta.resKind;
                extParamTypes[cbIdx] = meta.pTypes;
                var sigStr = fromCharCode(cbIdx & 65535, cbIdx >>> 16, meta.resKind, meta.pTypes.length);
                for (var p = 0; p < meta.pTypes.length; p++) sigStr += fromCharCode(meta.pTypes[p]);
                descIdx = command(31, handle, sigStr);
                if (descIdx < 0) {
                    extFunctions.length = cbIdx;
                    extResultKinds.length = cbIdx;
                    extParamTypes.length = cbIdx;
                    throw new RuntimeError('Could not register external WebAssembly table function');
                }
                apply(set, extCache, [value, descIdx]);
            }
            command(19, offset | 0, 0);
            var rcExt = command(30, handle, -descIdx - 2);
            if (rcExt === -7) throw new RangeErrorObject('WebAssembly table index out of bounds');
            if (rcExt < 0) throw new RuntimeError('Could not set WebAssembly table element');
            extSlots[offset] = value;
        }
        // Named exports and table slots resolve through the same per-instance cache.
        function resolveFunction(index) {
            var fn = functions[index];
            if (fn === undefined) {
                var meta = command(12, handle, index);
                if (meta < 0) throw new RuntimeError('Could not read WebAssembly function signature');
                var arity = meta >>> 3, resKind = meta & 7, pTypes = [], sigKey = resKind + ':';
                command(19, index, 0);
                for (var p = 0; p < arity; p++) {
                    var pt = command(20, handle, p);
                    if (pt < 0) throw new RuntimeError('Could not read WebAssembly parameter type');
                    pTypes[p] = pt;
                    sigKey += pt;
                }
                fn = makeExport(handle, index, resKind, pTypes, state, instCtx);
                define(fn, 'length', {value: arity, writable: false, enumerable: false, configurable: true});
                define(fn, 'name', {value: '' + index, writable: false, enumerable: false, configurable: true});
                apply(set, functionTypes, [fn, sigKey]);
                apply(set, exportedFuncMeta, [fn, {handle: handle, index: index, sigKey: sigKey, resKind: resKind, pTypes: pTypes}]);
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
                    apply(set, tables, [table, [handle, resolveFunction, extSlots, setTableSlot]]);
                }
                entry.value = table;
            } else entry.value = resolveFunction(index);
            define(exports, name, entry);
        });
        preventExtensions(exports);
        apply(set, instances, [this, exports]);
        var startIdx = command(32, id, 0);
        if (startIdx >= 0) makeExport(handle, startIdx, 0, [], state, instCtx)();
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
    globalThis.__browserWasmShared = {
        tryExport: function (value) {
            var state = apply(get, memories, [value]);
            if (!state || command(27, state[1], 1) !== 1) return null;
            return [command(27, state[1], 4), command(27, state[1], 0), command(27, state[1], 2)];
        },
        adopt: function (handleId, initialPages, maxPages) {
            var id = command(28, handleId, maxPages);
            if (id <= 0) throw new RangeErrorObject('Failed to adopt shared WebAssembly.Memory');
            var memory = create(memoryPrototype);
            apply(set, memories, [memory, newSharedMemoryState(id)]);
            return memory;
        },
        tryExportModule: function (value) {
            var id = apply(get, modules, [value]);
            if (id === undefined) return null;
            return command(33, id, 0);
        },
        adoptModule: function (handleId) {
            var id = command(34, handleId, 0);
            if (id <= 0) throw new CompileError(lastError());
            var module = create(Module.prototype);
            apply(set, modules, [module, id]);
            return module;
        }
    };
    globalThis.WebAssembly = {Module: Module, Instance: Instance, Memory: Memory, Table: Table, compile: compile, instantiate: instantiate,
        compileStreaming: compileStreaming, instantiateStreaming: instantiateStreaming, validate: validate, CompileError: CompileError, LinkError: LinkError, RuntimeError: RuntimeError};
})
