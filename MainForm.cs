using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Safelight;

static class Program
{
    [STAThread]
    static void Main() { ApplicationConfiguration.Initialize(); Application.Run(new MainForm()); }
}

public sealed class MainForm : Form
{
    sealed record Tool(string Key, string Label, double Min, double Max, double Def, bool Pro);
    static readonly Tool[] Tools =
    {
        new("auto", "Auto enhance", 0, 1, 1, false),
        new("denoise", "Denoise  ★", 0, 1, .5, true),
        new("hdr", "HDR look  ★", 0, 1.5, .6, true),
        new("sharpen", "Smart sharpen  ★", 0, 1, .6, true),
        new("portrait", "Portrait blur  ★", 4, 40, 18, true),
        new("tiltshift", "Tilt-shift  ★", 4, 30, 14, true),
        new("upscale", "Upscale on save  ★", 1, 4, 2, true),
        new("cutout", "Remove background  ★", 10, 90, 40, true),
    };

    static readonly Color Bg = ColorTranslator.FromHtml("#17181c"), Pn = ColorTranslator.FromHtml("#1f2127"),
        Tx = ColorTranslator.FromHtml("#eceae4"), Mu = ColorTranslator.FromHtml("#8d909a"), Ac = ColorTranslator.FromHtml("#ff8a3d");
    static readonly string LicPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Safelight", "license.txt");

