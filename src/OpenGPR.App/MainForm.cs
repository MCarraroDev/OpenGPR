using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Globalization;
using OpenGPR.Core;

namespace OpenGPR.App;

internal sealed class MainForm : Form
{
    private const string HelpUrl = "https://github.com/MCarraroDev/OpenGPR#readme";

    // Menu order matches the CameraProfile values.
    private static readonly string[] Cameras =
    {
        "Auto", "Hero", "Hero 2 / 3", "Hero 4", "Hero 5", "Hero 6", "Hero 7", "Hero 8", "Hero 9", "Hero 10",
        "Hero 11", "GoPro Max", "DJI AVC", "DJI HVC", "Canon", "Nokia", "Sony PMW", "Sony ILME-FX3", "Boblov",
        "Panasonic", "iCatch", "Sony", "Insta360", "Uniden"
    };

    private sealed record Source(string Label, string? DrivePath)
    {
        public override string ToString() => Label;
    }

    private readonly ComboBox _source = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _image = UiTheme.Field(false);
    private readonly TextBox _output = UiTheme.Field(false);
    private readonly Button _rescan = new() { Text = "Rescan for drives" };
    private readonly Button _browseImage = new() { Text = "Browse.." };
    private readonly Button _browseOutput = new() { Text = "Browse.." };

    private readonly CheckBox _stopOnBlank = Check("Stop scan on blank", true);
    private readonly CheckBox _saveImage = Check("Save full image file");
    private readonly CheckBox _thumbs = Check("Show thumbs", true);
    private readonly Button _recover = new() { Text = "<< Recover all files >>", Font = new Font("Times New Roman", 12f) };

    private readonly ComboBox _camera = Combo(Cameras);
    private readonly TextBox _cameraInfo = UiTheme.Field();
    private readonly ComboBox _capacity = Combo("Auto", "8GB", "16GB", "32GB", "64GB", "128GB", "256GB", "512GB", "1024GB", "2048GB");
    private readonly ComboBox _clusterStart = Combo(ClusterStarts());
    private readonly ComboBox _clusterSize = Combo("Auto", "1", "2", "4", "8", "16 0x10", "32 0x20", "64 0x40", "80 0x50", "96 0x60",
        "112 0x70", "128 0x80", "256 0x100");
    private readonly ComboBox _readStart = Combo("All", "10%", "20%", "30%", "40%", "50%", "60%", "70%", "80%", "90%");

    private readonly TextBox _ftyp = UiTheme.Field(text: "0"), _moov = UiTheme.Field(text: "0"), _mdat = UiTheme.Field(text: "0"),
        _jpg = UiTheme.Field(text: "0"), _videos = UiTheme.Field(), _foundCluster = UiTheme.Field();
    private readonly CheckBox _fat32 = Check("FAT32"), _isExfat = Check("exFAT");
    private readonly TextBox _leftFtyp = UiTheme.Field(text: "0"), _leftMoov = UiTheme.Field(text: "0"),
        _leftMdat = UiTheme.Field(text: "0"), _frames = UiTheme.Field(text: "0");
    private readonly TextBox _sector = UiTheme.Field(), _duplicates = UiTheme.Field(), _status = UiTheme.Field();
    private readonly ProgressBar _bar = new();
    private readonly TextBox _info = new() { Multiline = true, ReadOnly = true, Visible = false, TabStop = false };
    private readonly ToolTip _tips = new();
    private Label _duplicatesCaption = null!;
    private readonly bool _cli;
    private readonly Panel _preview = new() { BorderStyle = BorderStyle.FixedSingle };

    private readonly Button _logs = new() { Text = "Logs.." };
    private readonly Button _chip = new() { Text = "Chip allocation" };
    private readonly Button _cancel = new() { Text = "Cancel", Enabled = false };
    private readonly Button _help = new() { Text = "&Help" };
    private readonly Button _exit = new() { Text = "Exit" };

    private CancellationTokenSource? _job;
    private JobResult? _lastResult;
    private List<Image> _images = new();
    private string _imageKey = "";
    private bool _closeAfterJob;

