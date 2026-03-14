const std = @import("std");

pub fn build(b: *std.Build) void {
    const target = b.resolveTargetQuery(.{
        .cpu_arch = .x86_64,
        .os_tag = .linux,
        .abi = .musl,
    });
    const optimize = b.standardOptimizeOption(.{});

    // Build as static library — gcc handles final link
    const lib = b.addStaticLibrary(.{
        .name = "img-decoder",
        .root_source_file = b.path("src/main.zig"),
        .target = target,
        .optimize = optimize,
        .link_libc = true,
    });

    // stb headers live in src/
    lib.addIncludePath(b.path("src"));

    // libwebp headers
    lib.addSystemIncludePath(.{ .cwd_relative = "/usr/include" });

    // Compile stb implementation (C source)
    lib.addCSourceFile(.{
        .file = b.path("src/stb_impl.c"),
        .flags = &.{ "-O2", "-DSTBI_NO_STDIO" },
    });

    // Compile AVIF wrapper (C source, links against libavif)
    lib.addCSourceFile(.{
        .file = b.path("src/avif_impl.c"),
        .flags = &.{"-O2"},
    });

    b.installArtifact(lib);
}
