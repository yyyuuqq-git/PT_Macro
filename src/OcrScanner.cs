using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PT_Macro;

public sealed record OcrDetectedItem(string Text, Rectangle ScreenBounds, Point ScreenCenter);

public sealed record OcrMatchResult(
    string Keyword,
    string MatchedRawText,
    Point ScreenCenter,
    string PassName,
    bool IsGold = false,
    Rectangle ScreenBox = default);

public sealed record PreClickVerifyReport(
    bool IsVerified,
    OcrMatchResult? VerifiedMatch,
    string Reason,
    long ElapsedMs);

public sealed record OcrScanReport(
    OcrMatchResult? Match,
    IReadOnlyList<OcrDetectedItem> DetectedItems,
    int DetectedGoldCoinCount,
    string EngineLanguage,
    long ElapsedMs,
    string? ErrorMessage = null,
    Rectangle CaptureBounds = default,
    string CaptureSource = "",
    Bitmap? DiagnosticSnapshot = null,
    IReadOnlyList<OcrMatchResult>? AllMatches = null);

public sealed class OcrScanner : IDisposable
{
    private static readonly Regex GoldAmountRegex = new(@"\d+\s*원", RegexOptions.Compiled);
    private static readonly Regex StrictGoldLineRegex = new(@"^[0-9]{1,7}\s*원$", RegexOptions.Compiled);
    private static readonly Regex StripPunctRegex = new(@"[\s\[\]\(\)\{\}<>'"".,!?|_~\-:]", RegexOptions.Compiled);

    private readonly OcrEngine? _winOcrEngine;
    private readonly TesseractOCR.Engine? _tessEngine;
    private readonly ImageTemplateMatcher _templateMatcher = new();
    private readonly object _tessLock = new();

    public ImageTemplateMatcher TemplateMatcher => _templateMatcher;
    public string ActiveLanguage { get; }
    public bool IsAvailable => _winOcrEngine != null || _tessEngine != null;

    public OcrScanner()
    {
        var engines = new List<string> { "다중해상도이미지매칭" };

        try
        {
            var koLang = new Language("ko");
            if (OcrEngine.IsLanguageSupported(koLang))
            {
                _winOcrEngine = OcrEngine.TryCreateFromLanguage(koLang);
            }
            if (_winOcrEngine == null)
            {
                var profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (profileEngine != null &&
                    profileEngine.RecognizerLanguage.LanguageTag.StartsWith("ko", StringComparison.OrdinalIgnoreCase))
                {
                    _winOcrEngine = profileEngine;
                }
            }
            if (_winOcrEngine != null)
            {
                engines.Add($"WinOCR({_winOcrEngine.RecognizerLanguage.LanguageTag})");
            }
        }
        catch
        {
            _winOcrEngine = null;
        }

        try
        {
            string tessDir = EnsureTessdataExtracted();
            _tessEngine = new TesseractOCR.Engine(
                tessDir,
                TesseractOCR.Enums.Language.Korean,
                TesseractOCR.Enums.EngineMode.LstmOnly);
            engines.Add("Tesseract5(내장한국어)");
        }
        catch
        {
            _tessEngine = null;
        }

        ActiveLanguage = string.Join(" + ", engines);
    }

    public void ReloadTemplates(MacroSettings settings)
    {
        settings.EnsureDefaultTemplatesPopulated();
        _templateMatcher.ReloadTemplates(settings.ImageTemplates);
    }

