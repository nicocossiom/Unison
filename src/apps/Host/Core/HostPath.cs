using System;
using System.IO;

namespace Unison.Host;

/// <summary>
/// .NET Framework passes some paths (notably File.Copy) directly to Win32. Use extended
/// paths at the I/O boundary, after resolving relative paths and checking containment.
/// Keep normal paths in the catalogue, RPC responses and process arguments.
/// </summary>
internal static class HostPath
{
    internal static string ForIO(string path)
    {
        string full = Path.GetFullPath(path);
        if (Path.DirectorySeparatorChar == '/')
            return full;
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
    }
}
