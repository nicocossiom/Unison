"""Interleave three worker slots using a completed 800x608 Unison recording."""
import struct
import subprocess
import sys
from pathlib import Path

from compare_workers import packets, fragments


def verify(sample):
    raw = list(packets(fragments(sample.read_bytes())))
    exe = Path("artifacts/video-worker/UnisonTranscoder.exe").resolve(strict=True)
    inputs = bytearray()
    for frame in raw:
        for slot, cap in enumerate([480, 720, 480]):
            inputs += struct.pack("<II", slot, cap) + frame
    # Repeatedly reopen one slot while two other streams remain allocated.
    for _ in range(32):
        inputs += struct.pack("<III", 0, 480, 0)
        inputs += struct.pack("<II", 0, 480) + raw[0]
    data = subprocess.check_output([str(exe), *sys.argv[2:]], input=inputs, timeout=40)
    outputs = [bytearray() for _ in range(3)]
    pos = 0
    for _ in raw:
        for stream in outputs:
            size, = struct.unpack_from("<i", data, pos)
            assert size and (stream or size < 0)
            pos += 4
            stream += data[pos:pos + abs(size)]
            pos += abs(size)
    for _ in range(32):
        released, first = struct.unpack_from("<ii", data, pos)
        assert released == 0 and first < 0
        pos += 8 + abs(first)
    assert pos == len(data)
    assert outputs[0] == outputs[2]
    assert outputs[1] == b"".join(frame[4:] for frame in raw)
    for stream, height in zip(outputs, [480, 608, 480]):
        info = subprocess.check_output(["ffprobe", "-v", "error", "-f", "h264", "-count_frames",
            "-show_entries", "stream=width,height,nb_read_frames", "-of", "csv=p=0", "pipe:0"], input=stream)
        print(len(stream), info.decode().strip())
        assert info.decode().strip().endswith(f",{height},{len(raw)}")


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