    private static string EnsureTessdataExtracted()
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PT_Macro",
            "tessdata");
        Directory.CreateDirectory(baseDir);

        string korPath = Path.Combine(baseDir, "kor.traineddata");
        if (!File.Exists(korPath) || new FileInfo(korPath).Length < 100_000)
        {
            using Stream? resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("kor.traineddata");
            if (resStream == null)
                throw new FileNotFoundException("내장된 kor.traineddata 리소스를 찾을 수 없습니다.");

            using FileStream fs = File.Create(korPath);
            resStream.CopyTo(fs);
        }

        return baseDir;
    }

    /// <summary>
    /// Resolves safe screen capture bounds across ANY PC and ANY screen resolution (800x600, 1024x768, 1920x1080, 4K).
    /// Automatically tracks the Priston Tale game client area when AutoTrackGameWindow is enabled,
    /// and strictly clamps/validates custom regions so stale coordinates from another PC never go out-of-bounds.
    /// </summary>
    public static Rectangle ResolveCaptureBounds(
        MacroSettings settings,
        IntPtr ownWindowHandle,
        out IntPtr gameHwnd,
        out string sourceDescription)
    {
        Rectangle vs = SystemInformation.VirtualScreen;
        gameHwnd = IntPtr.Zero;

        if (settings.AutoTrackGameWindow &&
            NativeInput.TryFindGameWindow(ownWindowHandle, out IntPtr foundHwnd, out Rectangle gameRect, out string title))
        {
            Rectangle clampedGame = Rectangle.Intersect(vs, gameRect);
            if (clampedGame.Width >= 200 && clampedGame.Height >= 150)
            {
                gameHwnd = foundHwnd;
                sourceDescription = $"게임 창 자동 추적 ['{title}' {clampedGame.Width}x{clampedGame.Height}]";
                return clampedGame;
            }
        }

        if (settings.UseCustomRegion && settings.RegionWidth >= 20 && settings.RegionHeight >= 20)
        {
            var saved = new Rectangle(
                settings.RegionX,
                settings.RegionY,
                settings.RegionWidth,
                settings.RegionHeight);

            Rectangle clamped = Rectangle.Intersect(vs, saved);

            // Ensure at least 85% of the saved custom region lies inside the current monitor resolution!
            // If settings came from a 1920x1080 PC (e.g. X=447, W=1027 -> Right=1474) onto a 1024x768 laptop,
            // fall back automatically to the game window or full screen instead of missing half the screen!
            if (clamped.Width >= (int)(saved.Width * 0.85) &&
                clamped.Height >= (int)(saved.Height * 0.85) &&
                clamped.Width >= 40 &&
                clamped.Height >= 40)
            {
                sourceDescription = $"지정 영역 [X:{clamped.X}, Y:{clamped.Y}, {clamped.Width}x{clamped.Height}]";
                return clamped;
            }

            if (NativeInput.TryFindGameWindow(ownWindowHandle, out IntPtr fbHwnd, out Rectangle fbRect, out string fbTitle))
            {
                Rectangle clampedFb = Rectangle.Intersect(vs, fbRect);
                if (clampedFb.Width >= 200 && clampedFb.Height >= 150)
                {
                    gameHwnd = fbHwnd;
                    sourceDescription = $"해상도 자동 보정 -> 게임 창 ['{fbTitle}' {clampedFb.Width}x{clampedFb.Height}]";
                    return clampedFb;
                }
            }
        }

        sourceDescription = $"전체 화면 [{vs.Width}x{vs.Height}]";
        return vs;
    }

    public async Task<OcrScanReport> ScanBitmapForTestAsync(Bitmap rawBitmap, MacroSettings settings)
    {
        return await ScanInternalAsync(
            (Bitmap)rawBitmap.Clone(),
            new Rectangle(0, 0, rawBitmap.Width, rawBitmap.Height),
            "테스트비트맵",
            settings,
            isPointExcluded: null,
            collectAllItems: true,
            buildDiagnosticSnapshot: false);
    }

    public async Task<OcrScanReport> ScanScreenAsync(
        MacroSettings settings,
        IntPtr ownWindowHandle,
        bool collectAllItems = false,
        bool buildDiagnosticSnapshot = false,
        IReadOnlyList<Point>? temporarilyExcludedSpots = null)
    {
        Rectangle captureRect = ResolveCaptureBounds(settings, ownWindowHandle, out IntPtr gameHwnd, out string captureSource);
        if (captureRect.Width <= 4 || captureRect.Height <= 4)
        {
            return new OcrScanReport(
                null,
                Array.Empty<OcrDetectedItem>(),
                0,
                ActiveLanguage,
                0,
                "캡처 영역이 너무 작습니다.",
                captureRect,
                captureSource);
        }

        Bitmap rawBitmap;
        try
        {
            rawBitmap = CaptureScreenRegion(captureRect, gameHwnd);
        }
        catch (Exception ex)
        {
            return new OcrScanReport(
                null,
                Array.Empty<OcrDetectedItem>(),
                0,
                ActiveLanguage,
                0,
                $"화면 캡처 실패: {ex.Message}",
                captureRect,
                captureSource);
        }

        Func<Point, bool>? isPointExcluded = BuildExclusionPredicate(ownWindowHandle, temporarilyExcludedSpots);

        return await ScanInternalAsync(
            rawBitmap,
            captureRect,
            captureSource,
            settings,
            isPointExcluded,
            collectAllItems,
            buildDiagnosticSnapshot);
    }

    private static Func<Point, bool>? BuildExclusionPredicate(
        IntPtr ownWindowHandle,
        IReadOnlyList<Point>? temporarilyExcludedSpots)
    {
        bool hasWindow = ownWindowHandle != IntPtr.Zero;
        bool hasSpots = temporarilyExcludedSpots != null && temporarilyExcludedSpots.Count > 0;
        if (!hasWindow && !hasSpots)
            return null;

        return pt =>
        {
            if (hasWindow && NativeInput.IsPointCoveredByOwnWindow(ownWindowHandle, pt))
                return true;

            if (hasSpots)
            {
                for (int i = 0; i < temporarilyExcludedSpots!.Count; i++)
                {
                    Point bad = temporarilyExcludedSpots[i];
                    if (Math.Abs(pt.X - bad.X) <= 20 && Math.Abs(pt.Y - bad.Y) <= 14)
                        return true;
                }
            }
            return false;
        };
    }

    /// <summary>
    /// Stage 2 Pre-Click Hover Re-Verification:
    /// Called AFTER moving the mouse cursor over the candidate item and waiting 80ms for hover highlight,
    /// RIGHT BEFORE pressing LeftDown. Captures a tight ROI around the cursor, re-checks the configured
    /// match rate (ImageMatchThresholdPercent), and verifies that the highlighted item box directly under
    /// the cursor is genuinely an enabled target item (never empty ground or an overlapping non-target item).
    /// </summary>
    public async Task<PreClickVerifyReport> VerifyHoveredTargetBeforeClickAsync(
        MacroSettings settings,
        Point hoverScreenPt,
        OcrMatchResult stage1Match,
        IntPtr ownWindowHandle)
    {
        Rectangle vs = SystemInformation.VirtualScreen;
        const int halfW = 170;
        const int halfH = 85;

        var desiredRoi = new Rectangle(
            hoverScreenPt.X - halfW,
            hoverScreenPt.Y - halfH,
            halfW * 2,
            halfH * 2);

        Rectangle roiRect = Rectangle.Intersect(vs, desiredRoi);
        if (roiRect.Width < 36 || roiRect.Height < 24)
        {
            return new PreClickVerifyReport(false, null, "검증 캡처 영역 부족", 0);
        }

        _ = ResolveCaptureBounds(settings, ownWindowHandle, out IntPtr gameHwnd, out _);
        Bitmap roiBitmap;
        try
        {
            roiBitmap = CaptureScreenRegion(roiRect, gameHwnd);
        }
        catch (Exception ex)
        {
            return new PreClickVerifyReport(false, null, $"2차 캡처 실패: {ex.Message}", 0);
        }

        Func<Point, bool>? isPointExcluded = ownWindowHandle != IntPtr.Zero
            ? pt => NativeInput.IsPointCoveredByOwnWindow(ownWindowHandle, pt)
            : null;

        return await VerifyHoveredInternalAsync(
            roiBitmap,
            roiRect,
            hoverScreenPt,
            stage1Match,
            settings,
            isPointExcluded);
    }

    public async Task<PreClickVerifyReport> VerifyHoveredBitmapForTestAsync(
        Bitmap fullTestBitmap,
        Point hoverScreenPt,
        OcrMatchResult stage1Match,
        MacroSettings settings)
    {
        var bounds = new Rectangle(0, 0, fullTestBitmap.Width, fullTestBitmap.Height);
        var desiredRoi = new Rectangle(hoverScreenPt.X - 170, hoverScreenPt.Y - 85, 340, 170);
        Rectangle roiRect = Rectangle.Intersect(bounds, desiredRoi);
        if (roiRect.Width < 36 || roiRect.Height < 24)
            return new PreClickVerifyReport(false, null, "테스트 ROI 부족", 0);

        var roiCrop = new Bitmap(roiRect.Width, roiRect.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(roiCrop))
        {
            g.DrawImage(fullTestBitmap, new Rectangle(0, 0, roiRect.Width, roiRect.Height), roiRect, GraphicsUnit.Pixel);
        }

        return await VerifyHoveredInternalAsync(
            roiCrop,
            roiRect,
            hoverScreenPt,
            stage1Match,
            settings,
            isPointExcluded: null);
    }

    private async Task<PreClickVerifyReport> VerifyHoveredInternalAsync(
        Bitmap roiBitmap,
        Rectangle roiRect,
        Point hoverScreenPt,
        OcrMatchResult stage1Match,
        MacroSettings settings,
        Func<Point, bool>? isPointExcluded)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Point expectedBoxPt = (stage1Match.IsGold && settings.GoldClickTargetMode == 1 && !stage1Match.PassName.Contains("겹침"))
            ? new Point(hoverScreenPt.X, hoverScreenPt.Y - 24)
            : hoverScreenPt;

        // 1. Detect bright-white hovered nameplate boxes (RGB >= 148) inside roiBitmap BEFORE ScanInternalAsync disposes it
        List<Rectangle> localHoveredWhite = ExtractDarkNameplateRegions(roiBitmap, minStrokeGray: 148);
        var hoveredWhiteBoxes = localHoveredWhite
            .Select(r => new Rectangle(roiRect.Left + r.X, roiRect.Top + r.Y, r.Width, r.Height))
            .ToList();

        Rectangle? activeHoveredBox = null;
        long bestHoverDist = long.MaxValue;
        foreach (Rectangle hb in hoveredWhiteBoxes)
        {
            Rectangle checkZone = Rectangle.Inflate(hb, 12, 10);
            if (checkZone.Contains(expectedBoxPt))
            {
                Point hCenter = new(hb.Left + hb.Width / 2, hb.Top + hb.Height / 2);
                long d = DistanceSq(hCenter, expectedBoxPt);
                if (d < bestHoverDist)
                {
                    bestHoverDist = d;
                    activeHoveredBox = hb;
                }
            }
        }

        // Also check if another nearby item box within 30px stole the hover highlight!
        if (!activeHoveredBox.HasValue)
        {
            foreach (Rectangle hb in hoveredWhiteBoxes)
            {
                Point hCenter = new(hb.Left + hb.Width / 2, hb.Top + hb.Height / 2);
                if (Math.Abs(hCenter.X - expectedBoxPt.X) <= 42 && Math.Abs(hCenter.Y - expectedBoxPt.Y) <= 24)
                {
                    activeHoveredBox = hb;
                    break;
                }
            }
        }

        // 2. Re-run full match-rate & whitelist verification on the hovered ROI
        OcrScanReport roiReport = await ScanInternalAsync(
            roiBitmap,
            roiRect,
            "호버2차검증",
            settings,
            isPointExcluded,
            collectAllItems: false,
            buildDiagnosticSnapshot: false);

        IReadOnlyList<OcrMatchResult> candidates = roiReport.AllMatches
            ?? (roiReport.Match != null ? new[] { roiReport.Match } : Array.Empty<OcrMatchResult>());

        OcrMatchResult? bestVerified = null;
        long bestCandDist = long.MaxValue;

        foreach (OcrMatchResult cand in candidates)
        {
            bool coversCursor;
            if (cand.ScreenBox.Width > 0 && cand.ScreenBox.Height > 0)
            {
                Rectangle hitZone = Rectangle.Inflate(cand.ScreenBox, 10, 9);
                coversCursor = hitZone.Contains(expectedBoxPt);
                if (!coversCursor && cand.IsGold && settings.GoldClickTargetMode == 1)
                {
                    coversCursor = Math.Abs(cand.ScreenCenter.X - hoverScreenPt.X) <= 28 &&
                                   Math.Abs(cand.ScreenCenter.Y - hoverScreenPt.Y) <= 22;
                }
            }
            else
            {
                coversCursor = Math.Abs(cand.ScreenCenter.X - hoverScreenPt.X) <= 36 &&
                               Math.Abs(cand.ScreenCenter.Y - hoverScreenPt.Y) <= 18;
            }

            if (!coversCursor)
                continue;

            // If Priston Tale highlighted a nameplate box in bright white (RGB ~181),
            // verify that THIS matched target box IS that highlighted front box (not an occluded dim box behind a trash item!)
            if (activeHoveredBox.HasValue && cand.ScreenBox.Width > 0 && cand.ScreenBox.Height > 0)
            {
                Rectangle hBox = activeHoveredBox.Value;
                int candCy = cand.ScreenBox.Top + cand.ScreenBox.Height / 2;
                int hCy = hBox.Top + hBox.Height / 2;

                if (Math.Abs(candCy - hCy) > 8)
                    continue;

                int ovL = Math.Max(cand.ScreenBox.Left, hBox.Left);
                int ovR = Math.Min(cand.ScreenBox.Right, hBox.Right);
                if (ovR <= ovL)
                    continue;

                // The bright-white hovered nameplate must not protrude outside the matched target box
                // (blocks wider/shifted overlapping front items like [커틀러스] over [42원] or [미스틱코어] over [스틱코어]!)
                if (hBox.Left < cand.ScreenBox.Left - 10 || hBox.Right > cand.ScreenBox.Right + 10)
                    continue;
            }

            long dist = DistanceSq(cand.ScreenCenter, hoverScreenPt);
            if (dist < bestCandDist)
            {
                bestCandDist = dist;
                bestVerified = cand;
            }
        }

        sw.Stop();
        if (bestVerified != null)
        {
            return new PreClickVerifyReport(
                true,
                bestVerified,
                $"2차재검증통과({bestVerified.MatchedRawText})",
                sw.ElapsedMilliseconds);
        }

        string failReason = activeHoveredBox.HasValue
            ? "호버된 앞쪽 아이템이 습득 대상과 불일치(다른 아이템 겹침 차단)"
            : "마우스 위치 재스캔 일치율 미달 또는 아이템 이동/빈 바닥(오클릭 차단)";

        return new PreClickVerifyReport(false, null, failReason, sw.ElapsedMilliseconds);
    }

    private async Task<OcrScanReport> ScanInternalAsync(
        Bitmap rawBitmap,
        Rectangle captureRect,
        string captureSource,
        MacroSettings settings,
        Func<Point, bool>? isPointExcluded,
        bool collectAllItems,
        bool buildDiagnosticSnapshot)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using (rawBitmap)
        {
            Point characterCenter = new(
                captureRect.Left + captureRect.Width / 2,
                captureRect.Top + captureRect.Height / 2);

            try
            {
                var allDetected = new List<OcrDetectedItem>();
                var namedMatches = new List<OcrMatchResult>();
                var goldMatches = new List<OcrMatchResult>();
                int goldCoinPileCount = 0;

                bool useImages = settings.DetectionStrategy is 0 or 1;
                bool useOcr = settings.DetectionStrategy is 1 or 2;

                bool goldActive = useImages
                    ? (settings.ImageTemplates.Any(t => t.Enabled && t.IsGoldCurrency) ||
                       (useOcr && settings.EnableGoldCoinPickup))
                    : settings.EnableGoldCoinPickup;

                // Layer 1 & 2: Exact X-Ray Nameplate Matcher + Multi-Scale / Wide-Aspect Continuous ZNCC Matcher
                if (useImages)
                {
                    List<TemplateMatchHit> imgHits = _templateMatcher.MatchScreenBitmap(
                        rawBitmap,
                        captureRect,
                        settings.ImageMatchThresholdPercent,
                        isPointExcluded);

                    foreach (TemplateMatchHit hit in imgHits)
                    {
                        Point clickPt = (hit.IsGold && settings.GoldClickTargetMode == 1 && !hit.Detail.Contains("겹침"))
                            ? new Point(hit.ScreenCenter.X, hit.ScreenCenter.Y + 24)
                            : hit.ScreenCenter;

                        var m = new OcrMatchResult(
                            hit.Name,
                            $"{hit.ScorePercent:F0}% 일치",
                            clickPt,
                            hit.Detail,
                            IsGold: hit.IsGold,
                            ScreenBox: hit.ScreenBox);

                        if (hit.IsGold)
                        {
                            goldCoinPileCount++;
                            goldMatches.Add(m);
                        }
                        else
                        {
                            namedMatches.Add(m);
                        }

                        if (collectAllItems || buildDiagnosticSnapshot)
                        {
                            allDetected.Add(new OcrDetectedItem(
                                $"🖼️{hit.Name}({hit.ScorePercent:F0}%)",
                                new Rectangle(clickPt.X - 24, clickPt.Y - 9, 48, 18),
                                clickPt));
                        }
                    }

                    // Layer 3: Universal Resolution / ClearType / Font-Independent Strict Nameplate-Verified OCR Fallback!
                    // Runs automatically whenever pixel/ZNCC template matching finds 0 hits (e.g. different system font,
                    // ClearType rendering, or custom game resolution/font size).
                    if (namedMatches.Count == 0 && goldMatches.Count == 0)
                    {
                        var enabledTemplates = settings.ImageTemplates.Where(t => t.Enabled).ToList();
                        if (enabledTemplates.Count > 0 && IsAvailable)
                        {
                            var strictHits = await RunStrictNameplateWhitelistOcrAsync(
                                rawBitmap,
                                captureRect,
                                enabledTemplates,
                                settings.GoldClickTargetMode,
                                isPointExcluded);

                            foreach (var sh in strictHits)
                            {
                                bool alreadyFoundNear = (sh.Match.IsGold ? goldMatches : namedMatches).Any(existing =>
                                    Math.Abs(existing.ScreenCenter.X - sh.Match.ScreenCenter.X) <= 26 &&
                                    Math.Abs(existing.ScreenCenter.Y - sh.Match.ScreenCenter.Y) <= 18);

                                if (alreadyFoundNear)
                                    continue;

                                if (sh.Match.IsGold)
                                {
                                    goldCoinPileCount++;
                                    goldMatches.Add(sh.Match);
                                }
                                else
                                {
                                    namedMatches.Add(sh.Match);
                                }

                                if (collectAllItems || buildDiagnosticSnapshot)
                                {
                                    allDetected.Add(sh.DetectedItem);
                                }
                            }
                        }
                    }
                }

                if (!useOcr)
                {
                    var combinedImgMatches = new List<OcrMatchResult>(namedMatches.Count + goldMatches.Count);
                    combinedImgMatches.AddRange(namedMatches);
                    combinedImgMatches.AddRange(goldMatches);

                    OcrMatchResult? imgChoice = PickClosestMatch(namedMatches, characterCenter)
                                             ?? PickClosestMatch(goldMatches, characterCenter);

                    Bitmap? diagBmp = buildDiagnosticSnapshot
                        ? BuildDiagnosticPreviewBitmap(rawBitmap, captureRect, allDetected, imgChoice)
                        : null;

                    sw.Stop();
                    return new OcrScanReport(
                        imgChoice,
                        allDetected,
                        goldCoinPileCount,
                        ActiveLanguage,
                        sw.ElapsedMilliseconds,
                        null,
                        captureRect,
                        captureSource,
                        diagBmp,
                        combinedImgMatches);
                }

                // Optional General Keyword OCR Passes (only when DetectionStrategy is 1 or 2)
                if (!IsAvailable)
                {
                    var fallback = PickClosestMatch(namedMatches, characterCenter)
                                ?? PickClosestMatch(goldMatches, characterCenter);
                    sw.Stop();
                    return new OcrScanReport(
                        fallback,
                        allDetected,
                        goldCoinPileCount,
                        ActiveLanguage,
                        sw.ElapsedMilliseconds,
                        fallback == null ? "사용 가능한 한국어 OCR 엔진이 없습니다." : null,
                        captureRect,
                        captureSource);
                }

                string[] keywords = settings.GetParsedKeywords();
                double maxAllowedDim = _winOcrEngine != null ? OcrEngine.MaxImageDimension * 0.96 : 3200.0;
                double requestedScale = Math.Clamp(settings.UpscaleFactor, 1.0, 3.5);
                double maxDimScale = maxAllowedDim / Math.Max(captureRect.Width, captureRect.Height);
                double scale = Math.Max(0.5, Math.Min(requestedScale, maxDimScale));

                using Bitmap scaledColor = Math.Abs(scale - 1.0) < 0.05
                    ? (Bitmap)rawBitmap.Clone()
                    : ResizeBitmap(rawBitmap, scale);

                if (_winOcrEngine != null && settings.PreprocessMode is 0 or 2)
                {
                    using Bitmap ptTooltipEnhanced = CreatePristonTooltipContrast(scaledColor);
                    var (nList, gList, items) = await RunWinOcrPassAsync(
                        ptTooltipEnhanced,
                        captureRect,
                        scale,
                        keywords,
                        settings.AllowPartialMatch,
                        goldActive,
                        isPointExcluded,
                        "다크이름표OCR");

                    MergeDetectedItems(allDetected, items);
                    namedMatches.AddRange(nList);
                    goldMatches.AddRange(gList);
                }
                else if (_winOcrEngine == null && _tessEngine != null)
                {
                    using Bitmap ptTooltipEnhanced = CreatePristonTooltipContrast(scaledColor);
                    var (nList, gList, items) = RunTesseractGeneralPass(
                        ptTooltipEnhanced,
                        captureRect,
                        scale,
                        keywords,
                        settings.AllowPartialMatch,
                        goldActive,
                        isPointExcluded,
                        "Tesseract이름표OCR");

                    MergeDetectedItems(allDetected, items);
                    namedMatches.AddRange(nList);
                    goldMatches.AddRange(gList);
                }

                if (_winOcrEngine != null && settings.PreprocessMode is 0 or 1 &&
                    (namedMatches.Count == 0 || collectAllItems))
                {
                    var (nList, gList, items) = await RunWinOcrPassAsync(
                        scaledColor,
                        captureRect,
                        scale,
                        keywords,
                        settings.AllowPartialMatch,
                        goldActive,
                        isPointExcluded,
                        "WinOCR-원본");

                    MergeDetectedItems(allDetected, items);
                    namedMatches.AddRange(nList);
                    goldMatches.AddRange(gList);
                }

                var combinedAllMatches = new List<OcrMatchResult>(namedMatches.Count + goldMatches.Count);
                combinedAllMatches.AddRange(namedMatches);
                combinedAllMatches.AddRange(goldMatches);

                OcrMatchResult? finalMatch = PickClosestMatch(namedMatches, characterCenter)
                                          ?? PickClosestMatch(goldMatches, characterCenter);

                Bitmap? finalDiag = buildDiagnosticSnapshot
                    ? BuildDiagnosticPreviewBitmap(rawBitmap, captureRect, allDetected, finalMatch)
                    : null;

                sw.Stop();
                return new OcrScanReport(
                    finalMatch,
                    allDetected,
                    goldCoinPileCount,
                    ActiveLanguage,
                    sw.ElapsedMilliseconds,
                    null,
                    captureRect,
                    captureSource,
                    finalDiag,
                    combinedAllMatches);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new OcrScanReport(
                    null,
                    Array.Empty<OcrDetectedItem>(),
                    0,
                    ActiveLanguage,
                    sw.ElapsedMilliseconds,
                    ex.Message,
                    captureRect,
                    captureSource);
            }
        }
    }

    private sealed record StrictOcrHit(OcrMatchResult Match, OcrDetectedItem DetectedItem);

    private sealed record NameplateCropSlot(Rectangle SourceRect, int SheetY0, int SheetY1, double Scale);

    /// <summary>
    /// Extracts ONLY genuine dark rectangular nameplate boxes from rawBitmap, builds a compact high-contrast
    /// montage sheet, runs WinOCR(ko) (and/or embedded Tesseract5 Korean fallback), and matches strictly
    /// against the user's enabled target templates.
    /// Zero false positives on ground/leaves/HUD and works at ANY screen resolution, font size, or ClearType setting!
    /// </summary>
    private async Task<List<StrictOcrHit>> RunStrictNameplateWhitelistOcrAsync(
        Bitmap rawBitmap,
        Rectangle captureRect,
        IReadOnlyList<ImageTemplateEntry> enabledTemplates,
        int goldClickTargetMode,
        Func<Point, bool>? isPointExcluded)
    {
        var results = new List<StrictOcrHit>();
        List<Rectangle> nameplateRects = ExtractDarkNameplateRegions(rawBitmap);
        if (nameplateRects.Count == 0)
            return results;

        Point localCenter = new(rawBitmap.Width / 2, rawBitmap.Height / 2);
        if (nameplateRects.Count > 45)
        {
            nameplateRects = nameplateRects
                .OrderBy(r => DistanceSq(new Point(r.Left + r.Width / 2, r.Top + r.Height / 2), localCenter))
                .Take(45)
                .ToList();
        }

        // Build a clean white-padded montage of upscaled contrast-enhanced nameplate strips
        var slots = new List<NameplateCropSlot>(nameplateRects.Count);
        const int padLeft = 24;
        const int gapY = 34;
        int maxSheetW = 180;
        int curY = gapY;

        var stripBitmaps = new List<(Bitmap Bmp, Rectangle Src, double Scale)>(nameplateRects.Count);
        try
        {
            foreach (Rectangle src in nameplateRects)
            {
                // Normalize strip height to ~42px for optimal Korean OCR accuracy across 800x600..4K
                double scale = Math.Clamp(42.0 / Math.Max(12, src.Height), 1.6, 3.4);
                int sw = Math.Max(24, (int)Math.Round(src.Width * scale));
                int sh = Math.Max(24, (int)Math.Round(src.Height * scale));

                var crop = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(crop))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(rawBitmap, new Rectangle(0, 0, sw, sh), src, GraphicsUnit.Pixel);
                }

                Bitmap enhanced = CreateAdaptiveNameplateContrast(crop);
                crop.Dispose();

                stripBitmaps.Add((enhanced, src, scale));
                if (sw + padLeft * 2 > maxSheetW)
                    maxSheetW = sw + padLeft * 2;
            }

            foreach (var (bmp, src, scale) in stripBitmaps)
            {
                int y0 = curY;
                int y1 = curY + bmp.Height;
                slots.Add(new NameplateCropSlot(src, y0, y1, scale));
                curY = y1 + gapY;
            }

            using var montage = new Bitmap(maxSheetW, Math.Max(64, curY + gapY), PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(montage))
            {
                g.Clear(Color.White);
                for (int i = 0; i < stripBitmaps.Count; i++)
                {
                    g.DrawImageUnscaled(stripBitmaps[i].Bmp, padLeft, slots[i].SheetY0);
                }
            }

            var recognizedLines = new List<(string Text, double CenterY)>();

            if (_winOcrEngine != null)
            {
                using SoftwareBitmap softBmp = ConvertToSoftwareBitmap(montage);
                OcrResult winRes = await _winOcrEngine.RecognizeAsync(softBmp);
                foreach (OcrLine line in winRes.Lines)
                {
                    if (line.Words == null || line.Words.Count == 0)
                        continue;

                    string lineText = string.Concat(line.Words.Select(w => w.Text));
                    double minY = line.Words.Min(w => w.BoundingRect.Y);
                    double maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
                    recognizedLines.Add((lineText, (minY + maxY) * 0.5));
                }
            }

            // Also run embedded Tesseract5 Korean engine if WinOCR is unavailable or missed strips
            // Also run embedded Tesseract5 Korean engine if WinOCR is unavailable or missed strips
            if (_tessEngine != null && (_winOcrEngine == null || recognizedLines.Count < slots.Count))
            {
                var tessLines = RecognizeMontageWithTesseract(montage);
                recognizedLines.AddRange(tessLines);
            }

            var matchedSlotIndices = new HashSet<int>();
            foreach (var (text, centerY) in recognizedLines)
            {
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                int slotIdx = FindBestMontageSlot(slots, centerY);
                if (slotIdx < 0 || matchedSlotIndices.Contains(slotIdx))
                    continue;

                NameplateCropSlot slot = slots[slotIdx];
                if (!TryMatchStrictWhitelistedTemplate(text, slot.SourceRect, enabledTemplates, out ImageTemplateEntry? matchedEntry))
                    continue;

                matchedSlotIndices.Add(slotIdx);

                int screenX = captureRect.Left + slot.SourceRect.Left + slot.SourceRect.Width / 2;
                int screenY = captureRect.Top + slot.SourceRect.Top + slot.SourceRect.Height / 2;
                if (matchedEntry!.IsGoldCurrency && goldClickTargetMode == 1)
                {
                    screenY += Math.Max(18, slot.SourceRect.Height + 6);
                }

                Point clickPt = new(screenX, screenY);
                if (isPointExcluded != null && isPointExcluded(clickPt))
                    continue;

                var screenBox = new Rectangle(
                    captureRect.Left + slot.SourceRect.Left,
                    captureRect.Top + slot.SourceRect.Top,
                    slot.SourceRect.Width,
                    slot.SourceRect.Height);

                var matchRes = new OcrMatchResult(
                    matchedEntry.Name,
                    $"이름표OCR:'{text.Trim()}'",
                    clickPt,
                    "해상도무관·이름표검증OCR",
                    IsGold: matchedEntry.IsGoldCurrency,
                    ScreenBox: screenBox);

                var detItem = new OcrDetectedItem(
                    $"🎯{matchedEntry.Name}[{text.Trim()}]",
                    screenBox,
                    clickPt);

                results.Add(new StrictOcrHit(matchRes, detItem));
            }
        }
        finally
        {
            foreach (var (bmp, _, _) in stripBitmaps)
                bmp.Dispose();
        }

        return results;
    }

    private static int FindBestMontageSlot(List<NameplateCropSlot> slots, double centerY)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (centerY >= slots[i].SheetY0 - 8 && centerY <= slots[i].SheetY1 + 8)
                return i;
        }
        return -1;
    }

    private static bool TryMatchStrictWhitelistedTemplate(
        string rawText,
        Rectangle srcBox,
        IReadOnlyList<ImageTemplateEntry> enabledTemplates,
        out ImageTemplateEntry? matchedEntry)
    {
        matchedEntry = null;
        if (string.IsNullOrWhiteSpace(rawText))
            return false;

        string norm = StripPunctRegex.Replace(rawText, "");
        if (norm.Length == 0)
            return false;

        string cleanForGold = rawText.Trim(' ', '[', ']', '(', ')', '{', '}', '<', '>', '\'', '"', '.', ',', '!', '?', '|', '_', '-', '~');

        foreach (ImageTemplateEntry entry in enabledTemplates)
        {
            // 3. 골드 (XX원 이름표)
            if (entry.IsGoldCurrency)
            {
                string goldCandidate = norm.Trim('l', 'I', 'i', '|', '!', '/');
                if (goldCandidate.EndsWith('원') && goldCandidate.Length >= 2 && goldCandidate.Length <= 9)
                {
                    string numPart = goldCandidate[..^1]
                        .Replace('O', '0').Replace('o', '0')
                        .Replace('l', '1').Replace('I', '1')
                        .Replace('S', '5').Replace('s', '5')
                        .Replace('B', '8');

                    if (numPart.Length >= 1 && numPart.All(char.IsDigit) &&
                        srcBox.Width <= Math.Max(105, srcBox.Height * 5))
                    {
                        matchedEntry = entry;
                        return true;
                    }
                }
                continue;
            }

            // 1. 마력 얼음
            if (entry.FileName.Contains("마력_얼음", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Contains("마력 얼음", StringComparison.OrdinalIgnoreCase))
            {
                if (norm.Contains("마력얼음", StringComparison.OrdinalIgnoreCase) ||
                    (norm.Contains("마력", StringComparison.Ordinal) && norm.Contains("얼음", StringComparison.Ordinal)))
                {
                    matchedEntry = entry;
                    return true;
                }
                continue;
            }

            // 2. 이데타스 조각
            if (entry.FileName.Contains("이데타스", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Contains("이데타스", StringComparison.OrdinalIgnoreCase))
            {
                if (norm.Contains("이데타스", StringComparison.Ordinal) ||
                    norm.Contains("이데타", StringComparison.Ordinal) ||
                    norm.Contains("타스조각", StringComparison.Ordinal) ||
                    (norm.Contains("이데", StringComparison.Ordinal) && norm.Contains("조각", StringComparison.Ordinal)))
                {
                    matchedEntry = entry;
                    return true;
                }
                continue;
            }

            // 4, 5, 6. 기력약(특) / 기력약(특)x2 / 기력약(특)x3
            if (entry.FileName.Contains("기력약(특)", StringComparison.OrdinalIgnoreCase) ||
                entry.Name.Contains("기력약(특)", StringComparison.OrdinalIgnoreCase))
            {
                // Strictly block 기력약(소), 기력약(중), 기력약(대)!
                if (!norm.Contains("기력", StringComparison.Ordinal) ||
                    norm.Contains('소') || norm.Contains('중') || norm.Contains('대') ||
                    !norm.Contains('특'))
                {
                    continue;
                }

                int teukIdx = norm.IndexOf('특');
                string tail = norm[(teukIdx + 1)..];
                bool has2 = tail.Contains('2');
                bool has3 = tail.Contains('3');
                bool hasOtherDigit = tail.Any(ch => char.IsDigit(ch) && ch != '2' && ch != '3');
                if (hasOtherDigit)
                    continue;

                bool wantsX2 = entry.FileName.Contains("x2", StringComparison.OrdinalIgnoreCase) ||
                               entry.Name.Contains("x2", StringComparison.OrdinalIgnoreCase);
                bool wantsX3 = entry.FileName.Contains("x3", StringComparison.OrdinalIgnoreCase) ||
                               entry.Name.Contains("x3", StringComparison.OrdinalIgnoreCase);

                if (wantsX2 && has2 && !has3)
                {
                    matchedEntry = entry;
                    return true;
                }
                if (wantsX3 && has3 && !has2)
                {
                    matchedEntry = entry;
                    return true;
                }
                if (!wantsX2 && !wantsX3 && !has2 && !has3)
                {
                    matchedEntry = entry;
                    return true;
                }
                continue;
            }

            // Custom user-added template fallback (exact normalized title match)
            string cleanTitle = Regex.Replace(entry.Name, @"^\d+\.\s*", "");
            string titleNorm = StripPunctRegex.Replace(cleanTitle, "");
            if (titleNorm.Length >= 2 && string.Equals(norm, titleNorm, StringComparison.OrdinalIgnoreCase))
            {
                matchedEntry = entry;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fast (<2ms) dark rectangular nameplate detector on rawBitmap across ANY game resolution (800x600..4K).
    /// Requires: low-chroma dark box interior + neutral bright font strokes + warm gold/olive frame pixels.
    /// Returns 0 regions on empty dirt/leaves/trees.
    /// </summary>
    private static List<Rectangle> ExtractDarkNameplateRegions(Bitmap rawBmp, byte minStrokeGray = 58)
    {
        var boxes = new List<Rectangle>();
        int w = rawBmp.Width;
        int h = rawBmp.Height;
        if (w < 32 || h < 20)
            return boxes;

        byte[] rArr = new byte[w * h];
        byte[] gArr = new byte[w * h];
        byte[] bArr = new byte[w * h];
        byte[] grayArr = new byte[w * h];
        byte[] chromaArr = new byte[w * h];
        bool[] darkBg = new bool[w * h];
        bool[] warmBorder = new bool[w * h];

        BitmapData data = rawBmp.LockBits(
            new Rectangle(0, 0, w, h),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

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

                    byte gr = (byte)((r + g + b) / 3);
                    byte ch = (byte)(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)));
                    grayArr[p] = gr;
                    chromaArr[p] = ch;

                    if (gr <= 92 && ch <= 46)
                        darkBg[p] = true;

                    if (r > g && g >= (b > 8 ? b - 8 : 0) && (r - b) >= 14 && r >= 56 && r <= 215)
                        warmBorder[p] = true;
                }
            }
        }
        finally
        {
            rawBmp.UnlockBits(data);
        }

        // Recombine horizontal [R,G,B] LCD subpixels via 3-tap horizontal average:
        // Microsoft ClearType fringes left pixel orange (R>>B) and right pixel cyan (B>>R);
        // 3-pixel horizontal recombination restores pure neutral gray (smoothChroma <= 38) for ALL ClearType digits/Hangul,
        // while colored ground/leaves/UI remain high-chroma across 3 pixels!
        bool[] textSeed = new bool[w * h];
        int seedCount = 0;
        for (int y = 3; y < h - 3; y++)
        {
            int row = y * w;
            for (int x = 3; x < w - 3; x++)
            {
                int p = row + x;
                byte gr = grayArr[p];
                if (gr < minStrokeGray)
                    continue;

                int r3 = (rArr[p - 1] + rArr[p] + rArr[p + 1]) / 3;
                int g3 = (gArr[p - 1] + gArr[p] + gArr[p + 1]) / 3;
                int b3 = (bArr[p - 1] + bArr[p] + bArr[p + 1]) / 3;
                int smoothChroma = Math.Max(r3, Math.Max(g3, b3)) - Math.Min(r3, Math.Min(g3, b3));
                if (smoothChroma > 42)
                    continue;

                // Must have dark low-chroma nameplate background nearby with >= 20 local contrast
                int darkNeighbors = 0;
                byte minDark = 255;
                int[] offsets = { -3, 3, -2 * w, 2 * w, -3 * w, 3 * w };
                for (int k = 0; k < offsets.Length; k++)
                {
                    int np = p + offsets[k];
                    if (darkBg[np] && grayArr[np] <= 68)
                    {
                        darkNeighbors++;
                        if (grayArr[np] < minDark) minDark = grayArr[np];
                    }
                }

                if (darkNeighbors >= 2 && (gr - minDark) >= 20)
                {
                    textSeed[p] = true;
                    seedCount++;
                }
            }
        }

        if (seedCount < 6)
            return boxes;

        // Dilate horizontally up to ±14px ONLY across dark nameplate interior (never across ground between boxes!)
        const int radX = 14;
        const int radY = 3;
        bool[] hDil = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int last = -999;
            int nonDarkRun = 0;
            for (int x = 0; x < w; x++)
            {
                int p = row + x;
                if (!darkBg[p] && !textSeed[p])
                {
                    nonDarkRun++;
                    if (nonDarkRun >= 3) last = -999;
                }
                else
                {
                    nonDarkRun = 0;
                }

                if (textSeed[p]) last = x;
                if (x - last <= radX) hDil[p] = true;
            }

            last = 999999;
            nonDarkRun = 0;
            for (int x = w - 1; x >= 0; x--)
            {
                int p = row + x;
                if (!darkBg[p] && !textSeed[p])
                {
                    nonDarkRun++;
                    if (nonDarkRun >= 3) last = 999999;
                }
                else
                {
                    nonDarkRun = 0;
                }

                if (textSeed[p]) last = x;
                if (last - x <= radX) hDil[p] = true;
            }
        }

        bool[] grouped = new bool[w * h];
        for (int x = 0; x < w; x++)
        {
            int last = -999;
            for (int y = 0; y < h; y++)
            {
                if (hDil[y * w + x]) last = y;
                if (y - last <= radY) grouped[y * w + x] = true;
            }
            last = 999999;
            for (int y = h - 1; y >= 0; y--)
            {
                if (hDil[y * w + x]) last = y;
                if (last - y <= radY) grouped[y * w + x] = true;
            }
        }

        List<ConnectedComp> comps = ExtractConnectedComponents(grouped, w, h, out _);
        foreach (ConnectedComp c in comps)
        {
            // Recover exact textSeed bounds inside this component
            int tx0 = w, tx1 = -1, ty0 = h, ty1 = -1, seedCnt = 0;
            for (int y = c.MinY; y <= c.MaxY; y++)
            {
                int row = y * w;
                for (int x = c.MinX; x <= c.MaxX; x++)
                {
                    if (textSeed[row + x])
                    {
                        seedCnt++;
                        if (x < tx0) tx0 = x;
                        if (x > tx1) tx1 = x;
                        if (y < ty0) ty0 = y;
                        if (y > ty1) ty1 = y;
                    }
                }
            }

            if (seedCnt < 6 || tx1 <= tx0 + 6 || ty1 <= ty0 + 5)
                continue;

            int bw = tx1 - tx0 + 1;
            int bh = ty1 - ty0 + 1;
            if (bw < 10 || bw > 300 || bh < 6 || bh > 56)
                continue;

            // Expand slightly to encompass full dark nameplate interior
            int rx0 = Math.Max(0, tx0 - 5);
            int ry0 = Math.Max(0, ty0 - 3);
            int rx1 = Math.Min(w - 1, tx1 + 5);
            int ry1 = Math.Min(h - 1, ty1 + 3);
            int rw = rx1 - rx0 + 1;
            int rh = ry1 - ry0 + 1;

            int darkCnt = 0, area = rw * rh;
            for (int y = ry0; y <= ry1; y++)
            {
                int row = y * w;
                for (int x = rx0; x <= rx1; x++)
                {
                    if (darkBg[row + x]) darkCnt++;
                }
            }

            if (darkCnt < (int)(area * 0.35))
                continue;

            // Verify a genuine horizontal warm nameplate frame border spans >= 50% of the box columns
            int byTop0 = Math.Max(0, ry0 - 5), byTop1 = Math.Min(h - 1, ry0 + 2);
            int byBot0 = Math.Max(0, ry1 - 2), byBot1 = Math.Min(h - 1, ry1 + 5);
            int topBorderCols = 0, botBorderCols = 0;
            for (int x = rx0; x <= rx1; x++)
            {
                bool hasTop = false, hasBot = false;
                for (int y = byTop0; y <= byTop1; y++)
                    if (warmBorder[y * w + x]) { hasTop = true; break; }
                for (int y = byBot0; y <= byBot1; y++)
                    if (warmBorder[y * w + x]) { hasBot = true; break; }
                if (hasTop) topBorderCols++;
                if (hasBot) botBorderCols++;
            }

            int minReqCols = Math.Max(10, (int)(rw * 0.50));
            if (topBorderCols < minReqCols && botBorderCols < minReqCols)
                continue;

            boxes.Add(new Rectangle(rx0, ry0, rw, rh));
        }

        return boxes;
    }

    private static Bitmap CreateAdaptiveNameplateContrast(Bitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);

        var rect = new Rectangle(0, 0, w, h);
        BitmapData srcData = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dstData = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

        try
        {
            int byteCount = Math.Abs(srcData.Stride) * h;
            byte[] buf = new byte[byteCount];
            Marshal.Copy(srcData.Scan0, buf, 0, byteCount);

            // Estimate dark background floor & bright font ceiling adaptively per strip (handles 107 normal & 181 hovered & ClearType!)
            int[] hist = new int[256];
            int neutralPixels = 0;
            for (int y = 0; y < h; y++)
            {
                int row = y * srcData.Stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                    int ch = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    int gr = (r * 77 + g * 150 + b * 29) >> 8;
                    if (ch <= 46)
                    {
                        hist[gr]++;
                        neutralPixels++;
                    }
                }
            }

            int lo = 48, hi = 135;
            if (neutralPixels >= 40)
            {
                int targetLo = (int)(neutralPixels * 0.30);
                int targetHi = (int)(neutralPixels * 0.96);
                int acc = 0;
                for (int i = 0; i < 256; i++)
                {
                    acc += hist[i];
                    if (acc >= targetLo) { lo = Math.Clamp(i + 6, 24, 92); break; }
                }
                acc = 0;
                for (int i = 0; i < 256; i++)
                {
                    acc += hist[i];
                    if (acc >= targetHi) { hi = Math.Clamp(i - 4, lo + 28, 225); break; }
                }
            }

            int span = Math.Max(25, hi - lo);
            int edgeMargin = 4;
            for (int y = 0; y < h; y++)
            {
                int row = y * srcData.Stride;
                bool isOuterY = y < edgeMargin || y >= h - edgeMargin;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte b = buf[idx], g = buf[idx + 1], r = buf[idx + 2];
                    bool isOuterBorderZone = isOuterY || x < edgeMargin || x >= w - edgeMargin;

                    // Suppress warm gold border pixels ONLY on the outer frame margin (never erase ClearType RGB subpixels inside text!)
                    int ch = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    byte inv;
                    if (isOuterBorderZone && r > g && (r - b) >= 16 && ch >= 18)
                    {
                        inv = 255;
                    }
                    else
                    {
                        int gray = (r * 77 + g * 150 + b * 29) >> 8;
                        int scaled = ((gray - lo) * 255) / span;
                        inv = (byte)(255 - Math.Clamp(scaled, 0, 255));
                    }

                    buf[idx] = inv;
                    buf[idx + 1] = inv;
                    buf[idx + 2] = inv;
                    buf[idx + 3] = 255;
                }
            }

            Marshal.Copy(buf, 0, dstData.Scan0, byteCount);
        }
        finally
        {
            src.UnlockBits(srcData);
            dst.UnlockBits(dstData);
        }

        return dst;
    }

    private List<(string Text, double CenterY)> RecognizeMontageWithTesseract(Bitmap montage)
    {
        var lines = new List<(string Text, double CenterY)>();
        if (_tessEngine == null)
            return lines;

        lock (_tessLock)
        {
            try
            {
                using var ms = new MemoryStream();
                montage.Save(ms, ImageFormat.Bmp);
                using var pix = TesseractOCR.Pix.Image.LoadFromMemory(ms.ToArray());
                using var page = _tessEngine.Process(pix, TesseractOCR.Enums.PageSegMode.SparseText);

                foreach (var block in page.Layout)
                {
                    foreach (var para in block.Paragraphs)
                    {
                        foreach (var line in para.TextLines)
                        {
                            string txt = line.Text ?? string.Empty;
                            if (string.IsNullOrWhiteSpace(txt))
                                continue;

                            if (line.BoundingBox.HasValue)
                            {
                                var bb = line.BoundingBox.Value;
                                double cy = bb.Y1 + bb.Height * 0.5;
                                lines.Add((txt, cy));
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return lines;
    }

    private (List<OcrMatchResult> NamedMatches, List<OcrMatchResult> GoldMatches, List<OcrDetectedItem> Items)
        RunTesseractGeneralPass(
            Bitmap processedBitmap,
            Rectangle captureRect,
            double scale,
            string[] keywords,
            bool allowPartialMatch,
            bool enableGoldOcr,
            Func<Point, bool>? isPointExcluded,
            string passName)
    {
        var namedMatches = new List<OcrMatchResult>();
        var goldMatches = new List<OcrMatchResult>();
        var items = new List<OcrDetectedItem>();

        if (_tessEngine == null)
            return (namedMatches, goldMatches, items);

        lock (_tessLock)
        {
            try
            {
                using var ms = new MemoryStream();
                processedBitmap.Save(ms, ImageFormat.Bmp);
                using var pix = TesseractOCR.Pix.Image.LoadFromMemory(ms.ToArray());
                using var page = _tessEngine.Process(pix, TesseractOCR.Enums.PageSegMode.SparseText);

                foreach (var block in page.Layout)
                {
                    foreach (var para in block.Paragraphs)
                    {
                        foreach (var line in para.TextLines)
                        {
                            string text = (line.Text ?? string.Empty).Trim();
                            if (string.IsNullOrWhiteSpace(text) || !line.BoundingBox.HasValue)
                                continue;

                            var bb = line.BoundingBox.Value;
                            Rectangle screenRect = ToScreenRect(bb.X1, bb.Y1, bb.Width, bb.Height, captureRect, scale);
                            Point screenCenter = new(screenRect.Left + screenRect.Width / 2, screenRect.Top + screenRect.Height / 2);

                            if (isPointExcluded != null && isPointExcluded(screenCenter))
                                continue;

                            items.Add(new OcrDetectedItem(text, screenRect, screenCenter));

                            if (enableGoldOcr && GoldAmountRegex.IsMatch(text))
                            {
                                goldMatches.Add(new OcrMatchResult("🪙골드(XX원)", text, screenCenter, passName, IsGold: true));
                            }

                            foreach (string kw in keywords)
                            {
                                if (TryMatchWord(text, kw, allowPartialMatch, out _))
                                {
                                    bool isGoldKw = kw.EndsWith("원", StringComparison.Ordinal);
                                    var m = new OcrMatchResult(kw, text, screenCenter, passName, IsGold: isGoldKw);
                                    if (isGoldKw) goldMatches.Add(m);
                                    else namedMatches.Add(m);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return (namedMatches, goldMatches, items);
    }

    private static Bitmap BuildDiagnosticPreviewBitmap(
        Bitmap rawBitmap,
        Rectangle captureRect,
        IReadOnlyList<OcrDetectedItem> detectedItems,
        OcrMatchResult? primaryMatch)
    {
        int maxW = 520;
        double ratio = Math.Min(1.0, (double)maxW / Math.Max(1, rawBitmap.Width));
        int dw = Math.Max(1, (int)Math.Round(rawBitmap.Width * ratio));
        int dh = Math.Max(1, (int)Math.Round(rawBitmap.Height * ratio));

        var preview = new Bitmap(dw, dh, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(preview))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(rawBitmap, new Rectangle(0, 0, dw, dh));

            using var hitPen = new Pen(Color.FromArgb(255, 34, 197, 94), 2f);
            using var primaryPen = new Pen(Color.FromArgb(255, 250, 204, 21), 2.5f);

            foreach (OcrDetectedItem item in detectedItems)
            {
                int rx = (int)Math.Round((item.ScreenBounds.X - captureRect.Left) * ratio);
                int ry = (int)Math.Round((item.ScreenBounds.Y - captureRect.Top) * ratio);
                int rw = Math.Max(8, (int)Math.Round(item.ScreenBounds.Width * ratio));
                int rh = Math.Max(6, (int)Math.Round(item.ScreenBounds.Height * ratio));
                g.DrawRectangle(hitPen, rx, ry, rw, rh);
            }

            if (primaryMatch != null)
            {
                int cx = (int)Math.Round((primaryMatch.ScreenCenter.X - captureRect.Left) * ratio);
                int cy = (int)Math.Round((primaryMatch.ScreenCenter.Y - captureRect.Top) * ratio);
                g.DrawEllipse(primaryPen, cx - 7, cy - 7, 14, 14);
                g.DrawLine(primaryPen, cx - 10, cy, cx + 10, cy);
                g.DrawLine(primaryPen, cx, cy - 10, cx, cy + 10);
            }
        }

        return preview;
    }

    private static OcrMatchResult? PickClosestMatch(List<OcrMatchResult> candidates, Point center)
    {
        if (candidates.Count == 0)
            return null;

        OcrMatchResult best = candidates[0];
        long bestDistSq = DistanceSq(best.ScreenCenter, center);

        for (int i = 1; i < candidates.Count; i++)
        {
            long d = DistanceSq(candidates[i].ScreenCenter, center);
            if (d < bestDistSq)
            {
                bestDistSq = d;
                best = candidates[i];
            }
        }

        return best;
    }

    private static long DistanceSq(Point a, Point b)
    {
        long dx = a.X - b.X;
        long dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private sealed class ConnectedComp
    {
        public int MinX;
        public int MinY;
        public int MaxX;
        public int MaxY;
        public int PixelCount;
    }

    private static List<ConnectedComp> ExtractConnectedComponents(bool[] ink, int w, int h, out int[] labels)
    {
        labels = new int[w * h];
        var comps = new List<ConnectedComp>();
        int[] queue = new int[w * h];

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int startIdx = row + x;
                if (!ink[startIdx] || labels[startIdx] != 0)
                    continue;

                int compId = comps.Count + 1;
                var comp = new ConnectedComp
                {
                    MinX = x,
                    MaxX = x,
                    MinY = y,
                    MaxY = y,
                    PixelCount = 0
                };

                int head = 0, tail = 0;
                queue[tail++] = startIdx;
                labels[startIdx] = compId;

                while (head < tail)
                {
                    int cur = queue[head++];
                    int cy = cur / w;
                    int cx = cur - cy * w;

                    comp.PixelCount++;
                    if (cx < comp.MinX) comp.MinX = cx;
                    if (cx > comp.MaxX) comp.MaxX = cx;
                    if (cy < comp.MinY) comp.MinY = cy;
                    if (cy > comp.MaxY) comp.MaxY = cy;

                    int nyMin = Math.Max(0, cy - 1);
                    int nyMax = Math.Min(h - 1, cy + 1);
                    int nxMin = Math.Max(0, cx - 1);
                    int nxMax = Math.Min(w - 1, cx + 1);

                    for (int ny = nyMin; ny <= nyMax; ny++)
                    {
                        int nRow = ny * w;
                        for (int nx = nxMin; nx <= nxMax; nx++)
                        {
                            int nIdx = nRow + nx;
                            if (ink[nIdx] && labels[nIdx] == 0)
                            {
                                labels[nIdx] = compId;
                                queue[tail++] = nIdx;
                            }
                        }
                    }
                }

                comps.Add(comp);
            }
        }

        return comps;
    }

    private static void MergeDetectedItems(List<OcrDetectedItem> target, List<OcrDetectedItem> incoming)
    {
        foreach (var it in incoming)
        {
            bool dup = target.Any(existing =>
                existing.Text == it.Text &&
                Math.Abs(existing.ScreenCenter.X - it.ScreenCenter.X) < 16 &&
                Math.Abs(existing.ScreenCenter.Y - it.ScreenCenter.Y) < 16);
            if (!dup)
                target.Add(it);
        }
    }

    private async Task<(List<OcrMatchResult> NamedMatches, List<OcrMatchResult> GoldMatches, List<OcrDetectedItem> Items)>
        RunWinOcrPassAsync(
            Bitmap processedBitmap,
            Rectangle captureRect,
            double scale,
            string[] keywords,
            bool allowPartialMatch,
            bool enableGoldOcr,
            Func<Point, bool>? isPointExcluded,
            string passName)
    {
        var namedMatches = new List<OcrMatchResult>();
        var goldMatches = new List<OcrMatchResult>();
        var items = new List<OcrDetectedItem>();

        using SoftwareBitmap softBmp = ConvertToSoftwareBitmap(processedBitmap);
        OcrResult result = await _winOcrEngine!.RecognizeAsync(softBmp);

        foreach (OcrLine line in result.Lines)
        {
            var words = line.Words;
            if (words == null || words.Count == 0)
                continue;

            foreach (OcrWord word in words)
            {
                string text = word.Text ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                var rect = word.BoundingRect;
                Rectangle screenRect = ToScreenRect(rect.X, rect.Y, rect.Width, rect.Height, captureRect, scale);
                Point screenCenter = new(
                    screenRect.Left + screenRect.Width / 2,
                    screenRect.Top + screenRect.Height / 2);

                if (isPointExcluded != null && isPointExcluded(screenCenter))
                    continue;

                items.Add(new OcrDetectedItem(text, screenRect, screenCenter));

                if (enableGoldOcr && GoldAmountRegex.IsMatch(text))
                {
                    goldMatches.Add(new OcrMatchResult("🪙골드(XX원)", text, screenCenter, passName, IsGold: true));
                }

                foreach (string kw in keywords)
                {
                    if (TryMatchWord(text, kw, allowPartialMatch, out int charIndex))
                    {
                        double charRatio = text.Length > kw.Length
                            ? (charIndex + kw.Length * 0.5) / text.Length
                            : 0.5;

                        int targetX = captureRect.Left + (int)Math.Round((rect.X + rect.Width * charRatio) / scale);
                        int targetY = captureRect.Top + (int)Math.Round((rect.Y + rect.Height * 0.5) / scale);
                        Point targetPt = new(targetX, targetY);

                        if (isPointExcluded != null && isPointExcluded(targetPt))
                            continue;

                        bool isGoldKw = kw == "원" || (kw.Length == 2 && char.IsDigit(kw[0]) && kw[1] == '원');
                        var m = new OcrMatchResult(kw, text, targetPt, passName, IsGold: isGoldKw);
                        if (isGoldKw)
                            goldMatches.Add(m);
                        else
                            namedMatches.Add(m);
                        break;
                    }
                }
            }

            if (words.Count > 1)
            {
                string joined = string.Concat(words.Select(w => w.Text));

                if (enableGoldOcr)
                {
                    Match gm = GoldAmountRegex.Match(joined);
                    if (gm.Success && TryGetSpanCenter(words, gm.Index, gm.Length, captureRect, scale, out Point goldPt))
                    {
                        if (isPointExcluded == null || !isPointExcluded(goldPt))
                        {
                            goldMatches.Add(new OcrMatchResult("🪙골드(XX원)", gm.Value, goldPt, passName, IsGold: true));
                        }
                    }
                }

                foreach (string kw in keywords.Where(k => k.Length > 1))
                {
                    string kwNoSpace = kw.Replace(" ", "");
                    int idx = joined.IndexOf(kwNoSpace, StringComparison.OrdinalIgnoreCase);
                    if (idx < 0) continue;
                    if (!allowPartialMatch && joined.Length != kwNoSpace.Length && !GoldAmountRegex.IsMatch(joined)) continue;

                    if (TryGetSpanCenter(words, idx, kwNoSpace.Length, captureRect, scale, out Point targetPt))
                    {
                        if (isPointExcluded != null && isPointExcluded(targetPt))
                            continue;

                        bool isGoldKw = kw.EndsWith("원", StringComparison.Ordinal);
                        var m = new OcrMatchResult(kw, joined, targetPt, passName, IsGold: isGoldKw);
                        if (isGoldKw)
                            goldMatches.Add(m);
                        else
                            namedMatches.Add(m);
                        break;
                    }
                }
            }
        }

        return (namedMatches, goldMatches, items);
    }

    private static bool TryGetSpanCenter(
        IReadOnlyList<OcrWord> words,
        int startIdx,
        int length,
        Rectangle captureRect,
        double scale,
        out Point screenPt)
    {
        int running = 0;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (OcrWord w in words)
        {
            int s = running;
            int e = running + w.Text.Length;
            running = e;

            if (e > startIdx && s < startIdx + length)
            {
                minX = Math.Min(minX, w.BoundingRect.X);
                minY = Math.Min(minY, w.BoundingRect.Y);
                maxX = Math.Max(maxX, w.BoundingRect.X + w.BoundingRect.Width);
                maxY = Math.Max(maxY, w.BoundingRect.Y + w.BoundingRect.Height);
            }
        }

        if (minX < maxX)
        {
            int tx = captureRect.Left + (int)Math.Round(((minX + maxX) * 0.5) / scale);
            int ty = captureRect.Top + (int)Math.Round(((minY + maxY) * 0.5) / scale);
            screenPt = new Point(tx, ty);
            return true;
        }

        screenPt = Point.Empty;
        return false;
    }

    private static bool TryMatchWord(string wordText, string keyword, bool allowPartial, out int charIndex)
    {
        if (allowPartial)
        {
            charIndex = wordText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            return charIndex >= 0;
        }

        string trimmed = wordText.Trim(' ', '[', ']', '(', ')', '<', '>', '{', '}', '\'', '"', '.', ',', '!', '?', '|', '_', '-', '~');
        if (string.Equals(trimmed, keyword, StringComparison.OrdinalIgnoreCase))
        {
            charIndex = Math.Max(0, wordText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase));
            return true;
        }

        if (keyword.EndsWith("원", StringComparison.Ordinal) &&
            trimmed.EndsWith(keyword, StringComparison.OrdinalIgnoreCase) &&
            GoldAmountRegex.IsMatch(trimmed))
        {
            charIndex = Math.Max(0, wordText.IndexOf(keyword, StringComparison.OrdinalIgnoreCase));
            return true;
        }

        charIndex = -1;
        return false;
    }

    private static Rectangle ToScreenRect(
        double x, double y, double w, double h,
        Rectangle captureRect, double scale)
    {
        int sx = captureRect.Left + (int)Math.Round(x / scale);
        int sy = captureRect.Top + (int)Math.Round(y / scale);
        int sw = Math.Max(1, (int)Math.Round(w / scale));
        int sh = Math.Max(1, (int)Math.Round(h / scale));
        return new Rectangle(sx, sy, sw, sh);
    }

    private static Bitmap CaptureScreenRegion(Rectangle region, IntPtr gameHwnd)
    {
        var bmp = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            try
            {
                g.CopyFromScreen(
                    region.Left,
                    region.Top,
                    0,
                    0,
                    region.Size,
                    CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
            }
            catch
            {
                g.CopyFromScreen(region.Left, region.Top, 0, 0, region.Size, CopyPixelOperation.SourceCopy);
            }
        }

        // Fallback to PrintWindow(PW_RENDERFULLCONTENT) if an exclusive D3D surface returned all-black to BitBlt
        if (gameHwnd != IntPtr.Zero && IsBitmapNearlyAllBlack(bmp))
        {
            try
            {
                using Graphics g = Graphics.FromImage(bmp);
                IntPtr hdc = g.GetHdc();
                try
                {
                    NativeInput.PrintWindow(gameHwnd, hdc, NativeInput.PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }
            catch
            {
            }
        }

        return bmp;
    }

    private static bool IsBitmapNearlyAllBlack(Bitmap bmp)
    {
        int stepX = Math.Max(1, bmp.Width / 20);
        int stepY = Math.Max(1, bmp.Height / 16);
        int total = 0, nonBlack = 0;

        BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            for (int y = stepY / 2; y < bmp.Height; y += stepY)
            {
                IntPtr row = IntPtr.Add(data.Scan0, y * data.Stride);
                for (int x = stepX / 2; x < bmp.Width; x += stepX)
                {
                    total++;
                    int argb = Marshal.ReadInt32(row, x * 4);
                    int r = (argb >> 16) & 0xFF;
                    int g = (argb >> 8) & 0xFF;
                    int b = argb & 0xFF;
                    if (r > 3 || g > 3 || b > 3)
                    {
                        nonBlack++;
                        if (nonBlack >= 4)
                            return false;
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        return total > 20 && nonBlack < 4;
    }

    private static Bitmap ResizeBitmap(Bitmap src, double scale)
    {
        int newW = Math.Max(1, (int)Math.Round(src.Width * scale));
        int newH = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dst = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(dst))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(src, new Rectangle(0, 0, newW, newH));
        }
        return dst;
    }

    private static Bitmap CreatePristonTooltipContrast(Bitmap src)
    {
        int w = src.Width;
        int h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);

        var rect = new Rectangle(0, 0, w, h);
        BitmapData srcData = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData dstData = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

        try
        {
            int byteCount = Math.Abs(srcData.Stride) * h;
            byte[] buffer = new byte[byteCount];
            Marshal.Copy(srcData.Scan0, buffer, 0, byteCount);

            const int lo = 52;
            const int hi = 135;
            const int span = hi - lo;

            for (int y = 0; y < h; y++)
            {
                int rowOffset = y * srcData.Stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = rowOffset + x * 4;
                    byte b = buffer[idx];
                    byte g = buffer[idx + 1];
                    byte r = buffer[idx + 2];

                    int gray = (r * 77 + g * 150 + b * 29) >> 8;
                    int scaled = ((gray - lo) * 255) / span;
                    byte inv = (byte)(255 - Math.Clamp(scaled, 0, 255));

                    buffer[idx] = inv;
                    buffer[idx + 1] = inv;
                    buffer[idx + 2] = inv;
                    buffer[idx + 3] = 255;
                }
            }

            Marshal.Copy(buffer, 0, dstData.Scan0, byteCount);
        }
        finally
        {
            src.UnlockBits(srcData);
            dst.UnlockBits(dstData);
        }

        return dst;
    }

    private static SoftwareBitmap ConvertToSoftwareBitmap(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        BitmapData data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);

        try
        {
            int rowBytes = w * 4;
            byte[] bgra = new byte[rowBytes * h];

            if (data.Stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
            }
            else
            {
                for (int y = 0; y < h; y++)
                {
                    IntPtr srcRow = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(srcRow, bgra, y * rowBytes, rowBytes);
                }
            }

            return SoftwareBitmap.CreateCopyFromBuffer(
                bgra.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                w,
                h,
                BitmapAlphaMode.Ignore);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        lock (_tessLock)
        {
            _tessEngine?.Dispose();
        }
    }
}
