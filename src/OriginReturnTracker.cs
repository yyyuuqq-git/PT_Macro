using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PT_Macro;

/// <summary>
/// Tracks character displacement when walking to pick up distant ground items in Priston Tale,
/// combining fast 3D terrain scroll correlation with pickup-reach-compensated geometry,
/// and computes safe playfield ground clicks (avoiding HUD bars and minimaps) to return to the original spot.
/// </summary>
public static class OriginReturnTracker
{
    public sealed class PlayfieldTerrainThumb
    {
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required int StridePx { get; init; }
        public required float[] Gray { get; init; }
        public required bool[] ValidMask { get; init; }
    }

    public static Point GetCharacterScreenCenter(Rectangle captureRect)
    {
        return new Point(
            captureRect.Left + captureRect.Width / 2,
            captureRect.Top + captureRect.Height / 2);
    }

    public static Point GetSafeBuffCastScreenPoint(Rectangle captureRect)
    {
        // Slightly above character torso in the center 3D playfield (never touches bottom HUD or minimaps)
        int cx = captureRect.Left + captureRect.Width / 2;
        int cy = captureRect.Top + (int)(captureRect.Height * 0.44);
        return new Point(cx, cy);
    }

    /// <summary>
    /// Estimates the ground-plane vector (dx, dy) from character center to the clicked item's 3D ground position.
    /// Floating item nameplates sit ~24px (scaled) above the actual ground item mesh.
    /// </summary>
    public static (double Dx, double Dy, double DistancePx, double ResScale) ComputeItemGroundVector(
        Rectangle captureRect,
        Point clickedScreenPt,
        bool isDirectCoinIconClick)
    {
        double resScale = Math.Clamp(captureRect.Width / 1024.0, 0.65, 3.5);
        Point charCenter = GetCharacterScreenCenter(captureRect);

        int groundYOffset = isDirectCoinIconClick ? 0 : (int)Math.Round(22.0 * resScale);
        int itemGroundX = clickedScreenPt.X;
        int itemGroundY = Math.Min(captureRect.Bottom - (int)(110 * resScale), clickedScreenPt.Y + groundYOffset);

        double dx = itemGroundX - charCenter.X;
        double dy = itemGroundY - charCenter.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        return (dx, dy, dist, resScale);
    }

    public static PlayfieldTerrainThumb? CaptureScreenTerrainThumb(Rectangle captureRect)
    {
        int x0 = captureRect.Left + (int)(captureRect.Width * 0.12);
        int y0 = captureRect.Top + (int)(captureRect.Height * 0.12);
        int rw = (int)(captureRect.Width * 0.70);   // Excludes right minimaps (0.82..1.00) and left orb margin
        int rh = (int)(captureRect.Height * 0.66);  // Excludes bottom HUD skill/potion bar (0.78..1.00)
        if (rw < 80 || rh < 60)
            return null;

        Rectangle roi = Rectangle.Intersect(SystemInformation.VirtualScreen, new Rectangle(x0, y0, rw, rh));
        if (roi.Width < 80 || roi.Height < 60)
            return null;

        try
        {
            using var bmp = new Bitmap(roi.Width, roi.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(roi.Left, roi.Top, 0, 0, roi.Size, CopyPixelOperation.SourceCopy);
            }
            return BuildThumbFromPlayfieldBitmap(bmp, captureRect, roi);
        }
        catch
        {
            return null;
        }
    }

    public static PlayfieldTerrainThumb? BuildThumbFromFullBitmap(Bitmap fullBmp)
    {
        var fullRect = new Rectangle(0, 0, fullBmp.Width, fullBmp.Height);
        int x0 = (int)(fullBmp.Width * 0.12);
        int y0 = (int)(fullBmp.Height * 0.12);
        int rw = (int)(fullBmp.Width * 0.70);
        int rh = (int)(fullBmp.Height * 0.66);
        if (rw < 80 || rh < 60)
            return null;

        var roi = new Rectangle(x0, y0, rw, rh);
        using var crop = new Bitmap(rw, rh, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(crop))
        {
            g.DrawImage(fullBmp, new Rectangle(0, 0, rw, rh), roi, GraphicsUnit.Pixel);
        }
        return BuildThumbFromPlayfieldBitmap(crop, fullRect, roi);
    }

