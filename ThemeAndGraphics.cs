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
    /// Extracts a primary and secondary vibrant accent color from album art using hue-bucketed scoring
    /// (avoids muddy grey/brown averages and provides dual-tone colors for ambient glassmorphism glow).
    /// </summary>
    public static (Color Primary, Color Secondary) ExtractCoverPalette(Bitmap src)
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

        Color primary;
        if (best >= 0 && sumW[best] > 0)
        {
            primary = Color.FromArgb(
                Math.Clamp((int)(sumR[best] / sumW[best]), 0, 255),
                Math.Clamp((int)(sumG[best] / sumW[best]), 0, 255),
                Math.Clamp((int)(sumB[best] / sumW[best]), 0, 255));
        }
        else if (fallbackW > 0)
        {
            primary = Color.FromArgb(
                Math.Clamp((int)(fallbackR / fallbackW), 0, 255),
                Math.Clamp((int)(fallbackG / fallbackW), 0, 255),
                Math.Clamp((int)(fallbackB / fallbackW), 0, 255));
        }
        else
        {
            primary = SystemAccent();
        }

        // Find strongest distinct secondary color bucket (>= 45° away in hue)
        int second = -1;
        double secondScore = 0;
        if (best >= 0)
        {
            for (int i = 0; i < Buckets; i++)
            {
                int dist = Math.Min(Math.Abs(i - best), Buckets - Math.Abs(i - best));
                if (dist < 3) continue;
                double score = sumW[i] + 0.30 * (sumW[(i + Buckets - 1) % Buckets] + sumW[(i + 1) % Buckets]);
                if (score > secondScore && sumW[i] > 0.18)
                {
                    secondScore = score;
                    second = i;
                }
            }
        }

        Color secondary = (second >= 0 && sumW[second] > 0)
            ? Color.FromArgb(
                Math.Clamp((int)(sumR[second] / sumW[second]), 0, 255),
                Math.Clamp((int)(sumG[second] / sumW[second]), 0, 255),
                Math.Clamp((int)(sumB[second] / sumW[second]), 0, 255))
            : ShiftHue(primary, 32f);

        return (primary, secondary);
    }

    public static Color ExtractVibrantColor(Bitmap src) => ExtractCoverPalette(src).Primary;

    public static Color ShiftHue(Color c, float degrees)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
        float max = Math.Max(r, Math.Max(g, b));
        float min = Math.Min(r, Math.Min(g, b));
        float d = max - min;

        float h = 0f;
        if (d > 0.0001f)
        {
            if (max == r) h = 60f * (((g - b) / d) % 6f);
            else if (max == g) h = 60f * (((b - r) / d) + 2f);
            else h = 60f * (((r - g) / d) + 4f);
        }
        h = (h + degrees + 360f) % 360f;
        float s = max <= 0.0001f ? 0f : d / max;
        float v = max;

        float cx = v * s;
        float x = cx * (1f - Math.Abs((h / 60f) % 2f - 1f));
        float m = v - cx;
        (float r1, float g1, float b1) = h switch
        {
            < 60f => (cx, x, 0f),
            < 120f => (x, cx, 0f),
            < 180f => (0f, cx, x),
            < 240f => (0f, x, cx),
            < 300f => (x, 0f, cx),
            _ => (cx, 0f, x)
        };
        return Color.FromArgb(
            Math.Clamp((int)Math.Round((r1 + m) * 255f), 0, 255),
            Math.Clamp((int)Math.Round((g1 + m) * 255f), 0, 255),
            Math.Clamp((int)Math.Round((b1 + m) * 255f), 0, 255));
    }

    public static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        AddRoundRect(p, r, radius);
        return p;
    }

    public static void AddRoundRect(GraphicsPath p, Rectangle r, int radius)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        int d = Math.Max(2, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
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
    /// Draws a soft, heavily blurred version of album artwork fading smoothly downward into the background
    /// (Apple Music / Windows 11 Fluent Now Playing aesthetic). Intended to be drawn once into an offscreen cache.
    /// </summary>
    public static void DrawBlurredCoverBackdrop(Graphics g, Bitmap src, Rectangle bounds, bool light, bool backdropActive)
    {
        if (bounds.Width <= 4 || bounds.Height <= 4) return;
        const int S = 32;
        using var tiny = new Bitmap(S, S, PixelFormat.Format32bppArgb);
        using (var tg = Graphics.FromImage(tiny))
        {
            tg.InterpolationMode = InterpolationMode.HighQualityBilinear;
            tg.DrawImage(src, 0, 0, S, S);
        }

        // Fast 3-pass separable box blur on 32x32 + vertical fade-out alpha mask (<0.2 ms)
        var data = tiny.LockBits(new Rectangle(0, 0, S, S), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            int len = stride * S;
            var buf = new byte[len];
            var tmp = new byte[len];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, len);

            const int Radius = 3;
            const int Kernel = Radius * 2 + 1;
            for (int pass = 0; pass < 3; pass++)
            {
                // Horizontal pass
                for (int y = 0; y < S; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < S; x++)
                    {
                        int sr = 0, sg = 0, sb = 0;
                        for (int k = -Radius; k <= Radius; k++)
                        {
                            int sx = Math.Clamp(x + k, 0, S - 1);
                            int idx = row + (sx << 2);
                            sb += buf[idx];
                            sg += buf[idx + 1];
                            sr += buf[idx + 2];
                        }
                        int dst = row + (x << 2);
                        tmp[dst] = (byte)(sb / Kernel);
                        tmp[dst + 1] = (byte)(sg / Kernel);
                        tmp[dst + 2] = (byte)(sr / Kernel);
                        tmp[dst + 3] = 255;
                    }
                }
                // Vertical pass
                for (int y = 0; y < S; y++)
                {
                    int dstRow = y * stride;
                    for (int x = 0; x < S; x++)
                    {
                        int sr = 0, sg = 0, sb = 0;
                        for (int k = -Radius; k <= Radius; k++)
                        {
                            int sy = Math.Clamp(y + k, 0, S - 1);
                            int idx = sy * stride + (x << 2);
                            sb += tmp[idx];
                            sg += tmp[idx + 1];
                            sr += tmp[idx + 2];
                        }
                        int dst = dstRow + (x << 2);
                        buf[dst] = (byte)(sb / Kernel);
                        buf[dst + 1] = (byte)(sg / Kernel);
                        buf[dst + 2] = (byte)(sr / Kernel);
                        buf[dst + 3] = 255;
                    }
                }
            }

            // Apply smooth vertical fade-out so blurred artwork melts organically into glass background
            float peakAlpha = backdropActive
                ? (light ? 0.20f : 0.26f)
                : (light ? 0.24f : 0.34f);

            for (int y = 0; y < S; y++)
            {
                float t = 1f - (y / (float)(S - 1));
                float fade = t * t * (3f - 2f * t); // smoothstep fade to 0 at bottom
                byte a = (byte)Math.Clamp((int)Math.Round(peakAlpha * fade * 255f), 0, 255);
                int row = y * stride;
                for (int x = 0; x < S; x++)
                    buf[row + (x << 2) + 3] = a;
            }

            System.Runtime.InteropServices.Marshal.Copy(buf, 0, data.Scan0, len);
        }
        finally
        {
            tiny.UnlockBits(data);
        }

        var prevInterp = g.InterpolationMode;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        using var ia = new ImageAttributes();
        ia.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(tiny, bounds, 0, 0, S, S, GraphicsUnit.Pixel, ia);
        g.InterpolationMode = prevInterp;
    }

    /// <summary>
    /// Draws a smooth band-free radial ambient glow (e.g., behind album artwork or Play/Pause button).
    /// </summary>
    public static void DrawRadialGlow(Graphics g, Rectangle bounds, Color color, int centerAlpha)
    {
        if (bounds.Width <= 2 || bounds.Height <= 2 || centerAlpha <= 0) return;
        int a = Math.Clamp(centerAlpha, 0, 255);
        using var path = new GraphicsPath();
        path.AddEllipse(bounds);
        using var pgb = new PathGradientBrush(path);
        var blend = new ColorBlend(4)
        {
            Colors = new[]
            {
                Color.FromArgb(0, color),
                Color.FromArgb((int)(a * 0.22), color),
                Color.FromArgb((int)(a * 0.68), color),
                Color.FromArgb(a, color)
            },
            Positions = new[] { 0f, 0.35f, 0.72f, 1f }
        };
        pgb.InterpolationColors = blend;
        g.FillPath(pgb, path);
    }

    /// <summary>
    /// Draws a 1px translucent glassmorphism gradient rim following rounded window corners.
    /// In Crystal Glass mode adds a brighter top-left catchlight and subtle inner depth bevel.
    /// </summary>
    public static void DrawGlassBorder(Graphics g, Rectangle bounds, int radius, Color accent, bool light, bool crystalGlass = false)
    {
        if (bounds.Width <= 4 || bounds.Height <= 4) return;
        var rect = new Rectangle(bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
        using var path = RoundRect(rect, radius);
        using var lg = new LinearGradientBrush(bounds, Color.White, Color.White, 135f);
        if (crystalGlass)
        {
            lg.InterpolationColors = light
                ? new ColorBlend(3)
                {
                    Colors = new[]
                    {
                        Color.FromArgb(235, 255, 255, 255),
                        Color.FromArgb(110, Mix(accent, Color.White, 0.45)),
                        Color.FromArgb(95, 255, 255, 255)
                    },
                    Positions = new[] { 0f, 0.45f, 1f }
                }
                : new ColorBlend(3)
                {
                    Colors = new[]
                    {
                        Color.FromArgb(180, 255, 255, 255),
                        Color.FromArgb(95, Mix(accent, Color.White, 0.55)),
                        Color.FromArgb(62, 255, 255, 255)
                    },
                    Positions = new[] { 0f, 0.46f, 1f }
                };
        }
        else
        {
            lg.InterpolationColors = light
                ? new ColorBlend(3)
                {
                    Colors = new[]
                    {
                        Color.FromArgb(190, 255, 255, 255),
                        Color.FromArgb(72, accent),
                        Color.FromArgb(50, 0, 0, 0)
                    },
                    Positions = new[] { 0f, 0.48f, 1f }
                }
                : new ColorBlend(3)
                {
                    Colors = new[]
                    {
                        Color.FromArgb(92, 255, 255, 255),
                        Color.FromArgb(58, Mix(accent, Color.White, 0.35)),
                        Color.FromArgb(26, 255, 255, 255)
                    },
                    Positions = new[] { 0f, 0.45f, 1f }
                };
        }
        using var pen = new Pen(lg, 1f);
        g.DrawPath(pen, path);

        if (crystalGlass && bounds.Width > 8 && bounds.Height > 8)
        {
            var innerRect = new Rectangle(bounds.X + 1, bounds.Y + 1, bounds.Width - 3, bounds.Height - 3);
            using var innerPath = RoundRect(innerRect, Math.Max(2, radius - 1));
            using var innerLg = new LinearGradientBrush(bounds, Color.White, Color.White, 135f);
            innerLg.InterpolationColors = new ColorBlend(3)
            {
                Colors = new[]
                {
                    Color.FromArgb(light ? 95 : 52, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(light ? 35 : 42, 0, 0, 0)
                },
                Positions = new[] { 0f, 0.50f, 1f }
            };
            using var innerPen = new Pen(innerLg, 1f);
            g.DrawPath(innerPen, innerPath);
        }
    }

    /// <summary>
    /// Draws a liquid/crystal diagonal glass reflection sheen across the upper window surface.
    /// </summary>
    public static void DrawCrystalGlassOverlay(Graphics g, Rectangle bounds, bool light)
    {
        if (bounds.Width <= 4 || bounds.Height <= 4) return;

        // Diagonal glossy glass catchlight band
        using (var diag = new LinearGradientBrush(bounds, Color.Transparent, Color.Transparent, 128f))
        {
            diag.InterpolationColors = new ColorBlend(4)
            {
                Colors = new[]
                {
                    Color.FromArgb(light ? 88 : 42, 255, 255, 255),
                    Color.FromArgb(light ? 30 : 14, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(light ? 20 : 16, 255, 255, 255)
                },
                Positions = new[] { 0f, 0.28f, 0.58f, 1f }
            };
            g.FillRectangle(diag, bounds);
        }

        // Crisp top-edge specular glass highlight bar
        int topH = Math.Max(14, Math.Min(36, bounds.Height / 5));
        var topBand = new Rectangle(bounds.X, bounds.Y, bounds.Width, topH);
        using var topBr = new LinearGradientBrush(topBand, Color.FromArgb(light ? 115 : 44, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
        g.FillRectangle(topBr, topBand);
    }

    /// <summary>
    /// Pixel-exact 1:1 bitmap blit (temporarily resets PixelOffsetMode.HighQuality so cached bitmaps
    /// are never shifted by -0.5px and softened by bilinear resampling).
    /// </summary>
    public static void BlitPixelExact(Graphics g, Bitmap bmp, int x, int y)
    {
        var prevOffset = g.PixelOffsetMode;
        var prevInterp = g.InterpolationMode;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.DrawImageUnscaled(bmp, x, y);
        g.PixelOffsetMode = prevOffset;
        g.InterpolationMode = prevInterp;
    }

    /// <summary>
    /// Pixel-exact 1:1 clipped region blit for cached background layers.
    /// </summary>
    public static void BlitRegionPixelExact(Graphics g, Bitmap bmp, Rectangle clip)
    {
        var prevOffset = g.PixelOffsetMode;
        var prevInterp = g.InterpolationMode;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.DrawImage(bmp, clip, clip, GraphicsUnit.Pixel);
        g.PixelOffsetMode = prevOffset;
        g.InterpolationMode = prevInterp;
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

    // Thread-local Win32 DrawThemeTextEx (DTT_COMPOSITED) & GDI+ caches for razor-sharp
    // native ClearType-hinted text on Acrylic/Mica/Glass without alpha corruption or 0.5px blur.
    [ThreadStatic] static Dictionary<int, StringFormat>? _sfCache;
    [ThreadStatic] static Bitmap? _measureBmp;
    [ThreadStatic] static Graphics? _measureGfx;
    [ThreadStatic] static float _measureDpi;
    [ThreadStatic] static CompositedTextRenderer? _compositedText;
    [ThreadStatic] static FadedTextCache? _fadedCache;

    static CompositedTextRenderer GetCompositedText() => _compositedText ??= new CompositedTextRenderer();

    static StringFormat GetCachedStringFormat(TextFormatFlags flags)
    {
        int key = (int)(flags & (TextFormatFlags.HorizontalCenter | TextFormatFlags.Right |
                                 TextFormatFlags.VerticalCenter | TextFormatFlags.Bottom |
                                 TextFormatFlags.EndEllipsis | TextFormatFlags.NoClipping));
        _sfCache ??= new Dictionary<int, StringFormat>(16);
        if (_sfCache.TryGetValue(key, out var cached))
            return cached;

        var sf = new StringFormat(StringFormat.GenericTypographic)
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

        _sfCache[key] = sf;
        return sf;
    }

    internal static Graphics GetMeasurementGraphics(float dpi)
    {
        if (_measureBmp == null || _measureGfx == null || Math.Abs(_measureDpi - dpi) > 0.1f)
        {
            _measureGfx?.Dispose();
            _measureBmp?.Dispose();
            _measureBmp = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
            _measureBmp.SetResolution(dpi, dpi);
            _measureGfx = Graphics.FromImage(_measureBmp);
            _measureGfx.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            _measureDpi = dpi;
        }
        return _measureGfx;
    }

    /// <summary>
    /// Draws razor-sharp native Windows text. On translucent backdrops (Acrylic/Mica/Glass) uses
    /// Win32 DrawThemeTextEx (DTT_COMPOSITED + AlphaBlend) for native ClearType-hinted glyphs with
    /// full premultiplied alpha; in Solid mode uses native TextRenderer.
    /// </summary>
    public static void DrawText(
        Graphics g,
        string text,
        Font font,
        Rectangle rect,
        Color color,
        TextFormatFlags flags,
        bool alphaSafe,
        bool isLight = false,
        bool dropShadow = false)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 0 || rect.Height <= 0 || color.A == 0) return;

        if (!alphaSafe)
        {
            TextRenderer.DrawText(g, text, font, rect, color, flags | TextFormatFlags.NoPrefix);
            return;
        }

        if (GetCompositedText().TryDraw(g, text, font, rect, color, flags, dropShadow && !isLight))
            return;

        // Graceful fallback if UxTheme is unavailable
        var prevHint = g.TextRenderingHint;
        var prevOffset = g.PixelOffsetMode;
        int prevContrast = g.TextContrast;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.TextContrast = 4;

        var sf = GetCachedStringFormat(flags);
        using var br = new SolidBrush(color);
        g.DrawString(text, font, br, rect, sf);

        g.TextRenderingHint = prevHint;
        g.PixelOffsetMode = prevOffset;
        g.TextContrast = prevContrast;
    }

    public static int MeasureTextWidth(string text, Font font, bool alphaSafe)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
    }

    /// <summary>
    /// Measures exact native GDI/DrawThemeTextEx width at the target DPI so edge-fade and marquee
    /// match DrawFadedText pixel-for-pixel.
    /// </summary>
    public static int MeasureGdiPlusWidth(string text, Font font, float dpi)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var mg = GetMeasurementGraphics(dpi);
        int w = GetCompositedText().MeasureWidth(mg, text, font);
        if (w > 0) return w;
        return MeasureTextWidth(text, font, alphaSafe: true);
    }

    /// <summary>
    /// Renders single-line text onto a 32bppArgb offscreen strip using razor-sharp DrawThemeTextEx
    /// with smooth alpha edge fade-out and pixel-exact 1:1 blitting (zero 0.5px blur).
    /// </summary>
    public static void DrawFadedText(
        Graphics g,
        string text,
        Font font,
        Rectangle rect,
        Color color,
        bool isLight,
        bool dropShadow,
        float scrollOffset,
        bool fadeLeft,
        bool fadeRight,
        int fadeWidthPx,
        int loopGapPx = 0)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 2 || rect.Height <= 2) return;
        _fadedCache ??= new FadedTextCache();
        _fadedCache.Draw(g, text, font, rect, color, isLight, dropShadow, scrollOffset, fadeLeft, fadeRight, fadeWidthPx, loopGapPx);
    }

    /// <summary>
    /// Thread-local Win32 DrawThemeTextEx (DTT_COMPOSITED) renderer using a reusable 32-bit top-down DIB
    /// and cached DPI-accurate HFONTs. Delivers native Windows 11 crispness on Acrylic, Mica, and Glass.
    /// </summary>
    sealed class CompositedTextRenderer
    {
        readonly record struct FontKey(string Name, float Size, FontStyle Style, int Dpi);

        IntPtr _hTheme;
        bool _themeTried;
        IntPtr _memDc;
        IntPtr _dib;
        IntPtr _oldBmp;
        int _dibW, _dibH;
        readonly Dictionary<FontKey, IntPtr> _fonts = new();

        bool EnsureTheme()
        {
            if (_themeTried) return _hTheme != IntPtr.Zero;
            _themeTried = true;
            _hTheme = NativeMethods.OpenThemeData(IntPtr.Zero, "CompositedWindow::Window");
            if (_hTheme == IntPtr.Zero)
                _hTheme = NativeMethods.OpenThemeData(IntPtr.Zero, "Window");
            return _hTheme != IntPtr.Zero;
        }

        IntPtr GetHFont(Graphics g, Font font)
        {
            int dpi = Math.Max(72, (int)Math.Round(g.DpiY));
            var key = new FontKey(font.Name, font.Size, font.Style, dpi);
            if (_fonts.TryGetValue(key, out var cached))
                return cached;

            var lf = new NativeMethods.LOGFONT();
            font.ToLogFont(lf, g);
            lf.lfQuality = 5; // CLEARTYPE_QUALITY
            IntPtr hFont = NativeMethods.CreateFontIndirectW(lf);
            if (hFont == IntPtr.Zero)
                hFont = font.ToHfont();
            _fonts[key] = hFont;
            return hFont;
        }

        bool EnsureBuffer(IntPtr refHdc, int w, int h)
        {
            if (_memDc == IntPtr.Zero)
            {
                _memDc = NativeMethods.CreateCompatibleDC(refHdc);
                if (_memDc == IntPtr.Zero) return false;
            }
            if (_dib != IntPtr.Zero && _dibW >= w && _dibH >= h)
                return true;

            int nw = Math.Max(w, Math.Max(_dibW, 256));
            int nh = Math.Max(h, Math.Max(_dibH, 48));
            var bmi = new NativeMethods.BITMAPINFO();
            bmi.bmiHeader.biSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = nw;
            bmi.bmiHeader.biHeight = -nh; // top-down DIB
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0; // BI_RGB

            IntPtr newDib = NativeMethods.CreateDIBSection(_memDc, ref bmi, 0, out _, IntPtr.Zero, 0);
            if (newDib == IntPtr.Zero) return false;

            if (_oldBmp != IntPtr.Zero)
                NativeMethods.SelectObject(_memDc, _oldBmp);
            if (_dib != IntPtr.Zero)
                NativeMethods.DeleteObject(_dib);

            _dib = newDib;
            _oldBmp = NativeMethods.SelectObject(_memDc, _dib);
            _dibW = nw;
            _dibH = nh;
            return true;
        }

        public int MeasureWidth(Graphics g, string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            IntPtr hFont = GetHFont(g, font);
            IntPtr hdc = g.GetHdc();
            try
            {
                if (!EnsureBuffer(hdc, 16, 16)) return 0;
                IntPtr oldF = NativeMethods.SelectObject(_memDc, hFont);
                try
                {
                    return NativeMethods.GetTextExtentPoint32W(_memDc, text, text.Length, out var sz) ? sz.cx : 0;
                }
                finally
                {
                    NativeMethods.SelectObject(_memDc, oldF);
                }
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        public bool TryDraw(Graphics g, string text, Font font, Rectangle rect, Color color, TextFormatFlags flags, bool subtleShadow)
        {
            if (!EnsureTheme()) return false;

            var clipF = g.VisibleClipBounds;
            var clipRect = new Rectangle(
                (int)Math.Floor(clipF.Left),
                (int)Math.Floor(clipF.Top),
                (int)Math.Ceiling(clipF.Width),
                (int)Math.Ceiling(clipF.Height));
            var vis = Rectangle.Intersect(rect, clipRect);
            if (vis.Width <= 0 || vis.Height <= 0) return true;

            int w = rect.Width;
            int h = rect.Height;
            IntPtr hFont = GetHFont(g, font);

            // Convert TextFormatFlags to Win32 DrawText flags
            const int DT_LEFT = 0x0000, DT_CENTER = 0x0001, DT_RIGHT = 0x0002;
            const int DT_VCENTER = 0x0004, DT_BOTTOM = 0x0008, DT_SINGLELINE = 0x0020;
            const int DT_NOPREFIX = 0x0800, DT_END_ELLIPSIS = 0x8000;

            int dtFlags = DT_SINGLELINE | DT_NOPREFIX;
            if ((flags & TextFormatFlags.HorizontalCenter) != 0) dtFlags |= DT_CENTER;
            else if ((flags & TextFormatFlags.Right) != 0) dtFlags |= DT_RIGHT;
            else dtFlags |= DT_LEFT;

            if ((flags & TextFormatFlags.VerticalCenter) != 0) dtFlags |= DT_VCENTER;
            else if ((flags & TextFormatFlags.Bottom) != 0) dtFlags |= DT_BOTTOM;

            if ((flags & TextFormatFlags.EndEllipsis) != 0) dtFlags |= DT_END_ELLIPSIS;

            IntPtr hdc = g.GetHdc();
            try
            {
                if (!EnsureBuffer(hdc, w, h)) return false;

                NativeMethods.PatBlt(_memDc, 0, 0, w, h, NativeMethods.BLACKNESS);
                IntPtr oldF = NativeMethods.SelectObject(_memDc, hFont);
                try
                {
                    var rc = new NativeMethods.RECT { Left = 0, Top = 0, Right = w, Bottom = h };
                    var opts = new NativeMethods.DTTOPTS
                    {
                        dwSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.DTTOPTS>(),
                        dwFlags = NativeMethods.DTT_COMPOSITED | NativeMethods.DTT_TEXTCOLOR,
                        crText = color.R | (color.G << 8) | (color.B << 16)
                    };

                    if (subtleShadow)
                    {
                        // Very subtle 1px shadow with low alpha only on dark glass for crisp contrast without fuzziness
                        var shadowRc = new NativeMethods.RECT { Left = 0, Top = 1, Right = w, Bottom = h + 1 };
                        var shadowOpts = new NativeMethods.DTTOPTS
                        {
                            dwSize = opts.dwSize,
                            dwFlags = NativeMethods.DTT_COMPOSITED | NativeMethods.DTT_TEXTCOLOR,
                            crText = 0
                        };
                        NativeMethods.DrawThemeTextEx(_hTheme, _memDc, 0, 0, text, text.Length, dtFlags, ref shadowRc, ref shadowOpts);
                        var shadowBlend = new NativeMethods.BLENDFUNCTION
                        {
                            BlendOp = NativeMethods.AC_SRC_OVER,
                            BlendFlags = 0,
                            SourceConstantAlpha = (byte)((color.A * 85) >> 8),
                            AlphaFormat = NativeMethods.AC_SRC_ALPHA
                        };
                        NativeMethods.AlphaBlend(hdc, vis.X, vis.Y, vis.Width, vis.Height,
                            _memDc, vis.X - rect.X, vis.Y - rect.Y, vis.Width, vis.Height, shadowBlend);
                        NativeMethods.PatBlt(_memDc, 0, 0, w, h, NativeMethods.BLACKNESS);
                    }

                    int hr = NativeMethods.DrawThemeTextEx(_hTheme, _memDc, 0, 0, text, text.Length, dtFlags, ref rc, ref opts);
                    if (hr != 0) return false;

                    var blend = new NativeMethods.BLENDFUNCTION
                    {
                        BlendOp = NativeMethods.AC_SRC_OVER,
                        BlendFlags = 0,
                        SourceConstantAlpha = color.A,
                        AlphaFormat = NativeMethods.AC_SRC_ALPHA
                    };
                    return NativeMethods.AlphaBlend(hdc, vis.X, vis.Y, vis.Width, vis.Height,
                        _memDc, vis.X - rect.X, vis.Y - rect.Y, vis.Width, vis.Height, blend);
                }
                finally
                {
                    NativeMethods.SelectObject(_memDc, oldF);
                }
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
    }

    sealed class FadedTextCache
    {
        readonly record struct StripKey(string Text, string FontName, float FontSize, FontStyle Style, int Height, int Argb, bool IsLight, bool DropShadow, int Dpi);
        readonly record struct StaticKey(StripKey Strip, int Width, bool FadeLeft, bool FadeRight, int FadePx);

        sealed class StripEntry
        {
            public Bitmap Bitmap = null!;
            public float TextWidth;
        }

        const int MaxStrips = 8;
        const int MaxStatic = 8;

        readonly Dictionary<StripKey, StripEntry> _strips = new();
        readonly LinkedList<StripKey> _stripOrder = new();
        readonly Dictionary<StaticKey, Bitmap> _statics = new();
        readonly LinkedList<StaticKey> _staticOrder = new();

        readonly Dictionary<int, (byte[] Left, byte[] Right)> _ramps = new();
        Bitmap? _scratchBmp;
        int _scratchW, _scratchH;
        byte[] _pixelBuf = Array.Empty<byte>();

        public void Draw(
            Graphics g,
            string text,
            Font font,
            Rectangle rect,
            Color color,
            bool isLight,
            bool dropShadow,
            float scrollOffset,
            bool fadeLeft,
            bool fadeRight,
            int fadeWidthPx,
            int loopGapPx)
        {
            int w = rect.Width;
            int h = rect.Height;
            int dpi = (int)Math.Round(g.DpiX);
            int fadePx = Math.Min(fadeWidthPx, w / 3);

            var stripKey = new StripKey(text, font.Name, font.Size, font.Style, h, color.ToArgb(), isLight, dropShadow, dpi);

            // Fast path at rest (scrollOffset == 0): pixel-exact blit of cached pre-faded snapshot
            if (scrollOffset <= 0.01f && loopGapPx == 0)
            {
                var staticKey = new StaticKey(stripKey, w, fadeLeft, fadeRight, fadePx);
                if (!_statics.TryGetValue(staticKey, out var staticBmp))
                {
                    var strip = GetOrBuildStrip(stripKey, font, color, g.DpiX, g.DpiY);
                    staticBmp = BuildFadedCopy(strip, w, h, 0f, fadeLeft, fadeRight, fadePx, 0);
                    PutStatic(staticKey, staticBmp);
                }
                BlitPixelExact(g, staticBmp, rect.X, rect.Y);
                return;
            }

            // Animated marquee path: composite cached crisp text strip into reusable scratch bitmap
            var s = GetOrBuildStrip(stripKey, font, color, g.DpiX, g.DpiY);
            EnsureScratch(w, h);
            RenderToBitmap(_scratchBmp!, s, w, h, scrollOffset, fadeLeft, fadeRight, fadePx, loopGapPx);

            var prevOffset = g.PixelOffsetMode;
            var prevInterp = g.InterpolationMode;
            g.PixelOffsetMode = PixelOffsetMode.Default;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImage(_scratchBmp!, rect, new Rectangle(0, 0, w, h), GraphicsUnit.Pixel);
            g.PixelOffsetMode = prevOffset;
            g.InterpolationMode = prevInterp;
        }

        StripEntry GetOrBuildStrip(StripKey key, Font font, Color color, float dpiX, float dpiY)
        {
            if (_strips.TryGetValue(key, out var existing))
                return existing;

            var mg = GetMeasurementGraphics(dpiX);
            int textW = GetCompositedText().MeasureWidth(mg, key.Text, font);
            if (textW <= 0) textW = MeasureTextWidth(key.Text, font, alphaSafe: true);
            int stripW = Math.Clamp(textW + 8, 4, 4096);

            var bmp = new Bitmap(stripW, key.Height, PixelFormat.Format32bppPArgb);
            bmp.SetResolution(dpiX, dpiY);
            using (var bg = Graphics.FromImage(bmp))
            {
                bg.Clear(Color.Transparent);
                bg.PixelOffsetMode = PixelOffsetMode.Default;
                DrawText(bg, key.Text, font, new Rectangle(0, 0, stripW, key.Height), color,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding,
                    alphaSafe: true, isLight: key.IsLight, dropShadow: key.DropShadow);
            }

            var entry = new StripEntry { Bitmap = bmp, TextWidth = textW };
            if (_strips.Count >= MaxStrips && _stripOrder.First != null)
            {
                var oldest = _stripOrder.First.Value;
                _stripOrder.RemoveFirst();
                if (_strips.Remove(oldest, out var oldEntry))
                    oldEntry.Bitmap.Dispose();
            }
            _strips[key] = entry;
            _stripOrder.AddLast(key);
            return entry;
        }

        void PutStatic(StaticKey key, Bitmap bmp)
        {
            if (_statics.Count >= MaxStatic && _staticOrder.First != null)
            {
                var oldest = _staticOrder.First.Value;
                _staticOrder.RemoveFirst();
                if (_statics.Remove(oldest, out var oldBmp))
                    oldBmp.Dispose();
            }
            _statics[key] = bmp;
            _staticOrder.AddLast(key);
        }

        void EnsureScratch(int w, int h)
        {
            if (_scratchBmp != null && _scratchW >= w && _scratchH >= h)
                return;

            _scratchBmp?.Dispose();
            _scratchW = Math.Max(w, _scratchW);
            _scratchH = Math.Max(h, _scratchH);
            _scratchBmp = new Bitmap(_scratchW, _scratchH, PixelFormat.Format32bppPArgb);
        }

        Bitmap BuildFadedCopy(StripEntry strip, int w, int h, float scrollOffset, bool fadeLeft, bool fadeRight, int fadePx, int loopGapPx)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            RenderToBitmap(bmp, strip, w, h, scrollOffset, fadeLeft, fadeRight, fadePx, loopGapPx);
            return bmp;
        }

        void RenderToBitmap(Bitmap dst, StripEntry strip, int w, int h, float scrollOffset, bool fadeLeft, bool fadeRight, int fadePx, int loopGapPx)
        {
            using (var bg = Graphics.FromImage(dst))
            {
                bg.CompositingMode = CompositingMode.SourceCopy;
                using (var clr = new SolidBrush(Color.Transparent))
                    bg.FillRectangle(clr, 0, 0, w, h);

                bg.CompositingMode = CompositingMode.SourceOver;
                bg.PixelOffsetMode = PixelOffsetMode.Default;
                bg.InterpolationMode = InterpolationMode.NearestNeighbor;

                int x1 = -(int)Math.Round(scrollOffset);
                bg.DrawImageUnscaled(strip.Bitmap, x1, 0);

                if (loopGapPx > 0)
                {
                    int x2 = x1 + (int)Math.Ceiling(strip.TextWidth) + loopGapPx;
                    if (x2 < w)
                        bg.DrawImageUnscaled(strip.Bitmap, x2, 0);
                }
            }

            if (!(fadeLeft || fadeRight) || fadePx <= 1) return;

            var (leftLut, rightLut) = GetRamps(fadePx);
            var data = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                int bytes = stride * h;
                if (_pixelBuf.Length < bytes)
                    _pixelBuf = new byte[Math.Max(bytes, _pixelBuf.Length * 2)];

                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, _pixelBuf, 0, bytes);

                int rightStart = w - fadePx;
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    if (fadeLeft)
                    {
                        for (int x = 0; x < fadePx; x++)
                        {
                            int idx = row + (x << 2);
                            if (_pixelBuf[idx + 3] != 0)
                            {
                                int k = leftLut[x];
                                _pixelBuf[idx] = (byte)((_pixelBuf[idx] * k) >> 8);
                                _pixelBuf[idx + 1] = (byte)((_pixelBuf[idx + 1] * k) >> 8);
                                _pixelBuf[idx + 2] = (byte)((_pixelBuf[idx + 2] * k) >> 8);
                                _pixelBuf[idx + 3] = (byte)((_pixelBuf[idx + 3] * k) >> 8);
                            }
                        }
                    }
                    if (fadeRight)
                    {
                        for (int i = 0; i < fadePx; i++)
                        {
                            int idx = row + ((rightStart + i) << 2);
                            if (_pixelBuf[idx + 3] != 0)
                            {
                                int k = rightLut[i];
                                _pixelBuf[idx] = (byte)((_pixelBuf[idx] * k) >> 8);
                                _pixelBuf[idx + 1] = (byte)((_pixelBuf[idx + 1] * k) >> 8);
                                _pixelBuf[idx + 2] = (byte)((_pixelBuf[idx + 2] * k) >> 8);
                                _pixelBuf[idx + 3] = (byte)((_pixelBuf[idx + 3] * k) >> 8);
                            }
                        }
                    }
                }

                System.Runtime.InteropServices.Marshal.Copy(_pixelBuf, 0, data.Scan0, bytes);
            }
            finally
            {
                dst.UnlockBits(data);
            }
        }

        (byte[] Left, byte[] Right) GetRamps(int fadePx)
        {
            if (_ramps.TryGetValue(fadePx, out var r))
                return r;

            var left = new byte[fadePx];
            var right = new byte[fadePx];
            for (int x = 0; x < fadePx; x++)
            {
                float tl = (x + 0.5f) / fadePx;
                left[x] = (byte)Math.Clamp((int)Math.Round(tl * tl * (3f - 2f * tl) * 256f), 0, 255);
                float tr = (fadePx - x - 0.5f) / fadePx;
                right[x] = (byte)Math.Clamp((int)Math.Round(tr * tr * (3f - 2f * tr) * 256f), 0, 255);
            }
            r = (left, right);
            _ramps[fadePx] = r;
            return r;
        }
    }
}
