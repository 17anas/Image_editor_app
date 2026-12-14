using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Safelight;

// ───────────────────────── Licensing (keys are compatible with safelight_pro.py) ─────────────────────────
public sealed class LicenseException : Exception { public LicenseException(string m) : base(m) { } }
public sealed record LicenseInfo(string Email, string Tier, long Expires);

public static class Lic
{
    static readonly Dictionary<string, int> Tiers = new() { ["pro"] = 1, ["studio"] = 2 };
    public static string Secret = Environment.GetEnvironmentVariable("SAFELIGHT_SECRET") ?? "change-me-before-selling";
    public static LicenseInfo? Current;

    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static byte[] UnB64(string s) { s = s.Replace('-', '+').Replace('_', '/'); s += new string('=', (4 - s.Length % 4) % 4); return Convert.FromBase64String(s); }
    static string Sign(string body)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        return Convert.ToHexString(h.ComputeHash(Encoding.UTF8.GetBytes(body))).ToLowerInvariant()[..20];
    }

    public static string Make(string email, string tier = "pro", int days = 365)
    {
        long x = DateTimeOffset.UtcNow.AddDays(days).ToUnixTimeSeconds();
        var json = $"{{\"e\":{JsonSerializer.Serialize(email)},\"t\":\"{tier}\",\"x\":{x}}}";
        var body = B64(Encoding.UTF8.GetBytes(json));
        return $"SAFE.{body}.{Sign(body)}";
    }

    public static LicenseInfo? Verify(string? key)
    {
        try
        {
            var p = (key ?? "").Trim().Split('.');
            if (p.Length != 3 || p[0] != "SAFE") return null;
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(p[2]), Encoding.ASCII.GetBytes(Sign(p[1])))) return null;
            using var d = JsonDocument.Parse(UnB64(p[1]));
            var r = d.RootElement; var t = r.GetProperty("t").GetString()!; long x = r.GetProperty("x").GetInt64();
            if (!Tiers.ContainsKey(t) || x <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
            return new LicenseInfo(r.GetProperty("e").GetString() ?? "", t, x);
        }
        catch { return null; }
    }

    public static bool Set(string? key) { Current = Verify(key); return Current != null; }
    public static bool Has(string tier) => Current != null && Tiers[Current.Tier] >= Tiers[tier];
    public static void Require(string tier, string what)
    {
        if (!Has(tier)) throw new LicenseException($"{what} needs a Safelight {char.ToUpper(tier[0]) + tier[1..]} license");
    }
}

// ───────────────────────── Float image ─────────────────────────
public sealed class Img
{
    public int W, H;
    public float[] D;      // RGB interleaved, 0..1
    public float[]? A;     // optional alpha

    public Img(int w, int h) { W = w; H = h; D = new float[w * h * 3]; }

    public static Img FromBitmap(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        using var b = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(b)) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImage(src, new Rectangle(0, 0, w, h)); }
        var bd = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int stride = bd.Stride; var buf = new byte[stride * h];
        Marshal.Copy(bd.Scan0, buf, 0, buf.Length); b.UnlockBits(bd);
        var im = new Img(w, h);
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                int s = y * stride + x * 4, i = (y * w + x) * 3;
                im.D[i] = buf[s + 2] / 255f; im.D[i + 1] = buf[s + 1] / 255f; im.D[i + 2] = buf[s] / 255f;
            }
        });
        bool hasA = false;
        for (int y = 0; y < h && !hasA; y++) for (int x = 0; x < w; x++) if (buf[y * stride + x * 4 + 3] < 255) { hasA = true; break; }
        if (hasA)
        {
            im.A = new float[w * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) im.A[y * w + x] = buf[y * stride + x * 4 + 3] / 255f;
        }
        return im;
    }

    public Bitmap ToBitmap()
    {
        var b = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        var bd = b.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        int stride = bd.Stride; var buf = new byte[stride * H];
        Parallel.For(0, H, y =>
        {
            for (int x = 0; x < W; x++)
            {
                int s = y * stride + x * 4, i = (y * W + x) * 3;
                buf[s + 2] = Q(D[i]); buf[s + 1] = Q(D[i + 1]); buf[s] = Q(D[i + 2]);
                buf[s + 3] = A == null ? (byte)255 : Q(A[y * W + x]);
            }
        });
        Marshal.Copy(buf, 0, bd.Scan0, buf.Length); b.UnlockBits(bd);
        return b;
    }
    static byte Q(float v) => (byte)(Math.Clamp(v, 0f, 1f) * 255f + .5f);
}

// ───────────────────────── Operations ─────────────────────────
public static class Engine
{
    public static readonly string[] Order = { "auto", "denoise", "hdr", "sharpen", "lut", "portrait", "tiltshift", "upscale", "watermark", "cutout" };

