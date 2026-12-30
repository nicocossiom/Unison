using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Unison.Studio.ViewModels;

/// <summary>A file a person picked: its name, and how to read it.</summary>
/// <param name="Name">Its name, without its folder.</param>
/// <param name="Open">Opens it for reading.</param>
/// <param name="LocalPath">Where it is on the computer; null where the platform does not say (a browser).</param>
public sealed record PickedFile(string Name, Func<Task<Stream>> Open, string? LocalPath = null)
{
    /// <summary>Reads it into a stream that knows its length, as uploads need.</summary>
    /// <returns>A readable stream whose length is known. The caller must dispose it.</returns>
    public async Task<Stream> ReadAsync()
    {
        Stream stream = await Open();
        if (stream.CanSeek)
            return stream;
        MemoryStream copy = new();
        await using (stream)
            await stream.CopyToAsync(copy);
        copy.Position = 0;
        return copy;
    }
}

/// <summary>The platform's own file picker, as the view gives it to view models.</summary>
public interface IFilePicker
{
    /// <summary>Lets a person pick one file; null when they pick none.</summary>
    /// <param name="title">The picker's title.</param>
    /// <param name="kind">The kind of file, in words.</param>
    /// <param name="patterns">Its name patterns, such as <c>*.zip</c>.</param>
    /// <param name="mimeTypes">Its media types, for platforms that filter by them.</param>
    Task<PickedFile?> PickAsync(string title, string kind, IReadOnlyList<string> patterns, IReadOnlyList<string> mimeTypes);

    /// <summary>Lets a person pick one or more files; empty when they pick none.</summary>
    /// <param name="title">The picker's title.</param>
    /// <param name="kind">The kind of file, in words.</param>
    /// <param name="patterns">Its name patterns, such as <c>*.unisonhost.json</c>.</param>
    /// <param name="mimeTypes">Its media types, for platforms that filter by them.</param>
    Task<IReadOnlyList<PickedFile>> PickMultipleAsync(
        string title,
        string kind,
        IReadOnlyList<string> patterns,
        IReadOnlyList<string> mimeTypes
    );

    /// <summary>Lets a person choose where to save a file, and writes it there; false when they choose nowhere.</summary>
    /// <param name="name">The name suggested.</param>
    /// <param name="kind">The kind of file, in words.</param>
    /// <param name="pattern">Its name pattern, such as <c>*.html</c>.</param>
    /// <param name="write">Writes its content.</param>
    Task<bool> SaveAsync(string name, string kind, string pattern, Func<Stream, Task> write);
}

/// <summary>Pictures from the server, decoded away from the UI thread.</summary>
public static class Pictures
{
    /// <summary>A PNG or JPEG as a picture; null when there are no bytes.</summary>
    /// <param name="bytes">Encoded image data.</param>
    /// <returns>The decoded bitmap, or null when no image data was supplied.</returns>
    public static Task<Avalonia.Media.Imaging.Bitmap?> DecodeAsync(byte[] bytes) =>
        bytes.Length == 0
            ? Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null)
            : Task.Run(() =>
            {
                using MemoryStream stream = new(bytes);
                return (Avalonia.Media.Imaging.Bitmap?)new Avalonia.Media.Imaging.Bitmap(stream);
            });
}
