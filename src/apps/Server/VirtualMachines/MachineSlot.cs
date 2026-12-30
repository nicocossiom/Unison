using System;
using System.IO;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// One of a pool's kept machines, for providers whose machines keep a saved desktop of their own between leases. A lease
/// claims it through a file held open, so two leases never share it, in one server or in two on the same work folder.
/// </summary>
internal sealed class MachineSlot : IDisposable
{
    private readonly FileStream _claim;

    private MachineSlot(string name, string folder, FileStream claim)
    {
        Name = name;
        Folder = folder;
        _claim = claim;
    }

    /// <summary>The machine's name in the hypervisor.</summary>
    public string Name { get; }

    /// <summary>Its own folder in the server's work folder.</summary>
    public string Folder { get; }

    /// <summary>It has its saved desktop, so giving it back keeps it instead of removing it.</summary>
    public bool Saved { get; set; }

    /// <summary>The first of a pool's machines no other lease holds, claimed until it is disposed.</summary>
    /// <param name="root">The provider's folder in the server's work folder.</param>
    /// <param name="pool">The pool's name.</param>
    /// <param name="workFolder">The server's work folder, part of the machines' names.</param>
    public static MachineSlot Claim(string root, string pool, string workFolder)
    {
        string claims = Path.Combine(root, "claims");
        Directory.CreateDirectory(claims);
        for (int index = 0; index < 256; index++)
        {
            string name = HyperV.MachineName(pool, workFolder, index);
            try
            {
                FileStream claim = new(Path.Combine(claims, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new MachineSlot(name, Path.Combine(root, name), claim);
            }
            catch (IOException)
            {
                // Another lease holds it.
            }
        }
        throw new InvalidOperationException($"All 256 machines of \"{pool}\" are in use.");
    }

    /// <inheritdoc/>
    public void Dispose() => _claim.Dispose();
}
