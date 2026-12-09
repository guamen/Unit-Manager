using FileViewer.Controls;
using FileViewer.Models;

namespace FileViewer.Forms;

internal sealed class CopyConnectionDialog : Form
{
    private readonly CopyServer _server;
    private readonly TextBox _user = new() { Dock = DockStyle.Fill, AccessibleName = "Username" };
    private readonly TextBox _password = new() { Dock = DockStyle.Fill, AccessibleName = "Password or passphrase", UseSystemPasswordChar = true };
    private readonly TextBox _fingerprint = new() { Dock = DockStyle.Fill, AccessibleName = "Host key fingerprint", PlaceholderText = "SHA256:…" };
    private readonly TextBox _keyFile = new() { Dock = DockStyle.Fill, AccessibleName = "Private key file", PlaceholderText = "Optional" };

    public CopyCredentials? Credentials { get; private set; }

    public CopyConnectionDialog(CopyServer server, CopyCredentials? previous)
    {
        _server = server;
        Text = $"Connect to {server.Address}";
        AutoScaleMode = AutoScaleMode.Font;
        MinimumSize = new Size(580, 0);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;

        _user.Text = previous?.User ?? (server.User.Length != 0 ? server.User : server.IsSftp ? string.Empty : "anonymous");
        _user.ReadOnly = server.User.Length != 0;
        _password.Text = previous?.Password ?? string.Empty;
        _fingerprint.Text = previous?.Fingerprint ?? string.Empty;
        _keyFile.Text = previous?.KeyFile ?? string.Empty;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(12), ColumnCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(layout);
        AddRow(layout, "Username", _user);
        AddRow(layout, server.IsSftp ? "Password / passphrase" : "Password", _password);
        if (server.IsSftp)
        {
            AddRow(layout, "Host key fingerprint", _fingerprint);
            var key = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
            key.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            key.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            key.Controls.Add(_keyFile);
            var browse = new Button { Text = "Browse…", AutoSize = true };
            browse.Click += BrowseKey;
            key.Controls.Add(browse);
            AddRow(layout, "Private key file", key);
            AddWide(layout, new Label { Text = "Use the server's SHA256 fingerprint from your administrator.", AutoSize = true, Margin = new Padding(3, 5, 3, 5) });
        }
        else if (server.Protocol == "ftp")
        {
            AddWide(layout, new Label { Text = "FTP sends credentials and files without encryption.", AutoSize = true, Margin = new Padding(3, 5, 3, 5) });
        }

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var confirm = new Button { Text = "OK", AutoSize = true };
        confirm.Click += Confirm;
        buttons.Controls.AddRange([cancel, confirm]);
        AddWide(layout, buttons);
        AcceptButton = confirm;
        CancelButton = cancel;
        ActiveControl = _user.ReadOnly ? _password : _user;
        WorkspaceTheme.Apply(this);
        WorkspaceTheme.StyleButton(confirm, primary: true);
    }

    private static void AddRow(TableLayoutPanel panel, string label, Control control)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        panel.Controls.Add(control, 1, row);
    }

    private static void AddWide(TableLayoutPanel panel, Control control)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(control, 0, row);
        panel.SetColumnSpan(control, 2);
    }

    private void BrowseKey(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog { Title = "Select an SFTP private key" };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _keyFile.Text = dialog.FileName;
    }

    private void Confirm(object? sender, EventArgs e)
    {
        string user = _user.Text.Trim();
        string fingerprint = _fingerprint.Text.Trim();
        string keyFile = _keyFile.Text.Trim();
        string? error = null;
        if (user.Length == 0 || user.Any(char.IsControl) || _password.Text.Any(char.IsControl))
            error = "Enter a valid username and password.";
        else if (_server.IsSftp)
        {
            if (fingerprint.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
                fingerprint = fingerprint[7..];
            fingerprint = fingerprint.TrimEnd('=');
            Span<byte> hash = stackalloc byte[32];
            if (fingerprint.Length != 43 || !Convert.TryFromBase64String(fingerprint + "=", hash, out int written) || written != hash.Length)
                error = "Enter the expected SHA256 host key fingerprint.";
            else if (keyFile.Length != 0 && !File.Exists(keyFile))
                error = "Select an existing private key file.";
        }

        if (error is not null)
        {
            MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Credentials = new(user, _password.Text, _server.IsSftp ? "SHA256:" + fingerprint : string.Empty, keyFile);
        DialogResult = DialogResult.OK;
    }
}
