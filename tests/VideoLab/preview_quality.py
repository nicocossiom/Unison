"""Compare matching decoded frames against the original scaled to each preview."""
import re
import subprocess
import sys
from pathlib import Path


def compare(label, index):
    root = Path("artifacts")
    files = [root / f"bench-{label}-{n}.h264" for n in (0, index)]
    ticks = [p.with_suffix(".ticks").read_text().splitlines() for p in files]
    shared = set(ticks[0]).intersection(ticks[1])
    if not shared or any(len(set(t)) != len(t) for t in ticks):
        raise ValueError("Missing or repeated frame timestamps")
    width, height = (1280, 720) if index == 1 else (852, 480)
    args = ["ffmpeg", "-hide_banner", "-nostats", "-xerror"]
    graph = []
    for i, (path, times) in enumerate(zip(files, ticks)):
        args += ["-threads", "2", "-f", "h264", "-i", str(path)]
        missing = [n for n, tick in enumerate(times) if tick not in shared]
        expr = "*".join(f"not(eq(n,{n}))" for n in missing) or "1"
        graph.append(f"[{i}:v]select='{expr}',settb=1/12,setpts=N,scale={width}:{height}:flags=bicubic,setsar=1[v{i}]")
    graph.append("[v0][v1]ssim")
    args += ["-filter_complex", ";".join(graph), "-fps_mode", "passthrough", "-f", "null", "-"]
    result = subprocess.run(args, stderr=subprocess.PIPE, text=True)
    if result.returncode or int(re.findall(r"frame=\s*(\d+)", result.stderr)[-1]) != len(shared):
        raise RuntimeError(result.stderr[-1200:])
    print(label, index, "matched", len(shared), "of", list(map(len, ticks)),
          result.stderr.split("SSIM ")[-1].splitlines()[0])


for name in sys.argv[1:]:
    for stream in (1, 2, 3):
        compare(name, stream)
