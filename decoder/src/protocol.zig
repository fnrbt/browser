/// Binary protocol for browser ↔ decoder communication.
/// All integers little-endian (native on x86-64).

pub const Op = enum(u8) { decode = 1 };

pub const Fit = enum(u8) {
    fill = 0, // stretch to exact target (VIPS_SIZE_FORCE)
    contain = 1, // fit within target, preserve aspect (VIPS_SIZE_DOWN)
    cover = 2, // cover target, crop overflow (VIPS_SIZE_BOTH + crop)
    none = 3, // no resize, decode at intrinsic size
    scale_down = 4, // like contain but never upscale
};

pub const Flags = packed struct(u8) {
    nearest: bool = false, // nearest-neighbor interpolation (image-rendering: pixelated)
    no_autorotate: bool = false, // skip EXIF orientation
    _pad: u6 = 0,
};

/// Request header: 16 bytes, followed by path_len bytes of UTF-8 path.
pub const Request = extern struct {
    op: u8,
    fit: u8,
    target_w: u16, // 0 = use intrinsic
    target_h: u16, // 0 = use intrinsic
    flags: u8,
    slot: u8,
    crop_x: u8, // 0-100%, object-position X (default 50 = center)
    crop_y: u8, // 0-100%, object-position Y (default 50 = center)
    _reserved: u16 = 0,
    path_len: u32,
};

/// Response header: 8 bytes.  On error, followed by err_len bytes of message.
pub const Response = extern struct {
    status: u8, // 0 = OK, 1 = ERR
    slot: u8,
    width: u16, // actual decoded width
    height: u16, // actual decoded height
    err_len: u16, // 0 on success; byte count of error message on failure
};

comptime {
    if (@sizeOf(Request) != 16) @compileError("Request must be 16 bytes");
    if (@sizeOf(Response) != 8) @compileError("Response must be 8 bytes");
}
