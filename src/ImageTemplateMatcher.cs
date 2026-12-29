using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;

namespace PT_Macro;

public sealed class ImageTemplateEntry
{
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool IsGoldCurrency { get; set; } = false;
}

public sealed record TemplateMatchHit(
    string Name,
    Point ScreenCenter,
    double ScorePercent,
    bool IsGold,
    string Detail,
    Rectangle ScreenBox = default);

public sealed class ImageTemplateMatcher
{
    private sealed class CompiledTemplate
    {
        public required ImageTemplateEntry Entry { get; init; }
        public required bool UseTooltipGlyphMask { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int ExpectedBoxWidth { get; init; }

        public bool[,] MaskGrid { get; init; } = new bool[0, 0];
        public Point[] OnPoints { get; init; } = Array.Empty<Point>();
        public Point[] OffPoints { get; init; } = Array.Empty<Point>();
        public Point Anchor1 { get; init; }
        public Point Anchor2 { get; init; }

        // Precomputed zero-mean float template for scale-invariant continuous ZNCC (125% / 150% DWM & ClearType)
        public float[] ZeroMeanWeights { get; init; } = Array.Empty<float>();
        public float ZeroMeanNorm { get; init; }

        public (int X, int Y, byte R, byte G, byte B)[] ForegroundColorSamples { get; init; } =
            Array.Empty<(int, int, byte, byte, byte)>();

        public string ModeSummary => UseTooltipGlyphMask
            ? (Entry.IsGoldCurrency
                ? $"배율자동+겹침투시: [숫자+원] ({Width}x{Height})"
                : $"배율자동+겹침투시: 이름표 ({Width}x{Height})")
            : $"배경제거: 아이콘전경 ({ForegroundColorSamples.Length}px)";
    }

    private sealed class DetectedNameplateBox
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom; // Top + 17
        public bool HasLeftWall;
        public bool HasRightWall;
        public readonly List<int> FrontOccluders = new();

        public int Width => Right - Left + 1;
    }

    private static readonly double[] DwmFallbackScales = { 1.25, 1.5 };

    private readonly List<CompiledTemplate> _compiled = new();
    private readonly object _lock = new();

    public static string TemplatesDirectory =>
        Path.Combine(MacroSettings.AppStorageDirectory, "templates");

    public static List<ImageTemplateEntry> CreateDefaultSixEntries()
    {
        return new List<ImageTemplateEntry>
        {
            new() { Name = "1. 마력 얼음", FileName = "1_마력_얼음.png", Enabled = true, IsGoldCurrency = false },
            new() { Name = "2. 이데타스 조각", FileName = "2_이데타스_조각.png", Enabled = true, IsGoldCurrency = false },
            new() { Name = "3. 골드 (XX원 이름표)", FileName = "3_골드_원.png", Enabled = true, IsGoldCurrency = true },
            new() { Name = "4. 기력약(특)", FileName = "4_기력약(특).png", Enabled = true, IsGoldCurrency = false },
            new() { Name = "5. 기력약(특)x2", FileName = "5_기력약(특)x2.png", Enabled = true, IsGoldCurrency = false },
            new() { Name = "6. 기력약(특)x3", FileName = "6_기력약(특)x3.png", Enabled = true, IsGoldCurrency = false }
        };
    }

    public static void EnsureDefaultTemplatesExtracted()
    {
        Directory.CreateDirectory(TemplatesDirectory);

        string[] defaultFiles =
        {
            "1_마력_얼음.png",
            "2_이데타스_조각.png",
            "3_골드_원.png",
            "4_기력약(특).png",
            "5_기력약(특)x2.png",
            "6_기력약(특)x3.png"
        };

        Assembly asm = Assembly.GetExecutingAssembly();
        foreach (string file in defaultFiles)
        {
            string dstPath = Path.Combine(TemplatesDirectory, file);
            if (!File.Exists(dstPath))
            {
                using Stream? s = asm.GetManifestResourceStream($"tmpl_{file}");
                if (s != null)
                {
                    using FileStream fs = File.Create(dstPath);
                    s.CopyTo(fs);
                }
            }
        }
    }

    public static bool IsTopOrSideBorderColor(byte r, byte g, byte b)
    {
        return Math.Abs(r - 99) <= 8 &&
               Math.Abs(g - 82) <= 8 &&
               Math.Abs(b - 41) <= 8;
    }

    public static bool IsBottomBorderColor(byte r, byte g, byte b)
    {
        return Math.Abs(r - 144) <= 9 &&
               Math.Abs(g - 115) <= 8 &&
               Math.Abs(b - 41) <= 8;
    }

    public static bool IsAnyBorderOrBevelColor(byte r, byte g, byte b)
    {
        if (IsTopOrSideBorderColor(r, g, b) || IsBottomBorderColor(r, g, b))
            return true;

        return Math.Abs(r - 165) <= 13 &&
               Math.Abs(g - 132) <= 13 &&
               Math.Abs(b - 57) <= 13;
    }

    public static bool IsNameplateFontColor(byte r, byte g, byte b)
    {
        int maxC = Math.Max(r, Math.Max(g, b));
        int minC = Math.Min(r, Math.Min(g, b));
        if (maxC - minC > 5)
            return false;

        return Math.Abs(r - 107) <= 7 || Math.Abs(r - 181) <= 7;
    }

    public static bool IsXRayOccludedFontColor(byte r, byte g, byte b)
    {
        int maxC = Math.Max(r, Math.Max(g, b));
        int minC = Math.Min(r, Math.Min(g, b));
        if (maxC - minC > 5)
            return false;

        return Math.Abs(r - 41) <= 6 ||
               Math.Abs(r - 74) <= 6 ||
               Math.Abs(r - 107) <= 7 ||
               Math.Abs(r - 181) <= 7;
    }

    public static Bitmap CreateBackgroundRemovedPreview(Bitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        var outBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);

