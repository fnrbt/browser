(function () {
    "use strict";
    var g = globalThis;
    var activeContexts = [];
    var argsBuf = new Float64Array(16);

    function call(ctxId, op, arg) { return $browser_webgl_call(ctxId, op, arg); }
    function stageView(ctxId, view) {
        if (!view) return 0;
        var u8 = (view instanceof Uint8Array) ? view
            : (view.buffer ? new Uint8Array(view.buffer, view.byteOffset || 0, view.byteLength)
            : new Uint8Array(view));
        return $browser_webgl_stage(ctxId, u8, u8.byteLength);
    }
    function readStagedString(ctxId, len) {
        if (len <= 0) return "";
        var u8 = new Uint8Array(len);
        call(ctxId, 101, u8);
        var s = "";
        for (var i = 0; i < len; i++) s += String.fromCharCode(u8[i]);
        return s;
    }
    function a1(x) { argsBuf[0] = x; return argsBuf; }
    function a2(x, y) { argsBuf[0] = x; argsBuf[1] = y; return argsBuf; }
    function a3(x, y, z) { argsBuf[0] = x; argsBuf[1] = y; argsBuf[2] = z; return argsBuf; }
    function a4(x, y, z, w) { argsBuf[0] = x; argsBuf[1] = y; argsBuf[2] = z; argsBuf[3] = w; return argsBuf; }
    function a5(x, y, z, w, v) { argsBuf[0] = x; argsBuf[1] = y; argsBuf[2] = z; argsBuf[3] = w; argsBuf[4] = v; return argsBuf; }
    function a6(x, y, z, w, v, u) { argsBuf[0] = x; argsBuf[1] = y; argsBuf[2] = z; argsBuf[3] = w; argsBuf[4] = v; argsBuf[5] = u; return argsBuf; }
    function a8(x, y, z, w, v, u, t, s) {
        argsBuf[0] = x; argsBuf[1] = y; argsBuf[2] = z; argsBuf[3] = w;
        argsBuf[4] = v; argsBuf[5] = u; argsBuf[6] = t; argsBuf[7] = s;
        return argsBuf;
    }
    function a10(x0, x1, x2, x3, x4, x5, x6, x7, x8, x9) {
        argsBuf[0] = x0; argsBuf[1] = x1; argsBuf[2] = x2; argsBuf[3] = x3; argsBuf[4] = x4;
        argsBuf[5] = x5; argsBuf[6] = x6; argsBuf[7] = x7; argsBuf[8] = x8; argsBuf[9] = x9;
        return argsBuf;
    }
    function hId(h) { return h ? h._id : 0; }
    function markDirty(ctx) { ctx._dirty = true; }

    function WebGLBuffer(id) { this._id = id; }
    function WebGLTexture(id) { this._id = id; }
    function WebGLShader(id) { this._id = id; }
    function WebGLProgram(id) { this._id = id; }
    function WebGLUniformLocation(id) { this._id = id; }
    function WebGLFramebuffer(id) { this._id = id; }
    function WebGLRenderbuffer(id) { this._id = id; }
    function WebGLVertexArrayObject(id) { this._id = id; }
    function WebGLSampler(id) { this._id = id; }

    var CONSTS = {
        DEPTH_BUFFER_BIT: 0x0100, STENCIL_BUFFER_BIT: 0x0400, COLOR_BUFFER_BIT: 0x4000,
        POINTS: 0, LINES: 1, LINE_LOOP: 2, LINE_STRIP: 3, TRIANGLES: 4, TRIANGLE_STRIP: 5, TRIANGLE_FAN: 6,
        ZERO: 0, ONE: 1, SRC_COLOR: 0x0300, ONE_MINUS_SRC_COLOR: 0x0301,
        SRC_ALPHA: 0x0302, ONE_MINUS_SRC_ALPHA: 0x0303, DST_ALPHA: 0x0304, ONE_MINUS_DST_ALPHA: 0x0305,
        DST_COLOR: 0x0306, ONE_MINUS_DST_COLOR: 0x0307,
        CONSTANT_COLOR: 0x8001, ONE_MINUS_CONSTANT_COLOR: 0x8002,
        CONSTANT_ALPHA: 0x8003, ONE_MINUS_CONSTANT_ALPHA: 0x8004,
        FUNC_ADD: 0x8006, MIN: 0x8007, MAX: 0x8008, FUNC_SUBTRACT: 0x800A, FUNC_REVERSE_SUBTRACT: 0x800B,
        NEVER: 0x0200, LESS: 0x0201, EQUAL: 0x0202, LEQUAL: 0x0203,
        GREATER: 0x0204, NOTEQUAL: 0x0205, GEQUAL: 0x0206, ALWAYS: 0x0207,
        FRONT: 0x0404, BACK: 0x0405, FRONT_AND_BACK: 0x0408, CW: 0x0900, CCW: 0x0901,
        CULL_FACE: 0x0B44, DEPTH_TEST: 0x0B71, STENCIL_TEST: 0x0B90, DITHER: 0x0BD0,
        BLEND: 0x0BE2, SCISSOR_TEST: 0x0C11, POLYGON_OFFSET_FILL: 0x8037,
        BYTE: 0x1400, UNSIGNED_BYTE: 0x1401, SHORT: 0x1402, UNSIGNED_SHORT: 0x1403,
        INT: 0x1404, UNSIGNED_INT: 0x1405, FLOAT: 0x1406, HALF_FLOAT: 0x140B,
        DEPTH_COMPONENT: 0x1902, RED: 0x1903, ALPHA: 0x1906, RGB: 0x1907, RGBA: 0x1908,
        LUMINANCE: 0x1909, LUMINANCE_ALPHA: 0x190A, RG: 0x8227,
        R8: 0x8229, RG8: 0x822B, RGB8: 0x8051, RGBA8: 0x8058, SRGB8_ALPHA8: 0x8C43,
        RGBA16F: 0x881A, RGBA32F: 0x8814, RGB16F: 0x881B, RGB32F: 0x8815,
        R16F: 0x822D, R32F: 0x822E, RG16F: 0x822F, RG32F: 0x8230,
        R8I: 0x8231, R8UI: 0x8232, R16I: 0x8233, R16UI: 0x8234, R32I: 0x8235, R32UI: 0x8236,
        RG8I: 0x8237, RG8UI: 0x8238, RG16I: 0x8239, RG16UI: 0x823A, RG32I: 0x823B, RG32UI: 0x823C,
        RGBA8I: 0x8D8E, RGBA8UI: 0x8D7C, RGBA16I: 0x8D88, RGBA16UI: 0x8D76, RGBA32I: 0x8D82, RGBA32UI: 0x8D70,
        RGB10_A2: 0x8059, R11F_G11F_B10F: 0x8C3A,
        DEPTH_COMPONENT16: 0x81A5, DEPTH_COMPONENT24: 0x81A6, DEPTH_COMPONENT32F: 0x8CAC,
        DEPTH24_STENCIL8: 0x88F0, DEPTH32F_STENCIL8: 0x8CAD, DEPTH_STENCIL: 0x84F9,
        RED_INTEGER: 0x8D94, RG_INTEGER: 0x8228, RGB_INTEGER: 0x8D98, RGBA_INTEGER: 0x8D99,
        UNSIGNED_SHORT_4_4_4_4: 0x8033, UNSIGNED_SHORT_5_5_5_1: 0x8034, UNSIGNED_SHORT_5_6_5: 0x8363,
        UNSIGNED_INT_24_8: 0x84FA, UNSIGNED_INT_2_10_10_10_REV: 0x8368, UNSIGNED_INT_10F_11F_11F_REV: 0x8C3B,
        FLOAT_32_UNSIGNED_INT_24_8_REV: 0x8DAD,
        UNPACK_ALIGNMENT: 0x0CF5, PACK_ALIGNMENT: 0x0D05,
        UNPACK_FLIP_Y_WEBGL: 0x9240, UNPACK_PREMULTIPLY_ALPHA_WEBGL: 0x9241,
        ARRAY_BUFFER: 0x8892, ELEMENT_ARRAY_BUFFER: 0x8893,
        COPY_READ_BUFFER: 0x8F36, COPY_WRITE_BUFFER: 0x8F37,
        PIXEL_PACK_BUFFER: 0x88EB, PIXEL_UNPACK_BUFFER: 0x88EC, UNIFORM_BUFFER: 0x8A11,
        STREAM_DRAW: 0x88E0, STATIC_DRAW: 0x88E4, DYNAMIC_DRAW: 0x88E8,
        TEXTURE_2D: 0x0DE1, TEXTURE_CUBE_MAP: 0x8513, TEXTURE_3D: 0x806F, TEXTURE_2D_ARRAY: 0x8C1A,
        TEXTURE_MAG_FILTER: 0x2800, TEXTURE_MIN_FILTER: 0x2801,
        TEXTURE_WRAP_S: 0x2802, TEXTURE_WRAP_T: 0x2803, TEXTURE_WRAP_R: 0x8072,
        NEAREST: 0x2600, LINEAR: 0x2601,
        NEAREST_MIPMAP_NEAREST: 0x2700, LINEAR_MIPMAP_NEAREST: 0x2701,
        NEAREST_MIPMAP_LINEAR: 0x2702, LINEAR_MIPMAP_LINEAR: 0x2703,
        REPEAT: 0x2901, CLAMP_TO_EDGE: 0x812F, MIRRORED_REPEAT: 0x8370,
        FRAGMENT_SHADER: 0x8B30, VERTEX_SHADER: 0x8B31,
        DELETE_STATUS: 0x8B80, COMPILE_STATUS: 0x8B81, LINK_STATUS: 0x8B82, VALIDATE_STATUS: 0x8B83,
        ATTACHED_SHADERS: 0x8B85, ACTIVE_UNIFORMS: 0x8B86, ACTIVE_ATTRIBUTES: 0x8B89,
        INVALID_INDEX: 0xFFFFFFFF,
        FRAMEBUFFER: 0x8D40, READ_FRAMEBUFFER: 0x8CA8, DRAW_FRAMEBUFFER: 0x8CA9, RENDERBUFFER: 0x8D41,
        COLOR_ATTACHMENT0: 0x8CE0, DEPTH_ATTACHMENT: 0x8D00,
        STENCIL_ATTACHMENT: 0x8D20, DEPTH_STENCIL_ATTACHMENT: 0x821A,
        FRAMEBUFFER_COMPLETE: 0x8CD5,
        VENDOR: 0x1F00, RENDERER: 0x1F01, VERSION: 0x1F02, EXTENSIONS: 0x1F03,
        SHADING_LANGUAGE_VERSION: 0x8B8C,
        MAX_TEXTURE_SIZE: 0x0D33, MAX_VERTEX_ATTRIBS: 0x8869,
        MAX_TEXTURE_IMAGE_UNITS: 0x8872, MAX_COMBINED_TEXTURE_IMAGE_UNITS: 0x8B4D,
        MAX_UNIFORM_BUFFER_BINDINGS: 0x8A2F,
        CURRENT_PROGRAM: 0x8B8D, ARRAY_BUFFER_BINDING: 0x8894,
        ELEMENT_ARRAY_BUFFER_BINDING: 0x8895, FRAMEBUFFER_BINDING: 0x8CA6,
        NO_ERROR: 0, INVALID_ENUM: 0x0500, INVALID_VALUE: 0x0501,
        INVALID_OPERATION: 0x0502, OUT_OF_MEMORY: 0x0505, INVALID_FRAMEBUFFER_OPERATION: 0x0506
    };
    for (var ti = 0; ti < 32; ti++) CONSTS["TEXTURE" + ti] = 0x84C0 + ti;

    function WebGL2RenderingContext(canvas, ctxId, w, h) {
        this.canvas = canvas;
        this._id = ctxId;
        this._w = w;
        this._h = h;
        this._dirty = false;
        this._disposed = false;
        this._unpackAlign = 4;
        this._packAlign = 4;
        this.currentProgram = null;
        this.currentArrayBufferBinding = null;
        this.currentElementArrayBufferBinding = null;
        this.currentPixelPackBufferBinding = null;
        this.currentPixelUnpackBufferBinding = null;
    }

    function sliceBytes(data, srcOffset, srcLength) {
        if (!data) return null;
        if (ArrayBuffer.isView(data)) {
            var bpe = data.BYTES_PER_ELEMENT || 1;
            var off = srcOffset ? (srcOffset | 0) : 0;
            var byteOff = (data.byteOffset || 0) + off * bpe;
            var avail = Math.max(0, data.byteLength - off * bpe);
            var byteLen = (srcLength !== undefined && srcLength !== null)
                ? Math.max(0, Math.min((srcLength | 0) * bpe, avail))
                : avail;
            return new Uint8Array(data.buffer, byteOff, byteLen);
        }
        if (data instanceof ArrayBuffer) {
            var abOff = srcOffset ? (srcOffset | 0) : 0;
            var abAvail = Math.max(0, data.byteLength - abOff);
            var abLen = (srcLength !== undefined && srcLength !== null)
                ? Math.max(0, Math.min(srcLength | 0, abAvail))
                : abAvail;
            return new Uint8Array(data, abOff, abLen);
        }
        return new Uint8Array(data);
    }

    function sliceF32(data, srcOffset, srcLength) {
        if (!data) return null;
        if (data instanceof Float32Array) {
            var off = srcOffset ? (srcOffset | 0) : 0;
            if (off === 0 && (srcLength === undefined || srcLength === null)) return data;
            var avail = Math.max(0, data.length - off);
            var len = (srcLength !== undefined && srcLength !== null)
                ? Math.max(0, Math.min(srcLength | 0, avail))
                : avail;
            return new Float32Array(data.buffer, data.byteOffset + off * 4, len);
        }
        var arr = new Float32Array(data);
        var o = srcOffset ? (srcOffset | 0) : 0;
        if (o === 0 && (srcLength === undefined || srcLength === null)) return arr;
        return arr.subarray(o, (srcLength !== undefined && srcLength !== null) ? o + (srcLength | 0) : undefined);
    }

    function sliceTyped(data, srcOffset, srcLength) {
        if (!data) return null;
        if (ArrayBuffer.isView(data)) {
            var bpe = data.BYTES_PER_ELEMENT || 1;
            var off = srcOffset ? (srcOffset | 0) : 0;
            if (off === 0 && (srcLength === undefined || srcLength === null)) return data;
            var avail = Math.max(0, Math.floor(data.byteLength / bpe) - off);
            var len = (srcLength !== undefined && srcLength !== null)
                ? Math.max(0, Math.min(srcLength | 0, avail))
                : avail;
            return data.subarray(off, off + len);
        }
        return data;
    }

    function formatComponents(fmt) {
        switch (fmt) {
            case 0x1903: case 0x8D94: case 0x1906: case 0x1909: case 0x1902: return 1; // RED, RED_INTEGER, ALPHA, LUMINANCE, DEPTH_COMPONENT
            case 0x8227: case 0x8228: case 0x190A: return 2; // RG, RG_INTEGER, LUMINANCE_ALPHA
            case 0x1907: case 0x8D98: return 3; // RGB, RGB_INTEGER
            case 0x1908: case 0x8D99: return 4; // RGBA, RGBA_INTEGER
            case 0x84F9: return 1; // DEPTH_STENCIL (packed)
            default: return 4;
        }
    }

    function pixelByteSize(fmt, type) {
        switch (type) {
            case 0x8033: case 0x8034: case 0x8363: return 2; // packed 16-bit
            case 0x84FA: case 0x8368: case 0x8C3B: return 4; // packed 32-bit
            case 0x8DAD: return 8; // FLOAT_32_UNSIGNED_INT_24_8_REV
            case 0x1400: case 0x1401: return formatComponents(fmt) * 1; // BYTE, UNSIGNED_BYTE
            case 0x1402: case 0x1403: case 0x140B: return formatComponents(fmt) * 2; // SHORT, UNSIGNED_SHORT, HALF_FLOAT
            case 0x1404: case 0x1405: case 0x1406: return formatComponents(fmt) * 4; // INT, UNSIGNED_INT, FLOAT
            default: return formatComponents(fmt) * 1;
        }
    }

    function imageByteLength(w, h, fmt, type, align) {
        if (w <= 0 || h <= 0) return 0;
        var row = w * pixelByteSize(fmt, type);
        var a = (align === 1 || align === 2 || align === 4 || align === 8) ? align : 4;
        var stride = Math.ceil(row / a) * a;
        return stride * (h - 1) + row;
    }

    function storageFormatAndType(internalFmt) {
        switch (internalFmt) {
            case 0x8229: return [0x1903, 0x1401]; // R8 -> RED, UNSIGNED_BYTE
            case 0x822B: return [0x8227, 0x1401]; // RG8 -> RG, UNSIGNED_BYTE
            case 0x8051: return [0x1907, 0x1401]; // RGB8 -> RGB, UNSIGNED_BYTE
            case 0x8058: case 0x8C43: return [0x1908, 0x1401]; // RGBA8, SRGB8_ALPHA8 -> RGBA, UNSIGNED_BYTE
            case 0x822D: return [0x1903, 0x140B]; // R16F
            case 0x822E: return [0x1903, 0x1406]; // R32F
            case 0x822F: return [0x8227, 0x140B]; // RG16F
            case 0x8230: return [0x8227, 0x1406]; // RG32F
            case 0x881B: return [0x1907, 0x140B]; // RGB16F
            case 0x8815: return [0x1907, 0x1406]; // RGB32F
            case 0x881A: return [0x1908, 0x140B]; // RGBA16F
            case 0x8814: return [0x1908, 0x1406]; // RGBA32F
            case 0x8059: return [0x1908, 0x8368]; // RGB10_A2
            case 0x8C3A: return [0x1907, 0x8C3B]; // R11F_G11F_B10F
            case 0x81A5: return [0x1902, 0x1403]; // DEPTH_COMPONENT16
            case 0x81A6: return [0x1902, 0x1405]; // DEPTH_COMPONENT24
            case 0x8CAC: return [0x1902, 0x1406]; // DEPTH_COMPONENT32F
            case 0x88F0: return [0x84F9, 0x84FA]; // DEPTH24_STENCIL8
            case 0x8CAD: return [0x84F9, 0x8DAD]; // DEPTH32F_STENCIL8
            case 0x8231: return [0x8D94, 0x1400]; // R8I
            case 0x8232: return [0x8D94, 0x1401]; // R8UI
            case 0x8235: return [0x8D94, 0x1404]; // R32I
            case 0x8236: return [0x8D94, 0x1405]; // R32UI
            case 0x8D8E: return [0x8D99, 0x1400]; // RGBA8I
            case 0x8D7C: return [0x8D99, 0x1401]; // RGBA8UI
            case 0x8D82: return [0x8D99, 0x1404]; // RGBA32I
            case 0x8D70: return [0x8D99, 0x1405]; // RGBA32UI
            default: return [0x1908, 0x1401];
        }
    }

    function slicePixels(data, srcOffset, w, h, fmt, type, align) {
        if (!data || typeof data !== "object" || (!data.buffer && !ArrayBuffer.isView(data))) return null;
        var bpe = data.BYTES_PER_ELEMENT || 1;
        var off = srcOffset ? (srcOffset | 0) : 0;
        var byteOff = (data.byteOffset || 0) + off * bpe;
        var avail = Math.max(0, data.byteLength - off * bpe);
        var needed = imageByteLength(w, h, fmt, type, align);
        var byteLen = needed > 0 ? Math.min(needed, avail) : avail;
        return new Uint8Array(data.buffer, byteOff, Math.max(0, byteLen));
    }

    var proto = WebGL2RenderingContext.prototype;
    Object.keys(CONSTS).forEach(function (k) { proto[k] = CONSTS[k]; });
    Object.defineProperty(proto, "drawingBufferWidth", { get: function () { return this.canvas.width || this._w; } });
    Object.defineProperty(proto, "drawingBufferHeight", { get: function () { return this.canvas.height || this._h; } });

    proto._syncSize = function () {
        var w = Math.max(1, this.canvas.width | 0);
        var h = Math.max(1, this.canvas.height | 0);
        if (w !== this._w || h !== this._h) {
            this._w = w; this._h = h;
            call(this._id, 4, a2(w, h));
        }
    };

    proto.getError = function () { return call(this._id, 1, 0); };
    proto.getParameter = function (p) {
        if (p === 2978) return new Int32Array([0, 0, this._w, this._h]); // VIEWPORT
        if (p === 34467) return new Uint32Array(0); // COMPRESSED_TEXTURE_FORMATS
        if (p === CONSTS.ARRAY_BUFFER_BINDING) return this.currentArrayBufferBinding;
        if (p === CONSTS.ELEMENT_ARRAY_BUFFER_BINDING) return this.currentElementArrayBufferBinding;
        if (p === CONSTS.CURRENT_PROGRAM) return this.currentProgram;
        if (p === CONSTS.VERSION) return "WebGL 2.0 (Rbt.Gpu)";
        if (p === CONSTS.VENDOR || p === CONSTS.RENDERER || p === CONSTS.SHADING_LANGUAGE_VERSION) {
            var n = call(this._id, 3, a1(p));
            return readStagedString(this._id, n);
        }
        return call(this._id, 2, a1(p));
    };
    proto.getExtension = function () { return null; };
    proto.getSupportedExtensions = function () { return []; };
    proto.getContextAttributes = function () {
        return { alpha: true, depth: true, stencil: true, antialias: false, premultipliedAlpha: true, preserveDrawingBuffer: false, powerPreference: "default", failIfMajorPerformanceCaveat: false, desynchronized: false };
    };
    proto.getShaderPrecisionFormat = function () {
        return { rangeMin: 127, rangeMax: 127, precision: 23 };
    };
    proto.isContextLost = function () { return false; };
    proto.viewport = function (x, y, w, h) { this._syncSize(); call(this._id, 5, a4(x, y, w, h)); };
    proto.scissor = function (x, y, w, h) { call(this._id, 6, a4(x, y, w, h)); };
    proto.clearColor = function (r, g_, b, a) { call(this._id, 7, a4(r, g_, b, a)); };
    proto.clearDepth = function (d) { call(this._id, 8, a1(d)); };
    proto.clearStencil = function (s) { call(this._id, 9, a1(s)); };
    proto.clear = function (mask) { this._syncSize(); call(this._id, 10, a1(mask)); markDirty(this); };
    proto.enable = function (c) { call(this._id, 11, a1(c)); };
    proto.disable = function (c) { call(this._id, 12, a1(c)); };
    proto.depthFunc = function (f) { call(this._id, 13, a1(f)); };
    proto.depthMask = function (f) { call(this._id, 14, a1(f ? 1 : 0)); };
    proto.colorMask = function (r, g_, b, a) { call(this._id, 15, a4(r ? 1 : 0, g_ ? 1 : 0, b ? 1 : 0, a ? 1 : 0)); };
    proto.blendFunc = function (s, d) { call(this._id, 16, a2(s, d)); };
    proto.blendFuncSeparate = function (sr, dr, sa, da) { call(this._id, 17, a4(sr, dr, sa, da)); };
    proto.blendEquation = function (m) { call(this._id, 18, a1(m)); };
    proto.blendEquationSeparate = function (mr, ma) { call(this._id, 19, a2(mr, ma)); };
    proto.blendColor = function (r, g_, b, a) { call(this._id, 20, a4(r, g_, b, a)); };
    proto.cullFace = function (m) { call(this._id, 21, a1(m)); };
    proto.frontFace = function (m) { call(this._id, 22, a1(m)); };
    proto.pixelStorei = function (p, v) {
        var iv = v ? (typeof v === "boolean" ? 1 : (v | 0)) : 0;
        if (p === CONSTS.UNPACK_ALIGNMENT) this._unpackAlign = iv;
        else if (p === CONSTS.PACK_ALIGNMENT) this._packAlign = iv;
        call(this._id, 23, a2(p, iv));
    };
    proto.finish = function () { call(this._id, 24, 0); };
    proto.flush = function () { call(this._id, 25, 0); };
    proto.depthRange = function (n, f) { call(this._id, 26, a2(n, f)); };
    proto.lineWidth = function () {};
    proto.polygonOffset = function (f, u) { call(this._id, 27, a2(f, u)); };
    proto.sampleCoverage = function () {};
    proto.hint = function () {};
    proto.stencilFunc = function (f, r, m) { call(this._id, 28, a3(f, r, m)); };
    proto.stencilFuncSeparate = function (face, f, r, m) { call(this._id, 28, a3(f, r, m)); };
    proto.stencilMask = function (m) { call(this._id, 130, a1(m)); };
    proto.stencilMaskSeparate = function (face, m) { call(this._id, 130, a1(m)); };
    proto.stencilOp = function (sf, df, dp) { call(this._id, 29, a3(sf, df, dp)); };
    proto.stencilOpSeparate = function (face, sf, df, dp) { call(this._id, 29, a3(sf, df, dp)); };
    proto.readBuffer = function () {};
    proto.invalidateFramebuffer = function () {};
    proto.invalidateSubFramebuffer = function () {};
    proto.blitFramebuffer = function (sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter) {
        call(this._id, 136, a10(sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter));
        markDirty(this);
    };
    proto.validateProgram = function () {};
    proto.detachShader = function () {};

    // Buffers
    proto.createBuffer = function () { return new WebGLBuffer(call(this._id, 30, 0)); };
    proto.deleteBuffer = function (b) { if (b) call(this._id, 31, b._id); };
    proto.bindBuffer = function (t, b) {
        if (t === CONSTS.ARRAY_BUFFER) this.currentArrayBufferBinding = b || null;
        else if (t === CONSTS.ELEMENT_ARRAY_BUFFER) this.currentElementArrayBufferBinding = b || null;
        else if (t === CONSTS.PIXEL_PACK_BUFFER) this.currentPixelPackBufferBinding = b || null;
        else if (t === CONSTS.PIXEL_UNPACK_BUFFER) this.currentPixelUnpackBufferBinding = b || null;
        call(this._id, 32, a2(t, hId(b)));
    };
    proto.bufferData = function (t, dataOrSize, usage, srcOffset, length) {
        if (typeof dataOrSize === "number") {
            call(this._id, 33, a4(t, dataOrSize, usage, 0));
        } else if (dataOrSize) {
            var view = sliceBytes(dataOrSize, srcOffset, length);
            var n = stageView(this._id, view);
            call(this._id, 33, a4(t, n, usage, 1));
        }
    };
    proto.bufferSubData = function (t, offset, data, srcOffset, length) {
        if (!data) return;
        var view = sliceBytes(data, srcOffset, length);
        stageView(this._id, view);
        call(this._id, 34, a2(t, offset));
    };
    proto.copyBufferSubData = function () {};
    proto.bindBufferBase = function (t, idx, b) { call(this._id, 35, a3(t, idx, hId(b))); };
    proto.bindBufferRange = function (t, idx, b, off, sz) { call(this._id, 36, a5(t, idx, hId(b), off, sz)); };

    // VAOs
    proto.createVertexArray = function () { return new WebGLVertexArrayObject(call(this._id, 40, 0)); };
    proto.deleteVertexArray = function (v) { if (v) call(this._id, 41, v._id); };
    proto.bindVertexArray = function (v) { call(this._id, 42, hId(v)); };
    proto.enableVertexAttribArray = function (i) { call(this._id, 43, i); };
    proto.disableVertexAttribArray = function (i) { call(this._id, 44, i); };
    proto.vertexAttribPointer = function (i, sz, t, norm, stride, off) { call(this._id, 45, a6(i, sz, t, norm ? 1 : 0, stride, off)); };
    proto.vertexAttribIPointer = function (i, sz, t, stride, off) { call(this._id, 46, a5(i, sz, t, stride, off)); };
    proto.vertexAttribDivisor = function (i, d) { call(this._id, 47, a2(i, d)); };

    // Shaders & Programs
    proto.createShader = function (t) { return new WebGLShader(call(this._id, 50, t)); };
    proto.deleteShader = function (s) { if (s) call(this._id, 51, s._id); };
    proto.shaderSource = function (s, src) { call(this._id, 102, String(src)); call(this._id, 52, s._id); };
    proto.compileShader = function (s) { call(this._id, 53, s._id); };
    proto.getShaderParameter = function (s, p) {
        if (p === CONSTS.COMPILE_STATUS) return call(this._id, 54, s._id) !== 0;
        return 0;
    };
    proto.getShaderInfoLog = function (s) { var n = call(this._id, 55, s._id); return readStagedString(this._id, n); };
    proto.createProgram = function () { return new WebGLProgram(call(this._id, 56, 0)); };
    proto.deleteProgram = function (p) { if (p) call(this._id, 57, p._id); };
    proto.attachShader = function (p, s) { call(this._id, 58, a2(p._id, s._id)); };
    proto.bindAttribLocation = function (p, idx, name) { call(this._id, 102, String(name)); call(this._id, 59, a2(p._id, idx)); };
    proto.linkProgram = function (p) { call(this._id, 60, p._id); };
    proto.getProgramParameter = function (p, pm) {
        if (pm === CONSTS.LINK_STATUS) return call(this._id, 61, p._id) !== 0;
        return call(this._id, 137, a2(p._id, pm));
    };
    proto.getProgramInfoLog = function (p) { var n = call(this._id, 62, p._id); return readStagedString(this._id, n); };
    proto.useProgram = function (p) { this.currentProgram = p || null; call(this._id, 63, hId(p)); };
    proto.getAttribLocation = function (p, name) { call(this._id, 102, String(name)); return call(this._id, 64, p._id); };
    proto.getUniformLocation = function (p, name) {
        call(this._id, 102, String(name));
        var loc = call(this._id, 65, p._id);
        return loc >= 0 ? new WebGLUniformLocation(loc) : null;
    };
    proto.getUniformBlockIndex = function (p, name) { call(this._id, 102, String(name)); return call(this._id, 66, p._id) >>> 0; };
    proto.uniformBlockBinding = function (p, idx, slot) { call(this._id, 67, a3(p._id, idx, slot)); };

    // Uniforms (including WebGL2 srcOffset / srcLength overloads)
    proto.uniform1f = function (l, x) { if (l) call(this._id, 70, a2(l._id, x)); };
    proto.uniform2f = function (l, x, y) { if (l) call(this._id, 71, a3(l._id, x, y)); };
    proto.uniform3f = function (l, x, y, z) { if (l) call(this._id, 72, a4(l._id, x, y, z)); };
    proto.uniform4f = function (l, x, y, z, w) { if (l) call(this._id, 73, a5(l._id, x, y, z, w)); };
    proto.uniform1i = function (l, x) { if (l) call(this._id, 74, a2(l._id, x)); };
    proto.uniform2i = function (l, x, y) { this.uniform1iv(l, [x, y]); };
    proto.uniform3i = function (l, x, y, z) { this.uniform1iv(l, [x, y, z]); };
    proto.uniform4i = function (l, x, y, z, w) { this.uniform1iv(l, [x, y, z, w]); };
    proto.uniform1ui = function (l, x) { if (l) call(this._id, 74, a2(l._id, x)); };
    proto.uniform2ui = function (l, x, y) { this.uniform1uiv(l, [x, y]); };
    proto.uniform3ui = function (l, x, y, z) { this.uniform1uiv(l, [x, y, z]); };
    proto.uniform4ui = function (l, x, y, z, w) { this.uniform1uiv(l, [x, y, z, w]); };
    proto.uniform1fv = function (l, v, srcOffset, srcLength) {
        if (!l || !v) return;
        var s = sliceF32(v, srcOffset, srcLength);
        if (s && s.length > 0) { stageView(this._id, s); call(this._id, 75, l._id); }
    };
    proto.uniform2fv = proto.uniform1fv;
    proto.uniform3fv = proto.uniform1fv;
    proto.uniform4fv = proto.uniform1fv;
    proto.uniform1iv = function (l, v, srcOffset, srcLength) {
        if (!l || !v) return;
        var s = sliceTyped(v, srcOffset, srcLength);
        if (s && s.length > 0) {
            stageView(this._id, s instanceof Int32Array ? s : new Int32Array(s));
            call(this._id, 140, l._id);
        }
    };
    proto.uniform2iv = proto.uniform1iv;
    proto.uniform3iv = proto.uniform1iv;
    proto.uniform4iv = proto.uniform1iv;
    proto.uniform1uiv = function (l, v, srcOffset, srcLength) {
        if (!l || !v) return;
        var s = sliceTyped(v, srcOffset, srcLength);
        if (s && s.length > 0) {
            stageView(this._id, s instanceof Uint32Array ? s : new Uint32Array(s));
            call(this._id, 141, l._id);
        }
    };
    proto.uniform2uiv = proto.uniform1uiv;
    proto.uniform3uiv = proto.uniform1uiv;
    proto.uniform4uiv = proto.uniform1uiv;
    proto.uniformMatrix4fv = function (l, tr, v, srcOffset, srcLength) {
        if (!l || !v) return;
        var s = sliceF32(v, srcOffset, srcLength);
        if (s && s.length > 0) { stageView(this._id, s); call(this._id, 76, a2(l._id, tr ? 1 : 0)); }
    };
    proto.uniformMatrix3fv = function (l, tr, v, srcOffset, srcLength) {
        if (!l || !v) return;
        var s = sliceF32(v, srcOffset, srcLength);
        if (s && s.length > 0) { stageView(this._id, s); call(this._id, 77, a2(l._id, tr ? 1 : 0)); }
    };
    proto.uniformMatrix2fv = function (l, tr, v, srcOffset, srcLength) {
        if (!l || !v) return;
        var s = sliceF32(v, srcOffset, srcLength);
        if (s && s.length > 0) { stageView(this._id, s); call(this._id, 78, a2(l._id, tr ? 1 : 0)); }
    };
    proto.uniformMatrix2x3fv = function () {};
    proto.uniformMatrix2x4fv = function () {};
    proto.uniformMatrix3x2fv = function () {};
    proto.uniformMatrix3x4fv = function () {};
    proto.uniformMatrix4x2fv = function () {};
    proto.uniformMatrix4x3fv = function () {};
    proto.vertexAttrib1f = function (i, x) { call(this._id, 146, a5(i, x, 0, 0, 1)); };
    proto.vertexAttrib2f = function (i, x, y) { call(this._id, 146, a5(i, x, y, 0, 1)); };
    proto.vertexAttrib3f = function (i, x, y, z) { call(this._id, 146, a5(i, x, y, z, 1)); };
    proto.vertexAttrib4f = function (i, x, y, z, w) { call(this._id, 146, a5(i, x, y, z, w)); };
    proto.vertexAttrib1fv = function (i, v) { if (v && v.length >= 1) call(this._id, 146, a5(i, v[0], 0, 0, 1)); };
    proto.vertexAttrib2fv = function (i, v) { if (v && v.length >= 2) call(this._id, 146, a5(i, v[0], v[1], 0, 1)); };
    proto.vertexAttrib3fv = function (i, v) { if (v && v.length >= 3) call(this._id, 146, a5(i, v[0], v[1], v[2], 1)); };
    proto.vertexAttrib4fv = function (i, v) { if (v && v.length >= 4) call(this._id, 146, a5(i, v[0], v[1], v[2], v[3])); };
    proto.vertexAttribI4i = function (i, x, y, z, w) { call(this._id, 147, a5(i, x, y, z, w)); };
    proto.vertexAttribI4iv = function (i, v) { if (v && v.length >= 4) call(this._id, 147, a5(i, v[0], v[1], v[2], v[3])); };
    proto.vertexAttribI4ui = function (i, x, y, z, w) { call(this._id, 148, a5(i, x, y, z, w)); };
    proto.vertexAttribI4uiv = function (i, v) { if (v && v.length >= 4) call(this._id, 148, a5(i, v[0], v[1], v[2], v[3])); };

    // Textures & Samplers
    proto.activeTexture = function (u) { call(this._id, 80, u); };
    proto.createTexture = function () { return new WebGLTexture(call(this._id, 81, 0)); };
    proto.deleteTexture = function (t) { if (t) call(this._id, 82, t._id); };
    proto.bindTexture = function (target, t) { call(this._id, 83, a2(target, hId(t))); };
    proto.texParameteri = function (target, p, v) { call(this._id, 84, a3(target, p, v)); };
    proto.texParameterf = proto.texParameteri;
    proto.texImage2D = function (target, level, internalFmt, w, h, border, format, type, pixels, srcOffset) {
        if (pixels && typeof pixels === "object" && (pixels.buffer || ArrayBuffer.isView(pixels))) {
            var view = slicePixels(pixels, srcOffset, w, h, format, type, this._unpackAlign);
            stageView(this._id, view);
            call(this._id, 85, a8(target, level, internalFmt, w, h, format, type, 1));
        } else {
            call(this._id, 85, a8(target, level, internalFmt, w, h, format, type, 0));
        }
    };
    proto.texSubImage2D = function (target, level, x, y, w, h, format, type, pixels, srcOffset) {
        if (pixels && typeof pixels === "object" && (pixels.buffer || ArrayBuffer.isView(pixels))) {
            var view = slicePixels(pixels, srcOffset, w, h, format, type, this._unpackAlign);
            stageView(this._id, view);
            call(this._id, 86, a8(target, level, x, y, w, h, format, type));
        }
    };
    proto.texStorage2D = function (target, levels, internalFmt, w, h) {
        call(this._id, 135, a5(target, levels, internalFmt, w, h));
    };
    proto.texImage3D = function () {};
    proto.texSubImage3D = function () {};
    proto.texStorage3D = function () {};
    proto.compressedTexImage2D = function () {};
    proto.compressedTexImage3D = function () {};
    proto.compressedTexSubImage2D = function () {};
    proto.compressedTexSubImage3D = function () {};
    proto.copyTexImage2D = function () {};
    proto.copyTexSubImage2D = function () {};
    proto.copyTexSubImage3D = function () {};
    proto.generateMipmap = function (target) { call(this._id, 87, target); };
    proto.createSampler = function () { return new WebGLSampler(call(this._id, 88, 0)); };
    proto.deleteSampler = function (s) { if (s) call(this._id, 89, s._id); };
    proto.bindSampler = function (u, s) { call(this._id, 90, a2(u, hId(s))); };
    proto.samplerParameteri = function (s, p, v) { call(this._id, 91, a3(s._id, p, v)); };
    proto.samplerParameterf = proto.samplerParameteri;

    // Framebuffers & Renderbuffers
    proto.createFramebuffer = function () { return new WebGLFramebuffer(call(this._id, 110, 0)); };
    proto.deleteFramebuffer = function (f) { if (f) call(this._id, 111, f._id); };
    proto.bindFramebuffer = function (t, f) { call(this._id, 112, a2(t, hId(f))); };
    proto.framebufferTexture2D = function (t, att, tt, tex, lvl) { call(this._id, 113, a5(t, att, tt, hId(tex), lvl)); };
    proto.framebufferTextureLayer = function () {};
    proto.createRenderbuffer = function () { return new WebGLRenderbuffer(call(this._id, 114, 0)); };
    proto.deleteRenderbuffer = function (r) { if (r) call(this._id, 115, r._id); };
    proto.bindRenderbuffer = function (t, r) { call(this._id, 116, a2(t, hId(r))); };
    proto.renderbufferStorage = function (t, fmt, w, h) { call(this._id, 117, a4(t, fmt, w, h)); };
    proto.renderbufferStorageMultisample = function (t, samples, fmt, w, h) { call(this._id, 117, a4(t, fmt, w, h)); };
    proto.framebufferRenderbuffer = function (t, att, rt, rb) { call(this._id, 118, a4(t, att, rt, hId(rb))); };
    proto.checkFramebufferStatus = function (t) { return call(this._id, 119, t); };
    proto.drawBuffers = function () {};
    proto.clearBufferfi = function (buf, db, d, s) { call(this._id, 134, a4(buf, db, d, s)); markDirty(this); };
    proto.clearBufferfv = function (buf, db, v, srcOffset) {
        if (!v) return;
        var s = sliceF32(v, srcOffset, 4);
        if (s && s.length > 0) { stageView(this._id, s); call(this._id, 131, a2(buf, db)); markDirty(this); }
    };
    proto.clearBufferiv = function (buf, db, v, srcOffset) {
        if (!v) return;
        var s = sliceTyped(v, srcOffset, 4);
        if (s && s.length > 0) { stageView(this._id, s instanceof Int32Array ? s : new Int32Array(s)); call(this._id, 132, a2(buf, db)); markDirty(this); }
    };
    proto.clearBufferuiv = function (buf, db, v, srcOffset) {
        if (!v) return;
        var s = sliceTyped(v, srcOffset, 4);
        if (s && s.length > 0) { stageView(this._id, s instanceof Uint32Array ? s : new Uint32Array(s)); call(this._id, 133, a2(buf, db)); markDirty(this); }
    };

    // Draw & ReadPixels
    proto.drawArrays = function (m, first, count) { this._syncSize(); call(this._id, 120, a3(m, first, count)); markDirty(this); };
    proto.drawArraysInstanced = function (m, first, count, inst) { this._syncSize(); call(this._id, 121, a4(m, first, count, inst)); markDirty(this); };
    proto.drawElements = function (m, count, t, off) { this._syncSize(); call(this._id, 122, a4(m, count, t, off)); markDirty(this); };
    proto.drawElementsInstanced = function (m, count, t, off, inst) { this._syncSize(); call(this._id, 123, a5(m, count, t, off, inst)); markDirty(this); };
    proto.readPixels = function (x, y, w, h, fmt, type, dst, dstOffset) {
        var n = call(this._id, 124, a6(x, y, w, h, fmt, type));
        if (n > 0 && dst) {
            var u8 = slicePixels(dst, dstOffset, w, h, fmt, type, this._packAlign);
            if (u8) call(this._id, 101, u8);
        }
    };

    // WebGL2 queries, syncs, transform feedback & reflection stubs used by Emscripten GLctx
    proto.createQuery = function () { return {}; };
    proto.deleteQuery = function () {};
    proto.beginQuery = function () {};
    proto.endQuery = function () {};
    proto.getQuery = function () { return null; };
    proto.getQueryParameter = function () { return 0; };
    proto.fenceSync = function () { return {}; };
    proto.deleteSync = function () {};
    proto.clientWaitSync = function () { return 0x911A; }; // ALREADY_SIGNALED
    proto.waitSync = function () {};
    proto.getSyncParameter = function () { return 0x9119; }; // SIGNALED
    proto.createTransformFeedback = function () { return {}; };
    proto.deleteTransformFeedback = function () {};
    proto.bindTransformFeedback = function () {};
    proto.beginTransformFeedback = function () {};
    proto.endTransformFeedback = function () {};
    proto.pauseTransformFeedback = function () {};
    proto.resumeTransformFeedback = function () {};
    proto.transformFeedbackVaryings = function () {};
    proto.getTransformFeedbackVarying = function () { return null; };
    function parseActiveInfo(ctxId, n) {
        if (n <= 0) return null;
        var parts = readStagedString(ctxId, n).split("\n");
        if (parts.length < 3) return null;
        return { name: parts[0], size: parseInt(parts[1], 10) || 1, type: parseInt(parts[2], 10) || 0 };
    }
    proto.getActiveAttrib = function (p, idx) { return p ? parseActiveInfo(this._id, call(this._id, 139, a2(p._id, idx))) : null; };
    proto.getActiveUniform = function (p, idx) { return p ? parseActiveInfo(this._id, call(this._id, 138, a2(p._id, idx))) : null; };
    proto.getActiveUniformBlockName = function () { return ""; };
    proto.getActiveUniformBlockParameter = function () { return 0; };
    proto.getActiveUniforms = function () { return []; };
    proto.getAttachedShaders = function () { return []; };
    proto.getBufferParameter = function () { return 0; };
    proto.getFragDataLocation = function () { return -1; };
    proto.getFramebufferAttachmentParameter = function () { return 0; };
    proto.getIndexedParameter = function () { return null; };
    proto.getInternalformatParameter = function () { return null; };
    proto.getRenderbufferParameter = function () { return 0; };
    proto.getSamplerParameter = function () { return 0; };
    proto.getShaderSource = function () { return ""; };
    proto.getTexParameter = function () { return 0; };
    proto.getUniform = function () { return 0; };
    proto.getUniformIndices = function () { return null; };
    proto.getVertexAttrib = function () { return 0; };
    proto.getVertexAttribOffset = function () { return 0; };
    proto.isBuffer = function (x) { return x instanceof WebGLBuffer; };
    proto.isEnabled = function () { return false; };
    proto.isFramebuffer = function (x) { return x instanceof WebGLFramebuffer; };
    proto.isProgram = function (x) { return x instanceof WebGLProgram; };
    proto.isQuery = function () { return false; };
    proto.isRenderbuffer = function (x) { return x instanceof WebGLRenderbuffer; };
    proto.isSampler = function (x) { return x instanceof WebGLSampler; };
    proto.isShader = function (x) { return x instanceof WebGLShader; };
    proto.isSync = function () { return false; };
    proto.isTexture = function (x) { return x instanceof WebGLTexture; };
    proto.isTransformFeedback = function () { return false; };
    proto.isVertexArray = function (x) { return x instanceof WebGLVertexArrayObject; };

    proto._present = function () {
        if (!this._dirty || this._disposed) return;
        this._dirty = false;
        this._syncSize();
        var off = call(this._id, 125, 0);
        if (off >= 0 && typeof g.__browserCanvasPresentShm === "function") {
            g.__browserCanvasPresentShm(this.canvas, this._w, this._h, off, this._w * this._h * 4);
        }
    };

    // Distinct WebGL1 constructor: Emscripten's fixedGetContext rejects webgl2 contexts
    // when (gl instanceof WebGLRenderingContext) is true.
    function WebGLRenderingContext() {}
    g.WebGLRenderingContext = WebGLRenderingContext;
    g.WebGL2RenderingContext = WebGL2RenderingContext;
    g.__browserCreateWebGlContext = function (canvas, kind, options) {
        var w = Math.max(1, canvas.width | 0);
        var h = Math.max(1, canvas.height | 0);
        var id = $browser_webgl_create(w, h);
        if (id <= 0) return null;
        var ctx = new WebGL2RenderingContext(canvas, id, w, h);
        activeContexts.push(ctx);
        return ctx;
    };
    g.__browserFlushWebGl = function () {
        for (var i = 0; i < activeContexts.length; i++) {
            activeContexts[i]._present();
        }
    };
})();
