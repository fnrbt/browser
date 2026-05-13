#!/bin/sh
# Build vid-decoder via podman + extract the binary and its dynamic .so
# closure into ./vid-decoder and ./libs/.  The browser invokes run.sh,
# which exec's the bundled musl ld with these libs on its library path.
#
# Requires: podman.  No host ffmpeg/dev libs needed.

set -e
cd "$(dirname "$0")"

podman build -t vid-decoder-build -f Containerfile .

CID=$(podman create vid-decoder-build)
trap "podman rm '$CID' >/dev/null" EXIT

podman cp "$CID":/vid-decoder ./vid-decoder

mkdir -p libs
LIBS="
/lib/ld-musl-x86_64.so.1
/usr/lib/libavformat.so.60 /usr/lib/libavcodec.so.60
/usr/lib/libswscale.so.7   /usr/lib/libavutil.so.58
/usr/lib/libxml2.so.2      /usr/lib/libbz2.so.1
/usr/lib/libopenmpt.so.0   /usr/lib/libbluray.so.2
/usr/lib/libz.so.1         /usr/lib/libssl.so.3
/usr/lib/libcrypto.so.3    /usr/lib/librist.so.4
/usr/lib/libsrt.so.1.5     /usr/lib/libssh.so.4
/usr/lib/libzmq.so.5       /usr/lib/libswresample.so.4
/usr/lib/libvpx.so.9       /usr/lib/libwebpmux.so.3
/usr/lib/libdav1d.so.7     /usr/lib/libaom.so.3
/usr/lib/libjxl.so.0.10    /usr/lib/libjxl_threads.so.0.10
/usr/lib/libmp3lame.so.0   /usr/lib/libopus.so.0
/usr/lib/librav1e.so.0.7   /usr/lib/libSvtAv1Enc.so.2
/usr/lib/libtheoraenc.so.1 /usr/lib/libtheoradec.so.1
/usr/lib/libvorbis.so.0    /usr/lib/libvorbisenc.so.2
/usr/lib/libwebp.so.7      /usr/lib/libx264.so.164
/usr/lib/libx265.so.209    /usr/lib/libxvidcore.so.4
/usr/lib/libva.so.2        /usr/lib/libvpl.so.2
/usr/lib/libva-drm.so.2    /usr/lib/libva-x11.so.2
/usr/lib/libvdpau.so.1     /usr/lib/libX11.so.6
/usr/lib/libdrm.so.2       /usr/lib/liblzma.so.5
/usr/lib/libmpg123.so.0    /usr/lib/libvorbisfile.so.3
/usr/lib/libstdc++.so.6    /usr/lib/libgcc_s.so.1
/usr/lib/libmbedcrypto.so.16 /usr/lib/libcjson.so.1
/usr/lib/libsodium.so.26   /usr/lib/libsoxr.so.0
/usr/lib/libjxl_cms.so.0.10 /usr/lib/libhwy.so.1
/usr/lib/libbrotlidec.so.1 /usr/lib/libbrotlienc.so.1
/usr/lib/libogg.so.0       /usr/lib/libsharpyuv.so.0
/usr/lib/libnuma.so.1      /usr/lib/libXext.so.6
/usr/lib/libXfixes.so.3    /usr/lib/libX11-xcb.so.1
/usr/lib/libxcb.so.1       /usr/lib/libxcb-dri3.so.0
/usr/lib/libgomp.so.1      /usr/lib/liblcms2.so.2
/usr/lib/libbrotlicommon.so.1 /usr/lib/libXau.so.6
/usr/lib/libXdmcp.so.6     /usr/lib/libbsd.so.0
/usr/lib/libmd.so.0
"
for lib in $LIBS; do
    podman cp "$CID:$lib" "libs/$(basename "$lib")"
done

echo "Built ./vid-decoder + $(ls libs/ | wc -l) bundled libs."
echo "Run via ./run.sh"
