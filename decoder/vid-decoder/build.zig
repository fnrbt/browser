const std = @import("std");

pub fn build(b: *std.Build) void {
    const target = b.resolveTargetQuery(.{
        .cpu_arch = .x86_64,
        .os_tag = .linux,
        .abi = .musl,
    });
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

    // Static FFmpeg built by Containerfile.
    exe.addSystemIncludePath(.{ .cwd_relative = "/usr/include" });
    exe.addSystemIncludePath(.{ .cwd_relative = "/opt/ffmpeg/include" });
    exe.addLibraryPath(.{ .cwd_relative = "/opt/ffmpeg/lib" });
    exe.addLibraryPath(.{ .cwd_relative = "/usr/lib" });
    exe.linkSystemLibrary("avformat");
    exe.linkSystemLibrary("avcodec");
    exe.linkSystemLibrary("swscale");
    exe.linkSystemLibrary("swresample");
    exe.linkSystemLibrary("avutil");
    exe.linkSystemLibrary("z");
    exe.linkSystemLibrary("m");
    exe.linkSystemLibrary("pthread");

    b.installArtifact(exe);
}