    static readonly Dictionary<string, Func<Img, object, Img>> Table = new()
    {
        ["auto"] = (i, a) => Auto(i, Num(a)),
        ["denoise"] = (i, a) => { Lic.Require("pro", "Denoise"); return Denoise(i, Num(a)); },
        ["hdr"] = (i, a) => { Lic.Require("pro", "HDR look"); return Hdr(i, Num(a)); },
        ["sharpen"] = (i, a) => { Lic.Require("pro", "Smart sharpen"); return Sharpen(i, Num(a), 1.5, .02); },
        ["lut"] = (i, a) => { Lic.Require("pro", "LUT grading"); return Lut(i, (string)a); },
        ["portrait"] = (i, a) => { Lic.Require("pro", "Portrait blur"); return Portrait(i, Num(a)); },
        ["tiltshift"] = (i, a) => { Lic.Require("pro", "Tilt-shift"); return Tilt(i, Num(a)); },
        ["upscale"] = (i, a) => { Lic.Require("pro", "Upscale"); return Upscale(i, Num(a)); },
        ["watermark"] = (i, a) => { Lic.Require("pro", "Watermark"); return Watermark(i, (string)a); },
        ["cutout"] = (i, a) => { Lic.Require("pro", "Background removal"); return Cutout(i, Num(a)); },
    };

    static double Num(object o) => Convert.ToDouble(o, CultureInfo.InvariantCulture);

    public static Img Run(Img src, List<(string key, object arg)> steps, bool skipUpscale = false)
    {
        var im = src;
        foreach (var (k, a) in steps) { if (skipUpscale && k == "upscale") continue; im = Table[k](im, a); }
        return im;
    }

    // ---- helpers
    static float Lum(float[] d, int i) => .2126f * d[i] + .7152f * d[i + 1] + .0722f * d[i + 2];
    static float[] Plane(Img im, int c) { var p = new float[im.W * im.H]; for (int i = 0; i < p.Length; i++) p[i] = im.D[i * 3 + c]; return p; }
    static float[] LumPlane(Img im) { var p = new float[im.W * im.H]; for (int i = 0; i < p.Length; i++) p[i] = Lum(im.D, i * 3); return p; }
    static Img Copy(Img s) { var c = new Img(s.W, s.H); Array.Copy(s.D, c.D, s.D.Length); c.A = s.A == null ? null : (float[])s.A.Clone(); return c; }

