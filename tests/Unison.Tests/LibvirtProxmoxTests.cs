using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Unison.Protocol;
using Unison.Server;
using Unison.Server.VirtualMachines;
using Xunit;

namespace Unison.Tests;

/// <summary>The libvirt and Proxmox providers' parts that need neither: the domains, settings and names they make.</summary>
[Trait("Speed", "Fast")]
public sealed class LibvirtProxmoxTests
{
    [Fact]
    public void Pools_name_libvirt_and_Proxmox()
    {
        string work = Path.GetTempPath();
        Assert.IsType<LibvirtProvider>(VmProviders.Create(new VmPoolConfig("w", "t", Provider: "libvirt"), work));
        Assert.IsType<ProxmoxProvider>(VmProviders.Create(new VmPoolConfig("w", "t", Provider: "Proxmox"), work));
        VmPoolConfig pool = JsonSerializer.Deserialize<VmPoolConfig>(
            """{ "name": "w", "template": "t", "provider": "proxmox", "connection": "https://pve:8006", "node": "pve", "token": "a@pve!b", "fingerprint": "AB:CD" }""",
            Rpc.JsonOptions()
        )!;
        Assert.Equal(("https://pve:8006", "pve", "a@pve!b", "AB:CD"), (pool.Connection, pool.Node, pool.Token, pool.Fingerprint));
        JsonObject schema = JsonNode.Parse(ConfigSchema.Json)!["properties"]!["vms"]!["items"]!["properties"]!.AsObject();
        Assert.All(["connection", "node", "token", "fingerprint"], field => Assert.True(schema.ContainsKey(field), field));
        Assert.Contains("never here", (string)schema["token"]!["description"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void Libvirt_builds_domains_restores_leases_and_converts_screenshots()
    {
        XElement domain = Libvirt.Domain("unison-w-1", 4096, 2, "/work/boot.qcow2", virtio: true, [(40022, 22), (40023, 47900)]).Root!;
        Assert.Equal("q35", (string?)domain.Element("os")!.Element("type")!.Attribute("machine"));
        XElement cpu = domain.Element("cpu")!;
        Assert.Equal("none", (string?)cpu.Attribute("check"));
        Assert.Equal("qemu64", cpu.Element("model")!.Value);
        Assert.Contains("lahf_lm", cpu.Elements("feature").Select(each => (string?)each.Attribute("name")));
        XElement devices = domain.Element("devices")!;
        Assert.Equal("virtio", (string?)devices.Element("disk")!.Element("target")!.Attribute("bus"));
        XElement network = devices.Element("interface")!;
        Assert.Equal("passt", (string?)network.Element("backend")!.Attribute("type"));
        Assert.Equal(Libvirt.GuestAddress, (string?)network.Element("ip")!.Attribute("address"));
        Assert.Equal(
            ["40022>22", "40023>47900"],
            network
                .Element("portForward")!
                .Elements("range")
                .Select(each => $"{each.Attribute("start")!.Value}>{each.Attribute("to")!.Value}")
        );
        Assert.Equal("127.0.0.1", (string?)network.Element("portForward")!.Attribute("address"));

        XElement sata = Libvirt.Domain("unison-w-1", 4096, 2, "/d.qcow2", virtio: false, []).Root!.Element("devices")!;
        Assert.Equal("sata", (string?)sata.Element("disk")!.Element("target")!.Attribute("bus"));
        Assert.Equal("e1000e", (string?)sata.Element("interface")!.Element("model")!.Attribute("type"));

        // Restoring a lease replaces disk and ports while preserving name and uuid.
        XDocument saved = Libvirt.Domain("unison-w-1", 4096, 2, "/slot/boot.qcow2", virtio: true, [(1, 22), (2, 47900)]);
        saved.Root!.AddFirst(new XElement("uuid", "11111111-2222-3333-4444-555555555555"));
        XElement savedDisk = saved.Root.Element("devices")!.Element("disk")!;
        savedDisk.Add(new XElement("backingStore", new XAttribute("type", "file")));
        savedDisk.Element("source")!.Add(new XElement("backingStore"));
        saved.Root.Element("devices")!.Element("graphics")!.SetAttributeValue("port", "5900");

        XElement restored = Libvirt.Restored(saved, "/slot/lease.qcow2", [(3, 22), (4, 47900)]).Root!;
        Assert.Equal("unison-w-1", restored.Element("name")!.Value);
        Assert.Equal("11111111-2222-3333-4444-555555555555", restored.Element("uuid")!.Value);
        XElement disk = restored.Element("devices")!.Element("disk")!;
        Assert.Equal("/slot/lease.qcow2", (string?)disk.Element("source")!.Attribute("file"));
        Assert.Empty(disk.Descendants("backingStore"));
        Assert.Equal(
            ["3", "4"],
            restored.Descendants("portForward").Single().Elements("range").Select(each => each.Attribute("start")!.Value)
        );
        Assert.Equal("-1", (string?)restored.Element("devices")!.Element("graphics")!.Attribute("port"));
        Assert.Equal("/slot/boot.qcow2", (string?)saved.Root.Element("devices")!.Element("disk")!.Element("source")!.Attribute("file"));

        // Screenshot conversion from PPM to PNG and pass-through of PNG.
        string folder = Directory.CreateTempSubdirectory("unison-libvirt-").FullName;
        try
        {
            string ppm = Path.Combine(folder, "screen");
            File.WriteAllBytes(ppm, [.. "P6\n# libvirt\n2 1\n255\n"u8.ToArray(), 255, 0, 0, 0, 0, 255]);
            string png = Path.Combine(folder, "screen.png");
            Libvirt.ScreenshotToPng(ppm, png);
            byte[] written = File.ReadAllBytes(png);
            Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], written[..4]);
            Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(written, 12, 4));
            Assert.Equal(2, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(written.AsSpan(16)));

            string again = Path.Combine(folder, "again.png");
            Libvirt.ScreenshotToPng(png, again);
            Assert.Equal(written, File.ReadAllBytes(again));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Proxmox_builds_templates_normalizes_names_and_protects_secrets()
    {
        VmTemplate template = new("disk.qcow2", "tester", "id_ed25519", "Windows 10 Pro (core)", Virtio: true);
        Dictionary<string, string> settings = Proxmox
            .TemplateSettings(9000, "unison-win10-core-1", template, "local-lvm", "local:import/x.qcow2", "vmbr0", 4096, 2)
            .ToDictionary(each => each.Key, each => each.Value);
        Assert.Equal("q35", settings["machine"]);
        Assert.Equal("x86-64-v2-AES", settings["cpu"]);
        Assert.Equal("enabled=1", settings["agent"]);
        Assert.Equal("local-lvm:0,import-from=local:import/x.qcow2,discard=on", settings["virtio0"]);
        Assert.Equal("order=virtio0", settings["boot"]);
        Assert.Equal("virtio,bridge=vmbr0", settings["net0"]);
        Assert.Equal("win10", settings["ostype"]);

        Dictionary<string, string> sata = Proxmox
            .TemplateSettings(9000, "n", template with { Virtio = false, Os = "Windows 7 Professional" }, "s", "i", "vmbr1", 4096, 2)
            .ToDictionary(each => each.Key, each => each.Value);
        Assert.True(sata.ContainsKey("sata0"));
        Assert.Equal("e1000e,bridge=vmbr1", sata["net0"]);
        Assert.Equal("win7", sata["ostype"]);
        Assert.Equal("win11", Proxmox.GuestType("Windows 11 Pro"));

        Assert.Equal("unison-win11-core-0", Proxmox.Name("unison-Win11_core-0"));
        Assert.Equal("a-b", Proxmox.Name("  a.b "));

        string folder = Directory.CreateTempSubdirectory("unison-proxmox-").FullName;
        try
        {
            Proxmox.StoreSecret(folder, "Lab pool", " 1234-secret \n");
            Assert.Equal("1234-secret", Proxmox.Secret(folder, "Lab pool"));
            string file = Directory.GetFiles(folder).Single();
            if (OperatingSystem.IsWindows())
                Assert.DoesNotContain("1234-secret", File.ReadAllText(file), StringComparison.Ordinal);
            else
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            InvalidOperationException missing = Assert.Throws<InvalidOperationException>(() => Proxmox.Secret(folder, "other"));
            Assert.Contains(Proxmox.SecretVariable, missing.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
