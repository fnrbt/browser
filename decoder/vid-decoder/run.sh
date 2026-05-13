#!/bin/sh
# Run the bundled vid-decoder under its bundled musl ld so it doesn't
# depend on the host's libc / ffmpeg installation.  The binary itself was
# built statically against Alpine 3.22's musl + dynamically-linked
# ffmpeg6/dav1d; its transitive .so closure lives in ./libs alongside
# this script.  See Containerfile for build details.

DIR="$(cd "$(dirname "$0")" && pwd)"
exec "$DIR/libs/ld-musl-x86_64.so.1" --library-path "$DIR/libs" "$DIR/vid-decoder" "$@"
