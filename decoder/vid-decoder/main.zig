const std = @import("std");

const c = @cImport({
    @cInclude("libavformat/avformat.h");
    @cInclude("libavcodec/avcodec.h");
    @cInclude("libswscale/swscale.h");
    @cInclude("libavutil/imgutils.h");
    @cInclude("protocol.h");
});

const SLOT_SIZE: usize = 8 * 1024 * 1024;
const PIXEL_OFFSET: usize = 16;
const DATA_OFFSET: usize = 16;
const stderr = std.io.getStdErr().writer();
const AVERROR_EAGAIN: c_int = -11;
const STREAM_READ_IDLE_SLEEP_NS: u64 = 2_000_000;
const STREAM_READ_IDLE_SPINS: u32 = 25;
const STREAM_PROBE_TIMEOUT_NS: i128 = 500_000_000;
const STREAM_MAP_SIZE: usize = 128 * 1024 * 1024;

// ============================================================================
// Codec state (one source at a time)
// ============================================================================

const Codec = struct {
    fmt_ctx: ?*c.AVFormatContext = null,
    codec_ctx: ?*c.AVCodecContext = null,
    sws_ctx: ?*c.struct_SwsContext = null,
    frame: ?*c.AVFrame = null,
    pkt: ?*c.AVPacket = null,
    video_idx: c_int = -1,
    width: c_int = 0,
    height: c_int = 0,
    duration_us: i64 = 0,
    time_base: c.AVRational = .{ .num = 0, .den = 1 },
    // Custom AVIO for streaming
    avio_ctx: ?*c.AVIOContext = null,
    avio_buf: ?[*]u8 = null,
    stream_base: ?[*]u8 = null,
    stream_read_pos: usize = 0,
    stream_probe_mode: bool = false,
    stream_hit_idle: bool = false,
    stream_probe_deadline_ns: i128 = 0,

    fn close(self: *Codec) void {
        if (self.sws_ctx) |s| c.sws_freeContext(s);
        if (self.frame != null) {
            c.av_frame_free(@ptrCast(&self.frame));
        }
        if (self.pkt != null) {
            c.av_packet_free(@ptrCast(&self.pkt));
        }
        if (self.codec_ctx != null) {
            c.avcodec_free_context(@ptrCast(&self.codec_ctx));
        }
        if (self.fmt_ctx) |fc| {
            if (self.avio_ctx != null) {
                fc.*.pb = null;
            }
            c.avformat_close_input(@ptrCast(&self.fmt_ctx));
        }
        if (self.avio_ctx != null) {
            c.avio_context_free(@ptrCast(&self.avio_ctx));
        }
        if (self.stream_base) |base| {
            // unmap — we don't know the exact size, but the mapping persists until munmap
            _ = std.posix.munmap(@alignCast(base[0..1]));
        }
        self.* = .{};
    }
};

var codec: Codec = .{};

// ============================================================================
// Streaming read callback for ffmpeg custom AVIO
// ============================================================================

fn streamRead(ctx_ptr: ?*anyopaque, buf: [*c]u8, buf_size: c_int) callconv(.c) c_int {
    _ = ctx_ptr;
    const base = codec.stream_base orelse return c.AVERROR_EOF;
    const hdr: *align(1) volatile u64 = @ptrCast(base);
    var idle_spins: u32 = 0;

    while (true) {
        const written = @atomicLoad(u64, @as(*const volatile u64, @ptrCast(@alignCast(hdr))), .acquire);
        const pos = codec.stream_read_pos;
        if (written > pos) {
            const avail = written - pos;
            const to_read = @min(avail, @as(usize, @intCast(buf_size)));
            @memcpy(buf[0..to_read], (base + DATA_OFFSET + pos)[0..to_read]);
            codec.stream_read_pos = pos + to_read;
            return @intCast(to_read);
        }
        // Check done/error flags
        const flags = (base + 8)[0];
        if (flags & 0x01 != 0) return c.AVERROR_EOF;
        if (flags & 0x02 != 0) return c.AVERROR_EOF;
        if (idle_spins >= STREAM_READ_IDLE_SPINS) {
            codec.stream_hit_idle = true;
            if (codec.stream_probe_mode) return c.AVERROR_EOF;
            return AVERROR_EAGAIN;
        }
        idle_spins += 1;
        std.time.sleep(STREAM_READ_IDLE_SLEEP_NS);
    }
}

