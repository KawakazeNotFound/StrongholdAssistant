using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ASPAssistant.Core.Services;

/// <summary>圆内头像相关性匹配，以及选定策略页的名称读取。</summary>
public sealed class MatchStrategyReader(IOcrEngine ocr, string dataDirectory, IReadOnlyDictionary<string, string> names)
{
    private readonly KeyValuePair<string, double[]>[] _portraits = JsonSerializer.Deserialize<Dictionary<string, double[]>>(
        File.ReadAllText(Path.Combine(dataDirectory, "strategy_portraits.json")))!
        .Select(p => new KeyValuePair<string, double[]>(p.Key, Normalize(p.Value)))
        .ToArray();

    // 预计算 32×32 圆内采样归一化坐标，配合 LockBits 灰度缓冲实现无锁多线程批量匹配。
    private static readonly (double U, double V)[] CircleSamples = BuildCircleSamples();

    private static (double U, double V)[] BuildCircleSamples()
    {
        var coords = new List<(double U, double V)>(460);
        for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
            {
                if ((x - 15.5) * (x - 15.5) + (y - 15.5) * (y - 15.5) >= 144) continue;
                coords.Add(((x + 0.5) / 32.0, (y + 0.5) / 32.0));
            }
        return coords.ToArray();
    }

    private sealed class GrayImage
    {
        public readonly int Width;
        public readonly int Height;
        public readonly float[] Luma;

        public GrayImage(Bitmap image)
        {
            Width = image.Width;
            Height = image.Height;
            Luma = new float[Width * Height];
            var rect = new Rectangle(0, 0, Width, Height);
            var data = image.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                byte[] buffer = new byte[stride * Height];
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
                Parallel.For(0, Height, y =>
                {
                    int srcRow = y * stride;
                    int dstRow = y * Width;
                    for (int x = 0; x < Width; x++)
                    {
                        int p = srcRow + x * 3;
                        Luma[dstRow + x] = 0.114f * buffer[p] + 0.587f * buffer[p + 1] + 0.299f * buffer[p + 2];
                    }
                });
            }
            finally
            {
                image.UnlockBits(data);
            }
        }