        using var argb = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(argb))
        {
            g.DrawImage(src, new Rectangle(0, 0, w, h));
        }

        var borderColors = SamplePerimeterColors(argb);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color c = argb.GetPixel(x, y);
                bool isCheckerDark = ((x / 4) + (y / 4)) % 2 == 0;
                Color bgChecker = isCheckerDark
                    ? Color.FromArgb(255, 18, 22, 30)
                    : Color.FromArgb(255, 28, 34, 46);

                if (y < 25 && IsAnyBorderOrBevelColor(c.R, c.G, c.B))
                {
                    outBmp.SetPixel(x, y, Color.FromArgb(255, 215, 175, 75));
                }
                else if (y < 25 && IsNameplateFontColor(c.R, c.G, c.B))
                {
                    outBmp.SetPixel(x, y, Color.FromArgb(255, 250, 252, 255));
                }
                else if (y >= 21 && IsDistinctForegroundIconPixel(c, borderColors))
                {
                    outBmp.SetPixel(x, y, c);
                }
                else
                {
                    outBmp.SetPixel(x, y, bgChecker);
                }
            }
        }

        return outBmp;
    }

    private static List<(byte R, byte G, byte B)> SamplePerimeterColors(Bitmap bmp)
    {
        var list = new List<(byte R, byte G, byte B)>();
        int w = bmp.Width;
        int h = bmp.Height;
        int startY = Math.Min(h - 1, 21);

        for (int x = 0; x < w; x += 2)
        {
            Color cTop = bmp.GetPixel(x, startY);
            Color cBot = bmp.GetPixel(x, h - 1);
            list.Add((cTop.R, cTop.G, cTop.B));
            list.Add((cBot.R, cBot.G, cBot.B));
        }
        for (int y = startY; y < h; y += 2)
        {
            Color cL = bmp.GetPixel(0, y);
            Color cR = bmp.GetPixel(w - 1, y);
            list.Add((cL.R, cL.G, cL.B));
            list.Add((cR.R, cR.G, cR.B));
        }
        return list;
    }

    private static bool IsDistinctForegroundIconPixel(Color c, List<(byte R, byte G, byte B)> bgSamples)
    {
        if (c.R > c.G && c.G > c.B && (c.R - c.G) < 85 && c.B < 105 && c.R < 225)
        {
            foreach (var bg in bgSamples)
            {
                int dist = Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B);
                if (dist < 68)
                    return false;
            }
        }

        foreach (var bg in bgSamples)
        {
            int dist = Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B);
            if (dist < 42)
                return false;
        }

        return true;
    }

    public void ReloadTemplates(IEnumerable<ImageTemplateEntry> entries)
    {
        EnsureDefaultTemplatesExtracted();
        var list = new List<CompiledTemplate>();

        foreach (ImageTemplateEntry entry in entries)
        {
            string fullPath = Path.Combine(TemplatesDirectory, entry.FileName);
            if (!File.Exists(fullPath))
                continue;

            try
            {
                using var bmp = new Bitmap(fullPath);
                CompiledTemplate? ct = CompileBitmap(entry, bmp);
                if (ct != null)
                    list.Add(ct);
            }
            catch
            {
            }
        }

        lock (_lock)
        {
            _compiled.Clear();
            _compiled.AddRange(list);
        }
    }

    public string GetTemplateModeDescription(string fileName)
    {
        lock (_lock)
        {
            var found = _compiled.FirstOrDefault(c =>
                string.Equals(c.Entry.FileName, fileName, StringComparison.OrdinalIgnoreCase));
            return found?.ModeSummary ?? "미로드";
        }
    }

    private static CompiledTemplate? CompileBitmap(ImageTemplateEntry entry, Bitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        if (w < 6 || h < 6)
            return null;

        using var argb = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(argb))
        {
            g.DrawImage(src, new Rectangle(0, 0, w, h));
        }

        byte[,] rCh = new byte[w, h];
        byte[,] gCh = new byte[w, h];
        byte[,] bCh = new byte[w, h];
        byte[,] grayCh = new byte[w, h];
        byte[,] chromaCh = new byte[w, h];

        BitmapData data = argb.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int bytes = Math.Abs(data.Stride) * h;
            byte[] raw = new byte[bytes];
            Marshal.Copy(data.Scan0, raw, 0, bytes);

            for (int y = 0; y < h; y++)
            {
                int row = y * data.Stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte b = raw[idx];
                    byte g = raw[idx + 1];
                    byte r = raw[idx + 2];
                    bCh[x, y] = b;
                    gCh[x, y] = g;
                    rCh[x, y] = r;
                    grayCh[x, y] = (byte)((r + g + b) / 3);
                    chromaCh[x, y] = (byte)(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)));
                }
            }
        }
        finally
        {
            argb.UnlockBits(data);
        }

        int bestBorderY = -1;
        int bestBorderCount = 0;

        for (int y = 0; y < Math.Min(10, h); y++)
        {
            int cnt = 0;
            for (int x = 0; x < w; x++)
            {
                if (IsTopOrSideBorderColor(rCh[x, y], gCh[x, y], bCh[x, y]))
                    cnt++;
            }
            if (cnt > bestBorderCount)
            {
                bestBorderCount = cnt;
                bestBorderY = y;
            }
        }

        int leftWallX = -1, rightWallX = -1;
        if (bestBorderCount >= 12 && bestBorderY >= 0)
        {
            for (int x = 0; x < w; x++)
            {
                int wallCnt = 0;
                for (int ry = bestBorderY + 1; ry < Math.Min(h, bestBorderY + 17); ry++)
                {
                    if (IsTopOrSideBorderColor(rCh[x, ry], gCh[x, ry], bCh[x, ry]))
                        wallCnt++;
                }
                if (wallCnt >= 9)
                {
                    if (leftWallX < 0) leftWallX = x;
                    rightWallX = x;
                }
            }
        }

        int expectedBoxWidth = (!entry.IsGoldCurrency && leftWallX >= 0 && rightWallX > leftWallX + 18)
            ? (rightWallX - leftWallX + 1)
            : 0;

        int fontScanY0 = bestBorderCount >= 12 ? bestBorderY + 2 : 0;
        int fontScanY1 = bestBorderCount >= 12 ? Math.Min(h, bestBorderY + 17) : Math.Min(h, 22);

        bool[,] fontMask = new bool[w, h];
        int fontPixelCount = 0;
        int minX = w, minY = h, maxX = -1, maxY = -1;

        for (int y = fontScanY0; y < fontScanY1; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (IsNameplateFontColor(rCh[x, y], gCh[x, y], bCh[x, y]))
                {
                    fontMask[x, y] = true;
                    fontPixelCount++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (fontPixelCount < 22 && bestBorderCount >= 14)
        {
            fontPixelCount = 0;
            minX = w; minY = h; maxX = -1; maxY = -1;
            for (int y = fontScanY0; y < fontScanY1; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (chromaCh[x, y] <= 24 && grayCh[x, y] >= 88 && grayCh[x, y] <= 212)
                    {
                        fontMask[x, y] = true;
                        fontPixelCount++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
        }

        if (fontPixelCount >= 22 && maxX > minX && maxY > minY)
        {
            int x0 = Math.Max(0, minX - 1);
            int y0 = Math.Max(0, minY - 1);
            int x1 = Math.Min(w - 1, maxX + 2);
            int y1 = Math.Min(fontScanY1 - 1, maxY + 1);

            if (entry.IsGoldCurrency)
            {
                x0 = Math.Max(0, maxX - 9);
                x1 = Math.Min(w - 1, maxX + 2);
            }

            int mw = x1 - x0 + 1;
            int mh = y1 - y0 + 1;
            bool[,] grid = new bool[mw, mh];
            var onList = new List<Point>();
            var offList = new List<Point>();
            float[] rawVals = new float[mw * mh];
            float sum = 0f;

            for (int yy = 0; yy < mh; yy++)
            {
                for (int xx = 0; xx < mw; xx++)
                {
                    bool v = fontMask[x0 + xx, y0 + yy];
                    grid[xx, yy] = v;
                    if (v)
                    {
                        onList.Add(new Point(xx, yy));
                        rawVals[yy * mw + xx] = 1f;
                        sum += 1f;
                    }
                    else
                    {
                        offList.Add(new Point(xx, yy));
                    }
                }
            }

            float mean = sum / (mw * mh);
            double normSq = 0;
            for (int i = 0; i < rawVals.Length; i++)
            {
                rawVals[i] -= mean;
                normSq += rawVals[i] * rawVals[i];
            }

            if (onList.Count >= 18 && normSq > 1e-5)
            {
                int resolvedExpectedBoxWidth = expectedBoxWidth > 0
                    ? expectedBoxWidth
                    : (!entry.IsGoldCurrency ? mw + 10 : 0);

                return new CompiledTemplate
                {
                    Entry = entry,
                    UseTooltipGlyphMask = true,
                    Width = mw,
                    Height = mh,
                    ExpectedBoxWidth = resolvedExpectedBoxWidth,
                    MaskGrid = grid,
                    OnPoints = onList.ToArray(),
                    OffPoints = offList.ToArray(),
                    Anchor1 = onList[0],
                    Anchor2 = onList[onList.Count / 2],
                    ZeroMeanWeights = rawVals,
                    ZeroMeanNorm = (float)Math.Sqrt(normSq)
                };
            }
        }

        var bgColors = SamplePerimeterColors(argb);
        var fgSamples = new List<(int X, int Y, byte R, byte G, byte B)>();

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Color c = Color.FromArgb(rCh[x, y], gCh[x, y], bCh[x, y]);
                if (IsDistinctForegroundIconPixel(c, bgColors))
                {
                    fgSamples.Add((x, y, c.R, c.G, c.B));
                }
            }
        }

        if (fgSamples.Count > 220)
        {
            int stride = fgSamples.Count / 180;
            fgSamples = fgSamples.Where((_, idx) => idx % stride == 0).ToList();
        }

        if (fgSamples.Count < 10)
            return null;

        return new CompiledTemplate
        {
            Entry = entry,
            UseTooltipGlyphMask = false,
            Width = w,
            Height = h,
            ForegroundColorSamples = fgSamples.ToArray()
        };
    }

    public List<TemplateMatchHit> MatchScreenBitmap(
        Bitmap rawBmp,
        Rectangle captureRect,
        int thresholdPercent,
        Func<Point, bool>? isPointExcluded)
    {
        CompiledTemplate[] activeTemplates;
        lock (_lock)
        {
            activeTemplates = _compiled.Where(c => c.Entry.Enabled).ToArray();
        }

        var allHits = new List<TemplateMatchHit>();
        if (activeTemplates.Length == 0 || rawBmp.Width < 24 || rawBmp.Height < 24)
            return allHits;

        double minScore = Math.Clamp(thresholdPercent, 70, 99) / 100.0;

        // Pass 1: 1.0x Exact Pixel + X-Ray Overlap Engine (~10ms)
        List<TemplateMatchHit> nativeHits = ScanNativeExactXRay(
            rawBmp, captureRect, activeTemplates, minScore, isPointExcluded);

        foreach (var h in nativeHits)
            AddWithNms(allHits, h);

        if (allHits.Count > 0)
            return allHits;

        // Pass 2: Aspect-Aware Multi-Scale Continuous ZNCC Engine
        bool isWideAspect = rawBmp.Width > (int)(rawBmp.Height * 1.52);
        bool isCompactWidth = rawBmp.Width < 960;

        var scalePairs = new List<(double ScaleX, double ScaleY)>(10)
        {
            (1.00, 1.00)
        };
        if (isWideAspect)
        {
            // Prioritize 4:3 -> 16:9 panel-stretch ratios before uniform 1.25x/1.50x so narrow '원' doesn't early-break!
            scalePairs.Add((1.333, 1.00));   // 1024x768 stretched to 1366x768
            scalePairs.Add((1.875, 1.406));  // 1024x768 stretched to 1920x1080
        }
        scalePairs.Add((1.25, 1.25));
        scalePairs.Add((1.50, 1.50));
        scalePairs.Add((1.12, 1.12));
        scalePairs.Add((1.333, 1.333));
        if (isCompactWidth)
        {
            scalePairs.Add((0.90, 0.90));
            scalePairs.Add((0.80, 0.80));
        }

        foreach (var (sx, sy) in scalePairs)
        {
            int sw = (int)Math.Round(rawBmp.Width / sx);
            int sh = (int)Math.Round(rawBmp.Height / sy);
            if (sw < 48 || sh < 32 || sw > 3200 || sh > 2400)
                continue;

            bool isIdentity = Math.Abs(sx - 1.0) <= 0.01 && Math.Abs(sy - 1.0) <= 0.01;
            using Bitmap? scaledBmp = !isIdentity
                ? ResizeStandardBilinear(rawBmp, sw, sh)
                : null;

            List<TemplateMatchHit> scaleHits = ScanContinuousZnccPass(
                scaledBmp ?? rawBmp,
                sx,
                sy,
                captureRect,
                activeTemplates,
                minScore,
                isPointExcluded);

            foreach (var h in scaleHits)
                AddWithNms(allHits, h);

            if (allHits.Count > 0)
                break;
        }

        return allHits;
    }

    private static Bitmap ResizeStandardBilinear(Bitmap src, int nw, int nh)
    {
        var dst = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(src, new Rectangle(0, 0, nw, nh));
        }
        return dst;
    }

    /// <summary>
    /// Fast O(1)-prefix-gated Continuous Zero-Mean Normalized Cross-Correlation (ZNCC) scanner.
    /// Invariant to 125%/150% Windows DWM bilinear scaling, ClearType font smoothing, and gamma shifts,
    /// while maintaining 0 false positives on empty ground and X-ray safe-click on overlaps.
    /// </summary>
    private static List<TemplateMatchHit> ScanContinuousZnccPass(
        Bitmap workBmp,
        double scaleX,
        double scaleY,
        Rectangle captureRect,
        CompiledTemplate[] activeTemplates,
        double userMinScore,
        Func<Point, bool>? isPointExcluded)
    {
        var hits = new List<TemplateMatchHit>();
        CompiledTemplate[] glyphTemplates = activeTemplates.Where(t => t.UseTooltipGlyphMask).ToArray();
        if (glyphTemplates.Length == 0)
            return hits;

        int w = workBmp.Width;
        int h = workBmp.Height;

        byte[] rArr = new byte[w * h];
        byte[] gArr = new byte[w * h];
        byte[] bArr = new byte[w * h];
        byte[] grayArr = new byte[w * h];
        byte[] chromaArr = new byte[w * h];

        BitmapData data = workBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int byteCount = Math.Abs(data.Stride) * h;
            byte[] buf = new byte[byteCount];
            Marshal.Copy(data.Scan0, buf, 0, byteCount);

            for (int y = 0; y < h; y++)
            {
                int rowOff = y * data.Stride;
                int dstOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = rowOff + x * 4;
                    byte b = buf[idx];
                    byte g = buf[idx + 1];
                    byte r = buf[idx + 2];

                    int p = dstOff + x;
                    rArr[p] = r;
                    gArr[p] = g;
                    bArr[p] = b;
                    grayArr[p] = (byte)((r + g + b) / 3);
                    chromaArr[p] = (byte)(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)));
                }
            }
        }
        finally
        {
            workBmp.UnlockBits(data);
        }

        // 5x5 local dark-box floor
        byte[] hMin = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                byte m = grayArr[row + x];
                if (x >= 1 && grayArr[row + x - 1] < m) m = grayArr[row + x - 1];
                if (x >= 2 && grayArr[row + x - 2] < m) m = grayArr[row + x - 2];
                if (x + 1 < w && grayArr[row + x + 1] < m) m = grayArr[row + x + 1];
                if (x + 2 < w && grayArr[row + x + 2] < m) m = grayArr[row + x + 2];
                hMin[row + x] = m;
            }
        }

        byte[] min5Arr = new byte[w * h];
        float[] sig = new float[w * h];
        bool[] borderMap = new bool[w * h];

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int p = row + x;
                byte min5 = hMin[p];
                if (y >= 1 && hMin[(y - 1) * w + x] < min5) min5 = hMin[(y - 1) * w + x];
                if (y >= 2 && hMin[(y - 2) * w + x] < min5) min5 = hMin[(y - 2) * w + x];
                if (y + 1 < h && hMin[(y + 1) * w + x] < min5) min5 = hMin[(y + 1) * w + x];
                if (y + 2 < h && hMin[(y + 2) * w + x] < min5) min5 = hMin[(y + 2) * w + x];
                min5Arr[p] = min5;

                byte r = rArr[p], g = gArr[p], b = bArr[p];
                byte gr = grayArr[p], ch = chromaArr[p];

                // Font contrast signal strictly inside dark nameplate boxes (min5 <= 90, low chroma <= 38)
                if (min5 <= 90 && ch <= 38 && gr > min5)
                {
                    sig[p] = Math.Min(120f, gr - min5);
                }

                // Warm gold border adjacent to dark box interior
                if (min5 <= 82 && r > g && g >= (b > 6 ? b - 6 : 0) && (r - b) >= 14 && r >= 60 && r <= 200)
                {
                    borderMap[p] = true;
                }
            }
        }

        // Build 3-row-band horizontal prefix sum of borderMap so border checks are O(1)!
        int pw = w + 1;
        int[] bandBorderPrefix = new int[h * pw];
        for (int y = 0; y < h; y++)
        {
            int run = 0;
            int y0 = Math.Max(0, y - 1), y1 = Math.Min(h - 1, y + 1);
            for (int x = 0; x < w; x++)
            {
                bool hit = borderMap[y * w + x] || borderMap[y0 * w + x] || borderMap[y1 * w + x];
                if (hit) run++;
                bandBorderPrefix[y * pw + x + 1] = run;
            }
        }

        // Also build 2D integral image of sig & sig^2 for O(1) patch mean/std gating!
        double[] intSig = new double[(h + 1) * pw];
        double[] intSigSq = new double[(h + 1) * pw];
        for (int y = 1; y <= h; y++)
        {
            double rSum = 0, rSq = 0;
            int sRow = (y - 1) * w;
            int cRow = y * pw;
            int pRow = (y - 1) * pw;
            for (int x = 1; x <= w; x++)
            {
                float v = sig[sRow + x - 1];
                rSum += v;
                rSq += v * v;
                intSig[cRow + x] = intSig[pRow + x] + rSum;
                intSigSq[cRow + x] = intSigSq[pRow + x] + rSq;
            }
        }

        foreach (CompiledTemplate tmpl in glyphTemplates)
        {
            int tw = tmpl.Width;
            int th = tmpl.Height;
            int area = tw * th;
            if (h <= th + 8 || w <= tw + 12)
                continue;

            bool isSubScale = scaleX < 0.95 || scaleY < 0.95;
            double minCorr = tmpl.Entry.IsGoldCurrency
                ? (isSubScale ? 0.74 : Math.Max(0.87, userMinScore - 0.02))
                : (isSubScale ? 0.73 : Math.Max(0.80, userMinScore - 0.08));

            double minVariance = isSubScale ? 18.0 : 42.0;
            double minSubCorr = isSubScale ? 0.45 : 0.56;
            float digitSigMin = isSubScale ? 7f : 10f;

            int reqHorizBorder = tmpl.Entry.IsGoldCurrency ? 13 : Math.Max(16, (int)(tw * 0.45));
            int a1x = tmpl.Anchor1.X, a1y = tmpl.Anchor1.Y;
            int a2x = tmpl.Anchor2.X, a2y = tmpl.Anchor2.Y;
            float[] weights = tmpl.ZeroMeanWeights;
            float tNorm = tmpl.ZeroMeanNorm;

            for (int y = 3; y <= h - th - 5; y++)
            {
                int topBy = Math.Max(0, y - 3);
                int botBy = Math.Min(h - 1, y + 14);
                int anchorRow = (y + a1y) * w;
                int anchor2Row = (y + a2y) * w;

                for (int x = 8; x <= w - tw - 5; x++)
                {
                    float aSig = sig[anchorRow + x + a1x];
                    if (aSig < 6f && sig[anchorRow + x + a1x + 1] < 6f && sig[anchorRow + w + x + a1x] < 6f)
                        continue;

                    if (!tmpl.Entry.IsGoldCurrency)
                    {
                        float a2Sig = sig[anchor2Row + x + a2x];
                        if (a2Sig < 6f && sig[anchor2Row + x + a2x + 1] < 6f && sig[anchor2Row + w + x + a2x] < 6f)
                            continue;
                    }

                    // O(1) horizontal nameplate border check!
                    int bx0 = Math.Max(0, x - (tmpl.Entry.IsGoldCurrency ? 22 : 6));
                    int bx1 = Math.Min(w, x + tw + 4);
                    int topSpan = bandBorderPrefix[topBy * pw + bx1] - bandBorderPrefix[topBy * pw + bx0];
                    int botSpan = bandBorderPrefix[botBy * pw + bx1] - bandBorderPrefix[botBy * pw + bx0];
                    if (topSpan < reqHorizBorder && botSpan < reqHorizBorder)
                        continue;

                    // O(1) patch variance check (prevents low-energy noise correlation)
                    double sumS = intSig[(y + th) * pw + (x + tw)] - intSig[y * pw + (x + tw)] - intSig[(y + th) * pw + x] + intSig[y * pw + x];
                    double sumSq = intSigSq[(y + th) * pw + (x + tw)] - intSigSq[y * pw + (x + tw)] - intSigSq[(y + th) * pw + x] + intSigSq[y * pw + x];
                    double variance = (sumSq - (sumS * sumS) / area) / area;
                    if (variance < minVariance)
                        continue;

                    int goldBotNoise = 0;
                    if (tmpl.Entry.IsGoldCurrency)
                    {
                        // A gold '[XX원]' box is always 26..54px wide, so 38..54px to the left of '원' its top border has ALREADY ended!
                        // Instantly rejects wide 140px minimap headers ('정령의 숲') and 300px bottom HUD bars!
                        int lExt0 = Math.Max(0, x - 54);
                        int lExt1 = Math.Max(0, x - 38);
                        int leftHudContinuation = bandBorderPrefix[topBy * pw + lExt1] - bandBorderPrefix[topBy * pw + lExt0];
                        if (leftHudContinuation >= 14)
                            continue;

                        int dCnt = 0;
                        for (int dy = 1; dy <= Math.Min(9, th - 2); dy++)
                        {
                            int rOff = (y + dy) * w;
                            for (int dx = -7; dx <= -2; dx++)
                                if (sig[rOff + x + dx] >= digitSigMin) dCnt++;
                        }
                        int botDigitRow = Math.Min(h - 1, y + th - (isSubScale ? 1 : 2)) * w;
                        float botNoiseMin = isSubScale ? 24f : 14f;
                        for (int dx = -7; dx <= -2; dx++)
                            if (sig[botDigitRow + x + dx] >= botNoiseMin) goldBotNoise++;

                        if (dCnt < (isSubScale ? 3 : 4))
                            continue;

                        int rWall = CountVerticalBandHits(borderMap, w, h, Math.Min(w - 1, x + tw - 2), Math.Min(w - 1, x + tw + 5), topBy + 1, topBy + 16);
                        int lWall = CountVerticalBandHits(borderMap, w, h, Math.Max(0, x - 34), Math.Max(0, x - 6), topBy + 1, topBy + 16);
                        if (rWall < (isSubScale ? 4 : 6) && lWall < (isSubScale ? 4 : 7))
                            continue;
                    }

                    // Compute ZNCC Pearson correlation!
                    float dot = 0f;
                    for (int dy = 0; dy < th; dy++)
                    {
                        int sOff = (y + dy) * w + x;
                        int tOff = dy * tw;
                        for (int dx = 0; dx < tw; dx++)
                        {
                            dot += sig[sOff + dx] * weights[tOff + dx];
                        }
                    }

                    double patchNorm = Math.Sqrt(variance * area);
                    double corr = dot / (patchNorm * tNorm);
                    if (tmpl.Entry.IsGoldCurrency && goldBotNoise > 1)
                        corr = 0.0;

                    bool overlapDetected = false;
                    if (corr < minCorr && tmpl.Entry.IsGoldCurrency && topSpan >= 14 &&
                        Math.Abs(scaleX - scaleY) < 0.03 && scaleX >= 1.15 && scaleX <= 1.55)
                    {
                        double maskedCorr = EvaluateMaskedGoldZncc(sig, grayArr, borderMap, w, h, x, y, tw, th, tmpl.MaskGrid);
                        if (maskedCorr >= 0.58)
                        {
                            // Double-verify presence of gold coin highlight pixels 18..56px below the overlapped '[XX원]' box
                            int coinVerify = 0;
                            int cy0 = Math.Min(h - 1, y + 18), cy1 = Math.Min(h - 1, y + 56);
                            int cx0 = Math.Max(0, x - 28), cx1 = Math.Min(w - 1, x + 16);
                            for (int cy = cy0; cy <= cy1 && coinVerify < 6; cy++)
                            {
                                int cRow = cy * w;
                                for (int cx = cx0; cx <= cx1; cx++)
                                {
                                    int cp = cRow + cx;
                                    if (rArr[cp] >= 235 && gArr[cp] >= 222 && bArr[cp] >= 55 && bArr[cp] <= 162 &&
                                        (rArr[cp] - bArr[cp]) >= 82)
                                    {
                                        coinVerify++;
                                    }
                                }
                            }

                            if (coinVerify >= 6)
                            {
                                corr = Math.Max(minCorr, maskedCorr);
                                overlapDetected = true;
                            }
                        }
                    }

                    if (corr < minCorr)
                        continue;

                    // Per-syllable 11px verification for named items (rejects '기력약(소)x3' vs '기력약(특)x3'!)
                    if (!tmpl.Entry.IsGoldCurrency && tw >= 22)
                    {
                        bool badSyllable = false;
                        for (int sx = 0; sx <= tw - 11; sx += 5)
                        {
                            double tSum = 0, sSum = 0, tSq = 0, sSq = 0, ts = 0;
                            int n = 11 * th;
                            int onCnt = 0;
                            for (int dy = 0; dy < th; dy++)
                            {
                                for (int dx = sx; dx < sx + 11; dx++)
                                {
                                    float tv = tmpl.MaskGrid[dx, dy] ? 1f : 0f;
                                    if (tv > 0.5f) onCnt++;
                                    float sv = sig[(y + dy) * w + x + dx];
                                    tSum += tv; sSum += sv;
                                    tSq += tv * tv; sSq += sv * sv;
                                    ts += tv * sv;
                                }
                            }
                            if (onCnt < 9) continue;
                            double tVar = tSq - (tSum * tSum) / n;
                            double sVar = sSq - (sSum * sSum) / n;
                            if (sVar < (isSubScale ? 12.0 : 25.0) * n) { badSyllable = true; break; }
                            double subCorr = (ts - (tSum * sSum) / n) / Math.Sqrt(tVar * sVar);
                            if (subCorr < minSubCorr)
                            {
                                badSyllable = true;
                                break;
                            }
                        }
                        if (badSyllable)
                            continue;

                        // Anti-Substring Guard: walk outward ONLY while still inside the same dark bordered nameplate box!
                        int extraLeftSig = 0;
                        int maxLeftScan = Math.Max(1, x - 13);
                        int noBorderLeft = 0;
                        for (int lx = x - 2; lx >= maxLeftScan; lx--)
                        {
                            bool hasHorizFrame = (bandBorderPrefix[topBy * pw + lx + 1] > bandBorderPrefix[topBy * pw + lx]) ||
                                                 (bandBorderPrefix[botBy * pw + lx + 1] > bandBorderPrefix[botBy * pw + lx]);
                            if (!hasHorizFrame)
                            {
                                noBorderLeft++;
                                if (noBorderLeft >= 2) break; // Exited the nameplate box!
                            }
                            else
                            {
                                noBorderLeft = 0;
                            }

                            int wallRows = 0;
                            for (int dy = 0; dy < th; dy++)
                            {
                                int wp = (y + dy) * w + lx;
                                if ((grayArr[wp] - min5Arr[wp]) >= 11 && rArr[wp] > gArr[wp] && (rArr[wp] - bArr[wp]) >= 18)
                                    wallRows++;
                            }
                            if (wallRows >= Math.Max(5, th - 6))
                                break; // Reached left vertical gold border wall!

                            if (lx <= x - 3)
                            {
                                for (int dy = 1; dy < th - 1; dy++)
                                {
                                    int sp = (y + dy) * w + lx;
                                    if (sig[sp] >= 22f && chromaArr[sp] <= 26) extraLeftSig++;
                                }
                            }
                        }
                        if (extraLeftSig >= 6)
                            continue;

                        int extraRightSig = 0;
                        int maxRightScan = Math.Min(w - 2, x + tw + 12);
                        int noBorderRight = 0;
                        for (int rx = x + tw + 1; rx <= maxRightScan; rx++)
                        {
                            bool hasHorizFrame = (bandBorderPrefix[topBy * pw + rx + 1] > bandBorderPrefix[topBy * pw + rx]) ||
                                                 (bandBorderPrefix[botBy * pw + rx + 1] > bandBorderPrefix[botBy * pw + rx]);
                            if (!hasHorizFrame)
                            {
                                noBorderRight++;
                                if (noBorderRight >= 2) break; // Exited the nameplate box!
                            }
                            else
                            {
                                noBorderRight = 0;
                            }

                            int wallRows = 0;
                            for (int dy = 0; dy < th; dy++)
                            {
                                int wp = (y + dy) * w + rx;
                                if ((grayArr[wp] - min5Arr[wp]) >= 11 && rArr[wp] > gArr[wp] && (rArr[wp] - bArr[wp]) >= 18)
                                    wallRows++;
                            }
                            if (wallRows >= Math.Max(5, th - 6))
                                break; // Reached right vertical gold border wall!

                            if (rx >= x + tw + 2)
                            {
                                for (int dy = 1; dy < th - 1; dy++)
                                {
                                    int sp = (y + dy) * w + rx;
                                    if (sig[sp] >= 22f && chromaArr[sp] <= 26) extraRightSig++;
                                }
                            }
                        }
                        if (extraRightSig >= 6)
                            continue;
                    }

                    // Determine safe click coordinate (if overlapped, click top-left exposed strip!)
                    int clickLocalX = x + (tmpl.Entry.IsGoldCurrency ? 0 : tw / 2);
                    int clickLocalY = topBy + 9;
                    if (overlapDetected)
                    {
                        clickLocalX = Math.Max(4, x - 12);
                        clickLocalY = Math.Max(4, topBy + 4);
                    }

                    Point screenPt = new(
                        captureRect.Left + (int)Math.Round(clickLocalX * scaleX),
                        captureRect.Top + (int)Math.Round(clickLocalY * scaleY));

                    if (isPointExcluded != null && isPointExcluded(screenPt))
                        continue;

                    int boxLocalL = tmpl.Entry.IsGoldCurrency ? Math.Max(0, x - 24) : Math.Max(0, x - 5);
                    int boxLocalR = Math.Min(w - 1, x + tw + 4);
                    int boxLocalT = topBy;
                    int boxLocalB = Math.Min(h - 1, topBy + 17);
                    var screenBox = new Rectangle(
                        captureRect.Left + (int)Math.Round(boxLocalL * scaleX),
                        captureRect.Top + (int)Math.Round(boxLocalT * scaleY),
                        Math.Max(16, (int)Math.Round((boxLocalR - boxLocalL + 1) * scaleX)),
                        Math.Max(12, (int)Math.Round((boxLocalB - boxLocalT + 1) * scaleY)));

                    string scaleLabel = Math.Abs(scaleX - scaleY) < 0.02
                        ? $"배율{scaleX:F2}x·정밀일치"
                        : $"와이드{scaleX:F2}x{scaleY:F2}·정밀일치";
                    if (overlapDetected)
                        scaleLabel += "·겹침";

                    AddWithNms(hits, new TemplateMatchHit(
                        tmpl.Entry.Name,
                        screenPt,
                        Math.Round(Math.Min(100.0, corr * 100.0), 1),
                        tmpl.Entry.IsGoldCurrency,
                        scaleLabel,
                        screenBox));
                }
            }
        }

        return hits;
    }

    private static double EvaluateMaskedGoldZncc(
        float[] sig,
        byte[] grayArr,
        bool[] borderMap,
        int w,
        int h,
        int x,
        int y,
        int tw,
        int th,
        bool[,] maskGrid)
    {
        var tVals = new List<float>(tw * th);
        var sVals = new List<float>(tw * th);
        int visOn = 0;
        bool hasInteriorFrontBorder = false;

        for (int dy = 0; dy < th; dy++)
        {
            int py = y + dy;
            if (py >= h) break;

            int rowBorders = 0;
            for (int dx = 0; dx < tw; dx++)
                if (borderMap[py * w + x + dx]) rowBorders++;
            if (rowBorders >= tw / 2)
            {
                if (dy >= 3 && dy <= th - 2 && py + 11 < h)
                {
                    int wideBorder = 0;
                    int darkBelowSum1 = 0;
                    int darkBelowSum2 = 0;
                    int wxEnd = Math.Min(w, x + 28);
                    int span = Math.Max(1, wxEnd - x);
                    for (int bx = x; bx < wxEnd; bx++)
                    {
                        if (borderMap[py * w + bx]) wideBorder++;
                        darkBelowSum1 += grayArr[(py + 3) * w + bx];
                        darkBelowSum2 += grayArr[(py + 10) * w + bx];
                    }
                    if (wideBorder >= 16 && (darkBelowSum1 / span) <= 62 && (darkBelowSum2 / span) <= 68)
                        hasInteriorFrontBorder = true;
                }
                continue;
            }

            for (int dx = 0; dx < tw; dx++)
            {
                int px = x + dx;
                // Skip ±1 vertical pixel around front border lines to eliminate 125%/150% bilinear border bleed!
                if (borderMap[py * w + px] ||
                    (py > 0 && borderMap[(py - 1) * w + px]) ||
                    (py + 1 < h && borderMap[(py + 1) * w + px]))
                {
                    continue;
                }

                float sv = sig[py * w + px];
                bool tv = maskGrid[dx, dy];
                // If front box drew bright foreground text (>48) on an OffPoint in the bottom overlapped half, skip!
                if (!tv && dy >= 5 && sv > 45f)
                    continue;

                if (tv) visOn++;
                tVals.Add(tv ? 1f : 0f);
                sVals.Add(Math.Min(38f, sv));
            }
        }

        if (!hasInteriorFrontBorder || visOn < 6 || tVals.Count < 14)
            return 0.0;

        int n = tVals.Count;
        double tSum = 0, sSum = 0, tSq = 0, sSq = 0, ts = 0;
        for (int i = 0; i < n; i++)
        {
            double tv = tVals[i], sv = sVals[i];
            tSum += tv; sSum += sv;
            tSq += tv * tv; sSq += sv * sv;
            ts += tv * sv;
        }
        double denom = Math.Sqrt(Math.Max(0, (tSq - tSum * tSum / n) * (sSq - sSum * sSum / n)));
        return denom > 1e-4 ? (ts - tSum * sSum / n) / denom : 0.0;
    }

    private static int CountVerticalBandHits(bool[] borderMap, int w, int h, int x0, int x1, int y0, int y1)
    {
        y0 = Math.Max(0, y0);
        y1 = Math.Min(h - 1, y1);
        int best = 0;
        for (int x = x0; x <= x1; x++)
        {
            int cnt = 0;
            for (int y = y0; y <= y1; y++)
            {
                if (borderMap[y * w + x] ||
                    (x > 0 && borderMap[y * w + x - 1]) ||
                    (x + 1 < w && borderMap[y * w + x + 1]))
                {
                    cnt++;
                }
            }
            if (cnt > best) best = cnt;
        }
        return best;
    }

    private static List<TemplateMatchHit> ScanNativeExactXRay(
        Bitmap workBmp,
        Rectangle captureRect,
        CompiledTemplate[] activeTemplates,
        double minScore,
        Func<Point, bool>? isPointExcluded)
    {
        var hits = new List<TemplateMatchHit>();
        int w = workBmp.Width;
        int h = workBmp.Height;

        byte[] rArr = new byte[w * h];
        byte[] gArr = new byte[w * h];
        byte[] bArr = new byte[w * h];
        byte[] grayArr = new byte[w * h];
        bool[] topSideBorder = new bool[w * h];
        bool[] botBorder = new bool[w * h];
        bool[] anyBorderOrBevel = new bool[w * h];
        bool[] fgFont = new bool[w * h];
        bool[] xrayFont = new bool[w * h];

        BitmapData data = workBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int byteCount = Math.Abs(data.Stride) * h;
            byte[] buf = new byte[byteCount];
            Marshal.Copy(data.Scan0, buf, 0, byteCount);

            for (int y = 0; y < h; y++)
            {
                int rowOff = y * data.Stride;
                int dstOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = rowOff + x * 4;
                    byte b = buf[idx];
                    byte g = buf[idx + 1];
                    byte r = buf[idx + 2];

                    int p = dstOff + x;
                    rArr[p] = r;
                    gArr[p] = g;
                    bArr[p] = b;
                    grayArr[p] = (byte)((r + g + b) / 3);

                    bool isTs = IsTopOrSideBorderColor(r, g, b);
                    bool isBt = !isTs && IsBottomBorderColor(r, g, b);
                    topSideBorder[p] = isTs;
                    botBorder[p] = isBt;
                    anyBorderOrBevel[p] = isTs || isBt || IsAnyBorderOrBevelColor(r, g, b);

                    bool isFg = IsNameplateFontColor(r, g, b);
                    fgFont[p] = isFg;
                    xrayFont[p] = isFg || IsXRayOccludedFontColor(r, g, b);
                }
            }
        }
        finally
        {
            workBmp.UnlockBits(data);
        }

        List<DetectedNameplateBox> boxes = ReconstructNativeNameplateBoxes(topSideBorder, botBorder, fgFont, grayArr, w, h);

        CompiledTemplate[] glyphTemplates = activeTemplates.Where(t => t.UseTooltipGlyphMask).ToArray();
        if (glyphTemplates.Length > 0 && boxes.Count > 0)
        {
            for (int bi = 0; bi < boxes.Count; bi++)
            {
                DetectedNameplateBox box = boxes[bi];
                CompiledTemplate? bestTmpl = null;
                double bestBoxScore = 0;
                bool bestWasOccluded = false;

                foreach (CompiledTemplate tmpl in glyphTemplates)
                {
                    if (TryMatchTemplateInBox(
                            box, boxes, tmpl, minScore,
                            fgFont, xrayFont, anyBorderOrBevel, w, h,
                            out double sc, out bool wasOccluded))
                    {
                        if (sc > bestBoxScore)
                        {
                            bestBoxScore = sc;
                            bestTmpl = tmpl;
                            bestWasOccluded = wasOccluded;
                        }
                    }
                }

                if (bestTmpl != null)
                {
                    Point localClick = ComputeSafeUnoccludedClickPoint(
                        box, boxes, bestTmpl.Entry.IsGoldCurrency, rArr, gArr, bArr, w, h);

                    Point screenPt = new(
                        captureRect.Left + localClick.X,
                        captureRect.Top + localClick.Y);

                    if (isPointExcluded == null || !isPointExcluded(screenPt))
                    {
                        var screenBox = new Rectangle(
                            captureRect.Left + box.Left,
                            captureRect.Top + box.Top,
                            box.Width,
                            box.Bottom - box.Top + 1);

                        string detail = bestWasOccluded ? "겹침투시·안전클릭" : "배경제거·이름표일치";
                        AddWithNms(hits, new TemplateMatchHit(
                            bestTmpl.Entry.Name,
                            screenPt,
                            Math.Round(bestBoxScore * 100.0, 1),
                            bestTmpl.Entry.IsGoldCurrency,
                            detail,
                            screenBox));
                    }
                }
            }
        }

        foreach (CompiledTemplate tmpl in activeTemplates.Where(t => !t.UseTooltipGlyphMask && t.ForegroundColorSamples.Length > 0))
        {
            var samples = tmpl.ForegroundColorSamples;
            var s0 = samples[0];
            var sMid = samples[samples.Length / 2];
            int sampleCount = samples.Length;

            for (int y = 0; y <= h - tmpl.Height; y++)
            {
                for (int x = 0; x <= w - tmpl.Width; x++)
                {
                    int p0 = (y + s0.Y) * w + (x + s0.X);
                    if (Math.Abs(rArr[p0] - s0.R) + Math.Abs(gArr[p0] - s0.G) + Math.Abs(bArr[p0] - s0.B) > 60)
                        continue;

                    int pM = (y + sMid.Y) * w + (x + sMid.X);
                    if (Math.Abs(rArr[pM] - sMid.R) + Math.Abs(gArr[pM] - sMid.G) + Math.Abs(bArr[pM] - sMid.B) > 60)
                        continue;

                    long diffSum = 0;
                    long maxDiffAllowed = (long)((1.0 - minScore) * 70.0 * 3.0 * sampleCount);

                    for (int i = 0; i < sampleCount; i++)
                    {
                        var s = samples[i];
                        int p = (y + s.Y) * w + (x + s.X);
                        diffSum += Math.Abs(rArr[p] - s.R) + Math.Abs(gArr[p] - s.G) + Math.Abs(bArr[p] - s.B);
                        if (diffSum > maxDiffAllowed)
                            break;
                    }

                    if (diffSum <= maxDiffAllowed)
                    {
                        double meanDiff = diffSum / (3.0 * sampleCount);
                        double score = Math.Clamp(1.0 - (meanDiff / 70.0), 0.0, 1.0);
                        if (score >= minScore)
                        {
                            Point screenPt = new(
                                captureRect.Left + x + tmpl.Width / 2,
                                captureRect.Top + y + tmpl.Height / 2);

                            if (isPointExcluded != null && isPointExcluded(screenPt))
                                continue;

                            AddWithNms(hits, new TemplateMatchHit(
                                tmpl.Entry.Name,
                                screenPt,
                                Math.Round(score * 100.0, 1),
                                tmpl.Entry.IsGoldCurrency,
                                "배경제거·아이콘전경일치",
                                new Rectangle(captureRect.Left + x, captureRect.Top + y, tmpl.Width, tmpl.Height)));
                        }
                    }
                }
            }
        }

        return hits;
    }

    private static List<DetectedNameplateBox> ReconstructNativeNameplateBoxes(
        bool[] topSideBorder,
        bool[] botBorder,
        bool[] fgFont,
        byte[] grayArr,
        int w,
        int h)
    {
        var raw = new List<DetectedNameplateBox>();

        for (int ty = 0; ty <= h - 18; ty++)
        {
            int by = ty + 17;
            int topRow = ty * w;
            int botRow = by * w;

            int segStart = -1;
            int lastX = -10;

            for (int x = 0; x < w; x++)
            {
                if (topSideBorder[topRow + x] || botBorder[botRow + x])
                {
                    if (segStart < 0)
                        segStart = x;
                    else if (x - lastX > 3)
                    {
                        TryAddNativeBoxCandidates(raw, topSideBorder, botBorder, fgFont, grayArr, w, h, ty, by, segStart, lastX);
                        segStart = x;
                    }
                    lastX = x;
                }
            }

            if (segStart >= 0)
                TryAddNativeBoxCandidates(raw, topSideBorder, botBorder, fgFont, grayArr, w, h, ty, by, segStart, lastX);
        }

        var boxes = new List<DetectedNameplateBox>();
        foreach (var cand in raw)
        {
            bool dup = false;
            for (int i = 0; i < boxes.Count; i++)
            {
                var ex = boxes[i];
                if (Math.Abs(ex.Top - cand.Top) <= 2 &&
                    Math.Abs(ex.Left - cand.Left) <= 3 &&
                    Math.Abs(ex.Right - cand.Right) <= 3)
                {
                    if ((cand.HasLeftWall && cand.HasRightWall) && !(ex.HasLeftWall && ex.HasRightWall))
                        boxes[i] = cand;
                    dup = true;
                    break;
                }
            }
            if (!dup)
                boxes.Add(cand);
        }

        for (int i = 0; i < boxes.Count; i++)
        {
            var a = boxes[i];
            for (int j = 0; j < boxes.Count; j++)
            {
                if (i == j) continue;
                var b = boxes[j];

                if (b.Right <= a.Left + 1 || b.Left >= a.Right - 1 ||
                    b.Bottom <= a.Top + 1 || b.Top >= a.Bottom - 1)
                    continue;

                int bInsideA = CountIntactBorderInside(b, a, topSideBorder, botBorder, w);
                int aInsideB = CountIntactBorderInside(a, b, topSideBorder, botBorder, w);

                if (bInsideA >= 3 && bInsideA > aInsideB)
                    a.FrontOccluders.Add(j);
            }
        }

        return boxes;
    }

    private static void TryAddNativeBoxCandidates(
        List<DetectedNameplateBox> raw,
        bool[] topSideBorder,
        bool[] botBorder,
        bool[] fgFont,
        byte[] grayArr,
        int w,
        int h,
        int ty,
        int by,
        int spanL,
        int spanR)
    {
        int spanW = spanR - spanL + 1;
        if (spanW < 22 || spanW > 320)
            return;

        var wallCols = new List<(int X, int Count)>();
        for (int x = spanL; x <= spanR; x++)
        {
            int vCnt = 0;
            for (int y = ty + 1; y < by; y++)
                if (topSideBorder[y * w + x]) vCnt++;

            if (vCnt >= 5)
            {
                if (wallCols.Count > 0 && x - wallCols[^1].X < 14)
                {
                    if (vCnt > wallCols[^1].Count)
                        wallCols[^1] = (x, vCnt);
                }
                else
                {
                    wallCols.Add((x, vCnt));
                    if (wallCols.Count >= 8) break;
                }
            }
        }

        if (wallCols.Count == 0)
            return;

        if (spanW <= 175)
        {
            TryValidateNativeBox(raw, topSideBorder, botBorder, fgFont, grayArr, w, h, ty, by, spanL, spanR);
            TryValidateNativeBox(raw, topSideBorder, botBorder, fgFont, grayArr, w, h, ty, by, wallCols[0].X, spanR);
            TryValidateNativeBox(raw, topSideBorder, botBorder, fgFont, grayArr, w, h, ty, by, spanL, wallCols[^1].X);
        }

        if (wallCols.Count >= 2 && spanW >= 22)
        {
            for (int i = 0; i < wallCols.Count; i++)
            {
                for (int j = i + 1; j < wallCols.Count; j++)
                {
                    int lx = wallCols[i].X;
                    int rx = wallCols[j].X;
                    if (rx - lx + 1 >= 26 && rx - lx + 1 <= 165 && !(lx == spanL && rx == spanR))
                        TryValidateNativeBox(raw, topSideBorder, botBorder, fgFont, grayArr, w, h, ty, by, lx, rx);
                }
            }
        }
    }

    private static void TryValidateNativeBox(
        List<DetectedNameplateBox> raw,
        bool[] topSideBorder,
        bool[] botBorder,
        bool[] fgFont,
        byte[] grayArr,
        int w,
        int h,
        int ty,
        int by,
        int lx,
        int rx)
    {
        int bw = rx - lx + 1;
        if (bw < 22 || bw > 195)
            return;

        int lw = 0, rw = 0;
        for (int y = ty + 1; y < by; y++)
        {
            if (topSideBorder[y * w + lx]) lw++;
            if (topSideBorder[y * w + rx]) rw++;
        }
        if (lw < 5 && rw < 5)
            return;

        int th = 0, bh = 0;
        for (int x = lx; x <= rx; x++)
        {
            if (topSideBorder[ty * w + x]) th++;
            if (botBorder[by * w + x]) bh++;
        }
        if (th < 14 && bh < 14 && (th + bh) < 20)
            return;

        int fontInside = 0, darkInside = 0, totalInside = 0;
        int fx0 = Math.Max(0, lx + 3), fx1 = Math.Min(w - 1, rx - 3);
        int fy0 = Math.Max(0, ty + 2), fy1 = Math.Min(h - 1, by - 2);
        for (int y = fy0; y <= fy1; y++)
        {
            int row = y * w;
            for (int x = fx0; x <= fx1; x++)
            {
                totalInside++;
                if (grayArr[row + x] <= 80) darkInside++;
                if (fgFont[row + x]) fontInside++;
            }
        }
        if (fontInside < 8 || darkInside < (int)(totalInside * 0.40))
            return;

        raw.Add(new DetectedNameplateBox
        {
            Left = lx,
            Top = ty,
            Right = rx,
            Bottom = by,
            HasLeftWall = lw >= 5,
            HasRightWall = rw >= 5
        });
    }

    private static int CountIntactBorderInside(
        DetectedNameplateBox front,
        DetectedNameplateBox back,
        bool[] topSideBorder,
        bool[] botBorder,
        int w)
    {
        int cnt = 0;
        if (front.Top > back.Top && front.Top < back.Bottom)
        {
            int x0 = Math.Max(back.Left + 1, front.Left);
            int x1 = Math.Min(back.Right - 1, front.Right);
            int row = front.Top * w;
            for (int x = x0; x <= x1; x++)
                if (topSideBorder[row + x]) cnt++;
        }
        if (front.Bottom > back.Top && front.Bottom < back.Bottom)
        {
            int x0 = Math.Max(back.Left + 1, front.Left);
            int x1 = Math.Min(back.Right - 1, front.Right);
            int row = front.Bottom * w;
            for (int x = x0; x <= x1; x++)
                if (botBorder[row + x]) cnt++;
        }
        if (front.Left > back.Left && front.Left < back.Right)
        {
            int y0 = Math.Max(back.Top + 1, front.Top);
            int y1 = Math.Min(back.Bottom - 1, front.Bottom);
            for (int y = y0; y <= y1; y++)
                if (topSideBorder[y * w + front.Left]) cnt++;
        }
        if (front.Right > back.Left && front.Right < back.Right)
        {
            int y0 = Math.Max(back.Top + 1, front.Top);
            int y1 = Math.Min(back.Bottom - 1, front.Bottom);
            for (int y = y0; y <= y1; y++)
                if (topSideBorder[y * w + front.Right]) cnt++;
        }
        return cnt;
    }

    private static bool TryMatchTemplateInBox(
        DetectedNameplateBox box,
        List<DetectedNameplateBox> allBoxes,
        CompiledTemplate tmpl,
        double userMinScore,
        bool[] fgFont,
        bool[] xrayFont,
        bool[] anyBorderOrBevel,
        int w,
        int h,
        out double bestScore,
        out bool wasOccluded)
    {
        bestScore = 0;
        wasOccluded = box.FrontOccluders.Count > 0;

        if (!tmpl.Entry.IsGoldCurrency &&
            tmpl.ExpectedBoxWidth > 0 &&
            box.HasLeftWall &&
            box.HasRightWall &&
            Math.Abs(box.Width - tmpl.ExpectedBoxWidth) > 7)
        {
            return false;
        }

        double effectiveThreshold = wasOccluded
            ? Math.Max(0.84, userMinScore - 0.05)
            : userMinScore;

        int wyMin = Math.Max(0, box.Top + 2);
        int wyMax = Math.Min(h - tmpl.Height, box.Top + 5);

        var candidateXs = new List<int>();
        if (tmpl.Entry.IsGoldCurrency)
        {
            if (box.HasRightWall)
            {
                for (int wx = box.Right - 19; wx <= box.Right - 12; wx++)
                    candidateXs.Add(wx);
            }
            else
            {
                for (int wx = box.Left + 9; wx <= box.Right - tmpl.Width + 2; wx++)
                    candidateXs.Add(wx);
            }
        }
        else
        {
            if (box.HasLeftWall)
            {
                for (int wx = box.Left + 4; wx <= box.Left + 9; wx++)
                    candidateXs.Add(wx);
            }
            if (box.HasRightWall)
            {
                int expectedFromRight = box.Right - 4 - tmpl.Width;
                for (int wx = expectedFromRight - 3; wx <= expectedFromRight + 3; wx++)
                    if (!candidateXs.Contains(wx)) candidateXs.Add(wx);
            }
        }

        foreach (int wx in candidateXs)
        {
            if (wx < 0 || wx + tmpl.Width >= w)
                continue;

            for (int wy = wyMin; wy <= wyMax; wy++)
            {
                if (tmpl.Entry.IsGoldCurrency &&
                    !VerifyPrecedingDigitsXRay(wx, wy, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w, h))
                {
                    continue;
                }

                // Anti-Substring Guard in native box (blocks '스틱코어' inside '미스틱코어'/'유니온스틱코어', '기력약(특)' inside '기력약(특)x2'):
                if (!tmpl.Entry.IsGoldCurrency)
                {
                    int extraLeftInk = 0, extraRightInk = 0;
                    int iy0 = Math.Max(0, box.Top + 3);
                    int iy1 = Math.Min(h - 1, box.Bottom - 2);
                    for (int py = iy0; py <= iy1; py++)
                    {
                        for (int px = box.Left + 2; px <= wx - 3; px++)
                        {
                            if (GetXRayPixelInkState(px, py, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w) == 1)
                                extraLeftInk++;
                        }
                        for (int px = wx + tmpl.Width + 2; px <= box.Right - 2; px++)
                        {
                            if (GetXRayPixelInkState(px, py, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w) == 1)
                                extraRightInk++;
                        }
                    }
                    if (extraLeftInk >= 5 || extraRightInk >= 5)
                        continue;
                }

                double sc = EvaluateGlyphAtXRay(wx, wy, tmpl, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w);
                if (sc >= effectiveThreshold && sc > bestScore)
                    bestScore = sc;
            }
        }

        return bestScore >= effectiveThreshold;
    }

    private static bool VerifyPrecedingDigitsXRay(
        int wonX,
        int wonY,
        DetectedNameplateBox box,
        List<DetectedNameplateBox> allBoxes,
        bool[] fgFont,
        bool[] xrayFont,
        bool[] anyBorderOrBevel,
        int w,
        int h)
    {
        if (wonX < 7)
            return false;

        int digitInk = 0, visibleCheckCells = 0, bottomHangulRowInk = 0;

        for (int dy = 1; dy <= 11 && (wonY + dy) < h; dy++)
        {
            int py = wonY + dy;
            for (int dx = -7; dx <= -2; dx++)
            {
                int state = GetXRayPixelInkState(wonX + dx, py, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w);
                if (state < 0) continue;

                if (dy <= 10)
                {
                    visibleCheckCells++;
                    if (state == 1) digitInk++;
                }
                else if (state == 1)
                {
                    bottomHangulRowInk++;
                }
            }
        }

        if (visibleCheckCells >= 12 && digitInk < 4)
            return false;
        if (bottomHangulRowInk > 1)
            return false;

        return true;
    }

    private static int GetXRayPixelInkState(
        int px,
        int py,
        DetectedNameplateBox box,
        List<DetectedNameplateBox> allBoxes,
        bool[] fgFont,
        bool[] xrayFont,
        bool[] anyBorderOrBevel,
        int w)
    {
        int p = py * w + px;
        if (box.FrontOccluders.Count == 0)
            return fgFont[p] ? 1 : 0;

        int coverCount = 0;
        for (int k = 0; k < box.FrontOccluders.Count; k++)
        {
            var fb = allBoxes[box.FrontOccluders[k]];
            if (px >= fb.Left - 1 && px <= fb.Right + 1 && py >= fb.Top - 1 && py <= fb.Bottom + 1)
                coverCount++;
        }

        if (coverCount == 0) return fgFont[p] ? 1 : 0;
        if (coverCount >= 2) return -1;
        if (anyBorderOrBevel[p] || fgFont[p]) return -1;

        return xrayFont[p] ? 1 : 0;
    }

    private static double EvaluateGlyphAtXRay(
        int wx,
        int wy,
        CompiledTemplate tmpl,
        DetectedNameplateBox box,
        List<DetectedNameplateBox> allBoxes,
        bool[] fgFont,
        bool[] xrayFont,
        bool[] anyBorderOrBevel,
        int w)
    {
        int matchedOn = 0, visibleOn = 0;
        int extraOn = 0, visibleOff = 0;

        for (int i = 0; i < tmpl.OnPoints.Length; i++)
        {
            Point pt = tmpl.OnPoints[i];
            int st = GetXRayPixelInkState(wx + pt.X, wy + pt.Y, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w);
            if (st < 0) continue;
            visibleOn++;
            if (st == 1) matchedOn++;
        }

        if (visibleOn < Math.Max(12, (int)(tmpl.OnPoints.Length * 0.35)))
            return 0;

        for (int i = 0; i < tmpl.OffPoints.Length; i++)
        {
            Point pt = tmpl.OffPoints[i];
            int st = GetXRayPixelInkState(wx + pt.X, wy + pt.Y, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w);
            if (st < 0) continue;
            visibleOff++;
            if (st == 1) extraOn++;
        }

        double globalScore = ((double)matchedOn / visibleOn) - 0.55 * ((double)extraOn / Math.Max(1, visibleOff));
        if (globalScore < 0.78)
            return globalScore;

        if (!tmpl.Entry.IsGoldCurrency && tmpl.Width >= 22)
        {
            for (int x0 = 0; x0 <= tmpl.Width - 11; x0 += 5)
            {
                int winVisOn = 0, winMatchOn = 0;
                for (int dx = x0; dx < x0 + 11; dx++)
                {
                    for (int dy = 0; dy < tmpl.Height; dy++)
                    {
                        if (!tmpl.MaskGrid[dx, dy]) continue;
                        int st = GetXRayPixelInkState(wx + dx, wy + dy, box, allBoxes, fgFont, xrayFont, anyBorderOrBevel, w);
                        if (st < 0) continue;
                        winVisOn++;
                        if (st == 1) winMatchOn++;
                    }
                }
                if (winVisOn >= 9 && ((double)winMatchOn / winVisOn) < 0.66)
                    return 0.0;
            }
        }

        return globalScore;
    }

    private static Point ComputeSafeUnoccludedClickPoint(
        DetectedNameplateBox box,
        List<DetectedNameplateBox> allBoxes,
        bool isGold,
        byte[] rArr,
        byte[] gArr,
        byte[] bArr,
        int w,
        int h)
    {
        Point boxCenter = new((box.Left + box.Right) / 2, box.Top + 9);
        if (box.FrontOccluders.Count == 0)
            return boxCenter;

        if (GetClearanceFromFrontBoxes(boxCenter.X, boxCenter.Y, box, allBoxes) >= 3)
            return boxCenter;

        int bestClearance = -1;
        Point bestPt = boxCenter;

        for (int py = box.Top + 2; py <= box.Bottom - 2; py++)
        {
            int distBoxY = Math.Min(py - box.Top, box.Bottom - py);
            for (int px = box.Left + 2; px <= box.Right - 2; px++)
            {
                int distBoxX = Math.Min(px - box.Left, box.Right - px);
                int ownEdgeDist = Math.Min(distBoxX, distBoxY);

                int frontDist = GetClearanceFromFrontBoxes(px, py, box, allBoxes);
                if (frontDist <= 0) continue;

                int clearance = Math.Min(ownEdgeDist, frontDist);
                if (clearance > bestClearance)
                {
                    bestClearance = clearance;
                    bestPt = new Point(px, py);
                }
            }
        }

        if (bestClearance >= 2)
            return bestPt;

        if (isGold)
        {
            int cy0 = Math.Max(0, box.Bottom + 4);
            int cy1 = Math.Min(h - 1, box.Bottom + 38);
            int cx0 = Math.Max(0, box.Left - 8);
            int cx1 = Math.Min(w - 1, box.Right + 8);

            long sumX = 0, sumY = 0;
            int coinPx = 0;
            for (int py = cy0; py <= cy1; py++)
            {
                for (int px = cx0; px <= cx1; px++)
                {
                    int p = py * w + px;
                    if (rArr[p] >= 230 && gArr[p] >= 215 && bArr[p] >= 50 && bArr[p] <= 190 &&
                        (rArr[p] - bArr[p]) >= 62 &&
                        !IsCoveredByAnyBox(px, py, allBoxes))
                    {
                        coinPx++;
                        sumX += px;
                        sumY += py;
                    }
                }
            }
            if (coinPx >= 8)
                return new Point((int)(sumX / coinPx), (int)(sumY / coinPx));
        }

        return bestPt;
    }

    private static int GetClearanceFromFrontBoxes(int px, int py, DetectedNameplateBox box, List<DetectedNameplateBox> allBoxes)
    {
        int minClearance = 999;
        for (int k = 0; k < box.FrontOccluders.Count; k++)
        {
            var fb = allBoxes[box.FrontOccluders[k]];
            int dxOut = Math.Max(fb.Left - 1 - px, px - (fb.Right + 1));
            int dyOut = Math.Max(fb.Top - 1 - py, py - (fb.Bottom + 1));
            int distOutside = Math.Max(dxOut, dyOut);
            if (distOutside <= 0) return 0;
            if (distOutside < minClearance) minClearance = distOutside;
        }
        return minClearance;
    }

    private static bool IsCoveredByAnyBox(int px, int py, List<DetectedNameplateBox> allBoxes)
    {
        for (int i = 0; i < allBoxes.Count; i++)
        {
            var b = allBoxes[i];
            if (px >= b.Left - 1 && px <= b.Right + 1 && py >= b.Top - 1 && py <= b.Bottom + 1)
                return true;
        }
        return false;
    }

    private static void AddWithNms(List<TemplateMatchHit> hits, TemplateMatchHit candidate)
    {
        for (int i = 0; i < hits.Count; i++)
        {
            var existing = hits[i];
            if (existing.Name == candidate.Name &&
                Math.Abs(existing.ScreenCenter.X - candidate.ScreenCenter.X) <= 22 &&
                Math.Abs(existing.ScreenCenter.Y - candidate.ScreenCenter.Y) <= 16)
            {
                if (candidate.ScorePercent > existing.ScorePercent)
                    hits[i] = candidate;
                return;
            }
        }
        hits.Add(candidate);
    }
}
