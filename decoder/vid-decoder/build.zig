const std = @import("std");

pub fn build(b: *std.Build) void {
    const target = b.standardTargetOptions(.{});
    const optimize = b.standardOptimizeOption(.{});

    const exe = b.addExecutable(.{
        .name = "vid-decoder",
        .root_source_file = b.path("main.zig"),
        .target = target,
        .optimize = optimize,
        .link_libc = true,
    });

    // protocol.h lives in current directory
    exe.addIncludePath(b.path("."));

    // ffmpeg system headers and libraries.  In Alpine (the build env),
    // libs live in /usr/lib; on Debian/Ubuntu they're under
    // /usr/lib/x86_64-linux-gnu.  Try both — Zig silently skips
    // non-existent paths.
    exe.addSystemIncludePath(.{ .cwd_relative = "/usr/include" });
    exe.addLibraryPath(.{ .cwd_relative = "/usr/lib" });
    exe.addLibraryPath(.{ .cwd_relative = "/usr/lib/x86_64-linux-gnu" });
    exe.linkSystemLibrary("avformat");
    exe.linkSystemLibrary("avcodec");
    exe.linkSystemLibrary("swscale");
    exe.linkSystemLibrary("avutil");

    b.installArtifact(exe);
}
