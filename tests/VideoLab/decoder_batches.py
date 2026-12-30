"""Compare D3D11 batch advancement to reading every picture back on Windows."""
import ctypes as c
from pathlib import Path
import json
import statistics
import subprocess
import sys
import time


def measure(frames, step):
    dll = c.CDLL(str(Path("artifacts/studio-video/UnisonDecoder.dll").resolve()))
    ctx = c.c_void_p()
    if dll.decoder_open(c.byref(ctx)) != 0:
        raise RuntimeError("Cannot open D3D11 decoder")
    pixels = c.create_string_buffer(3840 * 2160 * 3 // 2)
    width, height = c.c_int(), c.c_int()
    output, times = [], []
    try:
        for i, frame in enumerate(frames):
            start = time.perf_counter()
            if step and (i+1) % step:
                if dll.decoder_advance(ctx, frame, len(frame)) != 0:
                    raise RuntimeError(f"Cannot advance frame {i}")
            else:
                size = dll.decoder_read(ctx, frame, len(frame), pixels, len(pixels), c.byref(width), c.byref(height))
                if size <= 0 or size != width.value * height.value * 3 // 2:
                    raise RuntimeError(f"Invalid frame {i} ({size} bytes)")
            times.append(time.perf_counter()-start)
            if (i+1) % 8 == 0:
                output.append(pixels[:size])
    finally:
        dll.decoder_close(ctx)
    return output, sum(times[8:])*1000


if __name__ == "__main__":
    path = Path(sys.argv[1])
    packets = json.loads(subprocess.check_output(["ffprobe", "-v", "error", "-f", "h264", "-show_packets",
        "-show_entries", "packet=pos,size", "-of", "json", path]))["packets"]
    data = path.read_bytes()
    frames = [data[int(p["pos"]):int(p["pos"])+int(p["size"])] for p in packets[:128]]
    if len(frames) != 128:
        raise ValueError("Provide at least 128 frames")
    timings = {0: [], 8: []}
    for step in (0, 8, 8, 0, 0, 8):
        result, ms = measure(frames, step)
        if not any(timings.values()):
            reference = result
        if result != reference:
            raise RuntimeError("Presented frames differ")
        timings[step].append(round(ms, 1))
    print("120 frames, ms, identical NV12:", timings)
    for step in timings:
        print(step, statistics.median(timings[step]))
