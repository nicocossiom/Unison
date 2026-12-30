#!/usr/bin/env bash
# Build Windows x64 decoder assets with a Linux/WSL MinGW cross toolchain.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
out="$root/artifacts/studio-video"
mkdir -p "$out"
work=${UNISON_FFMPEG_WORK:-$(mktemp -d)}
mkdir -p "$work"
cd "$work"
if [[ ! -f ff.tar.xz ]]; then
    curl -fsSL https://ffmpeg.org/releases/ffmpeg-8.0.1.tar.xz -o ff.tar.xz
fi
echo "05ee0b03119b45c0bdb4df654b96802e909e0a752f72e4fe3794f487229e5a41  ff.tar.xz" | sha256sum -c -
if [[ ! -f ffmpeg-8.0.1/libavcodec/avcodec-62.dll ]]; then
    tar xf ff.tar.xz
    (
    cd ffmpeg-8.0.1
./configure --target-os=mingw32 --arch=x86_64 --cross-prefix=x86_64-w64-mingw32- \
    --enable-cross-compile --disable-everything --disable-autodetect --disable-programs \
    --disable-doc --disable-debug --disable-avformat --disable-avdevice --disable-avfilter \
    --disable-swscale --disable-swresample --disable-network --enable-decoder=h264 \
    --enable-hwaccel=h264_d3d11va,h264_d3d11va2 --enable-d3d11va --enable-shared --disable-static \
    --enable-small --extra-ldflags=-static-libgcc
make -j"$(nproc)"
    )
fi
cd ffmpeg-8.0.1
cp libavcodec/avcodec-62.dll libavutil/avutil-60.dll "$out/"
runtime=$(x86_64-w64-mingw32-gcc -print-file-name=libwinpthread-1.dll)
if [[ -f "$runtime" ]]; then
    cp "${MINGW_COPYRIGHT:-/usr/share/doc/mingw-w64-common/copyright}" "$out/mingw-LICENSE"
    cp "$runtime" "$out/"
    x86_64-w64-mingw32-strip --strip-unneeded "$out/libwinpthread-1.dll"
fi
x86_64-w64-mingw32-strip --strip-unneeded "$out/avcodec-62.dll" "$out/avutil-60.dll"
cp COPYING.LGPLv2.1 "$out/FFmpeg-LICENSE"
cp "$root/build/Build-StudioVideo.sh" "$out/FFmpeg-BUILD"
cp "$work/ff.tar.xz" "$root/artifacts/ffmpeg-8.0.1.tar.xz"
x86_64-w64-mingw32-gcc -shared -O2 -s -static-libgcc -I. "$root/src/apps/Studio/Desktop/Video/Decoder.c" \
    -Llibavcodec -Llibavutil -lavcodec -lavutil -o "$out/UnisonDecoder.dll"