fn streamInterrupt(ctx_ptr: ?*anyopaque) callconv(.c) c_int {
    _ = ctx_ptr;
    if (!codec.stream_probe_mode) return 0;
    const deadline = codec.stream_probe_deadline_ns;
    if (deadline == 0) return 0;
    if (codec.stream_hit_idle or std.time.nanoTimestamp() >= deadline) {
        codec.stream_hit_idle = true;
        return 1;
    }
    return 0;
}

fn streamSeek(ctx_ptr: ?*anyopaque, offset: i64, whence: c_int) callconv(.c) i64 {
    _ = ctx_ptr;
    const base = codec.stream_base orelse return -1;
    const hdr_ptr: *align(1) volatile u64 = @ptrCast(base);
    const AVSEEK_SIZE = 0x10000;

    if (whence & AVSEEK_SIZE != 0) {
        const flags = (base + 8)[0];
        if (flags & 0x01 == 0) return -1;
        if (flags & 0x02 != 0) return -1;
        return @intCast(@atomicLoad(u64, @as(*const volatile u64, @ptrCast(@alignCast(hdr_ptr))), .acquire));
    }

    const actual_whence = whence & 0xFF;
    var new_pos: i64 = undefined;
    if (actual_whence == 0) { // SEEK_SET
        new_pos = offset;
    } else if (actual_whence == 1) { // SEEK_CUR
        new_pos = @as(i64, @intCast(codec.stream_read_pos)) + offset;
    } else if (actual_whence == 2) { // SEEK_END
        const flags = (base + 8)[0];
        if (flags & 0x01 == 0) return -1;
        if (flags & 0x02 != 0) return -1;
        const total: i64 = @intCast(@atomicLoad(u64, @as(*const volatile u64, @ptrCast(@alignCast(hdr_ptr))), .acquire));
        new_pos = total + offset;
    } else {
        return -1;
    }

    if (new_pos < 0) return -1;

    const written = @atomicLoad(u64, @as(*const volatile u64, @ptrCast(@alignCast(hdr_ptr))), .acquire);
    if (@as(u64, @intCast(new_pos)) > written) {
        const flags = (base + 8)[0];
        if (flags & 0x01 == 0) return -1;
        if (flags & 0x02 != 0) return -1;
    }

    codec.stream_read_pos = @intCast(new_pos);
    return new_pos;
}

fn streamDoneOrError() bool {
    const base = codec.stream_base orelse return true;
    const flags = (base + 8)[0];
    return flags & 0x03 != 0;
}

// ============================================================================
// Open source (file or stream) and probe format
// ============================================================================

