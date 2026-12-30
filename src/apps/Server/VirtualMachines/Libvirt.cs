using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// The libvirt domains of a pool and how <c>virsh</c> is run. Every domain is described from plain values, so what it
/// holds can be read without libvirt.
/// </summary>
public static class Libvirt
{
    /// <summary>The connection a pool uses when it names none: the system's own QEMU driver, which virt-manager and Cockpit show.</summary>
    public const string DefaultConnection = "qemu:///system";

    /// <summary>
    /// The address every machine has on its own user-mode network. Each machine has a network of its own, so the same
    /// address never collides, and a machine restored from a saved desktop finds the network it was saved on.
    /// </summary>
    public const string GuestAddress = "10.0.2.15";

    /// <summary>
    /// The network card's address of every machine, the same for all for the same reason as <see cref="GuestAddress"/>:
    /// it is part of what a saved desktop remembers.
    /// </summary>
    public const string MacAddress = "52:54:00:47:4d:56";

    /// <summary>
    /// A domain with the same devices as <see cref="Qemu.Machine"/>: a q35 PC on KVM, the CPU Windows 11 requires, SATA
    /// or virtio disk and network card, a USB tablet and a plain display, shown over VNC on loopback for virt-manager.
    /// The network is user-mode through passt, libvirt's own: the machine reaches out through the server's computer, and
    /// its SSH and host ports are forwarded from loopback ports there, as with QEMU itself.
    /// </summary>
    /// <param name="name">The domain's name.</param>
    /// <param name="memoryMb">Its memory.</param>
    /// <param name="cpus">Its processors.</param>
    /// <param name="disk">Its disk, a qcow2 file.</param>
    /// <param name="virtio">Its disk and network card are virtio devices.</param>
    /// <param name="forwards">Loopback ports of the server's computer and the machine's ports they reach.</param>
    public static XDocument Domain(string name, int memoryMb, int cpus, string disk, bool virtio, IEnumerable<(int From, int To)> forwards)
    {
        // libvirt's qemu64 also asks for AMD's svm; unchecked, QEMU leaves out what the processor lacks, as it does itself.
        XElement cpu = new(
            "cpu",
            new XAttribute("mode", "custom"),
            new XAttribute("match", "exact"),
            new XAttribute("check", "none"),
            new XElement("model", new XAttribute("fallback", "forbid"), "qemu64"),
            new[] { "ssse3", "sse4.1", "sse4.2", "popcnt", "cx16", "lahf_lm" }.Select(feature => new XElement(
                "feature",
                new XAttribute("policy", "require"),
                new XAttribute("name", feature)
            ))
        );
        XElement interfaceElement = new(
            "interface",
            new XAttribute("type", "user"),
            new XElement("backend", new XAttribute("type", "passt")),
            new XElement("mac", new XAttribute("address", MacAddress)),
            new XElement("ip", new XAttribute("family", "ipv4"), new XAttribute("address", GuestAddress), new XAttribute("prefix", "24")),
            new XElement("model", new XAttribute("type", virtio ? "virtio" : "e1000e")),
            Forwards(forwards)
        );
        return new XDocument(
            new XElement(
                "domain",
                new XAttribute("type", "kvm"),
                new XElement("name", name),
                new XElement("memory", new XAttribute("unit", "MiB"), memoryMb.ToString(CultureInfo.InvariantCulture)),
                new XElement("vcpu", cpus.ToString(CultureInfo.InvariantCulture)),
                new XElement("os", new XElement("type", new XAttribute("arch", "x86_64"), new XAttribute("machine", "q35"), "hvm")),
                new XElement("features", new XElement("acpi"), new XElement("apic")),
                cpu,
                new XElement("clock", new XAttribute("offset", "localtime")),
                new XElement("on_poweroff", "destroy"),
                new XElement("on_reboot", "restart"),
                new XElement("on_crash", "destroy"),
                new XElement(
                    "devices",
                    new XElement(
                        "disk",
                        new XAttribute("type", "file"),
                        new XAttribute("device", "disk"),
                        new XElement(
                            "driver",
                            new XAttribute("name", "qemu"),
                            new XAttribute("type", "qcow2"),
                            new XAttribute("discard", "unmap")
                        ),
                        new XElement("source", new XAttribute("file", disk)),
                        new XElement(
                            "target",
                            new XAttribute("dev", virtio ? "vda" : "sda"),
                            new XAttribute("bus", virtio ? "virtio" : "sata")
                        ),
                        new XElement("boot", new XAttribute("order", "1"))
                    ),
                    new XElement("controller", new XAttribute("type", "usb"), new XAttribute("model", "qemu-xhci")),
                    new XElement("input", new XAttribute("type", "tablet"), new XAttribute("bus", "usb")),
                    interfaceElement,
                    new XElement(
                        "graphics",
                        new XAttribute("type", "vnc"),
                        new XAttribute("autoport", "yes"),
                        new XElement("listen", new XAttribute("type", "address"), new XAttribute("address", "127.0.0.1"))
                    ),
                    new XElement("video", new XElement("model", new XAttribute("type", "vga"))),
                    new XElement("memballoon", new XAttribute("model", "none"))
                )
            )
        );
    }