        public double SampleBilinear(double x, double y)
        {
            double cx = Math.Clamp(x, 0, Width - 1);
            double cy = Math.Clamp(y, 0, Height - 1);
            int x0 = (int)cx;
            int y0 = (int)cy;
            int x1 = Math.Min(x0 + 1, Width - 1);
            int y1 = Math.Min(y0 + 1, Height - 1);
            double fx = cx - x0;
            double fy = cy - y0;
            int row0 = y0 * Width;
            int row1 = y1 * Width;
            double top = Luma[row0 + x0] * (1 - fx) + Luma[row0 + x1] * fx;
            double bot = Luma[row1 + x0] * (1 - fx) + Luma[row1 + x1] * fx;
            return top * (1 - fy) + bot * fy;
        }
    }

    private static double[] Normalize(double[] values)
    {
        double mean = values.Average();
        var result = values.Select(v => v - mean).ToArray();
        double length = Math.Sqrt(result.Sum(v => v * v));
        return length == 0 ? result : result.Select(v => v / length).ToArray();
    }

    public (string? Id, double Score, double Margin) ReadPortrait(byte[] frame, double uiScale = 1)
    {
        using var stream = new MemoryStream(frame);
        using var image = new Bitmap(stream);
        var gray = new GrayImage(image);
        double baseScale = Math.Min(gray.Width / 1920d, gray.Height / 1080d);
        // 收店或部分卡位已空时，卡距估出的缩放会漂移；头像始终锚在右上。
        return new[] { uiScale, 1d, 100d / 90 }.Distinct().Select(k =>
        {
            double scale = baseScale * k;
            return Portrait(gray, new RectangleF((float)(gray.Width - 124 * scale), (float)(259 * scale),
                (float)(112 * scale), (float)(112 * scale)));
        }).OrderByDescending(m => m.Id != null).ThenByDescending(m => m.Score).First();
    }

    private (string? Id, double Score, double Margin) Portrait(GrayImage gray, RectangleF bounds, bool grid = false, string? expected = null)
    {
        int count = CircleSamples.Length;
        double[] raw = new double[count];
        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            var (u, v) = CircleSamples[i];
            double sx = bounds.X + u * bounds.Width - 0.5;
            double sy = bounds.Y + v * bounds.Height - 0.5;
            double val = gray.SampleBilinear(sx, sy);
            raw[i] = val;
            sum += val;
        }
        double mean = sum / count;
        double normSq = 0;
        for (int i = 0; i < count; i++)
        {
            double d = raw[i] - mean;
            raw[i] = d;
            normSq += d * d;
        }
        if (normSq > 0)
        {
            double invLen = 1.0 / Math.Sqrt(normSq);
            for (int i = 0; i < count; i++) raw[i] *= invLen;
        }

        string? bestId = null;
        double bestScore = double.NegativeInfinity;
        double secondScore = double.NegativeInfinity;
        foreach (var entry in _portraits)
        {
            var vec = entry.Value;
            double dot = 0;
            int len = Math.Min(vec.Length, count);
            for (int i = 0; i < len; i++) dot += vec[i] * raw[i];
            if (dot > bestScore)
            {
                secondScore = bestScore;
                bestScore = dot;
                bestId = entry.Key;
            }
            else if (dot > secondScore)
            {
                secondScore = dot;
            }
        }
        double margin = bestScore - secondScore;
        bool matched = bestScore >= (grid ? .68 : .65) && margin >= (grid ? .1 : .15);
        if (grid && bestId == expected && bestScore >= .58 && margin >= .15) matched = true;
        return (matched ? bestId : null, bestScore, margin);
    }

    public sealed record Option(string? Id, string? Name);

    public async Task<Option[]?> ReadOptionsAsync(byte[] frame, int width, int height)
    {
        double s = Math.Min(width / 1920d, height / 1080d);
        var title = await ocr.RecognizeRegionAsync(frame, 0, 0, width, (int)(125 * s));
        string heading = string.Concat(title.Select(t => t.Text.Replace(" ", "")));
        if (!heading.Contains("选择策略") && !heading.Contains("请选择策略")) return null;
        var detail = await ocr.RecognizeRegionAsync(frame, (int)(width * .75), (int)(height * .13),
            width - (int)(width * .75), (int)(height * .86));
        bool expanded = detail.Any(t => t.Text.Replace(" ", "").Contains("初始生命值"));
        return (await VisibleOptions(frame, width, height, expanded)).Select(slot => slot.Option).ToArray();
    }

    internal async Task<(Option Option, double X, double Y)[]> VisibleOptions(byte[] frame, int width, int height, bool expanded)
    {
        using var stream = new MemoryStream(frame);
        using var image = new Bitmap(stream);
        var gray = new GrayImage(image);
        double scale = Math.Min(width / 1920d, height / 1080d);
        var order = names.Keys.ToArray();
        (Option Option, double X, double Y)[] best = [];
        int most = -1;
        // UI90 首屏五列，UI100 首屏四列；多线程并行扫描全部槽位并用实际头像匹配数选择布局。
        foreach (var (zoom, columns) in new[] { (1d, 5), (100d / 90, 4) })
        {
            double s = scale * zoom;
            var coords = new List<(int Index, double X, double Y)>(25);
            for (int row = 0; row < 5; row++)
                for (int col = 0; col < columns; col++)
                {
                    double x = (width - 1920 * scale) / 2 + ((expanded ? 610 : 966) + 189 * col) * s;
                    double y = (height - 1080 * scale) / 2 + (332 + 189 * row) * s;
                    if (y - 58 * s >= height || x >= width) continue;
                    coords.Add((row * columns + col, x, y));
                }
            var slots = new (Option Option, double X, double Y)[coords.Count];
            Parallel.For(0, coords.Count, i =>
            {
                var (idx, x, y) = coords[i];
                string? expected = idx < order.Length ? order[idx] : null;
                (string? Id, double Score, double Margin) bestMatch = (null, double.NegativeInfinity, 0);
                foreach (int r in new[] { 58, 68, 76, 84 })
                {
                    if (y + r * s >= height) continue;
                    var m = Portrait(gray, new((float)(x - r * s), (float)(y - r * s),
                        (float)(2 * r * s), (float)(2 * r * s)), grid: true, expected: expected);
                    if (m.Id != null && m.Score > bestMatch.Score)
                        bestMatch = m;
                }
                slots[i] = (new(bestMatch.Id, bestMatch.Id == null ? null : names[bestMatch.Id]),
                    x / width, Math.Min(y, height - 12 * s) / height);
            });
            int found = slots.Count(slot => slot.Option.Id != null);
            if (found > most) { most = found; best = slots; }
        }
        if (best.Where((slot, i) => i < order.Length && slot.Option.Id == order[i]).Count() >= 2)
        {
            var group = await ocr.RecognizeRegionAsync(frame, (int)(width * .25), (int)(height * .12),
                (int)(width * .5), (int)(height * .12));
            if (group.Any(t => t.Text.Replace(" ", "").Contains("泛用型策略")))
                for (int i = 0; i < Math.Min(order.Length, best.Length); i++)
                    if (best[i].Option.Id == null) best[i] = (new(order[i], names[order[i]]), best[i].X, best[i].Y);
        }
        return best;
    }

    public async Task<string?> ReadSelectionAsync(byte[] frame, int width, int height)
    {
        double s = Math.Min(width / 1920d, height / 1080d);
        var lines = await ocr.RecognizeRegionAsync(frame, (int)(1100 * s), (int)(420 * s), (int)(720 * s), (int)(400 * s));
        string text = string.Concat(lines.Select(l => l.Text.Replace(" ", "")));
        if (!text.Contains("已选定策略")) return null;
        var detail = await ocr.RecognizeRegionAsync(frame, (int)(width * .75), (int)(height * .36),
            width - (int)(width * .75), (int)(height * .45));
        text += string.Concat(detail.Select(l => l.Text.Replace(" ", "")));
        var matches = names.Where(p => text.Contains(p.Value, StringComparison.Ordinal)).Select(p => p.Key).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