    private static PlayfieldTerrainThumb BuildThumbFromPlayfieldBitmap(
        Bitmap roiBmp,
        Rectangle fullCaptureRect,
        Rectangle roiScreenRect)
    {
        int srcW = roiBmp.Width;
        int srcH = roiBmp.Height;
        int stride = Math.Max(3, srcW / 150);
        int tw = srcW / stride;
        int th = srcH / stride;

        float[] gray = new float[tw * th];
        bool[] valid = new bool[tw * th];

        Point charScreen = GetCharacterScreenCenter(fullCaptureRect);
        int charLocalX = charScreen.X - roiScreenRect.Left;
        int charLocalY = charScreen.Y - roiScreenRect.Top;
        int charMaskHalfW = Math.Max(36, (int)(fullCaptureRect.Width * 0.065));
        int charMaskHalfH = Math.Max(44, (int)(fullCaptureRect.Height * 0.085));

        BitmapData data = roiBmp.LockBits(
            new Rectangle(0, 0, srcW, srcH),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

        try
        {
            int bytes = Math.Abs(data.Stride) * srcH;
            byte[] buf = new byte[bytes];
            Marshal.Copy(data.Scan0, buf, 0, bytes);

            for (int ty = 0; ty < th; ty++)
            {
                int sy = ty * stride + stride / 2;
                int rowOff = sy * data.Stride;
                for (int tx = 0; tx < tw; tx++)
                {
                    int sx = tx * stride + stride / 2;
                    int p = ty * tw + tx;

                    // Mask out central character sprite & floating character buffs
                    if (Math.Abs(sx - charLocalX) <= charMaskHalfW &&
                        Math.Abs(sy - charLocalY) <= charMaskHalfH)
                    {
                        continue;
                    }

                    int idx = rowOff + sx * 4;
                    byte b = buf[idx];
                    byte g = buf[idx + 1];
                    byte r = buf[idx + 2];

                    int gr = (r * 77 + g * 150 + b * 29) >> 8;
                    int ch = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));

                    // Mask out dark low-chroma item nameplate boxes so disappearing looted nameplates don't bias terrain scroll
                    if (gr <= 78 && ch <= 32)
                        continue;

                    gray[p] = gr;
                    valid[p] = true;
                }
            }
        }
        finally
        {
            roiBmp.UnlockBits(data);
        }

