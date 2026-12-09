using FileViewer.Forms;
using FileViewer.Models;
using FileViewer.Services;

namespace FileViewer.Controls;

internal sealed class FileCopyControl : UserControl
{
    private readonly ListBox _sources = new() { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false,
        SelectionMode = SelectionMode.MultiExtended, AccessibleName = "Source files and folders" };
    private readonly TextBox _sourceEntry = new() { Dock = DockStyle.Fill, AccessibleName = "Source path or URL",
        PlaceholderText = @"C:\Folder or sftp://user@host/folder" };
    private readonly TextBox _destination = new() { Dock = DockStyle.Fill, AccessibleName = "Destination folder or URL",
        PlaceholderText = @"D:\Backups or ftp://host/backups" };
    private readonly CheckBox _archive = new() { Text = "Package with 7-Zip before copying", AutoSize = true };
    private readonly TextBox _archiveName = new() { Text = "Archive.7z", Dock = DockStyle.Fill, AccessibleName = "Archive name" };
    private readonly NumericUpDown _volume = new() { Minimum = 0, Maximum = 2_000_000, ThousandsSeparator = true,
        Width = 106, AccessibleName = "Volume size in MiB" };
    private readonly TextBox _workFolder = new() { Dock = DockStyle.Fill, PlaceholderText = "Default temporary location",
        AccessibleName = "Local 7-Zip working folder" };
    private readonly Button _destinationBrowse = MakeButton("Browse…");
    private readonly Button _workBrowse = MakeButton("Browse…");
    private readonly Button _start = MakeButton("Start Copy");
    private readonly Button _pause = MakeButton("Pause");
    private readonly Button _newJob = MakeButton("New Job");
    private readonly Button _connections = MakeButton("Connections…");
    private readonly TextBox _activity = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
        ScrollBars = ScrollBars.Vertical, AccessibleName = "Copy messages and errors" };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Height = 14, AccessibleName = "Copy progress" };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly GroupBox _sourceGroup = new() { Text = "Sources", Dock = DockStyle.Fill, Padding = new Padding(8) };
    private readonly TableLayoutPanel _archiveOptions;
    private readonly Dictionary<CopyServer, CopyCredentials> _credentials = [];
    private CancellationTokenSource? _cancellation;
    private FileCopyJob? _job;
    private bool _loaded;
    private bool _complete;
    private bool _working;

    internal Task? PendingTransfer { get; private set; }

    public FileCopyControl()
    {
        Dock = DockStyle.Fill;
        AutoScaleMode = AutoScaleMode.Font;
        var layout = Column();
        layout.Padding = new Padding(8);
        Controls.Add(layout);

        BuildSources();
        AddRow(layout, _sourceGroup, new RowStyle(SizeType.Percent, 62));

        var destinationGroup = new GroupBox { Text = "Destination folder", Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(8) };
        destinationGroup.Controls.Add(PathRow(_destination, _destinationBrowse));
        AddRow(layout, destinationGroup);

        var packageGroup = new GroupBox { Text = "Packaging", Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(8) };
        var package = Column();
        packageGroup.Controls.Add(package);
        AddRow(package, _archive);
        _archiveOptions = BuildArchiveOptions();
        AddRow(package, _archiveOptions);
        AddRow(layout, packageGroup);

        var actions = Flow();
        actions.Controls.AddRange([_start, _pause, _newJob, _connections]);
        AddRow(layout, actions);
        _status.MinimumSize = new Size(0, Font.Height + 6);
        AddRow(layout, _status);
        AddRow(layout, _progress);
        AddRow(layout, _activity, new RowStyle(SizeType.Percent, 38));

        _archive.CheckedChanged += (_, _) => UpdateControls();
        _destinationBrowse.Click += (_, _) => BrowseFolder(_destination, "Select the destination folder");
        _workBrowse.Click += (_, _) => BrowseFolder(_workFolder, "Select the 7-Zip working folder");
        _destination.TextChanged += (_, _) => UpdateControls();
        _start.Click += StartClick;
        _pause.Click += (_, _) => PauseTransfer();
        _newJob.Click += NewJobClick;
        _connections.Click += (_, _) => ConfigureConnections(force: true);
        _status.Text = "Add source files or folders and choose a destination.";
        UpdateControls();
    }

    internal void StylePrimaryAction() => WorkspaceTheme.StyleButton(_start, primary: true);

    internal void OnTabActivated()
    {
        if (_loaded)
            return;
        _loaded = true;
        try
        {
            _job = FileCopyJournal.Load();
            if (_job is null)
                return;
            _complete = FileCopyJournal.IsComplete(_job);
            _sources.Items.AddRange(_job.Sources);
            _destination.Text = _job.Destination.ToString();
            if (_job.Archive is { } archive)
            {
                _archive.Checked = true;
                _archiveName.Text = archive.Name;
                _volume.Value = archive.VolumeMiB;
                _workFolder.Text = archive.WorkFolder == FileCopyJournal.Folder ? string.Empty : archive.WorkFolder;
            }
            ShowStatus(_complete ? "The last job completed." : "A saved job is ready to resume.", _complete ? 100 : 0);
        }
        catch (Exception ex) when (FileCopyService.IsOperationError(ex))
        {
            ShowError(ex.Message);
        }
        finally
        {
            UpdateControls();
        }
    }

    internal void AddFromFileSearch(string path)
    {
        OnTabActivated();
        if (_working || _job is not null)
        {
            ShowError("Choose New Job before adding more sources.");
            return;
        }
        AddSources([path]);
    }

    internal void PauseTransfer()
    {
        if (_cancellation is null || _cancellation.IsCancellationRequested)
            return;
        _cancellation.Cancel();
        _pause.Enabled = false;
        ShowStatus("Pausing the job…");
    }

    private void BuildSources()
    {
        var section = Column();
        _sourceGroup.Controls.Add(section);
        var addPath = MakeButton("Add Path");
        addPath.Click += (_, _) => AddTypedSource();
        _sourceEntry.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter)
                return;
            e.SuppressKeyPress = true;
            AddTypedSource();
        };
        AddRow(section, PathRow(_sourceEntry, addPath));

        var sourceActions = Flow();
        var addFiles = MakeButton("Add Files…");
        var addFolders = MakeButton("Add Folders…");
        var remove = MakeButton("Remove Selected");
        remove.Enabled = false;
        addFiles.Click += (_, _) => BrowseSources(folders: false);
        addFolders.Click += (_, _) => BrowseSources(folders: true);
        remove.Click += (_, _) =>
        {
            foreach (int index in _sources.SelectedIndices.Cast<int>().Reverse().ToArray())
                _sources.Items.RemoveAt(index);
            UpdateControls();
        };
        _sources.SelectedIndexChanged += (_, _) => remove.Enabled = _sources.SelectedIndices.Count != 0;
        sourceActions.Controls.AddRange([addFiles, addFolders, remove]);
        AddRow(section, sourceActions);
        AddRow(section, _sources, new RowStyle(SizeType.Percent, 100));
    }

    private TableLayoutPanel BuildArchiveOptions()
    {
        var options = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 2 };
        options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        options.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        options.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        options.Controls.Add(FieldLabel("Archive name"), 0, 0);
        options.Controls.Add(_archiveName, 1, 0);
        options.Controls.Add(FieldLabel("Volume size in MiB (0 = single file)"), 2, 0);
        options.Controls.Add(_volume, 3, 0);
        options.Controls.Add(FieldLabel("Working folder"), 0, 1);
        options.Controls.Add(_workFolder, 1, 1);
        options.SetColumnSpan(_workFolder, 2);
        options.Controls.Add(_workBrowse, 3, 1);
        return options;
    }

    private void AddTypedSource()
    {
        if (AddSources([_sourceEntry.Text]))
            _sourceEntry.Clear();
    }

    private bool AddSources(IEnumerable<string> paths)
    {
        try
        {
            foreach (CopyLocation source in paths.Select(CopyLocation.Parse).ToArray())
            {
                if (!_sources.Items.Cast<CopyLocation>().Any(existing => existing.Contains(source) && source.Contains(existing)))
                    _sources.Items.Add(source);
            }
            UpdateControls();
            return true;
        }
        catch (Exception ex) when (FileCopyService.IsOperationError(ex))
        {
            ShowError(ex.Message);
            return false;
        }
    }

    private void BrowseSources(bool folders)
    {
        if (folders)
        {
            using var dialog = new FolderBrowserDialog { Description = "Select source folders", UseDescriptionForTitle = true, Multiselect = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                AddSources(dialog.SelectedPaths);
        }
        else
        {
            using var dialog = new OpenFileDialog { Title = "Select source files", Multiselect = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                AddSources(dialog.FileNames);
        }
    }

    private void BrowseFolder(TextBox field, string title)
    {
        using var dialog = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true };
        if (Path.IsPathFullyQualified(field.Text) && Directory.Exists(field.Text))
            dialog.SelectedPath = field.Text;
        if (dialog.ShowDialog(this) == DialogResult.OK)
            field.Text = dialog.SelectedPath;
    }

    private bool ConfigureConnections(bool force, FileCopyJob? job = null)
    {
        job ??= _job;
        try
        {
            IEnumerable<CopyLocation> locations = job switch
            {
                { Archive: not null } when File.Exists(FileCopyJournal.CopyPlan(job)) => [job.Destination],
                not null => job.Sources.Append(job.Destination),
                _ => _sources.Items.Cast<CopyLocation>()
            };
            if (job is null && !string.IsNullOrWhiteSpace(_destination.Text))
                locations = locations.Append(CopyLocation.Parse(_destination.Text));
            CopyServer[] servers = locations.Select(location => location.Server).OfType<CopyServer>().Distinct().ToArray();
            if (force && servers.Length == 0)
                ShowStatus("Add an FTP, FTPS, or SFTP path to configure its connection.", 0);

            foreach (CopyServer server in servers)
            {
                bool configured = _credentials.TryGetValue(server, out CopyCredentials? previous);
                if (configured && !force)
                    continue;
                using var dialog = new CopyConnectionDialog(server, previous);
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Credentials is not { } credentials)
                    return false;
                _credentials[server] = credentials;
            }
            return true;
        }
        catch (Exception ex) when (FileCopyService.IsOperationError(ex))
        {
            ShowError(ex.Message);
            return false;
        }
    }

    private FileCopyJob CreateJob()
    {
        CopyArchive? archive = null;
        if (_archive.Checked)
        {
            string name = _archiveName.Text.Trim();
            if (name.Length == 0)
                throw new ArgumentException("Enter a name for the archive.");
            if (!name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                name += ".7z";
            CopyLocation work = CopyLocation.Parse(string.IsNullOrWhiteSpace(_workFolder.Text) ? FileCopyJournal.Folder : _workFolder.Text);
            if (work.Server is not null)
                throw new ArgumentException("Choose a local working folder for 7-Zip.");
            archive = new(name, (int)_volume.Value, work.Path);
        }
        var job = new FileCopyJob(Guid.NewGuid(), _sources.Items.Cast<CopyLocation>().ToArray(), CopyLocation.Parse(_destination.Text), archive);
        FileCopyService.Validate(job);
        return job;
    }

    private async void StartClick(object? sender, EventArgs e)
    {
        if (_working)
            return;
        FileCopyJob job;
        try
        {
            job = _job ?? CreateJob();
        }
        catch (Exception ex) when (FileCopyService.IsOperationError(ex))
        {
            ShowError(ex.Message);
            return;
        }
        if (!ConfigureConnections(force: false, job))
            return;
        PendingTransfer = RunTransferAsync(job);
        await PendingTransfer;
    }

    private async Task RunTransferAsync(FileCopyJob job)
    {
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _working = true;
        UpdateControls();
        ShowStatus("Preparing the job…");
        var progress = new Progress<FileCopyProgress>(update =>
        {
            if (update.Log)
                Log(update.Text);
            else if (!cancellation.IsCancellationRequested)
                ShowStatus(update.Text, update.Percent);
        });
        var credentials = new Dictionary<CopyServer, CopyCredentials>(_credentials);

        try
        {
            _complete = await Task.Run(() => FileCopyService.RunAsync(job, credentials, progress, cancellation.Token));
            if (_complete)
                ShowStatus("Job complete.", 100);
            else
                ShowStatus("Items are pending. See the activity below, then choose Resume.", _progress.Value);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ShowStatus("Job paused. Choose Resume to continue.", _progress.Value);
        }
        catch (Exception ex) when (FileCopyService.IsOperationError(ex))
        {
            ShowError(ex.Message);
        }
        finally
        {
            _cancellation = null;
            _working = false;
            try
            {
                if (FileCopyJournal.Load()?.Id == job.Id)
                    _job = job;
            }
            catch (Exception ex) when (FileCopyService.IsOperationError(ex))
            {
                ShowError(ex.Message);
            }
            UpdateControls();
        }
    }

    private async void NewJobClick(object? sender, EventArgs e)
    {
        if (_job is not { } saved || _working)
            return;
        if (!_complete && MessageBox.Show(this,
            "Discard the saved progress and any temporary 7-Zip files for this job? Files already copied and partial destination files will stay in place.",
            "New File Copy Job", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        PendingTransfer = ResetJobAsync(saved);
        await PendingTransfer;
    }

    private async Task ResetJobAsync(FileCopyJob saved)
    {
        _working = true;
        UpdateControls();
        try
        {
            await Task.Run(() => FileCopyJournal.Forget(saved));
            _job = null;
            _complete = false;
            _activity.Clear();
            ShowStatus("Edit the sources and destination for the new job.", 0);
        }
        catch (Exception ex) when (FileCopyService.IsOperationError(ex))
        {
            ShowError(ex.Message);
        }
        finally
        {
            _working = false;
            UpdateControls();
        }
    }

    private void UpdateControls()
    {
        bool editable = !_working && _job is null;
        _sourceGroup.Enabled = editable;
        _destination.Enabled = _destinationBrowse.Enabled = _archive.Enabled = editable;
        _archiveOptions.Enabled = editable && _archive.Checked;
        _start.Text = _job is not null && !_complete ? "Resume" : "Start Copy";
        _start.Enabled = !_working && !_complete && (_job is not null || (_sources.Items.Count != 0 && _destination.Text.Trim().Length != 0));
        _pause.Enabled = _cancellation is { IsCancellationRequested: false };
        _newJob.Enabled = !_working && _job is not null;
        _connections.Enabled = !_working && !_complete;
    }

    private void ShowStatus(string text, int? percent = null)
    {
        _status.Text = text;
        _progress.Style = percent is null ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        if (percent is int value)
            _progress.Value = value;
    }

    private void ShowError(string message)
    {
        ShowStatus(message, _progress.Value);
        Log(message);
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
    }

    private static Button MakeButton(string text) => new() { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(72, 26) };

    private static Label FieldLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    private static TableLayoutPanel Column() => new() { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 1 };

    private static FlowLayoutPanel Flow() => new() { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty };

    private static void AddRow(TableLayoutPanel layout, Control control, RowStyle? style = null)
    {
        int row = layout.RowCount++;
        layout.RowStyles.Add(style ?? new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(control, 0, row);
    }

    private static TableLayoutPanel PathRow(TextBox field, Button button)
    {
        var row = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        field.Dock = DockStyle.None;
        row.Controls.Add(field, 0, 0);
        row.Controls.Add(button, 1, 0);
        return row;
    }
}
