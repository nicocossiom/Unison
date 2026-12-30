"""Feed one real Unison MP4 fragment at a time. Requires a local FFmpeg installation."""
import argparse
import ctypes
import os
from concurrent.futures import ThreadPoolExecutor
import json
import re
import statistics
import subprocess
import threading
import time
from pathlib import Path

clock = time.perf_counter
profiles = {
    "copy": ("", "", "-c:v copy"),
    "intel": ("", "scale=512:390,format=nv12", "-c:v h264_qsv -async_depth 1"),
    "intel-upload": ("-init_hw_device qsv=qs -filter_hw_device qs",
                     "format=nv12,hwupload=extra_hw_frames=8,scale_qsv=w=512:h=390", "-c:v h264_qsv -async_depth 1"),
    "intel-gpu": ("-hwaccel qsv -hwaccel_output_format qsv -c:v h264_qsv -async_depth 1",
                  "scale_qsv=w=512:h=390", "-c:v h264_qsv -async_depth 1"),
    "nvidia": ("", "scale=512:390,format=nv12", "-c:v h264_nvenc -tune ull -zerolatency 1 -delay 0"),
    "nvidia-gpu": ("-hwaccel cuda -hwaccel_output_format cuda",
                   "scale_cuda=512:390", "-c:v h264_nvenc -tune ull -zerolatency 1 -delay 0"),
    "cuvid": ("-hwaccel cuda -hwaccel_output_format cuda -c:v h264_cuvid -resize 512x390",
              "null", "-c:v h264_nvenc -tune ull -zerolatency 1 -delay 0"),
    "mf": ("", "scale=512:390,format=nv12", "-c:v h264_mf -hw_encoding 1 -scenario display_remoting"),
    "mf-gpu": ("-hwaccel d3d11va -hwaccel_output_format d3d11",
               "scale_d3d11=width=512:height=390:format=nv12", "-c:v h264_mf -hw_encoding 1 -scenario display_remoting"),
    "intel-d3d": ("-init_hw_device d3d11va=dx:,vendor_id=0x8086 -hwaccel d3d11va -hwaccel_device dx -hwaccel_output_format d3d11",
                  "scale_d3d11=width=512:height=390:format=nv12,hwmap=derive_device=qsv,format=qsv", "-c:v h264_qsv -async_depth 1"),
    "vaapi": ("-hwaccel vaapi -hwaccel_output_format vaapi",
              "scale_vaapi=w=512:h=390", "-c:v h264_vaapi -async_depth 1"),
}


def fragments(data):
    offsets = []
    pos = 0
    while pos < len(data):
        size = int.from_bytes(data[pos:pos+4], "big")
        if size < 8 or pos + size > len(data):
            raise ValueError("Expected a complete Unison fragmented MP4")
        if data[pos+4:pos+8] == b"moof":
            offsets.append(pos)
        pos += size
    if len(offsets) < 3:
        raise ValueError("Need at least three pictures")
    offsets[0] = 0
    offsets.append(len(data))
    return [data[a:b] for a, b in zip(offsets, offsets[1:])]


def trial(name, frames, executable="ffmpeg"):
    decode, scale, encode = profiles[name]
    args = "ffmpeg -nostdin -hide_banner -benchmark -nostats -probesize 32 -analyzeduration 1 -threads 1".split()
    args += decode.split() + "-f mov -i pipe:0 -an -fps_mode passthrough".split()
    if scale:
        args += ["-vf", scale] + "-bf 0 -g 12 -b:v 350k -maxrate 450k -bufsize 350k".split()
    args += encode.split() + "-flush_packets 1 -f framecrc pipe:1".split()
    args[0] = executable
    return measure(name, frames, args)


def memory(proc):
    # FFmpeg on Windows labels PeakPagefileUsage as maxrss.
    class Counters(ctypes.Structure):
        _fields_ = [("cb", ctypes.c_uint32), ("faults", ctypes.c_uint32),
                    ("working", ctypes.c_size_t), ("current", ctypes.c_size_t),
                    ("pools", ctypes.c_size_t * 4), ("commit", ctypes.c_size_t),
                    ("peak", ctypes.c_size_t)]

    counters = Counters()
    counters.cb = ctypes.sizeof(counters)
    if not ctypes.windll.psapi.GetProcessMemoryInfo(ctypes.c_void_p(int(proc._handle)),
                                                    ctypes.byref(counters), counters.cb):
        raise ctypes.WinError()
    return dict(peak_working_MiB=round(counters.working / 2**20, 1),
                peak_commit_MiB=round(counters.peak / 2**20, 1))


def measure(name, frames, args):
    sent, received, sizes, errors = [], [], [], []
    start = clock()
    with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as proc:
        def read():
            for line in proc.stdout:
                if not line.startswith(b"#"):
                    received.append(clock())
                    sizes.append(int(line.split(b",")[4]))

        output = threading.Thread(target=read)
        log = threading.Thread(target=lambda: errors.extend(proc.stderr))
        timer = threading.Timer(45 + len(frames) / 12, proc.kill)
        timer.start()
        output.start()
        log.start()
        try:
            for i, frame in enumerate(frames):
                sent.append(clock())
                proc.stdin.write(frame)
                proc.stdin.flush()
                time.sleep(1 if i in (0, len(frames)-1) else 1/12)
            before_close = len(received)
            proc.stdin.close()
        except (BrokenPipeError, OSError):
            before_close = 0
            try:
                proc.stdin.close()
            except OSError:
                pass
        finally:
            proc.wait()
            output.join()
            log.join()
            timer.cancel()
        metrics = memory(proc) if os.name == "nt" else {}
    log = b"".join(errors).decode(errors="replace")
    if proc.returncode or len(received) != len(frames):
        return dict(mode=name, error=log[:1500], received=len(received))
    ms = [round(1000*(b-a), 1) for a, b in zip(sent, received)]
    peak = re.search(r"maxrss=(\d+)KiB", log)
    if not metrics and peak:
        metrics["peak_MiB"] = round(int(peak[1])/1024, 1)
    cpu = re.search(r"utime=([\d.]+)s stime=([\d.]+)s", log)
    return dict(mode=name, first_ms=round((received[0]-start)*1000), idle_tail=len(frames)-before_close,
                median_ms=statistics.median(ms[1:]), frames=len(ms), bytes=sum(sizes),
                **metrics,
                cpu_s=round(sum(map(float, cpu.groups())), 3) if cpu else None)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("sample", type=Path)
    parser.add_argument("--modes", nargs="+", choices=profiles, default=["copy", "intel", "nvidia", "nvidia-gpu"])
    parser.add_argument("--parallel", type=int, choices=range(1, 9), default=1)
    options = parser.parse_args()
    frames = fragments(options.sample.read_bytes())
    with ThreadPoolExecutor(options.parallel) as pool:
        for name in options.modes:
            jobs = [pool.submit(trial, name, frames) for _ in range(options.parallel)]
            for job in jobs:
                print(json.dumps(job.result()), flush=True)
