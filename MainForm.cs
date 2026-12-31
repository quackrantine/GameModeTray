namespace GameModeTray;

/// <summary>
/// Barebones settings window: pick a mode, tick the apps it closes, add apps from a scan of what is running /
/// installed, and set the few global options. No tabs, no wizards, no styling.
/// </summary>
public sealed class MainForm : Form
{
    private readonly ConfigStore _store;
    private readonly Config _config;
    private readonly string _activeModeId;
    private readonly Icon _formIcon;
    private readonly List<PowerPlanInfo> _plans;

    private readonly ComboBox _cmbModes = new();
    private readonly Button _btnNew = new();
    private readonly Button _btnRename = new();
    private readonly Button _btnDelete = new();
    private readonly CheckBox _cbTrim = new();
    private readonly ComboBox _cmbPlan = new();
    private readonly ListView _lv = new();
    private readonly Button _btnAdd = new();
    private readonly Button _btnBrowse = new();
    private readonly Button _btnEdit = new();
    private readonly Button _btnRemove = new();
    private readonly ComboBox _cmbDefault = new();
    private readonly ComboBox _cmbDefaultPlan = new();
    private readonly CheckBox _cbAuto = new();
    private readonly CheckBox _cbNotify = new();
    private readonly CheckBox _cbTurbo = new();
    private readonly Button _btnOk = new();
    private readonly Button _btnCancel = new();
    private bool _loading;

    public Config ResultConfig => _config;

    private sealed record PlanChoice(string Label, string Guid, string Name)
    {
        public override string ToString() => Label;
    }

