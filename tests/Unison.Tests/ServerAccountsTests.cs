using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Protocol;
using Unison.Server;
using Xunit;

namespace Unison.Tests;

/// <summary>Schema coverage for server configuration options.</summary>
[Trait("Speed", "Fast")]
public sealed class ServerSchemaTests
{
    [Fact]
    public void The_configuration_schema_describes_every_option()
    {
        JsonObject schema = JsonNode.Parse(ConfigSchema.Json)!.AsObject();
        void Covers(Type type, JsonObject described)
        {
            JsonObject properties = described["properties"]!.AsObject();
            foreach (System.Reflection.ParameterInfo option in type.GetConstructors().Single().GetParameters())
            {
                string name = JsonNamingPolicy.CamelCase.ConvertName(option.Name!);
                Assert.True(properties.ContainsKey(name), $"{type.Name}.{option.Name} is not in the schema.");
                Assert.False(string.IsNullOrWhiteSpace((string?)properties[name]!["description"]), $"{name} has no description.");
            }
            Assert.Equal(type.GetConstructors().Single().GetParameters().Length, properties.Count);
        }
        Covers(typeof(ServerConfig), schema);
        Covers(typeof(Server.VirtualMachines.VmPoolConfig), schema["properties"]!["vms"]!["items"]!.AsObject());
        Covers(typeof(AppDeployment), schema["properties"]!["apps"]!["items"]!.AsObject());
    }
}

/// <summary>A shared server's people, roles, settings and announcements.</summary>
[Collection(HostCollection.Name)]
public sealed class ServerAccountsTests
{
    private const string AdminPassword = "an admin's long password";
    private const string TesterPassword = "a tester's long password";

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A UDP port Windows lets this program bind: a TCP port may fall in a range it keeps back for UDP.</summary>
    private static int FreeUdpPort()
    {
        using UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    /// <summary>A shared server on loopback only, with an admin and a tester.</summary>
    private static (string Folder, AutomationServer Server) Shared()
    {
        string folder = Directory.CreateTempSubdirectory("unison-shared-").FullName;
        File.WriteAllText(
            Path.Combine(folder, "server.json"),
            JsonSerializer.Serialize(
                new ServerConfig(FreePort(), null, Name: "Lab server", Announce: false, Guests: false, Listen: "127.0.0.1"),
                Rpc.JsonOptions()
            )
        );
        ServerUsers.Set(folder, "ada", AdminPassword, Roles.Admin);
        ServerUsers.Set(folder, "tom", TesterPassword, Roles.Tester);
        return (folder, new AutomationServer(folder));
    }

    private static Task<ServerClient> SignInAsync(AutomationServer server, string? user, string? password) =>
        ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", user, password, server.Fingerprint);

    [Fact]
    public async Task Concurrent_connections_remember_the_same_server()
    {
        (string folder, AutomationServer server) = Shared();
        try
        {
            using (server)
            {
                await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
                {
                    using var client = await SignInAsync(server, null, null);
                }));
                using var remembered = await ServerClient.ConnectAsync($"127.0.0.1:{server.Port}");
                Assert.Equal(server.Fingerprint, remembered.Fingerprint);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Shared_server_enforces_roles_passwords_config_stacks_guests_and_announcements()
    {
        (string folder, AutomationServer server) = Shared();
        int udpPort = FreeUdpPort();
        try
        {
            using (server)
            using (ServerFinder finder = new(new IPEndPoint(IPAddress.Loopback, udpPort)))
            {
                TaskCompletionSource<FoundServer> heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
                finder.Heard += found => heard.TrySetResult(found);
                server.AnnounceTo = new IPEndPoint(IPAddress.Loopback, udpPort);

                // Guests off by default: nothing is served before signing in.
                using (ServerClient stranger = await SignInAsync(server, null, null))
                    await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() => stranger.Server.RunsAsync());

                using ServerClient admin = await SignInAsync(server, "ada", AdminPassword);
                using ServerClient tester = await SignInAsync(server, "tom", TesterPassword);

                // Schema and invalid configuration checks.
                Assert.Equal(ConfigSchema.Json, await admin.Server.ConfigSchemaAsync());
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() => tester.Server.ConfigSchemaAsync());
                string before = await admin.Server.ConfigAsync();
                JsonObject badConfig = JsonNode.Parse(before)!.AsObject();
                Assert.Equal("Lab server", (string?)badConfig["name"]);
                badConfig["nmae"] = "typo";
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    admin.Server.SetConfigAsync(badConfig.ToJsonString())
                );
                badConfig.Remove("nmae");
                badConfig["listen"] = "not an address";
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    admin.Server.SetConfigAsync(badConfig.ToJsonString())
                );
                badConfig.Remove("listen");
                badConfig["local"] = true;
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    admin.Server.SetConfigAsync(badConfig.ToJsonString())
                );
                Assert.Equal(before, await admin.Server.ConfigAsync());

