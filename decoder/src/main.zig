const std = @import("std");
const proto = @import("protocol.zig");

const c = @cImport({
    @cInclude("stb_image.h");
    @cInclude("stb_image_resize2.h");
    @cInclude("webp/decode.h");
    @cInclude("avif_impl.h");
});

const SLOT_SIZE: usize = 16 * 1024 * 1024; // 16 MB per slot

const stderr = std.io.getStdErr().writer();

pub fn main() !void {
    var args = std.process.args();
    _ = args.skip(); // program name
    const sock_fd: std.posix.fd_t = try std.fmt.parseInt(i32, args.next() orelse return error.MissingArg, 10);
    const pool_fd: std.posix.fd_t = try std.fmt.parseInt(i32, args.next() orelse return error.MissingArg, 10);
    const num_slots: usize = try std.fmt.parseInt(usize, args.next() orelse return error.MissingArg, 10);

    // mmap the shared pool
    const pool_size = num_slots * SLOT_SIZE;
    const pool: [*]u8 = @ptrCast(try std.posix.mmap(
        null,
        pool_size,
        std.posix.PROT.READ | std.posix.PROT.WRITE,
        .{ .TYPE = .SHARED },
        pool_fd,
        0,
    ));

    // Close the pool fd — we have the mapping
    std.posix.close(pool_fd);

    stderr.print("[decoder] ready (slots={d})\n", .{num_slots}) catch {};

    // Main loop: read request, decode, write response
    var req: proto.Request = undefined;
    var path_buf: [4096]u8 = undefined;

    while (true) {
        // Read 16-byte request header
        readExact(sock_fd, std.mem.asBytes(&req)) catch break;

        // Read path
        const path_len: usize = @min(req.path_len, path_buf.len - 1);
        readExact(sock_fd, path_buf[0..path_len]) catch break;
        path_buf[path_len] = 0; // null-terminate for C

        // Decode image into pool slot
        var resp = proto.Response{ .status = 0, .slot = req.slot, .width = 0, .height = 0, .err_len = 0 };
        var err_msg: []const u8 = "";
        decode(path_buf[0..path_len], &req, pool, &resp, &err_msg);

        // Write 8-byte response header
        writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;

        // Write error message if any
        if (resp.err_len > 0) {
            writeAll(sock_fd, err_msg[0..resp.err_len]) catch break;
        }
    }
}

