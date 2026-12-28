using OpenGPR.Core;

namespace OpenGPR.App;

/// <summary>"Chip allocation" view of the cluster map.</summary>
internal sealed class ChipAllocationForm : Form
{
    private const int Columns = 100, MaxRows = 50, Cell = 7;

    private static readonly (ClusterCellKind Kind, string Text, Color Color)[] Kinds =
    {
        (ClusterCellKind.Ftyp, "ftyp  (red)", Color.Red),
        (ClusterCellKind.Moov, "moov  (brown)", Color.SaddleBrown),
        (ClusterCellKind.Mdat, "mdat  (blue)", Color.Blue),
        (ClusterCellKind.LowRes, "Low res  (gray)", Color.Gray),
        (ClusterCellKind.Video, "Hi Res  (green)", Color.Green),
        (ClusterCellKind.Photo, "JPEG and WAV  (yellow)", Color.Gold),
        (ClusterCellKind.Other, "Used  (cyan)", Color.DarkTurquoise),
        (ClusterCellKind.Duplicate, "Duplicate  (black)", Color.Black),
        (ClusterCellKind.UnusedFrame, "Unused frames", Color.Magenta)
    };

    // When a square covers several clusters the later entry wins, so rare states stay visible.
    private static readonly ClusterCellKind[] Priority =
    {
        ClusterCellKind.Free, ClusterCellKind.UnusedFrame, ClusterCellKind.Other, ClusterCellKind.LowRes, ClusterCellKind.Video,
        ClusterCellKind.Photo, ClusterCellKind.Mdat, ClusterCellKind.Moov, ClusterCellKind.Ftyp, ClusterCellKind.Duplicate
    };

    private readonly ClusterMapData _map;
    private readonly List<CheckBox> _filters = new();
    private readonly PictureBox _picture = new() { BorderStyle = BorderStyle.FixedSingle };
    private readonly TextBox _clicked = UiTheme.Field();
    private readonly int _perCell; // large chips are downsampled: several clusters per square

    public static void Open(IWin32Window owner, ClusterMapData? map)
    {
        if (map is not { States.Length: > 0 })
        {
            MessageBox.Show(owner, "Run a recovery scan to see how clusters were used", "OpenGPR");
            return;
        }
        using var form = new ChipAllocationForm(map);
        form.ShowDialog(owner);
    }

    private ChipAllocationForm(ClusterMapData map)
    {
        _map = map;
        _perCell = (int)Math.Max(1, (map.States.LongLength + Columns * MaxRows - 1) / (Columns * MaxRows));
        UiTheme.Setup(this, "OpenGPR - Chip allocation", 766, 523);
        StartPosition = FormStartPosition.CenterParent;

        this.Add(_picture, 12, 40, Columns * Cell + 2, MaxRows * Cell + 2);
        this.Add(new Label { Text = "Select any combination to view allocation" }, 12, 16, 300, 18);
        this.Add(new Label { Text = $"Max sector  {map.ClusterStartSector + (long)map.TotalClusters * map.ClusterSizeSectors}" }, 420, 16, 250, 18);

        for (int i = 0; i < Kinds.Length; i++)
        {
            var box = this.Add(new CheckBox { Text = Kinds[i].Text, Checked = true, ForeColor = Kinds[i].Color == Color.Gold ? Color.DarkGoldenrod : Kinds[i].Color },
                18 + i % 3 * 180, 419 + i / 3 * 21, 170, 18);
            box.CheckedChanged += (_, _) => Render();
            _filters.Add(box);
        }
        this.Add(new GroupBox { Text = "Cluster usage" }, 8, 402, 560, 82);
        this.Add(new Label { Text = "Sector number clicked" }, 12, 494, 120, 16);
        this.Add(_clicked, 140, 490, 130, 23);

        var ok = this.Add(new Button { Text = "OK", DialogResult = DialogResult.OK }, 678, 490, 75, 23);
        AcceptButton = CancelButton = ok;
        ResumeLayout(false);
        PerformLayout();

        _picture.SizeMode = PictureBoxSizeMode.StretchImage;
        _picture.MouseClick += (_, e) => ShowSector(e.Location);
        Render();
    }

    private void ShowSector(Point p)
    {
        int column = p.X * Columns / _picture.ClientSize.Width, row = p.Y * MaxRows / _picture.ClientSize.Height;
        long cluster = (long)(row * Columns + column) * _perCell;
        if (cluster < _map.States.Length)
            _clicked.Text = (_map.ClusterStartSector + cluster * _map.ClusterSizeSectors).ToString();
    }

    private static int Rank(byte state) => Array.IndexOf(Priority, (ClusterCellKind)state);

    private void Render()
    {
        var shown = new Dictionary<byte, Color>();
        for (int i = 0; i < Kinds.Length; i++)
            if (_filters[i].Checked) shown[(byte)Kinds[i].Kind] = Kinds[i].Color;

        var bitmap = new Bitmap(Columns * Cell, MaxRows * Cell);
        using (var g = Graphics.FromImage(bitmap))
        {
            byte[] states = _map.States;
            for (int i = 0, n = 0; i < states.Length; i += _perCell, n++)
            {
                byte state = 0;
                for (int j = i; j < Math.Min(i + _perCell, states.Length); j++)
                    if (shown.ContainsKey(states[j]) && Rank(states[j]) > Rank(state)) state = states[j];
                using var brush = new SolidBrush(shown.GetValueOrDefault(state, Color.Gainsboro));
                g.FillRectangle(brush, n % Columns * Cell, n / Columns * Cell, Cell - 1, Cell - 1);
            }
        }
        _picture.Image?.Dispose();
        _picture.Image = bitmap;
    }
}