    public MainForm(string[] args)
    {
        UiTheme.Setup(this, "OpenGPR - GoPro / Hero Video Recovery   :  v1.0.0", 932, 585);
        BuildLayout();
        _camera.SelectedIndex = (int)CameraProfile.GoProMax;
        RescanDrives();
        _fat32.AutoCheck = _isExfat.AutoCheck = false; // indicators only
        AddTips();
        SourceChanged();

        _rescan.Click += (_, _) => RescanDrives();
        _source.SelectedIndexChanged += (_, _) => SourceChanged();
        _source.SelectionChangeCommitted += (_, _) => { if (SelectedDrive == null) BrowseImage(); };
        _browseImage.Click += (_, _) => BrowseImage();
        _browseOutput.Click += (_, _) => BrowseOutput();
        _recover.Click += async (_, _) => await RecoverAsync();
        _cancel.Click += (_, _) => { _job?.Cancel(); _cancel.Enabled = false; _status.Text = "Cancelling..."; };
        _logs.Click += (_, _) => { using var f = new LogsForm(_lastResult?.LogPath); f.ShowDialog(this); };
        _chip.Click += (_, _) => ChipAllocationForm.Open(this, _lastResult?.ClusterMap);
        _help.Click += (_, _) => OpenHelp();
        _exit.Click += (_, _) => Close();
        _preview.Paint += PaintPreview;

        // OpenGPR.App.exe -I <image> -O <folder>: run the job and close.
        string? input = Argument(args, "-I"), output = Argument(args, "-O");
        if (input == null || output == null) return;
        _cli = true;
        _image.Text = Path.GetFullPath(input);
        _output.Text = Path.GetFullPath(output);
        Shown += async (_, _) => { await RecoverAsync(); Close(); };
    }

    private static string? Argument(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string[] ClusterStarts()
    {
        var items = new List<string> { "Auto" };
        items.AddRange(Enumerable.Range(0, 16).Select(i => i.ToString()));
        items.Add("16 0x10");
        items.AddRange(Enumerable.Range(17, 15).Select(i => i.ToString()));
        items.Add("32 0x20");
        items.AddRange(Enumerable.Range(33, 8).Select(i => i.ToString()));
        items.AddRange(new[] { "48 0x30", "64 0x40", "80 0x50", "96 0x60", "112 0x70", "128 0x80", "192 0xC0" });
        return items.ToArray();
    }

    private void AddTips()
    {
        _tips.SetToolTip(_image, "The name and location of the memory chip image file");
        _tips.SetToolTip(_output, "Location the files will be saved in");
        _tips.SetToolTip(_ftyp, "The number of ftyp atoms found");
        _tips.SetToolTip(_moov, "The number of moov atoms found");
        _tips.SetToolTip(_mdat, "The number of mdat atoms found");
        _tips.SetToolTip(_jpg, "The number of JPEGs found");
        _tips.SetToolTip(_leftFtyp, "The number of ftyp atoms that have not been processed");
        _tips.SetToolTip(_leftMoov, "The number of moov atoms that have not been processed");
        _tips.SetToolTip(_leftMdat, "The number of mdat atoms that have not been processed");
        _tips.SetToolTip(_frames, "The number of video frames that have not been processed");
    }

    private void SourceChanged()
    {
        bool image = SelectedDrive == null;
        _image.Visible = _browseImage.Visible = image;
        _saveImage.Enabled = !image;
        if (image) _saveImage.Checked = false;
    }

    private static CheckBox Check(string text, bool on = false) =>
        new() { Text = text, Checked = on, CheckAlign = ContentAlignment.MiddleRight, FlatStyle = FlatStyle.System };

    private static ComboBox Combo(params string[] items)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        c.Items.AddRange(items);
        c.SelectedIndex = 0;
        return c;
    }

    // x, y, w, h in dialog units: 1 DLU = 1.5 x 1.625 px.
    private T At<T>(T c, int x, int y, int w, int h) where T : Control =>
        this.Add(c, (int)Math.Round(x * 1.5), (int)Math.Round(y * 1.625), (int)Math.Round(w * 1.5), (int)Math.Round(h * 1.625));

    private Label Caption(string text, int x, int y, int w, int h) =>
        At(new Label { Text = text, UseMnemonic = false, AutoSize = true }, x, y, w, h);

