using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using StreamJsonRpc;
using Xunit;

namespace Unison.Tests;

public sealed class ComputerFileTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Whole_files_and_copies_use_the_addressed_computer(bool remote)
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using TestHost? host = remote ? await TestHost.StartAsync(HostFixture.Key, "--files", folder) : null;
            await using AutomationSession session = new();
            Computer computer = host is null
                ? session.ThisComputer
                : await session.ConnectAsync($"127.0.0.1:{host.Port}", HostFixture.Key);
            string source = remote ? "inputs/source" : Path.Combine(folder, "inputs", "source");
            string copy = remote ? "inputs/copy" : Path.Combine(folder, "inputs", "copy");
            const string text = "Grüße 世界";
            await computer.WriteAllTextAsync(source, text);
            Assert.Equal(Encoding.UTF8.GetBytes(text), File.ReadAllBytes(Path.Combine(folder, "inputs", "source")));
            Assert.Equal(text, await computer.ReadAllTextAsync(source));
            await computer.CopyFileAsync(source, copy);
            byte[] unicode = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("å")];
            await computer.WriteAllBytesAsync(source, unicode);
            Assert.Equal("å", await computer.ReadAllTextAsync(source));
            if (remote)
            {
                await Assert.ThrowsAsync<RemoteInvocationException>(() => computer.CopyFileAsync(source, copy));
                foreach (Task attempt in new[] { computer.CopyFileAsync("../outside", copy), computer.CopyFileAsync(source, "../outside") })
                    Assert.Contains("escapes", (await Assert.ThrowsAsync<RemoteInvocationException>(() => attempt)).Message);
            }
            else
                await Assert.ThrowsAsync<IOException>(() => computer.CopyFileAsync(source, copy));
            Assert.Equal(text, await computer.ReadAllTextAsync(copy));
            await computer.CopyFileAsync(source, copy, overwrite: true);
            Assert.Equal(unicode, await computer.ReadAllBytesAsync(copy));
            CancellationToken canceled = new(true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => computer.WriteAllTextAsync(copy, "lost", canceled));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => computer.CopyFileAsync(source, copy, true, canceled));
            Assert.Equal(unicode, await computer.ReadAllBytesAsync(copy));
            await computer.WriteAllTextAsync(copy, null);
            Assert.Empty(await computer.ReadAllBytesAsync(copy));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