    static void BoxH(float[] s, float[] d, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, h, y =>
        {
            int o = y * w; float acc = 0;
            for (int i = -r; i <= r; i++) acc += s[o + Math.Clamp(i, 0, w - 1)];
            for (int x = 0; x < w; x++) { d[o + x] = acc * inv; acc += s[o + Math.Min(x + r + 1, w - 1)] - s[o + Math.Max(x - r, 0)]; }
        });
    }
    static void BoxV(float[] s, float[] d, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, w, x =>
        {
            float acc = 0;
            for (int i = -r; i <= r; i++) acc += s[Math.Clamp(i, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++) { d[y * w + x] = acc * inv; acc += s[Math.Min(y + r + 1, h - 1) * w + x] - s[Math.Max(y - r, 0) * w + x]; }
        });
    }
    /// Gaussian approximation: three box-blur passes in each direction.
    public static float[] Blur(float[] p, int w, int h, double sigma)
    {
        int r = (int)Math.Max(1, Math.Round(sigma * .75));
        var a = (float[])p.Clone(); var b = new float[p.Length];
        for (int k = 0; k < 3; k++) { BoxH(a, b, w, h, r); BoxV(b, a, w, h, r); }
        return a;
    }
    static Img BlurImg(Img im, double sigma)
    {
        var o = new Img(im.W, im.H) { A = im.A };
        for (int c = 0; c < 3; c++)
        {
            var bp = Blur(Plane(im, c), im.W, im.H, sigma);
            for (int i = 0; i < bp.Length; i++) o.D[i * 3 + c] = bp[i];
        }
        return o;
    }
    static Img Mix(Img a, Img b, float[] m)
    {
        var o = Copy(a);
        Parallel.For(0, a.W * a.H, i => { float t = m[i]; for (int c = 0; c < 3; c++) o.D[i * 3 + c] = a.D[i * 3 + c] + (b.D[i * 3 + c] - a.D[i * 3 + c]) * t; });
        return o;
    }
    static float Pct(float[] a, double q)
    {
        int step = Math.Max(1, a.Length / 200000); var s = new List<float>();
        for (int i = 0; i < a.Length; i += step) s.Add(a[i]);
        s.Sort(); return s[(int)Math.Min(s.Count - 1, s.Count * q)];
    }

    // ---- free
    static Img Auto(Img im, double st)
    {
        var hist = new int[256]; foreach (var v in im.D) hist[(int)Math.Clamp(v * 255f, 0, 255)]++;
        long tot = im.D.Length, c = 0; double lo = 0, hi = 1;
        for (int i = 0; i < 256; i++) { c += hist[i]; if (c >= tot * .005) { lo = i / 255.0; break; } }
        c = 0; for (int i = 0; i < 256; i++) { c += hist[i]; if (c >= tot * .995) { hi = i / 255.0; break; } }
        double span = Math.Max(hi - lo, 1e-3); var o = Copy(im); int n = im.W * im.H;
        double mid = 0;
        for (int i = 0; i < o.D.Length; i++) o.D[i] = (float)Math.Clamp((o.D[i] - lo) / span, 0, 1);
        for (int i = 0; i < n; i++) mid += Lum(o.D, i * 3);
        mid = Math.Clamp(mid / n, .02, .98); double gam = Math.Log(.46) / Math.Log(mid);
        Parallel.For(0, n, i =>
        {
            int j = i * 3; float r = MathF.Pow(o.D[j], (float)gam), g = MathF.Pow(o.D[j + 1], (float)gam), b = MathF.Pow(o.D[j + 2], (float)gam);
            float l = .2126f * r + .7152f * g + .0722f * b, sat = MathF.Max(r, MathF.Max(g, b)) - MathF.Min(r, MathF.Min(g, b)), k = 1 + .25f * (1 - sat);
            float[] v = { l + (r - l) * k, l + (g - l) * k, l + (b - l) * k };
            for (int q = 0; q < 3; q++) o.D[j + q] = im.D[j + q] + (v[q] - im.D[j + q]) * (float)st;
        });
        return o;
    }

    // ---- pro
    static Img Hdr(Img im, double amount)
    {
        int n = im.W * im.H; var L = new float[n]; for (int i = 0; i < n; i++) L[i] = Lum(im.D, i * 3) + 1e-4f;
        var bs = Blur(L, im.W, im.H, Math.Max(im.W, im.H) / 60.0);
        var o = new float[n];
        for (int i = 0; i < n; i++) { float b = bs[i] + 1e-4f; o[i] = MathF.Exp(.65f * MathF.Log(b) + (1 + (float)amount) * (MathF.Log(L[i]) - MathF.Log(b))); }
        float mx = Math.Max(Pct(o, .997), 1e-4f); var r = Copy(im);
        Parallel.For(0, n, i => { float k = o[i] / mx / L[i]; for (int c = 0; c < 3; c++) r.D[i * 3 + c] = Math.Clamp(im.D[i * 3 + c] * k, 0f, 1f); });
        return r;
    }

    static Img Denoise(Img im, double s)
    {
        int n = im.W * im.H; var Y = LumPlane(im); var cb = new float[n]; var cr = new float[n];
        for (int i = 0; i < n; i++) { cb[i] = im.D[i * 3 + 2] - Y[i]; cr[i] = im.D[i * 3] - Y[i]; }
        cb = Blur(cb, im.W, im.H, 1 + 5 * s); cr = Blur(cr, im.W, im.H, 1 + 5 * s);
        var ys = Blur(Y, im.W, im.H, 1.0); var o = Copy(im); float w = (float)Math.Min(1, s) * .6f;
        Parallel.For(0, n, i =>
        {
            float y = Y[i] + (ys[i] - Y[i]) * w, r = y + cr[i], b = y + cb[i], g = (y - .2126f * r - .0722f * b) / .7152f;
            o.D[i * 3] = Math.Clamp(r, 0f, 1f); o.D[i * 3 + 1] = Math.Clamp(g, 0f, 1f); o.D[i * 3 + 2] = Math.Clamp(b, 0f, 1f);
        });
        return o;
    }

    static Img Sharpen(Img im, double amount, double radius, double th)
    {
        var L = LumPlane(im); var bl = Blur(L, im.W, im.H, radius); var o = Copy(im);
        Parallel.For(0, L.Length, i =>
        {
            float d = L[i] - bl[i]; if (MathF.Abs(d) <= th) return; d *= (float)amount * 2.5f;
            for (int c = 0; c < 3; c++) o.D[i * 3 + c] = Math.Clamp(im.D[i * 3 + c] + d, 0f, 1f);
        });
        return o;
    }

    static Img Upscale(Img im, double f)
    {
        if (f <= 1.001) return im;
        using var src = im.ToBitmap(); int nw = (int)(im.W * f), nh = (int)(im.H * f);
        using var big = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(big)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.DrawImage(src, 0, 0, nw, nh); }
        return Sharpen(Img.FromBitmap(big), .5, 1.2 * f / 2, .015);
    }

    static Img Portrait(Img im, double radius)
    {
        int w = im.W, h = im.H; var m = new float[w * h];
        Parallel.For(0, h, y => { for (int x = 0; x < w; x++) { double dx = ((double)x / w - .5) / .32, dy = ((double)y / h - .45) / (.32 * 1.3); m[y * w + x] = (float)Math.Clamp(Math.Sqrt(dx * dx + dy * dy) - .8, 0, 1); } });
        return Mix(im, BlurImg(im, radius), Blur(m, w, h, w / 40.0));
    }

    static Img Tilt(Img im, double radius)
    {
        int w = im.W, h = im.H; var m = new float[w * h];
        Parallel.For(0, h, y => { float v = (float)Math.Clamp(Math.Abs((double)y / h - .5) / .18 - 1, 0, 1); for (int x = 0; x < w; x++) m[y * w + x] = v; });
        return Mix(im, BlurImg(im, radius), m);
    }

    static Img Cutout(Img im, double tol)
    {
        int w = im.W, h = im.H; float t = (float)(tol / 255.0); var bg = new bool[w * h]; var st = new Stack<int>();
        foreach (int seed in new[] { 0, w - 1, (h - 1) * w, h * w - 1 })
        {
            if (bg[seed]) continue; int s3 = seed * 3; float r0 = im.D[s3], g0 = im.D[s3 + 1], b0 = im.D[s3 + 2];
            bg[seed] = true; st.Push(seed);
            while (st.Count > 0)
            {
                int p = st.Pop(), x = p % w, y = p / w;
                for (int k = 0; k < 4; k++)
                {
                    int nx = x + (k == 0 ? 1 : k == 1 ? -1 : 0), ny = y + (k == 2 ? 1 : k == 3 ? -1 : 0);
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    int q = ny * w + nx; if (bg[q]) continue; int j = q * 3;
                    if (MathF.Abs(im.D[j] - r0) <= t && MathF.Abs(im.D[j + 1] - g0) <= t && MathF.Abs(im.D[j + 2] - b0) <= t) { bg[q] = true; st.Push(q); }
                }
            }
        }
        var a = new float[w * h]; for (int i = 0; i < a.Length; i++) a[i] = bg[i] ? 0f : 1f;
        var o = Copy(im); o.A = Blur(a, w, h, 1.5); return o;
    }

    static Img Watermark(Img im, string text)
    {
        using var bmp = im.ToBitmap();
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            using var f = new Font("Segoe UI", Math.Max(14, bmp.Width / 28), FontStyle.Bold, GraphicsUnit.Pixel);
            var sz = g.MeasureString(text, f); float mg = bmp.Width / 40f; var pt = new PointF(bmp.Width - sz.Width - mg, bmp.Height - sz.Height - mg);
            using var sh = new SolidBrush(Color.FromArgb(90, 0, 0, 0)); using var br = new SolidBrush(Color.FromArgb(170, 255, 255, 255));
            g.DrawString(text, f, sh, pt.X + 1.5f, pt.Y + 1.5f); g.DrawString(text, f, br, pt);
        }
        return Img.FromBitmap(bmp);
    }

    /// Applies a .cube 3D LUT with trilinear interpolation.
    static Img Lut(Img im, string path)
    {
        int size = 0; var vals = new List<float>();
        foreach (var ln in File.ReadLines(path))
        {
            var p = ln.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0 || p[0].StartsWith('#')) continue;
            if (p[0] == "LUT_3D_SIZE") size = int.Parse(p[1], CultureInfo.InvariantCulture);
            else if (p.Length == 3 && (char.IsDigit(p[0][0]) || p[0][0] == '-' || p[0][0] == '.'))
                foreach (var s in p) vals.Add(float.Parse(s, CultureInfo.InvariantCulture));
        }
        if (size < 2 || vals.Count < size * size * size * 3) throw new InvalidDataException("Not a valid 3D .cube LUT file.");
        var lut = vals.ToArray(); var o = Copy(im); int sm = size - 1;
        Parallel.For(0, im.W * im.H, i =>
        {
            float[] f = new float[3]; int[] i0 = new int[3];
            for (int c = 0; c < 3; c++) { float v = Math.Clamp(im.D[i * 3 + c], 0f, 1f) * sm; i0[c] = Math.Min((int)v, size - 2); f[c] = v - i0[c]; }
            float r = 0, g = 0, b = 0;
            for (int db = 0; db < 2; db++) for (int dg = 0; dg < 2; dg++) for (int dr = 0; dr < 2; dr++)
            {
                float w = (dr == 1 ? f[0] : 1 - f[0]) * (dg == 1 ? f[1] : 1 - f[1]) * (db == 1 ? f[2] : 1 - f[2]);
                int k = (((i0[2] + db) * size + i0[1] + dg) * size + i0[0] + dr) * 3;
                r += w * lut[k]; g += w * lut[k + 1]; b += w * lut[k + 2];
            }
            o.D[i * 3] = r; o.D[i * 3 + 1] = g; o.D[i * 3 + 2] = b;
        });
        return o;
    }
}
