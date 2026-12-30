using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LiveFeedCollection
{
    public const string Name = "LiveFeed";
}

/// <summary>
/// A session with a live watcher. It reads the pipe's name from an environment variable of the whole process while it is
/// built, so this collection runs alone: no other session may be built in that moment.
/// </summary>
[Collection(LiveFeedCollection.Name)]
public sealed class LiveFeedTests
{
    [Fact]
    public async Task Sends_what_a_session_does_to_the_watcher_and_leaves_step_trees_out_when_asked()
    {
        string noTreeFolder = Path.Combine(Path.GetTempPath(), "unison-live-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using AutomationSession launcher = new();
            AutomatedApp sample = await launcher.ThisComputer.LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));

            string pipe = "unison-live-" + Guid.NewGuid().ToString("N");
            string title = "Watched " + pipe;
            using CancellationTokenSource watchCancel = new(TimeSpan.FromSeconds(15));
            Task<List<LiveMessage>> watched = ReadPipeForTitleAsync(pipe, title, watchCancel.Token);
            AutomationSession liveSession;
            Environment.SetEnvironmentVariable("UNISON_LIVE", pipe);
            try
            {
                liveSession = new AutomationSession(
                    new SessionOptions
                    {
                        ResultsFolder = noTreeFolder,
                        Title = title,
                        Speed = RunSpeed.Full,
                        TreeSteps = false,
                    }
                );
            }
            finally
            {
                Environment.SetEnvironmentVariable("UNISON_LIVE", null);
            }
            await using (liveSession)
            {
                AutomatedApp app = await liveSession.ThisComputer.AttachAsync(sample.Port, "Watched");
                await liveSession.TestAsync(
                    "Greets",
                    async () =>
                    {
                        await liveSession.StepAsync("Read the name");
                        await app.Ui.TextAsync("nameBox");
                    }
                );
            }

            List<LiveMessage> messages = await watched;
            Assert.Equal(title, messages[0].Title);
            Assert.Contains(messages, message => message.Kind == "app" && message.App!.Name == "Watched");
            Assert.Contains(messages, message => message.Kind == "test" && message.Test!.Name == "Greets");
            Assert.Contains(messages, message => message.Kind == "entry" && message.Entry!.Kind == TimelineKind.Step);
            Assert.Contains(messages, message => message.Kind == "tested" && message.Test!.Outcome == "Passed");
            Assert.Equal("ended", messages[^1].Kind);
            Assert.Empty(Directory.GetFiles(noTreeFolder, "*" + StepTrees.Suffix, SearchOption.AllDirectories));
            Assert.NotEmpty(Directory.GetFiles(noTreeFolder, "step-01-*.png", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(noTreeFolder))
                Directory.Delete(noTreeFolder, true);
        }
    }

    private static async Task<List<LiveMessage>> ReadPipeForTitleAsync(string pipe, string title, CancellationToken cancellation)
    {
        while (true)
        {
            using NamedPipeServerStream server = new(
                pipe,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous
            );
            await server.WaitForConnectionAsync(cancellation);
            using StreamReader reader = new(server);
            List<LiveMessage> messages = [];
            while (await reader.ReadLineAsync(cancellation) is { } line)
                messages.Add(JsonSerializer.Deserialize<LiveMessage>(line, Rpc.JsonOptions())!);
            if (messages.Count > 0 && messages[0].Title == title)
                return messages;
        }
    }
}
