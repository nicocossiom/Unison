#!/usr/bin/env bash
# Build against the target distribution's libavcodec and libavutil.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
case $(uname -m) in
  x86_64) arch=x64 ;;
  aarch64) arch=arm64 ;;
  *) echo "Unsupported Linux architecture" >&2; exit 1 ;;
esac
out="$root/artifacts/studio-video-linux-$arch"
mkdir -p "$out"
if [[ -z ${FFMPEG_FLAGS:-} ]]; then
    FFMPEG_FLAGS=$(pkg-config --cflags --libs libavcodec libavutil)
fi
read -r -a flags <<< "$FFMPEG_FLAGS"
cc -std=c11 -O2 -fPIC -shared -fvisibility=hidden -Wl,-z,defs \
    "$root/src/apps/Studio/Desktop/Video/Decoder.c" "${flags[@]}" -o "$out/libUnisonDecoder.so"
