(function () {
    "use strict";
    var g = globalThis;
    var activeContexts = [];
    var abuf = new Float64Array(64);

    function call(op, arg, extra) { return $browser_webgpu_call(op, arg === undefined ? 0 : arg, extra === undefined ? 0 : extra); }
    function stageView(view) {
        if (!view) return 0;
        var u8 = (view instanceof Uint8Array) ? view
            : (view.buffer ? new Uint8Array(view.buffer, view.byteOffset || 0, view.byteLength)
            : new Uint8Array(view));
        return $browser_webgpu_stage(0, u8, u8.byteLength);
    }
    function stageStr(s) { call(2, String(s)); }
    function fmtCode(f) {
        switch (f) {
            case "bgra8unorm": return 1;
            case "depth32float": return 2;
            case "depth24plus": return 3;
            case "depth24plus-stencil8": return 4;
            case "rgba8unorm-srgb": return 5;
            case "rgba16float": return 6;
            case "rgba32float": return 7;
            case "r8unorm": return 8;
            default: return 0;
        }
    }
    function vtxFmtCode(f) {
        switch (f) {
            case "float32": return 1;
            case "float32x2": return 2;
            case "float32x3": return 3;
            case "float32x4": return 4;
            case "uint32": return 5;
            case "sint32": return 6;
            case "unorm8x4": return 7;
            default: return 3;
        }
    }
    function addrCode(m) {
        if (m === "repeat") return 1;
        if (m === "mirror-repeat") return 2;
        return 0;
    }

    g.GPUBufferUsage = { MAP_READ: 1, MAP_WRITE: 2, COPY_SRC: 4, COPY_DST: 8, INDEX: 16, VERTEX: 32, UNIFORM: 64, STORAGE: 128, INDIRECT: 256, QUERY_RESOLVE: 512 };
    g.GPUTextureUsage = { COPY_SRC: 1, COPY_DST: 2, TEXTURE_BINDING: 4, STORAGE_BINDING: 8, RENDER_ATTACHMENT: 16 };
    g.GPUShaderStage = { VERTEX: 1, FRAGMENT: 2, COMPUTE: 4 };
    g.GPUMapMode = { READ: 1, WRITE: 2 };

    function GPUBuffer(id, size, usage, mapped) {
        this._id = id;
        this.size = size;
        this.usage = usage;
        this._mapped = mapped ? new ArrayBuffer(size) : null;
    }
    GPUBuffer.prototype.getMappedRange = function (offset, size) {
        if (!this._mapped) return new ArrayBuffer(0);
        if (offset === undefined && size === undefined) return this._mapped;
        var o = offset || 0;
        var s = size !== undefined ? size : this._mapped.byteLength - o;
        return this._mapped.slice(o, o + s);
    };
    GPUBuffer.prototype.unmap = function () {
        if (this._mapped && (this.usage & g.GPUBufferUsage.MAP_READ) === 0) {
            stageView(new Uint8Array(this._mapped));
            abuf[0] = this._id; abuf[1] = 0;
            call(12, abuf, 0);
        }
        this._mapped = null;
    };
    GPUBuffer.prototype.mapAsync = function () {
        abuf[0] = this._id; abuf[1] = 0; abuf[2] = this.size;
        var n = call(13, abuf, 0);
        var u8 = new Uint8Array(n > 0 ? n : this.size);
        if (n > 0) call(3, u8, 0);
        this._mapped = u8.buffer;
        return Promise.resolve();
    };
    GPUBuffer.prototype.destroy = function () { call(11, this._id, 0); };

    function GPUTextureView(id) { this._id = id; }
    function GPUTexture(id, w, h, fmt) {
        this._id = id; this.width = w; this.height = h; this.format = fmt;
    }
    GPUTexture.prototype.createView = function () { return new GPUTextureView(call(21, this._id, 0)); };
    GPUTexture.prototype.destroy = function () { call(23, this._id, 0); };

    function GPUSampler(id) { this._id = id; }
    function GPUShaderModule(id) { this._id = id; }
    function GPUBindGroupLayout(id) { this._id = id; }
    function GPUBindGroup(id) { this._id = id; }
    function GPUPipelineLayout(bgls) { this._bgls = bgls || []; }
    function GPURenderPipeline(id) { this._id = id; }
    GPURenderPipeline.prototype.getBindGroupLayout = function () {
        abuf[0] = this._id; abuf[1] = 0;
        return new GPUBindGroupLayout(call(51, abuf, 0));
    };
    function GPUComputePipeline(id) { this._id = id; }
    GPUComputePipeline.prototype.getBindGroupLayout = function () {
        abuf[0] = this._id; abuf[1] = 1;
        return new GPUBindGroupLayout(call(51, abuf, 0));
    };
    function GPUCommandBuffer(id) { this._id = id; }

    function GPUQueue() {}
    GPUQueue.prototype.writeBuffer = function (buf, offset, data, dataOffset, size) {
        var u8 = (data instanceof Uint8Array) ? data : new Uint8Array(data.buffer || data, data.byteOffset || 0, data.byteLength);
        if (dataOffset || size !== undefined) {
            var o = dataOffset || 0;
            u8 = u8.subarray(o, size !== undefined ? o + size : u8.byteLength);
        }
        stageView(u8);
        abuf[0] = buf._id; abuf[1] = offset || 0;
        call(12, abuf, 0);
    };
    GPUQueue.prototype.writeTexture = function (dst, data, layout, size) {
        stageView(data);
        var w = Array.isArray(size) ? size[0] : size.width;
        var h = Array.isArray(size) ? (size[1] || 1) : (size.height || 1);
        abuf[0] = dst.texture._id;
        abuf[1] = (layout && layout.bytesPerRow) || (w * 4);
        abuf[2] = w;
        abuf[3] = h;
        call(22, abuf, 0);
    };
    GPUQueue.prototype.submit = function (cmds) {
        for (var i = 0; i < cmds.length; i++) abuf[i] = cmds[i]._id;
        call(78, abuf, cmds.length);
    };
    GPUQueue.prototype.onSubmittedWorkDone = function () { return Promise.resolve(); };

    function GPUDevice() { this.queue = new GPUQueue(); }
    GPUDevice.prototype.createBuffer = function (d) {
        abuf[0] = d.size; abuf[1] = d.usage;
        return new GPUBuffer(call(10, abuf, 0), d.size, d.usage, !!d.mappedAtCreation);
    };
    GPUDevice.prototype.createTexture = function (d) {
        var w = Array.isArray(d.size) ? d.size[0] : d.size.width;
        var h = Array.isArray(d.size) ? (d.size[1] || 1) : (d.size.height || 1);
        abuf[0] = w; abuf[1] = h; abuf[2] = fmtCode(d.format); abuf[3] = d.usage;
        return new GPUTexture(call(20, abuf, 0), w, h, d.format);
    };
    GPUDevice.prototype.createSampler = function (d) {
        d = d || {};
        abuf[0] = d.magFilter === "linear" ? 1 : 0;
        abuf[1] = d.minFilter === "linear" ? 1 : 0;
        abuf[2] = addrCode(d.addressModeU);
        abuf[3] = addrCode(d.addressModeV);
        return new GPUSampler(call(24, abuf, 0));
    };
    GPUDevice.prototype.createShaderModule = function (d) {
        stageStr(d.code);
        var id = call(30, 0, 0);
        if (id <= 0) throw new Error("WGSL shader compilation failed");
        return new GPUShaderModule(id);
    };
    GPUDevice.prototype.createBindGroupLayout = function (d) {
        var es = d.entries || [];
        abuf[0] = es.length;
        for (var i = 0; i < es.length; i++) {
            var e = es[i];
            var tc = 0;
            if (e.buffer) tc = e.buffer.type === "read-only-storage" ? 1 : (e.buffer.type === "storage" ? 2 : 0);
            else if (e.texture) tc = 3;
            else if (e.sampler) tc = 4;
            abuf[1 + i * 3] = e.binding;
            abuf[2 + i * 3] = e.visibility;
            abuf[3 + i * 3] = tc;
        }
        return new GPUBindGroupLayout(call(40, abuf, es.length));
    };
    GPUDevice.prototype.createPipelineLayout = function (d) {
        return new GPUPipelineLayout(d.bindGroupLayouts || []);
    };
    GPUDevice.prototype.createBindGroup = function (d) {
        var es = d.entries || [];
        abuf[0] = d.layout._id; abuf[1] = es.length;
        for (var i = 0; i < es.length; i++) {
            var e = es[i], r = e.resource, kc = 0, rid = 0, off = 0, sz = 0;
            if (r instanceof GPUTextureView) { kc = 1; rid = r._id; }
            else if (r instanceof GPUSampler) { kc = 2; rid = r._id; }
            else if (r && r.buffer) { kc = 0; rid = r.buffer._id; off = r.offset || 0; sz = r.size || r.buffer.size; }
            abuf[2 + i * 5] = e.binding; abuf[3 + i * 5] = kc; abuf[4 + i * 5] = rid; abuf[5 + i * 5] = off; abuf[6 + i * 5] = sz;
        }
        return new GPUBindGroup(call(41, abuf, es.length));
    };
    GPUDevice.prototype.createComputePipeline = function (d) {
        var bglId = (d.layout && d.layout !== "auto" && d.layout._bgls && d.layout._bgls.length > 0) ? d.layout._bgls[0]._id : 0;
        stageStr(d.compute.entryPoint || "");
        abuf[0] = bglId; abuf[1] = d.compute.module._id;
        return new GPUComputePipeline(call(50, abuf, 0));
    };
    GPUDevice.prototype.createRenderPipeline = function (d) {
        var bglId = (d.layout && d.layout !== "auto" && d.layout._bgls && d.layout._bgls.length > 0) ? d.layout._bgls[0]._id : 0;
        var tgt = (d.fragment && d.fragment.targets && d.fragment.targets[0]) || { format: "rgba8unorm" };
        var ds = d.depthStencil;
        var prim = d.primitive || {};
        var topo = prim.topology === "line-list" ? 1 : (prim.topology === "line-strip" ? 2 : (prim.topology === "triangle-strip" ? 3 : (prim.topology === "point-list" ? 4 : 0)));
        var cull = prim.cullMode === "front" ? 1 : (prim.cullMode === "back" ? 2 : 0);
        var vbs = (d.vertex && d.vertex.buffers) || [];
        abuf[0] = bglId;
        abuf[1] = d.vertex.module._id;
        abuf[2] = d.fragment ? d.fragment.module._id : 0;
        abuf[3] = fmtCode(tgt.format);
        abuf[4] = ds ? 1 : 0;
        abuf[5] = ds ? fmtCode(ds.format) : 2;
        abuf[6] = (ds && ds.depthWriteEnabled) ? 1 : 0;
        abuf[7] = topo;
        abuf[8] = cull;
        abuf[9] = vbs.length;
        var cur = 10;
        for (var i = 0; i < vbs.length; i++) {
            var vb = vbs[i];
            var attrs = vb.attributes || [];
            abuf[cur] = vb.arrayStride;
            abuf[cur + 1] = vb.stepMode === "instance" ? 1 : 0;
            abuf[cur + 2] = attrs.length;
            cur += 3;
            for (var j = 0; j < attrs.length; j++) {
                abuf[cur] = vtxFmtCode(attrs[j].format);
                abuf[cur + 1] = attrs[j].offset;
                abuf[cur + 2] = attrs[j].shaderLocation;
                cur += 3;
            }
        }
        stageStr((d.vertex.entryPoint || "") + "\n" + (d.fragment ? (d.fragment.entryPoint || "") : ""));
        return new GPURenderPipeline(call(52, abuf, cur));
    };
    GPUDevice.prototype.createCommandEncoder = function () {
        var encId = call(60, 0, 0);
        return {
            beginRenderPass: function (d) {
                var ca = d.colorAttachments[0];
                var cv = ca.clearValue || { r: 0, g: 0, b: 0, a: 1 };
                var cr = Array.isArray(cv) ? cv[0] : (cv.r || 0);
                var cg = Array.isArray(cv) ? cv[1] : (cv.g || 0);
                var cb = Array.isArray(cv) ? cv[2] : (cv.b || 0);
                var caa = Array.isArray(cv) ? cv[3] : (cv.a !== undefined ? cv.a : 1);
                var da = d.depthStencilAttachment;
                abuf[0] = encId; abuf[1] = ca.view._id; abuf[2] = ca.loadOp === "clear" ? 1 : 0;
                abuf[3] = cr; abuf[4] = cg; abuf[5] = cb; abuf[6] = caa;
                abuf[7] = da ? da.view._id : 0;
                abuf[8] = (da && da.depthClearValue !== undefined) ? da.depthClearValue : 1.0;
                call(61, abuf, 0);
                return {
                    setPipeline: function (p) { abuf[0] = encId; abuf[1] = p._id; call(62, abuf, 0); },
                    setBindGroup: function (slot, bg) { abuf[0] = encId; abuf[1] = slot; abuf[2] = bg._id; call(63, abuf, 0); },
                    setVertexBuffer: function (slot, buf, off) { abuf[0] = encId; abuf[1] = slot; abuf[2] = buf._id; abuf[3] = off || 0; call(64, abuf, 0); },
                    setIndexBuffer: function (buf, fmt, off) { abuf[0] = encId; abuf[1] = buf._id; abuf[2] = fmt === "uint16" ? 1 : 0; abuf[3] = off || 0; call(65, abuf, 0); },
                    draw: function (vc, ic, fv, fi) { abuf[0] = encId; abuf[1] = vc; abuf[2] = ic || 1; abuf[3] = fv || 0; abuf[4] = fi || 0; call(66, abuf, 0); },
                    drawIndexed: function (ic, instC, fIdx, baseV, fInst) { abuf[0] = encId; abuf[1] = ic; abuf[2] = instC || 1; abuf[3] = fIdx || 0; abuf[4] = baseV || 0; abuf[5] = fInst || 0; call(67, abuf, 0); },
                    end: function () { call(68, encId, 0); }
                };
            },
            beginComputePass: function () {
                call(70, encId, 0);
                return {
                    setPipeline: function (p) { abuf[0] = encId; abuf[1] = p._id; call(71, abuf, 0); },
                    setBindGroup: function (slot, bg) { abuf[0] = encId; abuf[1] = slot; abuf[2] = bg._id; call(72, abuf, 0); },
                    dispatchWorkgroups: function (x, y, z) { abuf[0] = encId; abuf[1] = x; abuf[2] = y || 1; abuf[3] = z || 1; call(73, abuf, 0); },
                    end: function () { call(74, encId, 0); }
                };
            },
            copyBufferToBuffer: function (src, sOff, dst, dOff, sz) {
                abuf[0] = encId; abuf[1] = src._id; abuf[2] = sOff; abuf[3] = dst._id; abuf[4] = dOff; abuf[5] = sz;
                call(75, abuf, 0);
            },
            copyTextureToBuffer: function (src, dst, size) {
                var w = Array.isArray(size) ? size[0] : size.width;
                var h = Array.isArray(size) ? (size[1] || 1) : (size.height || 1);
                abuf[0] = encId; abuf[1] = src.texture._id; abuf[2] = dst.buffer._id; abuf[3] = dst.offset || 0; abuf[4] = dst.bytesPerRow || (w * 4); abuf[5] = w; abuf[6] = h;
                call(76, abuf, 0);
            },
            finish: function () { return new GPUCommandBuffer(call(77, encId, 0)); }
        };
    };

    function GPUCanvasContext(canvas) {
        this.canvas = canvas;
        this._device = null;
        this._tex = null;
        this._dirty = false;
    }
    GPUCanvasContext.prototype.configure = function (cfg) {
        this._device = cfg.device;
        this._format = cfg.format || "rgba8unorm";
    };
    GPUCanvasContext.prototype.getCurrentTexture = function () {
        var w = Math.max(1, this.canvas.width | 0);
        var h = Math.max(1, this.canvas.height | 0);
        if (!this._tex || this._tex.width !== w || this._tex.height !== h) {
            if (this._tex) this._tex.destroy();
            this._tex = this._device.createTexture({
                size: [w, h],
                format: "rgba8unorm",
                usage: g.GPUTextureUsage.RENDER_ATTACHMENT | g.GPUTextureUsage.COPY_SRC
            });
        }
        this._dirty = true;
        return this._tex;
    };
    GPUCanvasContext.prototype._present = function () {
        if (!this._dirty || !this._tex) return;
        this._dirty = false;
        var off = call(80, this._tex._id, 0);
        if (off >= 0 && typeof g.__browserCanvasPresentShm === "function") {
            g.__browserCanvasPresentShm(this.canvas, this._tex.width, this._tex.height, off, this._tex.width * this._tex.height * 4);
        }
    };

    g.__browserCreateWebGpuContext = function (canvas) {
        var ctx = new GPUCanvasContext(canvas);
        activeContexts.push(ctx);
        return ctx;
    };
    g.__browserFlushWebGpu = function () {
        for (var i = 0; i < activeContexts.length; i++) activeContexts[i]._present();
    };

    if (typeof g.navigator === "object" && g.navigator !== null) {
        g.navigator.gpu = {
            getPreferredCanvasFormat: function () { return "rgba8unorm"; },
            requestAdapter: function () {
                if (call(1, 0, 0) !== 1) return Promise.resolve(null);
                return Promise.resolve({
                    requestDevice: function () {
                        return Promise.resolve(new GPUDevice());
                    }
                });
            }
        };
    }
})();
