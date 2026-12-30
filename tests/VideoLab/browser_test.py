"""Run after building Studio Browser Release with -p:VideoLab=true and capturing bench-before."""
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import base64
import json
import shutil
import subprocess

project = Path("src/apps/Studio/Browser")
root = Path("artifacts/browser-probe")
shutil.copytree(project / "bin/Release/net10.0-browser/wwwroot/_framework", root / "_framework", dirs_exist_ok=True)
groups = []
for index in (0, 1, 2, 0):
    path = Path(f"artifacts/bench-before-{index}.h264")
    packets = json.loads(subprocess.check_output(["ffprobe", "-v", "error", "-f", "h264", "-show_packets",
        "-show_entries", "packet=pos,size", "-of", "json", path]))["packets"]
    data = path.read_bytes()
    chunks = [base64.b64encode(data[int(p["pos"]):int(p["pos"])+int(p["size"])]).decode() for p in packets[:8]]
    groups.extend([chunks[0], ",".join(chunks[1:])])
(root / "frames.txt").write_text(";".join(groups))
avalonia = Path.home() / ".nuget/packages/avalonia.browser/12.1.6/staticwebassets"
shutil.copytree(avalonia, root / "_framework", dirs_exist_ok=True)
shutil.copytree(project / "wwwroot", root, dirs_exist_ok=True)
with (root / "main.js").open("a") as out:
    out.write("""
try {
  const asm = await runtime.getAssemblyExports(config.mainAssemblyName);
  const bytes = await (await fetch('frames.txt')).text();
  const result = await asm.Unison.Studio.Browser.BrowserProbe.Check(bytes);
  document.title = 'Decoded ' + result;
  const q = new URLSearchParams(location.search);
  if (q.has('port')) {
    const live = await asm.Unison.Studio.Browser.BrowserProbe.Live(+q.get('port'), +q.get('pid'), +q.get('endpoint'));
    document.title = 'Live ' + live + ' | ' + document.title;
  }
} catch (error) { document.title = 'Failed ' + error; console.error(error); }
""")
class Handler(SimpleHTTPRequestHandler):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=str(root), **kwargs)
with ThreadingHTTPServer(("127.0.0.1", 51487), Handler) as server:
    print("Open http://localhost:51487/ and check the tab title for the result.", flush=True)
    server.serve_forever()
