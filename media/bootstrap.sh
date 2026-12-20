#!/bin/sh
# Opt-in Ubuntu build with the installed FFmpeg runtimes. No apt install,
# system changes or SDK cache; keep compiler and linker overrides local.
set -eu

version=$(dpkg-query -W -f='${Package} ${Version} ${Architecture} ${db:Status-Abbrev}\n' 'libavformat[0-9]*' |
    awk -v arch="$(dpkg --print-architecture)" \
        '$1 ~ /^libavformat[0-9]+(t64)?$/ && $3 == arch && $4 ~ /^.i/ {print $2}' |
    sort -V | tail -1)
if [ -z "$version" ]; then
    echo 'No installed libavformat runtime for this architecture' >&2
    exit 1
fi

sdk=$(mktemp -d)
trap 'rm -rf "$sdk"' EXIT
set --
for lib in $AV_LIBS; do set -- "$@" "$lib-dev=$version"; done
(
    cd "$sdk"
    apt-get download "$@"
    for package in *.deb; do dpkg-deb -x "$package" .; done
)

# The unversioned development links point at the precise installed SONAME
# files. Link those by name in the system search path, not the SDK archives.
libs=
for lib in $AV_LIBS; do
    target=$(readlink "$sdk"/usr/lib/*/"$lib.so")
    libs="$libs -l:${target##*/}"
done
for header in "$sdk"/usr/include/*/libavformat/avformat.h; do
    includes=${header%/libavformat/avformat.h}
done
"$MAKE" -B rbt-media AV_CFLAGS="-I$includes -I$sdk/usr/include" AV_LDLIBS="$libs"