    /// <summary>
    /// The description of a saved desktop made fit for a lease restored from it: a disk layer of its own and forwarded
    /// ports of its own. Everything else stays, the domain's name and identity included: libvirt restores a saved
    /// domain only as itself.
    /// </summary>
    public static XDocument Restored(XDocument saved, string disk, IEnumerable<(int From, int To)> forwards)
    {
        XDocument domain = new(saved);
        XElement root = domain.Root ?? throw new InvalidDataException("The saved desktop's description is empty.");
        XElement devices = root.Element("devices") ?? throw new InvalidDataException("The saved desktop's description has no devices.");
        XElement source =
            devices.Elements("disk").FirstOrDefault(each => (string?)each.Attribute("device") == "disk")?.Element("source")
            ?? throw new InvalidDataException("The saved desktop's description has no disk.");
        source.SetAttributeValue("file", disk);
        source.Elements("backingStore").Remove();
        devices.Elements("disk").Elements("backingStore").Remove();
        XElement network =
            devices.Elements("interface").FirstOrDefault(each => (string?)each.Attribute("type") == "user")
            ?? throw new InvalidDataException("The saved desktop's description has no user-mode network.");
        network.Elements("portForward").Remove();
        network.Add(Forwards(forwards));
        foreach (XElement graphics in devices.Elements("graphics"))
        {
            graphics.SetAttributeValue("port", "-1");
            graphics.SetAttributeValue("autoport", "yes");
        }
        return domain;
    }

    private static XElement Forwards(IEnumerable<(int From, int To)> forwards) =>
        new(
            "portForward",
            new XAttribute("proto", "tcp"),
            new XAttribute("address", "127.0.0.1"),
            forwards.Select(forward => new XElement(
                "range",
                new XAttribute("start", forward.From.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("to", forward.To.ToString(CultureInfo.InvariantCulture))
            ))
        );

    /// <summary>Runs <c>virsh</c> on a connection to the end; what it printed, or why it failed.</summary>
    public static Task<string> RunAsync(string? folder, string connection, IEnumerable<string> arguments, CancellationToken cancellation) =>
        Qemu.RunAsync(Qemu.Program(folder, "virsh"), ["--quiet", "-c", connection, .. arguments], cancellation);

    /// <summary>
    /// A screenshot libvirt saved, as a PNG. Newer libvirt saves PNG already; older saves netpbm (binary P6, 8 bits per
    /// colour), which is converted, so that a picture of a libvirt machine opens like any other.
    /// </summary>
    public static void ScreenshotToPng(string saved, string png)
    {
        byte[] data = File.ReadAllBytes(saved);
        if (data.Length > 4 && data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G')
        {
            File.Copy(saved, png, true);
            return;
        }
        string ppm = saved;
        int position = 0;
        string magic = Token();
        int width = int.Parse(Token(), CultureInfo.InvariantCulture);
        int height = int.Parse(Token(), CultureInfo.InvariantCulture);
        int most = int.Parse(Token(), CultureInfo.InvariantCulture);
        if (magic != "P6" || most != 255)
            throw new InvalidDataException($"{ppm} is not an 8-bit colour netpbm picture.");
        position++;
        using MemoryStream pixels = new();
        using (ZLibStream compressed = new(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (int row = 0; row < height; row++)
            {
                compressed.WriteByte(0);
                compressed.Write(data, position + row * width * 3, width * 3);
            }
        }
        using FileStream file = File.Create(png);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 2;
        Chunk(file, "IHDR", header);
        Chunk(file, "IDAT", pixels.ToArray());
        Chunk(file, "IEND", []);

        string Token()
        {
            while (position < data.Length)
            {
                if (data[position] == '#')
                    while (position < data.Length && data[position] != '\n')
                        position++;
                else if (char.IsWhiteSpace((char)data[position]))
                    position++;
                else
                    break;
            }
            int start = position;
            while (position < data.Length && !char.IsWhiteSpace((char)data[position]))
                position++;
            return System.Text.Encoding.ASCII.GetString(data, start, position - start);
        }
    }

    private static void Chunk(Stream file, string type, byte[] content)
    {
        byte[] length = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, content.Length);
        file.Write(length);
        byte[] typed = [.. System.Text.Encoding.ASCII.GetBytes(type), .. content];
        file.Write(typed);
        byte[] crc = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
        file.Write(crc);
    }

    private static uint Crc32(byte[] bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }
}
