"""Loopback transport lab. Run from artifacts/distribution. No production dependencies."""
import asyncio as a
import ctypes
import json
import math
import os
import ssl
import subprocess
import sys
import time
from fractions import Fraction
from pathlib import Path

import psutil
import websockets

clock = time.perf_counter
ctypes.windll.winmm.timeBeginPeriod(1)


def certificate():
    from datetime import datetime, timezone, timedelta
    from ipaddress import ip_address
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import ec

    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME, "localhost")])
    now = datetime.now(timezone.utc)
    cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name)
            .public_key(key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - timedelta(minutes=1)).not_valid_after(now + timedelta(days=1))
            .add_extension(x509.SubjectAlternativeName([x509.IPAddress(ip_address("127.0.0.1"))]), False)
            .sign(key, hashes.SHA256()))
    Path("loop.key").write_bytes(key.private_bytes(serialization.Encoding.PEM,
                                 serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    Path("loop.crt").write_bytes(cert.public_bytes(serialization.Encoding.PEM))


def tls(server):
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER if server else ssl.PROTOCOL_TLS_CLIENT)
    if server:
        ctx.load_cert_chain("loop.crt", "loop.key")
    else:
        ctx.load_verify_locations("loop.crt")
    return ctx


async def relay():
    clients = set()

    async def serve(ws):
        if ws.request.path == "/publish":
            async for data in ws:
                for q in clients:
                    if not q.full():
                        q.put_nowait(data)
            return
        q = a.Queue(30)
        clients.add(q)
        try:
            while True:
                await ws.send(await q.get())
        finally:
            clients.remove(q)

    async with websockets.serve(serve, "127.0.0.1", 18891, ssl=tls(True), compression=None):
        print(os.getpid(), flush=True)
        await a.Future()


if __name__ == "__main__" and sys.argv[1:] == ["relay"]:
    a.run(relay())
    sys.exit()

import aiohttp
import aioice.ice
import av
from aiortc import MediaStreamTrack, RTCConfiguration, RTCPeerConnection, RTCSessionDescription, RTCRtpSender
from aiortc.codecs.h264 import h264_depayload

aioice.ice.get_host_addresses = lambda **kwargs: ["127.0.0.1"]
with av.open("source.h264") as source:
    frames = [bytes(p) for p in source.demux(video=0) if p.size]
assert len(frames) == 120
fps = 15


class Source(MediaStreamTrack):
    kind = "video"

    def __init__(self):
        super().__init__()
        self.q = a.Queue()
        self.tick = 0

    async def recv(self):
        data = await self.q.get()
        packet = av.Packet(data)
        packet.pts = self.tick
        packet.time_base = Fraction(1, 90000)
        self.tick += 90000 // fps
        return packet


def nals(data):
    return [x for x in data.replace(b"\0\0\0\1", b"\0\0\1").split(b"\0\0\1") if x and x[0] & 31 in (1, 5)]


def percentile(values, p):
    return round(sorted(values)[math.ceil(len(values) * p) - 1], 2)


async def bench(mode, viewers, run, mbps=0):
    print(f"Starting {mode} x{viewers} pass {run+1}", file=sys.stderr, flush=True)
    direct = mode == "direct"
    rtc = mode != "wss"
    peers, sources, sockets, tasks = [], [], [], []
    sent, received = {}, [{} for _ in range(viewers)]
    index = {tuple(nals(frame)): i for i, frame in enumerate(frames)}
    assert len(index) == len(frames)
    process = None
    relay_proc = None
    local = psutil.Process()
    url = "http://127.0.0.1:18889/bench/"
    session = aiohttp.ClientSession()

    def record(who, data):
        now = clock()
        i = index.get(tuple(nals(data)))
        if i in sent:
            received[who].setdefault(i, 1000 * (now - sent[i]))

    def peer(who=None):
        pc = RTCPeerConnection(RTCConfiguration(iceServers=[]))
        peers.append(pc)
        if who is None:
            track = Source()
            sources.append(track)
            t = pc.addTransceiver(track, direction="sendonly")
        else:
            t = pc.addTransceiver("video", direction="recvonly")
            parts = {}
            async def accept(packet, arrival_time_ms):
                data = parts.setdefault(packet.timestamp, bytearray())
                data.extend(h264_depayload(packet.payload))
                if packet.marker:
                    record(who, bytes(parts.pop(packet.timestamp)))
            # Stop before jitter buffering and decoding. Compare complete VCL payloads.
            t.receiver._handle_rtp_packet = accept
        t.setCodecPreferences([c for c in RTCRtpSender.getCapabilities("video").codecs if c.mimeType == "video/H264"])
        return pc

    async def negotiate(pc, role):
        await pc.setLocalDescription(await pc.createOffer())
        async with session.post(url + role, data=pc.localDescription.sdp,
                                headers={"Content-Type": "application/sdp"}) as r:
            answer = await r.text()
            if r.status != 201:
                raise RuntimeError(answer)
        await pc.setRemoteDescription(RTCSessionDescription(answer, "answer"))

    async def receive(ws, who):
        async for data in ws:
            record(who, data)

    async def send(frame):
        if rtc:
            for src in sources:
                src.q.put_nowait(frame)
        else:
            await sockets[0].send(frame)

    try:
        if not direct:
            cmd = ["./mediamtx.exe", "bench.yml"] if rtc else [sys.executable, __file__, "relay"]
            process = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                       creationflags=subprocess.CREATE_NO_WINDOW)
            relay_proc = psutil.Process(process.pid)
            if rtc:
                async with a.timeout(30):
                    while process.poll() is None:
                        try:
                            _, writer = await a.open_connection("127.0.0.1", 18889)
                            writer.close()
                            await writer.wait_closed()
                            break
                        except OSError:
                            await a.sleep(.1)
                    else:
                        raise RuntimeError("MediaMTX failed to start")
            else:
                relay_proc = psutil.Process(int(await a.to_thread(process.stdout.readline)))
        if direct:
            for i in range(viewers):
                pub, sub = peer(), peer(i)
                await pub.setLocalDescription(await pub.createOffer())
                await sub.setRemoteDescription(pub.localDescription)
                await sub.setLocalDescription(await sub.createAnswer())
                await pub.setRemoteDescription(sub.localDescription)
        elif rtc:
            await negotiate(peer(), "whip")
            for _ in range(10):
                await send(frames[0])
                await a.sleep(.08)
            for i in range(viewers):
                await negotiate(peer(i), "whep")
        else:
            for i in range(-1, viewers):
                ws = await websockets.connect("wss://127.0.0.1:18891/" + ("publish" if i < 0 else str(i)),
                                              ssl=tls(False), compression=None, proxy=None)
                sockets.append(ws)
                if i >= 0:
                    tasks.append(a.create_task(receive(ws, i)))
        async with a.timeout(8):
            while any(p.connectionState != "connected" for p in peers):
                await a.sleep(.05)
        for frame in frames[:15]:
            await send(frame)
            await a.sleep(1 / fps)
        await a.sleep(.2)
        def cpu(proc):
            t = proc.cpu_times()
            return t.system + t.user
        base = cpu(local)
        server = cpu(relay_proc) if relay_proc else 0
        start = clock()
        free = start
        for i, frame in enumerate(frames):
            ready = start + i / fps
            await a.sleep(max(0, ready - clock()))
            if not mbps:
                sent[i] = clock()
                await send(frame)
                continue
            # Fixed-quality FIFO model. Serialize each Host copy on one virtual
            # link, preserving original capture times even when backlogged.
            sent[i] = ready
            for source in sources if direct else [None]:
                free = max(free, ready) + len(frame) * 8 / (mbps * 1e6)
                await a.sleep(max(0, free - clock()))
                if direct:
                    source.q.put_nowait(frame)
                else:
                    await send(frame)
        await a.sleep(.25)
        elapsed = clock() - start
        times = [ms for v in received for ms in v.values()]
        print(json.dumps(dict(mode=mode, mbps=mbps, viewers=viewers, run=run, counts=list(map(len, received)),
              p50=percentile(times, .5) if times else None, p95=percentile(times, .95) if times else None,
              clients_cpu=round(100*(cpu(local)-base)/elapsed, 1),
              server_cpu=round(100*(cpu(relay_proc)-server)/elapsed, 1) if relay_proc else 0,
              server_mib=round(relay_proc.memory_info().rss/2**20, 1) if relay_proc else 0,
              host_payload=sum(map(len, frames))*(viewers if direct else 1))), flush=True)
        if not times:
            raise RuntimeError("No matching video frames")
    finally:
        await session.close()
        for t in tasks:
            t.cancel()
        await a.gather(*(s.close() for s in sockets), *(p.close() for p in peers))
        if process:
            if relay_proc and relay_proc.pid != process.pid and relay_proc.is_running():
                relay_proc.terminate()
            if process.poll() is None:
                process.terminate()
            process.wait()
            if not sent or not any(received):
                print(process.stdout.read().decode(errors="replace")[-1400:], file=sys.stderr)


async def main():
    if sys.argv[1:] == ["limited"]:
        for mode in ["direct", "wss", "router"]:
            await bench(mode, 4, 0, 3)
        return
    for run in range(int(sys.argv[1])):
        modes = sys.argv[2:] or ["direct", "wss", "router"]
        for count in (1, 4):
            for mode in modes[::1 if run % 2 == 0 else -1]:
                await bench(mode, count, run)


if __name__ == "__main__":
    certificate()
    a.run(main())
