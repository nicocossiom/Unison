using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

internal interface IDesktop
{
    IReadOnlyList<string> Screens { get; }
    bool Controlled { get; }
    Task WatchAsync(Stream stream, CancellationToken cancellation);
    Task ControlAsync(Stream stream, CancellationToken cancellation);
    Task<byte[]> ScreenshotAsync();
    DebuggerInfo StartDebugger();
}