        return new PlayfieldTerrainThumb
        {
            Width = tw,
            Height = th,
            StridePx = stride,
            Gray = gray,
            ValidMask = valid
        };
    }

    public static bool HasTerrainMotionSettled(PlayfieldTerrainThumb? prev, PlayfieldTerrainThumb? curr)
    {
        if (prev == null || curr == null || prev.Width != curr.Width || prev.Height != curr.Height)
            return false;

        EstimateCharacterDisplacement(prev, curr, 0, 0, maxSearchCells: 8, out double mx, out double my, out double corr);
        double shiftPx = Math.Sqrt(mx * mx + my * my);
        return corr >= 0.72 && shiftPx <= Math.Max(4.0, prev.StridePx * 1.1);
    }

    /// <summary>
    /// Measures how many screen pixels (actualMovedX, actualMovedY) the character walked between 'before' and 'after'.
    /// When the character walks (+dx, +dy), the 3D ground scrolls on screen by (-dx, -dy).
    /// </summary>
    public static bool EstimateCharacterDisplacement(
        PlayfieldTerrainThumb? before,
        PlayfieldTerrainThumb? after,
        double expectedMovedX,
        double expectedMovedY,
        int maxSearchCells,
        out double actualMovedX,
        out double actualMovedY,
        out double bestCorrelation)
    {
        actualMovedX = 0;
        actualMovedY = 0;
        bestCorrelation = 0;

        if (before == null || after == null ||
            before.Width != after.Width || before.Height != after.Height ||
            before.StridePx != after.StridePx)
        {
            return false;
        }

        int tw = before.Width;
        int th = before.Height;
        int stride = before.StridePx;

        // Expected scroll of terrain in thumbnail cells is (-expectedMoved / stride)
        int centerShiftX = (int)Math.Round(-expectedMovedX / stride);
        int centerShiftY = (int)Math.Round(-expectedMovedY / stride);

        int bestSx = 0, bestSy = 0;
        double bestCorr = -1.0;

        // Always test (0, 0) as well as window around expected scroll
        var shiftsToTest = new HashSet<(int Sx, int Sy)> { (0, 0) };
        for (int dy = -maxSearchCells; dy <= maxSearchCells; dy++)
        {
            int sy = centerShiftY + dy;
            if (Math.Abs(sy) >= th - 16) continue;
            for (int dx = -maxSearchCells; dx <= maxSearchCells; dx++)
            {
                int sx = centerShiftX + dx;
                if (Math.Abs(sx) >= tw - 16) continue;
                shiftsToTest.Add((sx, sy));
            }
        }

        foreach (var (sx, sy) in shiftsToTest)
        {
            double corr = ComputeMaskedZncc(before, after, sx, sy);
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestSx = sx;
                bestSy = sy;
            }
        }

        bestCorrelation = bestCorr;
        if (bestCorr < 0.62)
            return false;

        // Character movement is the opposite of terrain scroll
        actualMovedX = -bestSx * (double)stride;
        actualMovedY = -bestSy * (double)stride;
        return true;
    }

    private static double ComputeMaskedZncc(
        PlayfieldTerrainThumb a,
        PlayfieldTerrainThumb b,
        int shiftX,
        int shiftY)
    {
        int w = a.Width;
        int h = a.Height;

        int xStart = Math.Max(0, -shiftX);
        int xEnd = Math.Min(w, w - shiftX);
        int yStart = Math.Max(0, -shiftY);
        int yEnd = Math.Min(h, h - shiftY);

        if (xEnd - xStart < 14 || yEnd - yStart < 12)
            return -1.0;

        double sumA = 0, sumB = 0, sqA = 0, sqB = 0, prod = 0;
        int count = 0;

        for (int y = yStart; y < yEnd; y += 2)
        {
            int rowA = y * w;
            int rowB = (y + shiftY) * w;
            for (int x = xStart; x < xEnd; x += 2)
            {
                int ia = rowA + x;
                int ib = rowB + x + shiftX;
                if (!a.ValidMask[ia] || !b.ValidMask[ib])
                    continue;

                double va = a.Gray[ia];
                double vb = b.Gray[ib];
                sumA += va;
                sumB += vb;
                sqA += va * va;
                sqB += vb * vb;
                prod += va * vb;
                count++;
            }
        }

        if (count < 45)
            return -1.0;

        double varA = sqA - (sumA * sumA) / count;
        double varB = sqB - (sumB * sumB) / count;
        if (varA < 20.0 * count || varB < 20.0 * count)
            return -1.0;

        return (prod - (sumA * sumB) / count) / Math.Sqrt(varA * varB);
    }

    /// <summary>
    /// Converts accumulated character displacement (totalMovedX, totalMovedY) into 1 or 2 safe ground click coordinates
    /// that walk the character straight back to the original hunting anchor without ever clicking HUD bars or minimaps.
    /// </summary>
    public static List<Point> ComputeSafeReturnClickSteps(
        Rectangle captureRect,
        double totalMovedX,
        double totalMovedY,
        int returnRatioPercent)
    {
        var steps = new List<Point>();
        double resScale = Math.Clamp(captureRect.Width / 1024.0, 0.65, 3.5);
        double ratio = Math.Clamp(returnRatioPercent, 30, 160) / 100.0;

        double remBackX = -totalMovedX * ratio;
        double remBackY = -totalMovedY * ratio;
        double totalDist = Math.Sqrt(remBackX * remBackX + remBackY * remBackY);

        if (totalDist < 18.0 * resScale)
            return steps;

        Point charCenter = GetCharacterScreenCenter(captureRect);

        // Safe playable 3D ground bounds around character
        int minX = captureRect.Left + (int)(captureRect.Width * 0.08);
        int maxX = captureRect.Right - (int)(captureRect.Width * 0.08);
        int minY = captureRect.Top + (int)(captureRect.Height * 0.10);
        int maxY = captureRect.Bottom - (int)Math.Max(125 * resScale, captureRect.Height * 0.21); // Above bottom HUD bar!

        double maxSingleStepX = Math.Max(80, (maxX - minX) * 0.42);
        double maxSingleStepY = Math.Max(60, (maxY - minY) * 0.40);

        int stepCount = (Math.Abs(remBackX) > maxSingleStepX || Math.Abs(remBackY) > maxSingleStepY) ? 2 : 1;
        double stepDx = remBackX / stepCount;
        double stepDy = remBackY / stepCount;

        int rawX = (int)Math.Round(charCenter.X + stepDx);
        int rawY = (int)Math.Round(charCenter.Y + stepDy);
        Point safePt = ClampPointOutsideMinimapAndHud(captureRect, new Point(rawX, rawY), minX, maxX, minY, maxY);

        for (int i = 0; i < stepCount; i++)
            steps.Add(safePt);

        return steps;
    }

    private static Point ClampPointOutsideMinimapAndHud(
        Rectangle captureRect,
        Point pt,
        int minX,
        int maxX,
        int minY,
        int maxY)
    {
        int x = Math.Clamp(pt.X, minX, maxX);
        int y = Math.Clamp(pt.Y, minY, maxY);

        int rightMinimapLeft = captureRect.Right - (int)(captureRect.Width * 0.21);
        int topRadarBottom = captureRect.Top + (int)(captureRect.Height * 0.29);
        int botMinimapTop = captureRect.Bottom - (int)(captureRect.Height * 0.29);

        // Avoid top-right monster radar & bottom-right minimap panels
        if (x > rightMinimapLeft && (y < topRadarBottom || y > botMinimapTop))
        {
            x = rightMinimapLeft - 12;
        }

        return new Point(x, y);
    }
}
