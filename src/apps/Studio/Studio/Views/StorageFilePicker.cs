using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>Picks files with the storage provider of a window or a browser page.</summary>
internal sealed class StorageFilePicker(TopLevel top) : IFilePicker
{
    public async Task<PickedFile?> PickAsync(string title, string kind, IReadOnlyList<string> patterns, IReadOnlyList<string> mimeTypes)
    {
        IReadOnlyList<IStorageFile> files = await top.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(kind) { Patterns = [.. patterns], MimeTypes = [.. mimeTypes] }],
            }
        );
        return files.FirstOrDefault() is { } file ? new PickedFile(file.Name, file.OpenReadAsync, file.TryGetLocalPath()) : null;
    }

    public async Task<IReadOnlyList<PickedFile>> PickMultipleAsync(
        string title,
        string kind,
        IReadOnlyList<string> patterns,
        IReadOnlyList<string> mimeTypes
    )
    {
        IReadOnlyList<IStorageFile> files = await top.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType(kind) { Patterns = [.. patterns], MimeTypes = [.. mimeTypes] }],
            }
        );
        return [.. files.Select(file => new PickedFile(file.Name, file.OpenReadAsync, file.TryGetLocalPath()))];
    }

    public async Task<bool> SaveAsync(string name, string kind, string pattern, Func<Stream, Task> write)
    {
        IStorageFile? file = await top.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = "Save",
                SuggestedFileName = name,
                FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [pattern] }],
            }
        );
        if (file is null)
            return false;
        await using Stream stream = await file.OpenWriteAsync();
        await write(stream);
        return true;
    }
}
