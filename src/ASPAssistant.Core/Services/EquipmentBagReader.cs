using System.Text.Json;
using ASPAssistant.Core.Models;
using OpenCvSharp;

namespace ASPAssistant.Core.Services;

public sealed record BagSlotDiagnostic(
    int Slot,
    double CenterX,
    double CenterY,
    double TileWidth,
    double EdgeEnergy,
    double ColorStd,
    double Score,
    bool Occupied,
    bool Occluded,
    string? TopName,
    double TopScore,
    double Gap,
    string? MatchedName);

/// <summary>扫描第 4 行 5 格装备区并结合官方透明图标模板识别未装备道具。</summary>
public sealed class EquipmentBagReader : IDisposable
{
    private const int NormWidth = 1920;
    private const int NormHeight = 1080;
    private const int SlotCount = 5;
    private const double EquipRow = 4.22;
    private const int OccHalfW = 44;
    private const int OccHalfH = 34;
    private const double MinEdgeEnergy = 74.0;
    private const double MinColorStd = 28.0;
    private const double MinMatchScore = 0.78;
    private const double MinMatchGap = 0.08;
    private static readonly double[] RelativeIconScales = [0.58, 0.65, 0.71, 0.78];

    private sealed record IconTemplate(string Name, Mat Bgr, Mat Mask, double Aspect);

    private readonly List<IconTemplate> _templates = [];
    private readonly Dictionary<(string Name, int Size), (Mat Bgr, Mat Mask)> _scaledCache = [];
    private bool _disposed;

    public int LoadedIconCount => _templates.Count;

    public EquipmentBagReader(string dataDirectory, string? iconsDirectory = null)
    {
        string equipJson = Path.Combine(dataDirectory, "equipment.json");
        if (!File.Exists(equipJson)) return;

        string[] names;
        using (var doc = JsonDocument.Parse(File.ReadAllText(equipJson)))
        {
            names = doc.RootElement.GetProperty("equipment").EnumerateArray()
                .Select(e => e.GetProperty("name").GetString())
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n!)
                .ToArray();
        }

        string? resolvedIcons = ResolveIconsDirectory(dataDirectory, iconsDirectory);
        if (resolvedIcons is null) return;