    public MainForm(Config config, ConfigStore store, string activeModeId)
    {
        _store = store;
        _config = store.CloneConfig(config);
        ConfigStore.Normalize(_config);
        _activeModeId = activeModeId;
        _formIcon = IconFactory.CreateWorkIcon();
        _plans = PowerPlan.List();

        Text = "GameModeTray Settings";
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(820, 622);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        TopMost = true;
        Icon = _formIcon;

        // ---- row 1: mode picker
        Controls.Add(MakeLabel("Mode:", 14, 16));
        _cmbModes.Location = new Point(60, 12);
        _cmbModes.Size = new Size(240, 25);
        _cmbModes.DropDownList();
        Controls.Add(_cmbModes);
        SetupButton(_btnNew, "New...", 310, 10, 70);
        SetupButton(_btnRename, "Rename", 386, 10, 80);
        SetupButton(_btnDelete, "Delete", 472, 10, 70);
        Controls.AddRange(new Control[] { _btnNew, _btnRename, _btnDelete });

        // ---- row 2: per-mode cleanup options
        _cbTrim.Text = "Trim background memory in this mode";
        _cbTrim.AutoSize = true;
        _cbTrim.Location = new Point(14, 50);
        Controls.Add(_cbTrim);
        Controls.Add(MakeLabel("Power plan:", 246, 50));
        _cmbPlan.Location = new Point(330, 46);
        _cmbPlan.Size = new Size(300, 25);
        _cmbPlan.DropDownList();
        Controls.Add(_cmbPlan);

        // ---- app matrix: checkbox = "this mode closes it"
        _lv.Location = new Point(14, 80);
        _lv.Size = new Size(792, 330);
        _lv.View = View.Details;
        _lv.CheckBoxes = true;
        _lv.FullRowSelect = true;
        _lv.MultiSelect = false;
        _lv.HideSelection = false;
        _lv.Columns.Add("App", 175);
        _lv.Columns.Add("Right now", 78);
        _lv.Columns.Add("How it closes", 190);
        _lv.Columns.Add("Reopens from", 349);
        Controls.Add(_lv);

        // ---- list buttons
        SetupButton(_btnAdd, "Add apps...", 14, 418, 100);
        SetupButton(_btnBrowse, "Add .exe...", 122, 418, 90);
        SetupButton(_btnEdit, "Edit...", 220, 418, 70);
        SetupButton(_btnRemove, "Remove", 298, 418, 76);
        Controls.AddRange(new Control[] { _btnAdd, _btnBrowse, _btnEdit, _btnRemove });

        // ---- global options
        Controls.Add(MakeLabel("Left-click from Work goes to:", 14, 464));
        _cmbDefault.Location = new Point(196, 460);
        _cmbDefault.Size = new Size(170, 25);
        _cmbDefault.DropDownList();
        Controls.Add(_cmbDefault);
        Controls.Add(MakeLabel("Default power plan:", 388, 464));
        _cmbDefaultPlan.Location = new Point(532, 460);
        _cmbDefaultPlan.Size = new Size(274, 25);
        _cmbDefaultPlan.DropDownList();
        Controls.Add(_cmbDefaultPlan);

        _cbAuto.Text = "Start with Windows";
        _cbAuto.AutoSize = true;
        _cbAuto.Location = new Point(14, 498);
        _cbAuto.Checked = _config.StartWithWindows;
        Controls.Add(_cbAuto);
        _cbNotify.Text = "Show a notification when switching";
        _cbNotify.AutoSize = true;
        _cbNotify.Location = new Point(190, 498);
        _cbNotify.Checked = _config.ShowNotifications;
        Controls.Add(_cbNotify);

        _cbTurbo.Text = "Turbo mode: live background VRAM polling (polls nvidia-smi every 8 s; leave off if gaming stutters)";
        _cbTurbo.AutoSize = true;
        _cbTurbo.Location = new Point(14, 526);
        _cbTurbo.Checked = _config.LiveVramPolling;
        Controls.Add(_cbTurbo);

        SetupButton(_btnOk, "Save", 626, 574, 84);
        SetupButton(_btnCancel, "Cancel", 718, 574, 84);
        AcceptButton = _btnOk;
        CancelButton = _btnCancel;
        Controls.AddRange(new Control[] { _btnOk, _btnCancel });

        // ---- events
        _cmbModes.SelectedIndexChanged += (_, _) => { if (!_loading) LoadModeUi(); };
        _cmbPlan.SelectedIndexChanged += (_, _) =>
        {
            if (_loading || SelectedMode is not { } mode || _cmbPlan.SelectedItem is not PlanChoice pc) return;
            mode.PowerPlanGuid = pc.Guid;
            mode.PowerPlanName = pc.Name;
        };
        _cmbDefault.SelectedIndexChanged += (_, _) =>
        {
            if (!_loading && _cmbDefault.SelectedItem is GameMode mode) _config.DefaultModeId = mode.Id;
        };
        _cmbDefaultPlan.SelectedIndexChanged += (_, _) => { if (!_loading) OnDefaultPlanChanged(); };
        _cbTrim.CheckedChanged += (_, _) =>
        {
            if (!_loading && SelectedMode is { } mode) mode.TrimMemory = _cbTrim.Checked;
        };
        _lv.ItemChecked += (_, e) =>
        {
            if (_loading || e.Item.Tag is not AppRule rule || SelectedMode is not { } mode) return;
            if (e.Item.Checked)
            {
                if (!rule.ClosesIn(mode.Id)) rule.CloseInModes.Add(mode.Id);
            }
            else
            {
                rule.CloseInModes.RemoveAll(id => id.Equals(mode.Id, StringComparison.OrdinalIgnoreCase));
            }
        };
        _lv.ItemActivate += (_, _) => EditSelected();
        _lv.SelectedIndexChanged += (_, _) => UpdateButtons();

        _btnNew.Click += (_, _) => NewMode();
        _btnRename.Click += (_, _) => RenameMode();
        _btnDelete.Click += (_, _) => DeleteMode();
        _btnAdd.Click += (_, _) => AddApps();
        _btnBrowse.Click += (_, _) => BrowseForExe();
        _btnEdit.Click += (_, _) => EditSelected();
        _btnRemove.Click += (_, _) => RemoveSelected();
        _btnOk.Click += (_, _) => SaveAndClose();
        _btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        // ---- first fill
        _loading = true;
        PopulatePlanChoices();
        _loading = false;
        RefreshModes(null);
        RefreshDefaultModeCombo();
    }

    private static Label MakeLabel(string text, int x, int y) => new() { Text = text, AutoSize = true, Location = new Point(x, y) };

    private static void SetupButton(Button button, string text, int x, int y, int width)
    {
        button.Text = text;
        button.Location = new Point(x, y);
        button.Size = new Size(width, 30);
        button.UseVisualStyleBackColor = true;
    }

    private GameMode? SelectedMode => _cmbModes.SelectedItem as GameMode;

    private AppRule? SelectedRule => _lv.SelectedItems.Count > 0 ? _lv.SelectedItems[0].Tag as AppRule : null;

    // ----------------------------------------------------------- modes + plans