    readonly Dictionary<string, (CheckBox on, TrackBar tb, Tool t)> ctl = new();
    readonly PictureBox pic = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = ColorTranslator.FromHtml("#0f1013") };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 26, ForeColor = Mu, BackColor = Pn, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(10, 0, 0, 0) };
    readonly TextBox wm = new(), keyBox = new() { UseSystemPasswordChar = true };
    readonly Label licLbl = new() { AutoSize = false, Height = 44, ForeColor = Mu };
    readonly System.Windows.Forms.Timer debounce = new() { Interval = 120 };
    Bitmap? srcBmp, smallBmp, outBmp; Img? small; int gen; bool comparing, guard; string? lutPath;

    public MainForm()
    {
        Text = "Safelight"; Size = new Size(1280, 800); MinimumSize = new Size(960, 620); BackColor = Bg; ForeColor = Tx; Font = new Font("Segoe UI", 9.5f);
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, BackColor = Pn, Padding = new Padding(8, 8, 0, 0) };
        top.Controls.Add(new Label { Text = "● Safelight", AutoSize = true, Font = new Font("Segoe UI", 13, FontStyle.Bold), Margin = new Padding(4, 3, 20, 0) });
        top.Controls.Add(Btn("Open photo", Open)); top.Controls.Add(Btn("Reset", Reset));
        var cmp = Btn("Hold to compare", null);
        cmp.MouseDown += (_, _) => Compare(true); cmp.MouseUp += (_, _) => Compare(false); top.Controls.Add(cmp);
        top.Controls.Add(Btn("Save…", Save, true)); top.Controls.Add(Btn("Batch folder…", Batch));

        var side = new Panel { Dock = DockStyle.Right, Width = 310, BackColor = Pn, AutoScroll = true, Padding = new Padding(12) };
        int y = 8;
        foreach (var t in Tools)
        {
            var cb = new CheckBox { Text = t.Label, Location = new Point(12, y), AutoSize = true, ForeColor = Tx };
            var tb = new TrackBar { Minimum = 0, Maximum = 100, TickStyle = TickStyle.None, Location = new Point(8, y + 22), Width = 280, Height = 28, Value = (int)Math.Round((t.Def - t.Min) / (t.Max - t.Min) * 100) };
            cb.CheckedChanged += (_, _) => OnToggle(t, cb); tb.ValueChanged += (_, _) => { if (cb.Checked) Changed(); };
            ctl[t.Key] = (cb, tb, t); side.Controls.AddRange(new Control[] { cb, tb }); y += 56;
        }
        side.Controls.Add(new Label { Text = "Watermark text  ★", Location = new Point(12, y + 4), AutoSize = true }); y += 26;
        wm.Location = new Point(12, y); wm.Width = 276; wm.BackColor = Bg; wm.ForeColor = Tx; wm.TextChanged += (_, _) => { if (Lic.Has("pro")) Changed(); }; side.Controls.Add(wm); y += 34;
        var lut = Btn("Apply .cube LUT  ★", PickLut); lut.Location = new Point(12, y); lut.Width = 276; side.Controls.Add(lut); y += 50;
        keyBox.Location = new Point(12, y + 18); keyBox.Width = 276; keyBox.BackColor = Bg; keyBox.ForeColor = Tx;
        side.Controls.Add(new Label { Text = "License key", Location = new Point(12, y), AutoSize = true, ForeColor = Mu }); side.Controls.Add(keyBox);
        var act = Btn("Activate", () => ActivateLicense(false)); act.Location = new Point(12, y + 50); act.Width = 276; side.Controls.Add(act);
        licLbl.Location = new Point(12, y + 90); licLbl.Width = 276; side.Controls.Add(licLbl);

        Controls.Add(pic); Controls.Add(side); Controls.Add(top); Controls.Add(status);
        status.Text = "Open a photo to begin."; ShowFree();
        debounce.Tick += (_, _) => { debounce.Stop(); Render(); };
        KeyPreview = true; KeyDown += (_, e) => { if (e.KeyCode == Keys.Oem5) Compare(true); }; KeyUp += (_, e) => { if (e.KeyCode == Keys.Oem5) Compare(false); };
        try { if (File.Exists(LicPath)) { keyBox.Text = File.ReadAllText(LicPath).Trim(); ActivateLicense(true); } } catch { }
    }

    void UI(Action a) => BeginInvoke(a);

    Button Btn(string text, Action? click, bool accent = false)
    {
        var b = new Button { Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = accent ? Color.FromArgb(26, 13, 2) : Tx, BackColor = accent ? Ac : Pn, Padding = new Padding(8, 3, 8, 3), Margin = new Padding(3, 0, 3, 0), Cursor = Cursors.Hand };
        b.FlatAppearance.BorderColor = accent ? Ac : ColorTranslator.FromHtml("#31343c");
        if (click != null) b.Click += (_, _) => click(); return b;
    }

    // ───────────── licensing
    void ShowFree() { licLbl.ForeColor = Mu; licLbl.Text = "Free plan: Auto enhance, exports capped at 1920px with a small watermark."; }
    void ActivateLicense(bool silent)
    {
        if (Lic.Set(keyBox.Text))
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(LicPath)!); File.WriteAllText(LicPath, keyBox.Text.Trim()); } catch { }
            licLbl.ForeColor = Ac; licLbl.Text = $"{char.ToUpper(Lic.Current!.Tier[0])}{Lic.Current.Tier[1..]} license · {Lic.Current.Email}";
        }
        else { ShowFree(); if (!silent) MessageBox.Show(this, "That key is invalid or expired.", "License"); }
        Changed();
    }
    void Upsell(string what) => MessageBox.Show(this, $"{what} is a Pro feature. Enter a license key in the side panel to unlock it.", "Safelight Pro");

    void OnToggle(Tool t, CheckBox cb)
    {
        if (guard) return;
        if (cb.Checked && t.Pro && !Lic.Has("pro")) { guard = true; cb.Checked = false; guard = false; Upsell(t.Label.Replace("★", "").Trim()); return; }
        Changed();
    }
    void PickLut()
    {
        if (!Lic.Has("pro")) { Upsell("LUT color grading"); return; }
        using var d = new OpenFileDialog { Filter = "Cube LUT|*.cube" };
        if (d.ShowDialog(this) == DialogResult.OK) { lutPath = d.FileName; Changed(); }
    }

    // ───────────── pipeline
    List<(string, object)> Steps(double scale)
    {
        var s = new List<(string, object)>();
        foreach (var k in Engine.Order)
        {
            if (k == "lut") { if (lutPath != null) s.Add((k, lutPath)); continue; }
            if (k == "watermark") { if (wm.Text.Trim().Length > 0) s.Add((k, wm.Text.Trim())); continue; }
            var (on, tb, t) = ctl[k]; if (!on.Checked) continue;
            double v = t.Min + tb.Value / 100.0 * (t.Max - t.Min);
            if (k is "portrait" or "tiltshift") v *= scale;
            s.Add((k, v));
        }
        return s;
    }

    void Changed() { if (small == null) return; debounce.Stop(); debounce.Start(); }

    async void Render()
    {
        if (small == null || srcBmp == null) return;
        int g = ++gen; var steps = Steps(small.W / (double)srcBmp.Width); var sm = small; status.Text = "Processing…";
        try
        {
            var r = await Task.Run(() => Engine.Run(sm, steps, skipUpscale: true));
            if (g != gen) return;
            var nb = r.ToBitmap(); var old = outBmp; outBmp = nb; if (!comparing) pic.Image = nb; old?.Dispose();
            status.Text = $"{srcBmp.Width}×{srcBmp.Height}px";
        }
        catch (LicenseException e) { if (g == gen) status.Text = e.Message; }
        catch (Exception e) { if (g == gen) status.Text = "Error: " + e.Message; }
    }

    void Compare(bool on) { comparing = on; if (smallBmp != null) pic.Image = on ? smallBmp : (outBmp ?? smallBmp); }

    // ───────────── files
    static void FixOrientation(Bitmap b)
    {
        if (!b.PropertyIdList.Contains(0x0112)) return;
        switch (b.GetPropertyItem(0x0112)!.Value![0])
        {
            case 3: b.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
            case 6: b.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
            case 8: b.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
        }
    }

    void Open()
    {
        using var d = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.gif" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var tmp = new Bitmap(d.FileName); var b = new Bitmap(tmp); FixOrientation(b);
            double r = Math.Min(1.0, 1100.0 / Math.Max(b.Width, b.Height));
            var sb = new Bitmap(b, Math.Max(1, (int)(b.Width * r)), Math.Max(1, (int)(b.Height * r)));
            srcBmp?.Dispose(); srcBmp = b; smallBmp?.Dispose(); smallBmp = sb; small = Img.FromBitmap(sb);
            outBmp?.Dispose(); outBmp = null; pic.Image = smallBmp; Render();
        }
        catch (Exception e) { MessageBox.Show(this, "Could not open that file.\n" + e.Message, "Open"); }
    }

    void Reset()
    {
        guard = true;
        foreach (var (on, tb, t) in ctl.Values) { on.Checked = false; tb.Value = (int)Math.Round((t.Def - t.Min) / (t.Max - t.Min) * 100); }
        guard = false; lutPath = null; wm.Text = ""; Changed();
    }

    static Bitmap FreeMark(Bitmap src)
    {
        double r = Math.Min(1.0, 1920.0 / Math.Max(src.Width, src.Height));
        var b = new Bitmap(Math.Max(1, (int)(src.Width * r)), Math.Max(1, (int)(src.Height * r)), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(b);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(src, 0, 0, b.Width, b.Height);
        using var f = new Font("Segoe UI", Math.Max(14, b.Width / 40), FontStyle.Bold, GraphicsUnit.Pixel);
        const string t = "Edited with Safelight"; var sz = g.MeasureString(t, f);
        g.DrawString(t, f, Brushes.White, b.Width - sz.Width - 16, b.Height - sz.Height - 16); return b;
    }

    static void SaveBitmap(Bitmap bmp, string path)
    {
        if (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            using var flat = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(flat)) { g.Clear(Color.White); g.DrawImage(bmp, 0, 0, bmp.Width, bmp.Height); }
            var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ps = new EncoderParameters(1); ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
            flat.Save(path, enc, ps);
        }
        else bmp.Save(path, ImageFormat.Png);
    }

    void Save()
    {
        if (srcBmp == null) { MessageBox.Show(this, "Open a photo first.", "Save"); return; }
        using var d = new SaveFileDialog { Filter = "JPEG|*.jpg|PNG|*.png", DefaultExt = "jpg" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var path = d.FileName; var steps = Steps(1.0); var src = srcBmp; status.Text = "Exporting full resolution…";
        Task.Run(() =>
        {
            try
            {
                using var bmp = Engine.Run(Img.FromBitmap(src), steps).ToBitmap();
                if (Lic.Has("pro")) SaveBitmap(bmp, path); else { using var m = FreeMark(bmp); SaveBitmap(m, path); }
                UI(() => status.Text = "Saved " + path);
            }
            catch (Exception e) { UI(() => status.Text = "Export failed: " + e.Message); }
        });
    }

    void Batch()
    {
        if (!Lic.Has("studio")) { Upsell("Batch processing (Studio plan)"); return; }
        using var a = new FolderBrowserDialog { Description = "Folder with photos" }; if (a.ShowDialog(this) != DialogResult.OK) return;
        using var b = new FolderBrowserDialog { Description = "Output folder" }; if (b.ShowDialog(this) != DialogResult.OK) return;
        var ext = new[] { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff" };
        var files = Directory.GetFiles(a.SelectedPath).Where(f => ext.Contains(Path.GetExtension(f).ToLowerInvariant())).ToArray();
        var steps = Steps(1.0); var outDir = b.SelectedPath; int done = 0;
        Task.Run(() =>
        {
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 2 }, f =>
            {
                try
                {
                    using var bm = new Bitmap(f); FixOrientation(bm);
                    using var o = Engine.Run(Img.FromBitmap(bm), steps).ToBitmap();
                    var name = Path.GetFileNameWithoutExtension(f) + (steps.Any(s => s.Item1 == "cutout") ? ".png" : Path.GetExtension(f));
                    SaveBitmap(o, Path.Combine(outDir, name));
                }
                catch { }
                int n = Interlocked.Increment(ref done); UI(() => status.Text = $"Batch {n}/{files.Length}");
            });
            UI(() => status.Text = $"Batch finished: {files.Length} files");
        });
    }
}
