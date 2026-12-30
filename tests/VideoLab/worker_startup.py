"""Measure the shipped worker without modifying its wire protocol or binary."""
import argparse
from contextlib import contextmanager, nullcontext
import statistics
import struct
import subprocess
import threading
import time
from pathlib import Path


def trial(exe, frame):
    start = time.perf_counter()
    with subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as worker:
        spawned = time.perf_counter()
        watchdog = threading.Timer(20, worker.kill)
        watchdog.start()

        def request(data, first_picture=True):
            worker.stdin.write(struct.pack("<III", 0, 720, len(data)) + data)
            worker.stdin.flush()
            size, = struct.unpack("<i", worker.stdout.read(4))
            if (data and (size == 0 or first_picture and size > 0)) or (not data and size != 0):
                raise ValueError(f"Unexpected response {size}")
            if len(worker.stdout.read(abs(size))) != abs(size):
                raise EOFError("Incomplete worker response")
            return time.perf_counter()

        try:
            # Empty slot release is acknowledged only after the D3D device exists.
            ready = request(b"")
            first = request(frame)
            reuse = request(frame, first_picture=False)
            released = request(b"")
            reopened = request(frame)
            worker.stdin.close()
            if worker.wait(timeout=10):
                raise RuntimeError("Worker failed")
        finally:
            watchdog.cancel()
            if worker.poll() is None:
                worker.kill()
    return [(b-a)*1000 for a, b in [(start, spawned), (spawned, ready), (ready, first),
            (first, reuse), (released, reopened), (start, first)]]


@contextmanager
def hold_device(exe):
    with subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as holder:
        deadline = threading.Timer(20, holder.kill)
        deadline.start()
        try:
            holder.stdin.write(struct.pack("<III", 0, 720, 0))
            holder.stdin.flush()
            if holder.stdout.read(4) != bytes(4):
                raise RuntimeError("Device holder failed")
            deadline.cancel()
            yield holder.pid
        finally:
            deadline.cancel()
            holder.kill()


def sample_gpu(label):
    # Device-wide readings include other applications and monitoring overhead.
    samples = []
    for _ in range(7):
        row = subprocess.check_output(["nvidia-smi", "--id=0", "--query-gpu=power.draw,memory.used,utilization.gpu",
                                       "--format=csv,noheader,nounits"], text=True, timeout=10)
        samples.append(list(map(float, row.split(","))))
        time.sleep(0.8)
    print(label, "median W, MiB, GPU %", list(map(statistics.median, zip(*samples))), flush=True)


def idle_cost(exe):
    for _ in range(2):
        sample_gpu("stopped")
        with hold_device(exe) as pid:
            sample_gpu("ready")
            subprocess.run(["powershell", "-NoProfile", "-Command",
                            f"Get-Process -Id {pid} | Format-List WorkingSet64,PrivateMemorySize64,CPU"],
                           check=True, timeout=10)
    sample_gpu("stopped")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", nargs="?", type=Path, help="Original 1600x900 Annex B stream from VIDEO_BENCH")
    parser.add_argument("--runs", type=int, default=10)
    parser.add_argument("--pause", type=float, default=0)
    parser.add_argument("--worker", type=Path, default=Path("artifacts/video-worker/UnisonTranscoder.exe"))
    parser.add_argument("--hold-device", action="store_true", help="Keep a separate D3D device open during fresh launches")
    parser.add_argument("--idle-cost", action="store_true", help="Sample idle memory and power on NVIDIA GPU 0")
    args = parser.parse_args()
    exe = args.worker.resolve(strict=True)
    if args.idle_cost:
        idle_cost(exe)
        raise SystemExit
    if not args.source:
        parser.error("Provide the original stream or --idle-cost")
    frame = subprocess.check_output(["ffmpeg", "-v", "error", "-f", "h264", "-i", str(args.source),
                                     "-frames:v", "1", "-c", "copy", "-f", "h264", "-"])
    print("ms: spawn ready_after_spawn first_encode next_encode reopen total", flush=True)
    with hold_device(exe) if args.hold_device else nullcontext():
        rows = []
        for i in range(args.runs):
            if i:
                time.sleep(args.pause)
            rows.append(trial(exe, frame))
            print(i+1, *(round(x, 2) for x in rows[-1]), flush=True)
        print("median", *(round(statistics.median(col), 2) for col in zip(*rows)))
