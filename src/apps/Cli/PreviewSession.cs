using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Cli;

internal static partial class RenderForm
{
    internal static void ClearSession()
    {
        PreviewSession.Clear();
        ProjectBuildCache.Clear();
    }

    // One idle slot per CLI host. A busy session is exclusively owned by its
    // request. Concurrent requests still use the normal worker semaphore.
    private sealed class PreviewSession : IDisposable
    {
        private const byte PipeError = 0;
        private const byte PipeReport = 1;
        private const byte PipeStage = 2;

        private static readonly object Gate = new();
        private static PreviewSession? idle;
        private readonly string key;
        private readonly string watchDirectory;
        private readonly Process process;
        private readonly IDisposable job;
        private readonly NamedPipeServerStream pipe;
        private readonly FileSystemWatcher changes;
        private readonly Timer timer;
        private volatile bool stale;
        private int frames;

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCountersEx
        {
            internal uint Cb;
            internal uint PageFaultCount;
            internal nuint PeakWorkingSetSize;
            internal nuint WorkingSetSize;
            internal nuint QuotaPeakPagedPoolUsage;
            internal nuint QuotaPagedPoolUsage;
            internal nuint QuotaPeakNonPagedPoolUsage;
            internal nuint QuotaNonPagedPoolUsage;
            internal nuint PagefileUsage;
            internal nuint PeakPagefileUsage;
            internal nuint PrivateUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCountersEx counters, uint cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        private static bool IsProcessAlive(Process process)
        {
            try
            {
                return GetExitCodeProcess(process.Handle, out uint code) && code == 259u; // STILL_ACTIVE
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static long GetPrivateBytes(Process process)
        {
            try
            {
                var counters = new ProcessMemoryCountersEx { Cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>() };
                return K32GetProcessMemoryInfo(process.Handle, out counters, counters.Cb)
                    ? (long)counters.PrivateUsage
                    : long.MaxValue;
            }
            catch (InvalidOperationException)
            {
                return long.MaxValue;
            }
        }

        private PreviewSession(string key, ProcessStartInfo start)
        {
            this.key = key;
            this.watchDirectory = start.WorkingDirectory;
            var name = "unison-preview-" + Guid.NewGuid().ToString("N");
            pipe = new NamedPipeServerStream(
                name,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
            changes = new FileSystemWatcher(start.WorkingDirectory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            timer = new Timer(Expire);
            try
            {
                changes.Filters.Add("*.dll");
                changes.Filters.Add("*.exe");
                changes.Filters.Add("*.config");
                changes.Filters.Add("*.deps.json");
                changes.Filters.Add("*.runtimeconfig.json");
                changes.Changed += Changed;
                changes.Created += Changed;
                changes.Renamed += Changed;
                changes.Deleted += Changed;
                changes.Error += (_, _) => Invalidate();
                changes.EnableRaisingEvents = true;
                start.Environment["UNISON_PREVIEW_PIPE"] = name;
                process = Start(start);
                job = RendererJob.Attach(process);
                _ = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Changed(object sender, FileSystemEventArgs e) => Invalidate();

        private void Invalidate()
        {
            stale = true;
            Expire(null);
        }

        private void Expire(object? state)
        {
            lock (Gate)
            {
                if (idle != this)
                    return;
                idle = null;
            }
            Dispose();
        }

        internal static bool HasCleanWatcherForDirectory(string directory)
        {
            lock (Gate)
            {
                return idle != null
                    && !idle.stale
                    && string.Equals(idle.watchDirectory, directory, StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static void Clear()
        {
            PreviewSession? previous;
            lock (Gate)
            {
                previous = idle;
                idle = null;
            }
            previous?.Dispose();
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken token)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), token);
                if (n == 0)
                    throw new EndOfStreamException("Preview worker exited without completing the render.");
                offset += n;
            }
        }

        internal static async Task<JsonObject> CaptureAsync(string key, ProcessStartInfo start, string report, int count)
        {
            PreviewSession? session;
            lock (Gate)
            {
                session = idle;
                idle = null;
                session?.timer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Value);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            string? lastStage = null;
            try
            {
                if (session != null && (session.key != key || session.stale || session.frames + count > 8 || !IsProcessAlive(session.process)))
                {
                    session.Dispose();
                    session = null;
                }
                bool reused = session != null;
                if (session == null)
                {
                    session = new PreviewSession(key, start);
                    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var connected = session.pipe.WaitForConnectionAsync(startupCts.Token);
                    var exited = session.process.WaitForExitAsync(startupCts.Token);
                    var winner = await Task.WhenAny(connected, exited);
                    startupCts.Cancel();
                    if (winner == exited && !connected.IsCompletedSuccessfully)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new IOException("Preview worker exited during startup.");
                    }
                    await connected;
                }
                else
                {
                    var args = new JsonArray();
                    foreach (var value in start.ArgumentList)
                        args.Add((JsonNode)JsonValue.Create(value)!);
                    await session.pipe.WriteAsync(Encoding.UTF8.GetBytes(args.ToJsonString() + "\n"), token);
                }

                // Read framed messages directly from the pipe (zero .json file disk I/O).
                byte[] header = new byte[5];
                JsonObject details;
                while (true)
                {
                    await ReadExactAsync(session.pipe, header, 1, token);
                    byte tag = header[0];
                    if (tag == PipeStage)
                    {
                        await ReadExactAsync(session.pipe, header, 2, token);
                        int stageLen = BinaryPrimitives.ReadUInt16LittleEndian(header);
                        byte[] stageBytes = new byte[stageLen];
                        await ReadExactAsync(session.pipe, stageBytes, stageLen, token);
                        lastStage = Encoding.UTF8.GetString(stageBytes);
                        continue;
                    }
                    if (tag is PipeReport or PipeError)
                    {
                        await ReadExactAsync(session.pipe, header, 4, token);
                        int len = BinaryPrimitives.ReadInt32LittleEndian(header);
                        if (len < 0 || len > 32 * 1024 * 1024)
                            throw new IOException($"Invalid preview frame length {len}.");
                        byte[] payload = new byte[len];
                        await ReadExactAsync(session.pipe, payload, len, token);
                        if (tag == PipeError)
                            throw new InvalidOperationException(Encoding.UTF8.GetString(payload));
                        details = JsonNode.Parse(payload)!.AsObject();
                        break;
                    }
                    throw new IOException($"Unexpected preview worker frame tag {tag}.");
                }

                if (details["error"] != null)
                    throw new InvalidOperationException(details["error"]!.ToString());
                session.frames += count;
                details["workerReused"] = reused;
                if (
                    session.frames < 8
                    && !session.stale
                    && IsProcessAlive(session.process)
                    && GetPrivateBytes(session.process) < 96L * 1024 * 1024
                )
                {
                    lock (Gate)
                    {
                        if (idle == null)
                        {
                            session.timer.Change(10000, Timeout.Infinite);
                            idle = session;
                            session = null;
                        }
                    }
                }
                return details;
            }
            catch (OperationCanceledException) when (!Cancellation.Value.IsCancellationRequested)
            {
                string detail = lastStage != null ? $" Stopped during {lastStage}." : "";
                throw new TimeoutException($"Preview worker timed out after 30 seconds.{detail}");
            }
            catch (IOException) when (File.Exists(report))
            {
                throw new InvalidOperationException(
                    JsonNode.Parse(File.ReadAllText(report))?["error"]?.ToString() ?? "Preview worker failed."
                );
            }
            catch (IOException) when (lastStage != null)
            {
                throw new InvalidOperationException($"Stopped during {lastStage}");
            }
            finally
            {
                session?.Dispose();
            }
        }

        public void Dispose()
        {
            timer.Dispose();
            changes.Dispose();
            pipe.Dispose();
            job?.Dispose();
            process?.Dispose();
        }
    }
}
