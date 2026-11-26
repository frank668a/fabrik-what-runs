using System.Diagnostics;

namespace WhatRuns;

internal sealed class MainWindow : Form
{
    private readonly EventWaitHandle _showWindowSignal;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 5000 };
    private readonly NotifyIcon _notification;
    private readonly ContextMenuStrip _notificationMenu = new();
    private readonly ToolStripMenuItem _cancelWatchMenu = new("Cancel File Notification") { Enabled = false };
    private RegisteredWaitHandle? _showWindowRegistration;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _processTab = new("Processes");
    private readonly TabPage _fileTab = new("Find File Users");
    private readonly TextBox _processFilter = new() { Width = 250, PlaceholderText = "Filter by name, PID, or path" };
    private readonly TextBox _filePath = new() { Dock = DockStyle.Fill, PlaceholderText = "Enter or drop a local file path" };
    private readonly DataGridView _processGrid = Grid(("Process", 23), ("PID", 10), ("Session", 10), ("Executable path", 57));
    private readonly DataGridView _openFilesGrid = Grid(("Open local files", 100));
    private readonly DataGridView _fileUsersGrid = Grid(("Process or service", 27), ("PID", 10), ("Executable path", 63));
    private readonly Label _processStatus = StatusLabel();
    private readonly Label _processActionStatus = StatusLabel();
    private readonly Label _inspectionStatus = StatusLabel();
    private readonly Label _fileStatus = StatusLabel();
    private readonly Label _sharingStatus = StatusLabel();
    private readonly Label _watchStatus = StatusLabel();
    private readonly Button _inspectButton = Command("View Open Files");
    private readonly Button _cancelInspectionButton = Command("Cancel Inspection");
    private readonly Button _processCloseButton = Command("Close Application");
    private readonly Button _processForceButton = Command("Force Stop");
    private readonly Button _fileCloseButton = Command("Close Application");
    private readonly Button _fileForceButton = Command("Force Stop");
    private readonly Button _watchButton = Command("Notify Me When Available");
    private readonly Button _cancelWatchButton = Command("Cancel Notification");
    private readonly Button _probeButton = Command("Check Sharing Conflict");
    private readonly Button _findButton = Command("Find");
    private List<ProcessEntry> _processes = [];
    private CancellationTokenSource? _inspection;
    private ProcessIdentity? _openFilesOwner;
    private CancellationTokenSource? _watch;
    private int _searchVersion;
    private int _probeVersion;
    private Task? _refreshTask;
    private bool _stopping;
    private bool _changingProcessRows;
    private bool _exiting;

    internal MainWindow(EventWaitHandle showWindowSignal)
    {
        _showWindowSignal = showWindowSignal;
        Text = Program.ProductName;
        Icon = SystemIcons.Application;
        MinimumSize = new(800, 590);
        Size = new(1080, 740);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        AllowDrop = true;
        _filePath.AllowDrop = true;
        DragEnter += AcceptFileDrop;
        DragDrop += FindDroppedFile;
        _filePath.DragEnter += AcceptFileDrop;
        _filePath.DragDrop += FindDroppedFile;

        _notificationMenu.Items.Add("Open", null, (_, _) => RestoreWindow());
        _notificationMenu.Items.Add(_cancelWatchMenu);
        _notificationMenu.Items.Add(new ToolStripSeparator());
        _notificationMenu.Items.Add("Exit", null, (_, _) => ExitApplication());
        _cancelWatchMenu.Click += (_, _) => _watch?.Cancel();
        _notification = new()
        {
            Text = Program.ProductName,
            Icon = Icon,
            Visible = true,
            ContextMenuStrip = _notificationMenu
        };
        _notification.DoubleClick += (_, _) => RestoreWindow();

        _processTab.Controls.Add(BuildProcessPane());
        _fileTab.Controls.Add(BuildFilePane());
        _tabs.TabPages.AddRange([_processTab, _fileTab]);
        Controls.Add(_tabs);

        _processFilter.TextChanged += (_, _) => RenderProcessRows();
        _processGrid.SelectionChanged += (_, _) =>
        {
            if (!_changingProcessRows)
                ProcessSelectionChanged();
        };
        _fileUsersGrid.SelectionChanged += (_, _) => UpdateActions();
        _openFilesGrid.CellDoubleClick += async (_, eventArgs) =>
        {
            if (eventArgs.RowIndex >= 0)
                await FindOpenFileAsync();
        };
        _fileUsersGrid.CellDoubleClick += (_, eventArgs) =>
        {
            if (eventArgs.RowIndex >= 0)
                NavigateToProcess();
        };
        _filePath.TextChanged += (_, _) =>
        {
            _searchVersion++;
            _probeVersion++;
            _fileUsersGrid.Rows.Clear();
            _fileStatus.Text = "";
            _sharingStatus.Text = "";
            UpdateActions();
        };
        _filePath.KeyDown += async (_, eventArgs) =>
        {
            if (eventArgs.KeyCode != Keys.Enter)
                return;
            eventArgs.SuppressKeyPress = true;
            await FindFileUsersAsync();
        };
        _refreshTimer.Tick += async (_, _) => await RefreshProcessesAsync();
        UpdateActions();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _showWindowRegistration = ThreadPool.RegisterWaitForSingleObject(_showWindowSignal, (_, _) =>
        {
            if (!IsHandleCreated)
                return;
            try { BeginInvoke(RestoreWindow); }
            catch (InvalidOperationException) { /* The window was disposed before receiving the request. */ }
        }, null, Timeout.Infinite, false);
        _refreshTimer.Start();
        _ = RefreshProcessesAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            _refreshTimer.Stop();
            Hide();
        }
        else
        {
            _exiting = true;
            _inspection?.Cancel();
            _watch?.Cancel();
            _notification.Visible = false;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showWindowRegistration?.Unregister(null);
            _refreshTimer.Dispose();
            _notification.Dispose();
            _notificationMenu.Dispose();
        }
        base.Dispose(disposing);
    }

    private TableLayoutPanel BuildProcessPane()
    {
        TableLayoutPanel pane = Pane();
        Button refresh = Command("Refresh");
        refresh.Click += async (_, _) => await RefreshProcessesAsync();
        _inspectButton.Click += async (_, _) => await InspectProcessAsync();
        _cancelInspectionButton.Click += (_, _) => _inspection?.Cancel();
        _processCloseButton.Click += async (_, _) => await StopAsync(SelectedProcess, false, _processActionStatus);
        _processForceButton.Click += async (_, _) => await StopAsync(SelectedProcess, true, _processActionStatus);
        Button findOpenFile = Command("Find File Users");
        findOpenFile.Click += async (_, _) => await FindOpenFileAsync();

        AddRow(pane, Toolbar(_processFilter, refresh));
        AddRow(pane, _processGrid, 56);
        AddRow(pane, Toolbar(_inspectButton, _cancelInspectionButton, _processCloseButton, _processForceButton,
            PathCommand("Copy Path", () => SelectedProcess?.Path, false),
            PathCommand("Show in File Explorer", () => SelectedProcess?.Path, true)));
        AddRow(pane, _processStatus);
        AddRow(pane, _processActionStatus);
        AddRow(pane, _inspectionStatus);
        AddRow(pane, _openFilesGrid, 44);
        AddRow(pane, Toolbar(findOpenFile,
            PathCommand("Copy Path", () => SelectedOpenFile, false),
            PathCommand("Show in File Explorer", () => SelectedOpenFile, true)));
        return pane;
    }

    private TableLayoutPanel BuildFilePane()
    {
        TableLayoutPanel pane = Pane();
        Button browse = Command("Browse...");
        browse.Click += async (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = "Choose a File", Filter = "All files (*.*)|*.*" };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _filePath.Text = dialog.FileName;
                await FindFileUsersAsync();
            }
        };
        _findButton.Click += async (_, _) => await FindFileUsersAsync();
        _probeButton.Click += async (_, _) => await CheckSharingAsync();
        _watchButton.Click += async (_, _) => await WatchFileAsync();
        _cancelWatchButton.Click += (_, _) => _watch?.Cancel();
        _fileCloseButton.Click += async (_, _) => await StopAsync(SelectedFileUser?.Process, false, _fileStatus);
        _fileForceButton.Click += async (_, _) => await StopAsync(SelectedFileUser?.Process, true, _fileStatus);
        Button viewProcess = Command("View Process");
        viewProcess.Click += (_, _) => NavigateToProcess();
        var picker = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3 };
        picker.ColumnStyles.Add(new(SizeType.Percent, 100));
        picker.ColumnStyles.Add(new(SizeType.AutoSize));
        picker.ColumnStyles.Add(new(SizeType.AutoSize));
        picker.Controls.Add(_filePath, 0, 0);
        picker.Controls.Add(browse, 1, 0);
        picker.Controls.Add(_findButton, 2, 0);

        AddRow(pane, picker);
        AddRow(pane, Toolbar(_probeButton, _watchButton, _cancelWatchButton,
            PathCommand("Copy Path", SelectedSearchPath, false),
            PathCommand("Show in File Explorer", SelectedSearchPath, true)));
        AddRow(pane, _sharingStatus);
        AddRow(pane, _watchStatus);
        AddRow(pane, _fileUsersGrid, 100);
        AddRow(pane, Toolbar(viewProcess, _fileCloseButton, _fileForceButton));
        AddRow(pane, _fileStatus);
        return pane;
    }

    private ProcessEntry? SelectedProcess => _processGrid.SelectedRows.Count == 1
        ? _processGrid.SelectedRows[0].Tag as ProcessEntry : null;

    private string? SelectedOpenFile => _openFilesGrid.SelectedRows.Count == 1
        ? _openFilesGrid.SelectedRows[0].Tag as string : null;

    private FileUserRow? SelectedFileUser => _fileUsersGrid.SelectedRows.Count == 1
        ? _fileUsersGrid.SelectedRows[0].Tag as FileUserRow : null;

    private async Task RefreshProcessesAsync()
    {
        if (_exiting)
            return;
        if (_refreshTask is { } pending)
        {
            await pending;
            return;
        }
        _refreshTask = CaptureProcessesAsync();
        try { await _refreshTask; }
        finally { _refreshTask = null; }
    }

    private async Task CaptureProcessesAsync()
    {
        try
        {
            List<ProcessEntry> entries = await Task.Run(ProcessCatalog.Capture);
            if (!_exiting)
            {
                _processes = entries;
                RenderProcessRows();
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            if (!_exiting)
                _processStatus.Text = "Windows could not list processes.";
        }
    }

    private void RenderProcessRows(ProcessIdentity? select = null)
    {
        ProcessIdentity? previous = select ?? SelectedProcess?.Identity;
        int? previousPid = select?.Id ?? SelectedProcess?.Id;
        int scrollIndex = _processGrid.FirstDisplayedScrollingRowIndex;
        string filter = _processFilter.Text.Trim();
        _changingProcessRows = true;
        _processGrid.SuspendLayout();
        try
        {
            _processGrid.Rows.Clear();
            int selectedRow = -1;
            foreach (ProcessEntry entry in _processes.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Id))
            {
                if (!entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    && !entry.Id.ToString().Contains(filter, StringComparison.Ordinal)
                    && !(entry.Path?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;

                int index = _processGrid.Rows.Add(entry.Name, entry.Id, entry.Session?.ToString() ?? "Unavailable",
                    entry.Path ?? "Unavailable");
                _processGrid.Rows[index].Tag = entry;
                if ((previous.HasValue && entry.Identity == previous)
                    || (!previous.HasValue && entry.Id == previousPid))
                    selectedRow = index;
            }

            _processGrid.ClearSelection();
            if (selectedRow >= 0)
            {
                _processGrid.CurrentCell = _processGrid.Rows[selectedRow].Cells[0];
                _processGrid.Rows[selectedRow].Selected = true;
            }
            if (select is null && scrollIndex >= 0 && scrollIndex < _processGrid.RowCount)
                _processGrid.FirstDisplayedScrollingRowIndex = scrollIndex;
        }
        finally
        {
            _processGrid.ResumeLayout();
            _changingProcessRows = false;
        }
        ProcessSelectionChanged();
    }

    private void ProcessSelectionChanged()
    {
        if (_openFilesOwner.HasValue && SelectedProcess?.Identity != _openFilesOwner)
        {
            _inspection?.Cancel();
            _openFilesOwner = null;
            _openFilesGrid.Rows.Clear();
            _inspectionStatus.Text = "";
        }
        _processStatus.Text = SelectedProcess?.StopRestriction ?? "";
        UpdateActions();
    }

    private async Task InspectProcessAsync()
    {
        if (SelectedProcess?.Identity is not { } target || _inspection is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        _inspection = cancellation;
        _openFilesOwner = target;
        _openFilesGrid.Rows.Clear();
        _inspectionStatus.Text = $"Inspecting process {target.Id}…";
        UpdateActions();
        try
        {
            OpenFilesResult result = await HandleInspection.InspectAsync(target, cancellation.Token);
            if (_exiting || _openFilesOwner != target)
                return;
            foreach (string path in result.Paths)
            {
                int row = _openFilesGrid.Rows.Add(path);
                _openFilesGrid.Rows[row].Tag = path;
            }
            _openFilesGrid.ClearSelection();
            _inspectionStatus.Text = result.Message;
        }
        catch (OperationCanceledException)
        {
            if (!_exiting && _openFilesOwner == target)
                _inspectionStatus.Text = "Inspection canceled.";
        }
        finally
        {
            _inspection = null;
            if (!_exiting)
                UpdateActions();
        }
    }

    private async Task FindOpenFileAsync()
    {
        if (SelectedOpenFile is not { } path)
            return;
        _filePath.Text = path;
        _tabs.SelectedTab = _fileTab;
        await FindFileUsersAsync();
    }

    private async Task FindFileUsersAsync()
    {
        int version = ++_searchVersion;
        ProcessIdentity? previous = SelectedFileUser?.User.Identity;
        _fileUsersGrid.Rows.Clear();
        if (!TryReadPath(_fileStatus, out string path))
            return;

        _fileStatus.Text = "Finding file users…";
        var result = await Task.Run(() =>
        {
            FileSearchResult lookup = FileUsage.FindUsers(path);
            List<ProcessEntry> processes = lookup.Users.Count > 0 ? ProcessCatalog.Capture() : [];
            return (Lookup: lookup, Processes: processes);
        });

        if (_exiting || version != _searchVersion)
            return;

        _fileStatus.Text = result.Lookup.Message;
        var activeProcesses = result.Processes.Where(entry => entry.Identity.HasValue)
            .ToDictionary(entry => entry.Identity!.Value);
        int selectedRow = -1;
        foreach (FileUser user in result.Lookup.Users.OrderBy(user => user.Identity.Id))
        {
            activeProcesses.TryGetValue(user.Identity, out ProcessEntry? process);
            string name = user.ServiceName.Length > 0 ? user.ServiceName : user.AppName;
            if (string.IsNullOrWhiteSpace(name))
                name = process?.Name ?? "Unknown";
            int row = _fileUsersGrid.Rows.Add(name, user.Identity.Id, process?.Path ?? "Unavailable");
            _fileUsersGrid.Rows[row].Tag = new FileUserRow(user, user.IsProtected ? null : process);
            if (user.Identity == previous)
                selectedRow = row;
        }
        _fileUsersGrid.ClearSelection();
        if (selectedRow >= 0)
            _fileUsersGrid.Rows[selectedRow].Selected = true;
        UpdateActions();
    }

    private async void NavigateToProcess()
    {
        if (SelectedFileUser?.User.Identity is not { } target)
            return;
        _tabs.SelectedTab = _processTab;
        await RefreshProcessesAsync();
        if (_exiting)
            return;
        _processFilter.Clear();
        RenderProcessRows(target);
        if (SelectedProcess?.Identity != target)
            _processStatus.Text = "The process exited or its identity is unavailable.";
        else
            _processGrid.Focus();
    }

    private async Task CheckSharingAsync()
    {
        int version = ++_probeVersion;
        if (!TryReadPath(_sharingStatus, out string path))
            return;
        _sharingStatus.Text = "Checking for a sharing conflict…";
        SharingCheck result = await Task.Run(() => FileUsage.CheckSharing(path));
        if (!_exiting && version == _probeVersion)
            _sharingStatus.Text = result.Message;
    }

    private async Task WatchFileAsync()
    {
        if (_watch is not null || !TryReadPath(_watchStatus, out string path))
            return;
        using var cancellation = new CancellationTokenSource();
        _watch = cancellation;
        UpdateActions();
        bool watching = false;
        string message;
        try
        {
            _watchStatus.Text = $"Checking {path}…";
            SharingCheck check = await Task.Run(() => FileUsage.CheckSharing(path));
            cancellation.Token.ThrowIfCancellationRequested();
            message = check.Message;
            if (check.State == SharingState.Conflict)
            {
                watching = true;
                _watchStatus.Text = $"Watching {path}";
                message = await WaitForConflictToClearAsync(path, cancellation.Token);
            }
        }
        catch (OperationCanceledException) { message = "File notification canceled."; }
        finally
        {
            _watch = null;
            if (!_exiting)
                UpdateActions();
        }

        if (_exiting)
            return;
        _watchStatus.Text = message;
        if (watching && !cancellation.IsCancellationRequested)
            _notification.ShowBalloonTip(5000, Program.ProductName, message, ToolTipIcon.Info);
    }

    private static async Task<string> WaitForConflictToClearAsync(string path, CancellationToken cancellation)
    {
        var elapsed = Stopwatch.StartNew();
        TimeSpan duration = TimeSpan.FromMinutes(2);
        TimeSpan interval = TimeSpan.FromSeconds(2);
        while (elapsed.Elapsed < duration)
        {
            TimeSpan remaining = duration - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
                break;
            await Task.Delay(remaining < interval ? remaining : interval, cancellation);
            if (elapsed.Elapsed >= duration)
                break;
            SharingCheck check = await Task.Run(() => FileUsage.CheckSharing(path));
            cancellation.ThrowIfCancellationRequested();
            if (check.State == SharingState.Available)
                return $"No sharing conflict detected for {path}.";
            if (check.State != SharingState.Conflict)
                return $"Stopped watching {path}. {check.Message}";
        }
        return $"Still in use when the notification expired: {path}";
    }

    private async Task StopAsync(ProcessEntry? process, bool force, Label status)
    {
        if (_stopping || process is not { CanStop: true, Identity: { } target })
            return;
        if (force && !ConfirmForceStop(process))
            return;

        _stopping = true;
        string capturedPath = _filePath.Text;
        int version = _searchVersion;
        status.Text = force ? "Stopping the process…" : "Requesting application close…";
        UpdateActions();
        try
        {
            string result = await Task.Run(() => ProcessCatalog.Stop(target, force));
            if (_exiting)
                return;
            await RefreshProcessesAsync();
            if (!_exiting && version == _searchVersion && capturedPath.Length > 0)
            {
                await FindFileUsersAsync();
                if (status == _fileStatus && !_exiting && _searchVersion == version + 1)
                    status.Text = $"{result} {_fileStatus.Text}";
            }
            if (!_exiting && (status == _processActionStatus || version == _searchVersion))
                status.Text = result;
        }
        finally
        {
            _stopping = false;
            if (!_exiting)
                UpdateActions();
        }
    }

    private bool ConfirmForceStop(ProcessEntry process)
    {
        using var dialog = new Form
        {
            Text = "Force Stop",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            MaximizeBox = false,
            MinimizeBox = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new(16)
        };
        var confirm = Command("Force Stop");
        confirm.DialogResult = DialogResult.OK;
        var cancel = Command("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        dialog.AcceptButton = cancel;
        dialog.CancelButton = cancel;
        var content = Pane();
        AddRow(content, new Label
        {
            Text = $"Stop {process.Name} (PID {process.Id})?\n\nUnsaved changes may be lost.",
            AutoSize = true,
            MaximumSize = new(470, 0)
        });
        AddRow(content, Toolbar(cancel, confirm));
        dialog.Controls.Add(content);
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    private void UpdateActions()
    {
        ProcessEntry? process = SelectedProcess;
        bool hasPath = !string.IsNullOrWhiteSpace(_filePath.Text);
        _inspectButton.Enabled = process?.Identity is not null && _inspection is null;
        _cancelInspectionButton.Enabled = _inspection is not null;
        _processCloseButton.Enabled = _processForceButton.Enabled = !_stopping && process?.CanStop == true;
        _fileCloseButton.Enabled = _fileForceButton.Enabled = !_stopping && SelectedFileUser?.Process?.CanStop == true;
        _findButton.Enabled = _probeButton.Enabled = hasPath;
        _watchButton.Enabled = hasPath && _watch is null;
        _cancelWatchButton.Enabled = _cancelWatchMenu.Enabled = _watch is not null;
    }

    private string? SelectedSearchPath() => FileUsage.TryGetLocalPath(_filePath.Text, out string path) ? path : null;

    private bool TryReadPath(Label status, out string path)
    {
        if (FileUsage.TryGetLocalPath(_filePath.Text, out path))
            return true;
        status.Text = "Enter a full path to a file on a local drive.";
        return false;
    }

    private void RestoreWindow()
    {
        if (_exiting)
            return;
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        _refreshTimer.Start();
        _ = RefreshProcessesAsync();
    }

    private void ExitApplication()
    {
        _exiting = true;
        Close();
    }

    private static void AcceptFileDrop(object? sender, DragEventArgs e) =>
        e.Effect = e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 }
            ? DragDropEffects.Copy : DragDropEffects.None;

    private async void FindDroppedFile(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
        {
            _filePath.Text = paths[0];
            _tabs.SelectedTab = _fileTab;
            await FindFileUsersAsync();
        }
    }

    private Button PathCommand(string text, Func<string?> getPath, bool reveal)
    {
        Button button = Command(text);
        button.Click += (_, _) =>
        {
            if (getPath() is not { } path)
                return;
            Label status = _tabs.SelectedTab == _fileTab ? _fileStatus : _inspectionStatus;
            try
            {
                if (reveal)
                {
                    string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    var start = new ProcessStartInfo(explorer) { Arguments = $"/select,\"{path}\"", UseShellExecute = false };
                    using Process? process = Process.Start(start);
                }
                else
                    Clipboard.SetText(path);
            }
            catch (System.ComponentModel.Win32Exception) { status.Text = "Could not open File Explorer."; }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = "Could not copy to the clipboard."; }
        };
        return button;
    }

    private static DataGridView Grid(params (string Title, float Width)[] columns)
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.Fixed3D,
            RowHeadersVisible = false,
            ReadOnly = true,
            MultiSelect = false,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        foreach ((string title, float width) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = title, FillWeight = width,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        return grid;
    }

    private static TableLayoutPanel Pane()
    {
        var pane = new TableLayoutPanel { ColumnCount = 1, Dock = DockStyle.Fill, AutoSize = true, Padding = new(8) };
        pane.ColumnStyles.Add(new(SizeType.Percent, 100));
        return pane;
    }

    private static void AddRow(TableLayoutPanel pane, Control control, float percentage = 0)
    {
        int row = pane.RowCount++;
        pane.RowStyles.Add(percentage == 0 ? new(SizeType.AutoSize) : new(SizeType.Percent, percentage));
        pane.Controls.Add(control, 0, row);
    }

    private static FlowLayoutPanel Toolbar(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private static Label StatusLabel() => new()
    {
        AutoSize = true,
        Dock = DockStyle.Fill,
        ForeColor = SystemColors.GrayText,
        Margin = new(4, 3, 4, 3)
    };

    private static Button Command(string text) => new() { Text = text, AutoSize = true, Padding = new(4, 1, 4, 1) };

    private sealed record FileUserRow(FileUser User, ProcessEntry? Process);
}