    private void BuildLayout()
    {
        At(_rescan, 24, 30, 78, 14);
        At(_source, 116, 30, 137, 14);
        At(_image, 263, 30, 250, 14);
        At(_browseImage, 564, 30, 50, 14);
        Caption("File save location", 25, 52, 82, 8);
        At(_output, 116, 49, 397, 14);
        At(_browseOutput, 564, 49, 50, 14);

        At(_recover, 497, 77, 117, 20);
        At(_stopOnBlank, 14, 81, 77, 10);
        At(_saveImage, 108, 81, 75, 10);
        At(_thumbs, 200, 81, 59, 10);

        Caption("Camera type", 15, 130, 47, 11);
        At(_camera, 65, 128, 68, 14);
        At(_cameraInfo, 141, 128, 88, 14);
        Caption("Chip capacity", 228, 130, 40, 8);
        At(_capacity, 277, 128, 43, 14);
        Caption("Cluster start", 322, 130, 40, 8);
        At(_clusterStart, 365, 128, 49, 14);
        Caption("Cluster size", 419, 130, 38, 8);
        At(_clusterSize, 460, 128, 41, 14);
        Caption("Read start", 507, 130, 35, 8);
        At(_readStart, 547, 128, 48, 14);

        Caption("ftyp", 19, 170, 20, 8); At(_ftyp, 45, 168, 37, 14);
        Caption("moov", 95, 170, 18, 8); At(_moov, 119, 168, 37, 14);
        Caption("mdat", 169, 170, 19, 8); At(_mdat, 192, 168, 37, 14);
        Caption("JPG", 244, 170, 16, 8); At(_jpg, 266, 168, 37, 14);
        Caption("Videos", 19, 188, 26, 8); At(_videos, 52, 190, 37, 14);
        At(_fat32, 103, 190, 36, 10);
        At(_isExfat, 163, 190, 36, 10);
        Caption("Cluster size", 217, 190, 40, 8); At(_foundCluster, 265, 188, 40, 14);
        Caption("ftyp", 19, 241, 16, 8); At(_leftFtyp, 42, 238, 40, 14);
        Caption("moov", 92, 241, 20, 8); At(_leftMoov, 118, 238, 40, 14);
        Caption("mdat", 163, 242, 19, 8); At(_leftMdat, 187, 239, 40, 14);
        Caption("Frames", 240, 242, 27, 8); At(_frames, 273, 240, 40, 14);
        Caption("Sector number", 24, 280, 51, 8); At(_sector, 82, 277, 65, 14);
        _duplicatesCaption = Caption("Duplicate clusters", 157, 280, 64, 8);
        At(_duplicates, 228, 277, 40, 14);
        _duplicates.Visible = _duplicatesCaption.Visible = false;
        At(_bar, 14, 298, 335, 14);
        At(_status, 14, 313, 335, 14);

        At(_info, 404, 153, 210, 130); // same rectangle as the preview, shown while a job has no stills yet
        At(_preview, 404, 153, 210, 130);
        Caption("Videos verified as OK will be displayed by 3 still images above", 403, 287, 208, 8);
        Caption("Open-source GoPro / Hero video recovery", 403, 297, 208, 8);
        Caption("No license, activation, or machine ID", 403, 308, 208, 8);
        Caption("https://github.com/MCarraroDev/OpenGPR", 403, 320, 208, 8);

        At(_logs, 7, 339, 50, 14);
        At(_chip, 67, 339, 78, 14);
        At(_cancel, 400, 339, 50, 14);
        At(_help, 461, 339, 50, 14);
        At(_exit, 564, 339, 50, 14);

        // Group boxes are added last so they sit behind the controls; inner boxes before the outer one.
        At(new GroupBox { Text = "Elements found" }, 14, 152, 336, 57);
        At(new GroupBox { Text = "Elements not yet recovered" }, 14, 215, 335, 51);
        At(new GroupBox { Text = "Recovery progress and status" }, 7, 111, 607, 222);
        At(new GroupBox { Text = "Memory chip selection - Use SD card reader, direct connection to camera is not supported" },
            7, 14, 607, 57);
        ResumeLayout(false);
        PerformLayout();
    }

    private string? SelectedDrive => (_source.SelectedItem as Source)?.DrivePath;

