using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace Unison.Host;

/// <summary>
/// The host's key, port and files folder, written to its settings file. The host reads them when it starts: the caller
/// starts it again to apply them.
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly HostSettings _settings;
    private readonly TextBox _key = new() { UseSystemPasswordChar = true, Width = 320 };
    private readonly NumericUpDown _port = new()
    {
        Minimum = 1,
        Maximum = 65535,
        Width = 100,
    };
    private readonly TextBox _files = new() { Width = 320 };
    private readonly CheckBox _requireApproval = new()
    {
        Text = HostText.RequireApprovalBeforeRemoteComputersConnect,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 8, 3, 6),
    };

    /// <param name="file">The settings file.</param>
    /// <param name="save">The text of the button that saves: "Start", or "Save and restart".</param>
    public SettingsForm(string file, string save)
    {
        _settings = HostSettings.Saved(file);
        Text = "Unison Host";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Color.White;
        ShowInTaskbar = true;
        TopMost = true;

        _key.Text = _settings.Key ?? "";
        _port.Value = Math.Max(1, Math.Min(65535, _settings.Port));
        _files.Text = _settings.Files;
        _requireApproval.Checked = _settings.RequireApproval;

        CheckBox show = new()
        {
            Text = HostText.Show,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
        };
        show.CheckedChanged += (_, _) => _key.UseSystemPasswordChar = !show.Checked;
        Button browse = new()
        {
            Text = "…",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left,
        };
        browse.Click += (_, _) => Browse();

        TableLayoutPanel grid = new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 3,
            Padding = new Padding(16, 16, 16, 8),
            Margin = Padding.Empty,
        };
        AddRow(grid, HostText.LabKey, _key, show);
        grid.Controls.Add(
            new Label
            {
                Text = HostText.EmptyDriversOfThisComputerOnly,
                AutoSize = true,
                ForeColor = Color.FromArgb(0x66, 0x66, 0x66),
                Margin = new Padding(3, 0, 3, 8),
            },
            1,
            grid.RowCount
        );
        grid.RowCount++;
        AddRow(grid, HostText.Port, _port, null);
        AddRow(grid, HostText.FilesFolder, _files, browse);
        grid.Controls.Add(_requireApproval, 1, grid.RowCount);
        grid.SetColumnSpan(_requireApproval, 2);
        grid.RowCount++;

        Button ok = new()
        {
            Text = save,
            AutoSize = true,
            DialogResult = DialogResult.OK,
        };
        Button cancel = new()
        {
            Text = HostText.Cancel,
            AutoSize = true,
            DialogResult = DialogResult.Cancel,
        };
        FlowLayoutPanel buttons = new()
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Margin = Padding.Empty,
            Padding = new Padding(16, 8, 16, 16),
            BackColor = Color.FromArgb(0xF3, 0xF3, 0xF3),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        TableLayoutPanel layout = new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Margin = Padding.Empty,
        };
        layout.Controls.Add(grid, 0, 0);
        layout.Controls.Add(buttons, 0, 1);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        ok.Click += (_, _) =>
        {
            if (!Save())
                DialogResult = DialogResult.None;
        };
        Shown += (_, _) =>
        {
            Activate();
            _key.Focus();
        };
    }

    private static void AddRow(TableLayoutPanel grid, string label, Control field, Control? beside)
    {
        int row = grid.RowCount;
        grid.Controls.Add(
            new Label
            {
                Text = label,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 6, 12, 6),
            },
            0,
            row
        );
        field.Anchor = AnchorStyles.Left;
        grid.Controls.Add(field, 1, row);
        if (beside is not null)
            grid.Controls.Add(beside, 2, row);
        grid.RowCount = row + 1;
    }

    private void Browse()
    {
        using FolderBrowserDialog dialog = new() { SelectedPath = _files.Text, ShowNewFolderButton = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _files.Text = dialog.SelectedPath;
    }

    private bool Save()
    {
        string files = _files.Text.Trim();
        try
        {
            files = files.Length == 0 ? Path.Combine(HostSettings.Folder, "files") : Path.GetFullPath(files);
            Directory.CreateDirectory(files);
            _settings.Key = _key.Text.Trim().Length == 0 ? null : _key.Text.Trim();
            _settings.Port = (int)_port.Value;
            _settings.Files = files;
            _settings.RequireApproval = _requireApproval.Checked;
            _settings.Save();
            HostLog.Write(
                HostText.Spanish ? $"Configuración guardada: puerto {_settings.Port}, {(_settings.Key is null ? "sin clave" : "con clave")}, archivos en {_settings.Files}" : $"Settings saved: port {_settings.Port}, {(_settings.Key is null ? "no key" : "a key")}, files in {_settings.Files}"
            );
            return true;
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(this, exception.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }
}
