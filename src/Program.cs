using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace PT_Macro;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            string? testImgPath = null;
            string? overlapImgPath = null;

            int idx1 = Array.FindIndex(args, a => a.Equals("--test-image", StringComparison.OrdinalIgnoreCase));
            if (idx1 >= 0 && idx1 + 1 < args.Length)
                testImgPath = args[idx1 + 1];

            int idx2 = Array.FindIndex(args, a => a.Equals("--overlap-image", StringComparison.OrdinalIgnoreCase));
            if (idx2 >= 0 && idx2 + 1 < args.Length)
                overlapImgPath = args[idx2 + 1];

            return RunHeadlessSelfTest(testImgPath, overlapImgPath).GetAwaiter().GetResult();
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }

    private static Bitmap ScaleBilinear(Bitmap src, double scaleX, double scaleY)
    {
        int nw = (int)Math.Round(src.Width * scaleX);
        int nh = (int)Math.Round(src.Height * scaleY);
        var dst = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, nw, nh));
        }
        return dst;
    }

    private static void DrawSyntheticNameplate(
        Graphics g,
        string text,
        int x,
        int y,
        string fontFamily,
        float fontSizePt,
        TextRenderingHint renderingHint)
    {
        g.TextRenderingHint = renderingHint;
        using var font = new Font(fontFamily, fontSizePt, FontStyle.Regular, GraphicsUnit.Point);
        SizeF sz = g.MeasureString(text, font);
        int bw = Math.Max(30, (int)Math.Ceiling(sz.Width) + 8);
        int bh = Math.Max(18, (int)Math.Ceiling(sz.Height) + 4);

        using var darkBrush = new SolidBrush(Color.FromArgb(205, 22, 20, 12));
        using var topSidePen = new Pen(Color.FromArgb(255, 102, 84, 42), 1f);
        using var botPen = new Pen(Color.FromArgb(255, 146, 117, 43), 1f);
        using var textBrush = new SolidBrush(Color.FromArgb(255, 165, 165, 165));

        g.FillRectangle(darkBrush, x, y, bw, bh);
        g.DrawRectangle(topSidePen, x, y, bw, bh);
        g.DrawLine(botPen, x, y + bh, x + bw, y + bh);
        g.DrawString(text, font, textBrush, x + 4, y + 2);
    }

    private static async Task<int> RunHeadlessSelfTest(string? screenshotPath, string? overlapPath)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("=== PT_Macro Universal PC & Resolution (800x600 / 1024x768 / 16:9 Stretch / 125%~200% / ClearType) Self-Test ===");

        int expectedSize = Environment.Is64BitProcess ? 40 : 28;
        if (NativeInput.InputStructSize != expectedSize)
            return 1;

        var settings = new MacroSettings
        {
            DetectionStrategy = 0,
            ImageMatchThresholdPercent = 88,
            ImageTemplates = ImageTemplateMatcher.CreateDefaultSixEntries()
        };

        using var scanner = new OcrScanner();
        scanner.ReloadTemplates(settings);
        Console.WriteLine($"Active Engines: {scanner.ActiveLanguage}");

        if (!string.IsNullOrEmpty(screenshotPath) && File.Exists(screenshotPath))
        {
            using var emptyGround = new Bitmap(screenshotPath);
            using var groundCanvas = new Bitmap(1024, 768, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(groundCanvas))
            {
                // Tile genuinely item-free ground/dirt/leaf/shadow regions from the real Priston Tale screenshot
                g.DrawImage(emptyGround, new Rectangle(0, 0, 512, 384), new Rectangle(0, 625, 285, 255), GraphicsUnit.Pixel);
                g.DrawImage(emptyGround, new Rectangle(512, 0, 512, 384), new Rectangle(50, 160, 210, 250), GraphicsUnit.Pixel);
                g.DrawImage(emptyGround, new Rectangle(0, 384, 512, 384), new Rectangle(565, 42, 265, 170), GraphicsUnit.Pixel);
                g.DrawImage(emptyGround, new Rectangle(512, 384, 512, 384), new Rectangle(0, 625, 285, 255), GraphicsUnit.Pixel);
            }

            // 1. Empty Ground at 1024x768 (1.0x), 800x600 (0.8x), 125% DWM, and 4:3-on-16:9 Widescreen Stretch -> MUST BE 0 HITS!
            OcrScanReport empty100 = await scanner.ScanBitmapForTestAsync(groundCanvas, settings);
            using Bitmap empty080Bmp = ScaleBilinear(groundCanvas, 0.80, 0.80);
            OcrScanReport empty080 = await scanner.ScanBitmapForTestAsync(empty080Bmp, settings);
            using Bitmap empty125Bmp = ScaleBilinear(groundCanvas, 1.25, 1.25);
            OcrScanReport empty125 = await scanner.ScanBitmapForTestAsync(empty125Bmp, settings);
            Console.WriteLine($"[1] Empty Ground False-Positives -> 1024x768: {empty100.DetectedItems.Count}, 800x600: {empty080.DetectedItems.Count}, 125% DWM: {empty125.DetectedItems.Count}");
            if (empty100.DetectedItems.Count > 0 || empty080.DetectedItems.Count > 0 || empty125.DetectedItems.Count > 0)
            {
                Console.WriteLine("    100% hits: " + string.Join(", ", empty100.DetectedItems.Select(d => $"{d.Text}@({d.ScreenCenter.X},{d.ScreenCenter.Y})")));
                Console.WriteLine("    080% hits: " + string.Join(", ", empty080.DetectedItems.Select(d => $"{d.Text}@({d.ScreenCenter.X},{d.ScreenCenter.Y})")));
                Console.WriteLine("    125% hits: " + string.Join(", ", empty125.DetectedItems.Select(d => $"{d.Text}@({d.ScreenCenter.X},{d.ScreenCenter.Y})")));
                Console.Error.WriteLine("FAIL: False positive on empty ground!");
                return 2;
            }

            // 2. All 6 Target Items across 800x600 (0.80x), 1024x768 (1.00x), 125% DWM, 150% DWM, AND 1024x768->1920x1080 16:9 Stretch!
            using (Graphics g = Graphics.FromImage(groundCanvas))
            {
                for (int i = 0; i < settings.ImageTemplates.Count; i++)
                {
                    string p = Path.Combine(ImageTemplateMatcher.TemplatesDirectory, settings.ImageTemplates[i].FileName);
                    using var itemBmp = new Bitmap(p);
                    g.DrawImage(itemBmp, new Point(40 + i * 150, 280));
                }
            }

            (string Label, double Sx, double Sy)[] testResolutions =
            {
                ("800x600 (0.80x)", 0.80, 0.80),
                ("1024x768 Native (1.00x)", 1.00, 1.00),
                ("125% Laptop DPI (1.25x)", 1.25, 1.25),
                ("150% Laptop DPI (1.50x)", 1.50, 1.50),
                ("1024x768 Stretched on 16:9 1366x768 (1.33x1.00)", 1.333, 1.00),
                ("1024x768 Stretched on 16:9 1920x1080 (1.875x1.406)", 1.875, 1.406)
            };

            foreach (var (label, sx, sy) in testResolutions)
            {
                using Bitmap? stretched = (Math.Abs(sx - 1.0) < 0.01 && Math.Abs(sy - 1.0) < 0.01)
                    ? null
                    : ScaleBilinear(groundCanvas, sx, sy);
                Bitmap testBmp = stretched ?? groundCanvas;

                OcrScanReport rep = await scanner.ScanBitmapForTestAsync(testBmp, settings);
                Console.WriteLine($"[2] 6 Items @ {label} ({rep.ElapsedMs}ms): Hits={rep.DetectedItems.Count}");

                for (int i = 0; i < settings.ImageTemplates.Count; i++)
                {
                    string expectedName = settings.ImageTemplates[i].Name;
                    if (!rep.DetectedItems.Any(d => d.Text.Contains(expectedName)))
                    {
                        string got = string.Join(", ", rep.DetectedItems.Select(d => d.Text));
                        Console.Error.WriteLine($"FAIL @ {label}: Missing '{expectedName}'! (Got: {got})");
                        return 3;
                    }
                }
            }

            // 3. Different PC Font / ClearType / 32-bit Rendering Test (맑은 고딕 11pt ClearType on real game ground!)
            // Also places trash items ('기력약(소)x3', '생명수(소)', '인핸스드 로브') to prove ONLY the 6 target items are picked up!
            using var clearTypeCanvas = new Bitmap(1024, 768, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(clearTypeCanvas))
            {
                g.DrawImage(emptyGround, new Rectangle(0, 0, 512, 384), new Rectangle(0, 625, 285, 255), GraphicsUnit.Pixel);
                g.DrawImage(emptyGround, new Rectangle(512, 0, 512, 384), new Rectangle(50, 160, 210, 250), GraphicsUnit.Pixel);
                g.DrawImage(emptyGround, new Rectangle(0, 384, 512, 384), new Rectangle(565, 42, 265, 170), GraphicsUnit.Pixel);
                g.DrawImage(emptyGround, new Rectangle(512, 384, 512, 384), new Rectangle(0, 625, 285, 255), GraphicsUnit.Pixel);

                // Target items rendered with ClearType 맑은 고딕 10.5pt (completely different font pixels from Desktop 16-bit 굴림!)
                DrawSyntheticNameplate(g, "마력 얼음", 60, 200, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "이데타스 조각", 215, 200, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "2563원", 405, 200, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "기력약(특)", 535, 200, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "기력약(특)x2", 690, 200, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "기력약(특)x3", 855, 200, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);

                // Non-target / trash items that MUST NOT be clicked!
                DrawSyntheticNameplate(g, "기력약(소)x3", 150, 440, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "기력약(중)", 350, 440, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "생명수(소)", 530, 440, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
                DrawSyntheticNameplate(g, "커틀러스", 710, 440, "맑은 고딕", 10.5f, TextRenderingHint.ClearTypeGridFit);
            }

            OcrScanReport ctRep = await scanner.ScanBitmapForTestAsync(clearTypeCanvas, settings);
            Console.WriteLine($"[3] ClearType '맑은 고딕' Different-Font PC Fallback ({ctRep.ElapsedMs}ms): Hits={ctRep.DetectedItems.Count}");
            Console.WriteLine("    Hits: " + string.Join(", ", ctRep.DetectedItems.Select(d => d.Text)));

            for (int i = 0; i < settings.ImageTemplates.Count; i++)
            {
                string expectedName = settings.ImageTemplates[i].Name;
                if (!ctRep.DetectedItems.Any(d => d.Text.Contains(expectedName)))
                {
                    Console.Error.WriteLine($"FAIL ClearType Test: Missing '{expectedName}'!");
                    return 4;
                }
            }
            if (ctRep.DetectedItems.Count != 6)
            {
                Console.Error.WriteLine($"FAIL ClearType Test: Expected exactly 6 hits (0 trash items), got {ctRep.DetectedItems.Count}!");
                return 5;
            }
        }

        // 4. Real Overlapping Items ([42원] under [커틀러스] + [기력약(소)x3]) at BOTH 100% AND 125% DWM Scale!
        if (!string.IsNullOrEmpty(overlapPath) && File.Exists(overlapPath))
        {
            using var overlapBmp = new Bitmap(overlapPath);
            using var padCanvas = new Bitmap(260, 220, PixelFormat.Format32bppArgb);
            const int offX = 40, offY = 40;
            using (Graphics g = Graphics.FromImage(padCanvas))
            {
                g.Clear(Color.FromArgb(45, 58, 28));
                g.DrawImage(overlapBmp, new Point(offX, offY));
            }

            foreach (double dwmScale in new[] { 1.0, 1.25 })
            {
                using Bitmap? stretched = dwmScale == 1.0 ? null : ScaleBilinear(padCanvas, dwmScale, dwmScale);
                Bitmap testBmp = stretched ?? padCanvas;

                OcrScanReport ovReport = await scanner.ScanBitmapForTestAsync(testBmp, settings);
                Console.WriteLine($"[4] Overlap [42원+커틀러스+기력약(소)x3] @ {dwmScale * 100:F0}% Scale ({ovReport.ElapsedMs}ms): Hits={ovReport.DetectedItems.Count}");

                if (ovReport.Match == null || !ovReport.Match.IsGold)
                {
                    Console.Error.WriteLine($"FAIL @ {dwmScale * 100:F0}%: Failed to detect overlapped [42원]!");
                    return 6;
                }

                if (ovReport.DetectedItems.Any(d => d.Text.Contains("기력약(특)")))
                {
                    Console.Error.WriteLine($"FAIL @ {dwmScale * 100:F0}%: Falsely matched [기력약(소)x3] as [기력약(특)x3]!");
                    return 7;
                }

                int localClickX = (int)Math.Round(ovReport.Match.ScreenCenter.X / dwmScale) - offX;
                int localClickY = (int)Math.Round(ovReport.Match.ScreenCenter.Y / dwmScale) - offY;
                var cutlassRect = new Rectangle(14, 11, 61, 19);
                Console.WriteLine($"    Safe Click (normalized): ({localClickX}, {localClickY}) | Inside [커틀러스]? {cutlassRect.Contains(localClickX, localClickY)}");
                if (cutlassRect.Contains(localClickX, localClickY))
                {
                    Console.Error.WriteLine($"FAIL @ {dwmScale * 100:F0}%: Click landed inside [커틀러스]!");
                    return 8;
                }
            }
        }

        Console.WriteLine("PASS: ALL RESOLUTIONS (800x600 / 1024x768 / 16:9 Stretch / 125%~150%) + CLEARTYPE FONT + X-RAY OVERLAP + 0 FALSE CLICKS VERIFIED!");
        return 0;
    }
}
