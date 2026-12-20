using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace NeMonitor.Services
{
    public static class IconRenderer
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        public static readonly Color BrandNeonPink = Color.FromArgb(255, 46, 126); // #FF2E7E
        public static readonly Color BrandCyan = Color.FromArgb(56, 189, 248);     // #38BDF8
        public static readonly Color BrandGreen = Color.FromArgb(0, 229, 153);     // #00E599
        public static readonly Color MildBlue = Color.FromArgb(56, 189, 248);      // #38BDF8
        public static readonly Color WatchAmber = Color.FromArgb(251, 191, 36);    // #FBBF24
        public static readonly Color HighOrange = Color.FromArgb(251, 146, 60);    // #FB923C
        public static readonly Color CriticalRose = Color.FromArgb(255, 59, 107);  // #FF3B6B
        public static readonly Color SurfaceDark = Color.FromArgb(12, 14, 18);     // #0C0E12
        public static readonly Color TrackBase = Color.FromArgb(23, 28, 38);       // #171C26

        private static readonly object WpfCacheSync = new object();
        private static readonly Dictionary<string, BitmapSource> WpfBadgeCache = new Dictionary<string, BitmapSource>();

        public static Bitmap RenderNeBitmap(int size, Color accentColor, double? remainingFraction = null)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;

                // Precision stroke thickness giving generous interior room for crisp "Ne" at all sizes
                float borderWidth = size <= 16 ? 1.75f
                    : size <= 24 ? 2.15f
                    : size <= 32 ? 2.65f
                    : Math.Max(3.6f, size * 0.072f);

                float glowPad = size >= 64 ? borderWidth * 0.45f : size >= 32 ? 0.6f : 0f;
                float inset = borderWidth * 0.5f + glowPad + (size >= 32 ? size * 0.025f : 0.4f);
                float left = inset;
                float top = inset;
                float rectW = size - inset * 2f;
                float rectH = size - inset * 2f;
                float radius = Math.Max(2.0f, Math.Min(rectW, rectH) * 0.24f);

                float frac = remainingFraction.HasValue
                    ? (float)Math.Max(0.0, Math.Min(1.0, remainingFraction.Value))
                    : 1.0f;

                using (var fullPath = CreateRoundedRectClockwiseFromTopCenter(left, top, rectW, rectH, radius))
                {
                    using (var bgBrush = new SolidBrush(SurfaceDark))
                    {
                        g.FillPath(bgBrush, fullPath);
                    }

                    // Subtle dim neon perimeter track for the empty/used portion
                    Color dimTrack = BlendColor(TrackBase, accentColor, 0.22f);
                    using (var trackPen = new Pen(dimTrack, borderWidth)
                    {
                        LineJoin = LineJoin.Round,
                        StartCap = LineCap.Flat,
                        EndCap = LineCap.Flat
                    })
                    {
                        g.DrawPath(trackPen, fullPath);
                    }
                }

                // Exact clockwise perimeter usage meter starting razor-sharp at top-center (12 o'clock)
                if (frac > 0.002f)
                {
                    float drawFrac = frac >= 0.998f ? 1.0f : Math.Max(0.03f, frac);
                    using (var meterPath = BuildClockwisePerimeterSubPath(left, top, rectW, rectH, radius, drawFrac))
                    {
                        if (size >= 32)
                        {
                            using (var glowPen = new Pen(Color.FromArgb(size >= 64 ? 46 : 38, accentColor), borderWidth * 1.48f)
                            {
                                LineJoin = LineJoin.Round,
                                StartCap = LineCap.Flat,
                                EndCap = LineCap.Flat
                            })
                            {
                                g.DrawPath(glowPen, meterPath);
                            }
                        }

                        using (var corePen = new Pen(accentColor, borderWidth)
                        {
                            LineJoin = LineJoin.Round,
                            StartCap = LineCap.Flat,
                            EndCap = LineCap.Flat
                        })
                        {
                            g.DrawPath(corePen, meterPath);
                        }
                    }
                }

                // Unified Segoe UI Bold typeface across ALL icon sizes (zero font switching between zooms)
                bool small = size <= 24;
                float fontSize = size * 0.50f;

                using (var font = CreateFont(fontSize, System.Drawing.FontStyle.Bold))
                using (var sf = new StringFormat(StringFormat.GenericTypographic))
                {
                    sf.FormatFlags |= StringFormatFlags.NoWrap;
                    var nSize = g.MeasureString("N", font, PointF.Empty, sf);
                    var eSize = g.MeasureString("e", font, PointF.Empty, sf);
                    float kerning = size >= 32 ? size * 0.006f : 0.1f;
                    float totalW = nSize.Width + eSize.Width + kerning;
                    float glyphH = Math.Max(nSize.Height, eSize.Height);

                    float drawX = (size - totalW) * 0.5f;
                    float drawY = (size - glyphH) * 0.5f - (small ? 0.3f : size * 0.015f);

                    var nColor = Color.FromArgb(244, 247, 251);
                    var eColor = small ? BlendColor(accentColor, Color.White, 0.22f) : accentColor;
                    using (var nBrush = new SolidBrush(nColor))
                    using (var eBrush = new SolidBrush(eColor))
                    {
                        g.DrawString("N", font, nBrush, drawX, drawY, sf);
                        g.DrawString("e", font, eBrush, drawX + nSize.Width + kerning, drawY, sf);
                    }
                }
            }
            return bmp;
        }

        public static Icon CreateTrayIcon(int size, Color accentColor, double? remainingFraction)
        {
            using (var bmp = RenderNeBitmap(size, accentColor, remainingFraction))
            {
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        public static BitmapSource CreateWpfBadgeSource(int pixelSize, Color accentColor, double? remainingFraction)
        {
            int bucket = remainingFraction.HasValue
                ? (int)Math.Round(Math.Max(0.0, Math.Min(1.0, remainingFraction.Value)) * 100.0)
                : -1;
            string key = $"{pixelSize}:{accentColor.ToArgb()}:{bucket}";

            lock (WpfCacheSync)
            {
                if (WpfBadgeCache.TryGetValue(key, out var cached))
                {
                    return cached;
                }
            }

            using (var bmp = RenderNeBitmap(pixelSize, accentColor, bucket >= 0 ? bucket / 100.0 : (double?)null))
            {
                IntPtr hBitmap = bmp.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap,
                        IntPtr.Zero,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(pixelSize, pixelSize));
                    src.Freeze();
                    lock (WpfCacheSync)
                    {
                        if (WpfBadgeCache.Count > 48) WpfBadgeCache.Clear();
                        WpfBadgeCache[key] = src;
                    }
                    return src;
                }
                finally
                {
                    DeleteObject(hBitmap);
                }
            }
        }

        public static void WriteMultiSizeIco(string outputPath, Color accentColor)
        {
            int[] sizes = new[] { 16, 24, 32, 48, 64, 256 };
            var pngFrames = new List<byte[]>(sizes.Length);
            foreach (int sz in sizes)
            {
                using (var bmp = RenderNeBitmap(sz, accentColor, remainingFraction: 1.0))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    pngFrames.Add(ms.ToArray());
                }
            }

            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write((ushort)0);
                bw.Write((ushort)1);
                bw.Write((ushort)sizes.Length);

                int dataOffset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    int sz = sizes[i];
                    byte dim = sz >= 256 ? (byte)0 : (byte)sz;
                    bw.Write(dim);
                    bw.Write(dim);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((ushort)1);
                    bw.Write((ushort)32);
                    bw.Write(pngFrames[i].Length);
                    bw.Write(dataOffset);
                    dataOffset += pngFrames[i].Length;
                }

                for (int i = 0; i < pngFrames.Count; i++)
                {
                    bw.Write(pngFrames[i]);
                }
            }
        }

        private static GraphicsPath CreateRoundedRectClockwiseFromTopCenter(float x, float y, float w, float h, float r)
        {
            float d = Math.Min(Math.Min(w, h), r * 2f);
            float rad = d * 0.5f;
            float cx = x + w * 0.5f;
            var path = new GraphicsPath();
            path.AddLine(cx, y, x + w - rad, y);
            path.AddArc(x + w - d, y, d, d, 270f, 90f);
            path.AddLine(x + w, y + rad, x + w, y + h - rad);
            path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
            path.AddLine(x + w - rad, y + h, x + rad, y + h);
            path.AddArc(x, y + h - d, d, d, 90f, 90f);
            path.AddLine(x, y + h - rad, x, y + rad);
            path.AddArc(x, y, d, d, 180f, 90f);
            path.AddLine(x + rad, y, cx, y);
            path.CloseFigure();
            return path;
        }

        private static GraphicsPath BuildClockwisePerimeterSubPath(float x, float y, float w, float h, float r, float fraction)
        {
            if (fraction >= 0.998f)
            {
                return CreateRoundedRectClockwiseFromTopCenter(x, y, w, h, r);
            }

            float rad = Math.Min(Math.Min(w, h) * 0.5f, r);
            float d = rad * 2f;
            float cx = x + w * 0.5f;
            float topHalf = Math.Max(0f, cx - (x + rad));
            float sideLen = Math.Max(0f, h - d);
            float horizLen = Math.Max(0f, w - d);
            float arcLen = (float)(0.5 * Math.PI * rad);
            float totalLen = 2f * topHalf + 2f * sideLen + horizLen + 4f * arcLen;
            float remaining = Math.Max(0f, Math.Min(totalLen, totalLen * fraction));

            var path = new GraphicsPath();

            if (remaining > 0f && topHalf > 0f)
            {
                float take = Math.Min(remaining, topHalf);
                path.AddLine(cx, y, cx + take, y);
                remaining -= take;
            }
            if (remaining > 0f && arcLen > 0f)
            {
                float take = Math.Min(remaining, arcLen);
                path.AddArc(x + w - d, y, d, d, 270f, 90f * (take / arcLen));
                remaining -= take;
            }
            if (remaining > 0f && sideLen > 0f)
            {
                float take = Math.Min(remaining, sideLen);
                path.AddLine(x + w, y + rad, x + w, y + rad + take);
                remaining -= take;
            }
            if (remaining > 0f && arcLen > 0f)
            {
                float take = Math.Min(remaining, arcLen);
                path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f * (take / arcLen));
                remaining -= take;
            }
            if (remaining > 0f && horizLen > 0f)
            {
                float take = Math.Min(remaining, horizLen);
                path.AddLine(x + w - rad, y + h, x + w - rad - take, y + h);
                remaining -= take;
            }
            if (remaining > 0f && arcLen > 0f)
            {
                float take = Math.Min(remaining, arcLen);
                path.AddArc(x, y + h - d, d, d, 90f, 90f * (take / arcLen));
                remaining -= take;
            }
            if (remaining > 0f && sideLen > 0f)
            {
                float take = Math.Min(remaining, sideLen);
                path.AddLine(x, y + h - rad, x, y + h - rad - take);
                remaining -= take;
            }
            if (remaining > 0f && arcLen > 0f)
            {
                float take = Math.Min(remaining, arcLen);
                path.AddArc(x, y, d, d, 180f, 90f * (take / arcLen));
                remaining -= take;
            }
            if (remaining > 0f && topHalf > 0f)
            {
                float take = Math.Min(remaining, topHalf);
                path.AddLine(x + rad, y, x + rad + take, y);
            }

            return path;
        }

        private static Color BlendColor(Color a, Color b, float bWeight)
        {
            float t = Math.Max(0f, Math.Min(1f, bWeight));
            int r = (int)Math.Round(a.R * (1f - t) + b.R * t);
            int g = (int)Math.Round(a.G * (1f - t) + b.G * t);
            int bl = (int)Math.Round(a.B * (1f - t) + b.B * t);
            return Color.FromArgb(255, r, g, bl);
        }

        private static Font CreateFont(float sizePx, System.Drawing.FontStyle style)
        {
            string[] preferred = new[] { "Segoe UI", "Arial" };
            foreach (string name in preferred)
            {
                try
                {
                    using (var ff = new FontFamily(name))
                    {
                        if (ff.IsStyleAvailable(style))
                        {
                            return new Font(ff, sizePx, style, GraphicsUnit.Pixel);
                        }
                    }
                }
                catch { }
            }
            return new Font(FontFamily.GenericSansSerif, sizePx, style, GraphicsUnit.Pixel);
        }
    }
}
