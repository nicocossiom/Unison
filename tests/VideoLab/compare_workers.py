"""Compare the CLI and the native workers built by build-transcoder.sh."""
from concurrent.futures import ThreadPoolExecutor
import io
import json
from pathlib import Path
import subprocess
import sys
import zlib
import zipfile
from transcoding import memory, fragments, measure, trial, profiles


def packets(parts):
    # The Unison free box stores length-prefixed SPS and PPS. Each mdat is one picture.
    parameters = b""
    for part in parts:
        pos = 0
        while pos < len(part):
            size = int.from_bytes(part[pos:pos+4], "big")
            box = part[pos:pos+size]
            if size < 8 or len(box) != size:
                raise ValueError("Invalid MP4 box")
            if box[4:12] == b"freeUNI1":
                parameters = box[28:]
            if box[4:8] == b"mdat":
                data = parameters + box[8:]
                parameters = b""
                out = bytearray()
                while data:
                    n = int.from_bytes(data[:4], "big")
                    if not n or n+4 > len(data):
                        raise ValueError("Invalid AVC length")
                    out += b"\x00\x00\x00\x01" + data[4:4+n]
                    data = data[n+4:]
                yield len(out).to_bytes(4, "little") + out
            pos += size


def package(label, files):
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for path in files:
            archive.write(path, path.name)
    print(label, "bytes", sum(p.stat().st_size for p in files), "zip", buf.tell(), flush=True)


def fixed_group(folder, sample, count, device, tuned=False):
    # All inputs need to be known at process start. File-fed for the memory check.
    args = [str(folder/"ffmpeg.exe"), "-nostdin", "-loglevel", "error"]
    if tuned:
        args += ["-filter_threads", "1"]
    if device:
        args += ["-init_hw_device", device]
    for _ in range(count):
        args += "-probesize 32 -analyzeduration 1 -threads 1 -f mov -i".split() + [sample]
    for i in range(count):
        args += ["-map", f"{i}:v"]
    if tuned:
        args += ["-threads:v", "1"]
    args += "-vf scale=512:390,format=nv12 -fps_mode passthrough -bf 0 -g 12 -b:v 350k -maxrate 450k -bufsize 350k".split()
    args += profiles["nvidia"][2].split() + ["-f", "framecrc", "pipe:1"]
    with subprocess.Popen(args, stdout=subprocess.PIPE) as proc:
        try:
            data, _ = proc.communicate(timeout=45)
        except subprocess.TimeoutExpired:
            proc.kill()
            raise
        if proc.returncode:
            raise RuntimeError(f"Fixed group failed: {device}")
        result = memory(proc)
    records = [line.split(b",") for line in data.splitlines() if not line.startswith(b"#")]
    first = (folder/"separate-1.h264").read_bytes()
    for i in range(count):
        pos = 0
        for fields in records:
            if int(fields[0]) != i:
                continue
            size = int(fields[4])
            assert zlib.adler32(first[pos:pos+size], 0) == int(fields[5], 16)
            pos += size
        assert pos == len(first)
    print(json.dumps(dict(mode=device or "default", inputs=count, tuned=tuned, frames=len(records), **result)), flush=True)


if __name__ == "__main__":
    folder = Path("artifacts/transcoder")
    parts = fragments(Path(sys.argv[1]).read_bytes())
    raw = list(packets(parts))
    assert len(raw) == len(parts)
    dlls = list(folder.glob("*-*.dll"))
    package("cli", dlls + [folder/"ffmpeg.exe"])
    package("worker", [p for p in dlls if p.name.startswith(("avcodec-", "avutil-", "swscale-", "libwinpthread-"))] + [folder/"lab.exe"])
    profiles["cli-d3d"] = ("-init_hw_device d3d11va=dx:,vendor_id=0x10de", *profiles["nvidia"][1:])
    for name in ("nvidia", "cli-d3d"):
        with ThreadPoolExecutor(3) as pool:
            jobs = [pool.submit(trial, name, parts, str(folder/"ffmpeg.exe")) for _ in range(3)]
            for job in jobs:
                print(json.dumps(job.result()), flush=True)
    reference = None
    for count in (1, 3):
        for mode in ("separate", "cuda", "d3d11va"):
            path = folder / f"{mode}-{count}.h264"
            result = measure(f"{mode}-{count}", raw, [str(folder/"lab.exe"), str(count), mode, str(path)])
            if "error" not in result:
                probe = subprocess.check_output(["ffprobe", "-v", "error", "-count_frames", "-show_entries",
                    "stream=width,height,nb_read_frames", "-of", "csv=p=0", str(path)], text=True)
                if reference is None:
                    reference = path.read_bytes()
                result["matches_first_native_stream"] = reference == path.read_bytes()
                assert probe.strip() == f"512,390,{len(raw)}", probe
            print(json.dumps(result), flush=True)
    for device in ("d3d11va=dx:,vendor_id=0x10de", "cuda", None):
        for tuned in (False, True):
            fixed_group(folder, sys.argv[1], 3, device, tuned)
