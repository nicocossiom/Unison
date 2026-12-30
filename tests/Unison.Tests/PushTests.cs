using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Protocol;
using Unison.Server;
using Xunit;

namespace Unison.Tests;

/// <summary>Push notification encryption and finished-run notice formatting.</summary>
[Trait("Speed", "Fast")]
public sealed class PushCryptoTests
{
    [Fact]
    public void Push_notices_encrypt_decrypt_and_describe_finished_runs()
    {
        // RFC 8291, appendix A.
        byte[] vector = PushCrypto.FromBase64Url(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN"
        );
        byte[] read = PushCrypto.Decrypt(
            vector,
            PushCrypto.FromBase64Url("q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94"),
            PushCrypto.FromBase64Url("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            PushCrypto.FromBase64Url("BTBZMqHH6r4Tts7J_aSIgg")
        );
        Assert.Equal("When I grow up, I want to be a watermelon", Encoding.UTF8.GetString(read));

        // Round-trip, constant padded size, and rejection of wrong keys.
        (string privateKey, string publicKey, string secret) = PushCrypto.NewKeys();
        PushNotice notice = new("Samples passed", "4 tests on pair", "run/1", "run-1", "success");
        byte[] message = PushCrypto.Encrypt(notice, publicKey, secret);
        Assert.Equal(notice, PushCrypto.Decrypt(message, privateKey, publicKey, secret));
        Assert.Equal(message.Length, PushCrypto.Encrypt(notice with { Body = "" }, publicKey, secret).Length);

        (string otherPrivate, string otherPublic, _) = PushCrypto.NewKeys();
        Assert.ThrowsAny<CryptographicException>(() => PushCrypto.Decrypt(message, otherPrivate, otherPublic, secret));

        // Finished run notice formatting.
        ServerRun run = new("20261127-1", "Samples", "pair", "tom", "Failed", DateTimeOffset.Now, Message: "2 of 4 tests failed", Tests: 4);
        PushNotice ended = PushNotice.Ended(run);
        Assert.Equal("Samples failed", ended.Title);
        Assert.Equal("2 of 4 tests failed", ended.Body);
        Assert.Equal("run/20261127-1", ended.Open);
        Assert.Equal("failure", ended.Kind);
        Assert.Equal("4 tests on pair", PushNotice.Ended(run with { State = "Passed" }).Body);
    }
}

/// <summary>Server push registrations and run change notifications.</summary>
[Collection(HostCollection.Name)]
public sealed class PushTests
{
    [Fact]
    public async Task Clients_are_told_of_runs_and_devices_registered_of_their_end()
    {
        string folder = Directory.CreateTempSubdirectory("unison-push-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "server.json"),
                JsonSerializer.Serialize(
                    new ServerConfig(0, null, Local: true, Computers: [new LabComputer("lab-1", "127.0.0.1", Port: 1)]),
                    Rpc.JsonOptions()
                )
            );
            using AutomationServer server = new(folder);
            using ServerClient client = await ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", null, null, server.Fingerprint);
            ConcurrentQueue<ServerRun> told = new();
            client.RunChanged += told.Enqueue;

            PushSetup setup = await client.Server.PushSetupAsync();
            Assert.Equal(65, PushCrypto.FromBase64Url(setup.WebKey).Length);
            Assert.False(setup.Apple);
            Assert.False(setup.Firebase);

            (_, string key, string secret) = PushCrypto.NewKeys();
            await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                client.Server.RegisterPushAsync(new PushRegistration("phone", PushServices.Web, "http://127.0.0.1:1/push", key, secret))
            );
            await client.Server.RegisterPushAsync(
                new PushRegistration("browser", PushServices.Web, "https://127.0.0.1:1/push", key, secret, PushRuns.All, "Test browser")
            );

            string files = Directory.CreateTempSubdirectory("unison-suite-").FullName;
            using MemoryStream bundle = new();
            SuiteBundle.Write(
                files,
                new BundleManifest("Pushed", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared),
                new TestManifest(SuiteKinds.Declared, [new TestInfo("Pushed.Test", "Pushed test")]),
                bundle
            );
            Directory.Delete(files, true);
            bundle.Position = 0;
            await client.AddSuiteAsync(bundle);
            ServerRun run = await client.Server.StartRunAsync(
                new RunRequest("Pushed", Computers: new ServerSetup("", Computers: ["lab-1"]))
            );
            await client.Server.CancelAsync(run.Id);

            DateTime until = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < until && !told.Any(each => each.Id == run.Id && each.Finished))
                await Task.Delay(50);
            Assert.Contains(told, each => each.Id == run.Id && each.State == "Queued");
            Assert.Contains(told, each => each.Id == run.Id && each.Finished);

            string log = Path.Combine(folder, "server.log");
            while (DateTime.UtcNow < until && !File.ReadAllText(log).Contains("Could not notify", StringComparison.Ordinal))
                await Task.Delay(50);
            Assert.Contains($"Could not notify {Environment.UserName}'s Test browser (browser)", File.ReadAllText(log));

            await client.Server.UnregisterPushAsync("browser");
            Assert.DoesNotContain("browser", File.ReadAllText(Path.Combine(folder, "push.json")));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