    private void RescanDrives()
    {
        _source.Items.Clear();
        _source.Items.Add(new Source("1: - Image file", null));
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Removable || !d.IsReady) continue;
                string letter = d.Name.TrimEnd('\\');
                _source.Items.Add(new Source($"{_source.Items.Count + 1}: - {letter} {d.TotalSize >> 30}GB", @"\\.\" + letter));
            }
            catch (IOException) { } // card removed while enumerating
        }
        _source.SelectedIndex = 0;
        _status.Text = "Completed scan for physical drives";
    }

    private void BrowseImage()
    {
        using var d = new OpenFileDialog
        {
            Title = "The name and location of the memory chip image file",
            Filter = "Image files (*.img;*.001;*.raw;*.dd;*.bin)|*.img;*.001;*.raw;*.dd;*.bin|All files (*.*)|*.*"
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _image.Text = d.FileName;
        _status.Text = string.Create(CultureInfo.InvariantCulture, $"Chip capacity : {new FileInfo(d.FileName).Length >> 20:N0} MB");
    }

    private void BrowseOutput()
    {
        using var d = new FolderBrowserDialog { Description = "File save location", UseDescriptionForTitle = true, SelectedPath = _output.Text };
        if (d.ShowDialog(this) == DialogResult.OK) _output.Text = d.SelectedPath;
    }

    private JobOptions? ReadOptions()
    {
        string? drive = SelectedDrive;
        string source = drive ?? _image.Text.Trim().Trim('"');
        string output = _output.Text.Trim().Trim('"');
        if (output.Length > 0 && !Path.EndsInDirectorySeparator(output)) output += Path.DirectorySeparatorChar;
        string? problem =
            drive == null && !File.Exists(source) ? "Select an existing image file." :
            !Path.IsPathFullyQualified(output) ? "Select the file save location (full path)." :
            // Writing onto the card being recovered would destroy the data.
            drive != null && Path.GetFullPath(output).StartsWith(drive[4..], StringComparison.OrdinalIgnoreCase)
                ? "The save location must not be on the drive being recovered." : null;
        if (problem != null)
        {
            MessageBox.Show(this, problem, "OpenGPR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        return new JobOptions
        {
            SourcePath = source,
            SourceIsImageFile = drive == null,
            OutputDirectory = output,
            Camera = (CameraProfile)_camera.SelectedIndex,
            ChipCapacity = _capacity.Text,
            ClusterStart = _clusterStart.Text.Split(' ')[0], // "16 0x10" means 16
            ClusterSize = _clusterSize.Text.Split(' ')[0],
            ReadStart = _readStart.Text,
            StopOnBlank = _stopOnBlank.Checked,
            SaveFullImage = _saveImage.Checked,
            ShowThumbs = _thumbs.Checked
        };
    }

    private async Task RecoverAsync()
    {
        var options = ReadOptions();
        if (options == null) return;

        using var cts = new CancellationTokenSource();
        _job = cts;
        _lastResult = null;
        SetImages(Array.Empty<string>());
        SetBusy(true);
        ShowProgress(new JobProgress { StatusText = "Starting to scan" });
        try
        {
            Directory.CreateDirectory(options.OutputDirectory);
            var result = await RecoveryEngine.RunAsync(options, new Progress<JobProgress>(ShowProgress), cts.Token);
            _lastResult = result;
            if (result.Completed) _bar.Value = 100;
            _status.Text = result.Cancelled ? "Recovery cancelled"
                : !result.Completed && result.Message.Length > 0 ? result.Message
                : "Recovery complete";
            if (!_cli && !_closeAfterJob) ShowCopyComplete(result, options.OutputDirectory);
        }
        catch (OperationCanceledException) { _status.Text = "Recovery cancelled"; }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
            if (!_closeAfterJob && !_cli) UiTheme.Error(this, "Recovery", ex);
        }
        finally
        {
            _job = null;
            SetBusy(false);
            if (_closeAfterJob) Close();
        }
    }

    private void ShowCopyComplete(JobResult result, string folder)
    {
        int Count(params string[] extensions) => result.Files.Count(f => f.Status == 1 &&
            extensions.Contains(Path.GetExtension(f.Name).TrimStart('.'), StringComparer.OrdinalIgnoreCase));
        string outcome = result.Cancelled ? "The process was cancelled"
            : result.Completed || result.Message.Length == 0 ? "Recovery complete" : result.Message;
        MessageBox.Show(this,
            $"{outcome}\n\nMP4s recovered : {Count("mp4", "mov", "insv", "360")}\n" +
            $"LRVs recovered : {Count("lrv")}\nJPGs recovered : {Count("jpg")}\nFiles saved in : {folder}",
            "Copy complete");
    }

    private void SetBusy(bool busy)
    {
        foreach (var c in new Control[] { _rescan, _output, _browseOutput, _stopOnBlank, _thumbs, _recover,
                     _camera, _capacity, _clusterStart, _clusterSize, _readStart, _logs, _chip,
                     _source, _image, _browseImage })
            c.Enabled = !busy;
        _cancel.Enabled = busy;
        _saveImage.Enabled = !busy && SelectedDrive != null;
        _info.Text = "Scanning the memory chip.\r\n\r\nRecovered files are generated in the later stages; " +
                     "still images of verified videos appear here.";
        _info.Visible = busy && _images.Count == 0;
        _preview.Visible = !_info.Visible;
    }

    private void ShowProgress(JobProgress p)
    {
        var c = p.Counters;
        _bar.Value = Math.Clamp(p.Percent, 0, 100);
        if (p.StatusText.Length > 0) _status.Text = p.StatusText;
        _ftyp.Text = c.Ftyp.ToString();
        _moov.Text = c.Moov.ToString();
        _mdat.Text = c.Mdat.ToString();
        _jpg.Text = c.Jpg.ToString();
        _videos.Text = c.Videos.ToString();
        _frames.Text = c.Frames.ToString();
        _leftFtyp.Text = c.FtypPending.ToString();
        _leftMoov.Text = c.MoovPending.ToString();
        _leftMdat.Text = c.MdatPending.ToString();
        _cameraInfo.Text = p.DetectedCameraName;
        _fat32.Checked = c.Fat32;
        _isExfat.Checked = c.Exfat;
        _foundCluster.Text = c.ClusterSizeSectors > 0 ? c.ClusterSizeSectors.ToString() : "";
        _sector.Text = c.SectorNumber.ToString();
        _duplicates.Text = c.DuplicateClusters.ToString();
        _duplicates.Visible = _duplicatesCaption.Visible = c.DuplicateClusters > 0;

        if (!_thumbs.Checked) return;
        if (p.ThumbnailPaths.Count > 0) SetImages(p.ThumbnailPaths.TakeLast(3).ToArray());
        else if (p.PreviewImagePath != null) SetImages(new[] { p.PreviewImagePath });
    }

    private void SetImages(string[] paths)
    {
        string key = string.Join("|", paths);
        if (key == _imageKey) return;
        _imageKey = key;
        _images.ForEach(i => i.Dispose());
        _images = new();
        foreach (var path in paths)
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var image = Image.FromStream(stream);
                _images.Add(new Bitmap(image)); // copy, so the file is not left locked
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        }
        if (_images.Count > 0) { _info.Visible = false; _preview.Visible = true; }
        _preview.Invalidate();
    }

    private void PaintPreview(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        var area = _preview.ClientRectangle;
        if (_images.Count == 0)
        {
            DrawCamera(g, area);
            return;
        }
        int h = area.Height / _images.Count;
        for (int i = 0; i < _images.Count; i++)
        {
            var img = _images[i];
            float scale = Math.Min((float)area.Width / img.Width, (float)h / img.Height);
            float w = img.Width * scale, ih = img.Height * scale;
            g.DrawImage(img, (area.Width - w) / 2, i * h + (h - ih) / 2, w, ih);
        }
    }

    // Original placeholder artwork: a generic action camera.
    private static void DrawCamera(Graphics g, Rectangle area)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(225, 225, 228));
        g.ScaleTransform(area.Width / 312f, area.Height / 209f);
        using var body = new SolidBrush(Color.FromArgb(40, 42, 46));
        using var dark = new SolidBrush(Color.FromArgb(18, 19, 22));
        using var screen = new SolidBrush(Color.FromArgb(170, 180, 190));
        using var rim = new Pen(Color.FromArgb(90, 94, 100), 5);
        using var red = new Pen(Color.FromArgb(190, 45, 45), 3);
        g.FillRectangle(body, 70, 24, 80, 22);
        g.FillRectangle(body, 38, 40, 240, 140);
        g.DrawEllipse(red, 88, 26, 30, 20);
        g.FillRectangle(screen, 60, 82, 62, 50);
        g.FillRectangle(dark, 160, 56, 108, 108);
        g.FillEllipse(dark, 170, 66, 88, 88);
        g.DrawEllipse(rim, 170, 66, 88, 88);
        g.FillEllipse(Brushes.MidnightBlue, 196, 92, 36, 36);
        g.FillEllipse(Brushes.White, 204, 99, 8, 8);
    }

    private void OpenHelp()
    {
        try { Process.Start(new ProcessStartInfo(HelpUrl) { UseShellExecute = true }); }
        catch (Exception ex) { UiTheme.Error(this, "Help", ex); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_job != null)
        {
            // Let the engine stop cleanly before the process goes away.
            e.Cancel = true;
            _closeAfterJob = true;
            _job.Cancel();
            _status.Text = "Cancelling...";
        }
        base.OnFormClosing(e);
    }
}
