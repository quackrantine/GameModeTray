namespace GameModeTray;

/// <summary>Small editor for one app rule: name, process names, launch path/args, how it closes, browser type.</summary>
public sealed class EditAppForm : Form
{
    private readonly AppRule _rule;
    private readonly TextBox _txtName = new();
    private readonly TextBox _txtProcesses = new();
    private readonly TextBox _txtPath = new();
    private readonly TextBox _txtArgs = new();
    private readonly ComboBox _cmbClose = new();
    private readonly Label _lblCloseHint = new();
    private readonly ComboBox _cmbBrowser = new();
    private readonly CheckBox _cbCanLaunch = new();
    private readonly Button _btnOk = new();
    private readonly Button _btnCancel = new();

    public AppRule? Result { get; private set; }

    public EditAppForm(AppRule rule, Icon icon)
    {
        _rule = rule;

        Text = "Edit app";
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(640, 332);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        TopMost = true;
        Icon = icon;

        AddRow("Name:", _txtName, 16);
        _txtName.Text = rule.Name;

        AddRow("Process names (comma separated):", _txtProcesses, 54);
        _txtProcesses.Text = string.Join(", ", rule.ProcessNames);

        AddRow("Launch path (program to reopen):", _txtPath, 92);
        _txtPath.Text = rule.LaunchPath;
        _txtPath.Width = 340;
        var btnBrowse = new Button { Text = "Browse...", Location = new Point(556, 91), Size = new Size(70, 27), UseVisualStyleBackColor = true };
        btnBrowse.Click += (_, _) => Browse();
        Controls.Add(btnBrowse);

        AddRow("Launch arguments:", _txtArgs, 130);
        _txtArgs.Text = rule.LaunchArgs;

        AddRow("How to close it:", _cmbClose, 168);
        _cmbClose.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbClose.Items.AddRange(new object[]
        {
            "Close gracefully (ask windows to close)",
            "Close gracefully, then force-close if still open",
            "Force-close (kill the process tree)",
        });
        _cmbClose.SelectedIndex = CloseIndex(rule.CloseMethod);
        _cmbClose.SelectedIndexChanged += (_, _) => UpdateCloseHint();

        _lblCloseHint.AutoSize = false;
        _lblCloseHint.AutoEllipsis = true;
        _lblCloseHint.Location = new Point(16, 266);
        _lblCloseHint.Size = new Size(608, 18);
        _lblCloseHint.ForeColor = Color.FromArgb(160, 30, 30);
        Controls.Add(_lblCloseHint);
        UpdateCloseHint();

        AddRow("Browser type:", _cmbBrowser, 206);
        _cmbBrowser.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbBrowser.Items.AddRange(new object[]
        {
            "Not a browser",
            "Firefox-based (restores tabs)",
            "Chromium-based (restores tabs)",
        });
        _cmbBrowser.SelectedIndex = rule.BrowserKind switch
        {
            BrowserKinds.Firefox => 1,
            BrowserKinds.Chromium => 2,
            _ => 0,
        };

        _cbCanLaunch.Text = "Reopen when switching back to Work mode";
        _cbCanLaunch.AutoSize = true;
        _cbCanLaunch.Location = new Point(210, 244);
        _cbCanLaunch.Checked = rule.CanLaunch;
        Controls.Add(_cbCanLaunch);

        _btnOk.Text = "OK";
        _btnOk.Size = new Size(84, 30);
        _btnOk.Location = new Point(456, 288);
        _btnOk.Click += (_, _) => SaveAndClose();
        Controls.Add(_btnOk);

        _btnCancel.Text = "Cancel";
        _btnCancel.Size = new Size(84, 30);
        _btnCancel.Location = new Point(548, 288);
        _btnCancel.DialogResult = DialogResult.Cancel;
        Controls.Add(_btnCancel);

        AcceptButton = _btnOk;
        CancelButton = _btnCancel;
    }

    private void AddRow(string label, Control field, int y)
    {
        Controls.Add(new Label { Text = label, AutoSize = true, Location = new Point(16, y + 4) });
        field.Location = new Point(210, y);
        field.Size = new Size(340, 25);
        Controls.Add(field);
    }

    private static int CloseIndex(string? closeMethod) =>
        string.Equals(closeMethod, CloseMethods.Kill, StringComparison.OrdinalIgnoreCase) ? 2
        : string.Equals(closeMethod, CloseMethods.GracefulThenKill, StringComparison.OrdinalIgnoreCase) ? 1
        : 0;

    private void UpdateCloseHint()
    {
        _lblCloseHint.Text = _cmbClose.SelectedIndex switch
        {
            2 => "Ends the app immediately. Unsaved work, active downloads or caches may be lost.",
            1 => "Asks the app to close, then force-closes it after a few seconds. Unsaved work may be lost.",
            _ => "Asks the app to close. If it refuses, it stays open and the switch reports it.",
        };
    }

    private void Browse()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Choose the program to reopen",
            Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (ofd.ShowDialog(this) == DialogResult.OK) _txtPath.Text = ofd.FileName;
    }

    private void SaveAndClose()
    {
        string name = _txtName.Text.Trim();
        var processes = _txtProcesses.Text
            .Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ProcessHelper.CleanName)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (processes.Count == 0)
        {
            MessageBox.Show(this, "Enter at least one process name (for example: Telegram).", "GameModeTray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _txtProcesses.Focus();
            return;
        }
        if (name.Length == 0) name = processes[0];

        string path = _txtPath.Text.Trim();
        bool canLaunch = _cbCanLaunch.Checked;
        if (canLaunch && path.Length == 0)
        {
            MessageBox.Show(this, "Enter a launch path, or untick 'Reopen when switching back to Work mode'.",
                "GameModeTray", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _txtPath.Focus();
            return;
        }

        Result = new AppRule
        {
            Id = _rule.Id,
            Name = name,
            ProcessNames = processes,
            LaunchPath = path,
            LaunchArgs = _txtArgs.Text.Trim(),
            CloseMethod = _cmbClose.SelectedIndex switch
            {
                2 => CloseMethods.Kill,
                1 => CloseMethods.GracefulThenKill,
                _ => CloseMethods.Graceful,
            },
            BrowserKind = _cmbBrowser.SelectedIndex switch
            {
                1 => BrowserKinds.Firefox,
                2 => BrowserKinds.Chromium,
                _ => BrowserKinds.None,
            },
            CanLaunch = canLaunch,
            CloseInModes = _rule.CloseInModes.ToList(),
        };
        DialogResult = DialogResult.OK;
        Close();
    }
}
