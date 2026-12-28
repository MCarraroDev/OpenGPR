namespace OpenGPR.App;

internal static class UiTheme
{
    public static void Setup(Form f, string title, int clientWidth, int clientHeight)
    {
        f.SuspendLayout();
        f.Font = new Font("Microsoft Sans Serif", 8.25f);
        f.AutoScaleDimensions = new SizeF(96, 96);
        f.AutoScaleMode = AutoScaleMode.Dpi;
        f.Text = title;
        f.ClientSize = new Size(clientWidth, clientHeight);
        f.FormBorderStyle = FormBorderStyle.FixedDialog;
        f.MaximizeBox = f.MinimizeBox = false;
        f.ShowIcon = false;
        f.StartPosition = FormStartPosition.CenterScreen;
    }

    public static T Add<T>(this Control parent, T control, int x, int y, int w, int h) where T : Control
    {
        control.SetBounds(x, y, w, h);
        control.TabIndex = parent.Controls.Count;
        parent.Controls.Add(control);
        return control;
    }

    public static TextBox Field(bool readOnly = true, string text = "") =>
        new() { AutoSize = false, ReadOnly = readOnly, Text = text, TabStop = !readOnly };

    public static void Error(IWin32Window owner, string what, Exception ex) =>
        MessageBox.Show(owner,
            ex is NotImplementedException ? $"{what}: not available yet in this build of the core library." : $"{what}: {ex.Message}",
            "OpenGPR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
