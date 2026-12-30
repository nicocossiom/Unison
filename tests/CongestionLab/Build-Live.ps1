# Instrument copies only. Never change the deployed viewer or the production dependencies.
$ErrorActionPreference='Stop'
Push-Location
try {
$root=(Resolve-Path "$PSScriptRoot/../..").Path
Set-Location $root
$dir="artifacts/cc-relay-net10"
New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item src/apps/Studio/Desktop/Congestion/Agash/*.cs,tests/CongestionLab/VideoFeedback.cs,tests/CongestionLab/DesktopRate.cs $dir
Copy-Item tests/VideoLab/*.cs $dir
Copy-Item src/apps/Studio/Desktop/WindowsVideoPlayer.cs $dir
$project=(Get-Content tests/VideoLab/VideoLab.csproj -Raw).Replace('<Compile Include="../../src/apps/Studio/Desktop/WindowsVideoPlayer.cs" Link="WindowsVideoPlayer.cs" />','')
$project | ForEach-Object { $_.Replace("Congestion/**/*.cs","Congestion/Desktop*.cs") } | Set-Content "$dir/VideoLab.csproj"
Set-Location $dir
$relay=Get-Content MediaLink.cs -Raw
$relay=$relay.Replace('private int packets;',@"
internal static readonly bool TestScream = Environment.GetEnvironmentVariable("CC_TEST") is "SCReAM" or "Guarded";
internal static int Rate = 1500000;
private int packets;
"@).Replace('var random = new Random(87);',@"
var cc = new Agash.StreamTransport.WebRtc.CongestionControl.ScreamCongestionController(
    new Agash.StreamTransport.WebRtc.CongestionControl.ScreamOptions {MinBitrateBps=250000,MaxBitrateBps=4000000,StartBitrateBps=1500000});
var sent = new Queue<Agash.StreamTransport.WebRtc.SentPacketInfo>();
var batch = new List<Agash.StreamTransport.WebRtc.PacketResult>();
var random = new Random(87);
var guard = Environment.GetEnvironmentVariable("CC_TEST") == "Guarded" ? new DesktopRate() : null;
double nextFeedback=0;
"@).Replace('socket.Send(data, data.Length, receiver);',@"
socket.Send(data, data.Length, receiver);
if(TestScream){
    var p=sent.Dequeue();
    batch.Add(new(p.SequenceNumber,p.SizeBytes,p.SendTimeMicros,(long)(now*1000),0));
}
"@).Replace('int wait = queue.TryPeek',@"
if(TestScream && now>=nextFeedback){
    long us=(long)(now*1000);
    var feedback = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(batch);
    if(batch.Count>0) cc.OnFeedback(feedback,us);
    cc.OnProcessInterval(us);
    int estimate = (int)Math.Clamp(cc.CurrentEstimate.TargetBitrateBps,250000,4000000);
    Volatile.Write(ref Rate,guard?.Update(us,feedback,estimate) ?? estimate);
    batch.Clear();
    nextFeedback=now+25;
}
int wait = queue.TryPeek
"@).Replace('queue.Enqueue((packet, last));',@"
if(TestScream){
    var info=new Agash.StreamTransport.WebRtc.SentPacketInfo((ushort)packets,packet.Length+28,(long)(now*1000));
    sent.Enqueue(info);
    cc.OnPacketSent(info);
}
queue.Enqueue((packet, last));
"@).Replace('if (restored && !keepDelay) burst = 0;', '')
$relay | Set-Content MediaLink.cs
$player = Get-Content WindowsVideoPlayer.cs -Raw
$player = $player.Replace('peer.ObservePackets(feedback.Receive);','').Replace('int rate = feedback.ReadRate(out long packets);','long packets = priorPackets + 1; int rate = Volatile.Read(ref MediaLink.Rate);')
$player = $player.Replace('peer.Received = (data, _) =>', @"
var baseline = new Unison.Machine.VideoFeedback();
var arrival = Stopwatch.StartNew();
peer.Received = (data, stamp) =>
"@).Replace('if (!frames.Writer.TryWrite', @"
if (!MediaLink.TestScream && baseline.ObserveDesktop(stamp, arrival.Elapsed, data.Length) is int target)
                Volatile.Write(ref MediaLink.Rate, target);
            if (!frames.Writer.TryWrite
"@)
$player | Set-Content WindowsVideoPlayer.cs
foreach ($marker in 'cc.OnFeedback','cc.OnPacketSent','sent.Dequeue','Volatile.Write(ref Rate','guard?.Update','CollectionsMarshal.AsSpan') {
    if (!$relay.Contains($marker)) { throw "Missing relay hook $marker" }
}
if ($relay.Contains('if (restored && !keepDelay) burst = 0;') -or
    !(Select-String -Quiet -SimpleMatch 'MediaLink.TestScream' WindowsVideoPlayer.cs) -or
    !(Select-String -Quiet -SimpleMatch 'Viewer {frame.PixelSize}' DesktopLatency.cs)) {
    throw 'VideoLab source changed. Check the experiment hooks before measuring.'
}
dotnet build -c Release
if ($LASTEXITCODE) { throw 'Live viewer build failed' }
}
finally { Pop-Location }
