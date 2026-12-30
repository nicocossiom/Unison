#!/usr/bin/env bash
# Windows x64 optional Server video worker. Requires MinGW, make, NASM, pkgconf and the Studio source archive.
set -eu
root=$(pwd)
out="$root/artifacts/video-worker"
mkdir -p "$1" "$out"
cd "$1"
if [ ! -f nv.tar.gz ]; then
    curl -fsSL https://codeload.github.com/FFmpeg/nv-codec-headers/tar.gz/refs/tags/n13.0.19.0 -o nv.tar.gz
fi
echo "86d15d1a7c0ac73a0eafdfc57bebfeba7da8264595bf531cf4d8db1c22940116  nv.tar.gz" | sha256sum -c -
tar xf nv.tar.gz
make -C nv-codec-headers-n13.0.19.0 PREFIX="$PWD/nv" install
export PKG_CONFIG_PATH="$PWD/nv/lib/pkgconfig"
src="$root/artifacts/ffmpeg-8.0.1.tar.xz"
echo "05ee0b03119b45c0bdb4df654b96802e909e0a752f72e4fe3794f487229e5a41  $src" | sha256sum -c -
if [ ! -d ffmpeg-8.0.1 ]; then tar xf "$src"; fi
cd ffmpeg-8.0.1
if [ ! -f ffbuild/config.mak ]; then
./configure --target-os=mingw32 --arch=x86_64 --cross-prefix=x86_64-w64-mingw32- --pkg-config=pkgconf \
    --enable-cross-compile --disable-everything --disable-autodetect --disable-ffprobe --disable-ffplay \
    --disable-doc --disable-debug --disable-avdevice --disable-network --enable-decoder=h264 \
    --enable-encoder=h264_nvenc --enable-nvenc --enable-ffnvcodec --enable-cuda --enable-d3d11va \
    --enable-demuxer=mov --enable-muxer=framecrc --enable-protocol=pipe,file --enable-filter=scale,format \
    --enable-shared --disable-static --enable-small --extra-ldflags=-static-libgcc
fi
make -j8
cp libavcodec/avcodec-62.dll libavutil/avutil-60.dll libswscale/swscale-9.dll "$out/"
cp "$(x86_64-w64-mingw32-gcc -print-file-name=libwinpthread-1.dll)" "$out/"
x86_64-w64-mingw32-strip --strip-unneeded "$out/"*.dll
cp COPYING.LGPLv2.1 "$out/FFmpeg-LICENSE"
cp "$root/build/Build-VideoWorker.sh" "$out/FFmpeg-BUILD"
cp "${MINGW_COPYRIGHT:-/usr/share/doc/mingw-w64-common/copyright}" "$out/mingw-LICENSE"
x86_64-w64-mingw32-gcc -O2 -s -static-libgcc -I. "$root/src/apps/Server/Video/Transcoder.c" \
    -Llibavcodec -Llibavutil -Llibswscale -lavcodec -lavutil -lswscale -lole32 -o "$out/UnisonTranscoder.exe"