fn decode(
    path: []const u8,
    req: *const proto.Request,
    pool: [*]u8,
    resp: *proto.Response,
    err_msg: *[]const u8,
) void {
    // Read entire file into memory
    const file_data = std.fs.cwd().readFileAlloc(std.heap.c_allocator, path, 256 * 1024 * 1024) catch {
        setError(resp, err_msg, "failed to read file");
        return;
    };
    defer std.heap.c_allocator.free(file_data);

    var img_w: c_int = 0;
    var img_h: c_int = 0;
    var rgba: [*]u8 = undefined;
    const FreeKind = enum { stb, webp, avif };
    var free_kind: FreeKind = .stb;

    // Try WebP first (check magic bytes: "RIFF" + "WEBP")
    if (file_data.len >= 12 and
        file_data[0] == 'R' and file_data[1] == 'I' and file_data[2] == 'F' and file_data[3] == 'F' and
        file_data[8] == 'W' and file_data[9] == 'E' and file_data[10] == 'B' and file_data[11] == 'P')
    {
        const result = c.WebPDecodeRGBA(file_data.ptr, file_data.len, &img_w, &img_h);
        if (result == null) {
            setError(resp, err_msg, "WebP decode failed");
            return;
        }
        rgba = result;
        free_kind = .webp;
    } else if (isAvif(file_data)) {
        // AVIF: ISOBMFF container with "ftyp" box and avif/avis brand
        var avif_rgba: ?[*]u8 = null;
        const rc = c.avif_decode(file_data.ptr, file_data.len, &avif_rgba, &img_w, &img_h);
        if (rc != 0 or avif_rgba == null) {
            setError(resp, err_msg, "AVIF decode failed");
            return;
        }
        rgba = avif_rgba.?;
        free_kind = .avif;
    } else {
        // Use stb_image for JPEG, PNG, GIF, BMP
        var channels: c_int = 0;
        const result = c.stbi_load_from_memory(file_data.ptr, @intCast(file_data.len), &img_w, &img_h, &channels, 4);
        if (result == null) {
            setError(resp, err_msg, "image decode failed");
            return;
        }
        rgba = result;
    }
    defer {
        switch (free_kind) {
            .webp => c.WebPFree(rgba),
            .avif => c.avif_free(rgba),
            .stb => c.stbi_image_free(rgba),
        }
    }

    const src_w: usize = @intCast(img_w);
    const src_h: usize = @intCast(img_h);

    // Determine output size
    var out_w = src_w;
    var out_h = src_h;
    const target_w: usize = @intCast(req.target_w);
    const target_h: usize = @intCast(req.target_h);

    if (req.fit != @intFromEnum(proto.Fit.none) and (target_w > 0 or target_h > 0)) {
        const tw = if (target_w > 0) target_w else src_w;
        const th = if (target_h > 0) target_h else src_h;
        computeOutputSize(src_w, src_h, tw, th, req.fit, &out_w, &out_h);
    }

    // Resize if needed
    var final_rgba: [*]u8 = rgba;
    var resized_buf: ?[*]u8 = null;

    if (out_w != src_w or out_h != src_h) {
        const buf_size = out_w * out_h * 4;
        const buf = std.heap.c_allocator.alloc(u8, buf_size) catch {
            setError(resp, err_msg, "out of memory for resize");
            return;
        };
        resized_buf = buf.ptr;

        _ = c.stbir_resize_uint8_linear(
            rgba,
            img_w,
            img_h,
            0, // input stride (0 = tight)
            buf.ptr,
            @intCast(out_w),
            @intCast(out_h),
            0, // output stride
            c.STBIR_4CHANNEL,
        );

        final_rgba = buf.ptr;
    }
    defer {
        if (resized_buf) |buf| {
            std.heap.c_allocator.free(buf[0 .. out_w * out_h * 4]);
        }
    }

    // Cover mode: crop to exact target size using object-position
    var final_w = out_w;
    var final_h = out_h;
    var src_offset: usize = 0;
    const src_stride: usize = out_w * 4;

    if (req.fit == @intFromEnum(proto.Fit.cover) and target_w > 0 and target_h > 0) {
        if (out_w > target_w or out_h > target_h) {
            const cw = @min(out_w, target_w);
            const ch = @min(out_h, target_h);
            const cx: usize = if (req.crop_x > 100) 50 else req.crop_x;
            const cy: usize = if (req.crop_y > 100) 50 else req.crop_y;
            const ox = (out_w - cw) * cx / 100;
            const oy = (out_h - ch) * cy / 100;
            src_offset = oy * src_stride + ox * 4;
            final_w = cw;
            final_h = ch;
        }
    }

    const pixel_bytes = final_w * final_h * 4;
    if (pixel_bytes > SLOT_SIZE) {
        setError(resp, err_msg, "image too large for slot");
        return;
    }

    // Copy with RGBA -> BGRA swizzle + premultiply into pool slot
    const dst = pool + @as(usize, req.slot) * SLOT_SIZE;
    const src: [*]const u8 = final_rgba;

    var dy: usize = 0;
    while (dy < final_h) : (dy += 1) {
        const src_row = src + src_offset + dy * src_stride;
        const dst_row = dst + dy * final_w * 4;
        var dx: usize = 0;
        while (dx < final_w) : (dx += 1) {
            const si = dx * 4;
            const di = dx * 4;
            const r = src_row[si + 0];
            const g = src_row[si + 1];
            const b = src_row[si + 2];
            const a = src_row[si + 3];
            // Premultiply + BGRA
            dst_row[di + 0] = @intCast(@as(u16, b) * @as(u16, a) / 255);
            dst_row[di + 1] = @intCast(@as(u16, g) * @as(u16, a) / 255);
            dst_row[di + 2] = @intCast(@as(u16, r) * @as(u16, a) / 255);
            dst_row[di + 3] = a;
        }
    }

    resp.width = @intCast(final_w);
    resp.height = @intCast(final_h);
}

