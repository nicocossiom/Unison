using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Unison.Tests;

/// <summary>Keeps what the person using the desktop has copied: a test that uses the clipboard puts it back afterwards.</summary>
public sealed class UserClipboard : IDisposable
{
    private readonly DataObject _saved = new();

    private UserClipboard() { }

    /// <summary>Copies every format of the clipboard that can be read.</summary>
    public static async Task<UserClipboard> SaveAsync()
    {
        UserClipboard clipboard = new();
        await OnStaThread(() =>
        {
            IDataObject? current = Clipboard.GetDataObject();
            if (current is null)
                return;
            foreach (string format in current.GetFormats(false))
            {
                if (current.GetData(format, false) is { } data)
                    clipboard._saved.SetData(format, false, data);
            }
        });
        return clipboard;
    }

    /// <summary>Puts the saved formats back, or empties the clipboard when it held none.</summary>
    public void Dispose() =>
        OnStaThread(() =>
            {
                if (_saved.GetFormats(false).Length == 0)
                    Clipboard.Clear();
                else
                    Clipboard.SetDataObject(_saved, true);
            })
            .GetAwaiter()
            .GetResult();

    private static Task OnStaThread(Action action)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            try
            {
                action();
                done.SetResult();
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
