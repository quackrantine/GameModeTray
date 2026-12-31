namespace GameModeTray;

/// <summary>
/// Scan dialog used to configure a mode. "Running now" lists user programs with RAM / VRAM / GPU usage and
/// says which ones are actually in the way for this mode; "Installed apps" lists installed programs.
/// Tick several at once: ticked running apps end up closed in this mode, ticked installed apps are added to it.
/// </summary>
public sealed class PickerForm : Form
{
    private readonly Config _config;
    private readonly GameMode _mode;
    private readonly Icon _icon;
    private readonly List<InstalledApp> _installed = new();

    private readonly RadioButton _rbRunning = new();
    private readonly RadioButton _rbInstalled = new();
    private readonly Label _lblSummary = new();
    private readonly ListView _lv = new();
    private readonly Button _btnApply = new();
    private readonly Button _btnCancel = new();

    public PickerForm(Config config, GameMode mode, Icon icon)
    {
        _config = config;
        _mode = mode;
        _icon = icon;

        Text = $"Apps for {mode.Name} mode";
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(880, 530);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        TopMost = true;
        Icon = _icon;

        _rbRunning.Text = "Running now";
        _rbRunning.AutoSize = true;
        _rbRunning.Location = new Point(14, 12);
        _rbRunning.Checked = true;
        Controls.Add(_rbRunning);

        _rbInstalled.Text = "Installed apps";
        _rbInstalled.AutoSize = true;
        _rbInstalled.Location = new Point(140, 12);
        Controls.Add(_rbInstalled);

        _lblSummary.AutoSize = true;
        _lblSummary.MaximumSize = new Size(852, 0);
        _lblSummary.Location = new Point(14, 42);
        Controls.Add(_lblSummary);

        _lv.Location = new Point(14, 112);
        _lv.Size = new Size(852, 366);
        _lv.View = View.Details;
        _lv.CheckBoxes = true;
        _lv.FullRowSelect = true;
        _lv.MultiSelect = true;
        _lv.HideSelection = false;
        _lv.ShowItemToolTips = true;
        Controls.Add(_lv);

        _btnApply.Text = "Apply";
        _btnApply.Size = new Size(84, 30);
        _btnApply.Location = new Point(690, 488);
        _btnApply.Click += (_, _) => Apply();
        Controls.Add(_btnApply);

        _btnCancel.Text = "Cancel";
        _btnCancel.Size = new Size(84, 30);
        _btnCancel.Location = new Point(782, 488);
        _btnCancel.DialogResult = DialogResult.Cancel;
        Controls.Add(_btnCancel);
        AcceptButton = _btnApply;
        CancelButton = _btnCancel;

        _rbRunning.CheckedChanged += (_, _) => { if (_rbRunning.Checked) LoadRunning(); };
        _rbInstalled.CheckedChanged += (_, _) => { if (_rbInstalled.Checked) LoadInstalled(); };
        _lv.ItemActivate += (_, _) => { if (_lv.FocusedItem != null) _lv.FocusedItem.Checked = !_lv.FocusedItem.Checked; };

        LoadRunning();
    }

    // ------------------------------------------------------------- running now

    private void LoadRunning()
    {
        _lv.Columns.Clear();
        _lv.Columns.Add("App", 200);
        _lv.Columns.Add("RAM", 80, HorizontalAlignment.Right);
        _lv.Columns.Add("VRAM", 80, HorizontalAlignment.Right);
        _lv.Columns.Add("GPU", 66, HorizontalAlignment.Right);
        _lv.Columns.Add("Status for " + _mode.Name, 400);
        _lv.Tag = "running";
        _lv.Items.Clear();
        _lblSummary.Text = "Scanning running apps... (also reading GPU counters, about a second)";
        Refresh();

        ScanReport report;
        Cursor = Cursors.WaitCursor;
        try
        {
            report = RunningAppsScanner.Scan(_config, _mode.Id);
        }
        finally
        {
            Cursor = Cursors.Default;
        }

        _lblSummary.Text = report.Summary;
        _lv.BeginUpdate();
        try
        {
            foreach (var app in report.Apps)
            {
                var item = new ListViewItem(app.DisplayName) { Tag = app, Checked = app.Rule != null && app.Rule.ClosesIn(_mode.Id) };
                item.SubItems.Add(RunningAppsScanner.FormatMb(app.RamBytes));
                item.SubItems.Add(report.GpuAvailable ? RunningAppsScanner.FormatMb(app.GpuDedicatedBytes) : "n/a");
                item.SubItems.Add(report.GpuAvailable ? $"{app.GpuPercent:0.0}%" : "n/a");
                item.SubItems.Add(app.Status);
                if (app.InTheWay) item.ForeColor = Color.FromArgb(180, 30, 30);
                item.ToolTipText = app.ExePath + Environment.NewLine + app.Details;
                _lv.Items.Add(item);
            }
            if (report.Apps.Count == 0)
                _lv.Items.Add(new ListViewItem("No user programs are running right now.") { ForeColor = SystemColors.GrayText });
        }
        finally
        {
            _lv.EndUpdate();
        }
    }

