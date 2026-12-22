using System.Drawing;
using System.Drawing.Imaging;
using OpenCvSharp;

namespace ASPAssistant.Core.Services;

// 可露希尔升级卡的黑色 LEVEL 标签有左下尖角；以标签宽度量字形，不依赖商品数量。
internal sealed record ClosureUpgradeCard(int Center, double Scale, int Level, Rectangle PriceArea, Rectangle Caption)
{
    public static ClosureUpgradeCard? Locate(Bitmap image)
    {
        double s = Math.Min(image.Width / 1920d, image.Height / 1080d);
        var area = new Rectangle(0, image.Height - (int)(250 * s), (int)(image.Width * .65), (int)(66 * s));
        using var crop = image.Clone(area, PixelFormat.Format24bppRgb);
        using var encoded = new MemoryStream();
        crop.Save(encoded, ImageFormat.Bmp);
        using var gray = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Grayscale);
        using var ink = gray.Threshold(82, 255, ThresholdTypes.BinaryInv);
        Cv2.FindContours(ink, out OpenCvSharp.Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var box in contours.Select(Cv2.BoundingRect))
        {
            if (box.Width < 53 * s || box.Width > 73 * s || box.Height < box.Width * .27 || box.Height > box.Width * .40) continue;
            int center = box.X + box.Width / 2, top = box.Top + area.Top;
            double scale = box.Width / 60d;
            bool Dark(int x, int y)
            {
                var p = image.GetPixel(x, y);
                return (p.R * 299 + p.G * 587 + p.B * 114) / 1000 < 82;
            }
            // 尖角只在标签左边，右侧和标签到数字之间有亮底。
            int tip = top + box.Height - Math.Max(2, (int)(2 * scale));
            if (!Enumerable.Range(box.Left + box.Width / 8, box.Width / 5).Any(x => Dark(x, tip))
                || Dark(center, tip) || Dark(center, top + box.Height)) continue;
            List<double> Strokes(int y)
            {
                var strokes = new List<double>();
                int start = -1;
                for (int x = box.Left; x <= box.Right; x++)
                {
                    if (Dark(x, y)) { if (start < 0) start = x; continue; }
                    if (start < 0) continue;
                    if (x - start >= 4 * scale)
                    {
                        if (x - start > 14 * scale) return [];
                        strokes.Add((x + start - 1) / 2d);
                    }
                    start = -1;
                }
                return strokes;
            }
            int upperY = top + (int)Math.Round(.45 * box.Width);
            int lowerY = top + (int)Math.Round(.62 * box.Width);
            var upper = Strokes(upperY);
            var lower = Strokes(lowerY);
            if (upper.Count is < 1 or > 3 || upper.Count != lower.Count
                || Math.Abs((upper[0] + upper[^1]) / 2 - center) > 4 * scale) continue;
            int level = ClassifyRomanStrokes(upper, lower, lowerY - upperY);
            if (level == 0 || center < 34 * scale) continue;
            return new(center, scale, level,
                new(center - (int)(34 * scale), top - (int)(68 * scale), (int)(68 * scale), (int)(52 * scale)),
                new(center - (int)(63 * scale), top + (int)(111 * scale), (int)(126 * scale), (int)(45 * scale)));
        }
        return null;
    }

    // 共享双扫描行笔画斜率分类（dy 为两条扫描行像素间距；shear 为字形天然倾斜 dx/dy，乌萨斯斜体约为 -0.17）。
    internal static int ClassifyRomanStrokes(IReadOnlyList<double> upper, IReadOnlyList<double> lower, double dy, double shear = 0)
    {
        if (dy <= 0 || upper.Count is < 1 or > 3 || upper.Count != lower.Count)
            return 0;
        Span<char> slopes = stackalloc char[upper.Count];
        for (int i = 0; i < upper.Count; i++)
        {
            double slope = (lower[i] - upper[i]) / dy - shear;
            slopes[i] = Math.Abs(slope) <= 0.15 ? 'I'
                : slope is >= 0.18 and <= 0.80 ? '/'
                : slope is <= -0.18 and >= -0.80 ? '\\'
                : '?';
        }
        return slopes switch
        {
            "I" => 1,
            "II" => 2,
            "III" => 3,
            "I/\\" => 4,
            "/\\" => 5,
            "/\\I" => 6,
            _ => 0,
        };
    }
}