fn openSource(fmt_ctx_ptr: *?*c.AVFormatContext, path: ?[*:0]const u8, is_stream: bool) !void {
    var stream_probe_enabled = false;
    defer {
        if (stream_probe_enabled) {
            codec.stream_probe_mode = false;
        }
    }

    if (is_stream) {
        // Allocate AVIO buffer (32KB)
        const avio_buf_size: usize = 32768;
        const avio_buf = c.av_malloc(avio_buf_size) orelse return error.OutOfMemory;
        const avio = c.avio_alloc_context(
            @ptrCast(avio_buf),
            @intCast(avio_buf_size),
            0, // write_flag = 0 (read-only)
            null, // opaque (we use global codec state)
            streamRead,
            null, // write
            streamSeek,
        ) orelse {
            c.av_free(avio_buf);
            return error.AvioAlloc;
        };
        codec.avio_ctx = avio;
        codec.avio_buf = @ptrCast(avio_buf);
        avio.*.seekable = c.AVIO_SEEKABLE_NORMAL;

        const fc = c.avformat_alloc_context() orelse return error.FormatAlloc;
        fc.*.pb = avio;
        fc.*.flags |= c.AVFMT_FLAG_CUSTOM_IO | c.AVFMT_FLAG_NONBLOCK;
        fc.*.interrupt_callback.callback = streamInterrupt;
        fc.*.interrupt_callback.@"opaque" = null;
        fmt_ctx_ptr.* = fc;

        codec.stream_probe_mode = true;
        codec.stream_hit_idle = false;
        codec.stream_probe_deadline_ns = std.time.nanoTimestamp() + STREAM_PROBE_TIMEOUT_NS;
        stream_probe_enabled = true;

        const open_ret = c.avformat_open_input(fmt_ctx_ptr, null, null, null);
        if (open_ret < 0) {
            if (codec.stream_hit_idle) return error.StreamNeedData;
            return error.OpenInput;
        }
    } else {
        if (c.avformat_open_input(fmt_ctx_ptr, path, null, null) < 0)
            return error.OpenInput;
    }

    if (!is_stream or fmt_ctx_ptr.*.?.*.nb_streams == 0) {
        codec.stream_hit_idle = false;
        if (is_stream) {
            codec.stream_probe_deadline_ns = std.time.nanoTimestamp() + STREAM_PROBE_TIMEOUT_NS;
        }
        const info_ret = c.avformat_find_stream_info(fmt_ctx_ptr.*.?, null);
        if (info_ret < 0) {
            if (is_stream and codec.stream_hit_idle) return error.StreamNeedData;
            return error.StreamInfo;
        }
    }

    if (is_stream) {
        const fc = fmt_ctx_ptr.*.?;
        _ = c.av_seek_frame(fc, -1, 0, c.AVSEEK_FLAG_BYTE);
        if (fc.*.pb != null) {
            _ = c.avio_seek(fc.*.pb, 0, 0);
            fc.*.pb.*.eof_reached = 0;
            fc.*.pb.*.@"error" = 0;
        }
        _ = c.avformat_flush(fc);
    }
}