    // ----------------------------------------------------------- installed apps

    private void LoadInstalled()
    {
        _lv.Columns.Clear();
        _lv.Columns.Add("App", 300);
        _lv.Columns.Add("Path", 520);
        _lv.Tag = "installed";
        _lv.Items.Clear();

        if (_installed.Count == 0)
        {
            _lblSummary.Text = "Scanning installed programs...";
            Refresh();
            Cursor = Cursors.WaitCursor;
            try
            {
                _installed.AddRange(InstalledApps.Scan());
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        // Hide programs that already have a rule (they show up in the Running view) and duplicates by process name.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in _config.Apps) foreach (var n in rule.ProcessNames) known.Add(n);

        _lv.BeginUpdate();
        try
        {
            foreach (var app in _installed)
            {
                string proc = Path.GetFileNameWithoutExtension(app.ExePath);
                if (known.Contains(proc)) continue;
                known.Add(proc);
                var item = new ListViewItem(app.Name) { Tag = app };
                item.SubItems.Add(app.ExePath);
                item.ToolTipText = app.ExePath;
                _lv.Items.Add(item);
            }
            if (_lv.Items.Count == 0)
                _lv.Items.Add(new ListViewItem("No new installed programs were found. Use 'Add .exe...' in the main window for anything missing.") { ForeColor = SystemColors.GrayText });
        }
        finally
        {
            _lv.EndUpdate();
        }

        _lblSummary.Text = $"{_lv.Items.Count} installed program{(_lv.Items.Count == 1 ? "" : "s")} to choose from (programs already in your list are hidden). " +
                           $"Tick the ones {_mode.Name} should close, then click Apply.";
    }

    // ------------------------------------------------------------------ apply

    private void Apply()
    {
        if ((_lv.Tag as string) == "installed")
        {
            foreach (ListViewItem item in _lv.Items)
            {
                if (!item.Checked || item.Tag is not InstalledApp app) continue;
                string proc = Path.GetFileNameWithoutExtension(app.ExePath);
                if (_config.Apps.Any(r => r.ProcessNames.Contains(proc, StringComparer.OrdinalIgnoreCase))) continue;

                var rule = RuleFactory.CreateRuleForExe(app.ExePath, app.Name);
                rule.CloseInModes.Add(_mode.Id);
                _config.Apps.Add(rule);
            }
        }
        else
        {
            foreach (ListViewItem item in _lv.Items)
            {
                if (item.Tag is not ScannedApp app) continue;
                var rule = _config.Apps.FirstOrDefault(r => r.ProcessNames.Contains(app.Name, StringComparer.OrdinalIgnoreCase));
                bool closesNow = rule != null && rule.ClosesIn(_mode.Id);

                if (item.Checked)
                {
                    if (rule == null)
                    {
                        rule = RuleFactory.CreateRuleForExe(app.ExePath, app.DisplayName);
                        rule.CloseInModes.Add(_mode.Id);
                        _config.Apps.Add(rule);
                    }
                    else if (!closesNow)
                    {
                        rule.CloseInModes.Add(_mode.Id);
                    }
                }
                else if (rule != null && closesNow)
                {
                    rule.CloseInModes.RemoveAll(id => id.Equals(_mode.Id, StringComparison.OrdinalIgnoreCase));
                }
            }
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