        foreach (string name in names)
        {
            string iconPath = Path.Combine(resolvedIcons, $"{name}.webp");
            if (!File.Exists(iconPath)) continue;
            LoadTemplate(name, iconPath);
        }
    }

    private static string? ResolveIconsDirectory(string dataDirectory, string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir))
            return explicitDir;

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ui", "assets", "data", "equipment")
        };
        if (Directory.GetParent(Path.GetFullPath(dataDirectory))?.FullName is { } parent)
        {
            candidates.Add(Path.Combine(parent, "ui", "assets", "data", "equipment"));
            candidates.Add(Path.Combine(parent, "src", "ui", "public", "assets", "data", "equipment"));
            candidates.Add(Path.Combine(parent, "src", "ui", "dist", "assets", "data", "equipment"));
        }
        return candidates.FirstOrDefault(Directory.Exists);
    }

    private void LoadTemplate(string name, string iconPath)
    {
        // 使用字节流解码以避开 OpenCV Windows 路径接口对中文文件名的编码限制。
        byte[] bytes = File.ReadAllBytes(iconPath);
        using var raw = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
        if (raw.Empty() || raw.Channels() < 4) return;

        Mat[] channels = [];
        try
        {
            Cv2.Split(raw, out channels);
            using var alphaBin = new Mat();
            Cv2.Threshold(channels[3], alphaBin, 128, 255, ThresholdTypes.Binary);
            using var nonZero = new Mat();
            Cv2.FindNonZero(alphaBin, nonZero);
            if (nonZero.Empty()) return;
            var bounds = Cv2.BoundingRect(nonZero);
            if (bounds.Width < 4 || bounds.Height < 4) return;

            using var bgrAll = new Mat();
            Cv2.Merge([channels[0], channels[1], channels[2]], bgrAll);
            var bgr = new Mat(bgrAll, bounds).Clone();
            var mask = new Mat(alphaBin, bounds).Clone();
            _templates.Add(new(name, bgr, mask, bounds.Width / (double)bounds.Height));
        }
        finally
        {
            foreach (var ch in channels) ch.Dispose();
        }
    }

    public FieldBagSlot[] Read(
        Mat image,
        BoardProjection projection,
        IReadOnlyCollection<(double X, double Y)>? occupiedBenchFeet = null,
        List<BagSlotDiagnostic>? diagnostics = null)
    {
        if (image.Empty()) return [];

        using var resized = image.Width == NormWidth && image.Height == NormHeight
            ? null
            : ResizeToNorm(image);
        var frame = resized ?? image;
        var frameBounds = new Rect(0, 0, frame.Width, frame.Height);

        var benchFeet = occupiedBenchFeet is { Count: > 0 }
            ? occupiedBenchFeet.Select(p => (p.X, p.Y + 18.0)).ToArray()
            : [];

        var slotMeta = new List<(int Slot, double Cx, double Cy, double TileW, bool Occluded, double Edge, double Cstd, double Score, bool HasCell)>(SlotCount);
        var validScores = new List<double>(SlotCount);

        for (int slot = 0; slot < SlotCount; slot++)
        {
            int col = slot + 1;
            var pt = projection.Project(col + 0.5, EquipRow);
            var ptL = projection.Project(col, EquipRow);
            var ptR = projection.Project(col + 1, EquipRow);
            double tileW = Math.Abs(ptR.X - ptL.X) * NormWidth;
            double cx = pt.X * NormWidth;
            double cy = pt.Y * NormHeight;

            bool occluded = benchFeet.Any(bf =>
                Math.Abs(cx - bf.X) <= 72.0 && (bf.Item2 - 175.0) <= cy && cy <= (bf.Item2 + 20.0));
            if (occluded)
            {
                slotMeta.Add((slot, cx, cy, tileW, true, 0, 0, 0, false));
                continue;
            }

            var rect = new Rect((int)Math.Round(cx - OccHalfW), (int)Math.Round(cy - OccHalfH), OccHalfW * 2, OccHalfH * 2) & frameBounds;
            if (rect.Width < 4 || rect.Height < 4)
            {
                slotMeta.Add((slot, cx, cy, tileW, false, 0, 0, 0, false));
                continue;
            }

            using var cell = new Mat(frame, rect);
            int padX = cell.Width >= 8 ? Math.Max(1, (int)(cell.Width * 0.14)) : 0;
            int padY = cell.Height >= 8 ? Math.Max(1, (int)(cell.Height * 0.14)) : 0;
            var coreRect = new Rect(padX, padY, Math.Max(1, cell.Width - 2 * padX), Math.Max(1, cell.Height - 2 * padY));
            using var coreRaw = new Mat(cell, coreRect);
            using var core = new Mat();
            if (coreRaw.Width > 28)
            {
                int targetH = Math.Max(1, (int)Math.Round(coreRaw.Height * 26.0 / coreRaw.Width));
                Cv2.Resize(coreRaw, core, new Size(26, targetH), 0, 0, InterpolationFlags.Area);
            }
            else
            {
                coreRaw.CopyTo(core);
            }

            using var gray = new Mat();
            Cv2.CvtColor(core, gray, ColorConversionCodes.BGR2GRAY);
            using var gx = new Mat();
            using var gy = new Mat();
            using var mag = new Mat();
            Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, 3);
            Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, 3);
            Cv2.Magnitude(gx, gy, mag);
            double edgeEnergy = Cv2.Mean(mag).Val0;
            Cv2.MeanStdDev(core, out _, out Scalar std);
            double colorStd = (std.Val0 + std.Val1 + std.Val2) / 3.0;
            double score = edgeEnergy + colorStd * 0.85;
            validScores.Add(score);
            slotMeta.Add((slot, cx, cy, tileW, false, edgeEnergy, colorStd, score, true));
        }

        double baseline = validScores.Count >= 2
            ? validScores.OrderBy(s => s).Take(2).Average()
            : 0.0;
        double baseCap = Math.Min(baseline, 78.0);
        double threshold = Math.Max(118.0, Math.Max(baseCap + 44.0, baseCap * 1.48));

        var result = new List<FieldBagSlot>();
        foreach (var m in slotMeta)
        {
            if (m.Occluded)
            {
                result.Add(new(m.Slot, null, null, true, 0));
                diagnostics?.Add(new(m.Slot, m.Cx, m.Cy, m.TileW, 0, 0, 0, false, true, null, 0, 0, null));
                continue;
            }
            if (!m.HasCell)
            {
                diagnostics?.Add(new(m.Slot, m.Cx, m.Cy, m.TileW, 0, 0, 0, false, false, null, 0, 0, null));
                continue;
            }

            bool occupied = m.Score >= threshold && m.Edge >= MinEdgeEnergy && m.Cstd >= MinColorStd;
            if (!occupied)
            {
                diagnostics?.Add(new(m.Slot, m.Cx, m.Cy, m.TileW, m.Edge, m.Cstd, m.Score, false, false, null, 0, 0, null));
                continue;
            }

            var (topName, topScore, gap) = MatchIcon(frame, frameBounds, m.Cx, m.Cy, m.TileW);
            bool confident = topName is not null && topScore >= MinMatchScore && gap >= MinMatchGap;
            string? matchedName = confident ? topName : null;
            result.Add(new(m.Slot, matchedName, null, false, topName is null ? 0 : topScore));
            diagnostics?.Add(new(m.Slot, m.Cx, m.Cy, m.TileW, m.Edge, m.Cstd, m.Score, true, false, topName, topScore, gap, matchedName));
        }

        return result.ToArray();
    }

    private (string? TopName, double TopScore, double Gap) MatchIcon(
        Mat frame,
        Rect frameBounds,
        double cx,
        double cy,
        double tileW)
    {
        if (_templates.Count == 0 || tileW <= 16) return (null, 0, 0);

        int halfW = Math.Max(64, (int)Math.Round(0.75 * tileW));
        int halfH = Math.Max(60, (int)Math.Round(0.68 * tileW));
        var searchRect = new Rect((int)Math.Round(cx - halfW), (int)Math.Round(cy - halfH), halfW * 2, halfH * 2) & frameBounds;
        if (searchRect.Width < 16 || searchRect.Height < 16) return (null, 0, 0);

        using var roi = new Mat(frame, searchRect);
        int[] sizes = RelativeIconScales
            .Select(r => Math.Max(16, (int)Math.Round(r * tileW)))
            .Distinct()
            .ToArray();

        string? topName = null;
        double topScore = -1;
        double secondScore = -1;

        foreach (var t in _templates)
        {
            double best = -1;
            foreach (int sz in sizes)
            {
                var (rtBgr, rtMask) = GetScaled(t, sz);
                if (rtBgr.Width >= roi.Width || rtBgr.Height >= roi.Height) continue;
                using var res = new Mat();
                Cv2.MatchTemplate(roi, rtBgr, res, TemplateMatchModes.CCoeffNormed, rtMask);
                Cv2.MinMaxLoc(res, out _, out double maxVal);
                if (double.IsFinite(maxVal) && maxVal > best) best = maxVal;
            }
            if (best > topScore)
            {
                secondScore = topScore;
                topScore = best;
                topName = t.Name;
            }
            else if (best > secondScore)
            {
                secondScore = best;
            }
        }

        if (topName is null || topScore < 0) return (null, 0, 0);
        double gap = secondScore >= 0 ? topScore - secondScore : topScore;
        return (topName, topScore, gap);
    }

    private (Mat Bgr, Mat Mask) GetScaled(IconTemplate t, int size)
    {
        var key = (t.Name, size);
        if (_scaledCache.TryGetValue(key, out var cached)) return cached;

        int nw = t.Aspect >= 1 ? size : Math.Max(8, (int)Math.Round(size * t.Aspect));
        int nh = t.Aspect >= 1 ? Math.Max(8, (int)Math.Round(size / t.Aspect)) : size;
        var rtBgr = new Mat();
        var rtMask = new Mat();
        Cv2.Resize(t.Bgr, rtBgr, new Size(nw, nh), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(t.Mask, rtMask, new Size(nw, nh), 0, 0, InterpolationFlags.Nearest);
        _scaledCache[key] = (rtBgr, rtMask);
        return (rtBgr, rtMask);
    }

    private static Mat ResizeToNorm(Mat src)
    {
        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(NormWidth, NormHeight));
        return dst;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var pair in _scaledCache.Values)
        {
            pair.Bgr.Dispose();
            pair.Mask.Dispose();
        }
        _scaledCache.Clear();
        foreach (var t in _templates)
        {
            t.Bgr.Dispose();
            t.Mask.Dispose();
        }
        _templates.Clear();
    }
}