fn openCodec() !void {
    const fc = codec.fmt_ctx orelse return error.NoFormat;

    codec.video_idx = c.av_find_best_stream(fc, c.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
    if (codec.video_idx < 0) return error.NoVideoStream;

    const stream = fc.*.streams[@intCast(codec.video_idx)];
    codec.time_base = stream.*.time_base;

    const codec_id = stream.*.codecpar.*.codec_id;
    const preferred_dec =
        if (codec_id == c.AV_CODEC_ID_AV1)
            c.avcodec_find_decoder_by_name("libdav1d")
        else
            null;
    const dec = preferred_dec orelse c.avcodec_find_decoder(codec_id) orelse return error.NoDecoder;
    codec.codec_ctx = c.avcodec_alloc_context3(dec) orelse return error.AllocCodec;
    _ = c.avcodec_parameters_to_context(codec.codec_ctx.?, stream.*.codecpar);
    codec.codec_ctx.?.*.thread_count = 2;
    if (c.avcodec_open2(codec.codec_ctx.?, dec, null) < 0) return error.OpenCodec;

    codec.width = codec.codec_ctx.?.*.width;
    codec.height = codec.codec_ctx.?.*.height;

    if (stream.*.duration != c.AV_NOPTS_VALUE) {
        codec.duration_us = c.av_rescale_q(stream.*.duration, stream.*.time_base, .{ .num = 1, .den = 1000000 });
    } else if (fc.*.duration != c.AV_NOPTS_VALUE) {
        codec.duration_us = fc.*.duration;
    }

    codec.frame = c.av_frame_alloc();
    codec.pkt = c.av_packet_alloc();
    if (codec.frame == null or codec.pkt == null) return error.AllocFrame;
}

// ============================================================================
// Decode one frame into a slot
// ============================================================================

fn decodeOneFrame(pool: [*]u8, slot: u8) struct { ok: bool, eof: bool, w: u16, h: u16, pts: i64 } {
    const fc = codec.fmt_ctx orelse return .{ .ok = false, .eof = true, .w = 0, .h = 0, .pts = 0 };
    const frame = codec.frame orelse return .{ .ok = false, .eof = true, .w = 0, .h = 0, .pts = 0 };
    const pkt = codec.pkt orelse return .{ .ok = false, .eof = true, .w = 0, .h = 0, .pts = 0 };
    const cc = codec.codec_ctx orelse return .{ .ok = false, .eof = true, .w = 0, .h = 0, .pts = 0 };
    // Keep reading packets until we get a video frame
    while (true) {
        const read_ret = c.av_read_frame(fc, pkt);
        if (read_ret < 0) {
            if (read_ret == AVERROR_EAGAIN or (read_ret == c.AVERROR_EOF and !streamDoneOrError())) {
                return .{ .ok = false, .eof = false, .w = 0, .h = 0, .pts = 0 };
            }
            return .{ .ok = false, .eof = true, .w = 0, .h = 0, .pts = 0 };
        }
        defer c.av_packet_unref(pkt);

        if (pkt.*.stream_index != codec.video_idx) continue;

        const send_ret = c.avcodec_send_packet(cc, pkt);
        if (send_ret < 0) continue;

        const recv_ret = c.avcodec_receive_frame(cc, frame);
        if (recv_ret < 0) continue; // EAGAIN → need more packets

        defer c.av_frame_unref(frame);

        // Compute PTS
        var pts_us: i64 = 0;
        if (frame.*.pts != c.AV_NOPTS_VALUE) {
            pts_us = c.av_rescale_q(frame.*.pts, codec.time_base, .{ .num = 1, .den = 1000000 });
        }

        const fw: usize = @intCast(frame.*.width);
        const fh: usize = @intCast(frame.*.height);
        if (fw * fh * 4 + PIXEL_OFFSET > SLOT_SIZE) continue;

        if (codec.sws_ctx == null and fw > 0 and fh > 0) {
            codec.sws_ctx = c.sws_getContext(
                @intCast(fw),
                @intCast(fh),
                frame.*.format,
                @intCast(fw),
                @intCast(fh),
                c.AV_PIX_FMT_BGRA,
                c.SWS_BILINEAR,
                null,
                null,
                null,
            );
        }
        const sws = codec.sws_ctx orelse continue;

        // Convert YUV → BGRA directly into slot
        const dst_base = pool + @as(usize, slot) * SLOT_SIZE;
        var dst_ptr: [*]u8 = dst_base + PIXEL_OFFSET;
        var dst_linesize: c_int = @intCast(fw * 4);

        _ = c.sws_scale(
            sws,
            &frame.*.data,
            &frame.*.linesize,
            0,
            frame.*.height,
            @ptrCast(&dst_ptr),
            &dst_linesize,
        );

        // Write slot header
        const hdr: *align(1) c.vid_slot_header_t = @ptrCast(dst_base);
        hdr.width = @intCast(fw);
        hdr.height = @intCast(fh);
        hdr.pts_us = pts_us;

        return .{ .ok = true, .eof = false, .w = @intCast(fw), .h = @intCast(fh), .pts = pts_us };
    }
}

// ============================================================================
// SCM_RIGHTS: receive fd
// ============================================================================

const scm = @cImport({
    @cInclude("sys/socket.h");
});

fn recvFd(sock: std.posix.fd_t) !std.posix.fd_t {
    var dummy: [1]u8 = .{0};
    var iov = scm.struct_iovec{
        .iov_base = &dummy,
        .iov_len = 1,
    };
    var cmsg_buf: [scm.CMSG_SPACE(@sizeOf(c_int))]u8 align(@alignOf(scm.struct_cmsghdr)) = undefined;
    @memset(&cmsg_buf, 0);
    var msg: scm.struct_msghdr = std.mem.zeroes(scm.struct_msghdr);
    msg.msg_iov = @ptrCast(&iov);
    msg.msg_iovlen = 1;
    msg.msg_control = &cmsg_buf;
    msg.msg_controllen = cmsg_buf.len;

    const n = scm.recvmsg(sock, &msg, 0);
    if (n <= 0) return error.RecvFailed;

    // Manual CMSG parsing — CMSG_FIRSTHDR / CMSG_DATA macros don't translate through @cImport
    if (msg.msg_controllen < @sizeOf(scm.struct_cmsghdr)) return error.NoCmsg;
    const cmsg: *scm.struct_cmsghdr = @ptrCast(@alignCast(msg.msg_control));
    if (cmsg.cmsg_level != scm.SOL_SOCKET or cmsg.cmsg_type != scm.SCM_RIGHTS) return error.NoCmsg;

    // CMSG_DATA = pointer just past the cmsghdr struct (aligned)
    const data_ptr: [*]u8 = @as([*]u8, @ptrCast(cmsg)) + @sizeOf(scm.struct_cmsghdr);
    const fd_ptr: *align(1) const c_int = @ptrCast(data_ptr);
    return fd_ptr.*;
}

// ============================================================================
// Main loop: read command, execute, respond
// ============================================================================

pub fn main() !void {
    var args = std.process.args();
    _ = args.skip();
    const sock_fd: std.posix.fd_t = try std.fmt.parseInt(i32, args.next() orelse return error.MissingArg, 10);
    const pool_fd: std.posix.fd_t = try std.fmt.parseInt(i32, args.next() orelse return error.MissingArg, 10);
    const num_slots: usize = try std.fmt.parseInt(usize, args.next() orelse return error.MissingArg, 10);

    const pool_size = num_slots * SLOT_SIZE;
    const pool: [*]u8 = @ptrCast(try std.posix.mmap(null, pool_size, std.posix.PROT.READ | std.posix.PROT.WRITE, .{ .TYPE = .SHARED }, pool_fd, 0));
    std.posix.close(pool_fd);

    stderr.print("[vid-decoder] ready (slots={d})\n", .{num_slots}) catch {};

    var cmd: c.vid_cmd_t = undefined;
    var path_buf: [4096]u8 = undefined;

    while (true) {
        readExact(sock_fd, std.mem.asBytes(&cmd)) catch break;

        // Read path if present
        const path_len: usize = @min(cmd.path_len, path_buf.len - 1);
        if (path_len > 0) {
            readExact(sock_fd, path_buf[0..path_len]) catch break;
        }
        path_buf[path_len] = 0;

        var resp = c.vid_resp_t{
            .resp = 0,
            .slot = cmd.slot,
            .width = 0,
            .height = 0,
            .err_len = 0,
            .pts_us = 0,
        };

        switch (cmd.op) {
            c.VID_OP_OPEN_FILE => {
                codec.close();
                const path_z: [*:0]const u8 = @ptrCast(&path_buf);
                openSource(&codec.fmt_ctx, path_z, false) catch {
                    sendError(sock_fd, "failed to open file");
                    continue;
                };
                openCodec() catch {
                    sendError(sock_fd, "failed to open codec");
                    codec.close();
                    continue;
                };
                resp.resp = c.VID_RESP_METADATA;
                resp.width = @intCast(codec.width);
                resp.height = @intCast(codec.height);
                resp.pts_us = codec.duration_us;
                writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
            },

            c.VID_OP_OPEN_STREAM => {
                codec.close();
                // Receive data fd via SCM_RIGHTS
                const data_fd = recvFd(sock_fd) catch {
                    sendError(sock_fd, "failed to receive data fd");
                    continue;
                };
                const data_ptr = std.posix.mmap(null, STREAM_MAP_SIZE, std.posix.PROT.READ, .{ .TYPE = .SHARED }, data_fd, 0) catch {
                    std.posix.close(data_fd);
                    sendError(sock_fd, "failed to mmap data fd");
                    continue;
                };
                codec.stream_base = @ptrCast(data_ptr);
                codec.stream_read_pos = 0;
                std.posix.close(data_fd);

                openSource(&codec.fmt_ctx, null, true) catch |err| {
                    switch (err) {
                        error.StreamNeedData => {
                            resp.resp = c.VID_RESP_WAIT;
                            writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
                            codec.close();
                            continue;
                        },
                        else => {
                            sendError(sock_fd, "failed to open stream");
                            codec.close();
                            continue;
                        },
                    }
                };
                openCodec() catch {
                    sendError(sock_fd, "failed to open stream codec");
                    codec.close();
                    continue;
                };
                resp.resp = c.VID_RESP_METADATA;
                resp.width = @intCast(codec.width);
                resp.height = @intCast(codec.height);
                resp.pts_us = codec.duration_us;
                writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
            },

            c.VID_OP_DECODE => {
                const result = decodeOneFrame(pool, cmd.slot);
                if (result.ok) {
                    resp.resp = c.VID_RESP_FRAME;
                    resp.slot = cmd.slot;
                    resp.width = result.w;
                    resp.height = result.h;
                    resp.pts_us = result.pts;
                } else if (result.eof) {
                    resp.resp = c.VID_RESP_EOF;
                } else {
                    resp.resp = c.VID_RESP_WAIT;
                }
                writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
            },

            c.VID_OP_CLOSE => {
                codec.close();
                // No response needed for close
            },

            c.VID_OP_DECODE_RAW => {
                // Raw frame decode: param=data_len, path_len=codec_id (264=H.264, 86=VP8)
                const data_len: usize = cmd.param;
                const codec_id_hint: u32 = cmd.reserved2;

                // Read frame data from socket (heap-allocated for large frames)
                const max_frame = 512 * 1024;
                const alloc_len = @min(data_len, max_frame);
                const frame_buf = std.heap.c_allocator.alloc(u8, alloc_len) catch {
                    sendError(sock_fd, "frame alloc failed");
                    continue;
                };
                defer std.heap.c_allocator.free(frame_buf);
                const read_len = alloc_len;
                readExact(sock_fd, frame_buf) catch break;
                // Discard excess if frame > buffer
                if (data_len > max_frame) {
                    var skip_buf: [4096]u8 = undefined;
                    var remaining = data_len - max_frame;
                    while (remaining > 0) {
                        const chunk = @min(remaining, skip_buf.len);
                        readExact(sock_fd, skip_buf[0..chunk]) catch break;
                        remaining -= chunk;
                    }
                }

                // Lazy-init raw codec context if needed
                if (codec.codec_ctx == null) {
                    const avcodec_id: c_uint = if (codec_id_hint == 264) c.AV_CODEC_ID_H264 else if (codec_id_hint == 86) c.AV_CODEC_ID_VP8 else c.AV_CODEC_ID_H264;
                    const dec = c.avcodec_find_decoder(avcodec_id);
                    if (dec == null) {
                        sendError(sock_fd, "no decoder for raw codec");
                        continue;
                    }
                    codec.codec_ctx = c.avcodec_alloc_context3(dec);
                    if (codec.codec_ctx == null) {
                        sendError(sock_fd, "failed to alloc raw codec ctx");
                        continue;
                    }
                    codec.codec_ctx.?.*.thread_count = 2;
                    if (c.avcodec_open2(codec.codec_ctx.?, dec, null) < 0) {
                        c.avcodec_free_context(@ptrCast(&codec.codec_ctx));
                        sendError(sock_fd, "failed to open raw codec");
                        continue;
                    }
                    codec.frame = c.av_frame_alloc();
                    codec.pkt = c.av_packet_alloc();
                    stderr.print("[vid-decoder] raw codec opened (id={d})\n", .{avcodec_id}) catch {};
                }

                const cc = codec.codec_ctx.?;
                const frame = codec.frame.?;
                const pkt = codec.pkt.?;

                // Feed data to decoder
                pkt.*.data = frame_buf.ptr;
                pkt.*.size = @intCast(read_len);
                const send_ret = c.avcodec_send_packet(cc, pkt);
                pkt.*.data = null;
                pkt.*.size = 0;

                if (send_ret < 0) {
                    resp.resp = c.VID_RESP_ERROR;
                    resp.err_len = 0;
                    writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
                    continue;
                }

                const recv_ret = c.avcodec_receive_frame(cc, frame);
                if (recv_ret < 0) {
                    // EAGAIN — need more data, not an error
                    resp.resp = c.VID_RESP_ERROR;
                    resp.err_len = 0;
                    writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
                    continue;
                }
                defer c.av_frame_unref(frame);

                const fw: usize = @intCast(frame.*.width);
                const fh: usize = @intCast(frame.*.height);

                // Lazy-init sws context
                if (codec.sws_ctx == null and fw > 0 and fh > 0) {
                    codec.width = @intCast(fw);
                    codec.height = @intCast(fh);
                    codec.sws_ctx = c.sws_getContext(
                        @intCast(fw),
                        @intCast(fh),
                        frame.*.format,
                        @intCast(fw),
                        @intCast(fh),
                        c.AV_PIX_FMT_BGRA,
                        c.SWS_BILINEAR,
                        null,
                        null,
                        null,
                    );
                    stderr.print("[vid-decoder] raw: {d}x{d}\n", .{ fw, fh }) catch {};
                }

                if (fw * fh * 4 + PIXEL_OFFSET > SLOT_SIZE or codec.sws_ctx == null) {
                    resp.resp = c.VID_RESP_ERROR;
                    resp.err_len = 0;
                    writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
                    continue;
                }

                // Convert to BGRA in slot
                const dst_base = pool + @as(usize, cmd.slot) * SLOT_SIZE;
                var dst_ptr: [*]u8 = dst_base + PIXEL_OFFSET;
                var dst_linesize: c_int = @intCast(fw * 4);
                _ = c.sws_scale(codec.sws_ctx.?, &frame.*.data, &frame.*.linesize, 0, frame.*.height, @ptrCast(&dst_ptr), &dst_linesize);

                // Write slot header
                const hdr: *align(1) c.vid_slot_header_t = @ptrCast(dst_base);
                hdr.width = @intCast(fw);
                hdr.height = @intCast(fh);
                hdr.pts_us = if (frame.*.pts != c.AV_NOPTS_VALUE) frame.*.pts else 0;

                resp.resp = c.VID_RESP_FRAME;
                resp.slot = cmd.slot;
                resp.width = @intCast(fw);
                resp.height = @intCast(fh);
                resp.pts_us = hdr.pts_us;
                writeAll(sock_fd, std.mem.asBytes(&resp)) catch break;
            },

            else => {},
        }
    }

    codec.close();
}

fn sendError(sock: std.posix.fd_t, msg: []const u8) void {
    var resp = c.vid_resp_t{
        .resp = c.VID_RESP_ERROR,
        .slot = 0,
        .width = 0,
        .height = 0,
        .err_len = @intCast(@min(msg.len, 65535)),
        .pts_us = 0,
    };
    writeAll(sock, std.mem.asBytes(&resp)) catch return;
    writeAll(sock, msg[0..@min(msg.len, 65535)]) catch return;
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
