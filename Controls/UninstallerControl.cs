using FileViewer.Forms;
using FileViewer.Models;
using FileViewer.Services;

namespace FileViewer.Controls;

internal sealed class UninstallerControl : UserControl
{
    private readonly ProgramRemovalService _service = new();
    private readonly DataGridView _programs = new()
    {
        Dock = DockStyle.Fill, MultiSelect = true, ReadOnly = true, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false, AccessibleName = "Installed programs"
    };
    private readonly TextBox _filter = new() { Dock = DockStyle.Fill, PlaceholderText = "Search programs or publishers", AccessibleName = "Search installed programs" };
    private readonly Button _refresh = Button("Refresh");
    private readonly Button _uninstall = Button("Uninstall Selected…");
    private readonly Button _review = Button("Review Leftovers…");
    private readonly Button _stop = Button("Stop After Current");
    private readonly Button _administrator = Button("Run as Administrator");
    private readonly Label _selection = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(6, 3, 3, 3) };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TextBox _activity = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Uninstall and cleanup results"
    };
    private InstalledProgram[] _installed = [];
    private CancellationTokenSource? _batchStop;
    private bool _loaded;
    private bool _busy;
    private bool _closing;
    private bool _hasPending;
    private bool _administratorChecked;

    internal Task? PendingWork { get; private set; }

    public UninstallerControl()
    {
        Dock = DockStyle.Fill;
        AutoScaleMode = AutoScaleMode.Font;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(8) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 74));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 26));
        Controls.Add(layout);

        var search = new TableLayoutPanel { ColumnCount = 3, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        search.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        search.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        search.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        search.Controls.Add(_filter, 0, 0);
        search.Controls.Add(_refresh, 1, 0);
        search.Controls.Add(_administrator, 2, 0);
        layout.Controls.Add(search, 0, 0);

        _programs.Columns.AddRange(Column("Program", 230, fill: true), Column("Publisher", 192), Column("Version", 125), Column("Scope", 138));
        layout.Controls.Add(_programs, 0, 1);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        actions.Controls.AddRange([_uninstall, _review, _stop, _selection]);
        layout.Controls.Add(actions, 0, 2);
        _status.MinimumSize = new Size(0, Font.Height + 8);
        _status.Text = "Select one or more programs to uninstall.";
        layout.Controls.Add(_status, 0, 3);
        layout.Controls.Add(_activity, 0, 4);

        _filter.TextChanged += (_, _) => DisplayPrograms();
        _programs.SelectionChanged += (_, _) => UpdateControls();
        _refresh.Click += RefreshClick;
        _uninstall.Click += UninstallClick;
        _review.Click += ReviewClick;
        _stop.Click += (_, _) => StopQueue();
        _administrator.Click += RestartElevated;
        UpdateControls();
    }

    internal void StylePrimaryAction() => WorkspaceTheme.StyleButton(_uninstall, primary: true);

    internal Task ActivateTabAsync()
    {
        if (_loaded || _busy || DesignMode)
            return Task.CompletedTask;
        _loaded = true;
        return StartWorkAsync(RefreshInventoryAsync);
    }

    internal void PrepareToClose()
    {
        _closing = true;
        StopQueue();
    }

    private void StopQueue()
    {
        if (_batchStop is not { IsCancellationRequested: false } stop)
            return;
        stop.Cancel();
        _status.Text = "The queue will stop after the current uninstaller finishes.";
        UpdateControls();
    }

    private async void RefreshClick(object? sender, EventArgs e) => await StartWorkAsync(RefreshInventoryAsync);

    private async void UninstallClick(object? sender, EventArgs e)
    {
        InstalledProgram[] selected = SelectedPrograms();
        if (selected.Length == 0 || _busy)
            return;
        string names = string.Join(Environment.NewLine, selected.Take(8).Select(program => program.Name));
        if (selected.Length > 8)
            names += $"{Environment.NewLine}and {selected.Length - 8:N0} more";
        if (MessageBox.Show(this, $"Uninstall {selected.Length:N0} selected program(s)?{Environment.NewLine}{Environment.NewLine}{names}",
                "Confirm Uninstall Queue", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        using var stop = new CancellationTokenSource();
        _batchStop = stop;
        await StartWorkAsync(() => UninstallAsync(selected, stop.Token));
        _batchStop = null;
        UpdateControls();
    }

    private async void ReviewClick(object? sender, EventArgs e) => await StartWorkAsync(ReviewAndCleanAsync);

    private async Task StartWorkAsync(Func<Task> work)
    {
        if (_busy)
            return;
        PendingWork = RunWorkAsync(work);
        await PendingWork;
    }

    private async Task RunWorkAsync(Func<Task> work)
    {
        _busy = true;
        UpdateControls();
        try
        {
            await work();
        }
        catch (Exception ex) when (InstalledProgramCatalog.IsOperationError(ex))
        {
            Log(ex.Message);
        }
        finally
        {
            _busy = false;
            try
            {
                _hasPending = _service.HasPending;
            }
            catch (Exception ex) when (InstalledProgramCatalog.IsOperationError(ex))
            {
                Log(ex.Message);
            }
            UpdateControls();
        }
    }

    private async Task RefreshInventoryAsync()
    {
        _status.Text = "Reading installed programs…";
        ProgramInventory inventory = await Task.Run(InstalledProgramCatalog.ReadAsync);
        _installed = inventory.Programs;
        if (!_administratorChecked)
        {
            _administrator.Visible = !InstalledProgramCatalog.IsAdministrator();
            _administratorChecked = true;
        }
        DisplayPrograms();
        _status.Text = $"{_programs.Rows.Count:N0} programs · Ctrl or Shift to select multiple rows.";
        if (inventory.StoreError is { } error)
            Log($"Microsoft Store inventory unavailable: {error}");
    }

    private async Task UninstallAsync(InstalledProgram[] selected, CancellationToken stop)
    {
        var progress = new Progress<string>(Log);
        await Task.Run(() => _service.RunBatchAsync(selected, _installed, progress, stop));
        if (_closing)
            return;
        await RefreshInventoryAsync();
        if (!stop.IsCancellationRequested)
            await ReviewAndCleanAsync();
    }

    private async Task ReviewAndCleanAsync()
    {
        _status.Text = "Scanning for application-owned files, logs and registry keys…";
        LeftoverReview review = await Task.Run(_service.ReviewAsync);
        if (_closing)
            return;
        foreach (string message in review.Messages)
            Log(message);
        if (review.Items.Length == 0)
        {
            _status.Text = "No leftovers are ready for review. See activity for individual results.";
            return;
        }
        _status.Text = $"{review.Items.Length:N0} items available for review.";
        using var dialog = new ProgramLeftoversDialog(review.Items);
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        var progress = new Progress<string>(Log);
        await Task.Run(() => _service.RemoveLeftoversAsync(dialog.SelectedItems, progress));
        _status.Text = "Cleanup finished. See activity for each item.";
    }

    private void DisplayPrograms()
    {
        string term = _filter.Text.Trim();
        _programs.SuspendLayout();
        try
        {
            _programs.Rows.Clear();
            foreach (InstalledProgram program in _installed.Where(item => !item.Protected
                && (item.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) || item.Publisher.Contains(term, StringComparison.CurrentCultureIgnoreCase))))
            {
                DataGridViewRow row = _programs.Rows[_programs.Rows.Add(program.Name, program.Publisher, program.Version, program.Scope)];
                row.Tag = program;
                if (!program.CanUninstall)
                    row.Cells[0].ToolTipText = "Windows has no registered uninstaller for this program.";
            }
            _programs.ClearSelection();
        }
        finally
        {
            _programs.ResumeLayout();
            UpdateControls();
        }
    }

    private InstalledProgram[] SelectedPrograms() => _programs.SelectedRows.Cast<DataGridViewRow>().OrderBy(row => row.Index)
        .Select(row => row.Tag).OfType<InstalledProgram>().Where(program => program.CanUninstall).ToArray();

    private void UpdateControls()
    {
        int count = SelectedPrograms().Length;
        _selection.Text = count == 0 ? string.Empty : $"{count:N0} selected";
        _uninstall.Enabled = !_busy && count != 0;
        _review.Enabled = !_busy && _hasPending;
        _refresh.Enabled = _administrator.Enabled = _filter.Enabled = _programs.Enabled = !_busy;
        _stop.Enabled = _busy && _batchStop is { IsCancellationRequested: false };
    }

    private void RestartElevated(object? sender, EventArgs e)
    {
        try
        {
            Program.RestartAsAdministrator(Program.UninstallArgument);
        }
        catch (Exception ex) when (InstalledProgramCatalog.IsOperationError(ex))
        {
            Log(ex.Message);
        }
    }

    private void Log(string message)
    {
        if (_activity.TextLength > 40_000)
        {
            int end = _activity.Text.IndexOf('\n', 10_000);
            _activity.Select(0, end < 0 ? 10_000 : end + 1);
            _activity.SelectedText = string.Empty;
        }
        _activity.AppendText(message + Environment.NewLine);
        _status.Text = message;
    }

    private static Button Button(string text) => new() { Text = text, AutoSize = true, MinimumSize = new Size(72, 26) };

    private static DataGridViewTextBoxColumn Column(string name, int width, bool fill = false) => new()
    {
        HeaderText = name, Width = width, MinimumWidth = fill ? 185 : 65, AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.None
    };
}
