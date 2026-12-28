// Installed in the JS-only child. The return value is the child's rooted task
// entry, not a property on self. No script or message is interpolated here.
(function (scope) {
    'use strict';
    var wasmShared = scope.__browserWasmShared;
    if (wasmShared !== undefined) delete scope.__browserWasmShared;
    var sharedProto = typeof SharedArrayBuffer === 'function' ? SharedArrayBuffer.prototype : undefined;
    var apply = Reflect.apply, define = Object.defineProperty, create = Object.create;
    var keys = Object.keys, tagOf = Object.prototype.toString, array = Array.isArray;
    var fromChar = String.fromCharCode, charCode = String.prototype.charCodeAt;
    var substring = String.prototype.slice, fromArray = Array.from, indexOf = Array.prototype.indexOf;
    var arraySlice = Array.prototype.slice;
    var toBigInt = BigInt, detached = Object.getOwnPropertyDescriptor(ArrayBuffer.prototype, 'detached').get;
    var str = String, NativeError = Error, NativeTypeError = TypeError, NativeRangeError = RangeError;
    var NativeDate = Date, time = Date.now, dateValue = Date.prototype.getTime, NativeRegExp = RegExp;
    var NativeMap = Map, NativeSet = Set, mapGet = Map.prototype.get, mapSet = Map.prototype.set;
    var mapDelete = Map.prototype.delete;
    var mapEach = Map.prototype.forEach, setEach = Set.prototype.forEach, setAdd = Set.prototype.add;
    var NativePromise = Promise, promiseResolve = NativePromise.resolve, promiseThen = NativePromise.prototype.then;
    var NativeBuffer = ArrayBuffer, NativeBytes = Uint8Array, NativeView = DataView;
    var getFloat = NativeView.prototype.getFloat64, putFloat = NativeView.prototype.setFloat64;
    var copy = NativeBytes.prototype.set, slice = NativeBytes.prototype.slice;
    var bufferSize = Object.getOwnPropertyDescriptor(NativeBuffer.prototype, 'byteLength').get;
    var resizable = Object.getOwnPropertyDescriptor(NativeBuffer.prototype, 'resizable').get;
    var capacity = Object.getOwnPropertyDescriptor(NativeBuffer.prototype, 'maxByteLength').get;
    var transfer = NativeBuffer.prototype.transfer, isView = NativeBuffer.isView;
    var types = create(null), errorTypes = create(null);
    var list = ['DataView','Int8Array','Int16Array','Int32Array','Uint8Array','Uint8ClampedArray',
                'Uint16Array','Uint32Array','Float16Array','Float32Array','Float64Array','BigInt64Array','BigUint64Array'];
    for (var t = 0; t < list.length; t++) types[list[t]] = scope[list[t]];
    list = ['Error','EvalError','RangeError','ReferenceError','SyntaxError','TypeError','URIError'];
    for (var j = 0; j < list.length; j++) errorTypes[list[j]] = scope[list[j]];
    var max = 4194313, closed = false;
    function io(op, view, n) { return $browser_worker_io(op, view, n); }
    function cloneError() {
        var error = new NativeError('Value could not be cloned');
        error.name = 'DataCloneError';
        throw error;
    }
    function input(n) {
        var bytes = new NativeBytes(n);
        if (io(1, bytes, n) !== n) throw new NativeError('Worker input failed');
        return bytes;
    }
    // Browser.DomBindings.StructuredClone: depth-first records and back
    // references, little-endian scalar fields and UTF-16 code units.
    function reader(bytes, localShared, ports) {
        var pos = 0, seen = [], view = new NativeView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        function byte() { if (pos >= bytes.length) cloneError(); return bytes[pos++]; }
        function int() { return byte() | byte() << 8 | byte() << 16 | byte() << 24; }
        function int64() { var lo = int() >>> 0, hi = int(); return hi * 4294967296 + lo; }
        function number() { var n = apply(getFloat, view, [pos, true]); pos += 8; return n; }
        function string() {
            var n = int(), text = '', chunk = '';
            if (n < 0 || n > (bytes.length - pos) / 2) cloneError();
            for (var i = 0; i < n; i++) {
                chunk += fromChar(byte() | byte() << 8);
                if (chunk.length === 256) { text += chunk; chunk = ''; }
            }
            return text + chunk;
        }
        function block() {
            var n = int();
            if (n < 0 || n > bytes.length - pos) cloneError();
            var result = apply(slice, bytes, [pos, pos + n]);
            pos += n;
            return result;
        }
        function read() {
            var tag = byte(), id = seen.length, value, n, i, name, buffer, offset;
            switch (tag) {
            case 0: return undefined;
            case 1: return null;
            case 2: return false;
            case 3: return true;
            case 4: return number();
            case 5: return string();
            case 6: return toBigInt(string());
            case 7: return seen[int()];
            case 8: case 9:
                value = tag === 9 ? [] : {};
                if (tag === 9) { value.length = int(); if (byte() !== 8) cloneError(); }
                seen[id] = value;
                n = int();
                for (i = 0; i < n; i++) {
                    name = string();
                    var d = create(null);
                    d.value = read(); d.writable = true; d.enumerable = true; d.configurable = true;
                    define(value, name, d);
                }
                return value;
            case 10: value = new NativeDate(number()); break;
            case 11: value = new NativeRegExp(string(), string()); break;
            case 12: value = block().buffer; break;
            case 21:
                var maximum = number();
                n = int();
                if (n < 0 || n > bytes.length - pos) cloneError();
                value = new NativeBuffer(n, {maxByteLength: maximum});
                apply(copy, new NativeBytes(value), [new NativeBytes(bytes.buffer, bytes.byteOffset + pos, n)]);
                pos += n;
                break;
            case 13:
                name = string();
                if (!types[name]) cloneError();
                seen[id] = undefined;
                buffer = read(); offset = number();
                var ctor = types[name];
                n = number();
                value = n === -1 ? new ctor(buffer, offset) : new ctor(buffer, offset, n);
                break;
            case 14:
                value = new NativeMap(); seen[id] = value; n = int();
                for (i = 0; i < n; i++) apply(mapSet, value, [read(), read()]);
                return value;
            case 15:
                value = new NativeSet(); seen[id] = value; n = int();
                for (i = 0; i < n; i++) apply(setAdd, value, [read()]);
                return value;
            case 17:
                var ErrorCtor = errorTypes[string()] || NativeError;
                value = new ErrorCtor(string()); break;
            case 18:
                var portIdx = int();
                if (!ports || portIdx < 0 || portIdx >= ports.length) cloneError();
                value = ports[portIdx];
                break;
            case 19:
                var sabIdx = int(), sabLen = int64(), sabMax = int64(), sabGrow = byte() !== 0;
                if (localShared) {
                    value = localShared[sabIdx];
                } else {
                    var sabHid = io(7, null, sabIdx);
                    if (sabHid < 0 || !sharedProto) cloneError();
                    value = create(sharedProto);
                    if (!$js_sab_attach(value, sabHid)) cloneError();
                }
                break;
            case 20:
                var memIdx = int(), initPages = int(), maxPages = int();
                if (localShared) {
                    value = localShared[memIdx];
                } else {
                    var memHid = io(7, null, memIdx);
                    if (memHid < 0 || !wasmShared) cloneError();
                    value = wasmShared.adopt(memHid, initPages, maxPages);
                }
                break;
            case 21:
                var modIdx = int();
                if (localShared) {
                    value = localShared[modIdx];
                } else {
                    var modHid = io(7, null, modIdx);
                    if (modHid < 0 || !wasmShared) cloneError();
                    value = wasmShared.adoptModule(modHid);
                }
                break;
            default: cloneError();
            }
            seen[id] = value;
            return value;
        }
        return {byte: byte, int: int, int64: int64, string: string, read: read};
    }
    function writer(localShared, ports) {
        var bytes = new NativeBytes(256), pos = 0, seen = new NativeMap(), count = 0;
        function reserve(n) {
            if (pos + n > max) throw new NativeRangeError('Worker message too large');
            if (pos + n <= bytes.length) return;
            var size = bytes.length;
            while (size < pos + n) size *= 2;
            var next = new NativeBytes(size > max ? max : size);
            apply(copy, next, [bytes]); bytes = next;
        }
        function byte(x) { reserve(1); bytes[pos++] = x; }
        function int(x) {
            reserve(4);
            bytes[pos++] = x; bytes[pos++] = x >>> 8; bytes[pos++] = x >>> 16; bytes[pos++] = x >>> 24;
        }
        function int64(x) {
            var lo = x >>> 0, hi = Math.floor(x / 4294967296) | 0;
            int(lo); int(hi);
        }
        function number(x) { reserve(8); apply(putFloat, new NativeView(bytes.buffer), [pos, x, true]); pos += 8; }
        function string(s) {
            int(s.length); reserve(s.length * 2);
            for (var i = 0; i < s.length; i++) {
                var unit = apply(charCode, s, [i]);
                bytes[pos++] = unit; bytes[pos++] = unit >>> 8;
            }
        }
        function write(v, depth) {
            if (depth > 512) throw new NativeRangeError('Worker message too deep');
            if (v === undefined) { byte(0); return; }
            if (v === null) { byte(1); return; }
            switch (typeof v) {
            case 'boolean': byte(v ? 3 : 2); return;
            case 'number': byte(4); number(v); return;
            case 'string': byte(5); string(v); return;
            case 'bigint': byte(6); string(str(v)); return;
            case 'object': break;
            default: cloneError();
            }
            var idx = apply(mapGet, seen, [v]);
            if (idx !== undefined) { byte(7); int(idx); return; }
            apply(mapSet, seen, [v, count++]);
            if (portState(v)) {
                var portIdx = ports ? apply(indexOf, ports, [v]) : -1;
                if (portIdx < 0) cloneError();
                byte(18); int(portIdx); return;
            }
            var tag = apply(substring, apply(tagOf, v, []), [8, -1]);
            if (wasmShared) {
                var wm = wasmShared.tryExport(v);
                if (wm) {
                    if (localShared) {
                        var localMemIdx = localShared.length;
                        localShared[localMemIdx] = v;
                        byte(20); int(localMemIdx); int(wm[1]); int(wm[2]);
                        return;
                    }
                    var memFdi = io(5, null, wm[0]);
                    if (memFdi < 0) cloneError();
                    byte(20); int(memFdi); int(wm[1]); int(wm[2]);
                    return;
                }
                var wmodHid = wasmShared.tryExportModule(v);
                if (wmodHid !== null && wmodHid > 0) {
                    if (localShared) {
                        var localModIdx = localShared.length;
                        localShared[localModIdx] = v;
                        byte(21); int(localModIdx);
                        return;
                    }
                    var modFdi = io(5, null, wmodHid);
                    if (modFdi < 0) cloneError();
                    byte(21); int(modFdi);
                    return;
                }
            }
            if (array(v) || tag === 'Object') {
                if (array(v)) { byte(9); int(v.length); }
                byte(8);
                var names = keys(v);
                int(names.length);
                for (var i = 0; i < names.length; i++) { string(names[i]); write(v[names[i]], depth + 1); }
            } else if (tag === 'Date') {
                byte(10); number(apply(dateValue, v, []));
            } else if (tag === 'RegExp') {
                byte(11); string(str(v.source)); string(str(v.flags));
            } else if (tag === 'ArrayBuffer') {
                var n = apply(bufferSize, v, []);
                if (apply(detached, v, [])) cloneError();
                if (apply(resizable, v, [])) { byte(21); number(apply(capacity, v, [])); }
                else byte(12);
                int(n); reserve(n);
                apply(copy, bytes, [new NativeBytes(v), pos]); pos += n;
            } else if (types[tag] && isView(v)) {
                var mode = $js_view_length_mode(v);
                if (mode < 0) cloneError();
                var dv = tag === 'DataView';
                byte(13); string(tag);
                write(dv ? $js_dataview_buffer(v) : $js_typed_array_buffer(v), depth + 1);
                number(dv ? $js_dataview_byte_offset(v) : $js_typed_array_byte_offset(v));
                number(mode ? -1 : dv ? $js_dataview_byte_length(v) : $js_typed_array_length(v));
            } else if (tag === 'Map' || tag === 'Set') {
                var map = tag === 'Map', entries = [];
                apply(map ? mapEach : setEach, v, [function (item, key) {
                    if (map) entries[entries.length] = key;
                    entries[entries.length] = item;
                }]);
                byte(map ? 14 : 15); int(map ? entries.length / 2 : entries.length);
                for (var k = 0; k < entries.length; k++) write(entries[k], depth + 1);
            } else if (tag === 'Error') {
                byte(17); string(str(v.name)); string(str(v.message));
            } else if (tag === 'SharedArrayBuffer') {
                if (localShared) {
                    var localSabIdx = localShared.length;
                    localShared[localSabIdx] = v;
                    byte(19); int(localSabIdx); int64(v.byteLength); int64(v.maxByteLength); byte(v.growable ? 1 : 0);
                } else {
                    var sabHid = $js_sab_handle(v);
                    if (sabHid < 0) cloneError();
                    var sabFdi = io(5, null, sabHid);
                    if (sabFdi < 0) cloneError();
                    byte(19); int(sabFdi); int64(v.byteLength); int64(v.maxByteLength); byte(v.growable ? 1 : 0);
                }
            } else cloneError();
        }
        function send() {
            if (!closed && io(2, bytes, pos) !== 1) throw new NativeRangeError('Worker message queue full');
        }
        return {byte: byte, int: int, string: string, write: write, send: send, finish: function () {
            return apply(slice, bytes, [0, pos]);
        }};
    }
    function DOMException(message, name) {
        var err = new NativeError(message === undefined ? '' : str(message));
        err.name = name === undefined ? 'Error' : str(name);
        return err;
    }
    DOMException.prototype = create(NativeError.prototype);
    scope.DOMException = DOMException;
    function utf8Encode(text) {
        var s = str(text), out = [], i = 0;
        for (; i < s.length; i++) {
            var c = apply(charCode, s, [i]);
            if (c < 0x80) out.push(c);
            else if (c < 0x800) out.push(0xc0 | (c >> 6), 0x80 | (c & 0x3f));
            else if (c >= 0xd800 && c <= 0xdbff && i + 1 < s.length) {
                var c2 = apply(charCode, s, [++i]);
                if (c2 >= 0xdc00 && c2 <= 0xdfff) {
                    var cp = 0x10000 + ((c - 0xd800) << 10) + (c2 - 0xdc00);
                    out.push(0xf0 | (cp >> 18), 0x80 | ((cp >> 12) & 0x3f), 0x80 | ((cp >> 6) & 0x3f), 0x80 | (cp & 0x3f));
                } else {
                    i--;
                    out.push(0xe0 | (c >> 12), 0x80 | ((c >> 6) & 0x3f), 0x80 | (c & 0x3f));
                }
            } else out.push(0xe0 | (c >> 12), 0x80 | ((c >> 6) & 0x3f), 0x80 | (c & 0x3f));
        }
        return new NativeBytes(out);
    }
    function utf8Decode(bytes) {
        var out = '', chunk = '', i = 0, n = bytes.length;
        while (i < n) {
            var b0 = bytes[i++];
            if (b0 < 0x80) chunk += fromChar(b0);
            else if ((b0 & 0xe0) === 0xc0 && i < n) chunk += fromChar(((b0 & 0x1f) << 6) | (bytes[i++] & 0x3f));
            else if ((b0 & 0xf0) === 0xe0 && i + 1 < n) {
                chunk += fromChar(((b0 & 0x0f) << 12) | ((bytes[i++] & 0x3f) << 6) | (bytes[i++] & 0x3f));
            } else if ((b0 & 0xf8) === 0xf0 && i + 2 < n) {
                var cp = ((b0 & 0x07) << 18) | ((bytes[i++] & 0x3f) << 12) | ((bytes[i++] & 0x3f) << 6) | (bytes[i++] & 0x3f);
                cp -= 0x10000;
                chunk += fromChar(0xd800 + (cp >> 10), 0xdc00 + (cp & 0x3ff));
            } else chunk += '\ufffd';
            if (chunk.length >= 256) { out += chunk; chunk = ''; }
        }
        return out + chunk;
    }
    function readHostMeta() {
        var mlen = io(11, null, 0);
        if (mlen <= 0) return {status: 0, url: '', contentType: '', error: ''};
        var buf = new NativeBytes(mlen);
        io(11, buf, mlen);
        var mr = reader(buf);
        return {status: mr.int(), url: mr.string(), contentType: mr.string(), error: mr.string()};
    }
    var b64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
    scope.btoa = function btoa(data) {
        var s = str(data), i = 0, out = '';
        for (i = 0; i < s.length; i++) if (apply(charCode, s, [i]) > 0xff) throw new DOMException('InvalidCharacterError', 'InvalidCharacterError');
        for (i = 0; i < s.length; i += 3) {
            var a = apply(charCode, s, [i]), b = i + 1 < s.length ? apply(charCode, s, [i + 1]) : 0, c = i + 2 < s.length ? apply(charCode, s, [i + 2]) : 0;
            var n = (a << 16) | (b << 8) | c;
            out += b64[(n >> 18) & 63] + b64[(n >> 12) & 63] + (i + 1 < s.length ? b64[(n >> 6) & 63] : '=') + (i + 2 < s.length ? b64[n & 63] : '=');
        }
        return out;
    };
    scope.atob = function atob(data) {
        var s = str(data).replace(/[\t\n\f\r ]+/g, '');
        if (s.length % 4 === 1) throw new DOMException('InvalidCharacterError', 'InvalidCharacterError');
        if (s.length % 4 === 0) s = s.replace(/==?$/, '');
        var out = '', acc = 0, bits = 0;
        for (var i = 0; i < s.length; i++) {
            var idx = b64.indexOf(s[i]);
            if (idx < 0) throw new DOMException('InvalidCharacterError', 'InvalidCharacterError');
            acc = (acc << 6) | idx; bits += 6;
            if (bits >= 8) { bits -= 8; out += fromChar((acc >> bits) & 0xff); }
        }
        return out;
    };
    scope.structuredClone = function structuredClone(value, options) {
        if (!arguments.length) throw new NativeTypeError('structuredClone requires a value');
        return localClone(value, options, null, false).data;
    };
    var localBlobs = create(null), localBlobSeq = 0;
    function toBytes(part) {
        if (part instanceof Blob) return part._bytes;
        if (part instanceof NativeBuffer) return new NativeBytes(part);
        if (isView(part)) return new NativeBytes(part.buffer, part.byteOffset, part.byteLength);
        return utf8Encode(part === undefined || part === null ? '' : str(part));
    }
    function Blob(parts, options) {
        var chunks = [], total = 0, i;
        if (parts != null) {
            var list = fromArray(parts);
            for (i = 0; i < list.length; i++) {
                var b = toBytes(list[i]);
                chunks.push(b); total += b.length;
            }
        }
        var merged = new NativeBytes(total), off = 0;
        for (i = 0; i < chunks.length; i++) { apply(copy, merged, [chunks[i], off]); off += chunks[i].length; }
        this._bytes = merged;
        this.type = options && options.type !== undefined ? str(options.type).toLowerCase() : '';
    }
    define(Blob.prototype, 'size', {get: function () { return this._bytes.length; }});
    Blob.prototype.slice = function (start, end, contentType) {
        var len = this._bytes.length, a = start === undefined ? 0 : (start < 0 ? Math.max(len + start, 0) : Math.min(start, len));
        var b = end === undefined ? len : (end < 0 ? Math.max(len + end, 0) : Math.min(end, len));
        var sub = apply(slice, this._bytes, [a, Math.max(a, b)]);
        return new Blob([sub], {type: contentType || ''});
    };
    Blob.prototype.bytes = function () { return Promise.resolve(new NativeBytes(this._bytes)); };
    Blob.prototype.arrayBuffer = function () { return Promise.resolve(apply(slice, this._bytes, [0]).buffer); };
    Blob.prototype.text = function () { return Promise.resolve(utf8Decode(this._bytes)); };
    scope.Blob = Blob;
    function File(parts, name, options) {
        Blob.call(this, parts, options);
        this.name = str(name);
        this.lastModified = options && options.lastModified !== undefined ? +options.lastModified : time();
    }
    File.prototype = create(Blob.prototype);
    File.prototype.constructor = File;
    scope.File = File;
    function FileReaderSync() {}
    FileReaderSync.prototype.readAsArrayBuffer = function (blob) { return apply(slice, blob._bytes, [0]).buffer; };
    FileReaderSync.prototype.readAsText = function (blob) { return utf8Decode(blob._bytes); };
    FileReaderSync.prototype.readAsDataURL = function (blob) {
        var b = blob._bytes, bin = '';
        for (var i = 0; i < b.length; i++) bin += fromChar(b[i]);
        return 'data:' + (blob.type || 'application/octet-stream') + ';base64,' + scope.btoa(bin);
    };
    scope.FileReaderSync = FileReaderSync;
    // Library worker detection uses both the absence of Window and the
    // WorkerGlobalScope prototype chain. Only the host creates these globals.
    function EventTarget() {}
    function WorkerGlobalScope() { throw new NativeTypeError('Illegal constructor'); }
    function DedicatedWorkerGlobalScope() { throw new NativeTypeError('Illegal constructor'); }
    Object.setPrototypeOf(WorkerGlobalScope.prototype, EventTarget.prototype);
    Object.setPrototypeOf(DedicatedWorkerGlobalScope.prototype, WorkerGlobalScope.prototype);
    Object.setPrototypeOf(DedicatedWorkerGlobalScope, WorkerGlobalScope);
    define(DedicatedWorkerGlobalScope.prototype, Symbol.toStringTag, {value: 'DedicatedWorkerGlobalScope'});
    Object.setPrototypeOf(scope, DedicatedWorkerGlobalScope.prototype);
    scope.EventTarget = EventTarget;
    scope.WorkerGlobalScope = WorkerGlobalScope;
    scope.DedicatedWorkerGlobalScope = DedicatedWorkerGlobalScope;
    scope.self = scope;
    var meta = reader(input(io(0, null, 0)));
    scope.name = meta.string();
    scope.location = Object.freeze({href: meta.string(), origin: meta.string(), protocol: meta.string(),
        host: meta.string(), hostname: meta.string(), port: meta.string(), pathname: meta.string(),
        search: meta.string(), hash: meta.string(), toString: function () { return this.href; }});
    scope.origin = scope.location.origin;
    var workerSecure = scope.location.protocol === 'https:' || scope.location.protocol === 'file:' ||
        scope.location.protocol === 'blob:' || scope.location.protocol === 'data:' ||
        scope.location.hostname === 'localhost' || scope.location.hostname === '127.0.0.1' ||
        scope.location.hostname === '[::1]';
    define(scope, 'isSecureContext', {
        get: function () { return workerSecure; },
        enumerable: true, configurable: true
    });
    define(scope, 'crossOriginIsolated', {
        get: function () { return workerSecure && typeof SharedArrayBuffer === 'function'; },
        enumerable: true, configurable: true
    });
    meta = null;
    scope.postMessage = function postMessage(value, options) {
        if (arguments.length === 0) throw new NativeTypeError('postMessage requires a message');
        sendMessage(0, value, options, null);
    };
    scope.close = function close() { closed = true; io(3, null, 0); };
    function Event(type, options) {
        this.type = str(type); this.target = null; this.currentTarget = null;
        this.cancelable = !!(options && options.cancelable); this.defaultPrevented = false;
        this.isTrusted = false;
    }
    Event.prototype.preventDefault = function () { if (this.cancelable) this.defaultPrevented = true; };
    Event.prototype.stopImmediatePropagation = function () { this.stopped = true; };
    Event.prototype.stopPropagation = function () { this.stoppedPropagation = true; };
    function CustomEvent(type, options) {
        Event.call(this, type, options);
        this.detail = options && 'detail' in options ? options.detail : null;
    }
    CustomEvent.prototype = create(Event.prototype);
    CustomEvent.prototype.constructor = CustomEvent;
    scope.CustomEvent = CustomEvent;
    function MessageEvent(type, init) {
        Event.call(this, type, init); this.data = init ? init.data : null;
        this.origin = ''; this.source = null; this.ports = (init && init.ports) ? init.ports : []; this.lastEventId = '';
    }
    MessageEvent.prototype = create(Event.prototype);
    MessageEvent.prototype.constructor = MessageEvent;
    function ErrorEvent(type, init) {
        Event.call(this, type, init); this.message = init ? init.message : ''; this.error = init ? init.error : null;
        this.filename = scope.location.href; this.lineno = 0; this.colno = 0;
    }
    ErrorEvent.prototype = create(Event.prototype);
    ErrorEvent.prototype.constructor = ErrorEvent;
    function MessagePort() { throw new NativeTypeError('Illegal constructor'); }
    MessagePort.prototype = create(EventTarget.prototype);
    MessagePort.prototype.constructor = MessagePort;
    define(MessagePort.prototype, Symbol.toStringTag, {value: 'MessagePort'});
    // Routes > 0 are endpoints whose queues live in the document. Negative
    // routes are bridges for channels created here. Neither is script-visible.
    var routes = new NativeMap(), nextRoute = -1, states = new WeakMap();
    var weakGet = WeakMap.prototype.get, weakSet = WeakMap.prototype.set;
    function portState(port) { return apply(weakGet, states, [port]); }
    function receiver(port) {
        var state = portState(port);
        if (!state) throw new NativeTypeError('Illegal invocation');
        return state;
    }
    // Control frames share the same FIFO as data. The native write copies
    // synchronously, so a delivery credit needs no per-message clone writer.
    var header = new NativeBytes(13), headerView = new NativeView(header.buffer);
    var putInt = NativeView.prototype.setInt32;
    header[0] = 1;
    function control(id, code, other) {
        apply(putInt, headerView, [1, id, true]);
        apply(putInt, headerView, [5, code, true]);
        if (code === -5) apply(putInt, headerView, [9, other, true]);
        if (!closed && io(2, header, code === -5 ? 13 : 9) !== 1)
            throw new NativeRangeError('Worker message queue full');
    }
    function startPort(state) {
        if (state.closed || state.started) return;
        state.started = true;
        if (state.id > 0) control(state.id, -2);
        else schedulePort(state);
    }
    define(MessagePort.prototype, 'onmessage', {
        configurable: true, enumerable: true,
        get: function () { return receiver(this).handler; },
        set: function (handler) {
            var state = receiver(this);
            state.handler = typeof handler === 'function' ? handler : null;
            startPort(state);
        }
    });
    MessagePort.prototype.postMessage = function (message, options) {
        if (arguments.length === 0) throw new NativeTypeError('postMessage requires a message');
        var state = receiver(this);
        if (state.id > 0 && !state.closed) sendMessage(state.id, message, options, this);
        else if (state.peer && state.peer.id < 0) sendMessage(state.peer.id, message, options, this);
        else {
            var packet = localClone(message, options, this, true);
            if (state.peer && !state.closed) enqueue(state.peer, packet);
        }
    };
    MessagePort.prototype.start = function () { startPort(receiver(this)); };
    MessagePort.prototype.close = function () {
        var state = receiver(this);
        if (state.closed) return;
        state.closed = true;
        state.queue = [];
        var peer = state.peer;
        state.peer = null;
        if (peer) peer.peer = null;
        var id = state.id || (peer && peer.id);
        if (id) { apply(mapDelete, routes, [id]); control(id, -1); }
    };
    function MessageChannel() {
        if (!(this instanceof MessageChannel)) throw new NativeTypeError('MessageChannel requires new');
        var a = makePort(0), b = makePort(0);
        a.peer = b; b.peer = a;
        define(this, 'port1', {value: a.port, enumerable: true});
        define(this, 'port2', {value: b.port, enumerable: true});
    }
    scope.MessageChannel = MessageChannel;
    scope.Event = Event; scope.MessageEvent = MessageEvent; scope.ErrorEvent = ErrorEvent; scope.MessagePort = MessagePort;
    function makeTarget(target, isScope) {
        var map = create(null);
        target.addEventListener = function addEventListener(type, callback, options) {
            if (!callback) return;
            var entries = map[type] || (map[type] = []);
            for (var i = 0; i < entries.length; i++) if (entries[i].fn === callback) return;
            entries[entries.length] = {fn: callback, once: !!(options && options.once)};
        };
        target.removeEventListener = function removeEventListener(type, callback) {
            var entries = map[type];
            if (!entries) return;
            for (var i = 0; i < entries.length; i++) if (entries[i].fn === callback) {
                entries[i].fn = null; entries.splice(i, 1); return;
            }
        };
        return function dispatch(event) {
            event.currentTarget = target; event.target = target;
            var entries = (map[event.type] || []).slice();
            var handler = target['on' + event.type];
            if (typeof handler === 'function') {
                try {
                    if (isScope && event.type === 'error') {
                        if (apply(handler, target, [event.message, event.filename, event.lineno, event.colno, event.error]) === true)
                            event.preventDefault();
                    } else apply(handler, target, [event]);
                } catch (error) { report(error); }
            }
            for (var i = 0; !event.stopped && i < entries.length; i++) {
                var fn = entries[i].fn;
                if (!fn) continue;
                if (entries[i].once) target.removeEventListener(event.type, fn);
                try {
                    if (typeof fn === 'function') apply(fn, target, [event]);
                    else fn.handleEvent(event);
                } catch (error) { report(error); }
            }
            event.currentTarget = null;
            return !event.defaultPrevented;
        };
    }
    function makePort(id) {
        var port = create(MessagePort.prototype);
        var state = {port: port, id: id, closed: false, peer: null, handler: null, started: false,
            queue: [], head: 0, scheduled: false, dispatch: makeTarget(port, false)};
        apply(weakSet, states, [port, state]);
        port.dispatchEvent = state.dispatch;
        port.onmessageerror = null;
        if (id) apply(mapSet, routes, [id, state]);
        return state;
    }
    function enqueue(state, packet) {
        if (state.id < 0) {
            sendMessage(state.id, packet.data, packet.ports, null);
            return;
        }
        state.queue[state.queue.length] = packet;
        schedulePort(state);
    }
    function schedulePort(state) {
        if (state.started && !state.closed && !state.scheduled && state.head < state.queue.length) {
            state.scheduled = true;
            schedule(function () {
                state.scheduled = false;
                if (state.closed) return;
                var packet = state.queue[state.head];
                state.queue[state.head++] = undefined;
                if (state.head === state.queue.length) { state.head = 0; state.queue = []; }
                else if (state.head * 2 >= state.queue.length) {
                    state.queue = apply(arraySlice, state.queue, [state.head]);
                    state.head = 0;
                }
                var event = new MessageEvent('message', packet);
                event.isTrusted = true;
                state.dispatch(event);
                schedulePort(state);
            }, 0, false, []);
        }
    }
    function transfers(options, source, sequence) {
        var list = options && sequence && options[Symbol.iterator] != null ? options : options && options.transfer;
        var ports = [], buffers = [];
        if (list !== undefined && options != null) {
            var items = fromArray(list);
            for (var i = 0; i < items.length; i++) {
                var item = items[i], state = portState(item);
                if (state) {
                    if (state.closed || item === source || apply(indexOf, ports, [item]) !== -1) cloneError();
                    ports[ports.length] = item;
                } else {
                    try { apply(bufferSize, item, []); } catch (_) { cloneError(); }
                    if (apply(detached, item, []) || apply(indexOf, buffers, [item]) !== -1) cloneError();
                    buffers[buffers.length] = item;
                }
            }
        }
        return {ports: ports, buffers: buffers};
    }
    function validate(items) {
        var i;
        for (i = 0; i < items.buffers.length; i++) if (apply(detached, items.buffers[i], [])) cloneError();
        for (i = 0; i < items.ports.length; i++) if (portState(items.ports[i]).closed) cloneError();
    }
    function detach(items) {
        for (var i = 0; i < items.buffers.length; i++) apply(transfer, items.buffers[i], [0]);
    }
    function move(old, id) {
        var fresh = makePort(id);
        fresh.peer = old.peer;
        if (old.peer) old.peer.peer = fresh;
        fresh.queue = old.queue; fresh.head = old.head;
        fresh.fences = old.fences || 0;
        old.closed = true; old.peer = null; old.queue = [];
        return fresh;
    }
    function localClone(value, options, source, sequence) {
        var items = transfers(options, source, sequence), shared = [], ports = [];
        var w = writer(shared, items.ports);
        w.write(value, 0);
        validate(items);
        detach(items);
        for (var i = 0; i < items.ports.length; i++) {
            var old = portState(items.ports[i]);
            var fresh = move(old, old.id);
            if (old.id && old.started) { fresh.fences++; control(old.id, -4); }
            ports[i] = fresh.port;
        }
        return {data: reader(w.finish(), shared, ports).read(), ports: ports};
    }
    function sendMessage(id, value, options, source) {
        var items = transfers(options, source, true), ports = items.ports, ids = [], i;
        if (ports.length > 4096) cloneError();
        try {
            var w = writer(null, ports);
            w.byte(1); w.int(id); w.int(ports.length);
            for (i = 0; i < ports.length; i++) {
                ids[i] = portState(ports[i]).id || nextRoute--;
                w.int(ids[i]);
            }
            w.write(value, 0);
            validate(items);
            w.send();
            detach(items);
        } finally { io(6, null, 0); }
        var bridges = [];
        for (i = 0; i < ports.length; i++) {
            var old = portState(ports[i]);
            if (old.id) {
                old.closed = true;
                apply(mapDelete, routes, [old.id]);
            } else bridges[bridges.length] = move(old, ids[i]);
        }
        // These messages were cloned at post time; forward that snapshot,
        // preserving nested transfers before any subsequent peer sends.
        for (i = 0; i < bridges.length; i++) {
            var bridge = bridges[i];
            for (var j = bridge.head; j < bridge.queue.length; j++) enqueue(bridge, bridge.queue[j]);
            bridge.queue = []; bridge.head = 0;
        }
        // Once both ends of a worker-created channel have moved, the
        // document can link them directly and outlive this worker.
        for (i = 0; i < bridges.length; i++) {
            var a = bridges[i], b = a.peer;
            if (b && b.id < 0) {
                control(a.id, -5, b.id);
                apply(mapDelete, routes, [a.id]); apply(mapDelete, routes, [b.id]);
                a.peer = null; b.peer = null;
            }
        }
    }
    function receiveMessage(bytes) {
        var ports = [], r = reader(bytes, null, ports), id = r.int(), count = r.int();
        var state = id ? apply(mapGet, routes, [id]) : null;
        if (id && !state) return; // transferred back or closed while in flight
        if (count === -1) {
            apply(mapDelete, routes, [id]);
            if (state.peer) state.peer.peer = null;
            state.peer = null;
            return;
        }
        if (count === -4) { state.fences--; return; }
        if (id > 0 && (!state.started || state.fences)) return;
        var event;
        try {
            if (count < 0 || count > 4096) cloneError();
            for (var i = 0; i < count; i++) ports[i] = makePort(r.int()).port;
            event = new MessageEvent('message', {data: r.read(), ports: ports});
        } catch (_) { event = new MessageEvent('messageerror'); }
        event.isTrusted = true;
        if (!id) dispatch(event);
        else {
            control(id, -3);
            if (id > 0) state.dispatch(event);
            else if (state.peer) enqueue(state.peer, {data: event.data, ports: event.ports});
        }
    }
    var dispatch = makeTarget(scope, true);
    var reporting = false;
    function report(error) {
        var message = 'Worker error';
        try { message = str(error).slice(0, 4096); } catch (_) {}
        if (!reporting) {
            reporting = true;
            var event = new ErrorEvent('error', {message: message, error: error, cancelable: true});
            event.isTrusted = true;
            var send = dispatch(event);
            reporting = false;
            if (!send) return;
        }
        var packet = writer(); packet.byte(2); packet.string(message); packet.send();
    }
    scope.reportError = report;
    scope.dispatchEvent = dispatch;
    EventTarget.prototype.addEventListener = scope.addEventListener;
    EventTarget.prototype.removeEventListener = scope.removeEventListener;
    EventTarget.prototype.dispatchEvent = function (ev) { return true; };
    function AbortSignal() {
        this.aborted = false; this.reason = undefined; this.onabort = null;
        this._dispatch = makeTarget(this, false);
    }
    AbortSignal.prototype = create(EventTarget.prototype);
    AbortSignal.prototype.constructor = AbortSignal;
    AbortSignal.prototype.throwIfAborted = function () { if (this.aborted) throw this.reason; };
    AbortSignal.abort = function (reason) {
        var s = new AbortSignal(); s.aborted = true;
        s.reason = reason === undefined ? new DOMException('The operation was aborted.', 'AbortError') : reason;
        return s;
    };
    function AbortController() { this.signal = new AbortSignal(); }
    AbortController.prototype.abort = function (reason) {
        if (this.signal.aborted) return;
        this.signal.aborted = true;
        this.signal.reason = reason === undefined ? new DOMException('The operation was aborted.', 'AbortError') : reason;
        var ev = new Event('abort'); ev.isTrusted = true;
        this.signal._dispatch(ev);
    };
    scope.AbortSignal = AbortSignal;
    scope.AbortController = AbortController;
    function parseUrlParts(input, base) {
        var payload = base !== undefined ? str(input) + '\u0000' + str(base) : str(input);
        var enc = utf8Encode(payload);
        var n = io(13, enc, enc.length);
        if (n < 0) return null;
        var out = new NativeBytes(n);
        io(10, out, n);
        var r = reader(out);
        return {
            href: r.string(), origin: r.string(), protocol: r.string(), username: r.string(), password: r.string(),
            host: r.string(), hostname: r.string(), port: r.string(), pathname: r.string(), search: r.string(), hash: r.string()
        };
    }
    var iterSym = typeof Symbol === 'function' ? Symbol.iterator : null;
    function makeIterator(nextFn) {
        var it = { next: nextFn };
        if (iterSym) it[iterSym] = function () { return this; };
        return it;
    }
    function decodeParam(s) {
        var r = s.replace(/\+/g, ' ');
        try { return decodeURIComponent(r); } catch (_) { return r; }
    }
    function readInitPair(p) {
        if (!p || typeof p !== 'object') throw new NativeTypeError('URLSearchParams pair must be an iterable of 2 items');
        var pair = array(p) ? p : (iterSym && typeof p[iterSym] === 'function') ? fromArray(p) : p;
        if (pair.length !== 2) throw new NativeTypeError('URLSearchParams pair must have 2 elements');
        return [str(pair[0]), str(pair[1])];
    }
    function forEachInitPair(init, fn) {
        if (array(init)) {
            for (var i = 0; i < init.length; i++) fn(readInitPair(init[i]));
        } else {
            var it = init[iterSym](), step;
            while (!(step = it.next()).done) fn(readInitPair(step.value));
        }
    }
    function URLSearchParams(init) {
        this._entries = [];
        if (init === undefined || init === null) return;
        if (typeof init !== 'object' && typeof init !== 'function') {
            var q = str(init);
            if (q[0] === '?') q = q.slice(1);
            if (q) {
                var parts = q.split('&');
                for (var i = 0; i < parts.length; i++) {
                    if (!parts[i]) continue;
                    var eq = parts[i].indexOf('=');
                    var k = eq < 0 ? parts[i] : parts[i].slice(0, eq), v = eq < 0 ? '' : parts[i].slice(eq + 1);
                    this._entries.push([decodeParam(k), decodeParam(v)]);
                }
            }
        } else if (init instanceof URLSearchParams || array(init._entries)) {
            for (var m = 0; m < init._entries.length; m++) {
                this._entries.push([str(init._entries[m][0]), str(init._entries[m][1])]);
            }
        } else if (array(init) || (iterSym && typeof init[iterSym] === 'function')) {
            var entries = this._entries;
            forEachInitPair(init, function (p) { entries.push(p); });
        } else {
            var ks = keys(init);
            for (var j = 0; j < ks.length; j++) this._entries.push([str(ks[j]), str(init[ks[j]])]);
        }
    }
    function makeSearchIterator(params, kind) {
        var idx = 0;
        return makeIterator(function () {
            var list = params._entries;
            if (idx >= list.length) return { value: undefined, done: true };
            var e = list[idx++];
            var val = kind === 0 ? e[0] : kind === 1 ? e[1] : [e[0], e[1]];
            return { value: val, done: false };
        });
    }
    URLSearchParams.prototype.append = function (n, v) { this._entries.push([str(n), str(v)]); };
    URLSearchParams.prototype.delete = function (n, v) {
        var k = str(n);
        if (arguments.length >= 2 && v !== undefined) {
            var val = str(v);
            this._entries = this._entries.filter(function (e) { return e[0] !== k || e[1] !== val; });
        } else {
            this._entries = this._entries.filter(function (e) { return e[0] !== k; });
        }
    };
    URLSearchParams.prototype.get = function (n) { var k = str(n); for (var i = 0; i < this._entries.length; i++) if (this._entries[i][0] === k) return this._entries[i][1]; return null; };
    URLSearchParams.prototype.getAll = function (n) { var k = str(n), r = []; for (var i = 0; i < this._entries.length; i++) if (this._entries[i][0] === k) r.push(this._entries[i][1]); return r; };
    URLSearchParams.prototype.has = function (n, v) {
        var k = str(n);
        if (arguments.length >= 2 && v !== undefined) {
            var val = str(v);
            for (var i = 0; i < this._entries.length; i++) {
                if (this._entries[i][0] === k && this._entries[i][1] === val) return true;
            }
            return false;
        }
        return this.get(n) !== null;
    };
    URLSearchParams.prototype.set = function (n, v) {
        var k = str(n), val = str(v), found = false, out = [];
        for (var i = 0; i < this._entries.length; i++) {
            if (this._entries[i][0] === k) { if (!found) { out.push([k, val]); found = true; } }
            else out.push(this._entries[i]);
        }
        if (!found) out.push([k, val]);
        this._entries = out;
    };
    URLSearchParams.prototype.sort = function () {
        var indexed = [];
        for (var i = 0; i < this._entries.length; i++) indexed.push([this._entries[i], i]);
        indexed.sort(function (a, b) {
            return a[0][0] < b[0][0] ? -1 : a[0][0] > b[0][0] ? 1 : a[1] - b[1];
        });
        for (var j = 0; j < indexed.length; j++) this._entries[j] = indexed[j][0];
    };
    URLSearchParams.prototype.entries = function () { return makeSearchIterator(this, 2); };
    URLSearchParams.prototype.keys = function () { return makeSearchIterator(this, 0); };
    URLSearchParams.prototype.values = function () { return makeSearchIterator(this, 1); };
    if (iterSym) URLSearchParams.prototype[iterSym] = URLSearchParams.prototype.entries;
    define(URLSearchParams.prototype, 'size', { get: function () { return this._entries.length; }, enumerable: true, configurable: true });
    URLSearchParams.prototype.forEach = function (cb, thisArg) { for (var i = 0; i < this._entries.length; i++) apply(cb, thisArg, [this._entries[i][1], this._entries[i][0], this]); };
    URLSearchParams.prototype.toString = function () {
        var out = [];
        for (var i = 0; i < this._entries.length; i++) out.push(encodeURIComponent(this._entries[i][0]) + '=' + encodeURIComponent(this._entries[i][1]));
        return out.join('&');
    };
    scope.URLSearchParams = URLSearchParams;
    function URL(url, base) {
        var parts = parseUrlParts(url, base);
        if (!parts) throw new NativeTypeError('Invalid URL');
        this.href = parts.href; this.origin = parts.origin; this.protocol = parts.protocol;
        this.username = parts.username; this.password = parts.password;
        this.host = parts.host; this.hostname = parts.hostname; this.port = parts.port;
        this.pathname = parts.pathname; this.search = parts.search; this.hash = parts.hash;
        this.searchParams = new URLSearchParams(parts.search);
    }
    URL.prototype.toString = function () { return this.href; };
    URL.prototype.toJSON = function () { return this.href; };
    URL.canParse = function (url, base) { return parseUrlParts(url, base) !== null; };
    URL.parse = function (url, base) { try { return new URL(url, base); } catch (_) { return null; } };
    URL.createObjectURL = function (blob) {
        var u = 'blob:' + scope.origin + '/worker-' + (++localBlobSeq);
        localBlobs[u] = blob;
        return u;
    };
    URL.revokeObjectURL = function (u) { delete localBlobs[str(u)]; };
    scope.URL = URL;
    function Headers(init) {
        this._map = create(null);
        if (init instanceof Headers) {
            var ks = keys(init._map);
            for (var i = 0; i < ks.length; i++) this._map[ks[i]] = init._map[ks[i]].slice();
        } else if (array(init) || (iterSym && init && typeof init === 'object' && typeof init[iterSym] === 'function')) {
            var self = this;
            forEachInitPair(init, function (p) { self.append(p[0], p[1]); });
        } else if (init && typeof init === 'object') {
            var k = keys(init);
            for (var j = 0; j < k.length; j++) this.set(k[j], init[k[j]]);
        }
    }
    function makeHeadersIterator(headers, kind) {
        var ks = keys(headers._map).sort(), idx = 0;
        return makeIterator(function () {
            while (idx < ks.length) {
                var k = ks[idx++], e = headers._map[k];
                if (!e) continue;
                var val = kind === 0 ? k : kind === 1 ? e[1] : [k, e[1]];
                return { value: val, done: false };
            }
            return { value: undefined, done: true };
        });
    }
    Headers.prototype.set = function (n, v) { this._map[str(n).toLowerCase()] = [str(n), str(v)]; };
    Headers.prototype.append = function (n, v) {
        var k = str(n).toLowerCase();
        if (this._map[k]) this._map[k][1] += ', ' + str(v);
        else this._map[k] = [str(n), str(v)];
    };
    Headers.prototype.get = function (n) { var e = this._map[str(n).toLowerCase()]; return e ? e[1] : null; };
    Headers.prototype.has = function (n) { return !!this._map[str(n).toLowerCase()]; };
    Headers.prototype.delete = function (n) { delete this._map[str(n).toLowerCase()]; };
    Headers.prototype.entries = function () { return makeHeadersIterator(this, 2); };
    Headers.prototype.keys = function () { return makeHeadersIterator(this, 0); };
    Headers.prototype.values = function () { return makeHeadersIterator(this, 1); };
    if (iterSym) Headers.prototype[iterSym] = Headers.prototype.entries;
    Headers.prototype.forEach = function (cb, thisArg) {
        var ks = keys(this._map).sort();
        for (var i = 0; i < ks.length; i++) {
            var k = ks[i], e = this._map[k];
            if (e) apply(cb, thisArg, [e[1], k, this]);
        }
    };
    scope.Headers = Headers;
    function Request(input, init) {
        if (input instanceof Request) {
            this.url = input.url; this.method = input.method; this.headers = new Headers(input.headers);
            this._body = input._body; this.signal = input.signal;
        } else {
            this.url = str(input); this.method = 'GET'; this.headers = new Headers();
            this._body = null; this.signal = null;
        }
        if (init) {
            if (init.method) this.method = str(init.method).toUpperCase();
            if (init.headers) this.headers = new Headers(init.headers);
            if (init.body !== undefined && init.body !== null) this._body = toBytes(init.body);
            if (init.signal) this.signal = init.signal;
        }
    }
    scope.Request = Request;
    function Response(body, init) {
        this.status = init && init.status !== undefined ? (init.status | 0) : 200;
        this.ok = this.status >= 200 && this.status < 300;
        this.statusText = init && init.statusText !== undefined ? str(init.statusText) : '';
        this.url = init && init.url !== undefined ? str(init.url) : '';
        this.headers = new Headers(init && init.headers);
        this.bodyUsed = false;
        this._bytes = body == null ? new NativeBytes(0) : toBytes(body);
    }
    Response.prototype.arrayBuffer = function () { this.bodyUsed = true; return Promise.resolve(apply(slice, this._bytes, [0]).buffer); };
    Response.prototype.bytes = function () { this.bodyUsed = true; return Promise.resolve(new NativeBytes(this._bytes)); };
    Response.prototype.text = function () { this.bodyUsed = true; return Promise.resolve(utf8Decode(this._bytes)); };
    Response.prototype.json = function () { var selfResp = this; return this.text().then(function (t) { return JSON.parse(t); }); };
    Response.prototype.blob = function () { this.bodyUsed = true; return Promise.resolve(new Blob([this._bytes], {type: this.headers.get('content-type') || ''})); };
    Response.prototype.clone = function () { return new Response(apply(slice, this._bytes, [0]), {status: this.status, statusText: this.statusText, url: this.url, headers: this.headers}); };
    scope.Response = Response;
    scope.fetch = function fetch(input, init) {
        try {
            var req = new Request(input, init);
            if (req.signal && req.signal.aborted) return Promise.reject(req.signal.reason || new DOMException('Aborted', 'AbortError'));
            if (req.url.indexOf('blob:') === 0 && localBlobs[req.url]) {
                var lb = localBlobs[req.url];
                return Promise.resolve(new Response(lb._bytes, {status: 200, url: req.url, headers: lb.type ? {'content-type': lb.type} : {}}));
            }
            var w = writer();
            w.string(req.url); w.string(req.method);
            var hKeys = keys(req.headers._map);
            w.int(hKeys.length);
            for (var i = 0; i < hKeys.length; i++) { var he = req.headers._map[hKeys[i]]; w.string(he[0]); w.string(he[1]); }
            if (req._body && req._body.length > 0) {
                w.byte(1);
                var rb = req._body;
                for (var bi = 0; bi < rb.length; bi++) w.byte(rb[bi]);
            } else w.byte(0);
            var reqBytes = w.finish();
            var bodyLen = io(9, reqBytes, reqBytes.length);
            var meta = readHostMeta();
            if (bodyLen < 0) return Promise.reject(new NativeTypeError(meta.error || 'Failed to fetch'));
            var body = new NativeBytes(bodyLen);
            if (bodyLen > 0) io(10, body, bodyLen);
            var hdrs = meta.contentType ? {'content-type': meta.contentType} : {};
            return Promise.resolve(new Response(body, {status: meta.status, url: meta.url, headers: hdrs}));
        } catch (err) {
            return Promise.reject(err);
        }
    };
    scope.importScripts = function importScripts() {
        for (var i = 0; i < arguments.length; i++) {
            var uBytes = utf8Encode(str(arguments[i]));
            var sid = io(8, uBytes, uBytes.length);
            if (sid < 0) {
                var meta = readHostMeta();
                throw new DOMException(meta.error || 'Failed to load script', 'NetworkError');
            }
            $browser_execute_classic_script(sid, undefined);
        }
    };
    function formatConsoleArg(arg) {
        try {
            return str(arg);
        } catch (_) {
            try {
                if (arg && typeof arg === 'object' && typeof arg.message === 'string') {
                    var name = typeof arg.name === 'string' ? arg.name : 'Error';
                    return arg.message ? (name + ': ' + arg.message) : name;
                }
            } catch (_) {}
            try {
                return apply(tagOf, arg, []);
            } catch (_) {
                return '[unprintable]';
            }
        }
    }
    function emitConsole(level, args) {
        var parts = [];
        for (var i = 0; i < args.length; i++) parts.push(formatConsoleArg(args[i]));
        var text = parts.join(' ');
        if (text.length > 16384) text = apply(substring, text, [0, 16384]);
        var enc = utf8Encode(text);
        var n = 1 + enc.length;
        if (n > 65536) n = 65536;
        var buf = new NativeBytes(n);
        buf[0] = level;
        if (n > 1) apply(copy, buf, [n - 1 < enc.length ? apply(slice, enc, [0, n - 1]) : enc, 1]);
        io(16, buf, n);
    }
    scope.console = {
        log: function () { emitConsole(0, arguments); },
        info: function () { emitConsole(1, arguments); },
        warn: function () { emitConsole(2, arguments); },
        error: function () { emitConsole(3, arguments); },
        debug: function () { emitConsole(4, arguments); },
        trace: function () {}, dir: function () {}, assert: function () {},
        time: function () {}, timeEnd: function () {}
    };
    scope.crypto = {
        getRandomValues: function (arr) {
            if (!isView(arr)) throw new NativeTypeError('Expected an ArrayBufferView');
            var total = arr.byteLength;
            if (total > 65536) throw new DOMException('QuotaExceededError', 'QuotaExceededError');
            if (total > 0) {
                var tmp = new NativeBytes(total);
                io(12, tmp, total);
                apply(copy, new NativeBytes(arr.buffer, arr.byteOffset, total), [tmp]);
            }
            return arr;
        },
        randomUUID: function () {
            var b = new NativeBytes(16);
            io(12, b, 16);
            b[6] = (b[6] & 0x0f) | 0x40; b[8] = (b[8] & 0x3f) | 0x80;
            var hex = '';
            for (var i = 0; i < 16; i++) {
                var h = b[i].toString(16);
                hex += h.length === 1 ? '0' + h : h;
                if (i === 3 || i === 5 || i === 7 || i === 9) hex += '-';
            }
            return hex;
        }
    };
    scope.navigator = {
        hardwareConcurrency: Math.max(1, io(14, null, 0)),
        userAgent: 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36',
        language: 'en-US',
        languages: ['en-US', 'en'],
        onLine: true,
        platform: 'Linux x86_64'
    };
    var perfBuf = new NativeBytes(8), perfView = new NativeView(perfBuf.buffer, perfBuf.byteOffset, 8);
    var workerTimeOrigin = io(17, perfBuf, 8) === 8 ? apply(getFloat, perfView, [0, true]) : time();
    scope.performance = {
        timeOrigin: workerTimeOrigin,
        now: function now() {
            if (io(15, perfBuf, 8) === 8) return apply(getFloat, perfView, [0, true]);
            return io(15, null, 0) / 1000.0;
        },
        mark: function () {},
        clearMarks: function () {},
        measure: function () {},
        clearMeasures: function () {},
        getEntries: function () { return []; },
        getEntriesByName: function () { return []; },
        getEntriesByType: function () { return []; },
        toJSON: function () { return {timeOrigin: workerTimeOrigin}; }
    };
    scope.queueMicrotask = function queueMicrotask(fn) {
        if (typeof fn !== 'function') throw new NativeTypeError("Failed to execute 'queueMicrotask': parameter 1 is not of type 'Function'.");
        apply(promiseThen, apply(promiseResolve, NativePromise, []), [fn]);
    };
    scope.dispatchEvent = dispatch;
    scope.onmessage = null; scope.onmessageerror = null; scope.onerror = null;
    // The parent sleeps until the next deadline or message. A zero-byte task
    // asks for one due timer. Promise jobs run between tasks in the native entry.
    var timers = [], serial = 0;
    function nextTimer() {
        var next = -1;
        for (var i = 0; i < timers.length; i++)
            if (next < 0 || timers[i].at < timers[next].at) next = i;
        return next;
    }
    function arm() {
        var next = nextTimer(), delay = next < 0 ? -1 : Math.max(0, timers[next].at - time());
        io(4, null, delay | 0);
    }
    function schedule(fn, delay, repeat, args) {
        if (typeof fn !== 'function') throw new NativeTypeError('Worker timer requires a function');
        if (timers.length >= 4096) throw new NativeRangeError('Too many worker timers');
        delay = Math.max(0, Math.min(268435455, delay | 0));
        var timer = {id: ++serial, fn: fn, args: args, delay: delay, repeat: repeat, at: time() + delay};
        timers[timers.length] = timer; arm(); return timer.id;
    }
    scope.setTimeout = function setTimeout(fn, delay) { return schedule(fn, delay, false, Array.prototype.slice.call(arguments, 2)); };
    scope.setInterval = function setInterval(fn, delay) { return schedule(fn, delay, true, Array.prototype.slice.call(arguments, 2)); };
    scope.clearTimeout = scope.clearInterval = function (id) {
        for (var i = 0; i < timers.length; i++) if (timers[i].id === id) { timers.splice(i, 1); arm(); return; }
    };
    return function turn(error) {
        var size = io(0, null, 0);
        if (size === -2) { arm(); return; }
        if (size === -1) report(error);
        else if (size > 0) receiveMessage(input(size));
        else {
            var index = nextTimer();
            if (index >= 0 && timers[index].at <= time()) {
                var timer = timers[index];
                if (timer.repeat) timer.at = time() + timer.delay;
                else timers.splice(index, 1);
                try { apply(timer.fn, scope, timer.args); } catch (err) { report(err); }
            }
        }
        arm();
    };
})(globalThis);