    private void PopulatePlanChoices()
    {
        _cmbPlan.Items.Clear();
        _cmbPlan.Items.Add(new PlanChoice(DefaultPlanLabel(), "", ""));
        _cmbPlan.Items.Add(new PlanChoice("Don't change the power plan", ModeIds.NoPowerPlanChange, ""));
        foreach (var p in _plans) _cmbPlan.Items.Add(new PlanChoice(p.Name, p.Guid, p.Name));

        _cmbDefaultPlan.Items.Clear();
        _cmbDefaultPlan.Items.Add(new PlanChoice("Auto (Ultimate Performance, else High performance)", "", ""));
        foreach (var p in _plans) _cmbDefaultPlan.Items.Add(new PlanChoice(p.Name, p.Guid, p.Name));

        int selected = 0;
        string wanted = _config.PowerPlan.DefaultGamingPlanGuid ?? "";
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            for (int i = 1; i < _cmbDefaultPlan.Items.Count; i++)
                if (_cmbDefaultPlan.Items[i] is PlanChoice pc && pc.Guid.Equals(wanted, StringComparison.OrdinalIgnoreCase)) { selected = i; break; }
        }
        _cmbDefaultPlan.SelectedIndex = selected;
    }

    private string DefaultPlanLabel()
    {
        string label = !string.IsNullOrWhiteSpace(_config.PowerPlan.DefaultGamingPlanName)
            ? _config.PowerPlan.DefaultGamingPlanName
            : !string.IsNullOrWhiteSpace(_config.PowerPlan.DefaultGamingPlanGuid) ? "(chosen plan)" : "auto";
        return $"Use default ({label})";
    }

    private int PlanIndexOf(string? guid)
    {
        if (string.Equals(guid, ModeIds.NoPowerPlanChange, StringComparison.OrdinalIgnoreCase)) return 1;
        if (!string.IsNullOrWhiteSpace(guid))
        {
            for (int i = 2; i < _cmbPlan.Items.Count; i++)
                if (_cmbPlan.Items[i] is PlanChoice pc && pc.Guid.Equals(guid, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return 0;
    }

    private void OnDefaultPlanChanged()
    {
        if (_cmbDefaultPlan.SelectedItem is not PlanChoice pc) return;
        _config.PowerPlan.DefaultGamingPlanGuid = pc.Guid;
        _config.PowerPlan.DefaultGamingPlanName = pc.Name;

        _loading = true;
        try
        {
            if (_cmbPlan.Items.Count > 0) _cmbPlan.Items[0] = new PlanChoice(DefaultPlanLabel(), "", "");
            if (SelectedMode is { } mode && _cmbPlan.Items.Count > 0)
                _cmbPlan.SelectedIndex = Math.Min(PlanIndexOf(mode.PowerPlanGuid), _cmbPlan.Items.Count - 1);
        }
        finally
        {
            _loading = false;
        }
    }

    private void RefreshModes(string? selectId)
    {
        _loading = true;
        try
        {
            _cmbModes.BeginUpdate();
            _cmbModes.Items.Clear();
            foreach (var mode in _config.Modes) _cmbModes.Items.Add(mode);
            _cmbModes.EndUpdate();

            int index = 0;
            if (selectId != null)
            {
                for (int i = 0; i < _cmbModes.Items.Count; i++)
                    if (_cmbModes.Items[i] is GameMode gm && gm.Id == selectId) { index = i; break; }
            }
            if (_cmbModes.Items.Count > 0) _cmbModes.SelectedIndex = index;
        }
        finally
        {
            _loading = false;
        }
        LoadModeUi();
    }

    private void RefreshDefaultModeCombo()
    {
        _loading = true;
        try
        {
            var wanted = _config.FindMode(_config.DefaultModeId) ?? _config.Modes.FirstOrDefault();
            _cmbDefault.Items.Clear();
            foreach (var mode in _config.Modes) _cmbDefault.Items.Add(mode);
            if (wanted != null) _cmbDefault.SelectedItem = wanted;
            else if (_cmbDefault.Items.Count > 0) _cmbDefault.SelectedIndex = 0;
        }
        finally
        {
            _loading = false;
        }
    }

    private void LoadModeUi()
    {
        _loading = true;
        try
        {
            var mode = SelectedMode;
            _cbTrim.Checked = mode?.TrimMemory ?? false;
            _cbTrim.Enabled = mode != null;
            _cmbPlan.Enabled = mode != null;
            _cmbDefault.Enabled = mode != null;
            if (_cmbPlan.Items.Count > 0)
                _cmbPlan.SelectedIndex = Math.Min(mode == null ? 0 : PlanIndexOf(mode.PowerPlanGuid), _cmbPlan.Items.Count - 1);
        }
        finally
        {
            _loading = false;
        }
        RefreshApps(null);
    }

    private void NewMode()
    {
        var current = SelectedMode;
        var mode = ConfigStore.NewMode(_config, "New mode");
        string prompt = current != null
            ? $"Name for the new mode. It starts with the same apps closed as '{current.Name}':"
            : "Name for the new mode (e.g. Multiplayer, Streaming, Ultra Performance):";
        if (!PromptDialog.Show(this, "New mode", prompt, mode.Name, out string name)) return;
        name = name.Trim();
        if (name.Length == 0) return;
        mode.Name = name;

        _config.Modes.Add(mode);
        if (current != null)
            foreach (var rule in _config.Apps.Where(r => r.ClosesIn(current.Id)))
                rule.CloseInModes.Add(mode.Id);

        RefreshModes(mode.Id);
        RefreshDefaultModeCombo();
    }

    private void RenameMode()
    {
        if (SelectedMode is not { } mode) return;
        if (!PromptDialog.Show(this, "Rename mode", "Mode name:", mode.Name, out string name)) return;
        name = name.Trim();
        if (name.Length == 0) return;
        mode.Name = name;
        RefreshModes(mode.Id);
        RefreshDefaultModeCombo();
    }

    private void DeleteMode()
    {
        if (SelectedMode is not { } mode) return;
        if (_config.Modes.Count <= 1)
        {
            MessageBox.Show(this, "Keep at least one mode.", "GameModeTray", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (string.Equals(mode.Id, _activeModeId, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, $"'{mode.Name}' is active right now. Switch to Work mode first, then delete it.",
                "GameModeTray", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var answer = MessageBox.Show(this,
            $"Delete the mode '{mode.Name}'?{Environment.NewLine}Apps stay in the list; this mode just stops closing anything.",
            "GameModeTray", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        _config.Modes.Remove(mode);
        foreach (var rule in _config.Apps)
            rule.CloseInModes.RemoveAll(id => id.Equals(mode.Id, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(_config.DefaultModeId, mode.Id, StringComparison.OrdinalIgnoreCase))
            _config.DefaultModeId = _config.Modes[0].Id;

        RefreshModes(_config.Modes[0].Id);
        RefreshDefaultModeCombo();
    }

    // ------------------------------------------------------------------ app list

    private void RefreshApps(string? selectId)
    {
        var mode = SelectedMode;
        _loading = true;
        _lv.BeginUpdate();
        try
        {
            _lv.Items.Clear();
            foreach (var rule in _config.Apps)
            {
                var item = new ListViewItem(rule.Name) { Tag = rule, Checked = mode != null && rule.ClosesIn(mode.Id) };
                item.SubItems.Add(ProcessHelper.CountRunning(rule.ProcessNames) > 0 ? "Running" : "—");
                item.SubItems.Add(BehaviorText(rule));
                item.SubItems.Add(LaunchText(rule));
                _lv.Items.Add(item);
                if (selectId != null && rule.Id == selectId) item.Selected = true;
            }
        }
        finally
        {
            _lv.EndUpdate();
            _loading = false;
        }
        UpdateButtons();
    }

    private static string BehaviorText(AppRule rule)
    {
        bool force = string.Equals(rule.CloseMethod, CloseMethods.Kill, StringComparison.OrdinalIgnoreCase);
        bool fallback = string.Equals(rule.CloseMethod, CloseMethods.GracefulThenKill, StringComparison.OrdinalIgnoreCase);
        if (force) return rule.CanLaunch ? "Force-close, reopen" : "Force-close only";
        if (fallback) return rule.CanLaunch ? "Graceful → force-close, reopen" : "Graceful → force-close only";
        if (!rule.CanLaunch) return "Close only";
        return rule.IsBrowser ? "Close window, restore tabs" : "Close, then reopen";
    }

    private static string LaunchText(AppRule rule)
    {
        if (!rule.CanLaunch) return "(not reopened)";
        string path = Environment.ExpandEnvironmentVariables((rule.LaunchPath ?? "").Trim().Trim('"'));
        if (path.Length == 0) return "(no launch path set)";
        return string.IsNullOrWhiteSpace(rule.LaunchArgs) ? path : path + " " + rule.LaunchArgs;
    }

    private void UpdateButtons()
    {
        bool selected = SelectedRule != null;
        _btnEdit.Enabled = selected;
        _btnRemove.Enabled = selected;
    }

    private void AddApps()
    {
        if (SelectedMode is not { } mode) return;
        using var dlg = new PickerForm(_config, mode, _formIcon);
        if (dlg.ShowDialog(this) == DialogResult.OK) RefreshApps(null);
    }

    private void BrowseForExe()
    {
        if (SelectedMode is not { } mode) return;
        using var ofd = new OpenFileDialog
        {
            Title = $"Choose a program for {mode.Name} mode to close",
            Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        string proc = Path.GetFileNameWithoutExtension(ofd.FileName);
        var existing = _config.Apps.FirstOrDefault(a => a.ProcessNames.Contains(proc, StringComparer.OrdinalIgnoreCase));
        if (existing != null)
        {
            MessageBox.Show(this, $"'{existing.Name}' ({proc}) is already in the list. Tick it for {mode.Name} instead.",
                "GameModeTray", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var rule = RuleFactory.CreateRuleForExe(ofd.FileName);
        rule.CloseInModes.Add(mode.Id);
        _config.Apps.Add(rule);
        EditRule(rule); // show the edit box so name/args/close style can be checked right away
        RefreshApps(rule.Id);
    }

    private void EditSelected()
    {
        if (SelectedRule is { } rule) EditRule(rule);
    }

    private void EditRule(AppRule rule)
    {
        using var dlg = new EditAppForm(_store.CloneRule(rule), _formIcon);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) return;
        var edited = dlg.Result;
        rule.Name = edited.Name;
        rule.ProcessNames = edited.ProcessNames;
        rule.LaunchPath = edited.LaunchPath;
        rule.LaunchArgs = edited.LaunchArgs;
        rule.CloseMethod = edited.CloseMethod;
        rule.BrowserKind = edited.BrowserKind;
        rule.CanLaunch = edited.CanLaunch;
        RefreshApps(rule.Id);
    }

    private void RemoveSelected()
    {
        if (SelectedRule is not { } rule) return;
        var answer = MessageBox.Show(this,
            $"Remove '{rule.Name}' from the app list?{Environment.NewLine}The program itself is not uninstalled or deleted.",
            "GameModeTray", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        _config.Apps.Remove(rule);
        RefreshApps(null);
    }

    private void SaveAndClose()
    {
        _config.StartWithWindows = _cbAuto.Checked;
        _config.ShowNotifications = _cbNotify.Checked;
        _config.LiveVramPolling = _cbTurbo.Checked;
        if (_cmbDefault.SelectedItem is GameMode defaultMode) _config.DefaultModeId = defaultMode.Id;
        if (_config.FindMode(_config.DefaultModeId) == null && _config.Modes.Count > 0)
            _config.DefaultModeId = _config.Modes[0].Id;

        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _formIcon.Dispose();
        base.Dispose(disposing);
    }
}

internal static class ComboBoxExtensions
{
    /// <summary>Makes a combo box a fixed-choice drop-down list.</summary>
    public static void DropDownList(this ComboBox combo) => combo.DropDownStyle = ComboBoxStyle.DropDownList;
}

/// <summary>Tiny one-line text prompt (used for naming modes).</summary>
internal static class PromptDialog
{
    public static bool Show(IWin32Window owner, string title, string label, string initial, out string value)
    {
        using var form = new Form
        {
            Text = title,
            Font = new Font("Segoe UI", 9f),
            ClientSize = new Size(440, 122),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            TopMost = true,
        };
        var lbl = new Label { Text = label, AutoSize = false, Location = new Point(12, 12), Size = new Size(416, 36) };
        var tb = new TextBox { Text = initial, Location = new Point(12, 52), Size = new Size(416, 25) };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(256, 86), Size = new Size(84, 28) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(346, 86), Size = new Size(82, 28) };
        form.Controls.AddRange(new Control[] { lbl, tb, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        form.Shown += (_, _) => { tb.SelectAll(); tb.Focus(); };

        bool accepted = form.ShowDialog(owner) == DialogResult.OK;
        value = tb.Text;
        return accepted;
    }
}