/// Check if file data is AVIF: ISOBMFF container with "ftyp" box containing avif/avis brand
fn isAvif(data: []const u8) bool {
    // ISOBMFF: bytes 4-7 = "ftyp"
    if (data.len < 12) return false;
    if (data[4] != 'f' or data[5] != 't' or data[6] != 'y' or data[7] != 'p') return false;
    // Major brand at bytes 8-11; also scan compatible brands
    const box_size = @as(usize, data[0]) << 24 | @as(usize, data[1]) << 16 | @as(usize, data[2]) << 8 | @as(usize, data[3]);
    const end = @min(if (box_size >= 8) box_size else data.len, data.len);
    // Check 4-byte brands starting at offset 8 (major brand), then 16,20,24... (compatible brands)
    var off: usize = 8;
    while (off + 4 <= end) : (off += 4) {
        if (off == 12) { off = 16; continue; } // skip minor_version at 12-15
        const b = data[off .. off + 4];
        if (std.mem.eql(u8, b, "avif") or std.mem.eql(u8, b, "avis")) return true;
        // Skip if we're past offset 16 and haven't found it in first 128 bytes
        if (off > 128) break;
    }
    return false;
}

fn computeOutputSize(
    src_w: usize,
    src_h: usize,
    target_w: usize,
    target_h: usize,
    fit: u8,
    out_w: *usize,
    out_h: *usize,
) void {
    const sw = @as(f64, @floatFromInt(src_w));
    const sh = @as(f64, @floatFromInt(src_h));
    const tw = @as(f64, @floatFromInt(target_w));
    const th = @as(f64, @floatFromInt(target_h));

    switch (fit) {
        @intFromEnum(proto.Fit.fill) => {
            // Stretch to exact target
            out_w.* = target_w;
            out_h.* = target_h;
        },
        @intFromEnum(proto.Fit.contain), @intFromEnum(proto.Fit.scale_down) => {
            // Fit within target, preserving aspect ratio
            const scale = @min(tw / sw, th / sh);
            if (fit == @intFromEnum(proto.Fit.scale_down) and scale >= 1.0) {
                // scale_down: don't enlarge
                out_w.* = src_w;
                out_h.* = src_h;
            } else {
                out_w.* = @intFromFloat(@max(1.0, sw * scale));
                out_h.* = @intFromFloat(@max(1.0, sh * scale));
            }
        },
        @intFromEnum(proto.Fit.cover) => {
            // Fill target, cropping excess (resize to cover, then crop)
            const scale = @max(tw / sw, th / sh);
            out_w.* = @intFromFloat(@max(1.0, sw * scale));
            out_h.* = @intFromFloat(@max(1.0, sh * scale));
        },
        else => {
            // none: use intrinsic size
            out_w.* = src_w;
            out_h.* = src_h;
        },
    }
}

fn setError(resp: *proto.Response, err_msg: *[]const u8, msg: []const u8) void {
    resp.status = 1;
    resp.err_len = @intCast(@min(msg.len, std.math.maxInt(u16)));
    err_msg.* = msg;
}

fn readExact(fd: std.posix.fd_t, buf: []u8) !void {
    var off: usize = 0;
    while (off < buf.len) {
        const n = std.posix.read(fd, buf[off..]) catch |e| return e;
        if (n == 0) return error.EndOfStream;
        off += n;
    }
}

fn writeAll(fd: std.posix.fd_t, buf: []const u8) !void {
    var off: usize = 0;
    while (off < buf.len) {
        const n = std.posix.write(fd, buf[off..]) catch |e| return e;
        off += n;
    }
}