                // Enable announcements, local computer access and guests in one config update so announcement ticks overlap.
                JsonObject config = JsonNode.Parse(before)!.AsObject();
                config["name"] = "Night runs";
                config["guests"] = true;
                config["thisComputer"] = true;
                config["announce"] = true;
                await admin.Server.SetConfigAsync(config.ToJsonString());

                // Guests can watch but cannot change setups or see live computers.
                using (ServerClient guest = await SignInAsync(server, null, null))
                {
                    ServerInfo guestInfo = await guest.Server.InfoAsync();
                    Assert.Equal(("guest", Roles.Viewer, "Night runs"), (guestInfo.User, guestInfo.Role, guestInfo.Name));
                    Assert.Empty(await guest.Server.RunsAsync());
                    await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                        guest.Server.SaveSetupAsync(new ServerSetup("no"))
                    );
                    await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() => guest.Server.LiveComputersAsync());
                }
                Assert.Contains("\"guests\": true", File.ReadAllText(Path.Combine(folder, "server.json")).Replace("\":true", "\": true"));

                // Testers read apps and process stacks on the server's computer.
                Assert.NotNull(await tester.Server.ComputerAppsAsync(Environment.MachineName));
                string stacks = await tester.Server.ProcessStacksAsync(Environment.MachineName, Environment.ProcessId);
                Assert.Contains("Thread", stacks);
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    tester.Server.ComputerAppsAsync("no-such-computer")
                );
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    tester.Server.OpenAppAsync(Environment.MachineName, 1)
                );

                // Last admin cannot be demoted or removed; new users require valid passwords.
                StreamJsonRpc.RemoteInvocationException demoted = await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    admin.Server.SetUserAsync("ada", null, Roles.Tester)
                );
                Assert.Contains("only admin", demoted.Message);
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() => admin.Server.RemoveUserAsync("ada"));
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    admin.Server.SetUserAsync("new", null, Roles.Viewer)
                );
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    admin.Server.SetUserAsync("short", "too short", Roles.Viewer)
                );

                // Tester changes own password and signs in with the new one.
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    tester.Server.ChangePasswordAsync("not the password", "another long password")
                );
                await tester.Server.ChangePasswordAsync(TesterPassword, "another long password");
                await Assert.ThrowsAnyAsync<Exception>(() => SignInAsync(server, "tom", TesterPassword));
                using (ServerClient again = await SignInAsync(server, "tom", "another long password"))
                    Assert.Equal(Roles.Tester, (await again.Server.InfoAsync()).Role);

                // Role checks and live demotion/removal.
                ServerInfo info = await tester.Server.InfoAsync();
                Assert.Equal("Night runs", info.Name);
                Assert.Equal(Roles.Tester, info.Role);
                Assert.True(info.Tester);
                Assert.False(info.Admin);

                await tester.Server.SaveSetupAsync(new ServerSetup("mine", ThisComputer: false));
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() => tester.Server.UsersAsync());

                await admin.Server.SetUserAsync("tom", null, Roles.Viewer);
                Assert.Equal(Roles.Viewer, (await tester.Server.InfoAsync()).Role);
                StreamJsonRpc.RemoteInvocationException refused = await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                    tester.Server.SaveSetupAsync(new ServerSetup("again"))
                );
                Assert.Contains("Only a tester", refused.Message);
                Assert.Single(await tester.Server.SetupsAsync());

                ServerUser[] people = [.. await admin.Server.UsersAsync()];
                Assert.Equal(["ada", "tom"], people.Select(each => each.Name));
                Assert.All(people, each => Assert.True(each.Online));
                Assert.All(people, each => Assert.NotNull(each.LastSeen));
                Assert.Equal("127.0.0.1", people[1].Connections![0].From.Split(':')[0]);

                await admin.Server.RemoveUserAsync("tom");
                await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() => tester.Server.InfoAsync());

                // Announcement arrives on the finder.
                FoundServer found = await heard.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal("Night runs", found.Announcement.Name);
                Assert.Equal($"127.0.0.1:{server.Port}", found.Address);
                Assert.Equal(server.Fingerprint, found.Announcement.Fingerprint);
                Assert.Single(finder.Found);
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
