using System.Globalization;
using OpenGPR.Core;

namespace OpenGPR.App;

internal sealed class LogsForm : Form
{
    private readonly ComboBox _jobs = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, GridLines = true };
    private readonly CheckBox _hex = new() { Text = "Hex", Appearance = Appearance.Button, TextAlign = ContentAlignment.MiddleCenter, Checked = true };
    private readonly Button _export = new() { Text = "Export..", Enabled = false };
    private readonly TextBox _input = UiTheme.Field(), _format = UiTheme.Field(), _camera = UiTheme.Field(),
        _size = UiTheme.Field(), _start = UiTheme.Field(), _from = UiTheme.Field(), _to = UiTheme.Field();
    private IReadOnlyList<RecoveredFileInfo> _files = Array.Empty<RecoveredFileInfo>();

    private LogJobInfo? Job => (_jobs.SelectedItem as JobItem)?.Info;

    private sealed record JobItem(LogJobInfo Info)
    {
        public override string ToString() => Info.FileName;
    }

    public LogsForm(string? selectLogPath)
    {
        UiTheme.Setup(this, "OpenGPR - Logs", 959, 474);
        StartPosition = FormStartPosition.CenterParent;

        var tabs = this.Add(new TabControl(), 8, 8, 943, 430);
        var files = new TabPage("Files") { UseVisualStyleBackColor = true };
        var status = new TabPage("Job status") { UseVisualStyleBackColor = true };
        tabs.TabPages.AddRange(new[] { files, status });
        files.Add(_list, 6, 6, 923, 392);

        // Job status page, in dialog units (x 1.5, y 1.625).
        void Caption(string text, int x, int y, int w) => status.Add(new Label { Text = text }, x, y, w, 16);
        Caption("Input file", 10, 67, 75); status.Add(_input, 90, 63, 447, 23);
        Caption("Format", 10, 101, 75); status.Add(_format, 90, 98, 83, 23);
        Caption("Cluster size", 10, 140, 75); status.Add(_size, 90, 133, 68, 23);
        Caption("Cluster start", 10, 176, 75); status.Add(_start, 90, 172, 68, 23);
        Caption("Start time", 10, 219, 75); status.Add(_from, 90, 213, 117, 23);
        Caption("End time", 225, 219, 60); status.Add(_to, 288, 216, 117, 23);
        Caption("Camera type", 212, 104, 72); status.Add(_camera, 288, 98, 125, 23);

        // Bottom bar.
        var prev = this.Add(new Button { Text = "-" }, 170, 444, 24, 23);
        this.Add(_jobs, 220, 445, 330, 21);
        var next = this.Add(new Button { Text = "+" }, 565, 444, 24, 23);
        this.Add(_export, 650, 444, 70, 23);
        this.Add(_hex, 800, 444, 50, 23);
        var ok = this.Add(new Button { Text = "OK", DialogResult = DialogResult.OK }, 900, 444, 50, 23);
        AcceptButton = CancelButton = ok;
        ResumeLayout(false);
        PerformLayout();

        _jobs.SelectedIndexChanged += (_, _) => LoadJob();
        prev.Click += (_, _) => Step(-1);
        next.Click += (_, _) => Step(1);
        _hex.CheckedChanged += (_, _) => FillList();
        _export.Click += (_, _) => Export();
        Load += (_, _) => LoadJobs(selectLogPath);
    }

    private void Step(int by)
    {
        int i = _jobs.SelectedIndex + by;
        if (i >= 0 && i < _jobs.Items.Count) _jobs.SelectedIndex = i;
    }

    private void LoadJobs(string? selectLogPath)
    {
        try
        {
            var jobs = LogStore.LoadJobs();
            foreach (var j in jobs) _jobs.Items.Add(new JobItem(j));
            if (jobs.Count == 0) { FillList(); return; }
            int i = jobs.ToList().FindIndex(j => string.Equals(j.LogPath, selectLogPath, StringComparison.OrdinalIgnoreCase));
            _jobs.SelectedIndex = i >= 0 ? i : jobs.Count - 1;
        }
        catch (Exception ex) { UiTheme.Error(this, "Logs", ex); }
    }

    private void LoadJob()
    {
        if (Job is not { } job) return;
        _input.Text = job.InputPath;
        _format.Text = job.Format switch { 1 => "FAT32", 2 => "exFAT", _ => "" };
        _camera.Text = job.Camera;
        _size.Text = job.ClusterSizeSectors.ToString("x"); // hex
        _start.Text = job.ClusterStartSectors.ToString("x");
        _from.Text = Time(job.StartTime);
        _to.Text = Time(job.EndTime);
        try { _files = LogStore.LoadFiles(job.LogPath); }
        catch (Exception ex) { _files = Array.Empty<RecoveredFileInfo>(); UiTheme.Error(this, "Logs", ex); }
        _export.Enabled = true;
        FillList();
    }

    private static string Time(DateTime? t) =>
        t is { } v && v != default ? v.ToString("yyyy-MM-dd  HH:mm:ss", CultureInfo.InvariantCulture) : "";

    private static string Status(int s) => s switch
    {
        1 => "OK", 0x0C => "Status", 0x0D => "Rec'vd", 0x11 => "Directory", 0x17 => "Fragmented recovered", _ => "?"
    };

    private static string Verify(int v) => v == 1 ? "OK" : v == 2 ? "Fail" : "?";

    private static readonly (string Name, int Width, bool Right)[] ColumnSet =
    {
        ("#", 50, true), ("Status", 70, false), ("File size", 80, true), ("Full File Name", 250, false),
        ("File Name", 125, false), ("Ext", 40, false), ("Verify", 70, false), ("Horz", 40, false), ("Vert", 40, true),
        ("Frame", 60, true), ("Frags", 40, true), ("Start Sector", 80, false), ("Create", 125, false),
        ("Modify", 125, false), ("MD5 hash", 220, false)
    };

    private void FillList()
    {
        string Number(long v) => _hex.Checked ? v.ToString("x") : v.ToString();
        string Positive(int v) => v > 0 ? Number(v) : "";

        _list.BeginUpdate();
        _list.Clear();
        foreach (var (name, width, right) in ColumnSet)
            _list.Columns.Add(name, width * DeviceDpi / 96, right ? HorizontalAlignment.Right : HorizontalAlignment.Left);

        for (int i = 0; i < _files.Count; i++)
        {
            var f = _files[i];
            var row = new[]
            {
                Number(i), Status(f.Status), Number(f.Size), f.OutputPath, Path.GetFileName(f.OutputPath.Length > 0 ? f.OutputPath : f.Name),
                Path.GetExtension(f.Name).TrimStart('.'), Verify(f.Verify), Positive(f.Width), Positive(f.Height),
                Positive(f.Frames), Number(f.Fragments), Number(f.StartSector), Time(f.Created), Time(f.Modified),
                f.Md5Hex.ToUpperInvariant()
            };
            _list.Items.Add(new ListViewItem(row));
        }
        _list.EndUpdate();
    }

    private void Export()
    {
        if (Job is not { } job) return;
        try
        {
            LogStore.EnsureDirectories();
            using var d = new SaveFileDialog
            {
                Filter = "CSV files (*.csv)|*.csv",
                InitialDirectory = Path.GetFullPath(LogStore.ExportDirectory),
                FileName = "files_" + Path.GetFileNameWithoutExtension(job.LogPath) + ".csv"
            };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            LogStore.ExportCsv(job.LogPath, d.FileName, new CsvExportOptions { Hex = _hex.Checked });
            MessageBox.Show(this, "Log exported : " + d.FileName, "OpenGPR");
        }
        catch (Exception ex) { UiTheme.Error(this, "Export", ex); }
    }
}
