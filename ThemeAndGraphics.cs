using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Microsoft.Win32;

namespace TaskbarPlayer;

static class ThemeAndGraphics
{
    static readonly Lazy<HashSet<string>> InstalledFonts = new(() =>
        FontFamily.Families.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));

    public static Font PickFont(string[] names, float size, FontStyle style = FontStyle.Regular)
    {
        var set = InstalledFonts.Value;
        foreach (var n in names)
            if (set.Contains(n))
                return new Font(n, size, style);
        return new Font(SystemFonts.MessageBoxFont!.FontFamily, size, style);
    }

    public static bool IsLightTheme(ThemeOverride mode) => mode switch
    {
        ThemeOverride.Light => true,
        ThemeOverride.Dark => false,
        _ => IsSystemLightTheme()
    };

    static bool IsSystemLightTheme()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    public static Color SystemAccent()
    {
        try
        {
            NativeMethods.DwmGetColorizationColor(out uint c, out _);
            return Color.FromArgb(255, (int)(c >> 16) & 255, (int)(c >> 8) & 255, (int)c & 255);
        }
        catch { return Color.FromArgb(0, 120, 212); }
    }

    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t),
            (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    /// <summary>
    /// Adjusts an accent color so it has strong contrast and looks vivid in Light or Dark mode.
    /// </summary>
    public static Color AdjustAccentForTheme(Color c, bool light)
    {
        float b = c.GetBrightness();
        if (light)
        {
            if (b > 0.56f) c = Mix(c, Color.Black, Math.Min(0.55, (b - 0.56) * 1.4 + 0.18));
        }
        else
        {
            if (b < 0.45f) c = Mix(c, Color.White, Math.Min(0.55, (0.45 - b) * 1.4 + 0.18));
        }
        return c;
    }

    /// <summary>
    /// Extracts a vibrant, representative accent color using hue-bucketed scoring
    /// (avoids muddy grey/brown averages when covers have complementary colors).
    /// </summary>
    public static Color ExtractVibrantColor(Bitmap src)
    {
        const int Size = 32;
        using var small = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(src, 0, 0, Size, Size);
        }

        const int Buckets = 24;
        var sumR = new double[Buckets];
        var sumG = new double[Buckets];
        var sumB = new double[Buckets];
        var sumW = new double[Buckets];

        double fallbackR = 0, fallbackG = 0, fallbackB = 0, fallbackW = 0;

        var data = small.LockBits(new Rectangle(0, 0, Size, Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int bytes = Math.Abs(data.Stride) * Size;
            byte[] buf = new byte[bytes];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, bytes);

            for (int y = 0; y < Size; y++)
            {
                int row = y * data.Stride;
                for (int x = 0; x < Size; x++)
                {
                    int idx = row + x * 4;
                    byte b = buf[idx], gr = buf[idx + 1], r = buf[idx + 2];
                    var c = Color.FromArgb(r, gr, b);
                    float sat = c.GetSaturation();
                    float bri = c.GetBrightness();

                    // Penalize near-black and near-white pixels
                    double midLum = Math.Max(0.05, 1.0 - Math.Abs(bri - 0.5) * 2.0);
                    double w = 0.04 + sat * sat * (0.35 + midLum * 1.4);

                    fallbackR += r * w;
                    fallbackG += gr * w;
                    fallbackB += b * w;
                    fallbackW += w;

                    if (sat >= 0.18f && bri >= 0.12f && bri <= 0.90f)
                    {
                        int bucket = (int)(c.GetHue() / (360f / Buckets)) % Buckets;
                        double bw = sat * sat * midLum;
                        sumR[bucket] += r * bw;
                        sumG[bucket] += gr * bw;
                        sumB[bucket] += b * bw;
                        sumW[bucket] += bw;
                    }
                }
            }
        }
        finally
        {
            small.UnlockBits(data);
        }

        int best = -1;
        double bestScore = 0;
        for (int i = 0; i < Buckets; i++)
        {
            // Merge adjacent hue bucket lightly to favor cohesive color families
            double score = sumW[i] + 0.35 * (sumW[(i + Buckets - 1) % Buckets] + sumW[(i + 1) % Buckets]);
            if (score > bestScore && sumW[i] > 0.25)
            {
                bestScore = score;
                best = i;
            }
        }

        if (best >= 0 && sumW[best] > 0)
        {
            return Color.FromArgb(
                Math.Clamp((int)(sumR[best] / sumW[best]), 0, 255),
                Math.Clamp((int)(sumG[best] / sumW[best]), 0, 255),
                Math.Clamp((int)(sumB[best] / sumW[best]), 0, 255));
        }

        if (fallbackW > 0)
        {
            return Color.FromArgb(
                Math.Clamp((int)(fallbackR / fallbackW), 0, 255),
                Math.Clamp((int)(fallbackG / fallbackW), 0, 255),
                Math.Clamp((int)(fallbackB / fallbackW), 0, 255));
        }

        return SystemAccent();
    }

    public static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return p;
        int d = Math.Max(2, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillBitmapRounded(Graphics g, Bitmap bmp, Rectangle r, int radius)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        using var path = RoundRect(r, radius);
        using var tb = new TextureBrush(bmp) { WrapMode = WrapMode.Clamp };
        tb.ScaleTransform(r.Width / (float)bmp.Width, r.Height / (float)bmp.Height);
        tb.TranslateTransform(r.X, r.Y, MatrixOrder.Append);
        g.FillPath(tb, path);
    }

    public static void DrawSoftShadow(Graphics g, Rectangle r, int radius, int layers, int offsetY, bool light)
    {
        for (int i = layers; i >= 1; i--)
        {
            var sr = Rectangle.Inflate(r, i * 2, i * 2);
            sr.Offset(0, offsetY + i);
            int alpha = (light ? 14 : 28) / layers * (layers - i + 1);
            using var path = RoundRect(sr, radius + i * 2);
            using var br = new SolidBrush(Color.FromArgb(Math.Clamp(alpha, 2, 60), Color.Black));
            g.FillPath(br, path);
        }
    }

    /// <summary>
    /// Creates a crisp custom vector MicroBeat tray icon (beat bars + play triangle inside a rounded squircle).
    /// Caller owns the returned Icon and must dispose it.
    /// </summary>
    public static Icon CreateTrayIcon(Color accent)
    {
        const int S = 32;
        using var bmp = new Bitmap(S, S, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            var bgRect = new Rectangle(1, 1, S - 2, S - 2);
            using (var path = RoundRect(bgRect, 8))
            using (var br = new LinearGradientBrush(bgRect, accent, Mix(accent, Color.Black, 0.30), 42f))
                g.FillPath(br, path);

            using var fg = new SolidBrush(Color.White);

            // Beat bar 1 (short)
            using (var b1 = RoundRect(new Rectangle(6, 12, 3, 8), 1))
                g.FillPath(fg, b1);

            // Beat bar 2 (tall)
            using (var b2 = RoundRect(new Rectangle(11, 9, 3, 14), 1))
                g.FillPath(fg, b2);

            // Crisp play triangle
            var tri = new PointF[]
            {
                new(16.5f, 9.8f),
                new(25.2f, 16.0f),
                new(16.5f, 22.2f)
            };
            g.FillPolygon(fg, tri);
            using var pen = new Pen(Color.White, 1.6f) { LineJoin = LineJoin.Round };
            g.DrawPolygon(pen, tri);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public static string FormatTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    /// <summary>
    /// Draws text using GDI+ AntiAliasGridFit when a DWM translucent backdrop (Mica/Acrylic) is active
    /// so text preserves full alpha instead of punching transparent GDI holes, or native TextRenderer in Solid mode.
    /// </summary>
    public static void DrawText(Graphics g, string text, Font font, Rectangle rect, Color color, TextFormatFlags flags, bool alphaSafe)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 0 || rect.Height <= 0) return;
        if (!alphaSafe)
        {
            TextRenderer.DrawText(g, text, font, rect, color, flags);
            return;
        }

        var prevHint = g.TextRenderingHint;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var br = new SolidBrush(color);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
        };

        if ((flags & TextFormatFlags.HorizontalCenter) != 0) sf.Alignment = StringAlignment.Center;
        else if ((flags & TextFormatFlags.Right) != 0) sf.Alignment = StringAlignment.Far;
        else sf.Alignment = StringAlignment.Near;

        if ((flags & TextFormatFlags.VerticalCenter) != 0) sf.LineAlignment = StringAlignment.Center;
        else if ((flags & TextFormatFlags.Bottom) != 0) sf.LineAlignment = StringAlignment.Far;
        else sf.LineAlignment = StringAlignment.Near;

        if ((flags & TextFormatFlags.EndEllipsis) != 0)
            sf.Trimming = StringTrimming.EllipsisCharacter;
        else if ((flags & TextFormatFlags.NoClipping) != 0)
            sf.FormatFlags |= StringFormatFlags.NoClip;

        g.DrawString(text, font, br, rect, sf);
        g.TextRenderingHint = prevHint;
    }
}
